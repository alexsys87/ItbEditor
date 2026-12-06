using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ItbEditor.Controls;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.Util;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Item of the diagnostics list.</summary>
public sealed class DiagnosticItem(DtsDiagnostic d)
{
    public DtsDiagnostic Diagnostic { get; } = d;

    public override string ToString()
    {
        var d = Diagnostic;
        var sev = d.Severity switch
        {
            DtsSeverity.Error => Loc.T("Diag.Error"),
            DtsSeverity.Warning => Loc.T("Diag.Warning"),
            _ => Loc.T("Diag.Info"),
        };
        var file = d.File != null ? Path.GetFileName(d.File) : "";
        return $"{sev,-8} {file}:{d.Line}:{d.Column}  {d.Message}{(d.Code != null ? $"  [{d.Code}]" : "")}";
    }
}

/// <summary>A place in a file, listed in the results panel ("find references").</summary>
public sealed class LocationItem(string? file, int offset, int length, string text)
{
    public string? File { get; } = file;
    public int Offset { get; } = offset;
    public int Length { get; } = length;

    public override string ToString() => text;
}

/// <summary>A node of the outline.</summary>
public sealed class OutlineItem : INotifyPropertyChanged
{
    private bool _expanded;
    private bool _selected;

    /// <summary>The node in the latest parse (replaced in place when only offsets moved).</summary>
    public required DtsSourceNode Node { get; set; }
    public required string Name { get; init; }
    public string LabelText { get; init; } = "";
    public string? ToolTip { get; init; }
    public Brush? LabelBrush { get; init; }
    public Brush? NameBrush { get; init; }
    public bool HasNameBrush => NameBrush is not null;
    public OutlineItem? Parent { get; init; }
    public List<OutlineItem> Children { get; } = [];

    /// <summary>Identifies the node across re-parses (to keep it expanded).</summary>
    public required string Key { get; init; }

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>DTS / DTSI / ITS source editor with compiler, decompiler and embedded-DTB editing.</summary>
public partial class DtsEditorView : UserControl
{
    private readonly DispatcherTimer _checkTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(900) };
    private int _textVersion;
    private readonly HashSet<string> _expandedKeys = [];
    private List<OutlineItem> _outline = [];
    private bool _syncingOutline;
    private string? _filePath;
    private bool _dirty;
    private bool _suppressDirty;
    private FitImage? _embeddedFit;
    private FdtNode? _embeddedNode;

    public DtsEditorView()
    {
        InitializeComponent();
        Code.TextChanged += (_, _) =>
        {
            if (_suppressDirty) return;
            if (!_dirty)
            {
                _dirty = true;
                UpdateFooter();
            }
        };
        Code.CaretMoved += (_, _) =>
        {
            UpdateCaret();
            SyncOutlineToCaret();
        };
        Code.TextChanged += (_, _) =>
        {
            _textVersion++;
            if (!AppSettings.Current.LiveCheck) return;
            _checkTimer.Stop();
            _checkTimer.Start();
        };
        Code.DocumentPath = () => _filePath;
        Code.CompileOptions = () => CreateCompileOptions(_filePath);
        Code.ModelUpdated += (_, _) => RebuildOutline();
        Code.NavigateToFile += (_, e) => _ = NavigateToFileAsync(e.Location, isBack: e.IsBack);
        Code.ZoomRequested += (_, d) => ChangeFont(d);
        _checkTimer.Tick += (_, _) =>
        {
            _checkTimer.Stop();
            _ = LiveCheckAsync();
        };
        Loc.LanguageChanged += (_, _) =>
        {
            UpdateFooter();
            UpdateEmbeddedBanner();
        };
        DocumentState.Current.DocumentReplaced += (_, _) =>
        {
            if (_embeddedFit != null && !ReferenceEquals(_embeddedFit, DocumentState.Current.Fit)) Detach();
        };
        Loaded += (_, _) => ApplySettings();
        UpdateFooter();
    }

    public bool IsDirty => _dirty;

    /// <summary>The file being edited, or null.</summary>
    internal string? FilePath => _filePath;

    /// <summary>For the UI tests: forget the changes, so no "save changes?" question comes.</summary>
    internal void MarkClean()
    {
        _dirty = false;
        UpdateFooter();
    }

    /// <summary>Compile options from the application settings, relative to the given source file.</summary>
    public static DtsCompileOptions CreateCompileOptions(string? sourcePath)
    {
        var o = new DtsCompileOptions
        {
            GenerateSymbols = AppSettings.Current.GenerateSymbols,
            IncludePaths = [.. AppSettings.Current.IncludePaths],
            RunChecks = AppSettings.Current.RunDtsChecks,
            CheckOptions = CreateCheckOptions(),
        };
        if (sourcePath != null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            o.BaseDirectory = dir;
            if (dir != null)
            {
                // common kernel layout: arch/*/boot/dts/... with include/ next to it
                var inc = Path.Combine(dir, "include");
                if (Directory.Exists(inc)) o.IncludePaths.Add(inc);
            }
        }
        return o;
    }

    /// <summary>The checks the settings turn off (names that are not checks are ignored).</summary>
    public static DtsCheckOptions CreateCheckOptions()
    {
        var o = new DtsCheckOptions();
        foreach (var name in AppSettings.Current.DisabledChecks)
            if (DtsChecks.Names.Contains(name)) o.Disable.Add(name);
        return o;
    }

    public void ApplySettings()
    {
        var s = AppSettings.Current;
        Code.HighlightingEnabled = s.SyntaxHighlighting;
        Code.EditorFontSize = s.EditorFontSize;
        Code.TabWidth = s.TabWidth;
        Code.AutoCompletion = s.AutoCompletion;
        SymbolsCheck.IsChecked = s.GenerateSymbols;
        ShowOutline(s.ShowOutline);
        if (s.LiveCheck) _ = LiveCheckAsync();
        else
        {
            LiveText.Text = "";
            if (DiagPanel.Visibility != Visibility.Visible) Code.SetDiagnostics([]);
        }
    }

    public void FocusEditor() => Dispatcher.BeginInvoke(new Action(() => Code.FocusEditor()));

    // ------------------------------------------------------------------ live check

    /// <summary>Compiles in the background after a pause in typing and marks the problems in the text.</summary>
    private async Task LiveCheckAsync()
    {
        int version = _textVersion;
        var text = Code.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            LiveText.Text = "";
            return;
        }
        var path = _filePath;
        var opts = CreateCompileOptions(path);
        opts.GenerateSymbols = SymbolsCheck.IsChecked == true;
        DtsCompileResult result;
        try
        {
            result = await Task.Run(() => DtsCompiler.Compile(text, path, opts));
        }
        catch (Exception)
        {
            return;
        }
        if (version != _textVersion || !AppSettings.Current.LiveCheck) return;
        _liveDiagnostics = IsFragment(path)
            // a .dtsi or header is not a device tree of its own: labels and nodes come from the board that
            // includes it, so only syntax errors mean something here
            ? result.Diagnostics.Where(d => d.Severity == DtsSeverity.Error && d.Code == null).ToList()
            : result.Diagnostics;
        result = new DtsCompileResult { Diagnostics = [.. _liveDiagnostics] };
        int errors = result.Diagnostics.Count(d => d.Severity == DtsSeverity.Error);
        int warnings = result.Diagnostics.Count(d => d.Severity == DtsSeverity.Warning);
        LiveText.Text = errors + warnings == 0 ? "✔ " + Loc.T("Dts.LiveOk") : $"✖ {errors}   ⚠ {warnings}";
        Code.SetDiagnostics(ToEditor(result.Diagnostics));
        // a list that is open follows the text
        if (DiagPanel.Visibility == Visibility.Visible && DiagList.Items.Count > 0 && DiagList.Items[0] is DiagnosticItem)
            FillDiagnosticList(result.Diagnostics, Loc.F("Dts.Errors", errors, warnings));
    }

    private IReadOnlyList<DtsDiagnostic> _liveDiagnostics = [];

    private static bool IsFragment(string? path) =>
        path != null && Path.GetExtension(path).ToLowerInvariant() is ".dtsi" or ".h";

    private void OnLiveTextClicked(object sender, MouseButtonEventArgs e)
    {
        var d = _liveDiagnostics;
        if (d.Count == 0) return;
        ShowDiagnostics(d, Loc.F("Dts.Errors", d.Count(x => x.Severity == DtsSeverity.Error), d.Count(x => x.Severity == DtsSeverity.Warning)));
    }

    private IEnumerable<EditorDiagnostic> ToEditor(IEnumerable<DtsDiagnostic> diags) =>
        diags.Where(d => d.Severity != DtsSeverity.Info && IsInCurrentDocument(d))
            .Select(d => new EditorDiagnostic(d.Line, d.Column, d.Severity, d.Code != null ? $"{d.Message} [{d.Code}]" : d.Message));

    // ------------------------------------------------------------------ navigation

    /// <summary>Opens the file of a definition (or of Alt+Left) and goes to the place.</summary>
    private async Task NavigateToFileAsync(DtsLocation location, bool isBack)
    {
        if (location.File == null) return;
        var from = (_filePath, Code.CaretOffset);
        if (!File.Exists(location.File))
        {
            MainWindow.Instance?.SetStatus(Loc.F("Msg.OpenFailed", location.File, "not found"));
            return;
        }
        if (!await OpenFileAsync(location.File, keepHistory: true)) return;
        if (!isBack) Code.PushBack(from._filePath, from.CaretOffset);
        Code.GoToOffset(location.Offset, location.Length);
    }

    private void OnGoToDefinition(object sender, RoutedEventArgs e) => Code.GoToDefinition();

    private void OnFindReferences(object sender, RoutedEventArgs e) => ShowReferences();

    /// <summary>Shift+F12: the definition and uses of the label under the caret, in the results list.</summary>
    private void ShowReferences()
    {
        var found = Code.FindReferences(out var label);
        if (found == null || label == null)
        {
            MainWindow.Instance?.SetStatus(Loc.T("Dts.NoLabelAtCaret"));
            return;
        }
        var text = Code.Text;
        DiagList.Items.Clear();
        var name = _filePath != null ? Path.GetFileName(_filePath) : Loc.T("Doc.Untitled");
        foreach (var (span, isDef) in found)
        {
            var (line, col) = DtsSourceModel.LineColumn(text, span.Start);
            int ls = text.LastIndexOf('\n', Math.Max(0, span.Start - 1)) + 1;
            int le = text.IndexOf('\n', span.Start);
            var lineText = text[ls..(le < 0 ? text.Length : le)].Trim();
            if (lineText.Length > 100) lineText = lineText[..99] + "…";
            DiagList.Items.Add(new LocationItem(null, span.Start, span.Length, $"{(isDef ? Loc.T("Dts.Definition") : Loc.T("Dts.Reference")),-10} {name}:{line}:{col}  {lineText}"));
        }
        DiagTitle.Text = Loc.F("Dts.ReferencesTitle", label, found.Count(f => !f.IsDefinition));
        DiagPanel.Visibility = Visibility.Visible;
    }

    private void OnCollapseAll(object sender, RoutedEventArgs e) => Code.FoldAll(true);

    private void OnExpandAll(object sender, RoutedEventArgs e) => Code.FoldAll(false);

    private void OnToggleComment(object sender, RoutedEventArgs e)
    {
        Code.ToggleComment();
        Code.FocusEditor();
    }

    // ------------------------------------------------------------------ outline

    private void ShowOutline(bool show)
    {
        OutlineToggle.IsChecked = show;
        OutlinePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OutlineSplitter.Visibility = OutlinePanel.Visibility;
        SplitterColumn.Width = new GridLength(show ? 6 : 0);
        OutlineColumn.Width = new GridLength(show ? AppSettings.Current.OutlineWidth : 0);
        OutlineColumn.MinWidth = show ? 120 : 0;
        if (show) RebuildOutline();
    }

    private void OnOutlineToggled(object sender, RoutedEventArgs e)
    {
        bool show = OutlinePanel.Visibility != Visibility.Visible;
        AppSettings.Current.ShowOutline = show;
        AppSettings.Save();
        ShowOutline(show);
    }

    private void OnOutlineResized(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (OutlineColumn.ActualWidth < 120) return;
        AppSettings.Current.OutlineWidth = OutlineColumn.ActualWidth;
        AppSettings.Save();
    }

    private void RebuildOutline()
    {
        if (OutlinePanel.Visibility != Visibility.Visible) return;
        // remember what is open
        foreach (var item in Flatten(_outline))
            if (item.IsExpanded) _expandedKeys.Add(item.Key);
            else _expandedKeys.Remove(item.Key);

        var model = Code.Model;
        var index = SafeIndex();
        var filter = OutlineFilter.Text.Trim();
        var labelBrush = TryFindResource("AccentTextFillColorPrimaryBrush") as Brush;
        var dim = TryFindResource("TextFillColorSecondaryBrush") as Brush;
        var items = new List<OutlineItem>();
        var keys = new Dictionary<string, int>();
        foreach (var top in model.TopNodes)
            if (Build(top, null, 0) is { } item) items.Add(item);
        if (OutlineTree.ItemsSource == _outline && SameShape(_outline, items))
        {
            // typing inside a node: keep the tree (and what is open or selected), take the new offsets
            UpdateNodes(_outline, items);
        }
        else
        {
            _outline = items;
            OutlineTree.ItemsSource = items;
        }
        SyncOutlineToCaret();

        OutlineItem? Build(DtsSourceNode node, OutlineItem? parent, int depth)
        {
            var key = (parent?.Key ?? "") + "/" + node.Name;
            keys[key] = keys.GetValueOrDefault(key) + 1;
            if (keys[key] > 1) key += "#" + keys[key];
            var path = index?.ResolvePath(node);
            var item = new OutlineItem
            {
                Node = node,
                Name = node.Name,
                LabelText = node.Labels.Count > 0 ? string.Join(" ", node.Labels.Select(l => l.Name + ":")) : "",
                ToolTip = node.IsOverride ? path ?? node.Name : path,
                LabelBrush = labelBrush,
                NameBrush = node.IsOverride ? labelBrush : null,
                Parent = parent,
                Key = key,
            };
            foreach (var c in node.Children)
                if (Build(c, item, depth + 1) is { } child) item.Children.Add(child);
            bool matches = filter.Length == 0
                           || node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                           || node.Labels.Any(l => l.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
            if (!matches && item.Children.Count == 0) return null;
            item.IsExpanded = filter.Length > 0 || (_expandedKeys.Contains(key) ? true : depth < 1 || _expandedKeys.Count == 0 && depth < 2);
            return item;
        }
    }

    private static bool SameShape(List<OutlineItem> a, List<OutlineItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            OutlineItem x = a[i], y = b[i];
            if (x.Key != y.Key || x.Name != y.Name || x.LabelText != y.LabelText || x.ToolTip != y.ToolTip
                || !ReferenceEquals(x.LabelBrush, y.LabelBrush) || !ReferenceEquals(x.NameBrush, y.NameBrush)
                || !SameShape(x.Children, y.Children))
                return false;
        }
        return true;
    }

    private static void UpdateNodes(List<OutlineItem> current, List<OutlineItem> parsed)
    {
        for (int i = 0; i < current.Count; i++)
        {
            current[i].Node = parsed[i].Node;
            UpdateNodes(current[i].Children, parsed[i].Children);
        }
    }

    private DtsSymbolIndex? SafeIndex()
    {
        try
        {
            return Code.Index;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IEnumerable<OutlineItem> Flatten(IEnumerable<OutlineItem> items)
    {
        foreach (var i in items)
        {
            yield return i;
            foreach (var c in Flatten(i.Children)) yield return c;
        }
    }

    /// <summary>The full path of the node under the caret, in the footer.</summary>
    private void UpdateNodePath(DtsSourceNode? node)
    {
        if (node == null)
        {
            NodePathText.Text = "";
            return;
        }
        string? path = null;
        try
        {
            path = Code.CurrentModel != null ? Code.Index.ResolvePath(node) : null;
        }
        catch (Exception)
        {
            // the path is a convenience
        }
        NodePathText.Text = path ?? node.SourcePath;
    }

    /// <summary>Selects the node the caret is in (without moving the caret).</summary>
    private void SyncOutlineToCaret()
    {
        if (OutlinePanel.Visibility != Visibility.Visible || _outline.Count == 0)
        {
            if (Code.CurrentModel is { } m) UpdateNodePath(m.EnclosingNode(Code.CaretOffset));
            return;
        }
        // only with a current parse: no parse on every caret move while typing
        if (Code.CurrentModel is not { } model) return;
        var node = model.EnclosingNode(Code.CaretOffset);
        UpdateNodePath(node);
        var item = node == null ? null : Flatten(_outline).FirstOrDefault(i => i.Node.Start == node.Start && i.Node.Name == node.Name);
        if (item == null || item.IsSelected) return;
        _syncingOutline = true;
        try
        {
            for (var p = item.Parent; p != null; p = p.Parent) p.IsExpanded = true;
            item.IsSelected = true;
        }
        finally
        {
            _syncingOutline = false;
        }
    }

    private void OnOutlineClicked(object sender, MouseButtonEventArgs e)
    {
        if (_syncingOutline || OutlineTree.SelectedItem is not OutlineItem item) return;
        if (e.OriginalSource is DependencyObject d && FindParent<System.Windows.Controls.Primitives.ToggleButton>(d) != null) return; // the expander
        Code.GoToOffset(item.Node.NameSpan.Start, item.Node.NameSpan.Length);
    }

    private void OnOutlineKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || OutlineTree.SelectedItem is not OutlineItem item) return;
        Code.GoToOffset(item.Node.NameSpan.Start, item.Node.NameSpan.Length);
        e.Handled = true;
    }

    private void OnOutlineFilterChanged(object sender, TextChangedEventArgs e) => RebuildOutline();

    private void OnOutlineFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            OutlineTree.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Flatten(_outline).FirstOrDefault(i => i.Children.Count == 0 || i.Name.Contains(OutlineFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase)) is { } first)
        {
            Code.GoToOffset(first.Node.NameSpan.Start, first.Node.NameSpan.Length);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OutlineFilter.Text = "";
            Code.FocusEditor();
            e.Handled = true;
        }
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var p = d; p != null; p = VisualTreeHelper.GetParent(p))
        {
            if (p is T t) return t;
            if (p is TreeViewItem) return null;
        }
        return null;
    }

    // ------------------------------------------------------------------ loading

    private bool _navigating;

    private void SetText(string text, string? path)
    {
        _suppressDirty = true;
        _filePath = path; // before the text: the editor parses it with its includes
        Code.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        _checkTimer.Stop(); // checked right below, not again after the pause
        _suppressDirty = false;
        _dirty = false;
        if (!_navigating) Code.ClearHistory();
        _liveDiagnostics = [];
        LiveText.Text = "";
        HideDiagnostics();
        Code.SetDiagnostics([]);
        UpdateFooter();
        if (AppSettings.Current.LiveCheck) _ = LiveCheckAsync();
    }

    /// <summary>Opens a text source (.dts/.dtsi/.its) or decompiles a binary (.dtb/.dtbo).</summary>
    public async void OpenFile(string path) => await OpenFileAsync(path);

    /// <summary>Opens a file in the editor; false if the user kept the current document or it failed.</summary>
    public async Task<bool> OpenFileAsync(string path, bool keepHistory = false)
    {
        if (!await ConfirmDiscardAsync()) return false;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (FitImage.LooksLikeFit(bytes))
            {
                // FIT images carry large binaries: edit them in the FIT editor instead
                MainWindow.Instance?.OpenPath(path);
                return false;
            }
            Detach();
            if (FdtBlob.HasMagic(bytes))
            {
                var text = DtsDecompiler.Decompile(bytes, new DtsDecompileOptions { HeaderComments = [Loc.F("Dts.DecompiledFrom", Path.GetFileName(path))] });
                SetText(text, null);
                _suggestedName = Path.ChangeExtension(path, ".dts");
                MainWindow.Instance?.SetStatus(Loc.F("Status.Decompiled", path));
            }
            else
            {
                _navigating = keepHistory;
                try
                {
                    SetText(DtsPreprocessor.StripBom(Encoding.UTF8.GetString(bytes)), path);
                }
                finally
                {
                    _navigating = false;
                }
                MainWindow.Instance?.SetStatus(Loc.F("Status.Opened", path));
            }
            AppSettings.Current.AddRecent(path);
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(path), ex.Message));
            return false;
        }
    }

    private string? _suggestedName;

    /// <summary>Shows arbitrary text (e.g. a decompiled tree) as a new unsaved document.</summary>
    public async void OpenText(string text, string? suggestedPath)
    {
        if (!await ConfirmDiscardAsync()) return;
        Detach();
        SetText(text, null);
        _suggestedName = suggestedPath;
        _dirty = true;
        UpdateFooter();
    }

    /// <summary>Decompiles a flat_dt image of a FIT for editing; "Apply" writes it back.</summary>
    public async void OpenEmbedded(FitImage fit, FdtNode image)
    {
        if (!await ConfirmDiscardAsync()) return;
        try
        {
            var payload = await Task.Run(() => FitImage.GetPayload(image));
            var text = DtsDecompiler.Decompile(payload, new DtsDecompileOptions
            {
                HeaderComments = [Loc.F("Dts.EmbeddedHeader", image.Name)],
            });
            SetText(text, null);
            _embeddedFit = fit;
            _embeddedNode = image;
            _suggestedName = ItsExporter.Sanitize(image.Name) + ".dts";
            UpdateEmbeddedBanner();
            MainWindow.Instance?.SetStatus(Loc.F("Status.EditingEmbedded", image.Name));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.DecompileFailed", ex.Message));
        }
    }

    private void UpdateEmbeddedBanner()
    {
        bool on = _embeddedNode != null;
        EmbeddedBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            var comp = _embeddedNode!.GetString("compression") ?? "none";
            EmbeddedText.Text = Loc.F("Dts.EmbeddedBanner", _embeddedNode.Name, comp);
        }
    }

    private void Detach()
    {
        _embeddedFit = null;
        _embeddedNode = null;
        UpdateEmbeddedBanner();
    }

    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty || string.IsNullOrEmpty(Code.Text)) return true;
        var name = _filePath != null ? Path.GetFileName(_filePath) : _embeddedNode != null ? _embeddedNode.Name : Loc.T("Doc.Untitled");
        var answer = await Dialogs.AskSaveChangesAsync(name);
        if (answer == null) return false;
        if (answer == false) return true;
        if (_embeddedNode != null && _filePath == null) return await ApplyEmbeddedAsync();
        return await SaveAsync(false);
    }

    // ------------------------------------------------------------------ footer

    private void UpdateFooter()
    {
        string name = _filePath ?? (_embeddedNode != null ? $"[{_embeddedNode.Name}]" : Loc.T("Doc.Untitled"));
        FileText.Text = (_dirty ? "• " : "") + name;
        UpdateCaret();
    }

    private void UpdateCaret()
    {
        var (line, col) = Code.CaretPosition;
        CaretText.Text = Loc.F("Dts.Caret", line, col, Code.LineCount);
    }

    // ------------------------------------------------------------------ diagnostics

    private void ShowDiagnostics(IReadOnlyList<DtsDiagnostic> diags, string summary)
    {
        FillDiagnosticList(diags, summary);
        DiagPanel.Visibility = Visibility.Visible;
        Code.SetDiagnostics(ToEditor(diags));
    }

    private void FillDiagnosticList(IReadOnlyList<DtsDiagnostic> diags, string summary)
    {
        var selected = DiagList.SelectedIndex;
        DiagList.Items.Clear();
        foreach (var d in diags) DiagList.Items.Add(new DiagnosticItem(d));
        if (selected >= 0 && selected < DiagList.Items.Count) DiagList.SelectedIndex = selected;
        DiagTitle.Text = summary;
    }

    /// <summary>True if the diagnostic points into the text shown in the editor (not into an included file).</summary>
    private bool IsInCurrentDocument(DtsDiagnostic d)
    {
        // an untitled document is compiled without a file name, so its own diagnostics carry none
        if (d.File == null) return true;
        return _filePath != null && SamePath(d.File, _filePath);
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Hides the list; the marks in the text stay while the live check is on.</summary>
    private void HideDiagnostics()
    {
        DiagPanel.Visibility = Visibility.Collapsed;
        DiagList.Items.Clear();
        if (!AppSettings.Current.LiveCheck) Code.SetDiagnostics([]);
    }

    private void OnCloseDiagnostics(object sender, RoutedEventArgs e) => HideDiagnostics();

    private void OnDiagnosticKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OnDiagnosticActivated(sender, null);
        e.Handled = true;
    }

    private void OnDiagnosticActivated(object sender, MouseButtonEventArgs? e)
    {
        if (DiagList.SelectedItem is LocationItem loc)
        {
            Code.GoToOffset(loc.Offset, loc.Length);
            return;
        }
        if (DiagList.SelectedItem is not DiagnosticItem item) return;
        var d = item.Diagnostic;
        if (!IsInCurrentDocument(d))
        {
            MainWindow.Instance?.SetStatus(Loc.F("Status.InOtherFile", d.File, d.Line));
            return;
        }
        Code.GoToLine(d.Line, d.Column);
    }

    /// <summary>Shows ITS build errors coming from the main window.</summary>
    public async Task ShowBuildErrorsAsync(string path, string text, IReadOnlyList<DtsDiagnostic> diags)
    {
        if (_filePath == null || !SamePath(_filePath, path))
        {
            // the editor holds another document: don't throw away its unsaved changes
            if (!await ConfirmDiscardAsync()) return;
            Detach();
            SetText(text, path);
        }
        ShowDiagnostics(diags, Loc.F("Dts.Errors", diags.Count(d => d.Severity == DtsSeverity.Error), diags.Count(d => d.Severity == DtsSeverity.Warning)));
    }

    // ------------------------------------------------------------------ compile

    private DtsCompileResult? Compile()
    {
        var opts = CreateCompileOptions(_filePath);
        opts.GenerateSymbols = SymbolsCheck.IsChecked == true;
        var result = DtsCompiler.Compile(Code.Text, _filePath, opts);
        int errors = result.Diagnostics.Count(d => d.Severity == DtsSeverity.Error);
        int warnings = result.Diagnostics.Count(d => d.Severity == DtsSeverity.Warning);
        if (result.Diagnostics.Count > 0)
            ShowDiagnostics(result.Diagnostics, Loc.F("Dts.Errors", errors, warnings));
        else
            HideDiagnostics();
        return result;
    }

    private void OnCompile(object sender, RoutedEventArgs e)
    {
        var r = Compile();
        if (r == null) return;
        if (r.Success)
        {
            var size = r.ToDtb().Length;
            var nodes = r.Tree!.Root.DescendantsAndSelf().Count();
            MainWindow.Instance?.SetStatus(Loc.F("Status.CompileOk", size.ToString("N0"), nodes));
            if (r.Diagnostics.Count == 0)
            {
                DiagList.Items.Clear();
                DiagTitle.Text = Loc.F("Status.CompileOk", size.ToString("N0"), nodes);
                DiagPanel.Visibility = Visibility.Visible;
            }
        }
        else
        {
            MainWindow.Instance?.SetStatus(Loc.T("Status.CompileFailed"));
            if (DiagList.Items.Count > 0)
            {
                DiagList.SelectedIndex = 0;
                if (DiagList.Items[0] is DiagnosticItem first) Code.GoToLine(first.Diagnostic.Line, first.Diagnostic.Column);
            }
        }
    }

    private async void OnCompileToDtb(object sender, RoutedEventArgs e)
    {
        var r = Compile();
        if (r == null || !r.Success)
        {
            MainWindow.Instance?.SetStatus(Loc.T("Status.CompileFailed"));
            return;
        }
        var baseName = _filePath ?? _suggestedName ?? "devicetree.dts";
        var path = Dialogs.SaveFile("Dlg.SaveDtb", Path.ChangeExtension(baseName, r.IsPlugin ? ".dtbo" : ".dtb"), Dialogs.DtbFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var dtb = r.ToDtb();
            File.WriteAllBytes(path, dtb);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Saved", path, dtb.Length.ToString("N0")));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnBuildItb(object sender, RoutedEventArgs e)
    {
        if (_filePath == null)
        {
            await Dialogs.InfoAsync(Loc.T("Msg.SaveItsFirst"));
            if (!await SaveAsync(true)) return;
        }
        if (MainWindow.Instance != null) await MainWindow.Instance.BuildItsAsync(Code.Text, _filePath!);
    }

    private void OnDecompile(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.OpenDtb", Dialogs.DtbFilter, Dialogs.FitFilter, Dialogs.AllFilter);
        if (path != null) OpenFile(path);
    }

    private void OnApplyEmbedded(object sender, RoutedEventArgs e) => _ = ApplyEmbeddedAsync();

    private async Task<bool> ApplyEmbeddedAsync()
    {
        if (_embeddedFit == null || _embeddedNode == null) return false;
        var r = Compile();
        if (r == null || !r.Success)
        {
            MainWindow.Instance?.SetStatus(Loc.T("Status.CompileFailed"));
            await Dialogs.ErrorAsync(Loc.T("Msg.FixErrorsFirst"));
            return false;
        }
        try
        {
            var comp = _embeddedNode.GetString("compression") ?? "none";
            // DTS has no syntax for the header's boot_cpuid_phys: keep the value of the blob being replaced
            // instead of the compiler's guess (kernel DTBs are built with "dtc -b 0")
            if (TryGetBootCpuId(_embeddedNode) is { } bootCpu) r.Tree!.BootCpuId = bootCpu;
            var dtb = r.ToDtb();
            var data = await Task.Run(() => Compression.Compress(comp, dtb));
            _embeddedFit.SetData(_embeddedNode, data);
            _dirty = false;
            UpdateFooter();
            DocumentState.Current.MarkModified(this);
            MainWindow.Instance?.SetStatus(Loc.F("Status.EmbeddedApplied", _embeddedNode.Name, data.Length.ToString("N0")));
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
            return false;
        }
    }

    private static uint? TryGetBootCpuId(FdtNode image)
    {
        try
        {
            var payload = FitImage.GetPayload(image);
            return FdtBlob.HasMagic(payload) ? BigEndian.ReadU32(payload, 28) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private void OnDetach(object sender, RoutedEventArgs e)
    {
        Detach();
        _dirty = true;
        UpdateFooter();
    }

    private void OnSymbolsToggled(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.GenerateSymbols = SymbolsCheck.IsChecked == true;
        AppSettings.Save();
    }

    // ------------------------------------------------------------------ file commands

    private async void OnNew(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        Detach();
        SetText("/dts-v1/;\n\n/ {\n\tcompatible = \"vendor,board\";\n\t#address-cells = <1>;\n\t#size-cells = <1>;\n\n};\n", null);
        _suggestedName = null;
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.OpenDts", Dialogs.DtsFilter, Dialogs.ItsFilter, Dialogs.DtbFilter, Dialogs.AllFilter);
        if (path != null) OpenFile(path);
    }

    private async void OnSave(object sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void OnSaveAs(object sender, RoutedEventArgs e) => await SaveAsync(true);

    private async Task<bool> SaveAsync(bool saveAs)
    {
        var path = _filePath;
        if (saveAs || path == null)
        {
            path = Dialogs.SaveFile("Dlg.SaveDts", _filePath ?? _suggestedName ?? "devicetree.dts", Dialogs.DtsFilter, Dialogs.ItsFilter, Dialogs.AllFilter);
            if (path == null) return false;
        }
        try
        {
            File.WriteAllText(path, Code.Text.Replace("\r\n", "\n"), new UTF8Encoding(false));
            _filePath = path;
            _dirty = false;
            UpdateFooter();
            AppSettings.Current.AddRecent(path);
            MainWindow.Instance?.SetStatus(Loc.F("Status.SavedText", path));
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.SaveFailed", ex.Message));
            return false;
        }
    }

    // ------------------------------------------------------------------ find / goto / font

    private void OnShowFind(object sender, RoutedEventArgs e)
    {
        FindBar.Visibility = Visibility.Visible;
        if (Code.SelectedText.Length > 0 && !Code.SelectedText.Contains('\n')) FindBox.Text = Code.SelectedText;
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void OnCloseFind(object sender, RoutedEventArgs e)
    {
        FindBar.Visibility = Visibility.Collapsed;
        Code.FocusEditor();
    }

    private void DoFind(bool backwards)
    {
        if (!Code.Find(FindBox.Text, MatchCaseCheck.IsChecked == true, backwards))
            MainWindow.Instance?.SetStatus(Loc.F("Status.NotFound", FindBox.Text));
    }

    private void OnFindNext(object sender, RoutedEventArgs e) => DoFind(false);

    private void OnFindPrev(object sender, RoutedEventArgs e) => DoFind(true);

    private void OnFindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DoFind(Keyboard.Modifiers == ModifierKeys.Shift);
            FindBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            OnCloseFind(sender, e);
            e.Handled = true;
        }
    }

    private void OnReplace(object sender, RoutedEventArgs e)
    {
        if (!Code.ReplaceNext(FindBox.Text, ReplaceBox.Text, MatchCaseCheck.IsChecked == true))
            MainWindow.Instance?.SetStatus(Loc.F("Status.NotFound", FindBox.Text));
    }

    private void OnReplaceAll(object sender, RoutedEventArgs e)
    {
        int n = Code.ReplaceAll(FindBox.Text, ReplaceBox.Text, MatchCaseCheck.IsChecked == true);
        MainWindow.Instance?.SetStatus(Loc.F("Status.ReplacedCount", n));
    }

    private void OnGoToLine(object sender, RoutedEventArgs e)
    {
        var (line, _) = Code.CaretPosition;
        var answer = InputDialog.Ask(Window.GetWindow(this), Loc.T("Dts.GoToLineTip"), Loc.F("Dts.GoToLinePrompt", Code.LineCount), line.ToString());
        if (answer != null && int.TryParse(answer.Trim(), out var target)) Code.GoToLine(target);
    }

    private void ChangeFont(double delta)
    {
        Code.EditorFontSize += delta;
        AppSettings.Current.EditorFontSize = Code.EditorFontSize;
        AppSettings.Save();
    }

    private void OnFontSmaller(object sender, RoutedEventArgs e) => ChangeFont(-1);

    private void OnFontLarger(object sender, RoutedEventArgs e) => ChangeFont(1);

    /// <summary>Keyboard shortcuts while the editor page is visible. Returns true if handled.</summary>
    public bool HandleShortcut(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.F5)
        {
            OnCompile(this, e);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.S)
        {
            _ = SaveAsync(false);
            e.Handled = true;
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            _ = SaveAsync(true);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && (e.Key == Key.F || e.Key == Key.H))
        {
            OnShowFind(this, e);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.G)
        {
            OnGoToLine(this, e);
            e.Handled = true;
        }
        else if (e.Key == Key.F3)
        {
            DoFind(mods == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.O)
        {
            OnOpen(this, e);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Shift && e.Key == Key.F12)
        {
            ShowReferences();
            e.Handled = true;
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.O)
        {
            if (OutlinePanel.Visibility != Visibility.Visible) OnOutlineToggled(this, e);
            OutlineFilter.Focus();
            OutlineFilter.SelectAll();
            e.Handled = true;
        }
        return e.Handled;
    }
}
