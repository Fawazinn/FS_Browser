using FSBrowser.Models;
using FSBrowser.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace FSBrowser;

/// <summary>
/// History, library, session restore, downloads shelf, zoom badge and site-permission icons.
/// </summary>
public sealed partial class MainWindow
{
    private readonly HistoryService _history = new();
    private readonly Dictionary<Guid, HashSet<CoreWebView2PermissionKind>> _pendingPermissions = new();

    // ------------------------------------------------------------------ per-tab events

    private void AttachFeatureEvents(BrowserTab tab, CoreWebView2 core)
    {
        AttachZoomWatcher(tab, core);
        AttachMediaSniffer(tab, core);
        AttachContextMenu(core);

        // Always dock known cookie-consent pop-ups to the bottom. Layout-only CSS for a fixed
        // allow-list of banners; no messaging, no clicks.
        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(BannerDockScript);

        // Never let a user or page click through an invalid certificate.
        core.ServerCertificateErrorDetected += (_, args) =>
        {
            args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            if (Uri.TryCreate(args.RequestUri, UriKind.Absolute, out Uri? certUri))
            {
                lock (_certErrorHosts)
                {
                    _certErrorHosts.Add(certUri.Host);
                }
            }
        };

        core.NavigationStarting += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                _pendingPermissions.Remove(tab.Id);
                tab.Media.Clear();
                if (tab == _activeTab)
                {
                    UpdateMediaButton();
                }
            });

        core.NavigationCompleted += (sender0, args) =>
        {
            string url = core.Source;
            string title = core.DocumentTitle;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (args.IsSuccess)
                {
                    _history.Record(url, title);
                }

                if (tab == _activeTab)
                {
                    _ = RefreshPermissionIconsAsync();
                    UpdateZoomBadge();
                }
            });
        };

        core.DocumentTitleChanged += (_, _) =>
        {
            string url = core.Source;
            string title = core.DocumentTitle;
            DispatcherQueue.TryEnqueue(() => _history.UpdateTitle(url, title));
        };

        core.PermissionRequested += (sender1, args) =>
        {
            CoreWebView2PermissionKind kind = args.PermissionKind;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pendingPermissions.TryGetValue(tab.Id, out var set))
                {
                    _pendingPermissions[tab.Id] = set = new HashSet<CoreWebView2PermissionKind>();
                }

                set.Add(kind);
                if (tab == _activeTab)
                {
                    _ = RefreshPermissionIconsAsync();
                    // The default prompt is answered later; look again shortly after.
                    _ = RefreshPermissionIconsLaterAsync(1500);
                    _ = RefreshPermissionIconsLaterAsync(6000);
                }
            });
        };

        core.IsDocumentPlayingAudioChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                if (tab == _activeTab)
                {
                    _ = RefreshPermissionIconsAsync();
                }
            });
    }

    private readonly HashSet<string> _certErrorHosts = new(StringComparer.OrdinalIgnoreCase);

    private string? CertErrorMessageFor(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
        {
            return null;
        }

        lock (_certErrorHosts)
        {
            return _certErrorHosts.Remove(u.Host)
                ? $"The security certificate for {u.Host} is not valid, so the connection was blocked to protect you. " +
                  "This can mean the site is misconfigured or someone is intercepting the connection."
                : null;
        }
    }

    private const string BannerDockScript = """
        (() => {
          if (window.top !== window) return;
          const css = `
            #CybotCookiebotDialog:not(#x) { top:auto !important; bottom:0 !important; left:50% !important;
              transform:translateX(-50%) !important; max-height:60vh !important; border-radius:12px 12px 0 0 !important; }
            #didomi-popup:not(#x), #cmplz-cookiebanner-container .cmplz-cookiebanner:not(#x) {
              top:auto !important; bottom:0 !important; transform:none !important; }
          `;
          // At document-created time there is no <html> yet, so wait for it.
          const add = () => {
            const root = document.head || document.documentElement;
            if (!root) return false;
            if (!document.getElementById('__fsb_banner_css')) {
              const st = document.createElement('style');
              st.id = '__fsb_banner_css';
              st.textContent = css;
              root.appendChild(st);
            }
            return true;
          };
          if (!add()) {
            const mo = new MutationObserver(() => { if (add()) mo.disconnect(); });
            mo.observe(document, { childList: true, subtree: true });
          }
          document.addEventListener('DOMContentLoaded', add);
        })();
        """;

    private const string ZoomWatchScript = """
        (() => {
          if (window.top !== window) return;
          const post = () => chrome.webview.postMessage({ t: 'dpr', v: window.devicePixelRatio });
          const watch = () => matchMedia(`(resolution: ${window.devicePixelRatio}dppx)`)
            .addEventListener('change', () => { post(); watch(); }, { once: true });
          post(); watch();
        })();
        """;

    // Reports only scroll direction (down = 1, up/near top = -1), at most once per direction change.
    private const string ScrollWatchScript = """
        (() => {
          if (window.top !== window) return;
          let last = 0, acc = 0, sent = 0, busy = false;
          const post = (d) => { if (sent === d) return; sent = d; try { chrome.webview.postMessage({ t: 'scr', d }); } catch (e) {} };
          addEventListener('scroll', () => {
            if (busy) return; busy = true;
            requestAnimationFrame(() => {
              busy = false;
              const y = scrollY, d = y - last; last = y;
              if (y < 40) { acc = 0; post(-1); return; }
              acc = Math.sign(d) === Math.sign(acc) ? acc + d : d;
              if (acc > 60) post(1); else if (acc < -30) post(-1);
            });
          }, { passive: true });
        })();
        """;

    private void AttachZoomWatcher(BrowserTab tab, CoreWebView2 core)
    {
        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(ZoomWatchScript);
        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(ScrollWatchScript);
        core.WebMessageReceived += (sender2, args) =>
        {
            try
            {
                // Accept only from the top-level document's own origin (no frames / other origins).
                if (!Uri.TryCreate(args.Source, UriKind.Absolute, out Uri? from) ||
                    !Uri.TryCreate(core.Source, UriKind.Absolute, out Uri? top) ||
                    !string.Equals(from.GetLeftPart(UriPartial.Authority), top.GetLeftPart(UriPartial.Authority),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                using var doc = System.Text.Json.JsonDocument.Parse(args.WebMessageAsJson);
                if (doc.RootElement.TryGetProperty("t", out var kt) && kt.GetString() == "key" &&
                    doc.RootElement.TryGetProperty("k", out var kk))
                {
                    string k = kk.GetString() ?? string.Empty;
                    bool c = doc.RootElement.TryGetProperty("c", out var kc) && kc.ValueKind == System.Text.Json.JsonValueKind.True;
                    bool s = doc.RootElement.TryGetProperty("s", out var ks) && ks.ValueKind == System.Text.Json.JsonValueKind.True;
                    bool a = doc.RootElement.TryGetProperty("a", out var ka) && ka.ValueKind == System.Text.Json.JsonValueKind.True;
                    DispatcherQueue.TryEnqueue(() => OnPageShortcut(tab, k, c, s, a));
                    return;
                }

                if (doc.RootElement.TryGetProperty("t", out var st) && st.GetString() == "scr" &&
                    doc.RootElement.TryGetProperty("d", out var sd) && sd.TryGetInt32(out int dir))
                {
                    DispatcherQueue.TryEnqueue(() => OnPageScroll(tab, dir));
                    return;
                }

                if (doc.RootElement.TryGetProperty("t", out var t) && t.GetString() == "dpr" &&
                    doc.RootElement.TryGetProperty("v", out var v))
                {
                    double dpr = v.GetDouble();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        double scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
                        tab.Zoom = Math.Clamp(dpr / scale, 0.25, 5.0);
                        if (tab == _activeTab)
                        {
                            UpdateZoomBadge();
                        }
                    });
                }
            }
            catch
            {
                // Ignore malformed messages from pages.
            }
        };
    }

    private async Task RefreshPermissionIconsLaterAsync(int delayMs)
    {
        await Task.Delay(delayMs);
        await RefreshPermissionIconsAsync();
    }

    // ------------------------------------------------------------------ media detection (IDM-style)

    private void AttachMediaSniffer(BrowserTab tab, CoreWebView2 core)
    {
        core.WebResourceResponseReceived += (_, args) =>
        {
            if (!_settingsService.Current.MediaDetection)
            {
                return;
            }

            try
            {
                CoreWebView2WebResourceResponseView r = args.Response;
                if (r.StatusCode is not (200 or 206))
                {
                    return;
                }

                string type = r.Headers.Contains("Content-Type") ? r.Headers.GetHeader("Content-Type") : string.Empty;
                int semi = type.IndexOf(';');
                if (semi >= 0)
                {
                    type = type[..semi];
                }

                type = type.Trim().ToLowerInvariant();
                if (!(type.StartsWith("video/") || type.StartsWith("audio/")) || type.Contains("mpegurl"))
                {
                    return;
                }

                long size = 0;
                if (r.Headers.Contains("Content-Range"))
                {
                    string cr = r.Headers.GetHeader("Content-Range"); // bytes 0-1/12345
                    int slash = cr.LastIndexOf('/');
                    if (slash >= 0 && long.TryParse(cr[(slash + 1)..], out long total))
                    {
                        size = total;
                    }
                }
                else if (r.Headers.Contains("Content-Length") && long.TryParse(r.Headers.GetHeader("Content-Length"), out long len))
                {
                    size = len;
                }

                if (size > 0 && size < 100 * 1024)
                {
                    return; // tiny clips, pings and sound effects are noise
                }

                string url = args.Request.Uri;
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    string key = url.Split('#')[0];
                    if (tab.Media.Count >= 20 || tab.Media.Any(m => m.Url == key))
                    {
                        return;
                    }

                    tab.Media.Add(new MediaCandidate { Url = key, ContentType = type, Size = size, PageTitle = tab.Title });
                    if (tab == _activeTab)
                    {
                        UpdateMediaButton();
                    }
                });
            }
            catch
            {
                // Sniffing is best effort.
            }
        };
    }

    private void UpdateMediaButton()
    {
        int n = _activeTab?.Media.Count ?? 0;
        MediaButton.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        MediaListView.ItemsSource = n > 0 ? _activeTab!.Media.ToList() : null;
        ToolTipService.SetToolTip(MediaButton, n == 1 ? "1 video or audio file found" : $"{n} video and audio files found");
    }

    private async void MediaDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaCandidate m } || _activeTab?.WebView?.CoreWebView2 is not CoreWebView2 core)
        {
            return;
        }

        MediaButton.Flyout.Hide();
        if (!Uri.TryCreate(m.Url, UriKind.Absolute, out Uri? uri))
        {
            return;
        }

        var headers = new Dictionary<string, string>();
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync(uri.AbsoluteUri);
            if (cookies.Count > 0)
            {
                headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            }
        }
        catch
        {
            // Cookies are optional.
        }

        headers["User-Agent"] = core.Settings.UserAgent;
        if (Uri.TryCreate(core.Source, UriKind.Absolute, out Uri? src) && src.Scheme.StartsWith("http"))
        {
            headers["Referer"] = src.AbsoluteUri;
        }

        long? length = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            length = await FastDownload.ProbeAsync(uri, headers, cts.Token);
        }
        catch
        {
            length = null;
        }

        string title = string.Concat((m.PageTitle ?? string.Empty).Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
        if (title.Length == 0)
        {
            title = "media";
        }

        if (title.Length > 80)
        {
            title = title[..80];
        }

        string folder = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        System.IO.Directory.CreateDirectory(folder);
        string path = System.IO.Path.Combine(folder, title + m.Extension);

        bool ranges = length is > 0;
        await RunSegmentedAsync(uri, path, length ?? m.Size, headers, ranges);
    }

    // ------------------------------------------------------------------ permission icons

    private static readonly (CoreWebView2PermissionKind Kind, string Glyph, string Name)[] PermKinds =
    {
        (CoreWebView2PermissionKind.Camera, "", "Camera"),
        (CoreWebView2PermissionKind.Microphone, "", "Microphone"),
        (CoreWebView2PermissionKind.Geolocation, "", "Location"),
        (CoreWebView2PermissionKind.Notifications, "", "Notifications"),
        (CoreWebView2PermissionKind.ClipboardRead, "", "Clipboard"),
    };

    private static readonly SolidColorBrush PermGreen = new(Windows.UI.Color.FromArgb(255, 48, 209, 88));
    private static readonly SolidColorBrush PermAmber = new(Windows.UI.Color.FromArgb(255, 255, 179, 64));

    private static string? OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && (u.Scheme == "https" || u.Scheme == "http")
            ? u.GetLeftPart(UriPartial.Authority)
            : null;

    private async Task RefreshPermissionIconsAsync()
    {
        BrowserTab? tab = _activeTab;
        PermissionPanel.Children.Clear();

        CoreWebView2? core = tab?.WebView?.CoreWebView2;
        string? origin = OriginOf(tab?.Url);
        if (tab is null || core is null || origin is null)
        {
            return;
        }

        IReadOnlyList<CoreWebView2PermissionSetting> settings;
        try
        {
            settings = await core.Profile.GetNonDefaultPermissionSettingsAsync();
        }
        catch
        {
            return;
        }

        if (tab != _activeTab)
        {
            return; // user switched tabs while we were waiting
        }

        PermissionPanel.Children.Clear();
        _pendingPermissions.TryGetValue(tab.Id, out var pending);

        foreach ((CoreWebView2PermissionKind kind, string glyph, string name) in PermKinds)
        {
            CoreWebView2PermissionSetting? setting = settings.FirstOrDefault(s =>
                s.PermissionKind == kind &&
                string.Equals(s.PermissionOrigin.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase));

            string? text = null;
            SolidColorBrush? brush = null;
            if (setting?.PermissionState == CoreWebView2PermissionState.Allow)
            {
                text = $"{name}: allowed";
                brush = PermGreen;
            }
            else if (setting?.PermissionState == CoreWebView2PermissionState.Deny)
            {
                text = $"{name}: blocked";
                brush = PermAmber;
            }
            else if (pending?.Contains(kind) == true)
            {
                text = $"{name}: requested";
                brush = PermAmber;
            }

            if (text is not null && brush is not null)
            {
                PermissionPanel.Children.Add(MakePermissionButton(glyph, text, brush, kind, origin, setting is not null));
            }
        }

        if (core.IsDocumentPlayingAudio)
        {
            PermissionPanel.Children.Add(MakePermissionButton("", "Playing sound", PermGreen, null, origin, false));
        }
    }

    private Button MakePermissionButton(
        string glyph, string tooltip, Brush brush, CoreWebView2PermissionKind? kind, string origin, bool canReset)
    {
        var button = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = glyph, FontSize = 12, Foreground = brush }
        };
        ToolTipService.SetToolTip(button, tooltip);

        if (kind is not null && canReset)
        {
            var menu = new MenuFlyout();
            var reset = new MenuFlyoutItem { Text = "Reset (ask again)" };
            reset.Click += async (_, _) =>
            {
                try
                {
                    await _activeTab!.WebView!.CoreWebView2.Profile.SetPermissionStateAsync(
                        kind.Value, origin, CoreWebView2PermissionState.Default);
                }
                catch
                {
                    // Ignore: permission store unavailable.
                }

                await RefreshPermissionIconsAsync();
            };
            menu.Items.Add(reset);
            button.Flyout = menu;
        }

        return button;
    }

    // ------------------------------------------------------------------ zoom badge

    private void UpdateZoomBadge()
    {
        double zoom = _activeTab?.Zoom ?? 1.0;
        bool changed = Math.Abs(zoom - 1.0) > 0.02;
        ZoomButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
        {
            ZoomButton.Content = $"{Math.Round(zoom * 100)}%";
        }
    }

    private void ZoomButton_Click(object sender, RoutedEventArgs e)
    {
        // Browser zoom is reset with Ctrl+0 (handled by the page engine).
    }

    // ------------------------------------------------------------------ library (history + bookmarks)

    private void OnLibraryAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        LibraryButton.Flyout.ShowAt(LibraryButton);
    }

    private void LibraryFlyout_Opening(object? sender, object e)
    {
        LibrarySearchBox.Text = string.Empty;
        RefreshLibrary();
    }

    private void LibraryTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (HistoryPane is null)
        {
            return;
        }

        bool history = sender.SelectedItem == LibHistoryTab;
        HistoryPane.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        BookmarksPane.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        RefreshLibrary();
    }

    private void LibrarySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshLibrary();

    private void RefreshLibrary()
    {
        if (HistoryListView is null)
        {
            return;
        }

        string q = LibrarySearchBox.Text.Trim();
        bool Match(string? a, string? b) =>
            q.Length == 0 ||
            (a?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (b?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);

        HistoryListView.ItemsSource = _history.Entries.Where(h => Match(h.Title, h.Url)).Take(200).ToList();
        BookmarksListView.ItemsSource = _bookmarkService.Bookmarks.Where(b => Match(b.Title, b.Url)).ToList();
    }

    private void LibraryItem_Click(object sender, ItemClickEventArgs e)
    {
        string? url = e.ClickedItem switch
        {
            HistoryEntry h => h.Url,
            BookmarkItem b => b.Url,
            _ => null
        };

        if (url is not null && _activeTab is not null)
        {
            NavigateTab(_activeTab, url);
            LibraryFlyout.Hide();
        }
    }

    private void LibraryRemoveBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BookmarkItem item })
        {
            _bookmarkService.RemoveBookmark(item);
            RefreshLibrary();
            UpdateBookmarkIndicator(_activeTab?.Url);
        }
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        _history.SaveIfDirty();
        RefreshLibrary();
    }

    // ------------------------------------------------------------------ downloads shelf

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadItem item })
        {
            try
            {
                item.CancelAction?.Invoke();
                item.Operation?.Cancel();
            }
            catch
            {
                // Already finished.
            }

            item.IsInProgress = false;
            item.StateText = "Canceled";
            UpdateDownloadsIndicator();
        }
    }

    // ------------------------------------------------------------------ fast (multi-connection) downloads

    private static string FormatSize(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        int u = 0;
        while (bytes >= 1024 && u < units.Length - 1)
        {
            bytes /= 1024;
            u++;
        }

        return $"{bytes:0.#} {units[u]}";
    }

    private static string UniquePath(string path)
    {
        if (!System.IO.File.Exists(path))
        {
            return path;
        }

        string dir = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string ext = System.IO.Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = System.IO.Path.Combine(dir, $"{name} ({i}){ext}");
            if (!System.IO.File.Exists(candidate))
            {
                return candidate;
            }
        }

        return path;
    }

    private static readonly HashSet<string> FastSafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".mp3", ".flac", ".wav", ".m4a", ".ogg",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".pdf"
    };

    /// <summary>Takes over eligible downloads. Returns true if the event is being handled asynchronously.</summary>
    private bool TryBeginFastDownload(
        CoreWebView2 core, CoreWebView2DownloadStartingEventArgs args, Action<CoreWebView2DownloadStartingEventArgs> fallback)
    {
        AppSettings s = _settingsService.Current;

        // Only low-risk media/document types use the custom downloader. Everything else (exe, zip,
        // scripts, ...) stays on the WebView2 path so SmartScreen/Defender download checks apply.
        string ext = System.IO.Path.GetExtension(args.ResultFilePath ?? string.Empty).ToLowerInvariant();
        if (!FastSafeExtensions.Contains(ext))
        {
            return false;
        }

        if (!s.FastDownloads ||
            !Uri.TryCreate(args.DownloadOperation.Uri, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        Windows.Foundation.Deferral deferral = args.GetDeferral();
        _ = RunFastDownloadAsync(core, args, deferral, uri, fallback);
        return true;
    }

    private async Task RunFastDownloadAsync(
        CoreWebView2 core, CoreWebView2DownloadStartingEventArgs args, Windows.Foundation.Deferral deferral,
        Uri uri, Action<CoreWebView2DownloadStartingEventArgs> fallback)
    {
        string resultPath = args.ResultFilePath;
        long? length = null;
        var headers = new Dictionary<string, string>();

        try
        {
            // Reuse the browser session so logged-in and cookie-protected downloads still work.
            var cookies = await core.CookieManager.GetCookiesAsync(uri.AbsoluteUri);
            if (cookies.Count > 0)
            {
                headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            }

            headers["User-Agent"] = core.Settings.UserAgent;
            if (Uri.TryCreate(core.Source, UriKind.Absolute, out Uri? src) && src.Scheme.StartsWith("http"))
            {
                headers["Referer"] = src.AbsoluteUri;
            }

            using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            length = await FastDownload.ProbeAsync(uri, headers, probeCts.Token);
        }
        catch
        {
            length = null;
        }

        if (length is null || length < FastDownload.MinimumSize)
        {
            fallback(args);          // normal download, unchanged
            deferral.Complete();
            return;
        }

        args.Cancel = true;          // hand the transfer over to the segmented downloader
        args.Handled = true;
        deferral.Complete();

        await RunSegmentedAsync(uri, resultPath, length.Value, headers, rangeSupported: true);
    }

    /// <summary>Shared transfer + progress UI for fast downloads and detected media.</summary>
    private async Task RunSegmentedAsync(
        Uri uri, string resultPath, long lengthValue, Dictionary<string, string> headers, bool rangeSupported)
    {
        long? length = lengthValue;
        string path = UniquePath(resultPath);
        var cts = new CancellationTokenSource();
        var item = new DownloadItem
        {
            FileName = System.IO.Path.GetFileName(path),
            ResultFilePath = path,
            TotalBytes = length.Value,
            CancelAction = () => cts.Cancel()
        };

        _downloads.Insert(0, item);
        NoDownloadsText.Visibility = Visibility.Collapsed;
        UpdateDownloadsIndicator();
        ShowDownloadsFlyout();

        var dl = new FastDownload(uri, path, length.Value, _settingsService.Current.DownloadConnections, headers, rangeSupported);
        item.InitSegments(dl.Connections, DownloadBarWidth, DownloadSegmentGap);
        item.SegmentReader = dl.SegmentProgress;
        item.StateText = $"{dl.Connections} connection{(dl.Connections == 1 ? "" : "s")}";
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.Tick += (_, _) => item.BytesReceived = dl.BytesDone; // speed, ETA and strips: the shared ticker
        timer.Start();
        EnsureDownloadTicker();

        try
        {
            await dl.RunAsync(cts.Token);
            item.BytesReceived = dl.BytesDone;
            item.TotalBytes = dl.BytesDone;
            item.IsCompleted = true;
            item.IsInProgress = false;
            item.StateText = $"Done  ·  {FormatSize(dl.BytesDone)}";
            PulseDownloadComplete();
            MarkOfTheWeb(path, uri, headers.TryGetValue("Referer", out string? refUrl) ? refUrl : null);
        }
        catch (OperationCanceledException)
        {
            item.IsInProgress = false;
            item.StateText = "Canceled";
            TryDelete(path);
        }
        catch (Exception ex)
        {
            item.IsInProgress = false;
            item.StateText = $"Failed: {ex.Message}";
            TryDelete(path);
        }
        finally
        {
            timer.Stop();
            cts.Dispose();
            UpdateDownloadsIndicator();
        }
    }

    /// <summary>Tags the file as internet-downloaded (Zone 3) so Windows security checks apply.</summary>
    private static void MarkOfTheWeb(string path, Uri source, string? referrer)
    {
        try
        {
            string text = "[ZoneTransfer]\r\nZoneId=3\r\n" +
                          (referrer is null ? string.Empty : $"ReferrerUrl={referrer}\r\n") +
                          $"HostUrl={source.AbsoluteUri}\r\n";
            System.IO.File.WriteAllText(path + ":Zone.Identifier", text);
        }
        catch
        {
            // Non-NTFS drives cannot store the mark.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch
        {
            // Leave it; the user can remove it manually.
        }
    }

    private void ShowDownloadsFlyout()
    {
        // The downloads button lives in the toolbar: make sure it's on screen first.
        SetChromeHidden(false);
        CloseEngineDownloads(); // never show both download panels at once
        PlayDownloadFlyAnimation();
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(DownloadsButton);
    }

    /// <summary>A chip arcs from the page to the Downloads button, which bounces on arrival.</summary>
    private void PlayDownloadFlyAnimation()
    {
        if (!MotionOn || DownloadFlyer.XamlRoot is null)
        {
            return;
        }

        var toolbarPoint = DownloadsButton.TransformToVisual(RootGrid)
            .TransformPoint(new Windows.Foundation.Point(DownloadsButton.ActualWidth / 2, DownloadsButton.ActualHeight / 2));
        var pagePoint = WebViewContainer.TransformToVisual(RootGrid)
            .TransformPoint(new Windows.Foundation.Point(WebViewContainer.ActualWidth / 2, WebViewContainer.ActualHeight / 3));

        const float half = 16f;
        float sx = (float)pagePoint.X - half, sy = (float)pagePoint.Y - half;
        float tx = (float)toolbarPoint.X - half, ty = (float)toolbarPoint.Y - half;

        DownloadFlyer.Visibility = Visibility.Visible;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(DownloadFlyer, true);
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(DownloadFlyer);
        Microsoft.UI.Composition.Compositor c = v.Compositor;
        v.CenterPoint = new System.Numerics.Vector3(half, half, 0);

        TimeSpan dur = TimeSpan.FromMilliseconds(620);

        // X eases out and Y eases in, which bends the straight line into an arc.
        var ax = c.CreateScalarKeyFrameAnimation();
        ax.InsertKeyFrame(0, sx);
        ax.InsertKeyFrame(1, tx, c.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.2f, 0.6f), new System.Numerics.Vector2(0.4f, 1f)));
        ax.Duration = dur;

        var ay = c.CreateScalarKeyFrameAnimation();
        ay.InsertKeyFrame(0, sy);
        ay.InsertKeyFrame(1, ty, c.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.55f, 0f), new System.Numerics.Vector2(0.85f, 0.4f)));
        ay.Duration = dur;

        var scale = c.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0, new System.Numerics.Vector3(1.5f, 1.5f, 1));
        scale.InsertKeyFrame(1, new System.Numerics.Vector3(0.55f, 0.55f, 1));
        scale.Duration = dur;

        var fade = c.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0f);
        fade.InsertKeyFrame(0.12f, 1f);
        fade.InsertKeyFrame(0.85f, 1f);
        fade.InsertKeyFrame(1, 0f);
        fade.Duration = dur;

        Microsoft.UI.Composition.CompositionScopedBatch batch = c.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        v.StartAnimation("Translation.X", ax);
        v.StartAnimation("Translation.Y", ay);
        v.StartAnimation("Scale", scale);
        v.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                DownloadFlyer.Visibility = Visibility.Collapsed;
                BounceDownloadsButton();
            });
    }

    private void BounceDownloadsButton()
    {
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(DownloadsButton);
        v.CenterPoint = new System.Numerics.Vector3((float)DownloadsButton.ActualWidth / 2, (float)DownloadsButton.ActualHeight / 2, 0);
        var pop = v.Compositor.CreateVector3KeyFrameAnimation();
        pop.InsertKeyFrame(0f, new System.Numerics.Vector3(1.2f, 1.2f, 1));
        pop.InsertKeyFrame(1f, System.Numerics.Vector3.One, v.Compositor.CreateCubicBezierEasingFunction(
            new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0f, 1f)));
        pop.Duration = TimeSpan.FromMilliseconds(200);
        v.StartAnimation("Scale", pop);
    }

    // ---- Download card actions ----

    private async void OpenDownloadFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path } && System.IO.File.Exists(path))
        {
            Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide();
            // Opening through Windows keeps SmartScreen / "downloaded from the internet" checks.
            Windows.Storage.StorageFile file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            await Windows.System.Launcher.LaunchFileAsync(file);
        }
    }

    private void OpenDownloadsDirectory_Click(object sender, RoutedEventArgs e)
    {
        string? folder = _activeTab?.WebView?.CoreWebView2?.Profile.DefaultDownloadFolderPath;
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        if (System.IO.Directory.Exists(folder))
        {
            Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
    }

    private void RemoveDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItem item } && !item.IsInProgress)
        {
            _downloads.Remove(item); // the file stays on disk
            NoDownloadsText.Visibility = _downloads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Asks first, then moves the file to the Recycle Bin (restorable) and removes the card.</summary>
    private async void DeleteDownloadFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DownloadItem item } || item.IsInProgress)
        {
            return;
        }

        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide();
        var dlg = new ContentDialog
        {
            Title = "Delete this file?",
            Content = new TextBlock
            {
                Text = $"\"{item.FileName}\" will be moved to the Recycle Bin. You can restore it from there.",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            if (System.IO.File.Exists(item.ResultFilePath))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    item.ResultFilePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }

            _downloads.Remove(item);
            NoDownloadsText.Visibility = _downloads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Couldn't delete the file", ex.Message);
        }
    }

    // ---- Download dock: capsule with progress ring + live stats on each card ----

    private const double DownloadBarWidth = 334; // card content width in the panel
    private const double DownloadSegmentGap = 3;
    private const int SparkSamples = 16;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _downloadTicker;

    private void EnsureDownloadTicker()
    {
        if (_downloadTicker is null)
        {
            _downloadTicker = DispatcherQueue.CreateTimer();
            _downloadTicker.Interval = TimeSpan.FromMilliseconds(500);
            _downloadTicker.Tick += (_, _) => TickDownloads();
        }

        if (!_downloadTicker.IsRunning)
        {
            _downloadTicker.Start();
        }

        TickDownloads();
    }

    private void TickDownloads()
    {
        double secs = _downloadTicker?.Interval.TotalSeconds ?? 0.5;
        long sumDone = 0, sumTotal = 0;
        double sumSpeed = 0;
        int active = 0;

        foreach (DownloadItem item in _downloads)
        {
            if (!item.IsInProgress)
            {
                continue;
            }

            active++;
            long done = item.BytesReceived;
            double instant = Math.Max(0, (done - item.LastBytes) / secs);
            item.LastBytes = done;
            item.SpeedEma = item.SpeedEma <= 0 ? instant : item.SpeedEma * 0.7 + instant * 0.3; // smooth, not jumpy
            sumSpeed += item.SpeedEma;

            item.SpeedText = $"{FormatSize(item.SpeedEma)}/s";
            item.SizeText = item.TotalBytes > 0
                ? $"{FormatSize(done)} / {FormatSize(item.TotalBytes)}"
                : FormatSize(done);
            if (item.TotalBytes > 0)
            {
                sumDone += done;
                sumTotal += item.TotalBytes;
                double left = item.SpeedEma > 1 ? (item.TotalBytes - done) / item.SpeedEma : -1;
                item.EtaText = left < 0 ? string.Empty
                    : left < 60 ? $"{Math.Max(1, (int)left)} s left"
                    : left < 3600 ? $"{(int)(left / 60)} min left"
                    : $"{left / 3600:0.#} h left";
            }

            // Speed graph (64 x 16).
            item.SpeedHistory.Add(item.SpeedEma);
            if (item.SpeedHistory.Count > SparkSamples)
            {
                item.SpeedHistory.RemoveAt(0);
            }

            double max = Math.Max(1, item.SpeedHistory.Max());
            var pts = new PointCollection();
            for (int i = 0; i < item.SpeedHistory.Count; i++)
            {
                pts.Add(new Windows.Foundation.Point(i * (64.0 / (SparkSamples - 1)), 15 - item.SpeedHistory[i] / max * 14));
            }

            item.SparkPoints = pts;

            // Connection strips.
            if (item.SegmentReader is not null && item.Segments.Count > 1)
            {
                double[] p = item.SegmentReader();
                for (int i = 0; i < item.Segments.Count && i < p.Length; i++)
                {
                    item.Segments[i].FillWidth = item.Segments[i].Width * p[i];
                }
            }
        }

        // Toolbar capsule: ring + overall % + total speed.
        if (active == 0)
        {
            DownloadsCapsuleText.Visibility = Visibility.Collapsed;
            DownloadsRing.Visibility = Visibility.Collapsed;
            DownloadsButton.Width = 28;
            DownloadsButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            _downloadTicker?.Stop();
            return;
        }

        double pct = sumTotal > 0 ? (double)sumDone / sumTotal * 100 : 0;
        DownloadsRing.Visibility = Visibility.Visible;
        DownloadsRing.IsIndeterminate = sumTotal == 0;
        DownloadsRing.Value = pct;
        DownloadsCapsuleText.Text = sumTotal > 0
            ? $"{(int)pct}%  ·  {FormatSize(sumSpeed)}/s"
            : $"{FormatSize(sumSpeed)}/s";
        DownloadsCapsuleText.Visibility = Visibility.Visible;
        DownloadsButton.Width = double.NaN;
        DownloadsButton.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x1C, 0x2A, 0x36));
    }

    /// <summary>Green flash and bounce when a download finishes.</summary>
    private async void PulseDownloadComplete()
    {
        SetChromeHidden(false); // show the toolbar so the "done" pulse is visible
        DownloadsIcon.Foreground = PermGreen;
        if (MotionOn)
        {
            BounceDownloadsButton();
        }

        await Task.Delay(1400);
        UpdateDownloadsIndicator();
    }

    private void UpdateDownloadsIndicator()
    {
        bool active = _downloads.Any(d => d.IsInProgress);
        if (active)
        {
            EnsureDownloadTicker();
        }
        else
        {
            TickDownloads(); // collapses the capsule back to the plain icon
        }

        DownloadsIcon.Foreground = active
            ? _siteBrush
            : (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
    }

    // ------------------------------------------------------------------ session + window restore

    private void ApplySavedWindowBounds(AppWindow appWindow)
    {
        AppSettings s = _settingsService.Current;
        int w = s.WindowWidth >= 640 ? s.WindowWidth : 1360;
        int h = s.WindowHeight >= 400 ? s.WindowHeight : 860;
        appWindow.Resize(new Windows.Graphics.SizeInt32(w, h));

        if (s.WindowX != int.MinValue && s.WindowY != int.MinValue)
        {
            var rect = new Windows.Graphics.RectInt32(s.WindowX, s.WindowY, w, h);
            DisplayArea area = DisplayArea.GetFromRect(rect, DisplayAreaFallback.None);
            if (area is not null)
            {
                Windows.Graphics.RectInt32 wa = area.WorkArea;
                bool visible = rect.X + 100 < wa.X + wa.Width && rect.X + rect.Width > wa.X + 100 &&
                               rect.Y >= wa.Y - 10 && rect.Y + 60 < wa.Y + wa.Height;
                if (visible)
                {
                    appWindow.Move(new Windows.Graphics.PointInt32(rect.X, rect.Y));
                }
            }
        }
    }

    private void SaveSession()
    {
        try
        {
            AppSettings s = _settingsService.Current;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            {
                s.WindowWidth = AppWindow.Size.Width;
                s.WindowHeight = AppWindow.Size.Height;
                s.WindowX = AppWindow.Position.X;
                s.WindowY = AppWindow.Position.Y;
            }

            s.LastSession = _tabs
                .Where(t => !string.IsNullOrWhiteSpace(t.Url) &&
                            !string.Equals(t.Url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
                .Select(t => new SessionTab { Url = t.Url, Title = t.Title })
                .ToList();

            int active = _activeTab is null ? 0 : s.LastSession.FindIndex(x => x.Url == _activeTab.Url);
            s.LastActiveIndex = Math.Max(0, active);

            _settingsService.Save();
            _history.SaveIfDirty();
        }
        catch
        {
            // Closing must never fail because of persistence.
        }
    }

    /// <summary>Restores the last session as sleeping tabs (no WebView cost until clicked), or opens Home.</summary>
    private async Task RestoreOrOpenHomeAsync()
    {
        AppSettings s = _settingsService.Current;
        List<SessionTab> saved = s.RestoreSession
            ? s.LastSession.Where(t => NavigationHelper.IsAllowedUrl(t.Url)).Take(MaxTabs).ToList()
            : new List<SessionTab>();

        if (saved.Count == 0)
        {
            await CreateAndSelectTabAsync(NavigationHelper.CurrentHomeUrl);
            return;
        }

        foreach (SessionTab st in saved)
        {
            var tab = new BrowserTab
            {
                Title = st.Title,
                Url = st.Url,
                IsSleeping = true,
                TabWidth = _tabTargetWidth
            };
            _tabs.Add(tab);
        }

        UpdateNewTabButtonState();
        int index = Math.Clamp(s.LastActiveIndex, 0, _tabs.Count - 1);
        TabStrip.SelectedItem = _tabs[index];
    }
}
