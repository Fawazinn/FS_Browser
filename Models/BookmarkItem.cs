namespace FSBrowser.Models;

/// <summary>
/// Represents a saved browser bookmark.
/// </summary>
public sealed class BookmarkItem
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}
