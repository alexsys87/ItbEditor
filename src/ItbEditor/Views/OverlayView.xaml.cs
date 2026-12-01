using System.IO;
using System.Windows;
using System.Windows.Controls;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Where a device tree comes from: a file, the open document, or a flat_dt image of the open FIT.</summary>
public sealed class TreeSource
{
    public string? FilePath { get; init; }
    public string? ImageName { get; init; }
    public bool Document { get; init; }

    public string Name => Document ? Loc.T("Cmp.CurrentDocument") : ImageName != null ? $"FIT: {ImageName}" : Path.GetFileName(FilePath!);

    public override string ToString() => Document || ImageName != null ? Name : FilePath!;
}

/// <summary>Applies device tree overlays to a base DTB, as U-Boot does for FIT configurations and as fdtoverlay does.</summary>
public partial class OverlayView : UserControl
{
    private TreeSource? _base;
    private FdtTree? _baseTree;
    private FdtTree? _result;
    private string _resultName = "";

    private static DocumentState Doc => DocumentState.Current;

    public OverlayView()
    {
        InitializeComponent();
        Doc.DocumentReplaced += (_, _) => RefreshFitLists();
        Doc.Modified += (_, _) => RefreshFitLists();
        Loc.LanguageChanged += (_, _) => UpdateBaseText();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefreshFitLists();
        };
        RefreshFitLists();
        UpdateBaseText();
    }

    // ------------------------------------------------------------------ inputs

    private void RefreshFitLists()
    {
        var fit = Doc.Fit is { IsFit: true } f ? f : null;
        var images = fit?.Images.Where(FitImage.IsDeviceTree).Select(i => i.Name).ToList() ?? [];
        foreach (var combo in new[] { BaseImageCombo, OverlayImageCombo })
        {
            var selected = combo.SelectedItem as string;
            combo.Items.Clear();
            foreach (var name in images) combo.Items.Add(name);
            combo.SelectedItem = selected != null && images.Contains(selected) ? selected : images.FirstOrDefault();
            combo.IsEnabled = images.Count > 0;
        }
        var configs = fit?.Configurations.Where(c => c.GetProperty("fdt") != null).Select(c => c.Name).ToList() ?? [];
        var selectedConfig = ConfigCombo.SelectedItem as string;
        ConfigCombo.Items.Clear();
        foreach (var name in configs) ConfigCombo.Items.Add(name);
        ConfigCombo.SelectedItem = selectedConfig != null && configs.Contains(selectedConfig) ? selectedConfig : fit?.DefaultConfiguration is { } d && configs.Contains(d) ? d : configs.FirstOrDefault();
        ConfigCombo.IsEnabled = configs.Count > 0;
    }

    private void SetBase(TreeSource source)
    {
        _base = source;
        _baseTree = null;
        UpdateBaseText();
    }

    private void UpdateBaseText() => BaseText.Text = _base?.ToString() ?? Loc.T("Ov.NoBase");

    private void OnBaseFile(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.OverlayBase", Dialogs.DtbFilter, Dialogs.DtsFilter, Dialogs.AllFilter);
        if (path != null) SetBase(new TreeSource { FilePath = path });
    }

    private void OnBaseDocument(object sender, RoutedEventArgs e) => SetBase(new TreeSource { Document = true });

    private void OnBaseImage(object sender, RoutedEventArgs e)
    {
        if (BaseImageCombo.SelectedItem is string name) SetBase(new TreeSource { ImageName = name });
    }

    private void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.OpenFiles("Dlg.OverlayFiles", "Filter.Overlay", Dialogs.AllFilter);
        if (files == null) return;
        foreach (var f in files) OverlaysList.Items.Add(new TreeSource { FilePath = f });
    }

    private void OnAddImage(object sender, RoutedEventArgs e)
    {
        if (OverlayImageCombo.SelectedItem is string name) OverlaysList.Items.Add(new TreeSource { ImageName = name });
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (OverlaysList.SelectedIndex >= 0) OverlaysList.Items.RemoveAt(OverlaysList.SelectedIndex);
    }

    private void OnUp(object sender, RoutedEventArgs e) => Move(-1);

    private void OnDown(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        int i = OverlaysList.SelectedIndex, j = i + delta;
        if (i < 0 || j < 0 || j >= OverlaysList.Items.Count) return;
        var item = OverlaysList.Items[i];
        OverlaysList.Items.RemoveAt(i);
        OverlaysList.Items.Insert(j, item);
        OverlaysList.SelectedIndex = j;
    }

    /// <summary>A FIT configuration lists the base DTB first and its overlays after it (fdt = "base", "ov1", ...).</summary>
    private async void OnLoadConfig(object sender, RoutedEventArgs e)
    {
        if (ConfigCombo.SelectedItem is not string name || Doc.Fit?.ConfigurationsNode?.GetChild(name) is not { } conf) return;
        var fdts = conf.GetProperty("fdt")?.AsStringList() ?? [];
        if (fdts.Count < 2)
        {
            await Dialogs.InfoAsync(Loc.F("Ov.ConfigNoOverlays", name));
            return;
        }
        SetBase(new TreeSource { ImageName = fdts[0] });
        OverlaysList.Items.Clear();
        foreach (var o in fdts.Skip(1)) OverlaysList.Items.Add(new TreeSource { ImageName = o });
    }

    /// <summary>Reads a tree; sources are compiled with __symbols__ (dtc -@), which overlays need.</summary>
    private static async Task<FdtTree> LoadAsync(TreeSource s)
    {
        if (s.Document)
        {
            var fit = Doc.Fit ?? throw new InvalidOperationException(Loc.T("Cmp.NoDocument"));
            if (fit.IsFit) throw new InvalidOperationException(Loc.T("Ov.DocumentIsFit"));
            return fit.Tree.Clone();
        }
        if (s.ImageName != null)
        {
            var image = Doc.Fit?.ImagesNode?.GetChild(s.ImageName) ?? throw new InvalidOperationException(Loc.F("Ov.NoImage", s.ImageName));
            var payload = await Task.Run(() => FitImage.GetPayload(image));
            if (!FdtBlob.HasMagic(payload)) throw new InvalidDataException(Loc.F("Ov.NotDtb", s.Name));
            return FdtBlob.Read(payload);
        }

        var path = s.FilePath!;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".dts" or ".dtsi" or ".dtso")
        {
            var text = await File.ReadAllTextAsync(path);
            var options = DtsEditorView.CreateCompileOptions(path);
            options.GenerateSymbols = true;
            var r = await Task.Run(() => DtsCompiler.Compile(text, path, options));
            if (!r.Success)
            {
                var errors = r.Diagnostics.Where(d => d.Severity == DtsSeverity.Error).Take(5).Select(d => d.ToString());
                throw new InvalidDataException(Loc.F("Cmp.CompileFailed", Path.GetFileName(path), string.Join("\n", errors)));
            }
            return r.Tree!;
        }
        var bytes = await File.ReadAllBytesAsync(path);
        if (!FdtBlob.HasMagic(bytes)) throw new InvalidDataException(Loc.F("Msg.UnknownFormat", Path.GetFileName(path)));
        var tree = FdtBlob.Read(bytes);
        if (tree.Root.GetChild("images") != null) throw new InvalidDataException(Loc.F("Ov.FileIsFit", Path.GetFileName(path)));
        return tree;
    }

    // ------------------------------------------------------------------ apply

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        if (_base == null)
        {
            await Dialogs.ErrorAsync(Loc.T("Ov.NoBase"));
            return;
        }
        var sources = OverlaysList.Items.OfType<TreeSource>().ToList();
        if (sources.Count == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Ov.NoOverlays"));
            return;
        }
        IsEnabled = false;
        try
        {
            MainWindow.Instance?.FitPage.CommitPendingEdits();
            var baseTree = await LoadAsync(_base);
            if (FdtOverlay.IsOverlay(baseTree)) throw new InvalidDataException(Loc.F("Ov.BaseIsOverlay", _base.Name));
            var overlays = new List<FdtTree>();
            foreach (var s in sources)
            {
                var t = await LoadAsync(s);
                if (!FdtOverlay.IsOverlay(t)) throw new InvalidDataException(Loc.F("Ov.NotOverlay", s.Name));
                overlays.Add(t);
            }

            FdtTree result;
            int step = 0;
            try
            {
                result = baseTree.Clone();
                for (; step < overlays.Count; step++) FdtOverlay.ApplyInPlace(result, overlays[step]);
            }
            catch (FdtOverlayException ex)
            {
                throw new InvalidOperationException(Loc.F("Ov.ApplyFailed", sources[step].Name, ex.Message), ex);
            }

            var changes = FdtDiff.Compare(baseTree, result);
            _baseTree = baseTree;
            _result = result;
            _resultName = Path.GetFileNameWithoutExtension(_base.Document ? Doc.DisplayName : _base.ImageName ?? _base.FilePath!) + "-overlay";
            int added = changes.Count(c => c.Kind is FdtDiffKind.NodeAdded);
            int props = changes.Count(c => c.Kind is FdtDiffKind.PropertyAdded or FdtDiffKind.PropertyChanged);
            ResultText.Text = Loc.F("Ov.ResultText", overlays.Count, _base.Name, added, props, FdtBlob.Write(result).Length.ToString("N0"));
            ResultCard.Visibility = Visibility.Visible;
            MainWindow.Instance?.SetStatus(Loc.F("Ov.Applied", overlays.Count));
        }
        catch (Exception ex)
        {
            ResultCard.Visibility = Visibility.Collapsed;
            _result = null;
            await Dialogs.ErrorAsync(ex.Message, Loc.T("Ov.Failed"));
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnSaveResult(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var path = Dialogs.SaveFile("Dlg.SaveDtb", _resultName + ".dtb", Dialogs.DtbFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var blob = FdtBlob.Write(_result);
            await File.WriteAllBytesAsync(path, blob);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Saved", path, blob.Length.ToString("N0")));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnOpenResult(object sender, RoutedEventArgs e)
    {
        if (_result == null || MainWindow.Instance is not { } window) return;
        if (!await window.ConfirmDiscardAsync()) return;
        Doc.SetNew(new FitImage(_result.Clone()));
        window.Navigate("Tree");
    }

    private void OnResultDts(object sender, RoutedEventArgs e)
    {
        if (_result == null || MainWindow.Instance is not { } window) return;
        window.DtsPage.OpenText(DtsDecompiler.Decompile(_result), _resultName + ".dts");
        window.Navigate("Dts");
    }

    private void OnShowChanges(object sender, RoutedEventArgs e)
    {
        if (_result == null || _baseTree == null) return;
        var report = FdtDiff.Report(FdtDiff.Compare(_baseTree, _result), _base?.Name ?? "base", _resultName);
        new TextReportWindow(Loc.T("Ov.ShowChanges"), report) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
}
