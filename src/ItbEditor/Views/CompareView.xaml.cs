using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UImage;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Row of the differences grid.</summary>
public sealed class DiffRow(FdtDiffEntry entry, string kindText, Brush brush)
{
    public FdtDiffEntry Entry { get; } = entry;
    public string Marker => Entry.Kind switch
    {
        FdtDiffKind.NodeAdded or FdtDiffKind.PropertyAdded => "+",
        FdtDiffKind.NodeRemoved or FdtDiffKind.PropertyRemoved => "−",
        _ => "~",
    };
    public string KindText { get; } = kindText;
    public Brush MarkerBrush { get; } = brush;
    public string Path => Entry.Path;
    public string Property => Entry.Property ?? "";
    public string Left => Entry.LeftText ?? "";
    public string Right => Entry.RightText ?? "";
}

/// <summary>Structural comparison of two device trees or FIT images (DTB, DTBO, ITB, DTS, ITS).</summary>
public partial class CompareView : UserControl
{
    /// <summary>Placeholder in a path box meaning "the document open in the editor".</summary>
    private static string DocumentMarker => Loc.T("Cmp.CurrentDocument");

    private List<DiffRow> _rows = [];
    private string _leftName = "", _rightName = "";
    private string _marker = "";

    public CompareView()
    {
        InitializeComponent();
        Loc.LanguageChanged += (_, _) =>
        {
            // the "current document" placeholder is localized: keep it recognizable after a language switch
            var marker = DocumentMarker;
            if (_marker.Length > 0)
            {
                if (LeftBox.Text == _marker) LeftBox.Text = marker;
                if (RightBox.Text == _marker) RightBox.Text = marker;
            }
            _marker = marker;
            UpdateSummary();
            if (_rows.Count > 0) ApplyFilter();
        };
        Loaded += (_, _) => _marker = DocumentMarker;
    }

    private void OnBrowseLeft(object sender, RoutedEventArgs e) => Browse(LeftBox);

    private void OnBrowseRight(object sender, RoutedEventArgs e) => Browse(RightBox);

    private static void Browse(TextBox box)
    {
        var path = Dialogs.OpenFile("Dlg.CompareFile", Dialogs.AnyOpenFilter, Dialogs.FitFilter, Dialogs.DtbFilter, Dialogs.DtsFilter, Dialogs.ItsFilter, Dialogs.AllFilter);
        if (path != null) box.Text = path;
    }

    private void OnUseDocument(object sender, RoutedEventArgs e) => LeftBox.Text = DocumentMarker;

    private void OnSwap(object sender, RoutedEventArgs e) => (LeftBox.Text, RightBox.Text) = (RightBox.Text, LeftBox.Text);

    /// <summary>Prepares a comparison with the current document on the left (used from other pages).</summary>
    public void CompareWithDocument()
    {
        LeftBox.Text = DocumentMarker;
        RightBox.Focus();
    }

    private async void OnCompare(object sender, RoutedEventArgs e)
    {
        var left = LeftBox.Text.Trim();
        var right = RightBox.Text.Trim();
        if (left.Length == 0 || right.Length == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Cmp.NeedTwo"));
            return;
        }
        var options = new FdtDiffOptions
        {
            IgnorePhandles = IgnorePhandlesCheck.IsChecked == true,
            ExpandEmbeddedDtbs = ExpandDtbCheck.IsChecked == true,
        };
        IsEnabled = false;
        MainWindow.Instance?.SetStatus(Loc.T("Cmp.Comparing"));
        try
        {
            FitPageCommit();
            var leftTree = await LoadAsync(left);
            var rightTree = await LoadAsync(right);
            var entries = await Task.Run(() => FdtDiff.Compare(leftTree, rightTree, options));
            _leftName = left;
            _rightName = right;
            _rows = entries.Select(MakeRow).ToList();
            ApplyFilter();
            CopyButton.IsEnabled = SaveButton.IsEnabled = true;
            MainWindow.Instance?.SetStatus(Loc.F("Cmp.Done", entries.Count));
        }
        catch (Exception ex)
        {
            MainWindow.Instance?.SetStatus(Loc.T("Cmp.Failed"));
            await Dialogs.ErrorAsync(ex.Message, Loc.T("Cmp.Failed"));
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private static void FitPageCommit() => MainWindow.Instance?.FitPage.CommitPendingEdits();

    /// <summary>Reads a device tree from a file (binary or source) or takes the open document.</summary>
    private static async Task<FdtTree> LoadAsync(string what)
    {
        if (what == DocumentMarker)
            return DocumentState.Current.Fit?.Tree.Clone() ?? throw new InvalidOperationException(Loc.T("Cmp.NoDocument"));

        if (!File.Exists(what)) throw new FileNotFoundException(Loc.F("Cmp.FileNotFound", what));
        var ext = Path.GetExtension(what).ToLowerInvariant();
        if (ext is ".dts" or ".dtsi" or ".dtso" or ".its")
        {
            var text = await File.ReadAllTextAsync(what);
            var result = await Task.Run(() => DtsCompiler.Compile(text, what, DtsEditorView.CreateCompileOptions(what)));
            if (!result.Success)
            {
                var errors = result.Diagnostics.Where(d => d.Severity == DtsSeverity.Error).Take(5).Select(d => d.ToString());
                throw new InvalidDataException(Loc.F("Cmp.CompileFailed", Path.GetFileName(what), string.Join("\n", errors)));
            }
            return result.Tree!;
        }

        var bytes = await File.ReadAllBytesAsync(what);
        if (LegacyUImage.IsLegacy(bytes)) throw new InvalidDataException(Loc.F("Cmp.UImageNotSupported", Path.GetFileName(what)));
        if (!FdtBlob.HasMagic(bytes)) throw new InvalidDataException(Loc.F("Msg.UnknownFormat", Path.GetFileName(what)));
        // FitImage.Load also brings external data (mkimage -E) into the tree, so layouts compare by content
        return await Task.Run(() => FitImage.Load(bytes).Tree);
    }

    private DiffRow MakeRow(FdtDiffEntry e)
    {
        var (key, brushKey, fallback) = e.Kind switch
        {
            FdtDiffKind.NodeAdded => ("Cmp.NodeAdded", "SystemFillColorSuccessBrush", Brushes.SeaGreen),
            FdtDiffKind.PropertyAdded => ("Cmp.PropertyAdded", "SystemFillColorSuccessBrush", Brushes.SeaGreen),
            FdtDiffKind.NodeRemoved => ("Cmp.NodeRemoved", "SystemFillColorCriticalBrush", Brushes.IndianRed),
            FdtDiffKind.PropertyRemoved => ("Cmp.PropertyRemoved", "SystemFillColorCriticalBrush", Brushes.IndianRed),
            FdtDiffKind.HeaderChanged => ("Cmp.HeaderChanged", "SystemFillColorCautionBrush", Brushes.DarkGoldenrod),
            _ => ("Cmp.PropertyChanged", "SystemFillColorCautionBrush", Brushes.DarkGoldenrod),
        };
        var brush = TryFindResource(brushKey) as Brush ?? fallback;
        return new DiffRow(e, Loc.T(key), brush);
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private IEnumerable<DiffRow> VisibleRows()
    {
        var q = FilterBox.Text.Trim();
        return q.Length == 0
            ? _rows
            : _rows.Where(r => r.Path.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || r.Property.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || r.Left.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || r.Right.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyFilter()
    {
        DiffGrid.ItemsSource = VisibleRows().ToList();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (string.IsNullOrEmpty(_leftName))
        {
            SummaryText.Text = "";
            return;
        }
        int added = _rows.Count(r => r.Entry.Kind is FdtDiffKind.NodeAdded or FdtDiffKind.PropertyAdded);
        int removed = _rows.Count(r => r.Entry.Kind is FdtDiffKind.NodeRemoved or FdtDiffKind.PropertyRemoved);
        int changed = _rows.Count - added - removed;
        SummaryText.Text = _rows.Count == 0 ? Loc.T("Cmp.Identical") : Loc.F("Cmp.Summary", _rows.Count, added, removed, changed);
    }

    private string Report() => FdtDiff.Report(VisibleRows().Select(r => r.Entry), _leftName, _rightName);

    private async void OnCopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Report());
            MainWindow.Instance?.SetStatus(Loc.T("Cmp.Copied"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnSaveReport(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.SaveFile("Common.SaveAs", "compare.txt", "Filter.Text", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            await File.WriteAllTextAsync(path, Report());
            MainWindow.Instance?.SetStatus(Loc.F("Status.Exported", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }
}
