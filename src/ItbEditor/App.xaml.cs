using System.Windows;
using System.Windows.Threading;
using ItbEditor.Services;

namespace ItbEditor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        AppSettings.Load();
        Loc.SetLanguage(AppSettings.Current.Language);

        var window = new MainWindow();
        MainWindow = window;
        ThemeService.Apply(AppSettings.Current.Theme);
        window.Show();

        if (e.Args.Length > 0) window.OpenPath(e.Args[0]);
        _ = window.CheckForUpdatesOnStartupAsync();
    }

    private async void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        try
        {
            await Dialogs.ErrorAsync(e.Exception.Message, Loc.T("Msg.UnexpectedError"));
        }
        catch
        {
            MessageBox.Show(e.Exception.ToString(), "ITB Editor");
        }
    }
}
