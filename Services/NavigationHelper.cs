namespace FSBrowser.Services;

/// <summary>
/// Normalizes address bar input and enforces safe URL schemes.
/// </summary>
public static class NavigationHelper
{
    public const string DefaultHomeUrl = "https://www.google.com/?hl=en";
    public static string CurrentHomeUrl { get; private set; } = DefaultHomeUrl;
    private static string _searchUrlTemplate = "https://www.google.com/search?hl=en&q={0}";

    public static void Configure(string? homeUrl, string? searchEngine)
    {
        CurrentHomeUrl = IsAllowedUrl(homeUrl) ? homeUrl! : DefaultHomeUrl;
        _searchUrlTemplate = searchEngine switch
        {
            "Bing" => "https://www.bing.com/search?q={0}",
            "DuckDuckGo" => "https://duckduckgo.com/?q={0}",
            _ => "https://www.google.com/search?hl=en&q={0}"
        };
    }

    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        Uri.UriSchemeHttps,
        Uri.UriSchemeHttp,
        "about",
        "edge"
    };

    /// <summary>
    /// Converts user input from the address bar into a safe navigable URL.
    /// </summary>
    public static string NormalizeAddressInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return CurrentHomeUrl;
        }

        string trimmed = rawInput.Trim();

        // Reject explicitly unsafe schemes typed into the address bar.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absoluteUri))
        {
            return IsAllowedScheme(absoluteUri.Scheme)
                ? absoluteUri.AbsoluteUri
                : BuildSearchUrl(trimmed);
        }

        // Treat inputs with spaces or without a dot (except localhost) as search queries.
        bool looksLikeHost = !trimmed.Contains(' ') &&
                             (trimmed.Contains('.') ||
                              trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));

        if (looksLikeHost && Uri.TryCreate($"https://{trimmed}", UriKind.Absolute, out Uri? httpsUri))
        {
            return httpsUri.AbsoluteUri;
        }

        return BuildSearchUrl(trimmed);
    }

    public static bool IsAllowedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && IsAllowedScheme(uri.Scheme);
    }

    public static bool IsAllowedScheme(string? scheme)
    {
        return !string.IsNullOrWhiteSpace(scheme) && AllowedSchemes.Contains(scheme);
    }

    private static string BuildSearchUrl(string query)
    {
        return string.Format(_searchUrlTemplate, Uri.EscapeDataString(query));
    }
}
