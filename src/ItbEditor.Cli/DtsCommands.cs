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
        dtc 1.7 does. The include/ folder next to the source is searched automatically.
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
