using System.Text;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;

namespace ItbEditor.Cli;

/// <summary>File access and the loaders shared by the commands.</summary>
internal static class Io
{
    public static readonly UTF8Encoding Utf8 = new(false);

    public static byte[] ReadBytes(string path, CliContext ctx)
    {
        if (path == "-")
        {
            using var stdin = ctx.OpenStdin();
            using var ms = new MemoryStream();
            stdin.CopyTo(ms);
            return ms.ToArray();
        }
        if (Directory.Exists(path)) throw new CliException($"'{path}' is a directory");
        if (!File.Exists(path)) throw new CliException($"'{path}': no such file");
        return File.ReadAllBytes(path);
    }

    public static string ReadText(string path, CliContext ctx) => DecodeText(ReadBytes(path, ctx));

    public static string DecodeText(byte[] bytes)
    {
        // UTF-8 with or without BOM, as the GUI reads sources
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[3..];
        return Encoding.UTF8.GetString(span);
    }

    public static void WriteBytes(string path, byte[] data, CliContext ctx)
    {
        if (path == "-")
        {
            using var stdout = ctx.OpenStdout();
            stdout.Write(data);
            stdout.Flush();
            return;
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, data);
    }

    public static void WriteText(string path, string text, CliContext ctx)
    {
        if (path == "-")
        {
            ctx.Out.Write(text);
            ctx.Out.Flush();
            return;
        }
        WriteBytes(path, Utf8.GetBytes(text), ctx);
    }

    /// <summary>Messages go to stderr when the result itself goes to stdout.</summary>
    public static TextWriter Messages(CliContext ctx, string? output) => output == "-" ? ctx.Err : ctx.Out;

    /// <summary>"dir/name.ext" → "dir/name" + <paramref name="ext"/>; stdin gives stdout.</summary>
    public static string ReplaceExtension(string input, string ext) =>
        input == "-" ? "-" : Path.ChangeExtension(input, ext);

    // ------------------------------------------------------------------ device trees

    public static readonly OptionSpec[] CompileOptions =
    [
        new(["-I", "--include"], "DIR", "add DIR to the #include and /include/ search path", Repeatable: true),
        new(["-D", "--define"], "NAME[=VALUE]", "define a preprocessor macro", Repeatable: true),
        new(["--no-cpp"], null, "do not run the C preprocessor (#include, #define)"),
    ];

    public static readonly OptionSpec[] CheckOptions =
    [
        new(["-W", "--warning"], "CHECK", "turn a dtc check on (-W name) or off (-W no-name)", Repeatable: true),
        new(["--error"], "CHECK", "report a dtc check as an error", Repeatable: true),
        new(["--no-checks"], null, "skip the dtc checks"),
    ];

    /// <summary>-W name / -W no-name / --error name, like dtc.</summary>
    public static DtsCheckOptions CreateCheckOptions(ParsedArgs args)
    {
        var o = new DtsCheckOptions();
        void Add(string spec, HashSet<string> on)
        {
            bool off = spec.StartsWith("no-", StringComparison.Ordinal) || spec.StartsWith("no_", StringComparison.Ordinal);
            var name = off ? spec[3..] : spec;
            if (!DtsChecks.Names.Contains(name))
                throw new UsageException($"unknown check '{name}' (checks: {string.Join(", ", DtsChecks.Names)})");
            (off ? o.Disable : on).Add(name);
        }
        foreach (var w in args.GetAll("warning")) Add(w, o.Enable);
        foreach (var e in args.GetAll("error")) Add(e, o.Errors);
        return o;
    }

    /// <summary>Compiler options like the DTS editor: base directory of the file and its include/ folder.</summary>
    public static DtsCompileOptions CreateCompileOptions(ParsedArgs args, string? sourcePath)
    {
        var o = new DtsCompileOptions { Preprocess = !args.Has("no-cpp"), RunChecks = !args.Has("no-checks") };
        if (o.RunChecks) o.CheckOptions = CreateCheckOptions(args);
        foreach (var dir in args.GetAll("include")) o.IncludePaths.Add(Path.GetFullPath(dir));
        foreach (var d in args.GetAll("define"))
        {
            int eq = d.IndexOf('=');
            var name = eq < 0 ? d : d[..eq];
            if (name.Length == 0) throw new UsageException($"-D '{d}': no macro name");
            o.Defines[name] = eq < 0 ? null : d[(eq + 1)..];
        }
        if (sourcePath != null && sourcePath != "-")
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            o.BaseDirectory = dir;
            if (dir != null && Directory.Exists(Path.Combine(dir, "include")))
                o.IncludePaths.Add(Path.Combine(dir, "include"));
        }
        else
        {
            o.BaseDirectory = Directory.GetCurrentDirectory();
        }
        return o;
    }

    public static string? SourceName(string path) => path == "-" ? null : path;

    /// <summary>Prints compiler messages in the usual "file:line:col: severity: text" form.</summary>
    public static void PrintDiagnostics(IEnumerable<DtsDiagnostic> diagnostics, CliContext ctx)
    {
        foreach (var d in diagnostics.Where(d => d.Severity != DtsSeverity.Info))
            ctx.Err.WriteLine(d.ToString());
    }

    /// <summary>
    /// Reads a device tree: a blob (by its magic) or a source, which is compiled. Sources are compiled with
    /// __symbols__ when <paramref name="symbols"/> is set (overlays need them).
    /// </summary>
    public static FdtTree LoadTree(string path, ParsedArgs args, CliContext ctx, bool symbols = false)
    {
        var bytes = ReadBytes(path, ctx);
        if (FdtBlob.HasMagic(bytes)) return FdtBlob.Read(bytes);
        if (LegacyLooksBinary(bytes))
            throw new CliException($"'{path}' is neither a device tree blob nor a device tree source");
        var options = CreateCompileOptions(args, path);
        options.GenerateSymbols = symbols;
        var r = DtsCompiler.Compile(DecodeText(bytes), SourceName(path), options);
        PrintDiagnostics(r.Diagnostics, ctx);
        if (!r.Success) throw new CliException($"'{path}' does not compile");
        return r.Tree!;
    }

    /// <summary>A NUL byte in the first KiB: not a text file.</summary>
    private static bool LegacyLooksBinary(byte[] bytes) => bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).Contains((byte)0);

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// Private keys for signing: files (.key, .pem with a private key) or directories, whose private keys
    /// are all loaded (like "mkimage -k keydir", which looks up &lt;key-name-hint&gt;.key / .pem there).
    /// </summary>
    public static List<FitSigningKey> LoadSigningKeys(IEnumerable<string> paths)
    {
        var keys = new List<FitSigningKey>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                int before = keys.Count;
                foreach (var f in Directory.EnumerateFiles(path).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".key" or ".pem").Order(StringComparer.Ordinal))
                    if (File.ReadAllText(f).Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                        keys.Add(LoadSigningKey(f));
                if (keys.Count == before) throw new CliException($"no private key (.key, .pem) in the directory '{path}'");
            }
            else
            {
                if (!File.Exists(path)) throw new CliException($"'{path}': no such file");
                keys.Add(LoadSigningKey(path));
            }
        }
        var dup = keys.GroupBy(k => k.Name).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new CliException($"two keys are named '{dup.Key}' ({string.Join(", ", dup.Select(k => k.Source))})");
        return keys;
    }

    private static FitSigningKey LoadSigningKey(string path)
    {
        try
        {
            return FitSigningKey.Load(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new CliException($"'{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Public keys for checking: certificates, public or private PEM keys, U-Boot control DTBs (/signature,
    /// "mkimage -K") and directories of such files.
    /// </summary>
    public static List<FitPublicKey> LoadPublicKeys(IEnumerable<string> paths)
    {
        var keys = new List<FitPublicKey>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                int before = keys.Count;
                foreach (var f in Directory.EnumerateFiles(path).Order(StringComparer.Ordinal))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".crt" or ".pem" or ".key" or ".pub" or ".der" or ".cer" or ".dtb")
                        keys.AddRange(LoadPublicKeyFile(f, fromDirectory: true));
                }
                if (keys.Count == before) throw new CliException($"no key in the directory '{path}'");
            }
            else
            {
                if (!File.Exists(path)) throw new CliException($"'{path}': no such file");
                var loaded = LoadPublicKeyFile(path, fromDirectory: false);
                if (loaded.Count == 0) throw new CliException($"'{path}' holds no key (no /signature node)");
                keys.AddRange(loaded);
            }
        }
        // a .key and its .crt are the same key: keep one
        return keys.GroupBy(k => (k.Name, k.Type, k.Bits, k.Modulus, X: Convert.ToHexString(k.X ?? []), Y: Convert.ToHexString(k.Y ?? [])))
            .Select(g => g.First()).ToList();
    }

    private static List<FitPublicKey> LoadPublicKeyFile(string path, bool fromDirectory)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            if (FdtBlob.HasMagic(bytes)) return FitPublicKey.FromUbootDtb(FdtBlob.Read(bytes), path);
            return [FitPublicKey.FromFile(path)];
        }
        catch (Exception ex) when (fromDirectory && ex is not IOException)
        {
            return []; // other files in a key directory
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new CliException($"'{path}': {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ FIT

    /// <summary>mkimage's reproducible-build rule: the timestamp comes from SOURCE_DATE_EPOCH when it is set.</summary>
    public static uint? TimestampFrom(ParsedArgs args, CliContext ctx)
    {
        if (args.GetUInt("timestamp") is { } t) return t;
        var env = ctx.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        if (string.IsNullOrWhiteSpace(env)) return null;
        if (!uint.TryParse(env.Trim(), out var v)) throw new CliException($"SOURCE_DATE_EPOCH='{env}' is not a number of seconds");
        return v;
    }

    public static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static readonly OptionSpec[] LayoutOptions =
    [
        new(["-E", "--external"], null, "store image data after the FIT structure (data-offset, mkimage -E)"),
        new(["-p", "--position"], "OFFSET", "store image data at a fixed file offset (data-position, mkimage -E -p)"),
        new(["-B", "--align"], "N", "alignment of external image data (mkimage -B; default 4, 8 for flat_dt)"),
        new(["--embedded"], null, "store image data inside the FIT structure (data property)"),
    ];

    /// <summary>Save options from -E/-p/-B/--embedded; <paramref name="original"/> is kept when none is given.</summary>
    public static FitSaveOptions SaveOptionsFrom(ParsedArgs args, FitDataLayout original, uint originalPosition)
    {
        var o = new FitSaveOptions { Layout = original, ExternalPosition = originalPosition };
        int given = (args.Has("external") ? 1 : 0) + (args.Has("embedded") ? 1 : 0);
        if (given > 1) throw new UsageException("--external and --embedded exclude each other");
        if (args.Has("embedded"))
        {
            if (args.Has("position") || args.Has("align")) throw new UsageException("--position and --align need external data");
            o.Layout = FitDataLayout.Embedded;
        }
        if (args.Has("external")) o.Layout = FitDataLayout.External;
        if (args.GetUInt("position") is { } pos)
        {
            o.Layout = FitDataLayout.ExternalAbsolute;
            o.ExternalPosition = pos;
        }
        if (args.GetInt("align", 1, 1 << 20) is { } align)
        {
            if ((align & (align - 1)) != 0) throw new UsageException("--align must be a power of two");
            if (o.Layout == FitDataLayout.Embedded) o.Layout = FitDataLayout.External; // mkimage: -B implies -E
            o.BlockAlign = align;
        }
        return o;
    }

    /// <summary>The smallest "data-position" of a FIT with absolute external data, to keep it on rewrite.</summary>
    public static uint OriginalPosition(byte[] blob)
    {
        var tree = FdtBlob.Read(blob);
        var positions = tree.Root.GetChild("images")?.Children.Select(i => i.GetU32("data-position")).OfType<uint>().ToList();
        return positions is { Count: > 0 } ? positions.Min() : 0;
    }

    public static FitImage LoadFit(string path, CliContext ctx, out byte[] blob)
    {
        blob = ReadBytes(path, ctx);
        if (!FdtBlob.HasMagic(blob)) throw new CliException($"'{path}' is not a FIT image (no device tree magic)");
        var fit = FitImage.Load(blob);
        if (!fit.IsFit) throw new CliException($"'{path}' is a device tree, not a FIT image (no /images node)");
        return fit;
    }
}
