using System.IO.Compression;

namespace ItbEditor.Core.Util;

/// <summary>Compression helpers built on the .NET base class library (gzip only).</summary>
public static class Compression
{
    public static bool IsGzip(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0x1f && data[1] == 0x8b && data[2] == 8;

    public static byte[] GzipCompress(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    public static byte[] GzipDecompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>True if the FIT/uImage compression name can be handled natively.</summary>
    public static bool CanHandle(string? compression) =>
        string.IsNullOrEmpty(compression) || compression is "none" or "gzip";

    public static byte[] Decompress(string? compression, byte[] data) => compression switch
    {
        null or "" or "none" => data,
        "gzip" => GzipDecompress(data),
        _ => throw new NotSupportedException($"Compression '{compression}' is not supported (only gzip)"),
    };

    public static byte[] Compress(string? compression, byte[] data) => compression switch
    {
        null or "" or "none" => data,
        "gzip" => GzipCompress(data),
        _ => throw new NotSupportedException($"Compression '{compression}' is not supported (only gzip)"),
    };
}
