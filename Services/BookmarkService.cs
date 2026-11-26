using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using FSBrowser.Models;

namespace FSBrowser.Services;

/// <summary>
/// Persists and manages user bookmarks in local app data.
/// </summary>
public sealed class BookmarkService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _storagePath;

    public ObservableCollection<BookmarkItem> Bookmarks { get; } = new();

    public BookmarkService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSBrowser");
        Directory.CreateDirectory(folder);
        _storagePath = Path.Combine(folder, "bookmarks.json");
        Load();
    }

    public bool IsBookmarked(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return Bookmarks.Any(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
    }

    public bool ToggleBookmark(string? title, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !NavigationHelper.IsAllowedUrl(url))
        {
            return false;
        }

        BookmarkItem? existing = Bookmarks.FirstOrDefault(
            b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            Bookmarks.Remove(existing);
            Save();
            return false;
        }

        string safeTitle = string.IsNullOrWhiteSpace(title) ? url : title.Trim();
        Bookmarks.Add(new BookmarkItem { Title = safeTitle, Url = url });
        Save();
        return true;
    }

    public void RemoveBookmark(BookmarkItem item)
    {
        if (Bookmarks.Remove(item))
        {
            Save();
        }
    }

    private void Load()
    {
        if (File.Exists(_storagePath))
        {
            try
            {
                string json = File.ReadAllText(_storagePath);
                List<BookmarkItem>? items = JsonSerializer.Deserialize<List<BookmarkItem>>(json);
                if (items is not null)
                {
                    foreach (BookmarkItem item in items)
                    {
                        Bookmarks.Add(item);
                    }
                    return;
                }
            }
            catch
            {
                // Fall back to defaults if bookmarks file is corrupted.
            }
        }

        Bookmarks.Add(new BookmarkItem { Title = "Google", Url = "https://www.google.com/?hl=en" });
        Bookmarks.Add(new BookmarkItem { Title = "YouTube", Url = "https://www.youtube.com/" });
        Bookmarks.Add(new BookmarkItem { Title = "GitHub", Url = "https://github.com/" });
        Bookmarks.Add(new BookmarkItem { Title = "Wikipedia", Url = "https://en.wikipedia.org/" });
        Save();
    }

    private void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(Bookmarks.ToList(), JsonOptions);
            File.WriteAllText(_storagePath, json);
        }
        catch
        {
            // Ignore transient disk write errors.
        }
    }
}
