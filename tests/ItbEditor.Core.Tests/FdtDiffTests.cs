using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Tests;

public class FdtDiffTests
{
    private static FdtTree Tree(string source)
    {
        var r = DtsCompiler.Compile(source, null);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        return r.Tree!;
    }

    [Fact]
    public void Identical_trees_have_no_differences()
    {
        var a = Tree("/dts-v1/; / { a = <1>; n { b = \"x\"; }; };");
        Assert.Empty(FdtDiff.Compare(a, a.Clone()));
        Assert.Empty(FdtDiff.Compare(a, FdtBlob.Read(FdtBlob.Write(a))));
    }

    [Fact]
    public void Order_of_nodes_and_properties_is_not_a_difference()
    {
        var a = Tree("/dts-v1/; / { a = <1>; b = <2>; n1 { }; n2 { x; }; };");
        var b = Tree("/dts-v1/; / { b = <2>; a = <1>; n2 { x; }; n1 { }; };");
        Assert.Empty(FdtDiff.Compare(a, b));
    }

    [Fact]
    public void Reports_added_removed_and_changed_items()
    {
        var a = Tree("""
            /dts-v1/;
            / {
                model = "old";
                gone = <1>;
                soc { uart@1000 { status = "okay"; }; old-node { x = <1>; y; }; };
            };
            """);
        var b = Tree("""
            /dts-v1/;
            / {
                model = "new";
                added = [01 02];
                soc { uart@1000 { status = "disabled"; }; new-node { }; };
            };
            """);
        var d = FdtDiff.Compare(a, b);
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.PropertyChanged, Path: "/", Property: "model", LeftText: "\"old\"", RightText: "\"new\"" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.PropertyRemoved, Path: "/", Property: "gone", LeftText: "<0x01>" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.PropertyAdded, Path: "/", Property: "added", RightText: "[01 02]" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.PropertyChanged, Path: "/soc/uart@1000", Property: "status" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.NodeRemoved, Path: "/soc/old-node", LeftText: "2 properties" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.NodeAdded, Path: "/soc/new-node" });
        Assert.Equal(6, d.Count);
        Assert.Contains("~ /soc/uart@1000 : status", FdtDiff.Report(d, "a", "b"));
    }

    [Fact]
    public void Header_differences_are_reported()
    {
        var a = Tree("/dts-v1/; /memreserve/ 0x1000 0x100; / { };");
        var b = Tree("/dts-v1/; / { };");
        b.BootCpuId = 1;
        var d = FdtDiff.Compare(a, b);
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.HeaderChanged, Property: "/memreserve/", LeftText: "0x1000 0x100", RightText: "" });
        Assert.Contains(d, e => e is { Kind: FdtDiffKind.HeaderChanged, Property: "boot_cpuid_phys" });
    }

    [Fact]
    public void Phandles_can_be_ignored()
    {
        var a = Tree("/dts-v1/; / { n { phandle = <1>; }; };");
        var b = Tree("/dts-v1/; / { n { phandle = <2>; }; };");
        Assert.Single(FdtDiff.Compare(a, b));
        Assert.Empty(FdtDiff.Compare(a, b, new FdtDiffOptions { IgnorePhandles = true }));
    }

    [Fact]
    public void Duplicate_names_in_a_malformed_tree_do_not_throw()
    {
        var a = Tree("/dts-v1/; / { n { }; };");
        var b = a.Clone();
        b.Root.Children.Add(new FdtNode("n"));
        b.Root.Properties.Add(new FdtProperty("p", [1]));
        b.Root.Properties.Add(new FdtProperty("p", [2]));
        Assert.Contains(FdtDiff.Compare(a, b), e => e is { Kind: FdtDiffKind.PropertyAdded, Property: "p" });
        FdtDiff.Compare(b, a);
    }

    [Fact]
    public void Long_values_are_shown_as_size_and_hash()
    {
        var p = new FdtProperty("data", new byte[10_000]);
        Assert.StartsWith("10", FdtDiff.Format(p));
        Assert.Contains("sha256", FdtDiff.Format(p));
    }

    private static FitImage Fit(string model, string compression)
    {
        var dtb = FdtBlob.Write(Tree($"/dts-v1/; / {{ model = \"{model}\"; cpus {{ }}; }};"));
        var fit = FitImage.CreateNew("test");
        fit.AddImage("kernel-1", "k", "kernel", "arm64", "linux", "none", [1, 2, 3, 4]);
        fit.AddImage("fdt-1", "f", "flat_dt", "arm64", "", compression, Compression.Compress(compression, dtb));
        fit.AddConfiguration("conf-1", "c", "kernel-1", "fdt-1");
        return fit;
    }

    [Theory]
    [InlineData("none")]
    [InlineData("gzip")]
    [InlineData("lz4")]
    public void Embedded_device_trees_are_compared_node_by_node(string compression)
    {
        var d = FdtDiff.Compare(Fit("board A", compression).Tree, Fit("board B", compression).Tree);
        var e = Assert.Single(d, x => x.Property == "model");
        Assert.Equal("/images/fdt-1/data:/", e.Path);
        Assert.Equal("\"board A\"", e.LeftText);
        // the hash nodes of the image differ too, as they should
        Assert.Contains(d, x => x.Path.StartsWith("/images/fdt-1/hash", StringComparison.Ordinal));

        var raw = FdtDiff.Compare(Fit("board A", compression).Tree, Fit("board B", compression).Tree, new FdtDiffOptions { ExpandEmbeddedDtbs = false });
        Assert.Contains(raw, x => x is { Path: "/images/fdt-1", Property: "data" });
    }

    [Fact]
    public void Fit_with_external_data_equals_the_embedded_layout()
    {
        var fit = Fit("board", "none");
        var embedded = FitImage.Load(fit.Save(new FitSaveOptions { Timestamp = 1 }));
        var external = FitImage.Load(fit.Save(new FitSaveOptions { Timestamp = 1, Layout = FitDataLayout.External }));
        Assert.Empty(FdtDiff.Compare(embedded.Tree, external.Tree));
    }
}
