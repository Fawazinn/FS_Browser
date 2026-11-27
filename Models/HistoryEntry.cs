namespace FSBrowser.Models;

/// <summary>A visited page in the browsing history.</summary>
public sealed class HistoryEntry
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public DateTime VisitedUtc { get; set; } = DateTime.UtcNow;

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Url : Title;
    public string TimeText => VisitedUtc.ToLocalTime().ToString("MMM d, HH:mm");
}
