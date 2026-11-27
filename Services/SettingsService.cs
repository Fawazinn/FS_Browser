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
            LocalProtect.WriteText(_storagePath, json);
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
            string? json = LocalProtect.ReadText(_storagePath, out bool plain);
            AppSettings? loaded = json is null ? null : JsonSerializer.Deserialize<AppSettings>(json);
            if (loaded is not null)
            {
                // Never trust stored values: re-validate anything that affects network or navigation.
                if (!NavigationHelper.IsAllowedUrl(loaded.HomeUrl))
                {
                    loaded.HomeUrl = NavigationHelper.DefaultHomeUrl;
                }

                if (loaded.AdGuardDnsMode is not ("default" or "family" or "nofilter" or "quad9" or "custom"))
                {
                    loaded.AdGuardDnsMode = "default";
                }

                if (!(Uri.TryCreate(loaded.CustomDohUrl, UriKind.Absolute, out Uri? doh) && doh.Scheme == Uri.UriSchemeHttps))
                {
                    loaded.CustomDohUrl = string.Empty;
                    if (loaded.AdGuardDnsMode == "custom")
                    {
                        loaded.AdGuardDnsMode = "default";
                    }
                }

                if (string.IsNullOrWhiteSpace(loaded.HomeUrl))
                {
                    loaded.HomeUrl = NavigationHelper.DefaultHomeUrl;
                }
                if (string.IsNullOrWhiteSpace(loaded.SearchEngine))
                {
                    loaded.SearchEngine = "Google";
                }
                Current = loaded;
                if (plain)
                {
                    Save(); // migrate old plaintext file to encrypted
                }
            }
        }
        catch
        {
            Current = new AppSettings();
        }
    }
}
