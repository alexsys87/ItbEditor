using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ItbEditor.Services;

/// <summary>Switches between the light and dark Fluent themes provided by WPF-UI.</summary>
public static class ThemeService
{
    public static event EventHandler? ThemeChanged;

    public static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

    public static void Apply(string theme)
    {
        var t = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase) ? ApplicationTheme.Light : ApplicationTheme.Dark;
        ApplicationThemeManager.Apply(t, WindowBackdropType.Mica, true);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
