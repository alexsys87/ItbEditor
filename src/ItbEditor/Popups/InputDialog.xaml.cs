using System.Windows;
using System.Windows.Input;

namespace ItbEditor.Popups;

/// <summary>Simple single-line text prompt.</summary>
public partial class InputDialog
{
    public InputDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    public string Value => ValueBox.Text;

    /// <summary>Shows the dialog; returns the entered text or null if cancelled.</summary>
    public static string? Ask(Window? owner, string title, string prompt, string initial = "")
    {
        var dlg = new InputDialog { Title = title };
        dlg.DialogTitleBar.Title = title;
        dlg.PromptText.Text = prompt;
        dlg.ValueBox.Text = initial;
        if (owner != null && owner.IsVisible) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true ? dlg.Value : null;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DialogResult = true;
            e.Handled = true;
        }
    }
}
