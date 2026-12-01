using System.Text;
using ItbEditor.Cli;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;

namespace ItbEditor.Core.Tests;

public class CliTests
{
    private static string DataPath(params string[] parts) => Path.Combine([AppContext.BaseDirectory, "Data", .. parts]);

    private sealed class Run
    {
        public int Exit;
        public string Out = "";
        public string Err = "";
        public byte[] Stdout = [];
    }

    /// <summary>Runs the tool in-process; SOURCE_DATE_EPOCH and stdin come from the arguments, not the machine.</summary>
    private static Run Cli(string[] args, string? sourceDateEpoch = null, byte[]? stdin = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var stdout = new MemoryStream();
        var ctx = new CliContext
        {
            Out = o,
            Err = e,
            OpenStdout = () => new NonClosing(stdout),
            OpenStdin = () => new MemoryStream(stdin ?? []),
            GetEnvironmentVariable = name => name == "SOURCE_DATE_EPOCH" ? sourceDateEpoch : null,
        };
        int exit = ItbEditor.Cli.Cli.Run(args, ctx);
        return new Run { Exit = exit, Out = o.ToString(), Err = e.ToString(), Stdout = stdout.ToArray() };
    }

    private sealed class NonClosing(Stream inner) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    private static string Text(FdtTree t) =>
        DtsDecompiler.Decompile(t, new DtsDecompileOptions { LabelsFromSymbols = false, ResolvePhandles = false, WriteTreeLabels = false });

    private static string Text(byte[] dtb) => Text(FdtBlob.Read(dtb));

    // ------------------------------------------------------------------ command line

    [Fact]
    public void Help_version_and_wrong_command_lines()
    {
        var help = Cli(["--help"]);
        Assert.Equal(0, help.Exit);
        foreach (var c in ItbEditor.Cli.Cli.Commands) Assert.Contains(c.Name, help.Out);

        Assert.Equal(0, Cli(["--version"]).Exit);
        Assert.Equal(2, Cli([]).Exit);
        Assert.Equal(2, Cli(["frobnicate"]).Exit);

        var cmdHelp = Cli(["help", "build"]);
        Assert.Equal(0, cmdHelp.Exit);
        Assert.Contains("--uboot-dtb", cmdHelp.Out);

        var bad = Cli(["compile", "--bogus", "x.dts"]);
        Assert.Equal(2, bad.Exit);
        Assert.Contains("unknown option '--bogus'", bad.Err);
        Assert.Equal(2, Cli(["compile", "a.dts", "-o", "a.dtb", "-o", "b.dtb"]).Exit);
        Assert.Equal(2, Cli(["compile", "-o"]).Exit);
    }

    [Fact]
    public void Options_take_values_in_every_usual_form()
    {
        var specs = new[]
        {
            new OptionSpec(["-I", "--include"], "DIR", "", Repeatable: true),
            new OptionSpec(["-o", "--out"], "FILE", ""),
            new OptionSpec(["-@", "--symbols"], null, ""),
        };
        var a = ParsedArgs.Parse(["-Ia", "--include=b", "-I", "c", "in.dts", "--out=x.dtb", "-@", "--", "-weird"], specs);
        Assert.Equal(["a", "b", "c"], a.GetAll("include"));
        Assert.Equal("x.dtb", a.Get("out"));
        Assert.True(a.Has("symbols"));
        Assert.Equal(["in.dts", "-weird"], a.Positional);
        Assert.Throws<UsageException>(() => ParsedArgs.Parse(["--symbols=1"], specs));
    }

    // ------------------------------------------------------------------ dtc

    [Fact]
    public void Compile_matches_dtc_and_decompile_round_trips()
    {
        using var tmp = new TempDir();
        var dtb = tmp.File("base.dtb");
        var r = Cli(["compile", "-@", DataPath("overlay", "base.dts"), "-o", dtb]);
        Assert.Equal(0, r.Exit);
        // base.dtb was made with "dtc -@"
        Assert.Equal(File.ReadAllBytes(DataPath("overlay", "base.dtb")), File.ReadAllBytes(dtb));

        var dts = tmp.File("back.dts");
        Assert.Equal(0, Cli(["decompile", dtb, "-o", dts]).Exit);
        Assert.Equal(0, Cli(["compile", dts, "-o", tmp.File("again.dtb")]).Exit);
        Assert.Equal(Text(File.ReadAllBytes(dtb)), Text(File.ReadAllBytes(tmp.File("again.dtb"))));

        // decompile to stdout, compile from stdin to stdout
        var text = Cli(["decompile", dtb]).Out;
        var piped = Cli(["compile", "-", "-o", "-"], stdin: Encoding.UTF8.GetBytes(text));
        Assert.Equal(0, piped.Exit);
        Assert.Equal(Text(File.ReadAllBytes(dtb)), Text(piped.Stdout));
    }

    [Fact]
    public void Compile_overlay_defaults_to_dtbo_and_reports_errors()
    {
        using var tmp = new TempDir();
        File.Copy(DataPath("overlay", "overlay.dtso"), tmp.File("ov.dtso"));
        Assert.Equal(0, Cli(["compile", "-@", tmp.File("ov.dtso")]).Exit);
        Assert.Equal(File.ReadAllBytes(DataPath("overlay", "overlay.dtbo")), File.ReadAllBytes(tmp.File("ov.dtbo")));

        File.WriteAllText(tmp.File("bad.dts"), "/dts-v1/;\n/ {\n\tfoo = <&nowhere>;\n};\n");
        var r = Cli(["compile", tmp.File("bad.dts")]);
        Assert.Equal(1, r.Exit);
        Assert.Contains("bad.dts:3:", r.Err);
        Assert.False(File.Exists(tmp.File("bad.dtb")));
    }

    [Fact]
    public void Compile_uses_include_paths_and_defines()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(tmp.File("inc"));
        File.WriteAllText(tmp.File("inc/vals.h"), "#define VAL 0x2a\n");
        File.WriteAllText(tmp.File("b.dts"), "/dts-v1/;\n#include <vals.h>\n/ { a = <VAL>; b = <EXTRA>; };\n");
        Assert.Equal(1, Cli(["compile", tmp.File("b.dts")]).Exit);
        var r = Cli(["compile", "-I", tmp.File("inc"), "-DEXTRA=7", tmp.File("b.dts"), "-o", "-"]);
        Assert.Equal(0, r.Exit);
        var root = FdtBlob.Read(r.Stdout).Root;
        Assert.Equal(0x2au, root.GetU32("a"));
        Assert.Equal(7u, root.GetU32("b"));
    }

    // ------------------------------------------------------------------ FIT

    private const string Its = """
        /dts-v1/;
        / {
        	description = "CLI test";
        	#address-cells = <1>;
        	images {
        		kernel-1 {
        			description = "Linux"; data = /incbin/("kernel.bin");
        			type = "kernel"; arch = "arm64"; os = "linux"; compression = "gzip";
        			load = <0x80080000>; entry = <0x80080000>;
        			hash-1 { algo = "sha256"; };
        		};
        		fdt-1 {
        			description = "DTB"; data = /incbin/("board.dtb");
        			type = "flat_dt"; arch = "arm64"; compression = "none";
        			hash-1 { algo = "crc32"; };
        		};
        	};
        	configurations {
        		default = "conf-1";
        		conf-1 {
        			description = "boot"; kernel = "kernel-1"; fdt = "fdt-1";
        			signature-1 { algo = "sha256,rsa2048"; key-name-hint = "dev"; };
        		};
        		conf-2 {
        			description = "ec"; kernel = "kernel-1"; fdt = "fdt-1";
        			signature-1 { algo = "sha256,ecdsa256"; key-name-hint = "ec"; };
        		};
        	};
        };
        """;

    private static byte[] Kernel()
    {
        var raw = new byte[20000];
        new Random(5).NextBytes(raw.AsSpan(0, 5000));
        return Util.Compression.GzipCompress(raw);
    }

    private static void WriteSources(TempDir tmp)
    {
        File.WriteAllText(tmp.File("image.its"), Its);
        File.WriteAllBytes(tmp.File("kernel.bin"), Kernel());
        File.Copy(DataPath("overlay", "base.dtb"), tmp.File("board.dtb"));
    }

    [Fact]
    public void Build_is_reproducible_and_extract_gives_the_data_back()
    {
        using var tmp = new TempDir();
        WriteSources(tmp);
        var a = Cli(["build", tmp.File("image.its"), "-o", tmp.File("a.itb")], sourceDateEpoch: "1700000000");
        Assert.Equal(0, a.Exit);
        Assert.Contains("signature nodes stay unsigned", a.Err);
        Assert.Equal(0, Cli(["build", tmp.File("image.its"), "-o", tmp.File("b.itb"), "-t", "1700000000"]).Exit);
        var blob = File.ReadAllBytes(tmp.File("a.itb"));
        Assert.Equal(blob, File.ReadAllBytes(tmp.File("b.itb")));
        Assert.Equal(1700000000u, FitImage.Load(blob).Root.GetU32("timestamp"));

        var info = Cli(["info", tmp.File("a.itb")]);
        Assert.Equal(0, info.Exit);
        Assert.Contains("Image 0 (kernel-1)", info.Out);
        Assert.Contains("data embedded", info.Out);

        Assert.Equal(0, Cli(["extract", tmp.File("a.itb"), "-d", tmp.File("out")]).Exit);
        Assert.Equal(File.ReadAllBytes(tmp.File("kernel.bin")), File.ReadAllBytes(tmp.File("out/kernel-1.bin.gz")));
        Assert.Equal(File.ReadAllBytes(tmp.File("board.dtb")), File.ReadAllBytes(tmp.File("out/fdt-1.dtb")));

        var raw = Cli(["extract", tmp.File("a.itb"), "-i", "kernel-1", "-x", "-o", "-"]);
        Assert.Equal(0, raw.Exit);
        Assert.Equal(Util.Compression.GzipDecompress(Kernel()), raw.Stdout);
        Assert.Equal(1, Cli(["extract", tmp.File("a.itb"), "-i", "nope", "-d", tmp.File("x")]).Exit);
        Assert.Equal(2, Cli(["extract", tmp.File("a.itb"), "-o", tmp.File("x.bin")]).Exit);
    }

    [Theory]
    [InlineData(new string[0], FitDataLayout.Embedded)]
    [InlineData(new[] { "-E" }, FitDataLayout.External)]
    [InlineData(new[] { "-E", "-B", "0x200" }, FitDataLayout.External)]
    [InlineData(new[] { "-p", "0x4000" }, FitDataLayout.ExternalAbsolute)]
    public void Its_export_and_rebuild_give_the_same_image(string[] layout, FitDataLayout expected)
    {
        using var tmp = new TempDir();
        WriteSources(tmp);
        Assert.Equal(0, Cli(["build", tmp.File("image.its"), "-o", tmp.File("a.itb"), .. layout], sourceDateEpoch: "1700000000").Exit);
        var blob = File.ReadAllBytes(tmp.File("a.itb"));
        Assert.Equal(expected, FitImage.Load(blob).OriginalLayout);

        Assert.Equal(0, Cli(["extract", tmp.File("a.itb"), "--its", tmp.File("src/re.its")]).Exit);
        Assert.Equal(0, Cli(["build", tmp.File("src/re.its"), "-o", tmp.File("b.itb"), .. layout], sourceDateEpoch: "1700000000").Exit);
        Assert.Equal(blob, File.ReadAllBytes(tmp.File("b.itb")));
        Assert.Equal(0, Cli(["diff", tmp.File("a.itb"), tmp.File("b.itb")]).Exit);
    }

    [Fact]
    public void Build_signs_writes_the_keys_and_verify_checks_like_uboot()
    {
        using var tmp = new TempDir();
        WriteSources(tmp);
        File.Copy(DataPath("sig", "base.dtb"), tmp.File("u-boot.dtb"));
        var keys = DataPath("sig", "keys");
        var r = Cli(["build", tmp.File("image.its"), "-o", tmp.File("s.itb"), "-k", keys, "-K", tmp.File("u-boot.dtb"), "-r"]);
        Assert.Equal(0, r.Exit);
        Assert.Contains("signed configuration conf-1/signature-1", r.Out);

        var dtb = FdtBlob.Read(File.ReadAllBytes(tmp.File("u-boot.dtb")));
        Assert.Equal("conf", dtb.FindNode("/signature/key-dev")!.GetString("required"));
        Assert.Equal("conf", dtb.FindNode("/signature/ec")!.GetString("required"));
        Assert.Null(dtb.FindNode("/signature/key-big")); // signed nothing

        // U-Boot: every required key must have signed the configuration that boots
        var ok = Cli(["verify", tmp.File("s.itb"), "-k", tmp.File("u-boot.dtb"), "-s"]);
        Assert.Equal(1, ok.Exit);
        Assert.Contains("config conf-1: required keys of u-boot.dtb", ok.Out);
        Assert.Contains("not signed by ec", ok.Out);

        // required-mode = "any": one of them is enough
        dtb.FindNode("/signature")!.SetString("required-mode", "any");
        File.WriteAllBytes(tmp.File("any.dtb"), FdtBlob.Write(dtb));
        var any = Cli(["verify", tmp.File("s.itb"), "-k", tmp.File("any.dtb"), "-s"]);
        Assert.True(any.Exit == 0, any.Out + any.Err);
        Assert.Equal(0, Cli(["verify", tmp.File("s.itb"), "-k", Path.Combine(keys, "dev.crt"), "-c", "conf-1", "-s"]).Exit);
        // conf-2 is signed with "ec", which dev.crt cannot check
        Assert.Equal(1, Cli(["verify", tmp.File("s.itb"), "-k", Path.Combine(keys, "dev.crt"), "-s"]).Exit);
        Assert.Equal(0, Cli(["verify", tmp.File("s.itb"), "-k", Path.Combine(keys, "dev.crt")]).Exit); // without -s: a warning

        // a changed byte of image data breaks its hash and the configuration signatures
        var blob = File.ReadAllBytes(tmp.File("s.itb"));
        var fit = FitImage.Load(blob);
        var data = FitImage.GetData(fit.ImagesNode!.GetChild("kernel-1")!);
        int at = blob.AsSpan().IndexOf(data) + 100;
        blob[at] ^= 0xff;
        File.WriteAllBytes(tmp.File("bad.itb"), blob);
        var bad = Cli(["verify", tmp.File("bad.itb"), "-k", tmp.File("any.dtb")]);
        Assert.Equal(1, bad.Exit);
        Assert.Contains("kernel-1/hash-1 sha256", bad.Out);
    }

    [Fact]
    public void Sign_adds_nodes_keeps_the_layout_and_verifies_mkimage_images()
    {
        using var tmp = new TempDir();
        WriteSources(tmp);
        Assert.Equal(0, Cli(["build", tmp.File("image.its"), "-o", tmp.File("a.itb"), "-E"]).Exit);
        var key = DataPath("sig", "keys", "big.key");
        var r = Cli(["sign", tmp.File("a.itb"), "-k", key, "--add", "sha512", "--padding", "pss", "--images", "-o", tmp.File("s.itb")]);
        Assert.Equal(0, r.Exit);
        Assert.Contains("added conf-1/signature-2 (sha512,rsa4096, pss, key big)", r.Out);
        Assert.Contains("stays unsigned: no key named 'dev'", r.Out);
        var fit = FitImage.Load(File.ReadAllBytes(tmp.File("s.itb")));
        Assert.Equal(FitDataLayout.External, fit.OriginalLayout);
        Assert.Equal("pss", fit.ImagesNode!.GetChild("fdt-1")!.GetChild("signature-1")!.GetString("padding"));

        var v = Cli(["verify", tmp.File("s.itb"), "-k", DataPath("sig", "keys", "big.crt")]);
        Assert.Equal(0, v.Exit);
        Assert.Contains("config conf-1/signature-2 sha512,rsa4096,pss", v.Out);
        Assert.Contains("UNSIGNED", v.Out); // conf-1/signature-1 for "dev"

        Assert.Equal(2, Cli(["sign", tmp.File("a.itb")]).Exit);
        Assert.Equal(1, Cli(["sign", tmp.File("a.itb"), "-k", key, "-o", tmp.File("x.itb")]).Exit); // no node for "big"

        // images signed by mkimage: all checks pass except the configuration mkimage 2025.10 signs the legacy way
        var mk = Cli(["verify", DataPath("sig", "mkimage-signed-external.itb"), "-k", DataPath("sig", "keys")]);
        Assert.Equal(0, mk.Exit);
        Assert.Contains("LEGACY", mk.Out);
        Assert.Equal(1, Cli(["verify", DataPath("sig", "mkimage-signed-external.itb"), "-k", DataPath("sig", "keys"), "-s"]).Exit);
        Assert.Equal(0, Cli(["verify", DataPath("sig", "mkimage-signed-external.itb"), "-k", DataPath("sig", "keys"), "-s", "-c", "conf-pss"]).Exit);
    }

    [Fact]
    public void Sign_keeps_the_timestamp_and_refuses_to_break_other_signatures()
    {
        using var tmp = new TempDir();
        WriteSources(tmp);
        var keys = DataPath("sig", "keys");
        Assert.Equal(0, Cli(["build", tmp.File("image.its"), "-o", tmp.File("s.itb"), "-k", keys], sourceDateEpoch: "1700000000").Exit);
        Assert.Equal(0, Cli(["verify", tmp.File("s.itb"), "-k", keys, "-s"]).Exit);

        // a configuration signature covers the subnodes of the configuration and its images
        var add = Cli(["sign", tmp.File("s.itb"), "-k", Path.Combine(keys, "big.key"), "--add", "sha512", "-o", tmp.File("x.itb")]);
        Assert.Equal(1, add.Exit);
        Assert.Contains("would invalidate the existing signatures conf-1/signature-1 (key 'dev')", add.Err);
        Assert.False(File.Exists(tmp.File("x.itb")));
        var all = Cli(["sign", tmp.File("s.itb"), "-k", keys, "--add", "sha512", "-n", "big", "-o", tmp.File("all.itb")]);
        Assert.True(all.Exit == 0, all.Err);
        Assert.Equal(0, Cli(["verify", tmp.File("all.itb"), "-k", keys, "-s"]).Exit);

        // like mkimage -F, signing again with one key keeps the timestamp the other signatures cover
        Assert.Equal(0, Cli(["sign", tmp.File("s.itb"), "-k", Path.Combine(keys, "dev.key")], sourceDateEpoch: "1800000000").Exit);
        Assert.Equal(1700000000u, FitImage.Load(File.ReadAllBytes(tmp.File("s.itb"))).Root.GetU32("timestamp"));
        Assert.Equal(0, Cli(["verify", tmp.File("s.itb"), "-k", keys, "-s"]).Exit);

        // -T sets a new one and says which signature that breaks
        var t = Cli(["sign", tmp.File("s.itb"), "-k", Path.Combine(keys, "dev.key"), "-T"], sourceDateEpoch: "1800000000");
        Assert.Equal(0, t.Exit);
        Assert.Contains("the new timestamp breaks conf-2/signature-1 (key 'ec' is not given)", t.Out);
        Assert.Equal(1800000000u, FitImage.Load(File.ReadAllBytes(tmp.File("s.itb"))).Root.GetU32("timestamp"));
        var v = Cli(["verify", tmp.File("s.itb"), "-k", keys]);
        Assert.Equal(1, v.Exit);
        Assert.Contains("config conf-2/signature-1 sha256,ecdsa256", v.Out);
    }

    [Fact]
    public void Keygen_and_add_key_write_keys_uboot_can_use()
    {
        using var tmp = new TempDir();
        var r = Cli(["keygen", "-t", "ecdsa384", "-d", tmp.Path, "board"]);
        Assert.Equal(0, r.Exit);
        Assert.True(File.Exists(tmp.File("board.pem")));
        Assert.Equal(1, Cli(["keygen", "-t", "ecdsa384", "-d", tmp.Path, "board"]).Exit); // never overwrites
        Assert.Equal(2, Cli(["keygen", "-t", "rsa1024", "-d", tmp.Path, "x"]).Exit);

        File.Copy(DataPath("sig", "base.dtb"), tmp.File("u-boot.dtb"));
        Assert.Equal(0, Cli(["add-key", tmp.File("u-boot.dtb"), "-k", tmp.File("board.pem"), "-r", "image"]).Exit);
        var keys = FitPublicKey.FromUbootDtb(FdtBlob.Read(File.ReadAllBytes(tmp.File("u-boot.dtb"))), "u-boot.dtb");
        var k = Assert.Single(keys);
        Assert.Equal("board", k.Name);
        Assert.Equal("image", k.Required);
        Assert.Equal("sha256,ecdsa384", k.Algo);
    }

    // ------------------------------------------------------------------ overlays, diff, compression

    [Fact]
    public void Overlay_gives_what_fdtoverlay_gives()
    {
        using var tmp = new TempDir();
        string O(string n) => DataPath("overlay", n);
        var r = Cli(["overlay", O("base.dtb"), O("overlay.dtbo"), O("second.dtbo"), "--libfdt-phandles", "-o", tmp.File("m.dtb")]);
        Assert.Equal(0, r.Exit);
        var ours = File.ReadAllBytes(tmp.File("m.dtb"));
        var theirs = File.ReadAllBytes(O("expected-two.dtb"));
        Assert.Equal(Text(theirs), Text(ours));
        // the same blob layout as libfdt: equal headers and strings blocks (names in the order libfdt adds them)
        Assert.Equal(theirs.AsSpan(0, FdtBlob.HeaderSize).ToArray(), ours.AsSpan(0, FdtBlob.HeaderSize).ToArray());
        int off = (int)Util.BigEndian.ReadU32(theirs, 12), size = (int)Util.BigEndian.ReadU32(theirs, 32);
        Assert.Equal(theirs.AsSpan(off, size).ToArray(), ours.AsSpan(off, size).ToArray());

        // sources work too, and fdtoverlay's "-i base" form
        var s = Cli(["overlay", "-i", O("base.dts"), "-o", "-", O("overlay.dtso")]);
        Assert.Equal(0, s.Exit);
        Assert.Equal(Text(File.ReadAllBytes(O("expected-overlay.dtb"))), Text(s.Stdout));

        Assert.Equal(1, Cli(["overlay", O("overlay.dtbo"), O("second.dtbo"), "-o", tmp.File("x.dtb")]).Exit);
        Assert.Equal(2, Cli(["overlay", O("base.dtb"), O("overlay.dtbo")]).Exit);
    }

    [Fact]
    public void Diff_exit_status_tells_equal_from_different()
    {
        string O(string n) => DataPath("overlay", n);
        // base.dts compiles without __symbols__ unless -@; base.dtb was made with "dtc -@"
        var sym = Cli(["diff", O("base.dtb"), O("base.dts")]);
        Assert.Equal(1, sym.Exit);
        Assert.Contains("- /__symbols__", sym.Out);
        var d = Cli(["diff", O("base.dtb"), O("expected-overlay.dtb")]);
        Assert.Equal(1, d.Exit);
        Assert.Contains("+ /", d.Out);
        Assert.Equal(0, Cli(["diff", O("expected-overlay.dtb"), O("expected-overlay.dtb"), "-q"]).Exit);
        Assert.Equal("", Cli(["diff", O("base.dtb"), O("expected-overlay.dtb"), "-q"]).Out);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("lzma")]
    [InlineData("lz4")]
    [InlineData("zstd")]
    [InlineData("bzip2")]
    public void Compress_and_decompress(string type)
    {
        using var tmp = new TempDir();
        var sample = File.ReadAllBytes(DataPath("sample.bin"));
        File.WriteAllBytes(tmp.File("s.bin"), sample);
        Assert.Equal(0, Cli(["compress", "-C", type, tmp.File("s.bin")]).Exit);
        var ext = type switch { "gzip" => ".gz", "zstd" => ".zst", "bzip2" => ".bz2", _ => "." + type };
        File.Delete(tmp.File("s.bin"));
        Assert.Equal(0, Cli(["decompress", tmp.File("s.bin" + ext)]).Exit);
        Assert.Equal(sample, File.ReadAllBytes(tmp.File("s.bin")));

        // files made by the reference tools (see Data/README.md)
        var r = Cli(["decompress", DataPath("sample.bin" + ext), "-o", "-"]);
        Assert.Equal(0, r.Exit);
        Assert.Equal(sample, r.Stdout);
    }

    [Fact]
    public void Check_reports_dtc_findings_for_sources_blobs_and_fit_images()
    {
        using var tmp = new TempDir();
        File.WriteAllText(tmp.File("bad.dts"), "/dts-v1/;\n/ {\n\t#address-cells = <1>;\n\t#size-cells = <1>;\n\tnode@1 { };\n};\n");
        var r = Cli(["check", tmp.File("bad.dts")]);
        Assert.Equal(1, r.Exit);
        Assert.Contains("bad.dts:5:2: warning: /node@1: node has a unit name, but no reg or ranges property [unit_address_vs_reg]", r.Err);
        Assert.Equal(0, Cli(["check", tmp.File("bad.dts"), "-W", "no-unit_address_vs_reg"]).Exit);
        Assert.Equal(2, Cli(["check", tmp.File("bad.dts"), "-W", "no-such_check"]).Exit);

        // compile reports them too, and --error makes one fail the build
        Assert.Contains("[unit_address_vs_reg]", Cli(["compile", tmp.File("bad.dts"), "-o", tmp.File("bad.dtb")]).Err);
        Assert.Equal(1, Cli(["compile", tmp.File("bad.dts"), "-o", tmp.File("x.dtb"), "--error", "unit_address_vs_reg"]).Exit);
        Assert.DoesNotContain("unit_address_vs_reg", Cli(["compile", tmp.File("bad.dts"), "-o", tmp.File("y.dtb"), "--no-checks"]).Err);

        var blob = Cli(["check", tmp.File("bad.dtb")]);
        Assert.Equal(1, blob.Exit);
        Assert.Contains("Warning (unit_address_vs_reg): /node@1: node has a unit name", blob.Err);
        // what "dtc -I dtb" says about the overlay test data
        var b = Cli(["check", DataPath("overlay", "base.dtb")]);
        Assert.Equal(1, b.Exit);
        Assert.Contains("Warning (gpios_property): /__symbols__:gpio: property size (17) is invalid, expected multiple of 4", b.Err);
        Assert.Contains("Warning (graph_port): /client: graph port node name should be 'port'", b.Err);
        // an overlay: unresolved (0xffffffff) references are skipped, as dtc does for /plugin/ sources
        var o = Cli(["check", DataPath("overlay", "overlay.dtbo")]);
        Assert.Contains("Relying on default #address-cells value", o.Err);
        Assert.DoesNotContain("Invalid phandle", o.Err);

        var fit = Cli(["check", DataPath("sig", "mkimage-signed.itb")]);
        Assert.Equal(0, fit.Exit);
        Assert.Contains("mkimage-signed.itb:fdt-1: OK", fit.Out);

        var list = Cli(["check", "--list"]);
        Assert.Contains("unique_unit_address\n", list.Out.Replace("\r", ""));
        Assert.Contains("deprecated_gpio_property (off)", list.Out);
    }

    [Fact]
    public void Info_describes_every_kind_of_file()
    {
        var dtb = Cli(["info", DataPath("overlay", "base.dtb"), DataPath("overlay", "overlay.dtbo"), DataPath("sample.bin.gz")]);
        Assert.Equal(0, dtb.Exit);
        Assert.Contains("Device tree blob", dtb.Out);
        Assert.Contains("Device tree overlay", dtb.Out);
        Assert.Contains("gzip compressed data", dtb.Out);
        var unknown = Cli(["info", DataPath("sample.bin")]);
        Assert.Equal(1, unknown.Exit);
        Assert.Contains("unknown format", unknown.Err);
    }

    // ------------------------------------------------------------------ U-Boot environment

    [Fact]
    public void Env_and_mkenv()
    {
        using var tmp = new TempDir();
        File.WriteAllText(tmp.File("env.txt"), "# board\nbootcmd=run boot\nbootdelay=3\nmulti=a\\\nb\n");
        var mk = Cli(["mkenv", "-s", "0x400", "-r", "-o", tmp.File("env.bin"), tmp.File("env.txt")]);
        Assert.Equal(0, mk.Exit);
        var one = File.ReadAllBytes(tmp.File("env.bin"));
        Assert.Equal(0x400, one.Length);
        Assert.Equal(1, one[4]);

        // stdout like mkenvimage
        Assert.Equal(one, Cli(["mkenv", "--size=0x400", "-r", "-"], stdin: File.ReadAllBytes(tmp.File("env.txt"))).Stdout);
        Assert.Equal(2, Cli(["mkenv", tmp.File("env.txt")]).Exit);

        var all = Cli(["env", tmp.File("env.bin")]);
        Assert.Equal(0, all.Exit);
        Assert.Equal("bootcmd=run boot\nbootdelay=3\nmulti=a\nb\n", all.Out.Replace("\r\n", "\n"));
        Assert.Equal("3", Cli(["env", "-n", tmp.File("env.bin"), "bootdelay"]).Out.Trim());
        var missing = Cli(["env", tmp.File("env.bin"), "nope"]);
        Assert.Equal(1, missing.Exit);
        Assert.Contains("not defined", missing.Err);

        // a dump of both copies: the change goes into the second one
        File.WriteAllBytes(tmp.File("dump.bin"), [.. one, .. one, 1, 2, 3]);
        var set = Cli(["env", tmp.File("dump.bin"), "-s", "bootdelay=0", "-u", "multi", "-s", "added=x y"]);
        Assert.Equal(0, set.Exit);
        Assert.Contains("copy 2 of 2 active (flags 2)", set.Out);
        var dump = File.ReadAllBytes(tmp.File("dump.bin"));
        Assert.Equal(one, dump[..0x400]);
        Assert.Equal(new byte[] { 1, 2, 3 }, dump[0x800..]);
        Assert.Equal("added=x y\nbootcmd=run boot\nbootdelay=0\n", Cli(["env", tmp.File("dump.bin")]).Out.Replace("\r\n", "\n"));

        // import / export and -o
        File.WriteAllText(tmp.File("more.txt"), "bootcmd=other\n");
        Assert.Equal(0, Cli(["env", tmp.File("env.bin"), "--import", tmp.File("more.txt"), "--replace", "-o", tmp.File("new.bin")]).Exit);
        Assert.Equal("bootcmd=other\n", Cli(["env", tmp.File("new.bin"), "--export", "-"]).Out.Replace("\r\n", "\n"));
        Assert.Contains("redundant", Cli(["env", "-i", tmp.File("new.bin")]).Out);
        Assert.Equal(2, Cli(["env", tmp.File("env.bin"), "-s", "noequals"]).Exit);
    }
}
