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

    private void OnCopy(object sender, RoutedEventArgs e) => Clipboard.SetText(ReportBox.Text);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.SaveFile("Common.SaveAs", "report.txt", "Filter.Text", Dialogs.AllFilter);
        if (path != null) File.WriteAllText(path, ReportBox.Text);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
