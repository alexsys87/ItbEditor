using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;

namespace ItbEditor.Cli;

/// <summary>Signing options shared by "build" and "sign" (mkimage -k, -K, -r, -c).</summary>
internal static class Signing
{
    public static readonly OptionSpec[] Options =
    [
        new(["-k", "--key"], "PATH", "private key file (.key, .pem) or directory of keys; signature nodes\nare signed with the key named by their key-name-hint", Repeatable: true),
        new(["-K", "--uboot-dtb"], "FILE", "also write the public keys into this U-Boot control DTB (mkimage -K)"),
        new(["-r", "--required"], null, "with -K: mark the keys as required (U-Boot then refuses unsigned images)"),
        new(["-c", "--comment"], "TEXT", "comment stored in the signature nodes (mkimage -c)"),
    ];

    /// <summary>Signs the FIT and, with -K, adds the public keys to the U-Boot DTB. Returns the saved blob.</summary>
    public static byte[] SignAndSave(FitImage fit, FitSaveOptions save, List<FitSigningKey> keys, ParsedArgs args, TextWriter log, uint signTime)
    {
        var names = keys.Select(k => k.Name).ToHashSet();
        foreach (var (owner, sig) in FitSignatures.AllSignatures(fit))
        {
            var hint = sig.GetString("key-name-hint");
            if ((hint == null || !names.Contains(hint)) && sig.GetProperty("value") is not { Length: > 0 })
                log.WriteLine($"warning: {owner.Name}/{sig.Name} stays unsigned: no key named '{hint}' was given");
        }
        var options = new FitSignOptions { Comment = args.Get("comment"), SignerName = "itbeditor-cli", SignerVersion = Cli.Version, Timestamp = signTime };
        var blob = FitSignatures.SignAndSave(fit, save, keys, options);
        foreach (var (owner, sig) in FitSignatures.AllSignatures(fit))
            if (keys.Any(k => k.Name == sig.GetString("key-name-hint")))
                log.WriteLine($"signed {(owner.Parent?.Name == "configurations" ? "configuration" : "image")} {owner.Name}/{sig.Name} ({sig.GetString("algo")}, key {sig.GetString("key-name-hint")})");

        if (args.Get("uboot-dtb") is { } dtbPath)
            AddKeys(fit, keys, dtbPath, args.Has("required"), log);
        else if (args.Has("required"))
            throw new UsageException("-r needs -K");
        return blob;
    }

    /// <summary>mkimage -K: every key that signed something goes to /signature; "required" is "conf" or "image".</summary>
    private static void AddKeys(FitImage fit, List<FitSigningKey> keys, string dtbPath, bool required, TextWriter log)
    {
        if (!File.Exists(dtbPath)) throw new CliException($"'{dtbPath}': no such file (the U-Boot DTB must exist)");
        var bytes = File.ReadAllBytes(dtbPath);
        if (!FdtBlob.HasMagic(bytes)) throw new CliException($"'{dtbPath}' is not a device tree blob");
        var dtb = FdtBlob.Read(bytes);
        var used = new Dictionary<string, (string Algo, bool Conf)>();
        foreach (var (owner, sig) in FitSignatures.AllSignatures(fit))
        {
            var hint = sig.GetString("key-name-hint");
            if (hint == null || keys.All(k => k.Name != hint)) continue;
            bool conf = owner.Parent?.Name == "configurations";
            // mkimage processes images first, then configurations: a key used for both ends as "conf"
            if (!used.TryGetValue(hint, out var u) || conf) used[hint] = (sig.GetString("algo")!, conf || u.Conf);
        }
        foreach (var (hint, (algo, conf)) in used)
        {
            var key = keys.First(k => k.Name == hint);
            FitSignatures.AddKeyToUbootDtb(dtb, key.PublicKey, hint, algo, required ? (conf ? "conf" : "image") : null);
            log.WriteLine($"{dtbPath}: key '{hint}' ({algo}{(required ? ", required " + (conf ? "conf" : "image") : "")})");
        }
        File.WriteAllBytes(dtbPath, FdtBlob.Write(dtb));
    }
}

/// <summary>mkimage -f image.its image.itb.</summary>
public sealed class BuildCommand : Command
{
    public override string Name => "build";
    public override string Summary => "build a FIT image from an image source (.its), optionally signed";
    public override string Arguments => "<image.its>";

    public override string Details => """
        Like "mkimage -f image.its image.itb": /incbin/ data is read relative to the source, hash
        values and the timestamp are filled in. The timestamp is the current time unless -t or
        the SOURCE_DATE_EPOCH environment variable gives one (reproducible builds).

        examples:
          itbeditor-cli build image.its -o image.itb
          itbeditor-cli build image.its -o image.itb -E -B 0x1000
          itbeditor-cli build image.its -o image.itb -k keys -K u-boot.dtb -r
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-o", "--out"], "FILE", "output file (default: the source with .itb; '-' for stdout)"),
        new(["-t", "--timestamp"], "SECONDS", "timestamp to store (default: SOURCE_DATE_EPOCH or now)"),
        .. Io.LayoutOptions,
        .. Signing.Options,
        .. Io.CompileOptions,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one image source");
        var input = args.Positional[0];
        var output = args.Get("out") ?? Io.ReplaceExtension(input, ".itb");
        var save = Io.SaveOptionsFrom(args, FitDataLayout.Embedded, 0);
        save.Timestamp = Io.TimestampFrom(args, ctx);
        var keys = Io.LoadSigningKeys(args.GetAll("key"));
        if (keys.Count == 0 && (args.Has("uboot-dtb") || args.Has("required") || args.Has("comment")))
            throw new UsageException("-K, -r and -c need signing keys (-k)");

        var text = Io.ReadText(input, ctx);
        var r = FitBuilder.Build(text, Io.SourceName(input), save, Io.CreateCompileOptions(args, input));
        // the builder's hint about signing points at the GUI; here -k does it
        var diagnostics = r.Diagnostics.Where(d => !(keys.Count > 0 && d.Message.StartsWith("Signature nodes are not filled", StringComparison.Ordinal)))
            .Select(d => d.Message.StartsWith("Signature nodes are not filled", StringComparison.Ordinal)
                ? d with { Message = "signature nodes stay unsigned; give the keys with -k" }
                : d);
        Io.PrintDiagnostics(diagnostics, ctx);
        if (!r.Success)
        {
            ctx.Err.WriteLine($"{input}: {r.Diagnostics.Count(d => d.Severity == DtsSeverity.Error)} error(s); nothing written");
            return Cli.ExitFailure;
        }

        var blob = keys.Count > 0 ? Signing.SignAndSave(r.Fit!, save, keys, args, Io.Messages(ctx, output), save.Timestamp ?? Io.Now()) : r.Blob!;
        Io.WriteBytes(output, blob, ctx);
        if (output != "-")
            ctx.Out.WriteLine($"{output}: {Fmt.Bytes(blob.Length)}, {r.Fit!.Images.Count} image(s), {r.Fit.Configurations.Count} configuration(s), data {InfoCommand.LayoutName(save.Layout)}");
        return Cli.ExitOk;
    }
}

/// <summary>mkimage -F -k keys image.itb.</summary>
public sealed class SignCommand : Command
{
    public override string Name => "sign";
    public override string Summary => "sign a FIT image (RSA PKCS#1 v1.5 / PSS, ECDSA)";
    public override string Arguments => "<image.itb>";

    public override string Details => """
        Like "mkimage -F -k keys image.itb": every signature node whose key-name-hint names one
        of the keys is signed; the others are left as they are. With --add signature nodes are
        added first, to each configuration (and with --images also to each image).
        The data layout of the image is kept unless -E, -p or --embedded changes it, and so is
        the timestamp (signatures made earlier with other keys stay valid) unless -T or -t is given.

        examples:
          itbeditor-cli sign image.itb -k keys/dev.key
          itbeditor-cli sign image.itb -k dev.key --add sha256 --padding pss -o signed.itb
          itbeditor-cli sign image.itb -k keys -K u-boot.dtb -r
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-o", "--out"], "FILE", "output file (default: overwrite the input)"),
        new(["-a", "--add"], "ALGO", "add signature nodes first: sha256,rsa2048, sha256,ecdsa256, ...; a hash\nalone (sha256) takes the type and size from the key"),
        new(["-n", "--key-name"], "NAME", "with --add: key-name-hint of the new nodes (default: the only key)"),
        new(["--padding"], "PADDING", "with --add: pkcs-1.5 (default) or pss (RSA only)"),
        new(["--images"], null, "with --add: sign the images too, not only the configurations"),
        new(["-T", "--update-timestamp"], null, "set the timestamp to SOURCE_DATE_EPOCH or now (mkimage -t)"),
        new(["-t", "--timestamp"], "SECONDS", "set the timestamp to this value"),
        .. Io.LayoutOptions,
        .. Signing.Options,
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one FIT image");
        var input = args.Positional[0];
        var output = args.Get("out") ?? input;
        var keys = Io.LoadSigningKeys(args.GetAll("key"));
        if (keys.Count == 0) throw new UsageException("no signing key; give one with -k");
        var fit = Io.LoadFit(input, ctx, out var blob);
        var save = Io.SaveOptionsFrom(args, fit.OriginalLayout, Io.OriginalPosition(blob));
        // like mkimage -F: the timestamp is part of every configuration signature, so it stays as it is
        // unless asked for; a new value would break the signatures made earlier with other keys
        if (args.Has("timestamp") || args.Has("update-timestamp"))
        {
            save.Timestamp = Io.TimestampFrom(args, ctx);
            foreach (var (owner, sig) in FitSignatures.SignaturesKept(fit, keys))
                Io.Messages(ctx, output).WriteLine($"warning: the new timestamp breaks {owner.Name}/{sig.Name} (key '{sig.GetString("key-name-hint")}' is not given)");
        }
        else
        {
            save.UpdateTimestamp = fit.Root.GetProperty("timestamp") == null;
            save.Timestamp = fit.Root.GetU32("timestamp");
        }

        if (args.Get("add") is { } add) AddSignatureNodes(fit, add, keys, args, Io.Messages(ctx, output));
        else if (args.Has("key-name") || args.Has("padding") || args.Has("images"))
            throw new UsageException("--key-name, --padding and --images go with --add");

        // the signature nodes record when they were made (mkimage: SOURCE_DATE_EPOCH or now)
        var signed = Signing.SignAndSave(fit, save, keys, args, Io.Messages(ctx, output), Io.TimestampFrom(args, ctx) ?? Io.Now());
        Io.WriteBytes(output, signed, ctx);
        if (output != "-") ctx.Out.WriteLine($"{output}: {Fmt.Bytes(signed.Length)}");
        return Cli.ExitOk;
    }

    /// <summary>Nodes a configuration signature covers; the configuration and its images if that cannot be worked out.</summary>
    private static IEnumerable<string> Covered(FitImage fit, FdtNode conf)
    {
        try
        {
            return FitSignatures.SignedNodes(fit, conf);
        }
        catch (FitSignatureException)
        {
            return conf.Properties.Where(p => FitImage.IsImageReferenceProperty(p.Name)).SelectMany(p => p.AsStringList())
                .Select(n => fit.ImagesNode?.GetChild(n)?.Path).OfType<string>().Append(conf.Path);
        }
    }

    private static void AddSignatureNodes(FitImage fit, string algo, List<FitSigningKey> keys, ParsedArgs args, TextWriter log)
    {
        var keyName = args.Get("key-name");
        if (keyName == null)
        {
            if (keys.Count != 1) throw new UsageException("--add with several keys needs --key-name");
            keyName = keys[0].Name;
        }
        var key = keys.FirstOrDefault(k => k.Name == keyName) ?? throw new UsageException($"no key named '{keyName}' was given with -k");
        if (!algo.Contains(','))
            algo = $"{algo},{(key.PublicKey.Type == FitKeyType.Rsa ? "rsa" : "ecdsa")}{key.PublicKey.Bits}";
        if (!FitSignatureAlgorithm.TryParse(algo, out var parsed))
            throw new UsageException($"unknown algorithm '{algo}' (hash: {string.Join(", ", FitSignatureAlgorithm.Hashes)}; crypto: {string.Join(", ", FitSignatureAlgorithm.Cryptos)})");
        if (!key.PublicKey.Fits(parsed)) throw new CliException($"key '{keyName}' ({key.PublicKey}) does not fit {algo}");
        var padding = args.Get("padding") ?? "pkcs-1.5";
        if (!FitSignatureAlgorithm.Paddings.Contains(padding)) throw new UsageException($"unknown padding '{padding}' (pkcs-1.5, pss)");
        if (padding == "pss" && parsed.KeyType != FitKeyType.Rsa) throw new UsageException("pss padding applies to RSA keys only");

        var owners = fit.Configurations.ToList();
        if (args.Has("images")) owners.InsertRange(0, fit.Images);
        if (owners.Count == 0) throw new CliException("the image has no configurations to sign");
        var adding = new List<FdtNode>();
        foreach (var owner in owners)
        {
            if (FitSignatures.SignatureNodes(owner).Any(s => s.GetString("key-name-hint") == keyName))
                log.WriteLine($"warning: {owner.Name} already has a signature node for key '{keyName}'; not added");
            else
                adding.Add(owner);
        }

        // A configuration signature covers the subnode list of the configuration and of its images
        // (fdt_find_regions), so a new signature node there breaks it unless it is signed again now.
        var broken = FitSignatures.SignaturesKept(fit, keys)
            .Where(x => Covered(fit, x.Owner).Intersect(adding.Select(a => a.Path)).Any())
            .ToList();
        if (broken.Count > 0)
            throw new CliException("new signature nodes would invalidate the existing signatures " +
                string.Join(", ", broken.Select(x => $"{x.Owner.Name}/{x.Signature.Name} (key '{x.Signature.GetString("key-name-hint")}')")) +
                "; give those keys with -k as well, so they are signed again");

        foreach (var owner in adding)
        {
            var node = FitSignatures.AddSignatureNode(owner, algo, keyName, padding);
            log.WriteLine($"added {owner.Name}/{node.Name} ({algo}{(padding == "pss" ? ", pss" : "")}, key {keyName})");
        }
    }
}

/// <summary>Checks hashes, signatures and required keys (fit_check_sign), or the CRCs of a uImage.</summary>
public sealed class VerifyCommand : Command
{
    public override string Name => "verify";
    public override string Summary => "check the hashes and signatures of a FIT image, or the CRCs of a uImage";
    public override string Arguments => "<image>";

    public override string Details => """
        Hash nodes must match their data. Signatures are checked with the keys from -k:
        certificates, PEM keys, or the U-Boot control DTB the image is meant for (/signature,
        as written by mkimage -K). As in U-Boot, the keys marked "required" there must have
        signed the configuration (required = "conf"; with /signature/required-mode = "any" one
        of them is enough) and the images it loads (required = "image"). Without -c every
        configuration is checked. The exit status is 1 if any check fails.

        examples:
          itbeditor-cli verify image.itb
          itbeditor-cli verify image.itb -k u-boot.dtb -c conf-1 --require-signatures
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-k", "--key"], "PATH", "public key: .crt, .pem, .key, U-Boot DTB, or a directory of them", Repeatable: true),
        new(["-s", "--require-signatures"], null, "fail when a signature is missing, unsigned or cannot be checked"),
        new(["-c", "--config"], "NAME", "check only what booting this configuration checks: its images, its\nsignatures and the required keys (default: everything)"),
        new(["-q", "--quiet"], null, "print only failures"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected one image");
        var input = args.Positional[0];
        var data = Io.ReadBytes(input, ctx);
        bool quiet = args.Has("quiet");
        int failures = 0, warnings = 0;
        var lines = new List<(string What, string Status, string? Note)>();

        void Report(string what, string status, bool fail = false, bool warn = false, string? note = null)
        {
            if (fail) failures++;
            if (warn) warnings++;
            if (!quiet || fail) lines.Add((what, status, note));
        }

        int Finish()
        {
            int width = lines.Count == 0 ? 0 : Math.Min(56, lines.Max(l => l.What.Length));
            foreach (var (what, status, note) in lines)
                ctx.Out.WriteLine($"{what.PadRight(width)}  {status}{(note != null ? $"  ({note})" : "")}");
            if (failures > 0)
            {
                ctx.Err.WriteLine($"{input}: {failures} check(s) failed");
                return Cli.ExitFailure;
            }
            ctx.Out.WriteLine(warnings > 0 ? $"{input}: OK, {warnings} warning(s)" : $"{input}: OK");
            return Cli.ExitOk;
        }

        if (LegacyUImage.IsLegacy(data))
        {
            if (args.Has("key") || args.Has("require-signatures")) throw new UsageException("a legacy uImage has no signatures");
            var u = LegacyUImage.Parse(data);
            Report("header CRC", u.HeaderCrcValid ? "OK" : "FAIL", !u.HeaderCrcValid);
            Report("data CRC", u.DataCrcValid ? "OK" : "FAIL", !u.DataCrcValid, note: u.Truncated ? "file truncated" : null);
            return Finish();
        }

        var fit = Io.LoadFit(input, ctx, out _);
        var keys = Io.LoadPublicKeys(args.GetAll("key"));
        bool requireSigs = args.Has("require-signatures");
        FdtNode? selected = null;
        if (args.Get("config") is { } confName)
            selected = fit.ConfigurationsNode?.GetChild(confName) ?? throw new CliException($"no configuration '{confName}'");
        // with -c only what booting that configuration checks: its images and its signatures
        var relevant = selected == null ? fit.Images.ToHashSet() : ReferencedImages(fit, selected).ToHashSet();

        foreach (var b in fit.FindBrokenReferences()) Report($"reference {b}", "FAIL", fail: true, note: "no such image");

        foreach (var img in fit.Images.Where(relevant.Contains))
            if (!FitImage.HashNodes(img).Any())
                Report($"image {img.Name}", "NO HASH", warn: true, note: "U-Boot loads it unchecked");
        foreach (var h in fit.VerifyHashes().Where(h => relevant.Contains(h.Image)))
        {
            var what = $"image {h.Image.Name}/{h.Node.Name} {h.Algo}";
            switch (h.Status)
            {
                case HashStatus.Ok: Report(what, "OK"); break;
                case HashStatus.Mismatch: Report(what, "FAIL", true, note: $"stored {Short(h.Expected)}, data {Short(h.Actual)}"); break;
                case HashStatus.Missing: Report(what, "FAIL", true, note: "no value"); break;
                case HashStatus.NoData: Report(what, "FAIL", true, note: "the image has no data"); break;
                default: Report(what, "FAIL", true, note: "unsupported algorithm"); break;
            }
        }

        var checks = FitSignatures.Verify(fit, data, keys)
            .Where(c => selected == null || c.Owner == selected || relevant.Contains(c.Owner)).ToList();
        if (checks.Count == 0 && requireSigs) Report("signatures", "FAIL", true, note: "the image is not signed");
        foreach (var c in checks)
        {
            var what = $"{(c.IsConfiguration ? "config" : "image")} {c.Owner.Name}/{c.Node.Name} {c.Algo}{(c.Padding == "pss" ? ",pss" : "")}";
            switch (c.Status)
            {
                case FitSignatureStatus.Valid: Report(what, "OK", note: $"key {c.KeyUsed}"); break;
                case FitSignatureStatus.ValidLegacyOnly:
                    Report(what, "LEGACY", fail: requireSigs, warn: !requireSigs, note: $"key {c.KeyUsed}; valid only over hashed-nodes, current U-Boot rejects it");
                    break;
                case FitSignatureStatus.Invalid:
                    Report(what, "FAIL", true, note: keys.Any(k => k.Name == c.KeyNameHint)
                        ? $"bad signature for key '{c.KeyNameHint}'"
                        : $"no key named '{c.KeyNameHint}'; the other keys of this type do not match");
                    break;
                case FitSignatureStatus.NoKey:
                    Report(what, "NO KEY", fail: requireSigs, warn: !requireSigs, note: keys.Count == 0 ? "give keys with -k" : $"no key '{c.KeyNameHint}' of this type");
                    break;
                case FitSignatureStatus.NotSigned: Report(what, "UNSIGNED", fail: requireSigs, warn: !requireSigs); break;
                case FitSignatureStatus.Unsupported: Report(what, "FAIL", true, note: $"unsupported algorithm or padding '{c.Padding}'"); break;
                default: Report(what, "FAIL", true, note: c.Message); break;
            }
        }

        // keys marked required in the U-Boot DTB: fit_config_verify_required_keys() for the configuration
        // that boots (all of them, or the one of -c), fit_image_verify_required_sigs() for its images
        var configs = selected == null ? fit.Configurations.ToList() : [selected];
        foreach (var group in keys.Where(k => k.Required is "conf" or "image").GroupBy(k => k.Source))
        {
            var confKeys = group.Where(k => k.Required == "conf").ToList();
            var imageKeys = group.Where(k => k.Required == "image").ToList();
            bool any = RequiredModeAny(group.Key);
            var source = Path.GetFileName(group.Key);
            foreach (var conf in confKeys.Count > 0 ? configs : [])
            {
                var by = confKeys.Where(k => checks.Any(c => c.Owner == conf && c.Status == FitSignatureStatus.Valid && c.KeyUsed == k.Name)).ToList();
                var missing = confKeys.Except(by).ToList();
                bool ok = any ? by.Count > 0 : missing.Count == 0;
                var names = string.Join(", ", confKeys.Select(k => k.Name));
                Report($"config {conf.Name}: required keys of {source}", ok ? "OK" : "FAIL", !ok,
                    note: ok ? $"{(any ? "any" : "all")} of {names}; signed by {string.Join(", ", by.Select(k => k.Name))}"
                             : any ? $"signed by none of {names}" : $"not signed by {string.Join(", ", missing.Select(k => k.Name))}");
            }
            var images = configs.SelectMany(c => ReferencedImages(fit, c)).Distinct().ToList();
            foreach (var key in imageKeys)
                foreach (var img in images)
                {
                    bool ok = checks.Any(c => c.Owner == img && c.Status == FitSignatureStatus.Valid && c.KeyUsed == key.Name);
                    Report($"image {img.Name}: required key {key.Name}", ok ? "OK" : "FAIL", !ok, note: ok ? null : "not signed by this key");
                }
        }
        return Finish();
    }

    /// <summary>/signature/required-mode = "any" in a U-Boot DTB: one required configuration key is enough.</summary>
    private static bool RequiredModeAny(string source)
    {
        try
        {
            var bytes = File.ReadAllBytes(source);
            return FdtBlob.HasMagic(bytes) && FdtBlob.Read(bytes).Root.GetChild("signature")?.GetString("required-mode") == "any";
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The images a configuration loads: every image reference property.</summary>
    private static IEnumerable<FdtNode> ReferencedImages(FitImage fit, FdtNode conf) =>
        conf.Properties.Where(p => FitImage.IsImageReferenceProperty(p.Name))
            .SelectMany(p => p.AsStringList())
            .Select(n => fit.ImagesNode?.GetChild(n))
            .OfType<FdtNode>();

    private static string? Short(string? hex) => hex == null ? null : hex.Length > 16 ? hex[..16] + "…" : hex;

}

/// <summary>openssl genpkey + req -x509, as the U-Boot documentation does it.</summary>
public sealed class KeygenCommand : Command
{
    public override string Name => "keygen";
    public override string Summary => "create a signing key pair (RSA .key + .crt, or ECDSA .pem)";
    public override string Arguments => "<name>";

    public override string Details => """
        The files are named after the key, which is also the key-name-hint of the signature
        nodes it signs: RSA writes <name>.key and a self-signed <name>.crt, ECDSA <name>.pem.
        Existing files are never overwritten.
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-t", "--type"], "TYPE", $"{string.Join(", ", FitSignatureAlgorithm.Cryptos)} (default rsa2048)"),
        new(["-d", "--dir"], "DIR", "output directory (default: current directory)"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected the key name");
        var name = args.Positional[0];
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/'))
            throw new UsageException($"'{name}' cannot be a file name");
        var type = args.Get("type") ?? "rsa2048";
        if (!FitSignatureAlgorithm.Cryptos.Contains(type)) throw new UsageException($"unknown key type '{type}' ({string.Join(", ", FitSignatureAlgorithm.Cryptos)})");
        var dir = args.Get("dir") ?? ".";
        var ext = type.StartsWith("rsa", StringComparison.Ordinal) ? new[] { ".key", ".crt" } : [".pem"];
        foreach (var e in ext)
            if (File.Exists(Path.Combine(dir, name + e))) throw new CliException($"'{Path.Combine(dir, name + e)}' already exists");
        foreach (var f in FitSigningKey.Generate(dir, name, type)) ctx.Out.WriteLine(f);
        return Cli.ExitOk;
    }
}

/// <summary>mkimage -K without signing: puts a public key into a U-Boot control DTB.</summary>
public sealed class AddKeyCommand : Command
{
    public override string Name => "add-key";
    public override string Summary => "write a public key into a U-Boot control DTB (/signature)";
    public override string Arguments => "<u-boot.dtb>";

    public override string Details => """
        U-Boot checks FIT signatures with the keys in /signature of its own device tree. RSA keys
        become /signature/key-<name>, ECDSA keys /signature/<name>, with the properties
        mkimage -K writes.

        example:
          itbeditor-cli add-key u-boot.dtb -k keys/dev.crt -r conf
        """;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new(["-k", "--key"], "FILE", "public key: certificate (.crt), PEM public or private key"),
        new(["-n", "--key-name"], "NAME", "key name (default: the file name without extension)"),
        new(["-a", "--algo"], "ALGO", "algorithm stored with the key (default: sha256 with the key's type)"),
        new(["-r", "--required"], "WHAT", "conf or image: U-Boot then requires this key's signature"),
        new(["-o", "--out"], "FILE", "output file (default: overwrite the input)"),
    ];

    public override int Execute(ParsedArgs args, CliContext ctx)
    {
        if (args.Positional.Count != 1) throw new UsageException("expected the U-Boot DTB");
        var input = args.Positional[0];
        var keyPath = args.Get("key") ?? throw new UsageException("no key; give it with -k");
        if (!File.Exists(keyPath)) throw new CliException($"'{keyPath}': no such file");
        var key = FitPublicKey.FromFile(keyPath);
        var name = args.Get("key-name") ?? key.Name;
        var algo = args.Get("algo") ?? $"sha256,{(key.Type == FitKeyType.Rsa ? "rsa" : "ecdsa")}{key.Bits}";
        if (!FitSignatureAlgorithm.TryParse(algo, out var parsed)) throw new UsageException($"unknown algorithm '{algo}'");
        if (!key.Fits(parsed)) throw new CliException($"key {key} does not fit {algo}");
        var required = args.Get("required");
        if (required is not (null or "conf" or "image")) throw new UsageException("--required is conf or image");

        var bytes = Io.ReadBytes(input, ctx);
        if (!FdtBlob.HasMagic(bytes)) throw new CliException($"'{input}' is not a device tree blob");
        var dtb = FdtBlob.Read(bytes);
        var node = FitSignatures.AddKeyToUbootDtb(dtb, key, name, algo, required);
        var output = args.Get("out") ?? input;
        var blob = FdtBlob.Write(dtb);
        Io.WriteBytes(output, blob, ctx);
        Io.Messages(ctx, output).WriteLine($"{output}: {node.Path} ({key}, {algo}{(required != null ? ", required " + required : "")})");
        return Cli.ExitOk;
    }
}
