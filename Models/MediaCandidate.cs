namespace FSBrowser.Models;

/// <summary>A downloadable video or audio file detected while a page loads.</summary>
public sealed class MediaCandidate
{
    public string Url { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Size { get; set; }
    public string PageTitle { get; set; } = string.Empty;

    public bool IsAudio => ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

    public string Extension => ContentType.ToLowerInvariant() switch
    {
        "video/mp4" => ".mp4",
        "video/webm" => ".webm",
        "video/ogg" => ".ogv",
        "video/x-matroska" => ".mkv",
        "video/quicktime" => ".mov",
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/mp4" or "audio/x-m4a" or "audio/aac" => ".m4a",
        "audio/ogg" or "audio/opus" => ".ogg",
        "audio/webm" => ".weba",
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/flac" => ".flac",
        _ => IsAudio ? ".audio" : ".video"
    };

    public string Label
    {
        get
        {
            string kind = IsAudio ? "Audio" : "Video";
            string ext = Extension.TrimStart('.').ToUpperInvariant();
            string size = Size > 0 ? $" · {FormatSize(Size)}" : string.Empty;
            return $"{kind} · {ext}{size}";
        }
    }

    public string HostText => Uri.TryCreate(Url, UriKind.Absolute, out Uri? u) ? u.Host : Url;

    public string Glyph => IsAudio ? "" : "";

    private static string FormatSize(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        int i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }

        return $"{bytes:0.#} {units[i]}";
    }
}
