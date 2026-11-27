using FSBrowser.Models;
using FSBrowser.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FSBrowser;

/// <summary>
/// Address bar ("omnibox"): domain-highlighted display, recent searches and history on focus,
/// local + online suggestions while typing, and keyboard navigation.
/// </summary>
public sealed partial class MainWindow
{
    private const int MaxRecentSearches = 10;

    // ------------------------------------------------------------------ display (unfocused)

    /// <summary>Shows "host" bright and the rest of the address dimmed, like Safari/Arc.</summary>
    private void UpdateUrlDisplay()
    {
        string text = AddressBox.Text;
        bool focused = AddressBox.FocusState != FocusState.Unfocused;
        if (focused || string.IsNullOrWhiteSpace(text) ||
            !Uri.TryCreate(text, UriKind.Absolute, out Uri? u) || !(u.Scheme == "https" || u.Scheme == "http"))
        {
            UrlDisplay.Visibility = Visibility.Collapsed;
            AddressBox.Opacity = 1;
            return;
        }

        var primary = (Brush)Application.Current.Resources["FsTextPrimaryBrush"];
        var muted = (Brush)Application.Current.Resources["FsTextMutedBrush"];
        string host = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        string rest = u.PathAndQuery == "/" ? string.Empty : u.PathAndQuery + u.Fragment;

        UrlDisplay.Inlines.Clear();
        if (u.Scheme == "http")
        {
            UrlDisplay.Inlines.Add(new Run { Text = "http://", Foreground = muted });
        }

        // Always show a non-default port so the real origin is never hidden.
        if (!u.IsDefaultPort)
        {
            host += ":" + u.Port;
        }

        UrlDisplay.Inlines.Add(new Run { Text = host, Foreground = primary });
        if (rest.Length > 0)
        {
            UrlDisplay.Inlines.Add(new Run { Text = rest, Foreground = muted });
        }

        UrlDisplay.Visibility = Visibility.Visible;
        AddressBox.Opacity = 0; // still receives clicks; the formatted text sits on top
    }

    // ------------------------------------------------------------------ dropdown content

    private void ShowOmnibox(IReadOnlyList<OmniItem> items)
    {
        if (items.Count == 0 || AddressBox.FocusState == FocusState.Unfocused)
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }

        SuggestionsListView.ItemsSource = items;
        SuggestionsListView.SelectedIndex = -1;
        PositionSuggestionsPopup();
        SuggestionsPopup.IsOpen = true;
    }

    /// <summary>On focus: recent searches, then recently visited pages.</summary>
    private void ShowRecentOmnibox()
    {
        var items = new List<OmniItem>();
        List<string> searches = _settingsService.Current.RecentSearches;
        if (searches.Count > 0)
        {
            items.Add(new OmniItem { Kind = OmniKind.Header, Text = "Recent searches", HeaderAction = "Clear" });
            items.AddRange(searches.Take(5).Select(q => new OmniItem { Kind = OmniKind.RecentSearch, Text = q, Value = q }));
        }

        var visited = _history.Entries
            .GroupBy(h => h.Url, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(5)
            .ToList();
        if (visited.Count > 0)
        {
            items.Add(new OmniItem { Kind = OmniKind.Header, Text = "Recently visited", HeaderAction = "Manage history" });
            items.AddRange(visited.Select(h => new OmniItem
            {
                Kind = OmniKind.History,
                Text = h.DisplayTitle,
                Subtext = HostOf(h.Url),
                Value = h.Url
            }));
        }

        ShowOmnibox(items);
    }

    /// <summary>While typing: instant local matches, then (optionally) online suggestions.</summary>
    private List<OmniItem> LocalMatches(string query)
    {
        var items = new List<OmniItem>();
        foreach (string q in _settingsService.Current.RecentSearches
                     .Where(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(2))
        {
            items.Add(new OmniItem { Kind = OmniKind.RecentSearch, Text = q, Value = q });
        }

        foreach (BookmarkItem b in _bookmarkService.Bookmarks
                     .Where(b => b.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                 b.Url.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(2))
        {
            items.Add(new OmniItem { Kind = OmniKind.Bookmark, Text = b.Title, Subtext = HostOf(b.Url), Value = b.Url });
        }

        foreach (HistoryEntry h in _history.Entries
                     .Where(h => h.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                 h.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                     .GroupBy(h => h.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                     .Where(h => items.All(i => !string.Equals(i.Value, h.Url, StringComparison.OrdinalIgnoreCase)))
                     .Take(3))
        {
            items.Add(new OmniItem { Kind = OmniKind.History, Text = h.DisplayTitle, Subtext = HostOf(h.Url), Value = h.Url });
        }

        return items;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? u.Host : url;

    // ------------------------------------------------------------------ events

    private async void AddressBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSuggestionFetch || AddressBox.FocusState == FocusState.Unfocused)
        {
            return;
        }

        _suggestionCts?.Cancel();
        string query = AddressBox.Text.Trim();
        if (query.Length == 0)
        {
            ShowRecentOmnibox();
            return;
        }

        List<OmniItem> local = LocalMatches(query);
        ShowOmnibox(local); // instant, no network

        if (!_settingsService.Current.SearchSuggestionsEnabled ||
            query.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        try
        {
            await Task.Delay(160, cts.Token);
            IReadOnlyList<string> online = await _suggestionService.GetSuggestionsAsync(query, cts.Token);
            if (cts.IsCancellationRequested || AddressBox.FocusState == FocusState.Unfocused)
            {
                return;
            }

            var all = new List<OmniItem>(local);
            all.AddRange(online
                .Where(s => local.All(l => !string.Equals(l.Value, s, StringComparison.OrdinalIgnoreCase)))
                .Take(6)
                .Select(s => new OmniItem { Kind = OmniKind.Suggestion, Text = s, Value = s }));
            ShowOmnibox(all);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer typing.
        }
    }

    private void SuggestionsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is OmniItem { IsHeader: false } item)
        {
            GoFromOmnibox(item.Value);
        }
    }

    private void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            string current = _activeTab?.Url ?? string.Empty;
            bool edited = !string.Equals(AddressBox.Text, current, StringComparison.Ordinal) &&
                          !(AddressBox.Text.Length == 0 && string.Equals(current, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase));
            if (SuggestionsPopup.IsOpen || edited)
            {
                RevertOmnibox();
            }
            else
            {
                _activeTab?.WebView?.Focus(FocusState.Programmatic); // second Esc leaves the bar
            }

            return;
        }

        if ((e.Key == VirtualKey.Down || e.Key == VirtualKey.Up) && SuggestionsPopup.IsOpen &&
            SuggestionsListView.ItemsSource is IReadOnlyList<OmniItem> list && list.Count > 0)
        {
            e.Handled = true;
            int step = e.Key == VirtualKey.Down ? 1 : -1;
            int i = SuggestionsListView.SelectedIndex;
            for (int n = 0; n < list.Count; n++)
            {
                i = (i + step + list.Count) % list.Count;
                if (!list[i].IsHeader)
                {
                    break;
                }
            }

            SuggestionsListView.SelectedIndex = i;
            SuggestionsListView.ScrollIntoView(list[i]);
            return;
        }

        if (e.Key != VirtualKey.Enter || _activeTab is null)
        {
            return;
        }

        e.Handled = true;
        string target = SuggestionsPopup.IsOpen && SuggestionsListView.SelectedItem is OmniItem { IsHeader: false } chosen
            ? chosen.Value
            : AddressBox.Text;
        GoFromOmnibox(target);
    }

    private void GoFromOmnibox(string input)
    {
        if (_activeTab is null || string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        SuggestionsPopup.IsOpen = false;
        RememberSearch(input);
        NavigateTab(_activeTab, input);
        _activeTab.WebView?.Focus(FocusState.Programmatic);
    }

    /// <summary>Stores what the user searched for (not URLs), newest first.</summary>
    private void RememberSearch(string input)
    {
        string q = input.Trim();
        AppSettings s = _settingsService.Current;
        if (s.HistoryRetentionDays == -1 || q.Length == 0 || Uri.TryCreate(q, UriKind.Absolute, out _) ||
            (!q.Contains(' ') && q.Contains('.')))
        {
            return; // URLs and domains are not searches; respect "do not keep history"
        }

        s.RecentSearches.RemoveAll(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase));
        s.RecentSearches.Insert(0, q);
        if (s.RecentSearches.Count > MaxRecentSearches)
        {
            s.RecentSearches.RemoveRange(MaxRecentSearches, s.RecentSearches.Count - MaxRecentSearches);
        }

        _settingsService.Save();
    }

    private void RemoveRecentSearch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: OmniItem item })
        {
            return;
        }

        if (item.Kind == OmniKind.History)
        {
            _history.RemoveUrl(item.Value);
            _history.SaveIfDirty();
        }
        else
        {
            _settingsService.Current.RecentSearches.RemoveAll(x => x == item.Value);
            _settingsService.Save();
        }

        RefreshOmniboxAfterEdit();
    }

    private void OmniHeaderAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { Tag: OmniItem header })
        {
            return;
        }

        if (header.HeaderAction == "Clear")
        {
            _settingsService.Current.RecentSearches.Clear();
            _settingsService.Save();
            RefreshOmniboxAfterEdit();
        }
        else
        {
            SuggestionsPopup.IsOpen = false;
            LibraryButton.Flyout.ShowAt(LibraryButton); // full History panel with Clear history
        }
    }

    private void RefreshOmniboxAfterEdit()
    {
        AddressBox.Focus(FocusState.Programmatic);
        string q = AddressBox.Text.Trim();
        if (q.Length == 0 || AddressBox.SelectionLength == AddressBox.Text.Length)
        {
            ShowRecentOmnibox();
        }
        else
        {
            ShowOmnibox(LocalMatches(q));
        }
    }
}
