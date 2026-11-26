using System.IO;
using System.Text.Json;
using FSBrowser.Models;

namespace FSBrowser.Services;

/// <summary>
/// Loads and persists application settings in local app data.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _storagePath;

    public AppSettings Current { get; private set; } = new();

    public SettingsService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSBrowser");
        Directory.CreateDirectory(folder);
        _storagePath = Path.Combine(folder, "settings.json");
        Load();
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_storagePath, json);
        }
        catch
        {
            // Ignore transient disk write errors.
        }
    }

    private void Load()
    {
        if (!File.Exists(_storagePath))
        {
            Save();
            return;
        }

        try
        {
            string json = File.ReadAllText(_storagePath);
            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json);
            if (loaded is not null)
            {
                if (string.IsNullOrWhiteSpace(loaded.HomeUrl))
                {
                    loaded.HomeUrl = NavigationHelper.DefaultHomeUrl;
                }
                if (string.IsNullOrWhiteSpace(loaded.SearchEngine))
                {
                    loaded.SearchEngine = "Google";
                }
                Current = loaded;
            }
        }
        catch
        {
            Current = new AppSettings();
        }
    }
}
