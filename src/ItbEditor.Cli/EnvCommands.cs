using ItbEditor.Core.UBootEnv;

namespace ItbEditor.Cli;

/// <summary>fw_printenv / fw_setenv on an environment file or a flash dump.</summary>
public sealed class EnvCommand : Command
{
    public override string Name => "env";
    public override string Summary => "print or change a U-Boot environment (uboot.env, a flash dump) like fw_printenv / fw_setenv";
    public override string Arguments => "<file> [name...]";

    public override string Details => """
        The size, the layout (single, or redundant with a flags byte) and the byte order of the
        CRC are found by the CRC; give them with --size etc. when it does not match. A dump with
        both copies of a redundant environment is read like U-Boot reads it (the valid copy with
        the higher flags), and a change goes into the other copy with the flags counted on, as
        fw_setenv does; the rest of the file stays as it was.

        Without changes the variables are printed ("name=value", or the named ones). Changes are
        written back into the file unless -o is given. Variables are sorted by name, as U-Boot
        and fw_setenv store them (--keep-order keeps the order of the file).

        examples:
          itbeditor-cli env uboot.env
          itbeditor-cli env -n uboot.env bootcmd
          itbeditor-cli env uboot.env -s bootdelay=0 -s "bootargs=console=ttyS0,115200" -u bootcount
          itbeditor-cli env flash.bin --offset 0x3c0000 --size 0x10000 --export env.txt
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-n", "--noheader"], null, "print only the value (of one named variable)"),
        new(["-s", "--set"], "NAME=VALUE", "set a variable (an empty value deletes it)", Repeatable: true),
        new(["-u", "--unset"], "NAME", "delete a variable", Repeatable: true),
        new(["--import"], "FILE", "set the variables of a text file (name=value lines, as mkenvimage reads)"),
        new(["--replace"], null, "with --import: the file replaces all variables"),
        new(["--export"], "FILE", "write the variables as text ('-' for stdout)"),
        new(["-i", "--info"], null, "print the size, layout, copies and CRCs"),
        new(["-o", "--out"], "FILE", "write the changed environment here instead of into the input"),
        new(["--both"], null, "write both copies of a redundant dump"),
        new(["--keep-order"], null, "do not sort the variables by name when writing"),
        new(["--offset"], "N", "where the (first) copy starts in the file"),
        new(["--size"], "N", "size of one copy (CONFIG_ENV_SIZE)"),
        new(["--redundant"], null, "a flags byte follows the CRC (CONFIG_SYS_REDUNDAND_ENVIRONMENT)"),
        new(["--single"], null, "no flags byte"),
        new(["--big-endian"], null, "the CRC is stored big-endian"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count < 1) throw new UsageException("expected an environment file");
        var input = args.Positional[0];
        var names = args.Positional.Skip(1).ToList();
        if (args.Has("redundant") && args.Has("single")) throw new UsageException("--redundant and --single exclude each other");

        var data = Io.ReadBytes(input, ctx);
        var env = UBootEnvironment.Load(data, new UBootEnvLoadOptions
        {
            Offset = args.GetInt("offset", 0) ?? 0,
            Size = args.GetInt("size", UBootEnvironment.MinSize),
            Redundant = args.Has("redundant") ? true : args.Has("single") ? false : null,
            BigEndian = args.Has("big-endian") ? true : null,
        });

        bool change = args.Has("set") || args.Has("unset") || args.Has("import");
        if (args.Has("replace") && !args.Has("import")) throw new UsageException("--replace needs --import");
        if (change && names.Count > 0) throw new UsageException("names to print and changes do not go together");
        var output = args.Get("out") ?? (change ? input : null);
        if (change && output == "-" && args.Get("export") == "-") throw new UsageException("the environment and the text cannot both go to stdout");
        if (change && input == "-" && args.Get("out") == null) throw new UsageException("give -o for an environment read from stdin");
        var messages = Io.Messages(ctx, output == "-" || args.Get("export") == "-" ? "-" : null);

        foreach (var w in env.Warnings) ctx.Err.WriteLine($"warning: {w}");
        if (args.Has("info")) messages.Write(env.Describe());

        if (!change)
        {
            if (args.Has("export"))
            {
                Io.WriteText(args.Get("export")!, env.ToText(), ctx);
                return Cli.ExitOk;
            }
            if (args.Has("info") && names.Count == 0) return Cli.ExitOk;
            return Print(env, names, args.Has("noheader"), ctx);
        }

        if (args.Get("import") is { } import)
        {
            var vars = UBootEnvironment.ParseText(Io.ReadText(import, ctx));
            if (args.Has("replace")) env.Variables.Clear();
            foreach (var v in vars) env.Set(v.Name, v.Value);
        }
        foreach (var u in args.GetAll("unset")) env.Set(u, null);
        foreach (var s in args.GetAll("set"))
        {
            int eq = s.IndexOf('=');
            if (eq <= 0) throw new UsageException($"--set: expected NAME=VALUE, got '{s}'");
            env.Set(s[..eq], s[(eq + 1)..]);
        }
        if (!args.Has("keep-order")) env.Sort();

        var saved = env.Save(args.Has("both"));
        Io.WriteBytes(output!, saved, ctx);
        if (args.Get("export") is { } export) Io.WriteText(export, env.ToText(), ctx);
        if (output != "-")
        {
            var after = UBootEnvironment.Reload(saved, env);
            var where = after.Copies.Count == 2 ? $", copy {after.ActiveCopy + 1} of 2 active (flags {after.Copies[after.ActiveCopy].Flags})" : "";
            messages.WriteLine($"{output}: {env.Variables.Count} variables, {env.UsedBytes} of {env.DataSize} bytes{where}");
        }
        return Cli.ExitOk;
    }

    private static int Print(UBootEnvironment env, List<string> names, bool valueOnly, CliContext ctx)
    {
        if (valueOnly && names.Count != 1) throw new UsageException("-n needs exactly one variable name");
        if (names.Count == 0)
        {
            foreach (var v in env.Variables) ctx.Out.WriteLine(v);
            return Cli.ExitOk;
        }
        int exit = Cli.ExitOk;
        foreach (var n in names)
        {
            var value = env.Get(n);
            if (value == null)
            {
                ctx.Err.WriteLine($"## Error: \"{n}\" not defined");
                exit = Cli.ExitFailure;
                continue;
            }
            ctx.Out.WriteLine(valueOnly ? value : n + "=" + value);
        }
        return exit;
    }
}

/// <summary>mkenvimage: a binary environment from "name=value" text.</summary>
public sealed class MkEnvCommand : Command
{
    public override string Name => "mkenv";
    public override string Summary => "make a U-Boot environment image from text, as mkenvimage does";
    public override string Arguments => "<input.txt>";

    public override string Details => """
        The text has one "name=value" per line; lines starting with '#' and empty lines are
        skipped, and a backslash at the end of a line keeps the line break in the value. The
        image is the same, byte for byte, as "mkenvimage -s SIZE [-r] [-b] [-p BYTE]" makes.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-s", "--size"], "SIZE", "size of the environment (CONFIG_ENV_SIZE), required"),
        new(["-o", "--out"], "FILE", "output file (default stdout, as mkenvimage)"),
        new(["-r", "--redundant"], null, "redundant environment: a flags byte after the CRC"),
        new(["-b", "--big-endian"], null, "store the CRC big-endian"),
        new(["-p", "--pad"], "BYTE", "filler after the data (default 0xff)"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one text file ('-' for stdin)");
        var size = args.GetInt("size", UBootEnvironment.MinSize) ?? throw new UsageException("the size (-s) is required");
        var pad = args.GetInt("pad", 0, 255) ?? 0xFF;
        var vars = UBootEnvironment.ParseText(Io.ReadText(args.Positional[0], ctx));
        var env = UBootEnvironment.Create(vars, size, args.Has("redundant"), args.Has("big-endian"), (byte)pad);
        var output = args.Get("out") ?? "-";
        Io.WriteBytes(output, env.Save(), ctx);
        if (output != "-") ctx.Out.WriteLine($"{output}: {vars.Count} variables, {env.UsedBytes} of {env.DataSize} bytes used");
        return Cli.ExitOk;
    }
}
