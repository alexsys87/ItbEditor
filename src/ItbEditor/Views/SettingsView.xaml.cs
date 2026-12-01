using System.Windows;
using System.Windows.Controls;
using ItbEditor.Core.Dts;
using ItbEditor.Services;

namespace ItbEditor.Views;

public partial class SettingsView : UserControl
{
    private bool _loading;

    public SettingsView()
    {
        InitializeComponent();
        foreach (var (code, name) in Loc.Languages)
            LanguageCombo.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        Load();
        Loc.LanguageChanged += (_, _) =>
        {
            UpdateAbout();
            RefreshUpdates();
        };
        UpdateService.Instance.Changed += (_, _) => RefreshUpdates();
        RefreshUpdates();
    }

    private static AppSettings S => AppSettings.Current;

    private void Load()
    {
        _loading = true;
        LightRadio.IsChecked = S.Theme == "Light";
        DarkRadio.IsChecked = S.Theme != "Light";
        LanguageCombo.SelectedItem = LanguageCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == S.Language)
                                     ?? LanguageCombo.Items[0];
        HighlightSwitch.IsChecked = S.SyntaxHighlighting;
        LiveCheckSwitch.IsChecked = S.LiveCheck;
        AutoCompleteSwitch.IsChecked = S.AutoCompletion;
        TabWidthCombo.SelectedItem = TabWidthCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == S.TabWidth.ToString()) ?? TabWidthCombo.Items[2];
        FontSlider.Value = S.EditorFontSize;
        FontSizeText.Text = S.EditorFontSize.ToString("0");
        IncludePathsBox.Text = string.Join(Environment.NewLine, S.IncludePaths);
        SymbolsCheck.IsChecked = S.GenerateSymbols;
        ChecksCheck.IsChecked = S.RunDtsChecks;
        DisabledChecksBox.Text = string.Join(" ", S.DisabledChecks);
        TimestampCheck.IsChecked = S.UpdateTimestampOnSave;
        HashesCheck.IsChecked = S.UpdateHashesOnSave;
        StripCheck.IsChecked = S.ExportStripGenerated;
        DataDirBox.Text = S.ExportDataDirectory;
        AutoUpdateSwitch.IsChecked = S.CheckForUpdates;
        PrereleaseSwitch.IsChecked = S.IncludePrereleaseUpdates;
        _loading = false;
        UpdateAbout();
    }

    private void UpdateAbout()
    {
        var version = typeof(SettingsView).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        AboutText.Text = Loc.F("Set.AboutText", version, Environment.Version);
    }

    private void OnThemeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.Theme = LightRadio.IsChecked == true ? "Light" : "Dark";
        AppSettings.Save();
        ThemeService.Apply(S.Theme);
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not ComboBoxItem item) return;
        S.Language = (string)item.Tag;
        AppSettings.Save();
        Loc.SetLanguage(S.Language);
    }

    private void OnEditorOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.SyntaxHighlighting = HighlightSwitch.IsChecked == true;
        S.LiveCheck = LiveCheckSwitch.IsChecked == true;
        S.AutoCompletion = AutoCompleteSwitch.IsChecked == true;
        AppSettings.Save();
        MainWindow.Instance?.DtsPage.ApplySettings();
    }

    private void OnTabWidthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TabWidthCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        S.TabWidth = int.Parse(tag);
        AppSettings.Save();
        MainWindow.Instance?.DtsPage.ApplySettings();
    }

    private void OnFontSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FontSizeText == null) return;
        FontSizeText.Text = FontSlider.Value.ToString("0");
        if (_loading) return;
        S.EditorFontSize = FontSlider.Value;
        AppSettings.Save();
        MainWindow.Instance?.DtsPage.ApplySettings();
    }

    private void OnIncludePathsChanged(object sender, RoutedEventArgs e)
    {
        S.IncludePaths = IncludePathsBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        AppSettings.Save();
    }

    private void OnAddIncludePath(object sender, RoutedEventArgs e)
    {
        var folder = Dialogs.PickFolder("Dlg.IncludeFolder");
        if (folder == null) return;
        IncludePathsBox.Text = (IncludePathsBox.Text.TrimEnd() + Environment.NewLine + folder).Trim();
        OnIncludePathsChanged(sender, e);
    }

    private void OnCompilerOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.GenerateSymbols = SymbolsCheck.IsChecked == true;
        S.RunDtsChecks = ChecksCheck.IsChecked == true;
        AppSettings.Save();
        MainWindow.Instance?.DtsPage.ApplySettings();
    }

    private async void OnDisabledChecksChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var names = DisabledChecksBox.Text
            .Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(n => n.StartsWith("no-", StringComparison.Ordinal) ? n[3..] : n)
            .Distinct()
            .ToList();
        var unknown = names.Where(n => !DtsChecks.Names.Contains(n)).ToList();
        S.DisabledChecks = names.Except(unknown).ToList();
        AppSettings.Save();
        DisabledChecksBox.Text = string.Join(" ", S.DisabledChecks);
        if (unknown.Count > 0) await Dialogs.ErrorAsync(Loc.F("Set.UnknownChecks", string.Join(", ", unknown), string.Join(" ", DtsChecks.Names)));
    }

    private void OnFitOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.UpdateTimestampOnSave = TimestampCheck.IsChecked == true;
        S.UpdateHashesOnSave = HashesCheck.IsChecked == true;
        S.ExportStripGenerated = StripCheck.IsChecked == true;
        AppSettings.Save();
    }

    private void OnDataDirChanged(object sender, RoutedEventArgs e)
    {
        S.ExportDataDirectory = DataDirBox.Text.Trim();
        AppSettings.Save();
    }

    // ------------------------------------------------------------------ updates

    private static UpdateService Updates => UpdateService.Instance;

    private void RefreshUpdates()
    {
        var u = Updates;
        UpdateVersionText.Text = Loc.F("Upd.Current", UpdateService.CurrentVersion.ToString(3), u.AssetName);
        UpdateStatusText.Text = u.StatusText;
        UpdateStatusText.Visibility = string.IsNullOrEmpty(u.StatusText) ? Visibility.Collapsed : Visibility.Visible;
        UpdateProgress.Visibility = u.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = u.Progress is null;
        UpdateProgress.Value = u.Progress ?? 0;
        UpdateCheckButton.IsEnabled = !u.IsBusy;
        UpdateDownloadButton.Visibility = u.CanDownload ? Visibility.Visible : Visibility.Collapsed;
        UpdateInstallButton.Visibility = u.HasDownload && u.IsInstaller ? Visibility.Visible : Visibility.Collapsed;
        UpdateFolderButton.Visibility = u.HasDownload ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotesButton.Visibility = u.HasRelease ? Visibility.Visible : Visibility.Collapsed;
        UpdateCancelButton.Visibility = u.IsBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await Updates.CheckAsync();

    private async void OnDownloadUpdate(object sender, RoutedEventArgs e) => await Updates.DownloadAsync();

    private void OnCancelUpdate(object sender, RoutedEventArgs e) => Updates.Cancel();

    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Instance is { } window)
            await window.InstallUpdateAndExitAsync();
    }

    private async void OnShowUpdateInFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Updates.ShowDownloadInFolder();
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnReleaseNotes(object sender, RoutedEventArgs e)
    {
        try
        {
            Updates.OpenReleasePage();
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnUpdateOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        S.CheckForUpdates = AutoUpdateSwitch.IsChecked == true;
        S.IncludePrereleaseUpdates = PrereleaseSwitch.IsChecked == true;
        AppSettings.Save();
    }
}
