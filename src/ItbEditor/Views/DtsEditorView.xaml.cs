using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

/// <summary>DTS / DTSI / ITS source editor with compiler, decompiler and embedded-DTB editing.</summary>
public partial class DtsEditorView : UserControl
{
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
        Code.CaretMoved += (_, _) => UpdateCaret();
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
        Code.HighlightingEnabled = AppSettings.Current.SyntaxHighlighting;
        Code.EditorFontSize = AppSettings.Current.EditorFontSize;
        SymbolsCheck.IsChecked = AppSettings.Current.GenerateSymbols;
    }

    public void FocusEditor() => Dispatcher.BeginInvoke(new Action(() => Code.Editor.Focus()));

    // ------------------------------------------------------------------ loading

    private void SetText(string text, string? path)
    {
        _suppressDirty = true;
        Code.Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        _suppressDirty = false;
        _filePath = path;
        _dirty = false;
        HideDiagnostics();
        UpdateFooter();
    }

    /// <summary>Opens a text source (.dts/.dtsi/.its) or decompiles a binary (.dtb/.dtbo).</summary>
    public async void OpenFile(string path)
    {
        if (!await ConfirmDiscardAsync()) return;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (FitImage.LooksLikeFit(bytes))
            {
                // FIT images carry large binaries: edit them in the FIT editor instead
                MainWindow.Instance?.OpenPath(path);
                return;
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
                SetText(DtsPreprocessor.StripBom(Encoding.UTF8.GetString(bytes)), path);
                MainWindow.Instance?.SetStatus(Loc.F("Status.Opened", path));
            }
            AppSettings.Current.AddRecent(path);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(path), ex.Message));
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
        CaretText.Text = Loc.F("Dts.Caret", line, col, Code.Editor.LineCount);
    }

    // ------------------------------------------------------------------ diagnostics

    private void ShowDiagnostics(IReadOnlyList<DtsDiagnostic> diags, string summary)
    {
        DiagList.Items.Clear();
        foreach (var d in diags) DiagList.Items.Add(new DiagnosticItem(d));
        DiagTitle.Text = summary;
        DiagPanel.Visibility = Visibility.Visible;
        Code.MarkLines(
            diags.Where(d => d.Severity == DtsSeverity.Error && IsInCurrentDocument(d)).Select(d => d.Line),
            diags.Where(d => d.Severity == DtsSeverity.Warning && IsInCurrentDocument(d)).Select(d => d.Line));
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

    private void HideDiagnostics()
    {
        DiagPanel.Visibility = Visibility.Collapsed;
        DiagList.Items.Clear();
        Code.MarkErrorLines([]);
    }

    private void OnCloseDiagnostics(object sender, RoutedEventArgs e) => HideDiagnostics();

    private void OnDiagnosticActivated(object sender, MouseButtonEventArgs e)
    {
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
        if (Code.Editor.SelectionLength > 0 && !Code.Editor.SelectedText.Contains('\n')) FindBox.Text = Code.Editor.SelectedText;
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void OnCloseFind(object sender, RoutedEventArgs e)
    {
        FindBar.Visibility = Visibility.Collapsed;
        Code.Editor.Focus();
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
        var answer = InputDialog.Ask(Window.GetWindow(this), Loc.T("Dts.GoToLineTip"), Loc.F("Dts.GoToLinePrompt", Code.Editor.LineCount), line.ToString());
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
        return e.Handled;
    }
}
