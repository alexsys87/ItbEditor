using System.IO;
using System.Text.Json;

namespace ItbEditor.Services;

/// <summary>User settings persisted as JSON in %AppData%\ItbEditor\settings.json.</summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = "Dark";
    public string Language { get; set; } = "en";
    public List<string> IncludePaths { get; set; } = [];
    public bool GenerateSymbols { get; set; }

    /// <summary>Run dtc's semantic checks when compiling (warnings about reg, unit addresses, phandles, ...).</summary>
    public bool RunDtsChecks { get; set; } = true;

    /// <summary>Checks turned off (dtc -W no-name).</summary>
    public List<string> DisabledChecks { get; set; } = [];
    public bool SyntaxHighlighting { get; set; } = true;
    public double EditorFontSize { get; set; } = 13;
    public bool UpdateTimestampOnSave { get; set; } = true;
    public bool UpdateHashesOnSave { get; set; } = true;
    public bool ExportStripGenerated { get; set; } = true;
    public string ExportDataDirectory { get; set; } = "";
    public List<string> RecentFiles { get; set; } = [];
    public bool CheckForUpdates { get; set; } = true;
    public bool IncludePrereleaseUpdates { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ItbEditor", "settings.json");

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            // a hand-edited file may contain nulls; the rest of the app relies on non-null values
            Current.IncludePaths ??= [];
            Current.DisabledChecks ??= [];
            Current.DisabledChecks.RemoveAll(p => p == null);
            Current.RecentFiles ??= [];
            Current.Theme ??= "Dark";
            Current.Language ??= "en";
            Current.ExportDataDirectory ??= "";
            Current.IncludePaths.RemoveAll(p => p == null);
            Current.RecentFiles.RemoveAll(p => p == null);
            if (!(Current.EditorFontSize is >= 8 and <= 32)) Current.EditorFontSize = 13;
        }
        catch
        {
            Current = new AppSettings();
        }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // settings are best effort
        }
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 10) RecentFiles.RemoveRange(10, RecentFiles.Count - 10);
        Save();
    }
}
