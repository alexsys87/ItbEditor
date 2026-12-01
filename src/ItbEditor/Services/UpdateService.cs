using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using ItbEditor.Core.Updates;
using ItbEditor.Core.Util;

namespace ItbEditor.Services;

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Downloaded,
    Failed,
}

/// <summary>
/// Checks ITB Editor releases on GitHub and downloads the file matching this build:
/// the MSI for an installed copy, the standalone zip for a single-file exe, the plain zip otherwise.
/// </summary>
public sealed class UpdateService
{
    public const string Owner = "alexsys87";
    public const string Repository = "ItbEditor";

    /// <summary>A silent check at startup happens at most this often.</summary>
    private static readonly TimeSpan AutomaticCheckInterval = TimeSpan.FromHours(20);

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly BuildVariant _variant = BuildVariant.Detect();
    private CancellationTokenSource? _cts;

    public static UpdateService Instance { get; } = new();

    private UpdateService()
    {
    }

    /// <summary>Raised (on the UI thread) whenever any of the observable values changes.</summary>
    public event EventHandler? Changed;

    public UpdateState State { get; private set; }

    public UpdateCheckResult? LastCheck { get; private set; }

    public DownloadedUpdate? Download { get; private set; }

    public string StatusText { get; private set; } = "";

    /// <summary>Download progress in percent; null while it is unknown.</summary>
    public double? Progress { get; private set; }

    public static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    /// <summary>Name of the release file this copy of ITB Editor updates from.</summary>
    public string AssetName => _variant.AssetName;

    public bool IsInstaller => _variant.IsInstaller;

    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading;

    /// <summary>A newer release has a file for this build and it is not downloaded yet.</summary>
    public bool CanDownload => LastCheck?.IsUpdateAvailable == true && State is UpdateState.Available or UpdateState.Failed && Download is null;

    public bool HasDownload => State == UpdateState.Downloaded && Download is not null;

    /// <summary>There is a newer release to show (release notes link).</summary>
    public bool HasRelease => LastCheck?.IsNewerVersionAvailable == true;

    private static AppSettings Settings => AppSettings.Current;

    /// <summary>Startup check: silent on failure, skipped when turned off or done recently.</summary>
    public async Task CheckOnStartupAsync()
    {
        var last = Settings.LastUpdateCheck;
        var now = DateTimeOffset.UtcNow;
        if (!Settings.CheckForUpdates || (last is { } at && at <= now && now - at < AutomaticCheckInterval))
            return;
        await CheckAsync(silent: true);
    }

    public async Task CheckAsync(bool silent = false)
    {
        if (IsBusy) return;
        var cts = BeginOperation();
        Download = null;
        Progress = null;
        Set(UpdateState.Checking, Loc.T("Upd.Checking"));
        try
        {
            var check = await CreateUpdater().CheckForUpdateAsync(
                a => string.Equals(a.Name, _variant.AssetName, StringComparison.OrdinalIgnoreCase), cts.Token);
            Settings.LastUpdateCheck = DateTimeOffset.UtcNow;
            AppSettings.Save();
            LastCheck = check;
            if (check.IsUpdateAvailable)
                Set(UpdateState.Available, Loc.F("Upd.Available", FormatVersion(check.Latest!), Hex.Size(check.Asset!.Size)));
            else if (check.IsNewerVersionAvailable)
                // newer, but without a file for this build: offer the release page only
                Set(UpdateState.Available, Loc.F("Upd.AvailableNoAsset", FormatVersion(check.Latest!), _variant.AssetName));
            else
                Set(UpdateState.UpToDate, Loc.F("Upd.UpToDate", CurrentVersion.ToString(3)));
        }
        catch (Exception ex) when (ex is GitHubUpdateException or HttpRequestException or IOException or OperationCanceledException)
        {
            if (silent) Set(UpdateState.Idle, "");
            else Set(UpdateState.Failed, ex is OperationCanceledException ? Loc.T("Upd.Cancelled") : Loc.F("Upd.CheckFailed", ex.Message));
        }
        finally
        {
            EndOperation(cts);
        }
    }

    public async Task DownloadAsync()
    {
        if (IsBusy || LastCheck is not { IsUpdateAvailable: true, Latest: { } release, Asset: { } asset }) return;
        var cts = BeginOperation();
        Progress = asset.Size > 0 ? 0 : null;
        Set(UpdateState.Downloading, Loc.F("Upd.Downloading", asset.Name));
        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            // reports are posted to the UI thread and may arrive after the download has finished
            if (State != UpdateState.Downloading || p.Fraction is not { } fraction) return;
            Progress = fraction * 100;
            Set(UpdateState.Downloading, Loc.F("Upd.DownloadingProgress", asset.Name, Hex.Size(p.BytesReceived), Hex.Size(p.TotalBytes!.Value)));
        });

        try
        {
            Download = await CreateUpdater().DownloadAsync(release, asset, DownloadFolder(), progress, cts.Token);
            Set(UpdateState.Downloaded, Loc.F(_variant.IsInstaller ? "Upd.DownloadedInstaller" : "Upd.DownloadedArchive", Download.FilePath));
        }
        catch (Exception ex) when (ex is GitHubUpdateException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Set(UpdateState.Failed, ex is OperationCanceledException ? Loc.T("Upd.Cancelled") : Loc.F("Upd.DownloadFailed", ex.Message));
        }
        finally
        {
            EndOperation(cts);
        }
    }

    public void Cancel() => _cts?.Cancel();

    /// <summary>Starts the downloaded MSI; the caller closes the app so the installer can replace it.</summary>
    public bool StartInstaller()
    {
        if (Download is not { } file || !File.Exists(file.FilePath)) return false;
        Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{file.FilePath}\"") { UseShellExecute = true });
        return true;
    }

    public void ShowDownloadInFolder()
    {
        if (Download is { } file && File.Exists(file.FilePath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.FilePath}\"") { UseShellExecute = true });
    }

    public void OpenReleasePage()
    {
        var url = LastCheck?.Latest?.HtmlUrl.ToString() ?? $"https://github.com/{Owner}/{Repository}/releases";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void Set(UpdateState state, string text)
    {
        State = state;
        StatusText = text;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private GitHubUpdater CreateUpdater() => new(Http, new GitHubUpdaterOptions
    {
        Owner = Owner,
        Repository = Repository,
        CurrentVersion = CurrentVersion,
        IncludePrereleases = Settings.IncludePrereleaseUpdates,
    });

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"ItbEditor/{CurrentVersion.ToString(3)}");
        return http;
    }

    private CancellationTokenSource BeginOperation()
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        return cts;
    }

    private void EndOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_cts, cts)) _cts = null;
        cts.Dispose();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatVersion(GitHubRelease release) =>
        release.IsPrerelease ? $"{release.TagName} ({Loc.T("Upd.Prerelease")})" : release.TagName;

    /// <summary>The user's Downloads folder, or %LOCALAPPDATA%\ItbEditor\Updates when it is missing.</summary>
    private static string DownloadFolder()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads)
            ? downloads
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ItbEditor", "Updates");
    }

    /// <summary>Which of the published files this copy of ITB Editor was made from.</summary>
    private sealed record BuildVariant(string AssetName, bool IsInstaller)
    {
        public static BuildVariant Detect()
        {
            var runtime = $"net{Environment.Version.Major}";

            // a single-file app has no assembly location on disk
#pragma warning disable IL3000
            var singleFile = string.IsNullOrEmpty(typeof(UpdateService).Assembly.Location);
#pragma warning restore IL3000
            if (!singleFile) return new BuildVariant($"ItbEditor-{runtime}-win-x64.zip", false);

            // the MSI installs the single-file exe into "Program Files\ItbEditor-netN"
            var folder = Path.GetDirectoryName(Environment.ProcessPath) ?? "";
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var installed = !string.IsNullOrEmpty(programFiles)
                && string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), Path.Combine(programFiles, $"ItbEditor-{runtime}"), StringComparison.OrdinalIgnoreCase);
            return installed
                ? new BuildVariant($"ItbEditor-{runtime}-win-x64.msi", true)
                : new BuildVariant($"ItbEditor-{runtime}-win-x64-standalone.zip", false);
        }
    }
}
