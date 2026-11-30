using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Tests;

public class LegacyUImageTests
{
    private static byte[] MultiImage(params byte[][] parts) => new LegacyUImage
    {
        Name = "multi",
        Type = LegacyUImage.TypeMulti,
        Data = LegacyUImage.BuildMultiData(parts),
    }.Build();

    [Fact]
    public void Multi_image_round_trips()
    {
        var blob = MultiImage([1, 2, 3], [4, 5, 6, 7, 8], [9]);
        var img = LegacyUImage.Parse(blob);
        Assert.True(img.HeaderCrcValid);
        Assert.True(img.DataCrcValid);
        var parts = img.GetParts();
        Assert.Equal(3, parts.Count);
        Assert.Equal(new byte[] { 4, 5, 6, 7, 8 }, parts[1]);
        Assert.Equal(blob, img.Build());
    }

    [Fact]
    public void Truncated_multi_image_does_not_throw()
    {
        var blob = MultiImage(new byte[1000], new byte[1000], new byte[1000]);
        var truncated = blob.AsSpan(0, LegacyUImage.HeaderSize + 16 + 1500).ToArray();
        var img = LegacyUImage.Parse(truncated);
        Assert.True(img.Truncated);
        var parts = img.GetParts();
        Assert.Equal([1000, 500, 0], parts.Select(p => p.Length));
        Assert.Contains("TRUNCATED", img.Describe());
    }

    [Fact]
    public void Corrupt_part_size_does_not_throw()
    {
        var blob = MultiImage([1, 2, 3, 4], [5, 6, 7, 8]);
        BigEndian.WriteU32(blob, LegacyUImage.HeaderSize, 0xfffffff0);
        var parts = LegacyUImage.Parse(blob).GetParts();
        Assert.Equal(2, parts.Count);
        Assert.Empty(parts[1]);
    }
}

public class FitImageTests
{
    private static FitImage SampleFit()
    {
        var fit = FitImage.CreateNew("test");
        fit.AddImage("kernel-1", "k", "kernel", "arm64", "linux", "none", Enumerable.Range(0, 1001).Select(i => (byte)i).ToArray(),
            0x80000, 0x80000, ["crc32", "sha256", "crc16-ccitt"]);
        var dtb = FdtBlob.Write(new FdtTree());
        fit.AddImage("fdt-1", "f", "flat_dt", "arm64", "", "none", dtb, hashAlgos: ["sha1"]);
        fit.AddConfiguration("conf-1", "c", "kernel-1", "fdt-1");
        return fit;
    }

    [Theory]
    [InlineData(FitDataLayout.Embedded)]
    [InlineData(FitDataLayout.External)]
    [InlineData(FitDataLayout.ExternalAbsolute)]
    public void Save_and_load_keeps_data_and_hashes(FitDataLayout layout)
    {
        var fit = SampleFit();
        var blob = fit.Save(new FitSaveOptions { Layout = layout, ExternalPosition = 0x4000, Timestamp = 1 });
        var loaded = FitImage.Load(blob);
        Assert.Equal(layout, loaded.OriginalLayout);
        Assert.All(loaded.VerifyHashes(), h => Assert.Equal(HashStatus.Ok, h.Status));
        Assert.Equal(FitImage.GetData(fit.Images[0]), FitImage.GetData(loaded.Images[0]));
        Assert.Equal("conf-1", loaded.DefaultConfiguration);
    }

    [Fact]
    public void Its_export_gives_colliding_image_names_distinct_files()
    {
        var fit = FitImage.CreateNew("test");
        fit.AddImage("kernel@1", "a", "kernel", "arm64", "linux", "none", [1]);
        fit.AddImage("kernel_1", "b", "kernel", "arm64", "linux", "none", [2]);

        var dir = Directory.CreateTempSubdirectory("itbtest");
        try
        {
            var result = ItsExporter.Export(fit, Path.Combine(dir.FullName, "out.its"));
            var dataFiles = result.WrittenFiles.Where(f => !f.EndsWith(".its")).ToList();
            Assert.Equal(2, dataFiles.Distinct().Count());
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(dataFiles[0]));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(dataFiles[1]));

            // the exported source builds back into an equivalent image
            var built = FitBuilder.Build(result.ItsText, Path.Combine(dir.FullName, "out.its"), new FitSaveOptions());
            Assert.True(built.Success, string.Join("\n", built.Diagnostics));
            Assert.Equal(new byte[] { 2 }, FitImage.GetData(built.Fit!.ImagesNode!.GetChild("kernel_1")!));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
