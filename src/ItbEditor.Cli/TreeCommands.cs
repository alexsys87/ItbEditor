using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;

namespace ItbEditor.Cli;

/// <summary>fdtoverlay -i base.dtb -o out.dtb overlay.dtbo...</summary>
public sealed class OverlayCommand : Command
{
    public override string Name => "overlay";
    public override string Summary => "apply device tree overlays to a base device tree (like fdtoverlay)";
    public override string Arguments => "<base.dtb> <overlay.dtbo>...";

    public override string Details => """
        The overlays are applied in order, as U-Boot applies the overlays of a FIT configuration
        and as fdtoverlay does. Sources (.dts, .dtso) are compiled first, with __symbols__.
        Phandles the base already has are kept; --libfdt-phandles restores the libfdt 1.7.0
        behaviour of overwriting them, for byte-identical results with fdtoverlay.

        examples:
          itbeditor-cli overlay base.dtb uart.dtbo spi.dtbo -o merged.dtb
          itbeditor-cli overlay -i base.dtb -o merged.dtb uart.dtbo     (fdtoverlay syntax)
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-i", "--input"], "FILE", "base device tree (instead of the first argument)"),
        new(["-o", "--out"], "FILE", "output file ('-' for stdout)"),
        new(["-O", "--out-format"], "FORMAT", "dtb (default) or dts"),
        new(["--libfdt-phandles"], null, "let overlays overwrite phandles of the base (libfdt 1.7.0)"),
        .. Io.CompileOptions,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        var inputs = args.Positional.ToList();
        var basePath = args.Get("input");
        if (basePath == null)
        {
            if (inputs.Count == 0) throw new UsageException("expected the base device tree and overlays");
            basePath = inputs[0];
            inputs.RemoveAt(0);
        }
        if (inputs.Count == 0) throw new UsageException("expected at least one overlay");
        var output = args.Get("out") ?? throw new UsageException("no output file; give it with -o");
        var format = args.Get("out-format") ?? "dtb";
        if (format is not ("dtb" or "dts")) throw new UsageException($"unknown output format '{format}' (dtb, dts)");
        if (inputs.Count(i => i == "-") + (basePath == "-" ? 1 : 0) > 1) throw new UsageException("only one input can be stdin");

        var baseTree = Io.LoadTree(basePath, args, ctx, symbols: true);
        if (baseTree.Root.GetChild("images") != null) throw new CliException($"'{basePath}' is a FIT image; extract its device tree first");
        if (FdtOverlay.IsOverlay(baseTree)) throw new CliException($"'{basePath}' is an overlay, not a base device tree");
        var result = baseTree.Clone();
        foreach (var path in inputs)
        {
            var overlay = Io.LoadTree(path, args, ctx, symbols: true);
            // libfdt (and fdtoverlay) accept a plain device tree here and change nothing with it
            if (!FdtOverlay.IsOverlay(overlay))
                ctx.Err.WriteLine($"warning: '{path}' is not an overlay (no fragments, __fixups__ or __local_fixups__); it changes nothing");
            try
            {
                FdtOverlay.ApplyInPlace(result, overlay, preserveBasePhandles: !args.Has("libfdt-phandles"));
            }
            catch (FdtOverlayException ex)
            {
                throw new CliException($"applying '{path}' failed: {ex.Message}");
            }
        }

        var changes = FdtDiff.Compare(baseTree, result);
        if (format == "dts")
        {
            Io.WriteText(output, DtsDecompiler.Decompile(result), ctx);
        }
        else
        {
            var blob = FdtBlob.Write(result);
            Io.WriteBytes(output, blob, ctx);
        }
        Io.Messages(ctx, output).WriteLine(
            $"{(output == "-" ? "result" : output)}: {inputs.Count} overlay(s) applied, " +
            $"{changes.Count(c => c.Kind == FdtDiffKind.NodeAdded)} node(s) added, " +
            $"{changes.Count(c => c.Kind is FdtDiffKind.PropertyAdded or FdtDiffKind.PropertyChanged)} propert(ies) added or changed");
        return Cli.ExitOk;
    }
}

/// <summary>Structural comparison (dtdiff).</summary>
public sealed class DiffCommand : Command
{
    public override string Name => "diff";
    public override string Summary => "compare two device trees or FIT images node by node";
    public override string Arguments => "<left> <right>";

    public override string Details => """
        Inputs are blobs (.dtb, .dtbo, .itb) or sources, which are compiled. Nodes and properties
        are matched by name, so a different order is no difference; the embedded device trees of
        FIT images are compared node by node too. The exit status is 0 when the trees are equal
        and 1 when they differ (like diff).
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["--ignore-phandles"], null, "ignore phandle / linux,phandle values"),
        new(["--no-expand"], null, "compare embedded device trees of FIT images as data"),
        new(["-q", "--quiet"], null, "print nothing; only the exit status tells"),
        .. Io.CompileOptions,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 2) throw new UsageException("expected two files");
        var (left, right) = (args.Positional[0], args.Positional[1]);
        if (left == "-" && right == "-") throw new UsageException("only one input can be stdin");
        var l = Load(left, args, ctx);
        var r = Load(right, args, ctx);
        var entries = FdtDiff.Compare(l, r, new FdtDiffOptions
        {
            IgnorePhandles = args.Has("ignore-phandles"),
            ExpandEmbeddedDtbs = !args.Has("no-expand"),
        });
        if (!args.Has("quiet")) ctx.Out.Write(FdtDiff.Report(entries, left, right));
        return entries.Count == 0 ? Cli.ExitOk : Cli.ExitFailure;
    }

    /// <summary>A FIT with external data is compared with its data in place.</summary>
    private static FdtTree Load(string path, ParsedArgs args, CliContext ctx)
    {
        var tree = Io.LoadTree(path, args, ctx);
        if (tree.Root.GetChild("images") != null && path != "-")
        {
            var blob = File.ReadAllBytes(path);
            if (FdtBlob.HasMagic(blob)) return FitImage.Load(blob).Tree;
        }
        return tree;
    }
}

/// <summary>gzip / lzma / lz4 / zstd / bzip2 in the variants U-Boot decompresses.</summary>
public sealed class CompressCommand : Command
{
    public override string Name => "compress";
    public override string Summary => "compress a file the way U-Boot can decompress it (gzip, lzma, lz4, zstd, bzip2)";
    public override string Arguments => "<file>";

    public override string Details => """
        lzma is the "lzma alone" format, lz4 a frame with independent blocks (U-Boot rejects
        linked blocks), zstd level 19. Without -o the output is the input with .gz, .lzma, .lz4,
        .zst or .bz2 appended.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-C", "--type"], "TYPE", "gzip (default), lzma, lz4, zstd, bzip2"),
        new(["-o", "--out"], "FILE", "output file ('-' for stdout)"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one file");
        var input = args.Positional[0];
        var type = args.Get("type") ?? "gzip";
        if (type == "none" || !Compression.Supported.Contains(type))
            throw new UsageException($"unknown compression '{type}' ({string.Join(", ", Compression.Supported.Where(s => s != "none"))})");
        var data = Io.ReadBytes(input, ctx);
        var packed = Compression.Compress(type, data);
        var output = args.Get("out") ?? (input == "-" ? "-" : input + ExtractCommand.CompressionExtension(type));
        Io.WriteBytes(output, packed, ctx);
        if (output != "-") ctx.Out.WriteLine($"{output}: {Fmt.Bytes(data.Length)} -> {Fmt.Bytes(packed.Length)} ({type})");
        return Cli.ExitOk;
    }
}

public sealed class DecompressCommand : Command
{
    public override string Name => "decompress";
    public override string Summary => "decompress gzip, lzma, lz4, zstd or bzip2 data (type detected)";
    public override string Arguments => "<file>";

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-C", "--type"], "TYPE", "compression type, when it cannot be detected"),
        new(["-o", "--out"], "FILE", "output file (default: the input without .gz etc.; '-' for stdout)"),
    ];

    private static readonly string[] Extensions = [".gz", ".lzma", ".lz4", ".zst", ".bz2"];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one file");
        var input = args.Positional[0];
        var data = Io.ReadBytes(input, ctx);
        var type = args.Get("type") ?? Compression.Detect(data)
            ?? throw new CliException($"'{input}' is not recognized as compressed data; give the type with -C");
        if (type == "none" || !Compression.Supported.Contains(type)) throw new UsageException($"unknown compression '{type}'");
        string output = args.Get("out") ?? DefaultOutput(input);
        var raw = Compression.Decompress(type, data);
        Io.WriteBytes(output, raw, ctx);
        if (output != "-") ctx.Out.WriteLine($"{output}: {Fmt.Bytes(data.Length)} -> {Fmt.Bytes(raw.Length)} ({type})");
        return Cli.ExitOk;
    }

    private static string DefaultOutput(string input)
    {
        if (input == "-") return "-";
        var ext = Path.GetExtension(input).ToLowerInvariant();
        return Extensions.Contains(ext) ? input[..^ext.Length] : input + ".out";
    }
}
