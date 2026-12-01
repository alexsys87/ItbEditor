using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Services;

namespace ItbEditor.Popups;

/// <summary>A loaded key: public part always, private part when it was loaded from a private key file.</summary>
public sealed class KeyEntry(FitPublicKey publicKey, FitSigningKey? privateKey)
{
    public FitPublicKey Public { get; } = publicKey;
    public FitSigningKey? Private { get; } = privateKey;

    public override string ToString() =>
        $"{Public}  •  {(Private != null ? Loc.T("Sig.PrivateKey") : Loc.T("Sig.PublicKey"))}{(Public.Required != null ? "  •  required=" + Public.Required : "")}  •  {Public.Source}";
}

/// <summary>Row of the signature grid.</summary>
public sealed class SignatureRow
{
    public required string Node { get; init; }
    public required string Algo { get; init; }
    public required string Padding { get; init; }
    public required string Key { get; init; }
    public string Status { get; init; } = "";
    public Brush? StatusBrush { get; init; }
}

/// <summary>Checks and creates FIT signatures (RSA / ECDSA) and exports public keys for U-Boot.</summary>
public partial class SignatureWindow
{
    /// <summary>Keys stay loaded while the program runs, so the window can be reopened without loading them again.</summary>
    private static readonly List<KeyEntry> Keys = [];

    private List<FitSignatureCheck>? _lastChecks;

    private static DocumentState Doc => DocumentState.Current;

    public SignatureWindow()
    {
        InitializeComponent();
        var title = Loc.T("Sig.Title");
        Title = title;
        SigTitleBar.Title = title;
        foreach (var c in FitSignatureAlgorithm.Cryptos) GenTypeCombo.Items.Add(c);
        GenTypeCombo.SelectedItem = "rsa2048";
        foreach (var h in FitSignatureAlgorithm.Hashes)
            foreach (var c in FitSignatureAlgorithm.Cryptos)
                AlgoCombo.Items.Add($"{h},{c}");
        AlgoCombo.SelectedItem = "sha256,rsa2048";
        foreach (var p in FitSignatureAlgorithm.Paddings) PaddingCombo.Items.Add(p);
        PaddingCombo.SelectedItem = "pkcs-1.5";
        RequiredCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Sig.RequiredConf"), Tag = "conf" });
        RequiredCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Sig.RequiredImage"), Tag = "image" });
        RequiredCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Sig.RequiredNone"), Tag = "" });
        RequiredCombo.SelectedIndex = 0;
        RefreshKeys();
        RefreshTargets();
        RefreshGrid();
    }

    private static FitImage? Fit => Doc.Fit;

    // ------------------------------------------------------------------ keys

    private void RefreshKeys()
    {
        KeysList.Items.Clear();
        foreach (var k in Keys) KeysList.Items.Add(k);
        if (KeyNameBox.Text.Length == 0 && Keys.FirstOrDefault() is { } first) KeyNameBox.Text = first.Public.Name;
    }

    private static void AddKey(KeyEntry entry)
    {
        // a key loaded again replaces the old entry of the same name and kind
        Keys.RemoveAll(k => k.Public.Name == entry.Public.Name && (k.Private != null) == (entry.Private != null));
        Keys.Add(entry);
    }

    private async void OnAddKeyFile(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.OpenFiles("Dlg.OpenKey", "Filter.Keys", Dialogs.AllFilter);
        if (files == null) return;
        foreach (var path in files)
        {
            try
            {
                var text = await File.ReadAllTextAsync(path);
                if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
                {
                    var key = FitSigningKey.Load(path);
                    AddKey(new KeyEntry(key.PublicKey, key));
                }
                else
                {
                    AddKey(new KeyEntry(FitPublicKey.FromFile(path), null));
                }
            }
            catch (Exception ex)
            {
                await Dialogs.ErrorAsync(Loc.F("Sig.KeyLoadFailed", Path.GetFileName(path), ex.Message));
            }
        }
        RefreshKeys();
    }

    private async void OnLoadDtbKeys(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.OpenUbootDtb", Dialogs.DtbFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var keys = FitPublicKey.FromUbootDtb(FdtBlob.Read(await File.ReadAllBytesAsync(path)), path);
            if (keys.Count == 0)
            {
                await Dialogs.InfoAsync(Loc.T("Sig.NoDtbKeys"));
                return;
            }
            foreach (var k in keys) AddKey(new KeyEntry(k, null));
            RefreshKeys();
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Sig.KeyLoadFailed", Path.GetFileName(path), ex.Message));
        }
    }

    private void OnRemoveKey(object sender, RoutedEventArgs e)
    {
        if (KeysList.SelectedItem is not KeyEntry entry) return;
        Keys.Remove(entry);
        entry.Private?.Dispose();
        RefreshKeys();
    }

    private async void OnGenerateKey(object sender, RoutedEventArgs e)
    {
        if (GenTypeCombo.SelectedItem is not string crypto) return;
        var name = InputDialog.Ask(this, Loc.T("Sig.Generate"), Loc.T("Sig.GenerateNamePrompt"), "dev");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(' '))
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.BadNodeName", name));
            return;
        }
        var folder = Dialogs.PickFolder("Dlg.KeyFolder");
        if (folder == null) return;
        try
        {
            var files = await Task.Run(() => FitSigningKey.Generate(folder, name, crypto));
            var key = FitSigningKey.Load(files[0]);
            AddKey(new KeyEntry(key.PublicKey, key));
            KeyNameBox.Text = name;
            RefreshKeys();
            MainWindow.Instance?.SetStatus(Loc.F("Sig.Generated", string.Join(", ", files.Select(Path.GetFileName))));
            await Dialogs.InfoAsync(Loc.F("Sig.GeneratedInfo", string.Join("\n", files)));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    // ------------------------------------------------------------------ signature nodes

    private void RefreshTargets()
    {
        TargetCombo.Items.Clear();
        TargetCombo.Items.Add(new ComboBoxItem { Content = Loc.T("Sig.AllConfigs"), Tag = null });
        if (Fit is { } fit)
        {
            foreach (var c in fit.Configurations) TargetCombo.Items.Add(new ComboBoxItem { Content = "configurations/" + c.Name, Tag = c });
            foreach (var i in fit.Images) TargetCombo.Items.Add(new ComboBoxItem { Content = "images/" + i.Name, Tag = i });
        }
        TargetCombo.SelectedIndex = 0;
    }

    private void RefreshGrid()
    {
        var rows = new List<SignatureRow>();
        if (Fit is { } fit)
        {
            foreach (var (owner, sig) in FitSignatures.AllSignatures(fit))
            {
                var check = _lastChecks?.FirstOrDefault(c => c.Owner.Path == owner.Path && c.Node.Name == sig.Name);
                rows.Add(new SignatureRow
                {
                    Node = $"{owner.Parent?.Name}/{owner.Name}/{sig.Name}",
                    Algo = sig.GetString("algo") ?? "",
                    Padding = sig.GetString("padding") ?? "pkcs-1.5",
                    Key = sig.GetString("key-name-hint") ?? "",
                    Status = check == null ? (sig.GetProperty("value") == null ? Loc.T("Sig.St.NotSigned") : "") : StatusText(check),
                    StatusBrush = check == null ? null : StatusBrush(check.Status),
                });
            }
        }
        SigGrid.ItemsSource = rows;
        if (rows.Count == 0) SummaryText.Text = Loc.T("Sig.NoNodes");
    }

    private static string StatusText(FitSignatureCheck c)
    {
        var text = c.Status switch
        {
            FitSignatureStatus.Valid => Loc.F("Sig.St.Valid", c.KeyUsed),
            FitSignatureStatus.ValidLegacyOnly => Loc.F("Sig.St.Legacy", c.KeyUsed),
            FitSignatureStatus.Invalid => Loc.T("Sig.St.Invalid"),
            FitSignatureStatus.NoKey => Loc.T("Sig.St.NoKey"),
            FitSignatureStatus.NotSigned => Loc.T("Sig.St.NotSigned"),
            FitSignatureStatus.Unsupported => Loc.T("Sig.St.Unsupported"),
            _ => Loc.T("Sig.St.Error"),
        };
        return c.Message == null ? text : $"{text}: {c.Message}";
    }

    private Brush StatusBrush(FitSignatureStatus s)
    {
        var (key, fallback) = s switch
        {
            FitSignatureStatus.Valid => ("SystemFillColorSuccessBrush", Brushes.SeaGreen),
            FitSignatureStatus.ValidLegacyOnly or FitSignatureStatus.NoKey or FitSignatureStatus.NotSigned => ("SystemFillColorCautionBrush", Brushes.DarkGoldenrod),
            _ => ("SystemFillColorCriticalBrush", Brushes.IndianRed),
        };
        return TryFindResource(key) as Brush ?? fallback;
    }

    /// <summary>The flattened FIT whose signatures are checked: the file when nothing changed, otherwise what Save would write.</summary>
    private static byte[] CurrentBlob(FitImage fit)
    {
        if (!Doc.IsDirty && Doc.FilePath != null && File.Exists(Doc.FilePath)) return File.ReadAllBytes(Doc.FilePath);
        var o = Doc.SaveOptions;
        return fit.Save(new FitSaveOptions { Layout = o.Layout, BlockAlign = o.BlockAlign, ExternalPosition = o.ExternalPosition, UpdateHashes = false, UpdateTimestamp = false });
    }

    private async void OnVerify(object sender, RoutedEventArgs e) => await VerifyAsync();

    private async Task VerifyAsync()
    {
        if (Fit is not { } fit) return;
        MainWindow.Instance?.FitPage.CommitPendingEdits();
        try
        {
            var blob = CurrentBlob(fit);
            var keys = Keys.Select(k => k.Public).ToList();
            var checks = await Task.Run(() => FitSignatures.Verify(FitImage.Load(blob), blob, keys));
            _lastChecks = checks;
            RefreshGrid();
            int valid = checks.Count(c => c.Status == FitSignatureStatus.Valid);
            int bad = checks.Count(c => c.Status is FitSignatureStatus.Invalid or FitSignatureStatus.Error);
            int legacy = checks.Count(c => c.Status == FitSignatureStatus.ValidLegacyOnly);
            SummaryText.Text = checks.Count == 0 ? Loc.T("Sig.NoNodes") : Loc.F("Sig.Summary", checks.Count, valid, legacy, bad, checks.Count - valid - legacy - bad);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    private async void OnSignAndSave(object sender, RoutedEventArgs e)
    {
        if (Fit is not { } fit) return;
        var signing = Keys.Where(k => k.Private != null).Select(k => k.Private!).ToList();
        if (signing.Count == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Sig.NeedPrivateKey"));
            return;
        }
        MainWindow.Instance?.FitPage.CommitPendingEdits();
        var path = Dialogs.SaveFile("Dlg.SaveImage", Doc.FilePath ?? "image.itb", Dialogs.FitFilter, Dialogs.AllFilter);
        if (path == null) return;
        IsEnabled = false;
        try
        {
            var o = Doc.SaveOptions;
            var save = new FitSaveOptions
            {
                Layout = o.Layout,
                BlockAlign = o.BlockAlign,
                ExternalPosition = o.ExternalPosition,
                UpdateHashes = AppSettings.Current.UpdateHashesOnSave,
                // a new timestamp would break configuration signatures made with keys that are not loaded
                UpdateTimestamp = AppSettings.Current.UpdateTimestampOnSave && FitSignatures.SignaturesKept(fit, signing).Count == 0,
            };
            var blob = await Task.Run(() => FitSignatures.SignAndSave(fit, save, signing));
            await File.WriteAllBytesAsync(path, blob);
            Doc.CompleteSave(path);
            MainWindow.Instance?.SetStatus(Loc.F("Sig.Signed", path, blob.Length.ToString("N0")));
            await VerifyAsync();
        }
        catch (FitSignatureException ex)
        {
            await Dialogs.ErrorAsync(ex.Message, Loc.T("Sig.SignFailed"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message, Loc.T("Sig.SignFailed"));
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnRemoveSignatures(object sender, RoutedEventArgs e)
    {
        if (Fit is not { } fit || !fit.HasSignatures) return;
        if (!await Dialogs.ConfirmAsync(Loc.T("Msg.RemoveSignatures"))) return;
        int n = fit.RemoveSignatures();
        Doc.MarkModified();
        _lastChecks = null;
        RefreshGrid();
        RefreshTargets();
        MainWindow.Instance?.SetStatus(Loc.F("Status.SignaturesRemoved", n));
    }

    private void OnAlgoChanged(object sender, SelectionChangedEventArgs e)
    {
        // padding is an RSA option
        bool rsa = AlgoCombo.SelectedItem is string a && a.Contains(",rsa", StringComparison.Ordinal);
        PaddingCombo.IsEnabled = rsa;
        if (!rsa) PaddingCombo.SelectedItem = "pkcs-1.5";
    }

    private async void OnAddNodes(object sender, RoutedEventArgs e)
    {
        if (Fit is not { } fit || AlgoCombo.SelectedItem is not string algo) return;
        var keyName = KeyNameBox.Text.Trim();
        if (keyName.Length == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Sig.NeedKeyName"));
            return;
        }
        List<FdtNode> owners = (TargetCombo.SelectedItem as ComboBoxItem)?.Tag is FdtNode node ? [node] : [.. fit.Configurations];
        if (owners.Count == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Sig.NoTargets"));
            return;
        }
        try
        {
            foreach (var owner in owners)
                FitSignatures.AddSignatureNode(owner, algo, keyName, PaddingCombo.SelectedItem as string ?? "pkcs-1.5");
            Doc.MarkModified();
            _lastChecks = null;
            RefreshGrid();
            MainWindow.Instance?.SetStatus(Loc.F("Sig.NodesAdded", owners.Count));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    // ------------------------------------------------------------------ U-Boot DTB

    private async void OnExportKeys(object sender, RoutedEventArgs e)
    {
        if (Keys.Count == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Sig.NoKeys"));
            return;
        }
        var source = Dialogs.OpenFile("Dlg.OpenUbootDtb", Dialogs.DtbFilter, Dialogs.AllFilter);
        if (source == null) return;
        try
        {
            var dtb = FdtBlob.Read(await File.ReadAllBytesAsync(source));
            var required = (RequiredCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var written = new List<string>();
            foreach (var key in Keys.GroupBy(k => k.Public.Name).Select(g => g.First().Public))
            {
                var algo = AlgoFor(key);
                FitSignatures.AddKeyToUbootDtb(dtb, key, key.Name, algo, string.IsNullOrEmpty(required) ? null : required);
                written.Add($"{key.Name} ({algo})");
            }
            var target = Dialogs.SaveFile("Dlg.SaveUbootDtb", source, Dialogs.DtbFilter, Dialogs.AllFilter);
            if (target == null) return;
            await File.WriteAllBytesAsync(target, FdtBlob.Write(dtb));
            MainWindow.Instance?.SetStatus(Loc.F("Sig.KeysExported", target));
            await Dialogs.InfoAsync(Loc.F("Sig.KeysExportedInfo", target, string.Join("\n", written)));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    /// <summary>The algorithm of the signature nodes that use the key, otherwise sha256 with the key's type.</summary>
    private static string AlgoFor(FitPublicKey key)
    {
        if (Fit is { } fit)
            foreach (var (_, sig) in FitSignatures.AllSignatures(fit))
                if (sig.GetString("key-name-hint") == key.Name && FitSignatureAlgorithm.TryParse(sig.GetString("algo"), out var a) && key.Fits(a))
                    return a.Name;
        return key.Type == FitKeyType.Rsa ? $"sha256,rsa{key.Bits}" : $"sha256,ecdsa{key.Bits}";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
