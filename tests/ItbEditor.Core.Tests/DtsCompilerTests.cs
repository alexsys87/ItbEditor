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

    [Fact]
    public void Blob_read_write_round_trip_is_byte_identical()
    {
        var tree = CompileOk("/dts-v1/; / { a = \"x\"; n@1 { reg = <1>; b; }; };");
        var blob = FdtBlob.Write(tree);
        Assert.Equal(blob, FdtBlob.Write(FdtBlob.Read(blob)));
        Assert.Equal(Encoding.ASCII.GetBytes("x\0"), FdtBlob.Read(blob).Root.GetProperty("a")!.Value);
    }
}
