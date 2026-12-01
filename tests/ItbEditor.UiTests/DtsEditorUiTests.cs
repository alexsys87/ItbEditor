using System.IO;
using System.Windows;
using System.Windows.Media;
using ItbEditor.Controls;
using ItbEditor.Services;
using ItbEditor.Views;

namespace ItbEditor.UiTests;

/// <summary>
/// The DTS editor in the running application: highlighting, folding, outline, live check, completion,
/// navigation and line commands. Pictures of the editor go to ITBEDITOR_UI_SCREENSHOTS.
/// </summary>
public class DtsEditorUiTests
{
    private const string Board = """
        // SPDX-License-Identifier: GPL-2.0
        /dts-v1/;

        #include <dt-bindings/gpio/gpio.h>
        #include "soc.dtsi"

        / {
        	model = "ITB Editor test board";
        	compatible = "vendor,test-board", "vendor,test-soc";

        	chosen {
        		stdout-path = "serial0:115200n8";
        	};

        	aliases {
        		serial0 = &uart0;
        	};

        	leds {
        		compatible = "gpio-leds";

        		led-status {
        			label = "status";
        			gpios = <&gpio0 7 GPIO_ACTIVE_HIGH>;
        			linux,default-trigger = "heartbeat";
        		};
        	};

        	/* a unit address without reg:
        	   dtc warns about it */
        	regulator@1 {
        		compatible = "regulator-fixed";
        	};
        };

        &uart0 {
        	status = "okay";
        };

        &i2c1 {
        	status = "okay";

        	eeprom@50 {
        		compatible = "atmel,24c02";
        		reg = <0x50>;
        	};
        };
        """;

    private const string Soc = """
        / {
        	#address-cells = <1>;
        	#size-cells = <1>;

        	soc {
        		compatible = "simple-bus";
        		#address-cells = <1>;
        		#size-cells = <1>;
        		ranges;

        		gpio0: gpio@1000 {
        			compatible = "vendor,gpio";
        			reg = <0x1000 0x100>;
        			gpio-controller;
        			#gpio-cells = <2>;
        		};

        		uart0: serial@2000 {
        			compatible = "ns16550a";
        			reg = <0x2000 0x100>;
        			status = "disabled";
        		};

        		i2c1: i2c@3000 {
        			compatible = "vendor,i2c";
        			reg = <0x3000 0x100>;
        			#address-cells = <1>;
        			#size-cells = <0>;
        			status = "disabled";
        		};
        	};
        };
        """;

    private static string BoardPath => Path.Combine(UiHost.WorkDir, "board.dts");

    private static void WriteFiles()
    {
        Directory.CreateDirectory(Path.Combine(UiHost.WorkDir, "include", "dt-bindings", "gpio"));
        File.WriteAllText(Path.Combine(UiHost.WorkDir, "include", "dt-bindings", "gpio", "gpio.h"), "#define GPIO_ACTIVE_HIGH 0\n#define GPIO_ACTIVE_LOW 1\n");
        File.WriteAllText(Path.Combine(UiHost.WorkDir, "soc.dtsi"), Soc);
        File.WriteAllText(BoardPath, Board);
    }

    /// <summary>Opens board.dts in the editor page and waits for the parse and the live check.</summary>
    private static async Task<DtsEditorView> OpenBoard()
    {
        WriteFiles();
        var w = UiHost.Window;
        var page = w.DtsPage;
        page.MarkClean();
        w.Navigate("Dts");
        Assert.True(await page.OpenFileAsync(BoardPath));
        Assert.True(await UiHost.Until(() => page.Code.FoldingCount > 0 && page.LiveText.Text.Length > 0));
        return page;
    }

    private static int Offset(CodeEditor code, string marker, int delta = 0)
    {
        int i = code.Text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(i >= 0, marker);
        return i + delta;
    }

    [Fact]
    public void Opens_a_source_with_folding_outline_live_check_and_help() => UiHost.Run(async () =>
    {
        var page = await OpenBoard();
        var code = page.Code;
        Assert.Equal(BoardPath, page.FilePath);
        Assert.True(code.FoldingCount >= 8, $"foldings: {code.FoldingCount}");

        // the live check underlines dtc's warning on regulator@1
        Assert.Contains("⚠ 1", page.LiveText.Text);
        Assert.True(code.MarkerCount >= 1);
        var warning = code.HoverText(Offset(code, "regulator@1", 2));
        Assert.Contains("unit_address_vs_reg", warning);

        // help: a reference shows the node it points to, from the included file
        var help = code.HoverText(Offset(code, "&gpio0", 2));
        Assert.Contains("/soc/gpio@1000", help);
        Assert.Contains("soc.dtsi", help);
        Assert.Contains("#define GPIO_ACTIVE_HIGH 0", code.HoverText(Offset(code, "GPIO_ACTIVE_HIGH", 3)));

        // the outline lists the root and the two overrides with their children
        Assert.True(page.OutlinePanel.Visibility == Visibility.Visible);
        var items = page.OutlineTree.Items.Cast<OutlineItem>().ToList();
        Assert.Equal(["/", "&uart0", "&i2c1"], items.Select(i => i.Name));
        Assert.Contains(items[0].Children, c => c.Name == "leds");

        // the caret selects its node in the outline, the bracket next to it is matched
        code.GoToOffset(Offset(code, "label = \"status\""));
        await UiHost.Idle(200);
        Assert.Contains(items.SelectMany(Flatten), i => i.IsSelected && i.Name == "led-status");
        code.CaretOffset = Offset(code, "led-status {", "led-status ".Length);
        await UiHost.Idle(100);
        Assert.NotNull(code.HighlightedBrackets);
        // the label under the caret is highlighted where it is used
        code.CaretOffset = Offset(code, "&uart0;", 2);
        await UiHost.Idle(100);
        Assert.Equal(2, code.OccurrenceCount);

        // F8: to the warning; the footer shows the full path of the node under the caret
        Assert.True(code.GoToNextDiagnostic());
        Assert.Equal("regulator@1", code.SelectedText);
        code.GoToOffset(Offset(code, "compatible = \"atmel,24c02\""));
        await UiHost.Idle(200);
        Assert.Equal("/soc/i2c@3000/eeprom@50", page.NodePathText.Text);

        UiHost.Screenshot(UiHost.Window, "1-editor-dark");
        code.FoldAll(true);
        await UiHost.Idle(200);
        Assert.True(code.FoldedCount > 0);
        UiHost.Screenshot(UiHost.Window, "2-editor-folded");
        code.FoldAll(false);
    });

    private static IEnumerable<OutlineItem> Flatten(OutlineItem i) => i.Children.SelectMany(Flatten).Prepend(i);

    [Fact]
    public void Completion_offers_labels_properties_values_and_macros() => UiHost.Run(async () =>
    {
        var page = await OpenBoard();
        var code = page.Code;
        var doc = code.TextEditor.Document;

        // a new property in the eeprom node
        int at = Offset(code, "reg = <0x50>;", "reg = <0x50>;".Length);
        doc.Insert(at, "\r\n\t\tpin");
        code.CaretOffset = at + "\r\n\t\tpin".Length;
        code.ShowCompletion();
        Assert.NotNull(code.CompletionWindow);
        Assert.Contains("status", code.CompletionTexts);
        Assert.Contains("pinctrl-0", code.CompletionTexts);
        Assert.DoesNotContain("compatible", code.CompletionTexts); // the node has it already
        await UiHost.Idle(300);
        UiHost.Screenshot((FrameworkElement)code.CompletionWindow!.Content, "3-completion-properties");
        UiHost.Screenshot(UiHost.Window, "3-completion-properties-window");
        code.CompletionWindow!.Close();
        // a prefix nothing fits: no empty list
        doc.Replace(at + 4, 3, "zzq");
        code.CaretOffset = at + 7;
        code.ShowCompletion();
        Assert.Null(code.CompletionWindow);
        doc.Replace(at + 4, 3, "page");
        code.CaretOffset = at + 8;

        // typing "&" opens the labels, from the included file too
        int pos = code.CaretOffset;
        doc.Insert(pos, " = <");
        code.CaretOffset = pos + 4;
        code.TextEditor.TextArea.PerformTextInput("&");
        Assert.True(await UiHost.Until(() => code.CompletionWindow != null, 3000));
        Assert.Contains("gpio0", code.CompletionTexts);
        Assert.Contains("i2c1", code.CompletionTexts);
        await UiHost.Idle(200);
        UiHost.Screenshot(UiHost.Window, "4-completion-labels-window");
        UiHost.Screenshot((FrameworkElement)code.CompletionWindow!.Content, "4-completion-labels");
        code.CompletionWindow!.CompletionList.SelectItem("gpio0");
        code.CompletionWindow!.CompletionList.RequestInsertion(EventArgs.Empty);
        await UiHost.Idle(100);
        Assert.Contains("page = <&gpio0", code.Text);

        // macros of the included dt-bindings header inside a cell list
        foreach (var c in " 1 GP") code.TextEditor.TextArea.PerformTextInput(c.ToString());
        Assert.True(await UiHost.Until(() => code.CompletionWindow != null, 3000));
        Assert.Contains("GPIO_ACTIVE_LOW", code.CompletionTexts);
        code.CompletionWindow!.Close();

        // values of status
        at = Offset(code, "status = \"okay\"", "status = \"".Length);
        code.CaretOffset = at;
        code.ShowCompletion();
        Assert.Contains("disabled", code.CompletionTexts);
        code.CompletionWindow?.Close();
        page.MarkClean();
    });

    [Fact]
    public void Go_to_definition_in_the_file_and_in_an_included_file_and_back() => UiHost.Run(async () =>
    {
        var page = await OpenBoard();
        var code = page.Code;

        // a label of this file: none; of soc.dtsi: opens it
        code.CaretOffset = Offset(code, "&gpio0", 2);
        code.GoToDefinition();
        Assert.True(await UiHost.Until(() => page.FilePath?.EndsWith("soc.dtsi", StringComparison.Ordinal) == true, 5000));
        Assert.Equal("gpio0", code.Text.Substring(code.CaretOffset - "gpio0".Length, "gpio0".Length));
        // a .dtsi alone: only syntax errors count, the rest comes from the board
        Assert.True(await UiHost.Until(() => page.LiveText.Text.StartsWith('✔'), 5000), page.LiveText.Text);
        Assert.Equal(0, code.MarkerCount);
        await UiHost.Idle(300);
        UiHost.Screenshot(UiHost.Window, "5-definition-in-dtsi");

        // back (Alt+Left) to board.dts, where the jump started
        code.GoBack();
        Assert.True(await UiHost.Until(() => page.FilePath == BoardPath, 5000));
        Assert.Equal(Offset(code, "&gpio0", 2), code.CaretOffset);

        // within the file: a path reference
        code.TextEditor.Document.Insert(Offset(code, "compatible = \"gpio-leds\";", "compatible = \"gpio-leds\";".Length), "\r\n\t\tother = <&{/leds/led-status}>;");
        code.CaretOffset = Offset(code, "&{/leds", 4);
        code.GoToDefinition();
        await UiHost.Idle(100);
        Assert.Equal("led-status", code.SelectedText);
        page.MarkClean();
    });

    [Fact]
    public void Line_commands_and_braces() => UiHost.Run(async () =>
    {
        var page = await OpenBoard();
        var code = page.Code;
        var doc = code.TextEditor.Document;

        code.CaretOffset = Offset(code, "linux,default-trigger");
        code.ToggleComment();
        Assert.Contains("// linux,default-trigger", code.Text);
        code.ToggleComment();
        Assert.DoesNotContain("// linux,default-trigger", code.Text);

        code.DuplicateLines();
        Assert.Equal(2, code.Text.Split("linux,default-trigger").Length - 1);
        code.DeleteLines();
        Assert.Equal(1, code.Text.Split("linux,default-trigger").Length - 1);

        code.CaretOffset = Offset(code, "label = \"status\"");
        code.MoveLines(1);
        Assert.True(Offset(code, "gpios = <&gpio0") < Offset(code, "label = \"status\""));
        code.MoveLines(-1);
        Assert.True(Offset(code, "gpios = <&gpio0") > Offset(code, "label = \"status\""));

        // Enter after "{" of a new node closes it on its own line
        int at = Offset(code, "\tleds {");
        doc.Insert(at, "\tbuttons {\r\n");
        code.CaretOffset = at + "\tbuttons {".Length;
        code.InsertNewLine();
        Assert.Contains("\tbuttons {\r\n\t\t\r\n\t};\r\n\tleds {", code.Text);
        code.TextEditor.TextArea.PerformTextInput("debounce-interval = <10>;");
        await UiHost.Idle(700);
        Assert.Contains(page.OutlineTree.Items.Cast<OutlineItem>().SelectMany(Flatten), i => i.Name == "buttons");
        page.MarkClean();
    });

    [Fact]
    public void A_large_source_stays_fast_while_typing() => UiHost.Run(async () =>
    {
        WriteFiles();
        string Source(int count)
        {
            var sb = new System.Text.StringBuilder("/dts-v1/;\n\n/ {\n\t#address-cells = <1>;\n\t#size-cells = <1>;\n\n\tsoc {\n\t\tcompatible = \"simple-bus\";\n\t\t#address-cells = <1>;\n\t\t#size-cells = <1>;\n\t\tranges;\n");
            for (int i = 0; i < count; i++)
                sb.Append($"\n\t\tdev{i}: device@{0x10000 + i * 0x100:x} {{\n\t\t\tcompatible = \"vendor,device\";\n\t\t\treg = <0x{0x10000 + i * 0x100:x} 0x100>;\n\t\t\tclocks = <&dev{Math.Max(0, i - 1)} 0>;\n\t\t\t/* device {i} */\n\t\t\tstatus = \"okay\";\n\t\t}};\n");
            sb.Append("\t};\n};\n");
            return sb.ToString();
        }
        var big = Path.Combine(UiHost.WorkDir, "big.dts");
        File.WriteAllText(big, Source(2000));
        var small = Path.Combine(UiHost.WorkDir, "small.dts");
        File.WriteAllText(small, Source(4));

        var page = UiHost.Window.DtsPage;
        page.MarkClean();
        UiHost.Window.Navigate("Dts");

        // the same typing in a small file: what the machine itself costs per key
        async Task<TimeSpan> TypeInTheMiddle(CodeEditor editor)
        {
            editor.GoToOffset(editor.Text.IndexOf("status = \"okay\";", editor.Text.Length / 2, StringComparison.Ordinal));
            var t = System.Diagnostics.Stopwatch.StartNew();
            foreach (var c in "label = \"typed\";\r")
            {
                editor.TextEditor.TextArea.PerformTextInput(c.ToString());
                await UiHost.Idle(0);
            }
            editor.CompletionWindow?.Close();
            return t.Elapsed;
        }
        Assert.True(await page.OpenFileAsync(small));
        await UiHost.Idle(500);
        var baseline = await TypeInTheMiddle(page.Code);
        page.MarkClean();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await page.OpenFileAsync(big));
        var loadTime = sw.Elapsed;
        Assert.True(await UiHost.Until(() => page.Code.FoldingCount > 2000, 20000));
        var openTime = sw.Elapsed;
        await UiHost.Idle(0);
        var outlineTime = sw.Elapsed;
        var code = page.Code;
        Assert.True(code.LineCount > 16000);

        // typing in the middle: every key, with the editor (completion lists included) running in between
        var typing = await TypeInTheMiddle(code);
        Assert.Contains("\t\t\tlabel = \"typed\";\n\t\t\tstatus = \"okay\";", code.Text.Replace("\r\n", "\n"));
        Assert.True(typing < TimeSpan.FromSeconds(3), $"typing 17 characters took {typing.TotalMilliseconds:F0} ms");

        // completion with 2000 labels in a value, on a new line after "status"
        code.GoToOffset(code.TextEditor.Document.GetLineByOffset(code.CaretOffset).EndOffset);
        foreach (var c in "\rresets = <") code.TextEditor.TextArea.PerformTextInput(c.ToString());
        await UiHost.Idle(0);
        code.CompletionWindow?.Close();
        sw.Restart();
        code.TextEditor.TextArea.PerformTextInput("&");
        Assert.True(await UiHost.Until(() => code.CompletionWindow != null, 5000), "no completion after '&'");
        var completion = sw.Elapsed;
        Assert.True(code.CompletionTexts.Count >= 2000, $"{code.CompletionTexts.Count} items: {string.Join(", ", code.CompletionTexts.Take(5))}");
        code.CompletionWindow!.Close();
        Assert.True(completion < TimeSpan.FromSeconds(3), $"completion took {completion.TotalMilliseconds:F0} ms");
        // a block comment opened in the middle colors the lines below; closing it again restores them
        int line = code.TextEditor.Document.GetLineByOffset(code.CaretOffset).LineNumber;
        Assert.False(code.LineStartsInComment(line + 3));
        code.TextEditor.Document.Insert(code.TextEditor.Document.GetLineByNumber(line).Offset, "/*");
        await UiHost.Idle(0);
        Assert.True(code.LineStartsInComment(line + 3));
        Assert.True(code.LineStartsInComment(line + 1));
        code.TextEditor.Document.Remove(code.TextEditor.Document.GetLineByNumber(line).Offset, 2);
        await UiHost.Idle(0);
        Assert.False(code.LineStartsInComment(line + 3));
        Assert.False(code.LineStartsInComment(code.LineCount));

        Console.WriteLine($"big file: open {openTime.TotalMilliseconds:F0} ms (text {loadTime.TotalMilliseconds:F0} ms, outline drawn {outlineTime.TotalMilliseconds:F0} ms), typing {typing.TotalMilliseconds:F0} ms (small file {baseline.TotalMilliseconds:F0} ms), completion {completion.TotalMilliseconds:F0} ms");
        var times = Environment.GetEnvironmentVariable("ITBEDITOR_UI_SCREENSHOTS");
        if (!string.IsNullOrEmpty(times))
            File.WriteAllText(Path.Combine(times, "timings.txt"), $"open {openTime.TotalMilliseconds:F0} ms (text loaded {loadTime.TotalMilliseconds:F0} ms, outline drawn {outlineTime.TotalMilliseconds:F0} ms); typing 17 chars {typing.TotalMilliseconds:F0} ms (the same in a 45-line file {baseline.TotalMilliseconds:F0} ms); completion {completion.TotalMilliseconds:F0} ms\n");
        page.MarkClean();
    });

    [Fact]
    public void Light_theme_and_an_its_source() => UiHost.Run(async () =>
    {
        var page = await OpenBoard();
        ThemeService.Apply("Light");
        await UiHost.Idle(300);
        UiHost.Screenshot(UiHost.Window, "6-editor-light");
        ThemeService.Apply("Dark");

        var its = Path.Combine(UiHost.WorkDir, "image.its");
        File.WriteAllText(its, "/dts-v1/;\n/ {\n\tdescription = \"x\";\n\t#address-cells = <1>;\n\timages {\n\t\tkernel-1 {\n\t\t\tdata = /incbin/(\"Image.gz\");\n\t\t\ttype = \"kernel\";\n\t\t\tcomp\n\t\t};\n\t};\n};\n");
        Assert.True(await page.OpenFileAsync(its));
        var code = page.Code;
        code.CaretOffset = Offset(code, "comp", 4);
        code.ShowCompletion();
        Assert.Contains("compression", code.CompletionTexts);
        code.CompletionWindow?.Close();
        code.CaretOffset = Offset(code, "\"kernel\"", 1);
        code.ShowCompletion();
        Assert.Contains("flat_dt", code.CompletionTexts);
        code.CompletionWindow?.Close();
        await UiHost.Idle(1500);
        // the missing data file is an error of the live check
        Assert.Contains("✖", page.LiveText.Text);
        page.MarkClean();
    });
}
