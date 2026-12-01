using System.Text;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;

namespace ItbEditor.Core.Tests;

public class DtsCompilerTests
{
    private static DtsCompileResult Compile(string source, DtsCompileOptions? options = null) =>
        DtsCompiler.Compile(source, null, options ?? new DtsCompileOptions());

    private static FdtTree CompileOk(string source, DtsCompileOptions? options = null)
    {
        var r = Compile(source, options);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r.Tree!;
    }

    private static IEnumerable<string> Errors(DtsCompileResult r) =>
        r.Diagnostics.Where(d => d.Severity == DtsSeverity.Error).Select(d => d.Message);

    [Fact]
    public void Compiles_basic_tree_with_references()
    {
        var tree = CompileOk("""
            /dts-v1/;
            / {
                #address-cells = <1>;
                intc: interrupt-controller { interrupt-controller; };
                dev { interrupt-parent = <&intc>; reg = <0x1000 (2 * 0x10)>; name-ref = &intc; };
            };
            """);
        var intc = tree.FindNode("/interrupt-controller")!;
        var dev = tree.FindNode("/dev")!;
        Assert.Equal(intc.GetU32("phandle"), dev.GetU32("interrupt-parent"));
        Assert.Equal([0x1000u, 0x20u], dev.GetProperty("reg")!.AsCells());
        Assert.Equal("/interrupt-controller", dev.GetString("name-ref"));
    }

    [Fact]
    public void Preprocessor_token_paste_is_not_treated_as_stringize()
    {
        var tree = CompileOk("""
            /dts-v1/;
            #define CAT(a, b) a##b
            #define STR(x) #x
            / { CAT(pr, op) = STR(hello world); };
            """);
        Assert.Equal("hello world", tree.Root.GetString("prop"));
    }

    [Fact]
    public void Source_with_utf8_bom_compiles()
    {
        var tree = CompileOk("﻿/dts-v1/;\n/ { a = <1>; };\n");
        Assert.Equal(1u, tree.Root.GetU32("a"));

        // also without the preprocessor
        tree = CompileOk("﻿/dts-v1/;\n/ { a = <2>; };\n", new DtsCompileOptions { Preprocess = false });
        Assert.Equal(2u, tree.Root.GetU32("a"));
    }

    [Fact]
    public void Incbin_with_out_of_range_offset_reports_an_error_instead_of_throwing()
    {
        var options = new DtsCompileOptions
        {
            BaseDirectory = "/virtual",
            BinaryFileProvider = p => p.EndsWith("blob.bin") ? [1, 2, 3, 4] : null,
        };
        var r = Compile("""/dts-v1/; / { a = /incbin/("blob.bin", 0xffffffffffffffff, 1); };""", options);
        Assert.False(r.Success);
        Assert.Contains(Errors(r), m => m.Contains("offset"));

        var ok = CompileOk("""/dts-v1/; / { a = /incbin/("blob.bin", 1, 2); };""", options);
        Assert.Equal(new byte[] { 2, 3 }, ok.Root.GetProperty("a")!.Value);
    }

    [Fact]
    public void Plugin_reference_to_unknown_path_is_an_error()
    {
        var r = Compile("/dts-v1/; /plugin/; / { prop = < &{/path/to/node} >; };");
        Assert.False(r.Success);
        Assert.Contains(Errors(r), m => m.Contains("fixup"));
    }

    [Fact]
    public void Plugin_reference_to_unknown_label_becomes_a_fixup()
    {
        var tree = CompileOk("/dts-v1/; /plugin/; &uart { prop = <&ext>; };");
        var fixups = tree.FindNode("/__fixups__")!;
        Assert.Equal("/fragment@0/__overlay__:prop:0", fixups.GetString("ext"));
    }

    [Theory]
    [InlineData("/dts-v1/; / { l: p1 = \"a\"; l: p2 = \"b\"; };")]
    [InlineData("/dts-v1/; / { l: p1 = \"a\"; l: node { }; };")]
    [InlineData("/dts-v1/; / { l: n1 { }; l: n2 { }; };")]
    public void Duplicate_labels_are_errors(string source)
    {
        var r = Compile(source);
        Assert.False(r.Success);
        Assert.Contains(Errors(r), m => m.Contains("Duplicate label"));
    }

    [Fact]
    public void Same_label_on_merged_node_is_not_a_duplicate()
    {
        CompileOk("/dts-v1/; / { l: n { }; }; / { l: n { x; }; }; &l { y; };");
    }

    [Fact]
    public void Decompiled_output_compiles_back_to_the_same_blob()
    {
        var tree = CompileOk("""
            /dts-v1/;
            /memreserve/ 0x1000 0x100;
            / {
                compatible = "a,b", "c";
                bytes = [01 02 03];
                cells = <1 2 3>, <4>;
                gic: ic { phandle-holder; };
                dev { interrupt-parent = <&gic>; };
            };
            """, new DtsCompileOptions { GenerateSymbols = true });
        var blob = FdtBlob.Write(tree);
        var text = DtsDecompiler.Decompile(blob);
        var again = CompileOk(text);
        Assert.Equal(blob, FdtBlob.Write(again));
    }

    /// <summary>Decompiles a blob the way the editor does and compiles the text again.</summary>
    private static byte[] RoundTrip(byte[] blob, bool generateSymbols = false)
    {
        var text = DtsDecompiler.Decompile(blob, new DtsDecompileOptions { HeaderComments = ["round trip"] });
        var tree = CompileOk(text.Replace("\n", "\r\n"), new DtsCompileOptions { GenerateSymbols = generateSymbols });
        tree.BootCpuId = FdtBlob.Read(blob).BootCpuId;
        return FdtBlob.Write(tree);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Overlay_round_trip_does_not_duplicate_fixups(bool symbols)
    {
        var blob = FdtBlob.Write(CompileOk("""
            /dts-v1/;
            /plugin/;
            &uart0 {
                status = "okay";
                pinctrl-0 = <&pins>;
                dma = <&dma 1>, <&pins>;
                pins: pins { function = "uart"; };
            };
            &{/soc} { ext = <&missing 2>; };
            """, new DtsCompileOptions { GenerateSymbols = symbols }));

        Assert.Equal(blob, RoundTrip(blob));
        Assert.Equal(blob, RoundTrip(blob, generateSymbols: symbols));
        var local = FdtBlob.Read(RoundTrip(blob)).FindNode("/__local_fixups__/fragment@0/__overlay__")!;
        Assert.Equal([0u], local.GetProperty("pinctrl-0")!.AsCells());
        Assert.Equal([8u], local.GetProperty("dma")!.AsCells());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tree_with_labels_and_references_round_trips(bool symbols)
    {
        var blob = FdtBlob.Write(CompileOk("""
            /dts-v1/;
            /memreserve/ 0x80000000 0x100000;
            / {
                #address-cells = <2>;
                #size-cells = <2>;
                interrupt-parent = <&gic>;
                cpus { #address-cells = <1>; #size-cells = <0>; cpu0: cpu@100 { reg = <0x100>; next-level-cache = <&l2>; }; l2: cache { }; };
                gic: interrupt-controller@1000 { #interrupt-cells = <3>; interrupt-controller; reg = <0 0x1000 0 0x100>; };
                pinctrl { uart_pins: uart { pins = "a", "b"; }; i2c_pins: i2c { }; };
                serial@2000 { pinctrl-0 = <&uart_pins &i2c_pins>; clocks = <&gic 1 2>; path = &cpu0; };
            };
            """, new DtsCompileOptions { GenerateSymbols = symbols }));

        Assert.Equal(blob, RoundTrip(blob));
        Assert.Equal(blob, RoundTrip(blob, generateSymbols: symbols));
    }

    [Fact]
    public void Tricky_strings_and_names_round_trip()
    {
        var blob = FdtBlob.Write(CompileOk("""
            /dts-v1/;
            / {
                quotes = "say \"hi\"", "back\\slash", "it's", "/* not a comment */", "// nor this", "#define X 1";
                punct = "a;b{c}d<e>f[g]h&i:j=k,l";
                cells4 = "abc";
                notstring = [61 62 63 00 01];
                empty-string = "";
                bytes = [00 ff 7f 80];
                #weird,name+x? = <1>;
                node@1,2 { node_name.with-chars { prop; }; };
                1234 { };
            };
            """));

        Assert.Equal(blob, RoundTrip(blob));

        // the property editor formats and parses single values
        foreach (var node in FdtBlob.Read(blob).Root.DescendantsAndSelf())
            foreach (var p in node.Properties)
            {
                var text = DtsDecompiler.FormatValue(p);
                Assert.Equal(p.Value, text.Length == 0 ? [] : DtsCompiler.ParsePropertyValue(text));
            }
    }

    [Fact]
    public void Symbols_with_names_that_are_not_labels_are_kept_but_not_used_as_labels()
    {
        var tree = CompileOk("/dts-v1/; / { n { }; __symbols__ { bad-label = \"/n\"; good = \"/n\"; }; };");
        var blob = FdtBlob.Write(tree);
        var text = DtsDecompiler.Decompile(blob);
        Assert.Contains("good: n {", text);
        Assert.DoesNotContain("bad-label: ", text);
        Assert.Equal(blob, RoundTrip(blob));
    }

    [Fact]
    public void Value_omitted_from_a_preview_is_a_compile_error_not_an_empty_value()
    {
        var blob = FdtBlob.Write(CompileOk("/dts-v1/; / { big = [" + string.Concat(Enumerable.Repeat("00 ", 100)) + "]; small = <1>; };"));
        var text = DtsDecompiler.Decompile(blob, new DtsDecompileOptions { MaxInlineBytes = 64 });
        Assert.Contains(DtsDecompiler.OmittedMarker, text);
        var r = DtsCompiler.Compile(text, null);
        Assert.False(r.Success);
        Assert.Contains(Errors(r), m => m.Contains("left out"));

        // without a limit everything is written
        Assert.Equal(blob, RoundTrip(blob));
    }

    [Fact]
    public void Blob_read_write_round_trip_is_byte_identical()
    {
        var tree = CompileOk("/dts-v1/; / { a = \"x\"; n@1 { reg = <1>; b; }; };");
        var blob = FdtBlob.Write(tree);
        Assert.Equal(blob, FdtBlob.Write(FdtBlob.Read(blob)));
        Assert.Equal(Encoding.ASCII.GetBytes("x\0"), FdtBlob.Read(blob).Root.GetProperty("a")!.Value);
    }
}
