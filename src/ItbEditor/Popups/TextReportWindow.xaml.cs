using System.IO;
using System.Windows;
using ItbEditor.Services;

namespace ItbEditor.Popups;

/// <summary>Read-only text report (image info, hash verification).</summary>
public partial class TextReportWindow
{
    public TextReportWindow(string title, string text)
    {
        InitializeComponent();
        Title = title;
        ReportTitleBar.Title = title;
        ReportBox.Text = text;
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ReportBox.Text);
        }
        catch (Exception ex)
        {
            // the clipboard can be locked by another process
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.SaveFile("Common.SaveAs", "report.txt", "Filter.Text", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            File.WriteAllText(path, ReportBox.Text);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
