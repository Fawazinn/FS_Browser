using System.IO;
using System.Text.Json;
using FSBrowser.Models;

namespace FSBrowser.Services;

/// <summary>
/// Stores browsing history in local app data (newest first, capped, written lazily).
/// </summary>
public sealed class HistoryService
{
    private const int MaxEntries = 2000;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _storagePath;
    private List<HistoryEntry> _entries = new();
    private bool _dirty;

    public HistoryService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSBrowser");
        Directory.CreateDirectory(folder);
        _storagePath = Path.Combine(folder, "history.json");
        Load();
    }

    public IReadOnlyList<HistoryEntry> Entries => _entries;

    /// <summary>30 by default; 0 keeps forever; -1 records nothing.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Drops entries older than the retention window (entries are newest first).</summary>
    public void Prune()
    {
        if (RetentionDays == -1)
        {
            if (_entries.Count > 0)
            {
                _entries.Clear();
                _dirty = true;
            }

            return;
        }

        if (RetentionDays <= 0)
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        int removed = 0;
        while (_entries.Count > 0 && _entries[^1].VisitedUtc < cutoff)
        {
            _entries.RemoveAt(_entries.Count - 1);
            removed++;
        }

        if (removed > 0)
        {
            _dirty = true;
        }
    }

    public void RemoveSince(DateTime sinceUtc)
    {
        if (_entries.RemoveAll(e => e.VisitedUtc >= sinceUtc) > 0)
        {
            _dirty = true;
        }
    }

    public void Record(string? url, string? title)
    {
        if (RetentionDays == -1 || string.IsNullOrWhiteSpace(url) ||
            !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
              url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (_entries.Count > 0 && string.Equals(_entries[0].Url, url, StringComparison.Ordinal))
        {
            _entries[0].VisitedUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(title))
            {
                _entries[0].Title = title;
            }
        }
        else
        {
            _entries.Insert(0, new HistoryEntry { Url = url, Title = title ?? string.Empty });
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }
        }

        _dirty = true;
        Prune();
    }

    /// <summary>Updates the title of the most recent entry for this URL (titles arrive after navigation).</summary>
    public void UpdateTitle(string? url, string? title)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        HistoryEntry? e = _entries.FirstOrDefault(x => string.Equals(x.Url, url, StringComparison.Ordinal));
        if (e is not null && e.Title != title)
        {
            e.Title = title;
            _dirty = true;
        }
    }

    public void Remove(HistoryEntry entry)
    {
        if (_entries.Remove(entry))
        {
            _dirty = true;
        }
    }

    /// <summary>Removes every visit to this address.</summary>
    public void RemoveUrl(string url)
    {
        if (_entries.RemoveAll(e => string.Equals(e.Url, url, StringComparison.Ordinal)) > 0)
        {
            _dirty = true;
        }
    }

    public void Clear()
    {
        _entries.Clear();
        _dirty = true;
    }

    public void SaveIfDirty()
    {
        if (!_dirty)
        {
            return;
        }

        try
        {
            LocalProtect.WriteText(_storagePath, JsonSerializer.Serialize(_entries, JsonOptions));
            _dirty = false;
        }
        catch
        {
            // History is best-effort.
        }
    }

    private void Load()
    {
        try
        {
            string? text = LocalProtect.ReadText(_storagePath, out bool plain);
            if (text is not null)
            {
                _entries = JsonSerializer.Deserialize<List<HistoryEntry>>(text) ?? new();
                _dirty = plain; // migrate old plaintext file to encrypted on next save
            }
        }
        catch
        {
            _entries = new();
        }
    }
}
