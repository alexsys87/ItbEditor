using System.IO;
using System.Windows;
using System.Windows.Controls;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;
using ItbEditor.Core.Util;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Viewer / editor / builder for legacy U-Boot images (uImage, 64-byte header).</summary>
public partial class UImageView : UserControl
{
    private LegacyUImage? _image;
    private readonly List<byte[]> _parts = [];
    private string? _path;
    private bool _dirty;
    private bool _loading;

    public UImageView()
    {
        InitializeComponent();
        foreach (var t in UbootTables.Type) TypeCombo.Items.Add(t);
        foreach (var a in UbootTables.Arch) ArchCombo.Items.Add(a);
        foreach (var o in UbootTables.Os) OsCombo.Items.Add(o);
        foreach (var c in UbootTables.Compression) CompCombo.Items.Add(c);
        Loc.LanguageChanged += (_, _) => RefreshInfo();
        ShowState();
    }

    public bool IsDirty => _dirty;

    private void ShowState()
    {
        bool has = _image != null;
        EmptyState.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        EditorRoot.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = SaveAsButton.IsEnabled = ExtractButton.IsEnabled = ConvertButton.IsEnabled = has;
    }

    public async void LoadFile(string path)
    {
        try
        {
            var img = LegacyUImage.Parse(File.ReadAllBytes(path));
            _image = img;
            _path = path;
            _parts.Clear();
            _parts.AddRange(img.GetParts());
            LoadFields();
            _dirty = false;
            ShowState();
            AppSettings.Current.AddRecent(path);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Opened", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(path), ex.Message));
        }
    }

    private void LoadFields()
    {
        var img = _image!;
        _loading = true;
        NameBox.Text = img.Name;
        TypeCombo.SelectedItem = UbootTables.Find(UbootTables.Type, img.Type);
        ArchCombo.SelectedItem = UbootTables.Find(UbootTables.Arch, img.Arch);
        OsCombo.SelectedItem = UbootTables.Find(UbootTables.Os, img.Os);
        CompCombo.SelectedItem = UbootTables.Find(UbootTables.Compression, img.Compression);
        LoadBox.Text = $"0x{img.LoadAddress:x8}";
        EntryBox.Text = $"0x{img.EntryPoint:x8}";
        _loading = false;
        RefreshParts();
        RefreshInfo();
    }

    private void RefreshParts()
    {
        int sel = PartsList.SelectedIndex;
        PartsList.Items.Clear();
        for (int i = 0; i < _parts.Count; i++)
            PartsList.Items.Add($"#{i}  {Hex.Size(_parts[i].Length)}  crc32={Crc32.Compute(_parts[i]):x8}");
        PartsList.SelectedIndex = Math.Min(sel, _parts.Count - 1);
    }

    private void RefreshInfo()
    {
        if (_image == null) return;
        var text = _image.Describe();
        if (_path != null) text = Loc.T("UImg.File") + " " + _path + "\n" + text;
        if (_dirty) text += "\n" + Loc.T("UImg.Modified");
        InfoText.Text = text;
    }

    private void MarkDirty()
    {
        _dirty = true;
        RefreshInfo();
    }

    private void OnFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading && _image != null) MarkDirty();
    }

    private void OnFieldSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && _image != null) MarkDirty();
    }

    private bool IsMultiSelected =>
        TypeCombo.SelectedItem is UbootTableEntry t && (t.Id == LegacyUImage.TypeMulti || t.Id == LegacyUImage.TypeScript);

    /// <summary>Copies the UI fields into the image and rebuilds the payload.</summary>
    private LegacyUImage BuildImage()
    {
        var img = _image ?? new LegacyUImage();
        img.Name = NameBox.Text;
        if (TypeCombo.SelectedItem is UbootTableEntry t) img.Type = (byte)t.Id;
        if (ArchCombo.SelectedItem is UbootTableEntry a) img.Arch = (byte)a.Id;
        if (OsCombo.SelectedItem is UbootTableEntry o) img.Os = (byte)o.Id;
        if (CompCombo.SelectedItem is UbootTableEntry c) img.Compression = (byte)c.Id;
        if (!Hex.TryParseNumber(LoadBox.Text, out var load) || load > uint.MaxValue)
            throw new FormatException(Loc.F("Msg.BadNumber", "load", LoadBox.Text));
        if (!Hex.TryParseNumber(EntryBox.Text, out var entry) || entry > uint.MaxValue)
            throw new FormatException(Loc.F("Msg.BadNumber", "entry", EntryBox.Text));
        img.LoadAddress = (uint)load;
        img.EntryPoint = (uint)entry;
        if (UpdateTimeCheck.IsChecked == true) img.Timestamp = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (img.IsMulti) img.Data = LegacyUImage.BuildMultiData(_parts);
        else
        {
            if (_parts.Count != 1) throw new InvalidOperationException(Loc.T("Msg.SinglePartOnly"));
            img.Data = _parts[0];
        }
        return img;
    }

    // ------------------------------------------------------------------ commands

    private async void OnNew(object sender, RoutedEventArgs e)
    {
        if (_dirty && !await Dialogs.ConfirmAsync(Loc.T("Msg.DiscardUImage"))) return;
        var path = Dialogs.OpenFile("Dlg.PickPayload", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var data = File.ReadAllBytes(path);
            _image = new LegacyUImage
            {
                Name = Path.GetFileNameWithoutExtension(path).Length > 31 ? Path.GetFileNameWithoutExtension(path)[..31] : Path.GetFileNameWithoutExtension(path),
                Compression = (byte)(UbootTables.Find(UbootTables.Compression, Compression.Detect(data) ?? "none")?.Id ?? 0),
                Data = data,
                Timestamp = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            _parts.Clear();
            _parts.Add(data);
            _path = null;
            LoadFields();
            ShowState();
            MarkDirty();
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (_dirty && !await Dialogs.ConfirmAsync(Loc.T("Msg.DiscardUImage"))) return;
        var path = Dialogs.OpenFile("Dlg.OpenUImage", Dialogs.UImageFilter, Dialogs.AllFilter);
        if (path != null) LoadFile(path);
    }

    /// <summary>Asks to save unsaved changes. Returns false if the user cancelled.</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty || _image == null) return true;
        var answer = await Dialogs.AskSaveChangesAsync(_path != null ? Path.GetFileName(_path) : "uImage");
        if (answer == null) return false;
        if (answer == false) return true;
        return await SaveAsync(false);
    }

    private async Task<bool> SaveAsync(bool saveAs)
    {
        if (_image == null) return false;
        var path = _path;
        if (saveAs || path == null)
        {
            path = Dialogs.SaveFile("Dlg.SaveUImage", _path ?? "uImage", Dialogs.UImageFilter, Dialogs.AllFilter);
            if (path == null) return false;
        }
        try
        {
            var img = BuildImage();
            var bytes = img.Build();
            File.WriteAllBytes(path, bytes);
            _image = LegacyUImage.Parse(bytes);
            _path = path;
            _dirty = false;
            LoadFields();
            MainWindow.Instance?.SetStatus(Loc.F("Status.Saved", path, bytes.Length.ToString("N0")));
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
            return false;
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void OnSaveAs(object sender, RoutedEventArgs e) => await SaveAsync(true);

    private async void OnExtractPayload(object sender, RoutedEventArgs e)
    {
        if (_image == null) return;
        var path = Dialogs.SaveFile("Dlg.ExtractImage", (_path != null ? Path.GetFileNameWithoutExtension(_path) : "payload") + ".bin", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var data = _image.IsMulti ? LegacyUImage.BuildMultiData(_parts) : _parts.FirstOrDefault() ?? [];
            File.WriteAllBytes(path, data);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Exported", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnConvertToFit(object sender, RoutedEventArgs e)
    {
        if (_image == null) return;
        if (MainWindow.Instance == null || !await MainWindow.Instance.ConfirmDiscardAsync()) return;
        try
        {
            var img = BuildImage();
            var fit = FitImage.CreateNew(string.IsNullOrEmpty(img.Name) ? Loc.T("Fit.DefaultDescription") : img.Name);
            List<byte[]> parts = img.IsMulti ? _parts : [img.Data];
            string comp = UbootTables.NameOf(UbootTables.Compression, img.Compression);
            string type = img.IsMulti ? "kernel" : img.TypeName;
            var names = new List<string>();
            for (int i = 0; i < parts.Count; i++)
            {
                // multi-file convention: kernel, ramdisk, device tree
                string partType = !img.IsMulti ? type : i == 0 ? "kernel" : FdtBlobLike(parts[i]) ? "flat_dt" : "ramdisk";
                string name = $"{(partType == "flat_dt" ? "fdt" : partType)}-{i + 1}";
                bool isKernel = partType.StartsWith("kernel");
                fit.AddImage(name, img.Name, partType, img.ArchName, partType == "flat_dt" ? "" : img.OsName,
                    i == 0 || !img.IsMulti ? comp : "none", parts[i],
                    isKernel ? img.LoadAddress : null, isKernel ? img.EntryPoint : null, ["crc32", "sha256"]);
                names.Add(name);
            }
            var conf = fit.AddConfiguration("conf-1", img.Name);
            foreach (var n in names)
            {
                var node = fit.ImagesNode!.GetChild(n)!;
                var prop = FitImage.ImageType(node) switch
                {
                    "kernel" or "kernel_noload" => "kernel",
                    "flat_dt" => "fdt",
                    "ramdisk" => "ramdisk",
                    "firmware" => "firmware",
                    _ => "loadables",
                };
                var list = conf.GetProperty(prop)?.AsStringList() ?? [];
                list.Add(n);
                conf.SetStringList(prop, list);
            }
            DocumentState.Current.SetNew(fit);
            MainWindow.Instance.Navigate("Fit");
            MainWindow.Instance.SetStatus(Loc.T("Status.ConvertedToFit"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private static bool FdtBlobLike(byte[] data) => Core.Fdt.FdtBlob.HasMagic(data);

    // ------------------------------------------------------------------ parts

    private async void OnAddPart(object sender, RoutedEventArgs e)
    {
        if (_image == null) return;
        if (!IsMultiSelected)
        {
            await Dialogs.InfoAsync(Loc.T("Msg.SelectMultiType"));
            return;
        }
        var files = Dialogs.OpenFiles("Dlg.PickPayload", Dialogs.AllFilter);
        if (files == null) return;
        try
        {
            // read everything first so a failing file does not leave a half-applied change
            var data = files.Select(File.ReadAllBytes).ToList();
            _parts.AddRange(data);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
            return;
        }
        RefreshParts();
        MarkDirty();
    }

    private async void OnReplacePart(object sender, RoutedEventArgs e)
    {
        int i = PartsList.SelectedIndex;
        if (_image == null || i < 0) return;
        var path = Dialogs.OpenFile("Dlg.ReplaceData", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            _parts[i] = File.ReadAllBytes(path);
            RefreshParts();
            MarkDirty();
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnExtractPart(object sender, RoutedEventArgs e)
    {
        int i = PartsList.SelectedIndex;
        if (_image == null || i < 0) return;
        var path = Dialogs.SaveFile("Dlg.ExtractImage", $"part{i}.bin", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            File.WriteAllBytes(path, _parts[i]);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Exported", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnRemovePart(object sender, RoutedEventArgs e)
    {
        int i = PartsList.SelectedIndex;
        if (_image == null || i < 0 || _parts.Count <= 1) return;
        _parts.RemoveAt(i);
        RefreshParts();
        MarkDirty();
    }

    private void MovePart(int delta)
    {
        int i = PartsList.SelectedIndex;
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _parts.Count) return;
        (_parts[i], _parts[j]) = (_parts[j], _parts[i]);
        RefreshParts();
        PartsList.SelectedIndex = j;
        MarkDirty();
    }

    private void OnPartUp(object sender, RoutedEventArgs e) => MovePart(-1);

    private void OnPartDown(object sender, RoutedEventArgs e) => MovePart(1);

    private void OnHexPart(object sender, RoutedEventArgs e)
    {
        int i = PartsList.SelectedIndex;
        if (i < 0) return;
        new HexViewerWindow($"part {i}", _parts[i]) { Owner = Window.GetWindow(this) }.Show();
    }
}
