namespace FSBrowser.Models;

/// <summary>
/// Persisted user preferences for FS Browser.
/// </summary>
public sealed class SessionTab
{
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

public sealed class AppSettings
{
    public string HomeUrl { get; set; } = "https://www.google.com/?hl=en";
    public string SearchEngine { get; set; } = "Google";
    public bool ShowBookmarksBar { get; set; } = true;

    /// <summary>Resolve all hostnames via AdGuard DNS (DNS-over-HTTPS) to block ads/trackers.</summary>
    public bool AdGuardDnsEnabled { get; set; } = true;

    /// <summary>"default" (blocks ads), "family" (adds adult-content block) or "nofilter".</summary>
    public string AdGuardDnsMode { get; set; } = "default";

    /// <summary>Reopen the previous tabs and window size on launch.</summary>
    public bool RestoreSession { get; set; } = true;

    /// <summary>Days of history to keep: 30 default, 0 = forever, -1 = do not record.</summary>
    public int HistoryRetentionDays { get; set; } = 30;

    public bool StrictTracking { get; set; }

    public bool SearchSuggestionsEnabled { get; set; } = true;

    public bool HttpsOnly { get; set; } = true;

    /// <summary>Split large downloads across several connections (IDM-style).</summary>
    public bool FastDownloads { get; set; } = true;

    public int DownloadConnections { get; set; } = 8;

    /// <summary>Show a download button when a page plays video or audio files.</summary>
    public bool MediaDetection { get; set; } = true;

    /// <summary>How many tabs keep a live WebView; older tabs sleep.</summary>
    public int AwakeTabLimit { get; set; } = 3;

    public bool ClearCookiesOnExit { get; set; }

    /// <summary>Let the engine offer to save and fill passwords (off by default).</summary>
    public bool SavePasswords { get; set; }

    /// <summary>Block links on the built-in phishing/malware lists.</summary>
    public bool BlockDangerousSites { get; set; } = true;

    public List<SessionTab> LastSession { get; set; } = new();

    /// <summary>What the user typed as searches, newest first (max 10).</summary>
    public List<string> RecentSearches { get; set; } = new();
    public int LastActiveIndex { get; set; }

    /// <summary>Slide the toolbar away while scrolling down a page; it returns on scroll up or hover.</summary>
    public bool AutoHideToolbar { get; set; } = true;

    /// <summary>Sites removed from the New Tab tiles (host names).</summary>
    public List<string> HiddenNewTabHosts { get; set; } = new();

    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int WindowX { get; set; } = int.MinValue;
    public int WindowY { get; set; } = int.MinValue;

    /// <summary>DoH address used when the mode is "custom".</summary>
    public string CustomDohUrl { get; set; } = string.Empty;

    /// <summary>GitHub "owner/name" that publishes FS Browser releases.</summary>
    public string UpdateRepo { get; set; } = "Fawazinn/FS_Browser";

    /// <summary>Resolves the active DNS-over-HTTPS endpoint for the current mode.</summary>
    public string ResolveDohUrl() => AdGuardDnsMode switch
    {
        "family" => "https://family.adguard-dns.com/dns-query",
        "nofilter" => "https://unfiltered.adguard-dns.com/dns-query",
        "quad9" => "https://dns.quad9.net/dns-query", // blocks known malware/phishing domains, DNSSEC
        "custom" when Uri.TryCreate(CustomDohUrl, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps
            => u.AbsoluteUri,
        _ => "https://dns.adguard-dns.com/dns-query"
    };
}
