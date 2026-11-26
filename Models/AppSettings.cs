namespace FSBrowser.Models;

/// <summary>
/// Persisted user preferences for FS Browser.
/// </summary>
public sealed class AppSettings
{
    public string HomeUrl { get; set; } = "https://www.google.com/?hl=en";
    public string SearchEngine { get; set; } = "Google";
    public bool ShowBookmarksBar { get; set; } = true;

    /// <summary>Resolve all hostnames via AdGuard DNS (DNS-over-HTTPS) to block ads/trackers.</summary>
    public bool AdGuardDnsEnabled { get; set; } = true;

    /// <summary>"default" (blocks ads), "family" (adds adult-content block) or "nofilter".</summary>
    public string AdGuardDnsMode { get; set; } = "default";

    /// <summary>DoH address used when the mode is "custom".</summary>
    public string CustomDohUrl { get; set; } = string.Empty;

    /// <summary>GitHub "owner/name" that publishes FS Browser releases.</summary>
    public string UpdateRepo { get; set; } = "Fawazinn/FS_Browser";

    /// <summary>Resolves the active DNS-over-HTTPS endpoint for the current mode.</summary>
    public string ResolveDohUrl() => AdGuardDnsMode switch
    {
        "family" => "https://family.adguard-dns.com/dns-query",
        "nofilter" => "https://unfiltered.adguard-dns.com/dns-query",
        "custom" when Uri.TryCreate(CustomDohUrl, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps
            => u.AbsoluteUri,
        _ => "https://dns.adguard-dns.com/dns-query"
    };
}
