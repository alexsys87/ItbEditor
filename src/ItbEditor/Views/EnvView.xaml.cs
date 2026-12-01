using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ItbEditor.Core.UBootEnv;
using ItbEditor.Core.Util;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Editor for U-Boot environments (uboot.env, fw_env, mkenvimage images, flash dumps).</summary>
public partial class EnvView : UserControl
{
    private UBootEnvironment? _env;
    private readonly ObservableCollection<UBootEnvVariable> _rows = [];
    private readonly ICollectionView _view;
    private string? _path;
    private bool _dirty;
    private bool _loading;
    private bool _textStale; // the text box differs from the rows

    public EnvView()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is UBootEnvVariable v && Matches(v);
        VarGrid.ItemsSource = _view;
        Loc.LanguageChanged += (_, _) => RefreshInfo();
        ShowState();
    }

    public bool IsDirty => _dirty;

    internal string? FilePath => _path;

    internal UBootEnvironment? Environment => _env;

    internal IReadOnlyList<UBootEnvVariable> Rows => _rows;

    private bool Matches(UBootEnvVariable v)
    {
        var f = FilterBox.Text.Trim();
        return f.Length == 0 || v.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || v.Value.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    private void ShowState()
    {
        bool has = _env != null;
        EmptyState.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        EditorRoot.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = SaveAsButton.IsEnabled = ImportButton.IsEnabled = ExportButton.IsEnabled = SortButton.IsEnabled = has;
    }

    // ------------------------------------------------------------------ loading

    public async void LoadFile(string path) => await LoadFileAsync(path);

    internal async Task<bool> LoadFileAsync(string path)
    {
        try
        {
            var env = UBootEnvironment.Load(File.ReadAllBytes(path));
            Show(env, path);
            AppSettings.Current.AddRecent(path);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Opened", path));
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(path), ex.Message));
            return false;
        }
    }

    private void Show(UBootEnvironment env, string? path)
    {
        _env = env;
        _path = path;
        _loaded = (env.Size, env.Redundant, env.BigEndian);
        _loading = true;
        _rows.Clear();
        foreach (var v in env.Variables) _rows.Add(new UBootEnvVariable(v.Name, v.Value));
        SizeBox.Text = $"0x{env.Size:x}";
        PadCombo.SelectedIndex = env.PadByte == 0xFF ? 1 : 0;
        RedundantCheck.IsChecked = env.Redundant;
        BigEndianCheck.IsChecked = env.BigEndian;
        BothCopiesCheck.IsChecked = false;
        BothCopiesCheck.IsEnabled = env.Copies.Count == 2;
        TableMode.IsChecked = true;
        _loading = false;
        _dirty = false;
        _textStale = false;
        ShowState();
        RefreshInfo();
    }

    // ------------------------------------------------------------------ state from the UI

    /// <summary>Copies the rows (or the text) and the layout fields into the environment.</summary>
    private UBootEnvironment Apply()
    {
        var env = _env ?? throw new InvalidOperationException();
        if (TextMode.IsChecked == true) RowsFromText();
        if (!Hex.TryParseNumber(SizeBox.Text, out var size) || size < UBootEnvironment.MinSize || size > 64 * 1024 * 1024)
            throw new FormatException(Loc.F("Msg.BadNumber", Loc.T("Env.Size"), SizeBox.Text));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _rows)
        {
            UBootEnvironment.CheckName(r.Name);
            if (!names.Add(r.Name)) throw new FormatException(Loc.F("Env.Duplicate", r.Name));
        }
        env.Size = (int)size;
        env.Redundant = RedundantCheck.IsChecked == true;
        env.BigEndian = BigEndianCheck.IsChecked == true;
        env.PadByte = PadCombo.SelectedIndex == 1 ? (byte)0xFF : (byte)0;
        env.Variables.Clear();
        env.Variables.AddRange(_rows.Select(r => new UBootEnvVariable(r.Name, r.Value)));
        return env;
    }

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        RefreshInfo();
    }

    private void RefreshInfo()
    {
        if (_env == null) return;
        var enc = _env.TextEncoding;
        int used = _rows.Sum(v => enc.GetByteCount(v.Name) + enc.GetByteCount(v.Value) + 2) + 1;
        int dataSize = (Hex.TryParseNumber(SizeBox.Text, out var s) ? (int)Math.Min(s, int.MaxValue) : _env.Size) - (RedundantCheck.IsChecked == true ? 5 : 4);
        UsageBar.Value = dataSize > 0 ? Math.Min(1, (double)used / dataSize) : 1;
        UsageText.Text = Loc.F("Env.UsageText", _rows.Count, used.ToString("N0"), Math.Max(0, dataSize).ToString("N0"), Math.Max(0, dataSize - used).ToString("N0"));
        if (used > dataSize) UsageText.Foreground = System.Windows.Media.Brushes.OrangeRed;
        else UsageText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush"); // follows the theme

        var sb = new StringBuilder();
        sb.AppendLine(_path != null ? Loc.T("UImg.File") + " " + _path : Loc.T("Env.NewEnv"));
        if (_env.Copies.Count > 0) sb.Append(_env.Describe().Replace("\r", ""));
        if (_dirty) sb.AppendLine(Loc.T("UImg.Modified"));
        InfoText.Text = sb.ToString().TrimEnd();

        bool keeps = _env.Container != null && LayoutUnchanged();
        LayoutNote.Text = _env.Container == null ? Loc.T("Env.NoteNew")
            : !keeps ? Loc.T("Env.NoteChanged")
            : _env.Copies.Count == 2 ? Loc.F("Env.NoteTwoCopies", _env.ActiveCopy + 1, 2 - _env.ActiveCopy)
            : Loc.T("Env.NoteInPlace");
        BothCopiesCheck.IsEnabled = keeps && _env.Copies.Count == 2;
    }

    private bool LayoutUnchanged() =>
        Hex.TryParseNumber(SizeBox.Text, out var size) && size == (ulong)_loaded.Size
        && RedundantCheck.IsChecked == _loaded.Redundant && BigEndianCheck.IsChecked == _loaded.BigEndian;

    private (int Size, bool Redundant, bool BigEndian) _loaded;

    // ------------------------------------------------------------------ table and text

    private void OnCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;
        Dispatcher.BeginInvoke(MarkDirty);
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !IsEditing())
        {
            OnDelete(sender, e);
            e.Handled = true;
        }
    }

    private bool IsEditing() => Keyboard.FocusedElement is TextBox tb && FindParent<DataGrid>(tb) == VarGrid;

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (var p = System.Windows.Media.VisualTreeHelper.GetParent(d); p != null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
            if (p is T t) return t;
        return null;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (_env == null) return;
        if (TextMode.IsChecked == true) TableMode.IsChecked = true;
        int n = 1;
        while (_rows.Any(r => r.Name == $"new_var{n}")) n++;
        var row = new UBootEnvVariable($"new_var{n}", "");
        FilterBox.Text = "";
        _rows.Add(row);
        MarkDirty();
        VarGrid.SelectedItem = row;
        VarGrid.ScrollIntoView(row);
        VarGrid.CurrentCell = new DataGridCellInfo(row, VarGrid.Columns[0]);
        VarGrid.Focus();
        VarGrid.BeginEdit();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_env == null || TextMode.IsChecked == true) return;
        var selected = VarGrid.SelectedItems.OfType<UBootEnvVariable>().ToList();
        if (selected.Count == 0) return;
        foreach (var r in selected) _rows.Remove(r);
        MarkDirty();
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => _view.Refresh();

    private bool _switching;

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (TextEditor == null || _switching || _env == null && !IsLoaded) return;
        bool text = TextMode.IsChecked == true;
        if (text)
        {
            VarGrid.CommitEdit(DataGridEditingUnit.Row, true);
            _loading = true;
            TextEditor.Text = UBootEnvironment.Create(_rows, 0x100).ToText();
            _loading = false;
            _textStale = false;
        }
        else if (_textStale)
        {
            try
            {
                RowsFromText();
            }
            catch (FormatException ex)
            {
                // stay in the text (as typed) until it reads
                _switching = true;
                TextMode.IsChecked = true;
                _switching = false;
                Dispatcher.BeginInvoke(async () => await Dialogs.ErrorAsync(ex.Message));
                return;
            }
        }
        VarGrid.Visibility = text ? Visibility.Collapsed : Visibility.Visible;
        TextEditor.Visibility = TextHint.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        FilterBox.IsEnabled = AddButton.IsEnabled = DeleteButton.IsEnabled = !text;
        if (text) TextEditor.Focus();
    }

    private void RowsFromText()
    {
        if (!_textStale) return;
        var vars = UBootEnvironment.ParseText(TextEditor.Text);
        _rows.Clear();
        foreach (var v in vars) _rows.Add(v);
        _textStale = false;
        RefreshInfo();
    }

    private void OnTextEdited(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _textStale = true;
        _dirty = true;
    }

    private void OnLayoutChanged(object sender, TextChangedEventArgs e) => MarkDirty();

    private void OnLayoutSelection(object sender, SelectionChangedEventArgs e) => MarkDirty();

    private void OnLayoutToggled(object sender, RoutedEventArgs e) => MarkDirty();

    // ------------------------------------------------------------------ commands

    private async void OnNew(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        var env = UBootEnvironment.Create([], 0x4000, padByte: 0);
        Show(env, null);
        _dirty = true;
        RefreshInfo();
    }

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        var path = Dialogs.OpenFile("Dlg.OpenEnv", Dialogs.EnvFilter, Dialogs.AllFilter);
        if (path != null) await LoadFileAsync(path);
    }

    /// <summary>Asks to save unsaved changes. Returns false if the user cancelled.</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty || _env == null) return true;
        var answer = await Dialogs.AskSaveChangesAsync(_path != null ? Path.GetFileName(_path) : "uboot.env");
        if (answer == null) return false;
        if (answer == false) return true;
        return await SaveAsync(false);
    }

    internal async Task<bool> SaveAsync(bool saveAs, string? target = null)
    {
        if (_env == null) return false;
        var path = target ?? _path;
        if (target == null && (saveAs || path == null))
        {
            path = Dialogs.SaveFile("Dlg.SaveEnv", _path ?? "uboot.env", Dialogs.EnvFilter, Dialogs.AllFilter);
            if (path == null) return false;
        }
        try
        {
            VarGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var env = _env;
            // what the environment was, for a save that fails (too small, a bad name)
            var before = (env.Size, env.Redundant, env.BigEndian, env.PadByte, Variables: env.Variables.ToList());
            byte[] bytes;
            try
            {
                Apply();
                bytes = env.Save(BothCopiesCheck.IsChecked == true && BothCopiesCheck.IsEnabled);
            }
            catch
            {
                (env.Size, env.Redundant, env.BigEndian, env.PadByte) = (before.Size, before.Redundant, before.BigEndian, before.PadByte);
                env.Variables.Clear();
                env.Variables.AddRange(before.Variables);
                throw;
            }
            File.WriteAllBytes(path!, bytes);
            var saved = UBootEnvironment.Reload(bytes, env);
            Show(saved, path);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Saved", path!, bytes.Length.ToString("N0")));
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

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        if (_env == null) return;
        var path = Dialogs.OpenFile("Dlg.ImportEnv", Dialogs.TextFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            ImportText(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    /// <summary>Sets the variables of a text (name=value lines): changed ones take the new value, new ones are added.</summary>
    internal void ImportText(string text)
    {
        if (TextMode.IsChecked == true) TableMode.IsChecked = true;
        var vars = UBootEnvironment.ParseText(text);
        foreach (var v in vars)
        {
            var row = _rows.FirstOrDefault(r => r.Name == v.Name);
            if (row != null)
            {
                int i = _rows.IndexOf(row);
                _rows[i] = new UBootEnvVariable(v.Name, v.Value);
            }
            else _rows.Add(v);
        }
        MarkDirty();
        MainWindow.Instance?.SetStatus(Loc.F("Env.Imported", vars.Count));
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_env == null) return;
        var path = Dialogs.SaveFile("Dlg.ExportEnv", (_path != null ? Path.GetFileNameWithoutExtension(_path) : "uboot-env") + ".txt", Dialogs.TextFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            VarGrid.CommitEdit(DataGridEditingUnit.Row, true);
            if (TextMode.IsChecked == true) RowsFromText();
            File.WriteAllText(path, UBootEnvironment.Create(_rows, 0x100).ToText(), new UTF8Encoding(false));
            MainWindow.Instance?.SetStatus(Loc.F("Status.Exported", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        if (_env == null) return;
        if (TextMode.IsChecked == true) TableMode.IsChecked = true;
        VarGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var tmp = UBootEnvironment.Create(_rows.ToList(), 0x100);
        tmp.TextEncoding = _env.TextEncoding;
        tmp.Sort();
        _rows.Clear();
        foreach (var v in tmp.Variables) _rows.Add(v);
        MarkDirty();
    }
}
