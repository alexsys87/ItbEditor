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
    public bool SyntaxHighlighting { get; set; } = true;
    public double EditorFontSize { get; set; } = 13;
    public bool UpdateTimestampOnSave { get; set; } = true;
    public bool UpdateHashesOnSave { get; set; } = true;
    public bool ExportStripGenerated { get; set; } = true;
    public string ExportDataDirectory { get; set; } = "";
    public List<string> RecentFiles { get; set; } = [];

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ItbEditor", "settings.json");

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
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
