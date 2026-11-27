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
        "about"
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

        // "host:port[/path]" (e.g. localhost:3000, example.com:8080) parses as a URI whose
        // scheme is the host name, so check for it before the scheme test below.
        bool hostWithPort = HostPortPattern.IsMatch(trimmed);

        // Reject explicitly unsafe schemes typed into the address bar.
        if (!hostWithPort && Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absoluteUri))
        {
            return IsAllowedScheme(absoluteUri.Scheme)
                ? absoluteUri.AbsoluteUri
                : BuildSearchUrl(trimmed);
        }

        // Treat inputs with spaces or without a dot (except localhost) as search queries.
        bool looksLikeHost = !trimmed.Contains(' ') &&
                             (hostWithPort ||
                              trimmed.Contains('.') ||
                              trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));

        // Local dev servers are usually plain http; everything else defaults to https.
        string scheme = IsLocalHostInput(trimmed) ? "http" : "https";
        if (looksLikeHost && Uri.TryCreate($"{scheme}://{trimmed}", UriKind.Absolute, out Uri? hostUri) &&
            !string.IsNullOrEmpty(hostUri.Host))
        {
            return hostUri.AbsoluteUri;
        }

        return BuildSearchUrl(trimmed);
    }

    private static readonly System.Text.RegularExpressions.Regex HostPortPattern = new(
        @"^(localhost|[a-z0-9-]+(\.[a-z0-9-]+)+|\[[0-9a-f:]+\]):\d{1,5}([/?#].*)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsLocalHostInput(string input)
    {
        string host = input.Split('/', '?', '#')[0];
        int colon = host.LastIndexOf(':');
        if (colon > 0 && !host.EndsWith(']'))
        {
            host = host[..colon];
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               host.StartsWith("127.", StringComparison.Ordinal) ||
               host == "[::1]";
    }

    /// <summary>Search URL for the user's chosen engine.</summary>
    public static string SearchUrlFor(string query) => BuildSearchUrl(query);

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
