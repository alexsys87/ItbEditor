using System.IO;
using System.Windows;
using Microsoft.Win32;
using WpfUiMessageBox = Wpf.Ui.Controls.MessageBox;
using WpfUiMessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace ItbEditor.Services;

/// <summary>Message boxes (Fluent, from WPF-UI) and file pickers.</summary>
public static class Dialogs
{
    public const string FitFilter = "Filter.Fit";
    public const string DtbFilter = "Filter.Dtb";
    public const string DtsFilter = "Filter.Dts";
    public const string ItsFilter = "Filter.Its";
    public const string AllFilter = "Filter.All";
    public const string UImageFilter = "Filter.UImage";
    public const string AnyOpenFilter = "Filter.AnyImage";
    public const string EnvFilter = "Filter.Env";
    public const string TextFilter = "Filter.Text";

    private static Window? Owner =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;

    private static WpfUiMessageBox Create(string title, string message)
    {
        var box = new WpfUiMessageBox
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 520,
            },
            CloseButtonText = Loc.T("Common.Ok"),
        };
        var owner = Owner;
        if (owner != null && owner.IsVisible)
        {
            box.Owner = owner;
            box.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        return box;
    }

    /// <summary>
    /// For tests: answers message boxes instead of showing them (they run a nested loop). Gets the message,
    /// returns the button: true (yes / save), false (no / don't save), null (cancel / OK).
    /// </summary>
    internal static Func<string, bool?>? Answer { get; set; }

    public static async Task ErrorAsync(string message, string? title = null)
    {
        if (Answer != null)
        {
            Answer(message);
            return;
        }
        var box = Create(title ?? Loc.T("Common.Error"), message);
        await box.ShowDialogAsync();
    }

    public static Task ErrorAsync(Exception ex) => ErrorAsync(ex.Message);

    public static async Task InfoAsync(string message, string? title = null)
    {
        if (Answer != null)
        {
            Answer(message);
            return;
        }
        var box = Create(title ?? Loc.T("App.Title"), message);
        await box.ShowDialogAsync();
    }

    public static async Task<bool> ConfirmAsync(string message, string? title = null, string? yes = null)
    {
        if (Answer != null) return Answer(message) == true;
        var box = Create(title ?? Loc.T("App.Title"), message);
        box.PrimaryButtonText = yes ?? Loc.T("Common.Yes");
        box.CloseButtonText = Loc.T("Common.Cancel");
        return await box.ShowDialogAsync() == WpfUiMessageBoxResult.Primary;
    }

    /// <summary>Yes / No / Cancel → true / false / null.</summary>
    public static async Task<bool?> AskSaveChangesAsync(string docName)
    {
        if (Answer != null) return Answer(Loc.F("Msg.SaveChanges", docName));
        var box = Create(Loc.T("App.Title"), Loc.F("Msg.SaveChanges", docName));
        box.PrimaryButtonText = Loc.T("Common.Save");
        box.SecondaryButtonText = Loc.T("Common.DontSave");
        box.CloseButtonText = Loc.T("Common.Cancel");
        return await box.ShowDialogAsync() switch
        {
            WpfUiMessageBoxResult.Primary => true,
            WpfUiMessageBoxResult.Secondary => false,
            _ => null,
        };
    }

    private static string BuildFilter(params string[] keys) => string.Join("|", keys.Select(Loc.T));

    public static string? OpenFile(string titleKey, params string[] filterKeys)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T(titleKey),
            Filter = BuildFilter(filterKeys),
            CheckFileExists = true,
        };
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public static string[]? OpenFiles(string titleKey, params string[] filterKeys)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.T(titleKey),
            Filter = BuildFilter(filterKeys),
            Multiselect = true,
        };
        return dlg.ShowDialog(Owner) == true ? dlg.FileNames : null;
    }

    public static string? SaveFile(string titleKey, string? suggestedName, params string[] filterKeys)
    {
        var dlg = new SaveFileDialog
        {
            Title = Loc.T(titleKey),
            Filter = BuildFilter(filterKeys),
            FileName = suggestedName ?? "",
            OverwritePrompt = true,
        };
        if (!string.IsNullOrEmpty(suggestedName) && Path.IsPathRooted(suggestedName))
        {
            dlg.InitialDirectory = Path.GetDirectoryName(suggestedName);
            dlg.FileName = Path.GetFileName(suggestedName);
        }
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public static string? PickFolder(string titleKey)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T(titleKey) };
        return dlg.ShowDialog(Owner) == true ? dlg.FolderName : null;
    }
}
