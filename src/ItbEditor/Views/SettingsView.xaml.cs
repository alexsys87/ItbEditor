using System.Windows;
using System.Windows.Controls;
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
        Loc.LanguageChanged += (_, _) => UpdateAbout();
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
        FontSlider.Value = S.EditorFontSize;
        FontSizeText.Text = S.EditorFontSize.ToString("0");
        IncludePathsBox.Text = string.Join(Environment.NewLine, S.IncludePaths);
        SymbolsCheck.IsChecked = S.GenerateSymbols;
        TimestampCheck.IsChecked = S.UpdateTimestampOnSave;
        HashesCheck.IsChecked = S.UpdateHashesOnSave;
        StripCheck.IsChecked = S.ExportStripGenerated;
        DataDirBox.Text = S.ExportDataDirectory;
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
        AppSettings.Save();
        MainWindow.Instance?.DtsPage.ApplySettings();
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
}
