namespace ItbEditor.Cli;

/// <summary>Wrong command line: printed with the usage of the command, exit code 2.</summary>
public sealed class UsageException(string message) : Exception(message);

/// <summary>A failure the command reports as "error: ..." with exit code 1.</summary>
public sealed class CliException(string message) : Exception(message);

/// <summary>One option of a command: "-o FILE" / "--out FILE" / "--out=FILE", or a flag without a value.</summary>
public sealed record OptionSpec(string[] Names, string? ValueName, string Help, bool Repeatable = false)
{
    public bool HasValue => ValueName != null;
    public string Key => Names[^1].TrimStart('-');

    public string Synopsis => string.Join(", ", Names) + (HasValue ? " " + ValueName : "");
}

/// <summary>Parsed command line of one command.</summary>
public sealed class ParsedArgs
{
    private readonly Dictionary<string, List<string>> _values = [];

    public List<string> Positional { get; } = [];

    internal void Add(OptionSpec spec, string value)
    {
        if (!_values.TryGetValue(spec.Key, out var list)) _values[spec.Key] = list = [];
        list.Add(value);
    }

    public bool Has(string key) => _values.ContainsKey(key);

    public string? Get(string key) => _values.TryGetValue(key, out var v) ? v[^1] : null;

    public IReadOnlyList<string> GetAll(string key) => _values.TryGetValue(key, out var v) ? v : [];

    public int? GetInt(string key, int min = int.MinValue, int max = int.MaxValue)
    {
        var s = Get(key);
        if (s == null) return null;
        if (!TryParseNumber(s, out var v) || v < min || v > max)
            throw new UsageException($"--{key}: '{s}' is not a number in the range {min}..{max}");
        return (int)v;
    }

    public uint? GetUInt(string key)
    {
        var s = Get(key);
        if (s == null) return null;
        if (!TryParseNumber(s, out var v) || v < 0 || v > uint.MaxValue)
            throw new UsageException($"--{key}: '{s}' is not a 32-bit unsigned number");
        return (uint)v;
    }

    /// <summary>Decimal or 0x hexadecimal.</summary>
    public static bool TryParseNumber(string s, out long value)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out value);
        return long.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, null, out value);
    }

    /// <summary>
    /// Splits <paramref name="args"/> by <paramref name="specs"/>. Options may come before or after the
    /// positional arguments; "--" ends the options; a lone "-" is a positional argument (stdin/stdout).
    /// </summary>
    public static ParsedArgs Parse(IReadOnlyList<string> args, IReadOnlyList<OptionSpec> specs)
    {
        var result = new ParsedArgs();
        bool optionsEnded = false;
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (optionsEnded || a == "-" || !a.StartsWith('-'))
            {
                result.Positional.Add(a);
                continue;
            }
            if (a == "--")
            {
                optionsEnded = true;
                continue;
            }

            string name = a;
            string? inline = null;
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                int eq = a.IndexOf('=');
                if (eq > 0)
                {
                    name = a[..eq];
                    inline = a[(eq + 1)..];
                }
            }
            var spec = specs.FirstOrDefault(s => s.Names.Contains(name, StringComparer.Ordinal));
            // short option with the value attached: -Iinclude, -DNAME=1
            if (spec == null && !a.StartsWith("--", StringComparison.Ordinal) && a.Length > 2)
            {
                spec = specs.FirstOrDefault(s => s.HasValue && s.Names.Contains(a[..2], StringComparer.Ordinal));
                if (spec != null)
                {
                    name = a[..2];
                    inline = a[2..];
                }
            }
            if (spec == null) throw new UsageException($"unknown option '{name}'");

            if (!spec.HasValue)
            {
                if (inline != null) throw new UsageException($"option '{name}' takes no value");
                result.Add(spec, "");
                continue;
            }
            var value = inline;
            if (value == null)
            {
                if (i + 1 >= args.Count) throw new UsageException($"option '{name}' needs a value ({spec.ValueName})");
                value = args[++i];
            }
            if (!spec.Repeatable && result.Has(spec.Key) && result.Get(spec.Key) != value)
                throw new UsageException($"option '{name}' is given more than once");
            result.Add(spec, value);
        }
        return result;
    }
}
