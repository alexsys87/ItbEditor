using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;

namespace ItbEditor.Cli;

internal static class Fmt
{
    public static string Bytes(long n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes";
}

/// <summary>dtc -I dts -O dtb.</summary>
public sealed class CompileCommand : Command
{
    public override string Name => "compile";
    public override string Summary => "compile a device tree source (.dts, .dtso, .its) into a blob (.dtb, .dtbo)";
    public override string Arguments => "<input.dts>";

    public override string Details => """
        The source is run through the C preprocessor (#include, #define, #if) like
        "cpp -nostdinc -undef -x assembler-with-cpp" in the kernel build, then compiled as
        dtc 1.7 does, with its checks (warnings such as unit_address_vs_reg; see "check").
        The include/ folder next to the source is searched automatically.
        Without -o the blob is written next to the source (.dtb, or .dtbo for /plugin/).

        examples:
          itbeditor-cli compile board.dts -I ../include -o board.dtb
          itbeditor-cli compile -@ overlay.dtso
          itbeditor-cli compile -O dts board.dts -o -     (preprocessed, normalized source)
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-o", "--out"], "FILE", "output file ('-' for stdout)"),
        new(["-O", "--out-format"], "FORMAT", "dtb (default) or dts"),
        new(["-@", "--symbols"], null, "generate __symbols__ (needed by the base of overlays)"),
        new(["-p", "--pad"], "N", "add N bytes of free space to the blob"),
        new(["--werror"], null, "treat warnings as errors"),
        .. Io.CompileOptions,
        .. Io.CheckOptions,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one input file");
        var input = args.Positional[0];
        var format = args.Get("out-format") ?? "dtb";
        if (format is not ("dtb" or "dts")) throw new UsageException($"unknown output format '{format}' (dtb, dts)");
        int pad = args.GetInt("pad", 0, 64 << 20) ?? 0;

        var text = Io.ReadText(input, ctx);
        var options = Io.CreateCompileOptions(args, input);
        options.GenerateSymbols = args.Has("symbols");
        var r = DtsCompiler.Compile(text, Io.SourceName(input), options);
        Io.PrintDiagnostics(r.Diagnostics, ctx);
        int errors = r.Diagnostics.Count(d => d.Severity == DtsSeverity.Error);
        int warnings = r.Diagnostics.Count(d => d.Severity == DtsSeverity.Warning);
        if (!r.Success || (args.Has("werror") && warnings > 0))
        {
            ctx.Err.WriteLine($"{input}: {errors} error(s), {warnings} warning(s); nothing written");
            return Cli.ExitFailure;
        }

        var output = args.Get("out") ?? Io.ReplaceExtension(input, format == "dts" ? ".out.dts" : r.IsPlugin ? ".dtbo" : ".dtb");
        if (format == "dts")
        {
            Io.WriteText(output, DtsDecompiler.Decompile(r.Tree!), ctx);
        }
        else
        {
            var blob = r.ToDtb(pad);
            Io.WriteBytes(output, blob, ctx);
            if (output != "-") ctx.Out.WriteLine($"{output}: {Fmt.Bytes(blob.Length)}");
        }
        return Cli.ExitOk;
    }
}

/// <summary>dtc -I dtb -O dts.</summary>
public sealed class DecompileCommand : Command
{
    public override string Name => "decompile";
    public override string Summary => "decompile a device tree blob (.dtb, .dtbo, .itb) into source";
    public override string Arguments => "<input.dtb>";

    public override string Details => """
        The source compiles back into the same blob. Labels are restored from __symbols__ and
        phandle values of known properties are written as &label references; overlays get their
        &target references back from __fixups__. Without -o the source goes to stdout.
        To unpack a FIT image into an .its and data files, use "extract --its".
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-o", "--out"], "FILE", "output file (default: stdout)"),
        new(["--no-labels"], null, "do not restore labels from __symbols__"),
        new(["--no-references"], null, "write phandles as numbers, not as &label references"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one input file");
        var input = args.Positional[0];
        var blob = Io.ReadBytes(input, ctx);
        if (!FdtBlob.HasMagic(blob)) throw new CliException($"'{input}' is not a device tree blob");
        var options = new DtsDecompileOptions
        {
            LabelsFromSymbols = !args.Has("no-labels"),
            ResolvePhandles = !args.Has("no-references"),
        };
        var text = DtsDecompiler.Decompile(FdtBlob.Read(blob), options);
        var output = args.Get("out") ?? "-";
        Io.WriteText(output, text, ctx);
        if (output != "-") ctx.Out.WriteLine($"{output}: {text.Split('\n').Length - 1} lines");
        return Cli.ExitOk;
    }
}

/// <summary>dtc's checks on their own, also for blobs and the device trees inside FIT images.</summary>
public sealed class CheckCommand : Command
{
    public override string Name => "check";
    public override string Summary => "check device trees (sources, blobs, overlays, the DTBs of FIT images) like dtc";
    public override string Arguments => "<file>...";

    public override string Details => """
        Runs dtc 1.7's checks: reg / ranges against #address-cells and #size-cells, unit
        addresses, PCI / simple-bus / I2C / SPI buses, phandle arguments of clocks, gpios,
        interrupts and other providers, interrupt-map, aliases, /chosen, OF graph ports, ...
        Sources are compiled first. For a FIT image every flat_dt image is checked.
        The exit status is 1 if anything is reported.

        checks that are off by default (turn on with -W name):
          {0}

        examples:
          itbeditor-cli check board.dts -I include
          itbeditor-cli check board.dtb -W no-unique_unit_address
          itbeditor-cli check image.itb
        """.Replace("{0}", string.Join(", ", Core.Dts.DtsChecks.OffByDefault));

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-W", "--warning"], "CHECK", "turn a check on (-W name) or off (-W no-name)", Repeatable: true),
        new(["--error"], "CHECK", "report a check as an error", Repeatable: true),
        new(["-l", "--list"], null, "list the checks and exit"),
        .. Io.CompileOptions,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Has("list"))
        {
            var off = Core.Dts.DtsChecks.OffByDefault;
            foreach (var n in Core.Dts.DtsChecks.Names) ctx.Out.WriteLine(off.Contains(n) ? $"{n} (off)" : n);
            return Cli.ExitOk;
        }
        if (args.Positional.Count == 0) throw new UsageException("expected at least one file");
        var checks = Io.CreateCheckOptions(args);
        int total = 0;
        foreach (var path in args.Positional)
        {
            var bytes = Io.ReadBytes(path, ctx);
            var name = path == "-" ? "<stdin>" : path;
            if (!FdtBlob.HasMagic(bytes))
            {
                // a source: the compiler runs the checks and reports with file positions
                var options = Io.CreateCompileOptions(args, path);
                options.CheckOptions = checks;
                var r = DtsCompiler.Compile(Io.DecodeText(bytes), Io.SourceName(path), options);
                Io.PrintDiagnostics(r.Diagnostics, ctx);
                int n = r.Diagnostics.Count(d => d.Severity != DtsSeverity.Info);
                total += n;
                ctx.Out.WriteLine(n == 0 ? $"{name}: OK" : $"{name}: {n} finding(s)");
                continue;
            }
            var tree = FdtBlob.Read(bytes);
            if (tree.Root.GetChild("images") != null)
            {
                var fit = Core.Fit.FitImage.Load(bytes);
                var dtbs = fit.Images.Where(Core.Fit.FitImage.IsDeviceTree).ToList();
                if (dtbs.Count == 0) ctx.Out.WriteLine($"{name}: no flat_dt images");
                foreach (var img in dtbs)
                {
                    var payload = Core.Fit.FitImage.GetPayload(img);
                    if (!FdtBlob.HasMagic(payload))
                    {
                        ctx.Err.WriteLine($"{name}:{img.Name}: error: the data is not a device tree blob");
                        total++;
                        continue;
                    }
                    total += Report($"{name}:{img.Name}", FdtBlob.Read(payload), checks, ctx);
                }
                continue;
            }
            total += Report(name, tree, checks, ctx);
        }
        return total == 0 ? Cli.ExitOk : Cli.ExitFailure;
    }

    private static int Report(string name, FdtTree tree, Core.Dts.DtsCheckOptions checks, CliContext ctx)
    {
        var findings = Core.Dts.DtsChecks.Run(tree, checks, FdtOverlay.IsOverlay(tree));
        foreach (var f in findings) ctx.Err.WriteLine($"{name}: {f}");
        ctx.Out.WriteLine(findings.Count == 0 ? $"{name}: OK" : $"{name}: {findings.Count} finding(s)");
        return findings.Count;
    }
}
