using Microsoft.UI.Xaml;

namespace FSBrowser.Models;

public enum OmniKind
{
    Header,
    RecentSearch,
    History,
    Bookmark,
    Suggestion
}

/// <summary>One row in the address bar dropdown.</summary>
public sealed class OmniItem
{
    public OmniKind Kind { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Subtext { get; init; } = string.Empty;

    /// <summary>What to navigate to when chosen (search text or URL).</summary>
    public string Value { get; init; } = string.Empty;

    public bool IsHeader => Kind == OmniKind.Header;

    /// <summary>Header link text ("Clear" or "Manage history"); empty for none.</summary>
    public string HeaderAction { get; init; } = string.Empty;

    public Visibility HeaderActionVisibility =>
        IsHeader && HeaderAction.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Glyph => Kind switch
    {
        OmniKind.RecentSearch => "", // clock
        OmniKind.History => "",      // globe
        OmniKind.Bookmark => "",     // star
        _ => ""                      // search
    };

    public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RowVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SubtextVisibility => string.IsNullOrEmpty(Subtext) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RemoveVisibility =>
        Kind is OmniKind.RecentSearch or OmniKind.History ? Visibility.Visible : Visibility.Collapsed;

    public string RemoveTip => Kind == OmniKind.History ? "Remove from history" : "Remove from recent searches";
}
