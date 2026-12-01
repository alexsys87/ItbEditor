using System.IO;
using System.Windows;
using System.Windows.Controls;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Row of the images / configurations lists.</summary>
public sealed class NodeListEntry(FdtNode node, string title, string subtitle)
{
    public FdtNode Node { get; } = node;
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
}

/// <summary>Row of the hash grids.</summary>
public sealed class HashRow
{
    public string Image { get; init; } = "";
    public string Node { get; init; } = "";
    public string Algo { get; init; } = "";
    public string Status { get; init; } = "";
    public string Value { get; init; } = "";
    public FdtNode? HashNode { get; init; }
}

public partial class FitView : UserControl
{
    private bool _loading;
    private bool _panelDirty;
    private FdtNode? _currentImage;
    private FdtNode? _currentConfig;

    private static DocumentState Doc => DocumentState.Current;
    private static FitImage? Fit => Doc.Fit;

    public FitView()
    {
        InitializeComponent();

        foreach (var t in UbootTables.Type) ImgType.Items.Add(t.Name);
        foreach (var a in UbootTables.Arch) ImgArch.Items.Add(a.Name);
        foreach (var o in UbootTables.Os) ImgOs.Items.Add(o.Name);
        foreach (var c in UbootTables.Compression) ImgComp.Items.Add(c.Name);
        foreach (var h in UbootTables.HashAlgorithms) NewHashAlgo.Items.Add(h);
        NewHashAlgo.SelectedItem = "sha256";
        LayoutCombo.SelectedIndex = 0;

        Doc.DocumentReplaced += (_, _) => Reload();
        Doc.Modified += (_, src) =>
        {
            if (!ReferenceEquals(src, this)) Reload(keepSelection: true);
        };
        Loc.LanguageChanged += (_, _) => Reload(keepSelection: true);
        Reload();
    }

    // ------------------------------------------------------------------ public helpers

    public static string StatusText(HashStatus s) => s switch
    {
        HashStatus.Ok => Loc.T("Hash.Ok"),
        HashStatus.Mismatch => Loc.T("Hash.Mismatch"),
        HashStatus.Missing => Loc.T("Hash.Missing"),
        HashStatus.Unsupported => Loc.T("Hash.Unsupported"),
        HashStatus.NoData => Loc.T("Hash.NoData"),
        _ => s.ToString(),
    };

    /// <summary>Save options as currently shown in the "Save options" expander.</summary>
    public FitSaveOptions CurrentSaveOptions()
    {
        var o = new FitSaveOptions
        {
            Layout = (FitDataLayout)Math.Max(0, LayoutCombo.SelectedIndex),
            UpdateHashes = AppSettings.Current.UpdateHashesOnSave,
            UpdateTimestamp = AppSettings.Current.UpdateTimestampOnSave,
        };
        if (Hex.TryParseNumber(AlignBox.Text, out var a)) o.BlockAlign = (int)a;
        if (Hex.TryParseNumber(PositionBox.Text, out var p)) o.ExternalPosition = (uint)p;
        return o;
    }

    /// <summary>Applies unsaved edits of the details panel (called before saving/exporting).</summary>
    public void CommitPendingEdits()
    {
        if (!_panelDirty) return;
        try
        {
            if (_currentImage != null) ApplyImage();
            else if (_currentConfig != null) ApplyConfig();
        }
        catch
        {
            // validation errors are reported when the user presses Apply
        }
    }

    // ------------------------------------------------------------------ reload

    private void Reload(bool keepSelection = false)
    {
        var fit = Fit;
        EmptyState.Visibility = fit == null ? Visibility.Visible : Visibility.Collapsed;
        NotFitState.Visibility = fit != null && !fit.IsFit ? Visibility.Visible : Visibility.Collapsed;
        EditorRoot.Visibility = fit != null && fit.IsFit ? Visibility.Visible : Visibility.Collapsed;
        if (fit == null || !fit.IsFit)
        {
            _currentImage = _currentConfig = null;
            return;
        }

        _loading = true;
        try
        {
            LayoutCombo.SelectedIndex = (int)Doc.SaveOptions.Layout;
            var selImage = keepSelection ? _currentImage : null;
            var selConfig = keepSelection ? _currentConfig : null;

            ImagesList.ItemsSource = fit.Images.Select(MakeImageEntry).ToList();
            ConfigsList.ItemsSource = fit.Configurations.Select(MakeConfigEntry).ToList();

            ImagesList.SelectedItem = selImage == null ? null : ((List<NodeListEntry>)ImagesList.ItemsSource).FirstOrDefault(x => x.Node == selImage);
            ConfigsList.SelectedItem = selConfig == null ? null : ((List<NodeListEntry>)ConfigsList.ItemsSource).FirstOrDefault(x => x.Node == selConfig);
            _currentImage = (ImagesList.SelectedItem as NodeListEntry)?.Node;
            _currentConfig = _currentImage == null ? (ConfigsList.SelectedItem as NodeListEntry)?.Node : null;
        }
        finally
        {
            _loading = false;
        }
        ShowDetails();
    }

    private static NodeListEntry MakeImageEntry(FdtNode img)
    {
        var parts = new List<string> { img.GetString("type") ?? "?" };
        if (img.GetString("arch") is { } arch) parts.Add(arch);
        var comp = img.GetString("compression");
        if (comp != null && comp != "none") parts.Add(comp);
        parts.Add(Hex.Size(FitImage.GetData(img).Length).Split(" (")[0]);
        var desc = img.GetString("description");
        return new NodeListEntry(img, img.Name, string.Join(" • ", parts) + (string.IsNullOrEmpty(desc) ? "" : " — " + desc));
    }

    private NodeListEntry MakeConfigEntry(FdtNode conf)
    {
        var isDefault = Fit?.DefaultConfiguration == conf.Name;
        var refs = FitImage.ImageReferenceProperties
            .Select(p => conf.GetProperty(p))
            .Where(p => p != null)
            .Select(p => $"{p!.Name}={string.Join(",", p.AsStringList())}");
        return new NodeListEntry(conf, (isDefault ? "★ " : "") + conf.Name, string.Join("  ", refs));
    }

    private void ShowDetails()
    {
        OverviewPanel.Visibility = _currentImage == null && _currentConfig == null ? Visibility.Visible : Visibility.Collapsed;
        ImagePanel.Visibility = _currentImage != null ? Visibility.Visible : Visibility.Collapsed;
        ConfigPanel.Visibility = _currentConfig != null ? Visibility.Visible : Visibility.Collapsed;
        RemoveImageButton.IsEnabled = ImageUpButton.IsEnabled = ImageDownButton.IsEnabled = _currentImage != null;
        RemoveConfigButton.IsEnabled = DefaultConfigButton.IsEnabled = _currentConfig != null;

        _loading = true;
        try
        {
            if (_currentImage != null) LoadImagePanel(_currentImage);
            else if (_currentConfig != null) LoadConfigPanel(_currentConfig);
            else LoadOverview();
        }
        finally
        {
            _loading = false;
            _panelDirty = false;
        }
    }

    private void LoadOverview()
    {
        var fit = Fit!;
        FitDescBox.Text = fit.Description ?? "";
        AddrCellsCombo.SelectedIndex = (fit.Root.GetU32("#address-cells") ?? 1) >= 2 ? 1 : 0;
        var ts = fit.Timestamp is { } t ? t.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") : "—";
        long total = fit.Images.Sum(i => (long)FitImage.GetData(i).Length);
        OverviewInfo.Text =
            $"{Loc.T("Fit.Timestamp")}: {ts}\n" +
            $"{Loc.T("Fit.OriginalLayout")}: {LayoutName(fit.OriginalLayout)}\n" +
            $"{Loc.T("Fit.FileSize")}: {(fit.OriginalFileSize > 0 ? Hex.Size(fit.OriginalFileSize) : "—")}\n" +
            $"{Loc.T("Fit.Images")}: {fit.Images.Count}   {Loc.T("Fit.Configurations")}: {fit.Configurations.Count}   {Loc.T("Fit.DataTotal")}: {Hex.Size(total)}\n" +
            $"{Loc.T("Fit.DefaultConfig")}: {fit.DefaultConfiguration ?? "—"}";

        var broken = fit.FindBrokenReferences();
        BrokenRefsBar.IsOpen = broken.Count > 0;
        BrokenRefsBar.Message = string.Join("\n", broken);
        SignatureBar.IsOpen = fit.HasSignatures;
        RemoveSignaturesButton.IsEnabled = fit.HasSignatures;
    }

    private static string LayoutName(FitDataLayout l) => l switch
    {
        FitDataLayout.External => Loc.T("Fit.LayoutExternal"),
        FitDataLayout.ExternalAbsolute => Loc.T("Fit.LayoutAbsolute"),
        _ => Loc.T("Fit.LayoutEmbedded"),
    };

    private void LoadImagePanel(FdtNode img)
    {
        ImgName.Text = img.Name;
        ImgDesc.Text = img.GetString("description") ?? "";
        ImgType.Text = img.GetString("type") ?? "";
        ImgArch.Text = img.GetString("arch") ?? "";
        ImgOs.Text = img.GetString("os") ?? "";
        ImgComp.Text = img.GetString("compression") ?? "none";
        ImgLoad.Text = FitImage.DecodeAddress(img.GetProperty("load")) is { } l ? $"0x{l:x}" : "";
        ImgEntry.Text = FitImage.DecodeAddress(img.GetProperty("entry")) is { } e ? $"0x{e:x}" : "";

        var data = FitImage.GetData(img);
        var comp = img.GetString("compression") ?? "none";
        var magic = DescribeContent(data);
        DataInfo.Text = $"{Loc.T("Fit.Size")}: {Hex.Size(data.Length)}\n" +
                        $"CRC32: {Crc32.Compute(data):x8}\n" +
                        $"{Loc.T("Fit.Detected")}: {magic}";
        bool codec = comp != "none" && Compression.CanHandle(comp);
        ExtractDecompressedButton.IsEnabled = codec;
        ReplaceCompressButton.IsEnabled = codec;
        EditDtbButton.IsEnabled = FitImage.IsDeviceTree(img) && Compression.CanHandle(comp);
        EditDtbButton.Visibility = FitImage.IsDeviceTree(img) ? Visibility.Visible : Visibility.Collapsed;
        CheckDtbButton.IsEnabled = EditDtbButton.IsEnabled;
        CheckDtbButton.Visibility = EditDtbButton.Visibility;
        RefreshHashGrid(img);
    }

    private static string DescribeContent(byte[] data)
    {
        if (data.Length == 0) return Loc.T("Fit.Empty");
        if (FdtBlob.HasMagic(data)) return "Flattened device tree (DTB)";
        if (Compression.IsGzip(data)) return "gzip";
        if (data.Length >= 4 && data[0] == 0x28 && data[1] == 0xb5 && data[2] == 0x2f && data[3] == 0xfd) return "zstd";
        if (data.Length >= 4 && data[0] == 0x04 && data[1] == 0x22 && data[2] == 0x4d && data[3] == 0x18) return "lz4";
        if (data.Length >= 3 && data[0] == 'B' && data[1] == 'Z' && data[2] == 'h') return "bzip2";
        if (data.Length >= 3 && data[0] == 0x5d && data[1] == 0 && data[2] == 0) return "lzma";
        if (data.Length >= 64 && data[0x38] == 'A' && data[0x39] == 'R' && data[0x3a] == 'M' && data[0x3b] == 0x64) return "ARM64 Linux Image";
        if (data.Length >= 0x30 && BitConverter.ToUInt32(data, 0x24) == 0x016f2818) return "ARM zImage";
        if (data.Length >= 6 && data[0] == '0' && data[1] == '7' && data[2] == '0' && data[3] == '7' && data[4] == '0') return "cpio archive";
        if (Core.UImage.LegacyUImage.IsLegacy(data)) return "legacy uImage";
        if (data.Length >= 4 && data[0] == 0x7f && data[1] == 'E' && data[2] == 'L' && data[3] == 'F') return "ELF";
        return Loc.T("Fit.Unknown");
    }

    private void RefreshHashGrid(FdtNode img)
    {
        var data = FitImage.GetData(img);
        var rows = new List<HashRow>();
        foreach (var h in FitImage.HashNodes(img))
        {
            var algo = h.GetString("algo") ?? "";
            var stored = h.GetProperty("value")?.Value;
            var actual = FitHash.Compute(algo, data);
            var status = actual == null ? HashStatus.Unsupported
                : stored == null ? HashStatus.Missing
                : stored.AsSpan().SequenceEqual(actual) ? HashStatus.Ok : HashStatus.Mismatch;
            rows.Add(new HashRow
            {
                Node = h.Name,
                Algo = algo,
                Status = StatusText(status),
                Value = stored != null ? Hex.ToHex(stored) : "",
                HashNode = h,
            });
        }
        HashesGrid.ItemsSource = rows;
        var sigs = FitImage.SignatureNodes(img).ToList();
        SignatureInfo.Text = sigs.Count == 0 ? "" :
            Loc.T("Fit.SignatureNodes") + " " + string.Join(", ", sigs.Select(s => $"{s.Name} ({s.GetString("algo")}, {s.GetString("key-name-hint")})"));
    }

    private void LoadConfigPanel(FdtNode conf)
    {
        var names = Fit!.Images.Select(i => i.Name).ToList();
        foreach (var cb in new[] { CfgKernel, CfgFdt, CfgRamdisk, CfgFirmware, CfgFpga })
        {
            cb.Items.Clear();
            cb.Items.Add("");
            foreach (var n in names) cb.Items.Add(n);
        }
        CfgName.Text = conf.Name;
        CfgDesc.Text = conf.GetString("description") ?? "";
        CfgKernel.Text = ListText(conf, "kernel");
        CfgFdt.Text = ListText(conf, "fdt");
        CfgRamdisk.Text = ListText(conf, "ramdisk");
        CfgLoadables.Text = ListText(conf, "loadables");
        CfgFirmware.Text = ListText(conf, "firmware");
        CfgFpga.Text = ListText(conf, "fpga");
        CfgCompatible.Text = ListText(conf, "compatible");
        CfgDefault.IsChecked = Fit.DefaultConfiguration == conf.Name;
    }

    private static string ListText(FdtNode n, string prop) =>
        n.GetProperty(prop) is { } p ? string.Join(", ", p.AsStringList()) : "";

    // ------------------------------------------------------------------ selection

    private void OnImageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        // committing pending edits reloads the lists and restores the previous selection,
        // so remember what the user clicked first
        var target = (ImagesList.SelectedItem as NodeListEntry)?.Node;
        CommitPendingEdits();
        _currentImage = target;
        _loading = true;
        ImagesList.SelectedItem = FindEntry(ImagesList, target);
        if (_currentImage != null)
        {
            _currentConfig = null;
            ConfigsList.SelectedItem = null;
        }
        _loading = false;
        ShowDetails();
    }

    private void OnConfigSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var target = (ConfigsList.SelectedItem as NodeListEntry)?.Node;
        CommitPendingEdits();
        _currentConfig = target;
        _loading = true;
        ConfigsList.SelectedItem = FindEntry(ConfigsList, target);
        if (_currentConfig != null)
        {
            _currentImage = null;
            ImagesList.SelectedItem = null;
        }
        _loading = false;
        ShowDetails();
    }

    private static NodeListEntry? FindEntry(ListBox list, FdtNode? node) =>
        node == null ? null : (list.ItemsSource as IEnumerable<NodeListEntry>)?.FirstOrDefault(x => x.Node == node);

    private void OnPanelChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) _panelDirty = true;
    }

    private void OnPanelSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) _panelDirty = true;
    }

    private void OnPanelClick(object sender, RoutedEventArgs e)
    {
        if (!_loading) _panelDirty = true;
    }

    private void OnRevertPanel(object sender, RoutedEventArgs e) => ShowDetails();

    private void Modified() => Doc.MarkModified(this);

    // ------------------------------------------------------------------ overview actions

    private async void OnApplyOverview(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        try
        {
            fit.Description = FitDescBox.Text;
            fit.Root.SetU32("#address-cells", AddrCellsCombo.SelectedIndex == 1 ? 2u : 1u);
            Modified();
            Reload(keepSelection: true);
            MainWindow.Instance?.SetStatus(Loc.T("Status.Applied"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnVerifyHashes(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        var results = fit.VerifyHashes();
        VerifyGrid.ItemsSource = results.Select(r => new HashRow
        {
            Image = r.Image.Name,
            Node = r.Node.Name,
            Algo = r.Algo,
            Status = StatusText(r.Status),
            Value = r.Status == HashStatus.Mismatch ? $"{r.Expected} ≠ {r.Actual}" : r.Expected ?? r.Actual ?? "",
        }).ToList();
        VerifyGrid.Visibility = Visibility.Visible;
        int bad = results.Count(r => r.Status is HashStatus.Mismatch or HashStatus.Missing);
        MainWindow.Instance?.SetStatus(bad == 0 ? Loc.F("Status.HashesOk", results.Count) : Loc.F("Status.HashesBad", bad, results.Count));
    }

    private void OnUpdateAllHashes(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        int n = fit.UpdateAllHashes();
        Modified();
        if (_currentImage != null) RefreshHashGrid(_currentImage);
        OnVerifyHashes(sender, e);
        MainWindow.Instance?.SetStatus(Loc.F("Status.HashesUpdated", n));
    }

    private void OnSignatures(object sender, RoutedEventArgs e)
    {
        if (Fit == null) return;
        CommitPendingEdits();
        new SignatureWindow { Owner = Window.GetWindow(this) }.ShowDialog();
        Reload(keepSelection: true);
    }

    private async void OnRemoveSignatures(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        if (!await Dialogs.ConfirmAsync(Loc.T("Msg.RemoveSignatures"))) return;
        int n = fit.RemoveSignatures();
        Modified();
        Reload(keepSelection: true);
        MainWindow.Instance?.SetStatus(Loc.F("Status.SignaturesRemoved", n));
    }

    // ------------------------------------------------------------------ images

    private async void OnAddImage(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        var dlg = new AddImageDialog(fit) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;
        try
        {
            var r = dlg.Result;
            var node = fit.AddImage(r.Name, r.Description, r.Type, r.Arch, r.Os, r.Compression, r.Data, r.Load, r.Entry, r.HashAlgorithms);
            if (r.AddToDefaultConfig) AttachToDefaultConfig(fit, node);
            Modified();
            _currentImage = node;
            _currentConfig = null;
            Reload(keepSelection: true);
            MainWindow.Instance?.SetStatus(Loc.F("Status.ImageAdded", node.Name));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private static void AttachToDefaultConfig(FitImage fit, FdtNode image)
    {
        var confName = fit.DefaultConfiguration;
        var conf = confName != null ? fit.ConfigurationsNode?.GetChild(confName) : null;
        conf ??= fit.AddConfiguration("conf-1", Loc.T("Fit.DefaultConfigDescription"));
        string prop = FitImage.ImageType(image) switch
        {
            "kernel" or "kernel_noload" => "kernel",
            "flat_dt" => "fdt",
            "ramdisk" => "ramdisk",
            "firmware" => "firmware",
            "fpga" => "fpga",
            _ => "loadables",
        };
        var list = conf.GetProperty(prop)?.AsStringList() ?? [];
        if (prop is "kernel" or "ramdisk" or "firmware") list = [image.Name];
        else if (!list.Contains(image.Name)) list.Add(image.Name);
        conf.SetStringList(prop, list);
    }

    private async void OnRemoveImage(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        var img = _currentImage;
        if (fit == null || img == null) return;
        if (!await Dialogs.ConfirmAsync(Loc.F("Msg.RemoveImage", img.Name), yes: Loc.T("Common.Delete"))) return;
        fit.RemoveImage(img);
        _currentImage = null;
        _panelDirty = false;
        Modified();
        Reload();
        MainWindow.Instance?.SetStatus(Loc.F("Status.ImageRemoved", img.Name));
    }

    private void MoveImage(int delta)
    {
        var fit = Fit;
        var img = _currentImage;
        if (fit?.ImagesNode == null || img == null) return;
        var list = fit.ImagesNode.Children;
        int i = list.IndexOf(img);
        int j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count) return;
        list.RemoveAt(i);
        list.Insert(j, img);
        Modified();
        Reload(keepSelection: true);
    }

    private void OnImageUp(object sender, RoutedEventArgs e) => MoveImage(-1);

    private void OnImageDown(object sender, RoutedEventArgs e) => MoveImage(1);

    private async void OnApplyImage(object sender, RoutedEventArgs e)
    {
        try
        {
            ApplyImage();
            MainWindow.Instance?.SetStatus(Loc.T("Status.Applied"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void ApplyImage()
    {
        var fit = Fit;
        var img = _currentImage;
        if (fit == null || img == null) return;

        var name = ImgName.Text.Trim();
        if (name.Length == 0) throw new InvalidOperationException(Loc.T("Msg.NameRequired"));
        ulong? load = ParseOptionalAddress(ImgLoad.Text, "load");
        ulong? entry = ParseOptionalAddress(ImgEntry.Text, "entry");

        fit.RenameImage(img, name);
        SetOrRemove(img, "description", ImgDesc.Text, keepEmpty: true);
        SetOrRemove(img, "type", ImgType.Text);
        SetOrRemove(img, "arch", ImgArch.Text);
        SetOrRemove(img, "os", ImgOs.Text);
        SetOrRemove(img, "compression", string.IsNullOrWhiteSpace(ImgComp.Text) ? "none" : ImgComp.Text);
        if (load is { } l) img.SetProperty("load", fit.EncodeAddress(l)); else img.RemoveProperty("load");
        if (entry is { } en) img.SetProperty("entry", fit.EncodeAddress(en)); else img.RemoveProperty("entry");
        _panelDirty = false;
        Modified();
        Reload(keepSelection: true);
    }

    private static ulong? ParseOptionalAddress(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!Hex.TryParseNumber(text, out var v)) throw new FormatException(Loc.F("Msg.BadNumber", what, text));
        return v;
    }

    private static void SetOrRemove(FdtNode node, string prop, string value, bool keepEmpty = false)
    {
        value = value.Trim();
        if (value.Length == 0 && !keepEmpty) node.RemoveProperty(prop);
        else node.SetString(prop, value);
    }

    private async void OnExtractRaw(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null) return;
        var path = Dialogs.SaveFile("Dlg.ExtractImage", ItsExporter.SuggestFileName(img), Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            File.WriteAllBytes(path, FitImage.GetData(img));
            MainWindow.Instance?.SetStatus(Loc.F("Status.Extracted", img.Name, path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnExtractDecompressed(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null) return;
        var suggested = Path.GetFileNameWithoutExtension(ItsExporter.SuggestFileName(img));
        var path = Dialogs.SaveFile("Dlg.ExtractImage", suggested, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var payload = await Task.Run(() => FitImage.GetPayload(img));
            File.WriteAllBytes(path, payload);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Extracted", img.Name, path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void ReplaceData(bool compress)
    {
        var fit = Fit;
        var img = _currentImage;
        if (fit == null || img == null) return;
        var path = Dialogs.OpenFile("Dlg.ReplaceData", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var data = File.ReadAllBytes(path);
            var method = img.GetString("compression") ?? "none";
            if (compress)
            {
                if (Compression.Detect(data) is { } already &&
                    !await Dialogs.ConfirmAsync(Loc.F("Msg.AlreadyCompressed", already, method), yes: Loc.T("Fit.CompressAnyway")))
                    compress = false;
                if (compress)
                {
                    var source = data;
                    data = await Task.Run(() => Compression.Compress(method, source));
                }
            }
            if (FitImage.IsDeviceTree(img) && !compress && !FdtBlob.HasMagic(data) &&
                (img.GetString("compression") ?? "none") == "none" &&
                !await Dialogs.ConfirmAsync(Loc.T("Msg.NotADtb"), yes: Loc.T("Common.Continue")))
                return;
            fit.SetData(img, data);
            Modified();
            Reload(keepSelection: true);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Replaced", img.Name, data.Length.ToString("N0")));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnReplaceRaw(object sender, RoutedEventArgs e) => ReplaceData(false);

    private void OnReplaceCompress(object sender, RoutedEventArgs e) => ReplaceData(true);

    private void OnHexView(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null) return;
        new HexViewerWindow(img.Name, FitImage.GetData(img)) { Owner = Window.GetWindow(this) }.Show();
    }

    private async void OnEditDtb(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        var img = _currentImage;
        if (fit == null || img == null) return;
        try
        {
            CommitPendingEdits();
            MainWindow.Instance?.DtsPage.OpenEmbedded(fit, img);
            MainWindow.Instance?.Navigate("Dts");
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.DecompileFailed", ex.Message));
        }
    }

    private async void OnCheckDtb(object sender, RoutedEventArgs e)
    {
        if (_currentImage is not { } img) return;
        try
        {
            CommitPendingEdits();
            var report = DtsCheckReport.BuildForImage(img); // fast, and Loc needs the UI thread
            DtsCheckReport.Show(Loc.T("Chk.Title"), report, this);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnShowInTree(object sender, RoutedEventArgs e)
    {
        var node = _currentImage ?? _currentConfig;
        if (node == null) return;
        MainWindow.Instance?.TreePage.SelectNode(node);
        MainWindow.Instance?.Navigate("Tree");
    }

    private void OnAddHash(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null || NewHashAlgo.SelectedItem is not string algo) return;
        int i = 1;
        while (img.GetChild($"hash-{i}") != null) i++;
        var h = new FdtNode($"hash-{i}");
        h.SetString("algo", algo);
        img.AddChild(h);
        FitImage.UpdateHashes(img);
        Modified();
        RefreshHashGrid(img);
    }

    private void OnRemoveHash(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null || HashesGrid.SelectedItem is not HashRow { HashNode: { } node }) return;
        img.RemoveChild(node);
        Modified();
        RefreshHashGrid(img);
    }

    private void OnUpdateImageHashes(object sender, RoutedEventArgs e)
    {
        var img = _currentImage;
        if (img == null) return;
        FitImage.UpdateHashes(img);
        Modified();
        RefreshHashGrid(img);
    }

    // ------------------------------------------------------------------ configurations

    private void OnAddConfig(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        int i = 1;
        while (fit.ConfigurationsNode?.GetChild($"conf-{i}") != null) i++;
        var kernel = fit.Images.FirstOrDefault(x => FitImage.ImageType(x).StartsWith("kernel"))?.Name;
        var fdt = fit.Images.FirstOrDefault(FitImage.IsDeviceTree)?.Name;
        var ramdisk = fit.Images.FirstOrDefault(x => FitImage.ImageType(x) == "ramdisk")?.Name;
        var conf = fit.AddConfiguration($"conf-{i}", Loc.T("Fit.DefaultConfigDescription"), kernel, fdt, ramdisk);
        Modified();
        _currentConfig = conf;
        _currentImage = null;
        Reload(keepSelection: true);
    }

    private async void OnRemoveConfig(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        var conf = _currentConfig;
        if (fit == null || conf == null) return;
        if (!await Dialogs.ConfirmAsync(Loc.F("Msg.RemoveConfig", conf.Name), yes: Loc.T("Common.Delete"))) return;
        fit.RemoveConfiguration(conf);
        _currentConfig = null;
        _panelDirty = false;
        Modified();
        Reload();
    }

    private void OnSetDefaultConfig(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null || _currentConfig == null) return;
        fit.DefaultConfiguration = _currentConfig.Name;
        Modified();
        Reload(keepSelection: true);
    }

    private async void OnApplyConfig(object sender, RoutedEventArgs e)
    {
        try
        {
            ApplyConfig();
            MainWindow.Instance?.SetStatus(Loc.T("Status.Applied"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void ApplyConfig()
    {
        var fit = Fit;
        var conf = _currentConfig;
        if (fit == null || conf == null) return;
        var name = CfgName.Text.Trim();
        if (name.Length == 0) throw new InvalidOperationException(Loc.T("Msg.NameRequired"));
        fit.RenameConfiguration(conf, name);
        SetOrRemove(conf, "description", CfgDesc.Text, keepEmpty: true);
        SetList(conf, "kernel", CfgKernel.Text);
        SetList(conf, "fdt", CfgFdt.Text);
        SetList(conf, "ramdisk", CfgRamdisk.Text);
        SetList(conf, "loadables", CfgLoadables.Text);
        SetList(conf, "firmware", CfgFirmware.Text);
        SetList(conf, "fpga", CfgFpga.Text);
        SetList(conf, "compatible", CfgCompatible.Text);
        if (CfgDefault.IsChecked == true) fit.DefaultConfiguration = conf.Name;
        else if (fit.DefaultConfiguration == conf.Name) fit.DefaultConfiguration = null;
        _panelDirty = false;
        Modified();
        Reload(keepSelection: true);
    }

    private static void SetList(FdtNode node, string prop, string text)
    {
        var items = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (items.Length == 0) node.RemoveProperty(prop);
        else node.SetStringList(prop, items);
    }

    // ------------------------------------------------------------------ save options

    private void OnLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LayoutCombo == null || AlignBox == null) return;
        var layout = (FitDataLayout)Math.Max(0, LayoutCombo.SelectedIndex);
        AlignBox.IsEnabled = layout != FitDataLayout.Embedded;
        PositionBox.IsEnabled = layout == FitDataLayout.ExternalAbsolute;
        if (_loading) return;
        Doc.SaveOptions.Layout = layout;
        if (Doc.HasDocument) Doc.MarkModified(this);
    }

    private void OnSaveOptionText(object sender, TextChangedEventArgs e)
    {
        if (_loading || AlignBox == null || PositionBox == null) return;
        Doc.SaveOptions.BlockAlign = Hex.TryParseNumber(AlignBox.Text, out var a) ? (int)a : 0;
        Doc.SaveOptions.ExternalPosition = Hex.TryParseNumber(PositionBox.Text, out var p) ? (uint)p : 0;
    }

    // ------------------------------------------------------------------ empty / not-fit states

    private void OnEmptyOpen(object sender, RoutedEventArgs e) => MainWindow.Instance?.OpenCommand();

    private void OnEmptyNew(object sender, RoutedEventArgs e) => MainWindow.Instance?.NewCommand();

    private void OnEmptyBuild(object sender, RoutedEventArgs e) => MainWindow.Instance?.BuildFromItsCommand();

    private void OnShowTree(object sender, RoutedEventArgs e) => MainWindow.Instance?.Navigate("Tree");

    private async void OnDecompileWholeTree(object sender, RoutedEventArgs e)
    {
        var fit = Fit;
        if (fit == null) return;
        try
        {
            MainWindow.Instance?.DtsPage.OpenText(DtsDecompiler.Decompile(fit.Tree), null);
            MainWindow.Instance?.Navigate("Dts");
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }
}
