using System.IO;
using System.Text.Json;

namespace Rpdf.App.Services;

public sealed class AppSettings
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Rpdf");

    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public string ThemeMode { get; set; } = "Light";       // Light | Dark
    public string PaperTint { get; set; } = "Classic";     // Classic | Warm | Mint
    public string DefaultZoomMode { get; set; } = "FitWidth"; // FitWidth | FitPage | Actual
    public bool MergeParagraphsOnWordConvert { get; set; } = true;
    public bool RecognizeTablesOnConvert { get; set; } = true;
    public bool SmartDetectNumbersOnExcel { get; set; } = true;
    public bool IncludeSummarySheetOnExcel { get; set; } = true;
    public bool ShowThumbnailsSidebar { get; set; } = true;
    public string DefaultPrintPaper { get; set; } = "A4";
    public string DefaultPrintOrientation { get; set; } = "Portrait";
    public string DefaultPrintDuplex { get; set; } = "OneSided";
    public string DefaultPrintScaleMode { get; set; } = "FitWithMargin";
    public string GitHubUpdateRepo { get; set; } = "Im-Midi/Rpdf";
    public bool AutoCheckUpdateOnStartup { get; set; } = true;
    public List<string> RecentFiles { get; set; } = [];

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                string json = File.ReadAllText(SettingsFile);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // Ignore malformed file and return defaults
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            string json = JsonSerializer.Serialize(this, JsonOpts);
            File.WriteAllText(SettingsFile, json);
        }
        catch
        {
            // Non-fatal
        }
    }

    public void AddRecentFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 8)
            RecentFiles.RemoveRange(8, RecentFiles.Count - 8);
        Save();
    }
}
