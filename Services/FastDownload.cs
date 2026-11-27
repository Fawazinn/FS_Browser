using System.Net;
using System.Net.Http.Headers;
using System.IO;

namespace FSBrowser.Services;

/// <summary>
/// Segmented ("multi-connection") downloader: splits a file into byte ranges, fetches them in
/// parallel and writes each directly to its position in the target file. Memory use stays tiny
/// (one 128 KB buffer per connection).
/// </summary>
public sealed class FastDownload
{
    public const long MinimumSize = 4L * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 32,
        AutomaticDecompression = DecompressionMethods.None, // byte ranges must be of the raw file
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        AllowAutoRedirect = false // redirects are followed manually so cookies never leave the original host
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private const int MaxRedirects = 5;

    /// <summary>
    /// Sends the request, following redirects by hand. Cookie/Referer are dropped as soon as the
    /// host changes, and https→http downgrades are refused.
    /// </summary>
    private static async Task<HttpResponseMessage> SendFollowingAsync(
        Uri uri, IReadOnlyDictionary<string, string> headers, long from, long to, CancellationToken ct)
    {
        Uri current = uri;
        bool sameHost = true;
        for (int hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            foreach (KeyValuePair<string, string> h in headers)
            {
                bool sensitive = h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                                 h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase);
                if (!sensitive || sameHost)
                {
                    req.Headers.TryAddWithoutValidation(h.Key, h.Value);
                }
            }

            if (to >= from)
            {
                req.Headers.Range = new RangeHeaderValue(from, to);
            }

            HttpResponseMessage resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)resp.StatusCode;
            if (code is >= 300 and < 400 && resp.Headers.Location is Uri loc)
            {
                Uri next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                resp.Dispose();
                if (hop >= MaxRedirects ||
                    (next.Scheme != Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttp) ||
                    (current.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps))
                {
                    throw new IOException("Redirect refused.");
                }

                sameHost = sameHost && string.Equals(next.Host, uri.Host, StringComparison.OrdinalIgnoreCase);
                current = next;
                continue;
            }

            return resp;
        }
    }

    private readonly Uri _uri;
    private readonly string _path;
    private readonly long _length;
    private readonly int _connections;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private long _bytesDone;
    private readonly bool _rangeSupported;

    public FastDownload(Uri uri, string path, long length, int connections, IReadOnlyDictionary<string, string> headers, bool rangeSupported = true)
    {
        _rangeSupported = rangeSupported && length > 0;
        _uri = uri;
        _path = path;
        _length = length;
        _connections = _rangeSupported ? Math.Clamp(connections, 1, 16) : 1;
        _headers = headers;
    }

    public long BytesDone => Interlocked.Read(ref _bytesDone);
    public int Connections => _connections;

    private long[] _segStart = Array.Empty<long>();
    private long[] _segEnd = Array.Empty<long>();
    private long[] _segPos = Array.Empty<long>();

    /// <summary>Progress of each connection's byte range (0..1), for the segmented progress bar.</summary>
    public double[] SegmentProgress()
    {
        long[] start = _segStart, end = _segEnd, pos = _segPos;
        if (start.Length == 0)
        {
            return new[] { _length > 0 ? Math.Clamp((double)BytesDone / _length, 0, 1) : 0 };
        }

        var result = new double[start.Length];
        for (int i = 0; i < start.Length; i++)
        {
            long span = end[i] - start[i] + 1;
            result[i] = span > 0 ? Math.Clamp((double)(Interlocked.Read(ref pos[i]) - start[i]) / span, 0, 1) : 1;
        }

        return result;
    }

    /// <summary>Returns the total size if the server honours byte ranges, otherwise null.</summary>
    public static async Task<long?> ProbeAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using HttpResponseMessage resp = await SendFollowingAsync(uri, headers, 0, 0, ct);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
        {
            return null;
        }

        long? total = resp.Content.Headers.ContentRange?.Length;
        return total is > 0 ? total : null;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_rangeSupported)
        {
            await RunSingleAsync(ct);
            return;
        }

        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(
            _path, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, _length);

        long segment = (_length + _connections - 1) / _connections;
        var starts = new List<long>();
        var ends = new List<long>();
        for (int i = 0; i < _connections; i++)
        {
            long start = i * segment;
            long end = Math.Min(start + segment - 1, _length - 1);
            if (start > end)
            {
                break;
            }

            starts.Add(start);
            ends.Add(end);
        }

        _segPos = starts.ToArray();
        _segEnd = ends.ToArray();
        _segStart = starts.ToArray();

        var tasks = new List<Task>();
        for (int i = 0; i < _segStart.Length; i++)
        {
            int index = i;
            tasks.Add(Task.Run(() => FetchSegmentAsync(handle, index, _segStart[index], _segEnd[index], ct), ct));
        }

        await Task.WhenAll(tasks);
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>Plain one-connection download for servers that do not allow byte ranges.</summary>
    private async Task RunSingleAsync(CancellationToken ct)
    {
        using HttpResponseMessage resp = await SendFollowingAsync(_uri, _headers, 0, -1, ct);
        resp.EnsureSuccessStatusCode();
        await using Stream src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read, 128 * 1024, true);
        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            Interlocked.Add(ref _bytesDone, read);
        }
    }

    private async Task FetchSegmentAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int index, long start, long end, CancellationToken ct)
    {
        long position = start;
        byte[] buffer = new byte[128 * 1024];

        for (int attempt = 0; position <= end; attempt++)
        {
            try
            {
                using HttpResponseMessage resp = await SendFollowingAsync(_uri, _headers, position, end, ct);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new IOException($"Server answered {(int)resp.StatusCode} for a range request.");
                }

                // The bytes must start exactly where we asked, or they would land in the wrong place.
                ContentRangeHeaderValue? range = resp.Content.Headers.ContentRange;
                if (range?.From != position || (range.Length is long total && total != _length))
                {
                    throw new IOException("Server sent a different byte range than requested.");
                }

                await using Stream stream = await resp.Content.ReadAsStreamAsync(ct);
                int read;
                while (position <= end && (read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    int usable = (int)Math.Min(read, end - position + 1);
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, usable), position, ct);
                    position += usable;
                    Interlocked.Exchange(ref _segPos[index], position);
                    Interlocked.Add(ref _bytesDone, usable);
                }

                if (position <= end)
                {
                    throw new IOException("Connection closed early.");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (attempt < 5)
            {
                await Task.Delay(500 * (attempt + 1), ct); // resume this segment from where it stopped
            }
        }
    }
}
