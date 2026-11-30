using System.Globalization;
using System.Windows;

namespace ItbEditor.Services;

/// <summary>
/// Runtime localization. Strings live in Resources/Strings.{lang}.xaml and are referenced from XAML
/// with {DynamicResource Key}, so switching the language updates the UI immediately.
/// </summary>
public static class Loc
{
    public static readonly (string Code, string Name)[] Languages = [("en", "English"), ("ru", "Русский")];

    public static string CurrentLanguage { get; private set; } = "en";

    public static event EventHandler? LanguageChanged;

    public static void SetLanguage(string code)
    {
        if (!Languages.Any(l => l.Code == code)) code = "en";
        var app = Application.Current;
        var dicts = app.Resources.MergedDictionaries;
        var newDict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/ItbEditor;component/Resources/Strings.{code}.xaml", UriKind.Absolute),
        };
        var old = dicts.FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Resources/Strings.", StringComparison.OrdinalIgnoreCase));
        if (old != null)
        {
            int idx = dicts.IndexOf(old);
            dicts[idx] = newDict;
        }
        else
        {
            dicts.Add(newDict);
        }
        CurrentLanguage = code;
        var culture = new CultureInfo(code == "ru" ? "ru-RU" : "en-US");
        CultureInfo.CurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Returns the localized string for a key (or the key itself if missing).</summary>
    public static string T(string key) =>
        Application.Current?.TryFindResource(key) as string ?? key;

    /// <summary>Localized composite format string.</summary>
    public static string F(string key, params object?[] args)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, T(key), args);
        }
        catch (FormatException)
        {
            return T(key);
        }
    }
}
