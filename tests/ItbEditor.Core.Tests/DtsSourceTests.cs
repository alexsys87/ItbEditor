using ItbEditor.Core.Dts;

namespace ItbEditor.Core.Tests;

public class DtsSourceTests
{
    private const string Board = """
        /dts-v1/;
        #include <dt-bindings/gpio/gpio.h>
        #define LED_PIN 7

        / {
        	model = "Test board";
        	compatible = "vendor,board";
        	#address-cells = <1>;
        	#size-cells = <1>;

        	/* a comment
        	   over two lines */
        	soc {
        		gpio0: gpio@1000 {
        			reg = <0x1000 0x100>;
        			gpio-controller;
        			#gpio-cells = <2>;
        		};
        		uart0: serial@2000 {
        			reg = <0x2000 0x100>;
        			status = "disabled";
        		};
        	};
        	leds {
        		led0 {
        			gpios = <&gpio0 LED_PIN GPIO_ACTIVE_HIGH>;
        		};
        	};
        };

        &uart0 {
        	status = "okay";
        	bt: bluetooth {
        		compatible = "vendor,bt";
        	};
        };
        """;

    private static DtsSourceModel Parse(string s) => DtsSourceModel.Parse(s);

    private static int At(string text, string marker, int delta = 0) => text.IndexOf(marker, StringComparison.Ordinal) + delta;

    [Fact]
    public void Structure_labels_references_and_directives()
    {
        var m = Parse(Board);
        Assert.True(m.HasVersionTag);
        Assert.Equal(2, m.TopNodes.Count);
        var root = m.TopNodes[0];
        Assert.Equal(DtsNodeKind.Root, root.Kind);
        Assert.Equal(["soc", "leds"], root.Children.Select(c => c.Name));
        Assert.Equal(["model", "compatible", "#address-cells", "#size-cells"], root.Properties.Select(p => p.Name));
        var gpio = root.Children[0].Children[0];
        Assert.Equal("gpio@1000", gpio.Name);
        Assert.Equal("gpio", gpio.BaseName);
        Assert.Equal("1000", gpio.UnitAddress);
        Assert.Equal("/soc/gpio@1000", gpio.SourcePath);
        Assert.Equal(["gpio0", "uart0", "bt"], m.Labels.Select(l => l.Name));

        var ov = m.TopNodes[1];
        Assert.Equal(DtsNodeKind.LabelOverride, ov.Kind);
        Assert.Equal("uart0", ov.Reference);
        Assert.Equal("&uart0/bluetooth", ov.Children[0].SourcePath);

        Assert.Equal([("gpio0", DtsReferenceRole.Value), ("uart0", DtsReferenceRole.Override)], m.References.Select(r => (r.Target, r.Role)));
        Assert.Equal("gpios", m.References[0].Property!.Name);

        var inc = Assert.Single(m.Includes);
        Assert.Equal("dt-bindings/gpio/gpio.h", inc.Path);
        Assert.True(inc.Angle);
        Assert.Equal("dt-bindings/gpio/gpio.h", Board.Substring(inc.PathSpan.Start, inc.PathSpan.Length));
        var macro = Assert.Single(m.Macros);
        Assert.Equal(("LED_PIN", "7"), (macro.Name, macro.Value));

        // #address-cells at the start of a line is a property, not a directive
        Assert.Contains(m.Tokens, t => t.Type == DtsTokenType.Word && m.TokenText(t) == "#address-cells");
    }

    [Fact]
    public void Queries_by_position()
    {
        var m = Parse(Board);
        Assert.Equal("serial@2000", m.NodeAt(At(Board, "status = \"disabled\""))!.Name);
        Assert.Equal("status", m.PropertyAt(At(Board, "\"disabled\"", 3))!.Name);
        Assert.Equal("gpio0", m.ReferenceAt(At(Board, "&gpio0", 3))!.Target);
        Assert.Equal("uart0", m.LabelAt(At(Board, "uart0:", 2))!.Name);
        Assert.Equal("led0", m.EnclosingNode(At(Board, "led0", 1))!.Name);
        Assert.Null(m.NodeAt(0));

        // matching brackets: the root's braces, and <> of a cell list
        int open = At(Board, "/ {", 2);
        var pair = m.MatchingBracket(open);
        Assert.NotNull(pair);
        Assert.Equal('}', Board[pair!.Value.Match]);
        Assert.Equal(m.TopNodes[0].CloseBrace, pair.Value.Match);
        int lt = At(Board, "<&gpio0");
        Assert.Equal('>', Board[m.MatchingBracket(lt)!.Value.Match]);
    }

    [Fact]
    public void Folding_regions_cover_node_bodies_and_long_comments()
    {
        var m = Parse(Board);
        Assert.Contains(m.FoldRegions, f => f.IsComment && Board[f.Start..f.End].StartsWith("/* a comment", StringComparison.Ordinal));
        var soc = m.TopNodes[0].Children[0];
        Assert.Contains(m.FoldRegions, f => !f.IsComment && f.Start == soc.OpenBrace && f.End == soc.CloseBrace + 1);
        // single-line bodies do not fold
        var m2 = Parse("/ { a { }; b { x; }; };");
        Assert.Empty(m2.FoldRegions);
    }

    [Fact]
    public void Broken_text_still_gives_a_structure()
    {
        // missing ';' after a property, an unclosed node, a stray token
        var text = "/ {\n\ta = <1>\n\tb = <2>;\n\tnode {\n\t\tc = \"x\";\n\t?? junk ;\n\tlast {\n";
        var m = Parse(text);
        var root = m.TopNodes[0];
        Assert.Equal(["a", "b"], root.Properties.Select(p => p.Name));
        Assert.Equal("node", root.Children[0].Name);
        Assert.Equal(-1, root.CloseBrace);
        Assert.Equal(text.Length, root.End);
        Assert.Equal("last", root.Children[0].Children.Last().Name);
        Assert.Equal("node", m.NodeAt(At(text, "c = "))!.Name);
    }

    [Fact]
    public void The_index_resolves_paths_through_includes_overrides_and_macros()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.File("include/dt-bindings"));
        File.WriteAllText(tmp.File("include/dt-bindings/ids.h"), "#define PMIC_SID 2\n#define BUS_LABEL i2c1\n#define GPIO_ACTIVE_LOW 1\n");
        File.WriteAllText(tmp.File("soc.dtsi"), "/ { soc { i2c1: i2c@100 { }; }; };\n");
        // included inside a node: its top-level nodes are children of that node
        File.WriteAllText(tmp.File("pmic.dtsi"), "pmic: pmic@PMIC_SID { regs: regulators { }; };\n");
        var text = """
            #include <dt-bindings/ids.h>
            #include "soc.dtsi"
            &BUS_LABEL {
            #include "pmic.dtsi"
            };
            """;
        var m = Parse(text);
        var o = new DtsCompileOptions();
        o.IncludePaths.Add(tmp.File("include"));
        var index = DtsSymbolIndex.Build(m, tmp.File("board.dts"), o);
        Assert.Empty(index.Missing);
        Assert.Equal(3, index.Files.Count);
        Assert.Equal("/soc/i2c@100", index.ResolvePath(index.FindLabel("i2c1")!.Definition.Node));
        Assert.Equal("/soc/i2c@100", index.ResolvePath(m.TopNodes[0])); // &BUS_LABEL is &i2c1
        Assert.Equal("/soc/i2c@100/pmic@2/regulators", index.ResolvePath(index.FindLabel("regs")!.Definition.Node));
        Assert.Equal(tmp.File("pmic.dtsi"), index.FindLabel("pmic")!.File);
        Assert.Equal("1", index.FindMacro("GPIO_ACTIVE_LOW")!.Macro.Value);
        Assert.Contains(index.AllNodePaths(), p => p.Path == "/soc/i2c@100/pmic@2");
    }

    [Fact]
    public void Overlays_number_their_fragments_like_dtc()
    {
        var text = """
            /dts-v1/;
            /plugin/;
            &{/} { a { }; };
            &uart { mine: dev { }; };
            &mine { more { }; };
            &spi { x: y { }; };
            """;
        var m = Parse(text);
        var index = DtsSymbolIndex.Build(m, null);
        Assert.True(index.IsPlugin);
        Assert.Equal("/fragment@0/__overlay__/a", index.ResolvePath(m.TopNodes[0].Children[0]));
        Assert.Equal("/fragment@1/__overlay__/dev", index.ResolvePath(index.FindLabel("mine")!.Definition.Node));
        // a label the overlay defined before is merged, not a fragment
        Assert.Equal("/fragment@1/__overlay__/dev/more", index.ResolvePath(m.TopNodes[2].Children[0]));
        Assert.Equal("/fragment@2/__overlay__/y", index.ResolvePath(index.FindLabel("x")!.Definition.Node));
    }

    // ------------------------------------------------------------------ completion

    private static DtsCompletionResult? Complete(string textWithCaret, DtsSymbolIndex? index = null, DtsCompileOptions? o = null, string? path = null)
    {
        int caret = textWithCaret.IndexOf('|');
        var text = textWithCaret.Remove(caret, 1);
        var m = Parse(text);
        return DtsLanguage.Complete(m, caret, index ?? DtsSymbolIndex.Build(m, path, o), o, path);
    }

    [Fact]
    public void Completes_labels_after_an_ampersand()
    {
        var r = Complete("/ { a: x { }; bb: y { }; z { p = <&b|>; }; };");
        Assert.NotNull(r);
        Assert.Equal("b", r!.Prefix);
        Assert.Contains(r.Items, i => i.Text == "bb" && i.Kind == DtsCompletionKind.Label && i.Detail == "/y");
        Assert.Contains(r.Items, i => i.Text == "a");

        var paths = Complete("/ { a { b { }; }; c { p = &{/a|}; }; };");
        Assert.Contains(paths!.Items, i => i.Text == "/a/b" && i.InsertText == "/a/b}");
    }

    [Fact]
    public void Completes_property_names_and_nodes_at_the_start_of_a_statement()
    {
        var r = Complete("/ {\n\tnode {\n\t\tstat|\n\t};\n};");
        Assert.NotNull(r);
        Assert.Equal("stat", r!.Prefix);
        Assert.Contains(r.Items, i => i.Text == "status" && i.Kind == DtsCompletionKind.Property && i.Detail!.Contains("okay", StringComparison.Ordinal));
        Assert.Contains(r.Items, i => i.Text == "/delete-property/");
        // properties already in the node are not offered again
        var r2 = Complete("/ {\n\tnode {\n\t\treg = <1>;\n\t\t|\n\t};\n};");
        Assert.DoesNotContain(r2!.Items, i => i.Text == "reg");
        // not in the middle of a value or after a name
        Assert.Null(Complete("/ { node { reg = <1 |2>; }; };")?.Items.FirstOrDefault(i => i.Kind == DtsCompletionKind.Property));
        // a FIT source gets the FIT properties first
        var its = Complete("/ { images { kernel { |\n }; }; };", path: "image.its");
        Assert.Contains(its!.Items, i => i.Text == "compression");
    }

    [Fact]
    public void Completes_values_macros_keywords_directives_and_includes()
    {
        var status = Complete("/ { n { status = \"o|\"; }; };");
        Assert.Equal("o", status!.Prefix);
        Assert.Contains(status.Items, i => i.Text == "okay");
        var quoted = Complete("/ { n { status = |; }; };");
        Assert.Contains(quoted!.Items, i => i.Text == "\"disabled\"");
        // a finished value: nothing more to offer until ',' or ';'
        Assert.Null(Complete("/ { n { status = \"okay\"|\n }; };"));
        Assert.Null(Complete("/ { n { status = \"okay\"|x\n }; };"));
        Assert.Null(Complete("/ { n { status = \"okay\" /* c */ |\n }; };"));
        Assert.Contains(Complete("/ { n { status = /* c */ ok|\n }; };")!.Items, i => i.Text == "\"okay\"");
        var algo = Complete("/ { images { k { hash-1 { algo = \"|\"; }; signature-1 { algo = \"x\"; }; }; }; };");
        Assert.Contains(algo!.Items, i => i.Text == "sha256");
        var type = Complete("/ { images { k { type = \"|\"; }; }; };", path: "a.its");
        Assert.Contains(type!.Items, i => i.Text == "flat_dt");

        var macros = Complete("#define LED_PIN 7\n/ { lbl: x { }; n { gpios = <&lbl LED|>; }; };");
        Assert.Contains(macros!.Items, i => i.Text == "LED_PIN" && i.Kind == DtsCompletionKind.Macro && i.Detail == "7");
        Assert.Contains(macros.Items, i => i.Text == "&lbl");

        var kw = Complete("/dts-v1/;\n/ { n { /del| }; };");
        Assert.Equal("/del", kw!.Prefix);
        Assert.Contains(kw.Items, i => i.Text == "/delete-node/");
        Assert.DoesNotContain(kw.Items, i => i.Text == "/bits/");
        Assert.Contains(Complete("/ { n { p = /b|; }; };")!.Items, i => i.Text == "/bits/");

        var dir = Complete("#inc|");
        Assert.Contains(dir!.Items, i => i.Text == "#include");
        Assert.Contains(Complete("# if|")!.Items, i => i.Text == "ifdef"); // already a directive
        Assert.Contains(Complete("/ { n {\n\t#addr|\n}; };")!.Items, i => i.Text == "#address-cells");

        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.File("include/dt-bindings/gpio"));
        File.WriteAllText(tmp.File("include/dt-bindings/gpio/gpio.h"), "");
        File.WriteAllText(tmp.File("board-common.dtsi"), "");
        var o = new DtsCompileOptions();
        o.IncludePaths.Add(tmp.File("include"));
        var angle = Complete("#include <dt-bindings/g|>", o: o, path: tmp.File("board.dts"));
        Assert.Equal("g", angle!.Prefix);
        Assert.Contains(angle.Items, i => i.Text == "gpio/" && i.Kind == DtsCompletionKind.Folder);
        var quote = Complete("#include \"bo|\"", o: o, path: tmp.File("board.dts"));
        Assert.Contains(quote!.Items, i => i.Text == "board-common.dtsi" && i.Kind == DtsCompletionKind.File);

        Assert.Null(Complete("/ { /* stat| */ };"));
    }

    [Fact]
    public void Top_level_offers_root_overrides_and_keywords()
    {
        var r = Complete("/dts-v1/;\n/ { u: x { }; };\n|");
        Assert.Contains(r!.Items, i => i.Text == "&u" && i.Kind == DtsCompletionKind.Label);
        Assert.Contains(r.Items, i => i.Text == "/plugin/;");
    }

    // ------------------------------------------------------------------ navigation and hover

    [Fact]
    public void Definitions_occurrences_and_hover()
    {
        using var tmp = new TempDir();
        File.WriteAllText(tmp.File("base.dtsi"), "#define IRQ_NUM 5\n/ {\n\tintc: interrupt-controller@0 {\n\t\treg = <0 4>;\n\t};\n};\n");
        var text = "#include \"base.dtsi\"\n/ { dev { interrupt-parent = <&intc>; interrupts = <IRQ_NUM>; }; };\n&intc { status = \"okay\"; };\n";
        var m = Parse(text);
        var index = DtsSymbolIndex.Build(m, tmp.File("board.dts"));

        var def = DtsLanguage.FindDefinition(m, At(text, "&intc>", 2), index);
        Assert.Equal(tmp.File("base.dtsi"), def!.File);
        Assert.Equal("intc", File.ReadAllText(tmp.File("base.dtsi")).Substring(def.Offset, def.Length));
        var macro = DtsLanguage.FindDefinition(m, At(text, "IRQ_NUM>", 2), index);
        Assert.Equal(tmp.File("base.dtsi"), macro!.File);
        var file = DtsLanguage.FindDefinition(m, At(text, "base.dtsi", 1), index);
        Assert.Equal((tmp.File("base.dtsi"), 0), (file!.File, file.Offset));

        Assert.Equal("intc", DtsLanguage.LabelAt(m, At(text, "&intc {", 2)));
        Assert.Equal(2, DtsLanguage.FindOccurrences(m, "intc").Count);

        var hover = DtsLanguage.Hover(m, At(text, "&intc>", 2), index);
        Assert.Contains("/interrupt-controller@0", hover);
        Assert.Contains("base.dtsi:3", hover);
        Assert.Contains("reg = <0 4>;", hover);
        Assert.Contains("#define IRQ_NUM 5", DtsLanguage.Hover(m, At(text, "IRQ_NUM>", 1), index));
        Assert.Contains("interrupt controller", DtsLanguage.Hover(m, At(text, "interrupt-parent", 2), index));
        Assert.Contains("undefined label", DtsLanguage.Hover(Parse("/ { p = <&nope>; };"), 10));
    }
}
