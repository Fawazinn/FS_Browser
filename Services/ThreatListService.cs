using System.IO;

namespace FSBrowser.Services;

/// <summary>
/// Local "fake link" check. Free public lists are downloaded at most once a day and matched
/// on this PC, so the sites you visit are never sent anywhere.
///   - malware-filter: phishing domains (aggregates OpenPhish, PhishTank and others)
///   - malware-filter: URLhaus online malware hosts (abuse.ch)
///   - OpenPhish: exact phishing URLs
///   - Phishing Army: phishing domains (PhishTank, OpenPhish, CERT and more)
/// Domains are kept as sorted 64-bit fingerprints (8 bytes each) instead of strings,
/// so ~170,000 domains cost about 1.4 MB of RAM.
/// </summary>
public sealed class ThreatListService
{
    private static readonly (string File, string Url)[] Sources =
    {
        ("phishing-domains.txt", "https://malware-filter.gitlab.io/malware-filter/phishing-filter-domains.txt"),
        ("malware-hosts.txt", "https://malware-filter.gitlab.io/malware-filter/urlhaus-filter-domains-online.txt"),
        ("openphish-urls.txt", "https://openphish.com/feed.txt"),
        ("phishing-army.txt", "https://phishing.army/download/phishing_army_blocklist.txt"),
    };

    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);

    private readonly string _folder;
    private volatile ulong[] _hosts = Array.Empty<ulong>();
    private volatile HashSet<string> _urls = new(StringComparer.OrdinalIgnoreCase);

    public ThreatListService()
    {
        _folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSBrowser", "threats");
        Directory.CreateDirectory(_folder);
    }

    public int Count => _hosts.Length + _urls.Count;

    /// <summary>Loads cached lists, then refreshes stale ones in the background.</summary>
    public async Task InitializeAsync()
    {
        await Task.Run(Load);

        bool stale = Sources.Any(s =>
        {
            string path = Path.Combine(_folder, s.File);
            return !File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > RefreshAfter;
        });

        if (stale)
        {
            await RefreshAsync();
            await Task.Run(Load);
        }
    }

    private async Task RefreshAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FSBrowser-Blocklist");
        foreach ((string file, string url) in Sources)
        {
            try
            {
                string text = await http.GetStringAsync(url);
                if (text.Length < 50)
                {
                    continue; // keep the old copy if the server sends something odd
                }

                string path = Path.Combine(_folder, file);
                string tmp = path + ".tmp";
                await File.WriteAllTextAsync(tmp, text);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                // Offline or feed down: keep using the last good copy.
            }
        }
    }

    private void Load()
    {
        var hosts = new List<ulong>(200_000);
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string file, _) in Sources)
        {
            string path = Path.Combine(_folder, file);
            if (!File.Exists(path))
            {
                continue;
            }

            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == '!')
                {
                    continue;
                }

                if (line.Contains("://"))
                {
                    urls.Add(NormalizeUrl(line));
                }
                else
                {
                    hosts.Add(Fingerprint(line.TrimEnd('.')));
                }
            }
        }

        hosts.Sort();
        ulong[] packed = hosts.Distinct().ToArray(); // input is sorted, so Distinct keeps order
        _hosts = packed;
        _urls = urls;
    }

    /// <summary>FNV-1a 64-bit hash of the lower-cased host name.</summary>
    private static ulong Fingerprint(string host)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in host)
        {
            char c = ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;
            h ^= c;
            h *= 1099511628211UL;
        }

        return h;
    }

    private static string NormalizeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u)
            ? (u.Host + u.AbsolutePath).TrimEnd('/').ToLowerInvariant()
            : url.ToLowerInvariant();

    /// <summary>True if the URL, its host, or a parent domain of the host is on a list.</summary>
    public bool IsDangerous(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        ulong[] hosts = _hosts;
        string host = uri.IdnHost.TrimEnd('.');
        if (Array.BinarySearch(hosts, Fingerprint(host)) >= 0)
        {
            return true;
        }

        // Parent domains (a.b.evil.xyz -> b.evil.xyz -> evil.xyz), never a bare TLD.
        int dot = host.IndexOf('.');
        while (dot > 0)
        {
            string parent = host[(dot + 1)..];
            if (!parent.Contains('.'))
            {
                break;
            }

            if (Array.BinarySearch(hosts, Fingerprint(parent)) >= 0)
            {
                return true;
            }

            dot = host.IndexOf('.', dot + 1);
        }

        return _urls.Contains(NormalizeUrl(uri.AbsoluteUri));
    }
}
