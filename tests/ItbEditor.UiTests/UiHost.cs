using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ItbEditor.Services;

namespace ItbEditor.UiTests;

/// <summary>
/// One WPF application for all UI tests, on its own STA thread with a running dispatcher (timers, async
/// continuations and rendering work as in the real program). Tests post their work to it.
/// </summary>
internal static class UiHost
{
    private static Dispatcher? _dispatcher;
    private static readonly object Gate = new();

    public static MainWindow Window { get; private set; } = null!;

    public static string WorkDir { get; } = Path.Combine(Path.GetTempPath(), "itbeditor-ui-" + Environment.ProcessId);

    private static Dispatcher Start()
    {
        lock (Gate)
        {
            if (_dispatcher != null) return _dispatcher;
            using var ready = new ManualResetEventSlim();
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                    AppSettings.Load();
                    var s = AppSettings.Current;
                    s.Language = "en";
                    s.Theme = "Dark";
                    s.LiveCheck = true;
                    s.AutoCompletion = true;
                    s.ShowOutline = true;
                    s.CheckForUpdates = false;
                    s.IncludePaths = [Path.Combine(WorkDir, "include")];
                    Loc.SetLanguage("en");
                    var w = new MainWindow { Width = 1400, Height = 900, Left = 0, Top = 0, ShowActivated = true };
                    app.MainWindow = w;
                    ThemeService.Apply("Dark");
                    w.Show();
                    Window = w;
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                ready.Set();
                Dispatcher.Run();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            ready.Wait();
            if (error != null) throw new InvalidOperationException("The application did not start", error);
            _dispatcher = Dispatcher.FromThread(thread)!;
            return _dispatcher;
        }
    }

    /// <summary>Runs a test body on the UI thread and waits for it.</summary>
    public static void Run(Func<Task> body)
    {
        var d = Start();
        var task = d.InvokeAsync(body).Task.Unwrap();
        if (!task.Wait(TimeSpan.FromMinutes(2))) throw new TimeoutException("The UI test did not finish");
        task.GetAwaiter().GetResult();
    }

    /// <summary>Lets timers, background parsing and rendering run.</summary>
    public static async Task Idle(int ms)
    {
        await Task.Delay(ms);
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Waits until the condition holds (or the time is up).</summary>
    public static async Task<bool> Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (condition()) return true;
            await Idle(50);
        }
        return condition();
    }

    /// <summary>
    /// Saves a picture of an element (with the window background behind it, which Mica leaves transparent)
    /// into the folder of ITBEDITOR_UI_SCREENSHOTS, for a person to look at.
    /// </summary>
    public static void Screenshot(FrameworkElement element, string name, Brush? background = null)
    {
        if (element is System.Windows.Window window && window.Content is FrameworkElement content) element = content;
        var dir = Environment.GetEnvironmentVariable("ITBEDITOR_UI_SCREENSHOTS");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        element.UpdateLayout();
        double w = Math.Max(1, element.ActualWidth), h = Math.Max(1, element.ActualHeight);
        const double scale = 1.5;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = background ?? element.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.Black;
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(dir, name + ".png"));
        enc.Save(f);
    }
}
