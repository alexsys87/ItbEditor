using System.Text;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;

namespace ItbEditor.Core.Fit;

public sealed class ItsExportOptions
{
    /// <summary>Sub-directory (relative to the .its file) receiving the image data files. Empty = same folder.</summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>Drop generated values (hash "value", root "timestamp", signature values) so mkimage regenerates them.</summary>
    public bool StripGeneratedValues { get; set; } = true;

    /// <summary>Keep small data (≤ this many bytes) inline instead of writing files.</summary>
    public int InlineThreshold { get; set; }
}

/// <summary>Result of exporting a FIT as image source (.its).</summary>
public sealed class ItsExportResult
{
    public required string ItsText { get; init; }
    public List<string> WrittenFiles { get; } = [];
}

public static class ItsExporter
{
    private static readonly HashSet<string> SignatureGeneratedProps =
        ["value", "timestamp", "signer-name", "signer-version", "hashed-nodes", "hashed-strings", "comment"];

    /// <summary>Suggested data file name for an image node (e.g. kernel-1.bin.gz).</summary>
    public static string SuggestFileName(FdtNode image)
    {
        var type = image.GetString("type") ?? "";
        var comp = image.GetString("compression") ?? "none";
        string ext = type switch
        {
            "flat_dt" or "fdt" => ".dtb",
            "ramdisk" => ".cpio",
            "script" => ".scr",
            "fpga" => ".bit",
            _ => ".bin",
        };
        ext += comp switch
        {
            "gzip" => ".gz",
            "bzip2" => ".bz2",
            "lzma" => ".lzma",
            "lzo" => ".lzo",
            "lz4" => ".lz4",
            "zstd" => ".zst",
            _ => "",
        };
        return Sanitize(image.Name) + ext;
    }

    /// <summary>
    /// Like <see cref="SuggestFileName"/>, but never returns a name already in <paramref name="used"/>
    /// (different node names can sanitize to the same file name, e.g. "kernel@1" and "kernel_1").
    /// The returned name is added to the set.
    /// </summary>
    public static string SuggestUniqueFileName(FdtNode image, ISet<string> used)
    {
        var name = SuggestFileName(image);
        if (used.Add(name)) return name;
        int dot = name.IndexOf('.');
        string stem = dot < 0 ? name : name[..dot], ext = dot < 0 ? "" : name[dot..];
        for (int i = 2; ; i++)
        {
            var candidate = $"{stem}-{i}{ext}";
            if (used.Add(candidate)) return candidate;
        }
    }

    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['@', ' ', ':']).ToHashSet();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(invalid.Contains(c) ? '_' : c);
        return sb.Length == 0 ? "image" : sb.ToString();
    }

    /// <summary>
    /// Writes <paramref name="itsPath"/> and the data files of all images next to it.
    /// </summary>
    public static ItsExportResult Export(FitImage fit, string itsPath, ItsExportOptions? options = null)
    {
        options ??= new ItsExportOptions();
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(itsPath))!;
        var dataDir = string.IsNullOrEmpty(options.DataDirectory) ? baseDir : Path.Combine(baseDir, options.DataDirectory);
        Directory.CreateDirectory(dataDir);

        var written = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = BuildIts(fit, options, (img, data) =>
        {
            var name = SuggestUniqueFileName(img, usedNames);
            var full = Path.Combine(dataDir, name);
            File.WriteAllBytes(full, data);
            written.Add(full);
            return string.IsNullOrEmpty(options.DataDirectory) ? name : Path.Combine(options.DataDirectory, name).Replace('\\', '/');
        });
        File.WriteAllText(itsPath, text);
        var r = new ItsExportResult { ItsText = text };
        r.WrittenFiles.AddRange(written);
        r.WrittenFiles.Add(Path.GetFullPath(itsPath));
        return r;
    }

    /// <summary>Builds ITS text; <paramref name="dataWriter"/> stores image data and returns the /incbin/ path.</summary>
    public static string BuildIts(FitImage fit, ItsExportOptions options, Func<FdtNode, byte[], string> dataWriter)
    {
        var tree = fit.Tree.Clone();
        var clone = new FitImage(tree);
        if (options.StripGeneratedValues)
        {
            tree.Root.RemoveProperty("timestamp");
            foreach (var img in clone.Images)
            {
                foreach (var h in FitImage.HashNodes(img)) h.RemoveProperty("value");
                foreach (var s in FitImage.SignatureNodes(img))
                    s.Properties.RemoveAll(p => SignatureGeneratedProps.Contains(p.Name));
            }
            foreach (var conf in clone.Configurations)
                foreach (var s in FitImage.SignatureNodes(conf))
                    s.Properties.RemoveAll(p => SignatureGeneratedProps.Contains(p.Name));
        }

        var images = new HashSet<FdtNode>(clone.Images);
        var opts = new DtsDecompileOptions
        {
            LabelsFromSymbols = false,
            ResolvePhandles = false,
            ExternalThreshold = Math.Max(0, options.InlineThreshold),
            HeaderComments = ["U-Boot FIT image source generated by ITB Editor", "Build with: mkimage -f <this file> <output.itb>"],
            ExternalBlobWriter = (node, prop) =>
                images.Contains(node) && prop.Name == "data" ? dataWriter(node, prop.Value) : null,
        };
        return DtsDecompiler.Decompile(tree, opts);
    }
}

/// <summary>Builds an ITB from image source (.its), like "mkimage -f file.its out.itb".</summary>
public static class FitBuilder
{
    public sealed class Result
    {
        public byte[]? Blob { get; init; }
        public FitImage? Fit { get; init; }
        public List<DtsDiagnostic> Diagnostics { get; init; } = [];
        public bool Success => Blob != null;
    }

    public static Result Build(string itsText, string? itsPath, FitSaveOptions saveOptions, DtsCompileOptions? dtsOptions = null)
    {
        dtsOptions ??= new DtsCompileOptions();
        if (itsPath != null && dtsOptions.BaseDirectory == null)
            dtsOptions.BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(itsPath));
        var compiled = DtsCompiler.Compile(itsText, itsPath, dtsOptions);
        if (!compiled.Success) return new Result { Diagnostics = compiled.Diagnostics };

        var fit = new FitImage(compiled.Tree!);
        var diags = compiled.Diagnostics;
        if (!fit.IsFit)
            diags.Add(new DtsDiagnostic(DtsSeverity.Warning, "The source has no /images node; it is not a FIT image source", itsPath, 1, 1));

        fit.ResolveSharedData();
        foreach (var img in fit.Images)
        {
            if (!FitImage.HasData(img))
                diags.Add(new DtsDiagnostic(DtsSeverity.Warning, $"Image '{img.Name}' has no data", itsPath, 1, 1));
            foreach (var h in FitImage.HashNodes(img))
            {
                var algo = h.GetString("algo");
                if (algo == null)
                    diags.Add(new DtsDiagnostic(DtsSeverity.Error, $"Hash node {img.Name}/{h.Name} has no 'algo' property", itsPath, 1, 1));
                else if (!FitHash.IsSupported(algo))
                    diags.Add(new DtsDiagnostic(DtsSeverity.Error, $"Unsupported hash algorithm '{algo}' in {img.Name}/{h.Name}", itsPath, 1, 1));
            }
        }
        if (fit.HasSignatures)
            diags.Add(new DtsDiagnostic(DtsSeverity.Warning, "Signature nodes are not filled in by building; sign the image afterwards (FIT view → Signatures…)", itsPath, 1, 1));
        foreach (var b in fit.FindBrokenReferences())
            diags.Add(new DtsDiagnostic(DtsSeverity.Warning, $"Broken image reference: {b}", itsPath, 1, 1));

        if (diags.Any(d => d.Severity == DtsSeverity.Error)) return new Result { Diagnostics = diags };

        var blob = fit.Save(saveOptions);
        return new Result { Blob = blob, Fit = fit, Diagnostics = diags };
    }
}
