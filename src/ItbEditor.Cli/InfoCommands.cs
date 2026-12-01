using System.Text;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;
using ItbEditor.Core.Util;

namespace ItbEditor.Cli;

/// <summary>mkimage -l, fdtdump-like summary.</summary>
public sealed class InfoCommand : Command
{
    public override string Name => "info";
    public override string Summary => "describe a FIT image, device tree blob, legacy uImage or compressed file";
    public override string Arguments => "<file>...";

    public override string Details => """
        For a FIT image the listing follows "mkimage -l": images with type, compression, size,
        addresses and hashes, then the configurations. Use "verify" to check hashes and signatures.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } = [];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count == 0) throw new UsageException("expected at least one file");
        int status = Cli.ExitOk;
        for (int i = 0; i < args.Positional.Count; i++)
        {
            var path = args.Positional[i];
            if (args.Positional.Count > 1)
            {
                if (i > 0) ctx.Out.WriteLine();
                ctx.Out.WriteLine($"{path}:");
            }
            try
            {
                ctx.Out.Write(Describe(Io.ReadBytes(path, ctx)));
            }
            catch (Exception ex) when (ex is CliException or FdtException or InvalidDataException or IOException)
            {
                ctx.Err.WriteLine($"{Cli.ToolName} info: error: {path}: {ex.Message}");
                status = Cli.ExitFailure;
            }
        }
        return status;
    }

    public static string Describe(byte[] data)
    {
        if (LegacyUImage.IsLegacy(data))
            return "Legacy uImage\n" + LegacyUImage.Parse(data).Describe();
        if (FdtBlob.HasMagic(data))
        {
            var tree = FdtBlob.Read(data);
            if (tree.Root.GetChild("images") != null)
            {
                var fit = FitImage.Load(data);
                var sb = new StringBuilder();
                sb.AppendLine($"FIT image, {Fmt.Bytes(data.Length)}, data {LayoutName(fit.OriginalLayout)}");
                sb.Append(fit.Describe());
                foreach (var b in fit.FindBrokenReferences()) sb.AppendLine($" Warning: broken image reference {b}");
                return sb.ToString();
            }
            return DescribeTree(tree, data.Length);
        }
        if (Compression.Detect(data) is { } comp)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{comp} compressed data, {Fmt.Bytes(data.Length)}");
            try
            {
                var raw = Compression.Decompress(comp, data);
                sb.AppendLine($"Decompressed: {Fmt.Bytes(raw.Length)}");
                if (FdtBlob.HasMagic(raw) || LegacyUImage.IsLegacy(raw))
                {
                    sb.AppendLine("Contents:");
                    foreach (var line in Describe(raw).TrimEnd().Split('\n')) sb.AppendLine("  " + line);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                sb.AppendLine($"Decompression failed: {ex.Message}");
            }
            return sb.ToString();
        }
        throw new CliException("unknown format (not a device tree, FIT, uImage or compressed data)");
    }

    public static string LayoutName(FitDataLayout layout) => layout switch
    {
        FitDataLayout.External => "external (data-offset)",
        FitDataLayout.ExternalAbsolute => "external at fixed positions (data-position)",
        _ => "embedded",
    };

    private static string DescribeTree(FdtTree tree, int size)
    {
        var sb = new StringBuilder();
        bool overlay = FdtOverlay.IsOverlay(tree);
        var nodes = tree.Root.DescendantsAndSelf().ToList();
        sb.AppendLine($"Device tree {(overlay ? "overlay" : "blob")}, {Fmt.Bytes(size)}, version {tree.Version}");
        if (tree.Root.GetString("model") is { } model) sb.AppendLine($"Model:        {model}");
        if (tree.Root.GetProperty("compatible") is { } compat) sb.AppendLine($"Compatible:   {string.Join(", ", compat.AsStringList())}");
        sb.AppendLine($"Nodes:        {nodes.Count}");
        sb.AppendLine($"Properties:   {nodes.Sum(n => n.Properties.Count)}");
        sb.AppendLine($"Phandles:     {nodes.Count(n => n.GetProperty("phandle") != null || n.GetProperty("linux,phandle") != null)}");
        if (tree.Root.GetChild("__symbols__") is { } sym) sb.AppendLine($"Symbols:      {sym.Properties.Count} (__symbols__)");
        if (overlay)
        {
            int fragments = tree.Root.Children.Count(c => c.GetChild("__overlay__") != null);
            int fixups = tree.Root.GetChild("__fixups__")?.Properties.Count ?? 0;
            sb.AppendLine($"Fragments:    {fragments}");
            sb.AppendLine($"Fixups:       {fixups} external label(s)");
        }
        sb.AppendLine($"Boot CPU:     {tree.BootCpuId}");
        foreach (var r in tree.ReserveMap) sb.AppendLine($"Reserved:     0x{r.Address:x} size 0x{r.Size:x}");
        return sb.ToString();
    }
}

/// <summary>dumpimage, and ITS export.</summary>
public sealed class ExtractCommand : Command
{
    public override string Name => "extract";
    public override string Summary => "extract the images of a FIT image or uImage, or unpack a FIT into .its + data files";
    public override string Arguments => "<image.itb>";

    public override string Details => """
        Every image (or those given with -i) is written to the directory -d under a name made
        from its node name, type and compression (kernel-1.bin.gz, fdt-1.dtb, ...).
        With --its the FIT is unpacked into an image source and data files that "build" (or
        mkimage -f) turns back into the same image.

        examples:
          itbeditor-cli extract image.itb -d out
          itbeditor-cli extract image.itb -i kernel-1 --decompress -o Image
          itbeditor-cli extract image.itb --its src/image.its
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-d", "--dir"], "DIR", "output directory (default: current directory)"),
        new(["-i", "--image"], "NAME", "extract only this image (node name; for a multi-file uImage the part number)", Repeatable: true),
        new(["-o", "--out"], "FILE", "output file when one image is extracted ('-' for stdout)"),
        new(["-x", "--decompress"], null, "decompress the data (gzip, lzma, lz4, zstd, bzip2)"),
        new(["--its"], "FILE", "write an image source (.its) and the data files next to it"),
        new(["--keep-values"], null, "with --its: keep hash values, timestamps and signatures in the source"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one input file");
        var input = args.Positional[0];
        var data = Io.ReadBytes(input, ctx);

        if (args.Get("its") is { } its)
        {
            if (args.Has("image") || args.Has("out") || args.Has("decompress") || args.Has("dir"))
                throw new UsageException("--its writes all images next to the source; -i, -o, -x and -d do not apply");
            if (!FdtBlob.HasMagic(data)) throw new CliException($"'{input}' is not a FIT image");
            var fit = FitImage.Load(data);
            if (!fit.IsFit) throw new CliException($"'{input}' is a device tree, not a FIT image");
            var r = ItsExporter.Export(fit, its, new ItsExportOptions { StripGeneratedValues = !args.Has("keep-values") });
            foreach (var f in r.WrittenFiles) ctx.Out.WriteLine(f);
            return Cli.ExitOk;
        }

        var parts = Parts(input, data, args.Has("decompress"));
        var wanted = args.GetAll("image");
        foreach (var w in wanted)
            if (!parts.Any(p => p.Name == w))
                throw new CliException($"no image '{w}' (images: {string.Join(", ", parts.Select(p => p.Name))})");
        var selected = wanted.Count == 0 ? parts : parts.Where(p => wanted.Contains(p.Name)).ToList();
        if (selected.Count == 0) throw new CliException("the file holds no images");

        if (args.Get("out") is { } output)
        {
            if (selected.Count != 1) throw new UsageException("-o needs exactly one image; select it with -i");
            if (args.Has("dir")) throw new UsageException("-o and -d exclude each other");
            var bytes = selected[0].Data();
            Io.WriteBytes(output, bytes, ctx);
            if (output != "-") ctx.Out.WriteLine($"{selected[0].Name} -> {output} ({Fmt.Bytes(bytes.Length)})");
            return Cli.ExitOk;
        }

        var dir = args.Get("dir") ?? ".";
        Directory.CreateDirectory(dir);
        foreach (var p in selected)
        {
            var bytes = p.Data();
            var path = Path.Combine(dir, p.FileName);
            File.WriteAllBytes(path, bytes);
            ctx.Out.WriteLine($"{p.Name} -> {path} ({Fmt.Bytes(bytes.Length)})");
        }
        return Cli.ExitOk;
    }

    private sealed record Part(string Name, string FileName, Func<byte[]> Data);

    private static List<Part> Parts(string input, byte[] data, bool decompress)
    {
        if (LegacyUImage.IsLegacy(data))
        {
            var u = LegacyUImage.Parse(data);
            var baseName = input == "-" ? "uimage" : Path.GetFileNameWithoutExtension(input);
            if (u.IsMulti)
                return u.GetParts().Select((d, i) => new Part(i.ToString(), $"{baseName}-part{i}.bin", () => d)).ToList();
            var comp = u.CompressionName;
            bool unpack = decompress && comp != "none";
            var ext = unpack || comp == "none" ? ".bin" : ".bin" + CompressionExtension(comp);
            return [new Part("data", baseName + ext, () => unpack ? Compression.Decompress(comp, u.Data) : u.Data)];
        }
        if (!FdtBlob.HasMagic(data)) throw new CliException($"'{input}' is neither a FIT image nor a uImage");
        var fit = FitImage.Load(data);
        if (!fit.IsFit) throw new CliException($"'{input}' is a device tree, not a FIT image");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Part>();
        foreach (var img in fit.Images.Where(FitImage.HasData))
        {
            var naming = img;
            if (decompress)
            {
                naming = img.Clone();
                naming.SetString("compression", "none");
            }
            var name = ItsExporter.SuggestUniqueFileName(naming, used);
            var node = img;
            list.Add(new Part(img.Name, name, () => decompress ? FitImage.GetPayload(node) : FitImage.GetData(node)));
        }
        return list;
    }

    internal static string CompressionExtension(string comp) => comp switch
    {
        "gzip" => ".gz",
        "lzma" => ".lzma",
        "lz4" => ".lz4",
        "zstd" => ".zst",
        "bzip2" => ".bz2",
        "lzo" => ".lzo",
        _ => "",
    };
}
