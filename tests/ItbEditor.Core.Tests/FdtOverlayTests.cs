using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;

namespace ItbEditor.Core.Tests;

public class FdtOverlayTests
{
    private static FdtTree Load(string name) => FdtBlob.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", "overlay", name)));

    /// <summary>The tree in a form that ignores the strings table but keeps the order of nodes and properties.</summary>
    private static string Text(FdtTree t) => DtsDecompiler.Decompile(t, new DtsDecompileOptions { LabelsFromSymbols = false, ResolvePhandles = false, WriteTreeLabels = false });

    private static uint Phandle(FdtTree t, string path) => t.FindNode(path)!.GetU32("phandle")!.Value;

    [Fact]
    public void Same_result_as_fdtoverlay()
    {
        var result = FdtOverlay.Apply(Load("base.dtb"), Load("overlay.dtbo"));
        Assert.Equal(Text(Load("expected-overlay.dtb")), Text(result));

        // what the overlay did: label, path and alias targets, new nodes, references to base labels
        Assert.Equal("okay", result.FindNode("/soc/serial@1000")!.GetString("status"));
        Assert.NotNull(result.FindNode("/soc/serial@1000")!.GetProperty("via-alias"));
        Assert.Equal(Phandle(result, "/gpio-controller"), result.FindNode("/soc/i2c@2000/sensor@48")!.GetU32("interrupt-parent"));
        Assert.Equal(Phandle(result, "/soc/i2c@2000/eeprom@50"), result.FindNode("/soc/extra-node")!.GetU32("ref"));
        Assert.Equal("/soc/i2c@2000/eeprom@50", result.FindNode("/__symbols__")!.GetString("mine"));
        Assert.Equal("/soc/extra-node", result.FindNode("/__symbols__")!.GetString("extra"));
    }

    [Fact]
    public void Overlays_apply_in_sequence()
    {
        var result = FdtOverlay.Apply(Load("base.dtb"), [Load("overlay.dtbo"), Load("second.dtbo")]);
        Assert.Equal(Text(Load("expected-two.dtb")), Text(result));
    }

    [Fact]
    public void The_inputs_are_not_changed()
    {
        var baseTree = Load("base.dtb");
        var overlay = Load("overlay.dtbo");
        var before = (Text(baseTree), Text(overlay));
        FdtOverlay.Apply(baseTree, overlay);
        Assert.Equal(before, (Text(baseTree), Text(overlay)));
    }

    [Fact]
    public void A_base_node_keeps_its_phandle_like_current_libfdt()
    {
        var baseTree = Load("base.dtb");
        var result = FdtOverlay.Apply(baseTree, Load("conflict.dtbo"));
        uint baseEp = Phandle(baseTree, "/soc/serial@1000/port/endpoint");

        // the base endpoint keeps its phandle, so the base reference to it still works
        Assert.Equal(baseEp, Phandle(result, "/soc/serial@1000/port/endpoint"));
        Assert.Equal(baseEp, result.FindNode("/client/endpoint")!.GetU32("remote-endpoint"));
        // and the overlay's reference to "its" endpoint now uses the base phandle
        Assert.Equal(baseEp, result.FindNode("/soc/remote/endpoint")!.GetU32("remote-endpoint"));
        Assert.Equal(Phandle(result, "/soc/remote/endpoint"), result.FindNode("/soc/serial@1000/port/endpoint")!.GetU32("remote-endpoint"));
        var phandles = result.Root.DescendantsAndSelf().Select(n => n.GetU32("phandle")).Where(p => p != null).ToList();
        Assert.Equal(phandles.Count, phandles.Distinct().Count());
    }

    [Fact]
    public void Legacy_mode_reproduces_libfdt_1_7_0()
    {
        var result = FdtOverlay.Apply(Load("base.dtb"), [Load("conflict.dtbo")], preserveBasePhandles: false);
        Assert.Equal(Text(Load("expected-conflict-libfdt-1.7.0.dtb")), Text(result));
        // ...which broke the base reference: client points to a phandle nobody has any more
        var phandles = result.Root.DescendantsAndSelf().Select(n => n.GetU32("phandle")).ToHashSet();
        Assert.DoesNotContain(result.FindNode("/client/endpoint")!.GetU32("remote-endpoint"), phandles);
    }

    [Fact]
    public void Missing_label_in_the_base_is_reported()
    {
        var baseTree = Load("base.dtb");
        baseTree.Root.GetChild("__symbols__")!.RemoveProperty("gpio");
        var ex = Assert.Throws<FdtOverlayException>(() => FdtOverlay.Apply(baseTree, Load("overlay.dtbo")));
        Assert.Equal(FdtOverlayError.NotFound, ex.Error);
        Assert.Contains("'gpio'", ex.Message);

        baseTree.Root.RemoveChild(baseTree.Root.GetChild("__symbols__")!);
        ex = Assert.Throws<FdtOverlayException>(() => FdtOverlay.Apply(baseTree, Load("overlay.dtbo")));
        Assert.Contains("-@", ex.Message);
    }

    [Fact]
    public void Missing_target_is_reported()
    {
        var overlay = Load("overlay.dtbo");
        overlay.FindNode("/fragment@100")!.SetString("target-path", "/no/such/node");
        var ex = Assert.Throws<FdtOverlayException>(() => FdtOverlay.Apply(Load("base.dtb"), overlay));
        Assert.Contains("/no/such/node", ex.Message);

        overlay.FindNode("/fragment@100")!.SetString("target-path", "nosuchalias");
        Assert.Equal(FdtOverlayError.BadPath, Assert.Throws<FdtOverlayException>(() => FdtOverlay.Apply(Load("base.dtb"), overlay)).Error);
    }

    [Fact]
    public void Overlays_compiled_from_source_work_too()
    {
        static FdtTree Compile(string file, bool symbols)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Data", "overlay", file);
            var r = DtsCompiler.Compile(File.ReadAllText(path), path, new DtsCompileOptions { GenerateSymbols = symbols });
            Assert.True(r.Success, string.Join("\n", r.Diagnostics));
            return r.Tree!;
        }
        var result = FdtOverlay.Apply(Compile("base.dts", true), Compile("overlay.dtso", true));
        Assert.Equal(Text(Load("expected-overlay.dtb")), Text(result));
        Assert.True(FdtOverlay.IsOverlay(Compile("overlay.dtso", false)));
        Assert.False(FdtOverlay.IsOverlay(Compile("base.dts", true)));
    }

    [Fact]
    public void Result_round_trips_through_a_blob()
    {
        var result = FdtOverlay.Apply(Load("base.dtb"), Load("overlay.dtbo"));
        Assert.Equal(Text(result), Text(FdtBlob.Read(FdtBlob.Write(result))));
    }
}
