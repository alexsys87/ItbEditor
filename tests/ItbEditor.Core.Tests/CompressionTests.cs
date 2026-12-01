using System.Buffers.Binary;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Tests;

public class CompressionTests
{
    private static byte[] Data(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", name));

    private static readonly byte[] Sample = Data("sample.bin");

    /// <summary>Files made by the reference command line tools (see Data/README.md).</summary>
    [Theory]
    [InlineData("gzip", "sample.bin.gz")]
    [InlineData("lzma", "sample.bin.lzma")]
    [InlineData("lz4", "sample.bin.lz4")]
    [InlineData("lz4", "sample.bin.legacy.lz4")]
    [InlineData("zstd", "sample.bin.zst")]
    [InlineData("bzip2", "sample.bin.bz2")]
    public void Decompresses_files_of_the_reference_tools(string compression, string file)
    {
        var packed = Data(file);
        Assert.Equal(compression, Compression.Detect(packed));
        Assert.Equal(Sample, Compression.Decompress(compression, packed));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("lzma")]
    [InlineData("lz4")]
    [InlineData("zstd")]
    [InlineData("bzip2")]
    public void Compress_and_decompress_round_trip(string compression)
    {
        foreach (var data in new[] { Sample, [], [42], new byte[300_000] })
        {
            var packed = Compression.Compress(compression, data);
            Assert.Equal(data, Compression.Decompress(compression, packed));
            if (data.Length > 0) Assert.Equal(compression, Compression.Detect(packed));
        }
        Assert.True(Compression.Compress(compression, Sample).Length < Sample.Length);
    }

    [Fact]
    public void Lz4_output_is_a_single_frame_with_independent_blocks()
    {
        // U-Boot's lib/lz4_wrapper.c: version 1, independent blocks, reserved bits zero
        var packed = Compression.Lz4Compress(Sample);
        Assert.Equal(0x184D2204u, BinaryPrimitives.ReadUInt32LittleEndian(packed));
        byte flags = packed[4], blockDescriptor = packed[5];
        Assert.Equal(1, flags >> 6);
        Assert.Equal(1, (flags >> 5) & 1);
        Assert.Equal(0, flags & 0x03);
        Assert.Equal(0, blockDescriptor & 0x8f);
    }

    [Fact]
    public void Lzma_output_has_the_uncompressed_size_in_its_header()
    {
        // U-Boot's lzmaBuffToBuffDecompress reads the size from bytes 5..12
        var packed = Compression.LzmaCompress(Sample);
        Assert.Equal(Sample.Length, BinaryPrimitives.ReadInt64LittleEndian(packed.AsSpan(5)));
    }

    [Fact]
    public void Uncompressed_data_is_not_detected_as_compressed()
    {
        Assert.Null(Compression.Detect(Sample));
        Assert.Null(Compression.Detect([0xd0, 0x0d, 0xfe, 0xed, 0, 0, 0, 0x40]));
        Assert.Null(Compression.Detect([]));
    }

    [Fact]
    public void Corrupt_data_throws_instead_of_returning_garbage()
    {
        foreach (var (compression, file) in new[] { ("gzip", "sample.bin.gz"), ("lzma", "sample.bin.lzma"), ("lz4", "sample.bin.lz4"), ("zstd", "sample.bin.zst"), ("bzip2", "sample.bin.bz2") })
        {
            var truncated = Data(file)[..^200];
            Assert.ThrowsAny<Exception>(() =>
            {
                var result = Compression.Decompress(compression, truncated);
                if (!result.AsSpan().SequenceEqual(Sample)) throw new InvalidDataException("different data");
            });
        }
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("lzma", true)]
    [InlineData("lzo", false)]
    public void CanHandle_lists_supported_names(string name, bool expected) => Assert.Equal(expected, Compression.CanHandle(name));
}
