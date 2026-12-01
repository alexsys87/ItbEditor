using System.IO;
using System.Windows;
using System.Windows.Controls;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;
using ItbEditor.Services;

namespace ItbEditor.Popups;

/// <summary>Values collected by <see cref="AddImageDialog"/>.</summary>
public sealed class NewImageSpec
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Type { get; init; }
    public required string Arch { get; init; }
    public required string Os { get; init; }
    public required string Compression { get; init; }
    public required byte[] Data { get; init; }
    public ulong? Load { get; init; }
    public ulong? Entry { get; init; }
    public required List<string> HashAlgorithms { get; init; }
    public bool AddToDefaultConfig { get; init; }
}

public partial class AddImageDialog
{
    private readonly FitImage _fit;
    private byte[]? _data;

    public AddImageDialog(FitImage fit)
    {
        _fit = fit;
        InitializeComponent();
        foreach (var t in UbootTables.Type) TypeCombo.Items.Add(t.Name);
        foreach (var a in UbootTables.Arch) ArchCombo.Items.Add(a.Name);
        foreach (var o in UbootTables.Os) OsCombo.Items.Add(o.Name);
        foreach (var c in UbootTables.Compression) CompCombo.Items.Add(c.Name);
        foreach (var h in UbootTables.HashAlgorithms)
            HashPanel.Children.Add(new CheckBox { Content = h, Tag = h, Margin = new Thickness(0, 0, 14, 4), IsChecked = h is "sha256" or "crc32" });

        // sensible defaults taken from existing images
        var first = fit.Images.FirstOrDefault();
        ArchCombo.Text = first?.GetString("arch") ?? "arm64";
        OsCombo.Text = "linux";
        TypeCombo.Text = "kernel";
        CompCombo.Text = "none";
    }

    public NewImageSpec? Result { get; private set; }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.PickPayload", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            _data = File.ReadAllBytes(path);
            FileBox.Text = path;
            GuessFromFile(path, _data);
        }
        catch (Exception ex)
        {
            FileInfoText.Text = ex.Message;
        }
    }

    private void GuessFromFile(string path, byte[] data)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        string type = "kernel";
        // the signature decides; the extension only helps for formats without a reliable one
        string comp = Compression.Detect(data) ?? ext switch
        {
            ".gz" => "gzip",
            ".lzma" => "lzma",
            ".lz4" => "lz4",
            ".zst" => "zstd",
            ".bz2" => "bzip2",
            ".lzo" => "lzo",
            _ => "none",
        };

        var lower = Path.GetFileName(path).ToLowerInvariant();
        if (FdtBlob.HasMagic(data) || ext is ".dtb" or ".dtbo") type = "flat_dt";
        else if (lower.Contains("cpio") || lower.Contains("initrd") || lower.Contains("ramdisk") || lower.Contains("rootfs")) type = "ramdisk";
        else if (lower.Contains("bl31") || lower.Contains("atf")) type = "firmware";
        else if (lower.Contains("tee") || lower.Contains("optee")) type = "tee";
        else if (ext is ".bit" || (ext is ".bin" && lower.Contains("fpga"))) type = "fpga";
        else if (lower.Contains("u-boot") || lower.Contains("uboot")) type = "firmware";

        TypeCombo.Text = type;
        CompCombo.Text = comp;
        CompressCheck.IsChecked = false;
        CompressCheck.IsEnabled = comp == "none";

        string prefix = type switch
        {
            "flat_dt" => "fdt",
            "ramdisk" => "ramdisk",
            _ => type.Replace('_', '-'),
        };
        int i = 1;
        while (_fit.ImagesNode?.GetChild($"{prefix}-{i}") != null) i++;
        NameBox.Text = $"{prefix}-{i}";
        DescBox.Text = Path.GetFileName(path);
        FileInfoText.Text = $"{Hex.Size(data.Length)}  •  CRC32 {Crc32.Compute(data):x8}";
    }

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypeCombo.SelectedItem is "flat_dt")
        {
            OsCombo.Text = "";
            LoadBox.Text = "";
            EntryBox.Text = "";
        }
    }

    private void OnCompressToggled(object sender, RoutedEventArgs e)
    {
        // keep a method the user already picked; gzip is the one every U-Boot build supports
        if (CompressCheck.IsChecked == true)
        {
            if (!IsCompressible(CompCombo.Text.Trim())) CompCombo.Text = "gzip";
        }
        else
        {
            CompCombo.Text = "none";
        }
    }

    private static bool IsCompressible(string compression) =>
        compression is not ("" or "none") && Compression.CanHandle(compression);

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_data == null) throw new InvalidOperationException(Loc.T("Msg.ChooseFile"));
            var name = NameBox.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException(Loc.T("Msg.NameRequired"));
            if (_fit.ImagesNode?.GetChild(name) != null) throw new InvalidOperationException(Loc.F("Msg.ImageExists", name));
            ulong? load = null, entry = null;
            if (!string.IsNullOrWhiteSpace(LoadBox.Text))
            {
                if (!Hex.TryParseNumber(LoadBox.Text, out var l)) throw new FormatException(Loc.F("Msg.BadNumber", "load", LoadBox.Text));
                load = l;
            }
            if (!string.IsNullOrWhiteSpace(EntryBox.Text))
            {
                if (!Hex.TryParseNumber(EntryBox.Text, out var en)) throw new FormatException(Loc.F("Msg.BadNumber", "entry", EntryBox.Text));
                entry = en;
            }
            var compression = string.IsNullOrWhiteSpace(CompCombo.Text) ? "none" : CompCombo.Text.Trim();
            var data = _data;
            if (CompressCheck.IsChecked == true)
            {
                if (!IsCompressible(compression)) throw new InvalidOperationException(Loc.F("Msg.CannotCompress", compression));
                IsEnabled = false;
                try
                {
                    var source = _data;
                    data = await Task.Run(() => Compression.Compress(compression, source));
                }
                finally
                {
                    IsEnabled = true;
                }
            }
            Result = new NewImageSpec
            {
                Name = name,
                Description = DescBox.Text,
                Type = string.IsNullOrWhiteSpace(TypeCombo.Text) ? "kernel" : TypeCombo.Text.Trim(),
                Arch = ArchCombo.Text.Trim(),
                Os = OsCombo.Text.Trim(),
                Compression = compression,
                Data = data,
                Load = load,
                Entry = entry,
                HashAlgorithms = HashPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList(),
                AddToDefaultConfig = AttachCheck.IsChecked == true,
            };
            DialogResult = true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
