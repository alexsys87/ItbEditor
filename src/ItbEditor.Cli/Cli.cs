using System.Reflection;
using System.Security.Cryptography;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;

namespace ItbEditor.Cli;

/// <summary>Standard streams and environment of one run; tests replace them.</summary>
public sealed class CliContext
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<Stream> OpenStdout { get; init; } = Console.OpenStandardOutput;
    public Func<Stream> OpenStdin { get; init; } = Console.OpenStandardInput;
    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;
}

/// <summary>A subcommand: "itbeditor-cli &lt;name&gt; ...".</summary>
public abstract class Command
{
    public abstract string Name { get; }

    /// <summary>One line for the command list.</summary>
    public abstract string Summary { get; }

    /// <summary>Positional part of the synopsis, e.g. "&lt;input.dts&gt;".</summary>
    public abstract string Arguments { get; }

    /// <summary>Longer description and examples printed by --help.</summary>
    public virtual string Details => "";

    public abstract IReadOnlyList<OptionSpec> Options { get; }

    public abstract int Execute(ParsedArgs args, CliContext ctx);

    internal static readonly OptionSpec Help = new(["-h", "--help"], null, "show this help");

    public string HelpText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"usage: {Cli.ToolName} {Name} [options] {Arguments}".TrimEnd());
        sb.AppendLine();
        sb.AppendLine(Summary);
        if (Details.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Details.TrimEnd());
        }
        sb.AppendLine();
        sb.AppendLine("options:");
        var all = Options.Append(Help).ToList();
        int width = Math.Min(30, all.Max(o => o.Synopsis.Length)) + 2;
        foreach (var o in all)
        {
            var syn = o.Synopsis;
            if (syn.Length >= width) sb.AppendLine("  " + syn).Append(' ', width + 2);
            else sb.Append("  ").Append(syn.PadRight(width));
            sb.AppendLine(o.Help.Replace("\n", "\n" + new string(' ', width + 2)));
        }
        return sb.ToString();
    }
}

/// <summary>Entry point of the command line tool.</summary>
public static class Cli
{
    public const string ToolName = "itbeditor-cli";

    public const int ExitOk = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    public static readonly IReadOnlyList<Command> Commands =
    [
        new CompileCommand(),
        new DecompileCommand(),
        new InfoCommand(),
        new ExtractCommand(),
        new BuildCommand(),
        new SignCommand(),
        new VerifyCommand(),
        new KeygenCommand(),
        new AddKeyCommand(),
        new OverlayCommand(),
        new CheckCommand(),
        new DiffCommand(),
        new CompressCommand(),
        new DecompressCommand(),
        new EnvCommand(),
        new MkEnvCommand(),
    ];

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "?";

    public static int Run(string[] args, CliContext? ctx = null)
    {
        ctx ??= new CliContext();
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help" && args.Length == 1)
        {
            ctx.Out.Write(GeneralHelp());
            return args.Length == 0 ? ExitUsage : ExitOk;
        }
        if (args[0] is "--version" or "-V" or "version")
        {
            ctx.Out.WriteLine($"{ToolName} {Version}");
            return ExitOk;
        }
        var name = args[0];
        var rest = args.Skip(1).ToArray();
        if (name == "help")
        {
            name = args[1];
            rest = ["--help"];
        }
        var command = Commands.FirstOrDefault(c => c.Name == name);
        if (command == null)
        {
            ctx.Err.WriteLine($"{ToolName}: unknown command '{name}'");
            ctx.Err.WriteLine($"Run '{ToolName} --help' for the list of commands.");
            return ExitUsage;
        }

        try
        {
            var parsed = ParsedArgs.Parse(rest, [.. command.Options, Command.Help]);
            if (parsed.Has("help"))
            {
                ctx.Out.Write(command.HelpText());
                return ExitOk;
            }
            return command.Execute(parsed, ctx);
        }
        catch (UsageException ex)
        {
            ctx.Err.WriteLine($"{ToolName} {command.Name}: {ex.Message}");
            ctx.Err.WriteLine($"Run '{ToolName} {command.Name} --help' for usage.");
            return ExitUsage;
        }
        catch (Exception ex) when (IsReported(ex))
        {
            ctx.Err.WriteLine($"{ToolName} {command.Name}: error: {ex.Message}");
            return ExitFailure;
        }
    }

    /// <summary>Errors of the input or the environment, reported by their message alone.</summary>
    private static bool IsReported(Exception ex) => ex is CliException or IOException or UnauthorizedAccessException
        or FdtException or FdtOverlayException or FitSignatureException or InvalidDataException or NotSupportedException
        or CryptographicException or FormatException or ArgumentException or InvalidOperationException;

    public static string GeneralHelp()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{ToolName} {Version} - device tree and U-Boot FIT tool of ITB Editor");
        sb.AppendLine();
        sb.AppendLine($"usage: {ToolName} <command> [options] [arguments]");
        sb.AppendLine();
        sb.AppendLine("commands:");
        int width = Commands.Max(c => c.Name.Length) + 2;
        foreach (var c in Commands) sb.AppendLine($"  {c.Name.PadRight(width)}{c.Summary}");
        sb.AppendLine();
        sb.AppendLine($"Run '{ToolName} <command> --help' for the options of a command.");
        sb.AppendLine("Files named '-' are standard input or output. Numbers may be decimal or 0x hexadecimal.");
        sb.AppendLine("Exit status: 0 success, 1 failure (errors, failed checks, differences), 2 wrong command line.");
        return sb.ToString();
    }
}
