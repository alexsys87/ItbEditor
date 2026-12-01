using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;

namespace ItbEditor.Core.Tests;

public class FitSignatureTests
{
    private static string DataPath(string name) => Path.Combine(AppContext.BaseDirectory, "Data", "sig", name);

    private static byte[] Data(string name) => File.ReadAllBytes(DataPath(name));

    private static List<FitPublicKey> UbootKeys() => FitPublicKey.FromUbootDtb(FdtBlob.Read(Data("uboot.dtb")), "uboot.dtb");

    private static List<FitSigningKey> SigningKeys() =>
        [FitSigningKey.Load(DataPath("keys/dev.key")), FitSigningKey.Load(DataPath("keys/big.key")), FitSigningKey.Load(DataPath("keys/ec.pem"))];

    private static Dictionary<string, FitSignatureStatus> Verify(byte[] blob, IReadOnlyList<FitPublicKey> keys) =>
        FitSignatures.Verify(FitImage.Load(blob), blob, keys).ToDictionary(c => c.Owner.Name, c => c.Status);

    private static readonly Dictionary<string, FitSignatureStatus> Expected = new()
    {
        ["kernel-1"] = FitSignatureStatus.Valid,
        ["conf-rsa"] = FitSignatureStatus.Valid,
        ["conf-big"] = FitSignatureStatus.Valid,
        ["conf-pss"] = FitSignatureStatus.Valid,
        ["conf-ec"] = FitSignatureStatus.Valid,
        // mkimage 2025.10 left the ramdisk out; current U-Boot requires every referenced image
        ["conf-rd"] = FitSignatureStatus.ValidLegacyOnly,
    };

    [Theory]
    [InlineData("mkimage-signed.itb")]
    [InlineData("mkimage-signed-external.itb")]
    public void Verifies_images_signed_by_mkimage_with_keys_from_the_uboot_dtb(string file) =>
        Assert.Equal(Expected, Verify(Data(file), UbootKeys()));

    [Fact]
    public void Verifies_with_keys_from_certificate_and_pem_files()
    {
        var keys = new[] { "keys/dev.crt", "keys/big.key", "keys/ec.pem" }.Select(f => FitPublicKey.FromFile(DataPath(f))).ToList();
        Assert.Equal(Expected, Verify(Data("mkimage-signed.itb"), keys));
    }

    [Fact]
    public void Detects_modified_data_configuration_and_wrong_keys()
    {
        var blob = Data("mkimage-signed.itb");

        // the configuration description is covered by that configuration's signature only
        var desc = (byte[])blob.Clone();
        int i = desc.AsSpan().IndexOf("rsa4096 sha512"u8);
        desc[i] ^= 1;
        var d = Verify(desc, UbootKeys());
        Assert.Equal(FitSignatureStatus.Invalid, d["conf-big"]);
        Assert.Equal(FitSignatureStatus.Valid, d["conf-rsa"]);

        // image data is covered by the image signature (configurations sign its hash, not the data)
        var fit = FitImage.Load(blob);
        var data = FitImage.GetData(fit.ImagesNode!.GetChild("kernel-1")!);
        var tampered = (byte[])blob.Clone();
        int j = tampered.AsSpan().IndexOf(data.AsSpan(0, 64));
        tampered[j + 100] ^= 1;
        Assert.Equal(FitSignatureStatus.Invalid, Verify(tampered, UbootKeys())["kernel-1"]);

        // a different key with the same name
        using var other = System.Security.Cryptography.RSA.Create(2048);
        var wrong = FitPublicKey.FromRsa(other.ExportParameters(false), "dev", "test");
        Assert.Equal(FitSignatureStatus.Invalid, Verify(blob, [wrong])["conf-rsa"]);
        Assert.Equal(FitSignatureStatus.NoKey, Verify(blob, [wrong])["conf-ec"]);
    }

    [Theory]
    [InlineData(FitDataLayout.Embedded)]
    [InlineData(FitDataLayout.External)]
    [InlineData(FitDataLayout.ExternalAbsolute)]
    public void Signs_so_that_every_signature_verifies(FitDataLayout layout)
    {
        var fit = FitImage.Load(Data("unsigned.itb"));
        Assert.All(FitSignatures.Verify(fit, Data("unsigned.itb"), UbootKeys()), c => Assert.Equal(FitSignatureStatus.NotSigned, c.Status));

        var save = new FitSaveOptions { Layout = layout, UpdateTimestamp = false, ExternalPosition = 0x10000 };
        var signed = FitSignatures.SignAndSave(fit, save, SigningKeys(), new FitSignOptions { Timestamp = 1700000000 });

        // current U-Boot rules: all configurations, including the one with a ramdisk
        Assert.All(Verify(signed, UbootKeys()).Values, s => Assert.Equal(FitSignatureStatus.Valid, s));
        Assert.Equal(layout, FitImage.Load(signed).OriginalLayout);

        // the tree keeps the signatures: saving again gives the same bytes
        Assert.Equal(signed, fit.Save(new FitSaveOptions { Layout = layout, UpdateTimestamp = false, ExternalPosition = 0x10000 }));
        // and the other layouts stay valid too (as with mkimage -E after signing)
        Assert.All(Verify(fit.Save(new FitSaveOptions { UpdateTimestamp = false }), UbootKeys()).Values, s => Assert.Equal(FitSignatureStatus.Valid, s));
    }

    [Fact]
    public void Rsa_pkcs15_signatures_are_identical_to_mkimage()
    {
        var fit = FitImage.Load(Data("unsigned.itb"));
        var signed = FitSignatures.SignAndSave(fit, new FitSaveOptions { UpdateTimestamp = false }, SigningKeys(),
            new FitSignOptions { Timestamp = 1700000000, SignerName = "mkimage", SignerVersion = "2025.10" });
        var reference = FitImage.Load(Data("mkimage-resigned.itb"));
        var ours = FitImage.Load(signed);
        // deterministic signatures (PKCS#1 v1.5): images and configurations. Not conf-rd: mkimage 2025.10
        // re-signs it over its own, older node list (without the ramdisk)
        foreach (var path in new[] { "/images/kernel-1/signature-1", "/configurations/conf-rsa/signature-1", "/configurations/conf-big/signature-1" })
            Assert.Equal(reference.Tree.FindNode(path)!.GetProperty("value")!.Value, ours.Tree.FindNode(path)!.GetProperty("value")!.Value);
        var resigned = Verify(Data("mkimage-resigned.itb"), UbootKeys());
        Assert.Equal(FitSignatureStatus.ValidLegacyOnly, resigned["conf-rd"]);
        Assert.All(resigned.Where(r => r.Key != "conf-rd").Select(r => r.Value), s => Assert.Equal(FitSignatureStatus.Valid, s));
    }

    [Fact]
    public void Public_keys_are_written_to_the_uboot_dtb_like_mkimage()
    {
        var dtb = FdtBlob.Read(Data("base.dtb"));
        FitSignatures.AddKeyToUbootDtb(dtb, FitPublicKey.FromFile(DataPath("keys/dev.crt")), "dev", "sha256,rsa2048", "conf");
        // mkimage writes the algorithm of the last signature using the key: conf-pss
        FitSignatures.AddKeyToUbootDtb(dtb, FitPublicKey.FromFile(DataPath("keys/big.crt")), "big", "sha256,rsa4096", "conf");
        FitSignatures.AddKeyToUbootDtb(dtb, FitPublicKey.FromFile(DataPath("keys/ec.pem")), "ec", "sha256,ecdsa256", "conf");
        var reference = FdtBlob.Read(Data("uboot.dtb"));
        Assert.Empty(FdtDiff.Compare(reference, dtb));
        // same node and property order too
        Assert.Equal(Dts.DtsDecompiler.Decompile(reference), Dts.DtsDecompiler.Decompile(dtb));
    }

    [Theory]
    [InlineData("rsa2048", "sha256,rsa2048", "pkcs-1.5")]
    [InlineData("rsa3072", "sha384,rsa3072", "pss")]
    [InlineData("rsa4096", "sha512,rsa4096", "pkcs-1.5")]
    [InlineData("ecdsa256", "sha256,ecdsa256", "pkcs-1.5")]
    [InlineData("ecdsa384", "sha384,ecdsa384", "pkcs-1.5")]
    [InlineData("ecdsa521", "sha512,ecdsa521", "pkcs-1.5")]
    public void Generated_keys_sign_and_verify(string crypto, string algo, string padding)
    {
        using var dir = new TempDir();
        var files = FitSigningKey.Generate(dir.Path, "k", crypto);
        using var key = FitSigningKey.Load(files[0]);
        Assert.Throws<IOException>(() => FitSigningKey.Generate(dir.Path, "k", crypto)); // never overwrites

        var fit = FitImage.Load(Data("unsigned.itb"));
        foreach (var conf in fit.Configurations) conf.Children.Clear();
        foreach (var img in fit.Images) img.Children.RemoveAll(c => c.Name.StartsWith("signature", StringComparison.Ordinal));
        FitSignatures.AddSignatureNode(fit.ConfigurationsNode!.GetChild("conf-rd")!, algo, "k", padding);
        var signed = FitSignatures.SignAndSave(fit, new FitSaveOptions(), [key]);

        var publicKey = files.Count > 1 ? FitPublicKey.FromFile(files[1]) : key.PublicKey;
        Assert.Equal(FitSignatureStatus.Valid, Verify(signed, [publicKey])["conf-rd"]);

        var dtb = FdtBlob.Read(Data("base.dtb"));
        FitSignatures.AddKeyToUbootDtb(dtb, publicKey, "k", algo, "conf");
        Assert.Equal(FitSignatureStatus.Valid, Verify(signed, FitPublicKey.FromUbootDtb(dtb, "dtb"))["conf-rd"]);
    }

    [Fact]
    public void A_configuration_image_without_hash_cannot_be_signed()
    {
        var fit = FitImage.Load(Data("unsigned.itb"));
        fit.ImagesNode!.GetChild("ramdisk-1")!.Children.Clear();
        var ex = Assert.Throws<FitSignatureException>(() => FitSignatures.SignAndSave(fit, new FitSaveOptions(), SigningKeys()));
        Assert.Contains("ramdisk-1", ex.Message);
    }

    [Fact]
    public void Key_type_must_match_the_algorithm()
    {
        var fit = FitImage.Load(Data("unsigned.itb"));
        fit.ConfigurationsNode!.GetChild("conf-ec")!.GetChild("signature-1")!.SetString("key-name-hint", "dev");
        Assert.Throws<FitSignatureException>(() => FitSignatures.SignAndSave(fit, new FitSaveOptions(), SigningKeys()));
    }
}
