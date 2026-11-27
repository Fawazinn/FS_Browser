using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FSBrowser.Models;
using FSBrowser.Services;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using Windows.System;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace FSBrowser;

/// <summary>
/// Main browser window hosting the custom title bar, tab strip, navigation bar, and WebView2 tabs.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int MaxTabs = 10;
    private readonly ObservableCollection<BrowserTab> _tabs = new();
    private readonly ObservableCollection<DownloadItem> _downloads = new();
    private readonly BookmarkService _bookmarkService = new();
    private readonly SettingsService _settingsService = new();
    private readonly SearchSuggestionService _suggestionService = new();
    private readonly UISettings _uiSettings = new();
    private CoreWebView2Environment? _sharedEnvironment;
    private BrowserTab? _activeTab;
    private CancellationTokenSource? _suggestionCts;
    private bool _suppressSuggestionFetch;
    private bool _isInitializing;

    public MainWindow()
    {
        InitializeComponent();
        ConfigureWindowChrome();

        TabStrip.ItemsSource = _tabs;
        InitSiteVisuals();
        BookmarksItemsControl.ItemsSource = _bookmarkService.Bookmarks;
        DownloadsListView.ItemsSource = _downloads;
        ApplySettings();
        ApplyPrivacySettings();
        LoadedRootSetup();
        AppWindow.Closing += (_, _) => SaveSession();
        InitLowPower();
        InitDevToolsDock();
        StartSleepSweep();
        _ = _threats.InitializeAsync();
    }

    private void ConfigureWindowChrome()
    {
        if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        IntPtr hWnd = WindowNative.GetWindowHandle(this);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        ApplySavedWindowBounds(appWindow);

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "fs-logo.ico");
        if (File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindowTitleBar titleBar = appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 242, 243, 245);
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 39, 43, 52);
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 46, 51, 62);

            if (titleBar.RightInset > 0)
            {
                RightInsetColumn.Width = new GridLength(titleBar.RightInset);
            }
        }
    }

    private void LoadedRootSetup()
    {
        RootGrid.Loaded += async (_, _) =>
        {
            if (_isInitializing || _tabs.Count > 0)
            {
                return;
            }

            _isInitializing = true;
            await EnsureWebViewEnvironmentAsync();
            await RestoreOrOpenHomeAsync();
            _isInitializing = false;
        };

        // Coalesce resize bursts (maximize/restore) into one layout pass per frame-ish tick.
        var resizeTimer = DispatcherQueue.CreateTimer();
        resizeTimer.Interval = TimeSpan.FromMilliseconds(16);
        resizeTimer.IsRepeating = false;
        double pendingWidth = 0;
        resizeTimer.Tick += (_, _) => UpdateTabWidths(pendingWidth);
        RootGrid.SizeChanged += (_, args) =>
        {
            pendingWidth = args.NewSize.Width;
            resizeTimer.Stop();
            resizeTimer.Start();
        };

        Closed += (_, _) =>
        {
            foreach (BrowserTab tab in _tabs.ToList())
            {
                DisposeTabWebView(tab);
            }
        };
    }

    private async Task EnsureWebViewEnvironmentAsync()
    {
        if (_sharedEnvironment is not null)
        {
            return;
        }

        string userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSBrowser",
            "Profiles",
            "Default");

        Directory.CreateDirectory(userDataFolder);
        var options = new CoreWebView2EnvironmentOptions
        {
            Language = "en-US"
        };

        // Chromium honours only one --enable-features list, so every feature goes in this one.
        // FillOnAccountSelect: saved passwords are filled only after the user picks an account,
        // so hidden forms or injected scripts cannot harvest silently auto-filled passwords.
        var features = new List<string> { "FillOnAccountSelect" };
        string extra = string.Empty;

        if (_settingsService.Current.AdGuardDnsEnabled)
        {
            // DNS-level blocking: force DNS-over-HTTPS through AdGuard DNS (no fallback to the
            // system resolver, so blocked domains cannot leak through).
            string template = Uri.EscapeDataString(_settingsService.Current.ResolveDohUrl());
            features.Add("DnsOverHttps<DohStudy");
            extra = " --force-fieldtrials=DohStudy/Group1 " +
                    $"--force-fieldtrial-params=DohStudy.Group1:Fallback/false/Templates/{template}";
        }

        options.AdditionalBrowserArguments = "--enable-features=" + string.Join(",", features) + extra;
        _sharedEnvironment = await CoreWebView2Environment.CreateWithOptionsAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder,
            options: options);
    }

    private async Task CreateAndSelectTabAsync(string initialUrl)
    {
        if (_tabs.Count >= MaxTabs)
        {
            return;
        }

        await EnsureWebViewEnvironmentAsync();

        var tab = new BrowserTab
        {
            Title = "New Tab",
            Url = initialUrl,
            TabWidth = MotionOn && _tabs.Count > 0 ? 0 : _tabTargetWidth
        };

        var webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        tab.WebView = webView;
        WebViewContainer.Children.Add(webView);
        bool hadTabs = _tabs.Count > 0;
        _tabs.Add(tab);
        UpdateNewTabButtonState();
        if (hadTabs)
        {
            SlideNewTabButton(-(_tabTargetWidth + 3));
        }

        TabStrip.SelectedItem = tab;
        SwitchActiveTab(tab);

        await InitTabWebViewAsync(tab, webView, initialUrl);
    }

    // Energy Saver keeps at most 2 tabs awake.
    private int MaxAwakeTabs => Math.Clamp(
        _energySaver ? Math.Min(2, _settingsService.Current.AwakeTabLimit) : _settingsService.Current.AwakeTabLimit, 1, 6);

    private async Task InitTabWebViewAsync(BrowserTab tab, WebView2 webView, string initialUrl)
    {
        try
        {
            await webView.EnsureCoreWebView2Async(_sharedEnvironment);
            await ApplyProfilePrivacyAsync(webView.CoreWebView2);
            AttachWebViewEvents(tab, webView);

            CoreWebView2Settings settings = webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = true;
#if DEBUG
            settings.AreDevToolsEnabled = true;
#else
            settings.AreDevToolsEnabled = false;      // no inspector/console in builds you share
#endif
            settings.AreHostObjectsAllowed = false;     // pages cannot reach any app objects
            settings.IsReputationCheckingRequired = true; // Microsoft Defender SmartScreen for sites and downloads
            settings.IsStatusBarEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;
            settings.IsPasswordAutosaveEnabled = _settingsService.Current.SavePasswords;

            if (string.Equals(initialUrl, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
            {
                webView.CoreWebView2.NavigateToString(BuildNewTabHtml());
            }
            else
            {
                NavigateTab(tab, initialUrl);
            }
        }
        catch (Exception ex)
        {
            tab.HasNavigationError = true;
            tab.FailedUrl = initialUrl;
            tab.ErrorMessage = $"Unable to initialize WebView2 runtime: {ex.Message}";
            UpdateActiveTabUi();
        }
    }

    private async Task WakeTabAsync(BrowserTab tab)
    {
        if (!tab.IsSleeping || tab.WebView is not null)
        {
            return;
        }

        tab.IsSleeping = false;
        var webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = tab == _activeTab ? Visibility.Visible : Visibility.Collapsed,
        };

        tab.WebView = webView;
        WebViewContainer.Children.Add(webView);
        await InitTabWebViewAsync(tab, webView, tab.Url);
    }

    private void EnforceAwakeLimit()
    {
        while (_tabs.Count(t => !t.IsSleeping) > MaxAwakeTabs)
        {
            BrowserTab? victim = _tabs
                .Where(t => !t.IsSleeping && t != _activeTab && !IsAlwaysAwake(t) &&
                            DateTime.UtcNow - t.LastActive >= SleepGrace &&
                            t.WebView?.CoreWebView2?.IsDocumentPlayingAudio != true &&
                            !AllDownloads.Any(d => d.IsInProgress && d.OwnerTabId == t.Id))
                .OrderBy(t => t.LastActive)
                .FirstOrDefault();

            if (victim is null)
            {
                return;
            }

            victim.SuspendTimer?.Stop();
            DisposeTabWebView(victim);
            victim.IsLoading = false;
            victim.CanGoBack = false;
            victim.CanGoForward = false;
            victim.IsSleeping = true;
        }
    }

    // When each host was last upgraded to https. If the site sends us straight back to http
    // (no https support), allow that one hop instead of looping; later http visits upgrade again.
    private readonly Dictionary<string, DateTime> _httpsUpgradedAt = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan HttpsLoopWindow = TimeSpan.FromSeconds(10);

    private bool TryUpgradeToHttps(string url, out string upgraded)
    {
        upgraded = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || u.Scheme != Uri.UriSchemeHttp || u.IsLoopback)
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if (_httpsUpgradedAt.TryGetValue(u.Host, out DateTime last) && now - last < HttpsLoopWindow)
        {
            return false; // bounced back to http right after an upgrade
        }

        _httpsUpgradedAt[u.Host] = now;
        var b = new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Port = u.IsDefaultPort ? -1 : u.Port };
        upgraded = b.Uri.AbsoluteUri;
        return true;
    }

    private readonly ThreatListService _threats = new();
    private readonly HashSet<string> _threatBypass = new(StringComparer.OrdinalIgnoreCase);

    private void UpdateBlockedOverlay()
    {
        string? url = _activeTab?.BlockedUrl;
        BlockedOverlay.Visibility = url is null ? Visibility.Collapsed : Visibility.Visible;
        if (url is not null)
        {
            BlockedHostText.Text = Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? u.Host : url;
        }
    }

    private void BlockedGoBack_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? tab = _activeTab;
        if (tab is null)
        {
            return;
        }

        tab.BlockedUrl = null;
        UpdateBlockedOverlay();
        if (tab.WebView?.CoreWebView2?.CanGoBack == true)
        {
            tab.WebView.CoreWebView2.GoBack();
        }
        else if (tab.WebView?.CoreWebView2 is null || string.IsNullOrEmpty(tab.WebView.CoreWebView2.Source) ||
                 IsInternalPage(tab.WebView.CoreWebView2.Source))
        {
            NavigateTab(tab, NavigationHelper.CurrentHomeUrl);
        }
    }

    private void BlockedContinue_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? tab = _activeTab;
        string? url = tab?.BlockedUrl;
        if (tab is null || url is null || !Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
        {
            return;
        }

        _threatBypass.Add(u.Host); // this session only
        tab.BlockedUrl = null;
        UpdateBlockedOverlay();
        NavigateTab(tab, url);
    }

    private static bool IsInternalPage(string? uri) =>
        uri is not null && uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase);

    private void AttachWebViewEvents(BrowserTab tab, WebView2 webView)
    {
        CoreWebView2 core = webView.CoreWebView2;
        AttachFeatureEvents(tab, core);

        core.NavigationStarting += (_, args) =>
        {
            // NavigateToString (our new-tab page) navigates to a data: URL. Allow it only while this
            // tab is a New Tab; pages themselves cannot navigate the top frame to data: URLs.
            bool internalPage = IsInternalPage(args.Uri) &&
                                string.Equals(tab.Url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase);

            // Search typed into the New Tab page: run it through the address-bar logic so the
            // chosen search engine is used and web addresses open directly.
            if (args.Uri.StartsWith(NewTabPageService.SearchActionUrl, StringComparison.OrdinalIgnoreCase))
            {
                args.Cancel = true;
                string query = Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri? ntpUri)
                    ? System.Web.HttpUtility.ParseQueryString(ntpUri.Query)["q"] ?? string.Empty
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(query))
                {
                    string target = NavigationHelper.NormalizeAddressInput(query);
                    DispatcherQueue.TryEnqueue(() => NavigateTab(tab, target));
                }

                return;
            }

            if (_settingsService.Current.HttpsOnly && TryUpgradeToHttps(args.Uri, out string upgraded))
            {
                args.Cancel = true;
                DispatcherQueue.TryEnqueue(() => core.Navigate(upgraded));
                return;
            }

            if (!internalPage && !NavigationHelper.IsAllowedUrl(args.Uri))
            {
                args.Cancel = true;
                return;
            }

            if (!internalPage && _settingsService.Current.BlockDangerousSites &&
                (_threats.IsDangerous(args.Uri) || IdnGuard.IsSuspicious(args.Uri)) &&
                !(Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri? risky) && _threatBypass.Contains(risky.Host)))
            {
                args.Cancel = true;
                string blocked = args.Uri;
                DispatcherQueue.TryEnqueue(() =>
                {
                    tab.BlockedUrl = blocked;
                    tab.IsLoading = false;
                    if (tab == _activeTab)
                    {
                        UpdateBlockedOverlay();
                        UpdateActiveTabUi();
                    }
                });
                return;
            }

            if (tab.BlockedUrl is not null)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    tab.BlockedUrl = null;
                    if (tab == _activeTab)
                    {
                        UpdateBlockedOverlay();
                    }
                });
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (tab == _activeTab)
                {
                    SetChromeHidden(false); // a new page always starts with the address visible
                }

                tab.IsLoading = true;
                tab.HasNavigationError = false;
                tab.ErrorMessage = string.Empty;
                if (!internalPage)
                {
                    tab.Url = args.Uri;
                    tab.IsSecure = args.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                }

                if (tab == _activeTab)
                {
                    UpdateActiveTabUi();
                }
            });
        };

        core.SourceChanged += (_, _) =>
        {
            string source = core.Source;
            if (IsInternalPage(source))
            {
                source = NewTabPageService.NewTabUrl;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                tab.Url = source;
                tab.IsSecure = source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                if (tab == _activeTab)
                {
                    UpdateAddressBarIfUnfocused(source);
                    UpdateSecurityIndicator(tab);
                    UpdateBookmarkIndicator(source);
                }
            });
        };

        core.HistoryChanged += (_, _) =>
        {
            bool canBack = core.CanGoBack;
            bool canForward = core.CanGoForward;
            DispatcherQueue.TryEnqueue(() =>
            {
                tab.CanGoBack = canBack;
                tab.CanGoForward = canForward;
                if (tab == _activeTab)
                {
                    BackButton.IsEnabled = canBack;
                    ForwardButton.IsEnabled = canForward;
                }
            });
        };

        core.FaviconChanged += async (_, _) =>
        {
            try
            {
                string uri = core.FaviconUri;
                if (string.IsNullOrEmpty(uri))
                {
                    DispatcherQueue.TryEnqueue(() => tab.Favicon = null);
                    return;
                }

                byte[] bytes;
                using (Stream stream = (await core.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png)).AsStreamForRead())
                using (var ms = new MemoryStream())
                {
                    await stream.CopyToAsync(ms);
                    bytes = ms.ToArray();
                }

                Windows.UI.Color accent = await ExtractAccentAsync(bytes);
                DispatcherQueue.TryEnqueue(async () =>
                {
                    var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                    await bmp.SetSourceAsync(new MemoryStream(bytes).AsRandomAccessStream());
                    tab.Favicon = bmp;
                    tab.AccentColor = accent;
                    if (tab == _activeTab)
                    {
                        ApplySiteColor(accent, animate: true);
                    }
                });
            }
            catch
            {
                // Favicon is cosmetic; ignore failures.
            }
        };

        core.DocumentTitleChanged += (_, _) =>
        {
            string title = core.DocumentTitle;
            DispatcherQueue.TryEnqueue(() =>
            {
                tab.Title = string.IsNullOrWhiteSpace(title) ? tab.Url : title;
            });
        };

        core.NavigationCompleted += (_, args) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                tab.IsLoading = false;
                tab.CanGoBack = core.CanGoBack;
                tab.CanGoForward = core.CanGoForward;
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    tab.Title = core.DocumentTitle;
                }

                // A dropped connection is often a one-off hiccup: retry once quietly before showing an error.
                if (!args.IsSuccess && args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted &&
                    ShouldAutoRetry(tab.Url))
                {
                    core.Navigate(tab.Url);
                    return;
                }

                // The server answered (404, 500, ...): show its own page, like Chrome/Edge do.
                // Only real connection failures (no HTTP response at all) get our error screen.
                bool serverAnswered = args.HttpStatusCode > 0;

                if (!args.IsSuccess && !serverAnswered &&
                    args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    tab.HasNavigationError = true;
                    tab.FailedUrl = tab.Url;
                    tab.ErrorMessage = CertErrorMessageFor(tab.Url) ??
                        $"Navigation failed ({args.WebErrorStatus}). Check your connection or the web address.";
                }
                else
                {
                    tab.HasNavigationError = false;
                }

                if (tab == _activeTab)
                {
                    UpdateActiveTabUi();
                }
            });
        };

        // If the page actually renders (e.g. Gmail finishes after one of its redirect steps failed),
        // never keep the error screen over it.
        core.DOMContentLoaded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (tab.HasNavigationError)
            {
                tab.HasNavigationError = false;
                tab.ErrorMessage = string.Empty;
                if (tab == _activeTab)
                {
                    UpdateActiveTabUi();
                    UpdateSecurityIndicator(tab);
                }
            }
        });

        // App shortcuts while a web page has keyboard focus. The window's KeyboardAccelerators don't
        // fire for keys the page owns, so Ctrl+T/W/L/Tab etc. did nothing after clicking into a page.
        HookPageShortcuts(webView);

        // New Tab page search box → hand off to the address bar (which has suggestions).
        // Accepted only from our own New Tab page, never from websites.
        core.WebMessageReceived += (_, args) =>
        {
            if (!IsInternalPage(core.Source) ||
                !string.Equals(tab.Url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(args.WebMessageAsJson);
                System.Text.Json.JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("t", out var t) || t.GetString() != "ntp" ||
                    !root.TryGetProperty("a", out var a))
                {
                    return;
                }

                string action = a.GetString() ?? string.Empty;
                if (action == "remove")
                {
                    string host = root.TryGetProperty("h", out var h) ? h.GetString() ?? string.Empty : string.Empty;
                    DispatcherQueue.TryEnqueue(() => HideNewTabSite(host));
                    return;
                }

                string typed = action == "type" && root.TryGetProperty("k", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (tab != _activeTab)
                    {
                        return;
                    }

                    AddressBox.Focus(FocusState.Pointer); // shows recent searches and history
                    if (typed.Length == 1)
                    {
                        AddressBox.Text = typed;          // triggers live suggestions
                        AddressBox.SelectionStart = AddressBox.Text.Length;
                    }
                    else
                    {
                        ShowRecentOmnibox();
                    }
                });
            }
            catch
            {
                // Ignore malformed messages.
            }
        };

        // Video/page fullscreen (YouTube, etc.): hide all browser chrome and make the window fullscreen.
        core.ContainsFullScreenElementChanged += (_, _) =>
        {
            bool full = core.ContainsFullScreenElement;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (tab == _activeTab)
                {
                    SetPageFullScreen(full);
                }
            });
        };

        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            string targetUri = args.Uri;
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (NavigationHelper.IsAllowedUrl(targetUri))
                {
                    await CreateAndSelectTabAsync(targetUri);
                }
            });
        };

        core.DownloadStarting += (_, args) =>
        {
            if (TryBeginFastDownload(core, args, a => TrackNormalDownload(a, tab)))
            {
                return;
            }

            TrackNormalDownload(args, tab);
        };
    }

    private readonly Dictionary<string, DateTime> _autoRetriedAt = new(StringComparer.Ordinal);

    /// <summary>One silent retry per address per 30 seconds, so a real outage still shows the error.</summary>
    private bool ShouldAutoRetry(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if (_autoRetriedAt.TryGetValue(url, out DateTime last) && now - last < TimeSpan.FromSeconds(30))
        {
            return false;
        }

        _autoRetriedAt[url] = now;
        return true;
    }

    private bool _pageFullScreen;
    private GridLength[]? _chromeRowHeights;

    private void SetPageFullScreen(bool on)
    {
        if (on == _pageFullScreen)
        {
            return;
        }

        _pageFullScreen = on;
        RowDefinitionCollection rows = RootGrid.RowDefinitions;
        int chromeRows = rows.Count - 1; // last row holds the page
        if (on)
        {
            SuggestionsPopup.IsOpen = false;
            _chromeRowHeights = new GridLength[chromeRows];
            for (int i = 0; i < chromeRows; i++)
            {
                _chromeRowHeights[i] = rows[i].Height;
                rows[i].Height = new GridLength(0);
            }

            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
        }
        else
        {
            if (_chromeRowHeights is not null)
            {
                for (int i = 0; i < chromeRows && i < _chromeRowHeights.Length; i++)
                {
                    rows[i].Height = _chromeRowHeights[i];
                }
            }

            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
        }
    }

    // Normal (browser-engine) downloads in progress; shown in WebView2's own panel, not our dock.
    private readonly List<DownloadItem> _engineDownloads = new();

    private IEnumerable<DownloadItem> AllDownloads => _downloads.Concat(_engineDownloads);

    /// <summary>Downloads button: our dock when it has fast downloads, otherwise the built-in panel.</summary>
    private void DownloadsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloads.Count > 0)
        {
            CloseEngineDownloads();
            Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(DownloadsButton);
        }
        else
        {
            OpenEngineDownloads();
        }
    }

    private void OpenEngineDownloads_Click(object sender, RoutedEventArgs e)
    {
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide();
        OpenEngineDownloads();
    }

    /// <summary>Closes WebView2's built-in download panel in every awake tab.</summary>
    private void CloseEngineDownloads()
    {
        foreach (BrowserTab t in _tabs)
        {
            CoreWebView2? c = t.WebView?.CoreWebView2;
            if (c is not null && c.IsDefaultDownloadDialogOpen)
            {
                c.CloseDefaultDownloadDialog();
            }
        }
    }

    private void OpenEngineDownloads()
    {
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide(); // one panel at a time
        CoreWebView2? core = _activeTab?.WebView?.CoreWebView2;
        if (core is not null)
        {
            if (core.IsDefaultDownloadDialogOpen)
            {
                core.CloseDefaultDownloadDialog();
            }
            else
            {
                core.OpenDefaultDownloadDialog();
            }
        }
    }

    private void TrackNormalDownload(CoreWebView2DownloadStartingEventArgs args, BrowserTab tab)
    {
            // Normal downloads use WebView2's built-in download panel (SmartScreen keep/delete prompts,
            // pause/resume, retry). We only track them quietly: the tab stays awake, closing the last
            // tab waits, and the toolbar stays visible while they run.
            SetChromeHidden(false);
            Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.GetAttachedFlyout(DownloadsButton)?.Hide(); // built-in panel opens now

            CoreWebView2DownloadOperation op = args.DownloadOperation;
            string fileName = Path.GetFileName(args.ResultFilePath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "Download";
            }

            var item = new DownloadItem
            {
                FileName = fileName,
                ResultFilePath = args.ResultFilePath,
                TotalBytes = op.TotalBytesToReceive,
                Operation = op,
                OwnerTabId = tab.Id
            };

            DispatcherQueue.TryEnqueue(() =>
            {
                _engineDownloads.Add(item);
                UpdateDownloadsIndicator();
            });

            op.BytesReceivedChanged += (_, _) =>
            {
                long received = op.BytesReceived;
                long total = op.TotalBytesToReceive;
                DispatcherQueue.TryEnqueue(() =>
                {
                    item.BytesReceived = received;
                    if (total > 0)
                    {
                        item.TotalBytes = total;
                    }
                });
            };
            DispatcherQueue.TryEnqueue(EnsureDownloadTicker);

            op.StateChanged += (_, _) =>
            {
                CoreWebView2DownloadState state = op.State;
                long finalBytes = op.BytesReceived;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (state == CoreWebView2DownloadState.Completed)
                    {
                        // Small files can finish before any progress event: take the final size here.
                        item.BytesReceived = finalBytes;
                        item.TotalBytes = Math.Max(item.TotalBytes, finalBytes);
                        item.IsCompleted = true;   // set before IsInProgress so the card never flashes "failed"
                        item.IsInProgress = false;
                        _engineDownloads.Remove(item);
                        item.StateText = $"Done  ·  {FormatSize(item.BytesReceived)}";
                        UpdateDownloadsIndicator();
                        PulseDownloadComplete();
                    }
                    else if (state == CoreWebView2DownloadState.Interrupted)
                    {
                        item.IsInProgress = false;
                        _engineDownloads.Remove(item);
                        item.StateText = $"Interrupted ({op.InterruptReason})";
                        UpdateDownloadsIndicator();
                    }
                });
            };
    }

    private void SwitchActiveTab(BrowserTab? newTab)
    {
        BrowserTab? previous = _activeTab;
        if (ReferenceEquals(previous, newTab))
        {
            return;
        }

        // Show the new view first, then hide the old one, so the viewport is never empty.
        if (newTab?.WebView is not null)
        {
            CancelSuspendAndResume(newTab);
            newTab.WebView.Visibility = Visibility.Visible;
            if (previous is not null)
            {
                FadeInPage(newTab.WebView);
            }
        }

        if (previous is not null)
        {
            previous.IsSelected = false;
            previous.LastActive = DateTime.UtcNow; // the grace period before sleeping starts now
            if (previous.WebView is not null)
            {
                previous.WebView.Visibility = Visibility.Collapsed;
                ScheduleSuspend(previous);
            }
        }

        _activeTab = newTab;

        if (_activeTab is not null)
        {
            _activeTab.IsSelected = true;
            _activeTab.LastActive = DateTime.UtcNow;
            if (_activeTab.IsSleeping)
            {
                _ = WakeTabAsync(_activeTab);
            }
        }

        // Sleep other tabs after this switch has painted, so the click feels instant.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, EnforceAwakeLimit);

        // No page slide here: moving the WebView2 surface every frame stalls the compositor while the
        // page repaints, which made switching feel laggy. The pill glide alone shows the change.
        UpdateTabPillNow();
        SetChromeHidden(false);
        SetPageFullScreen(newTab?.WebView?.CoreWebView2?.ContainsFullScreenElement == true);
        UpdateBlockedOverlay();
        UpdateActiveTabUi();

        // Secondary chrome updates after the switch has painted.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _ = RefreshPermissionIconsAsync();
            UpdateZoomBadge();
            UpdateMediaButton();
            ApplySiteColor(_activeTab?.AccentColor ?? DefaultAccent, animate: true);
        });
    }

    private void UpdateActiveTabUi()
    {
        if (_activeTab is null)
        {
            BackButton.IsEnabled = false;
            ForwardButton.IsEnabled = false;
            SetLoadingBarVisible(false);
            ErrorOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        BackButton.IsEnabled = _activeTab.CanGoBack;
        ForwardButton.IsEnabled = _activeTab.CanGoForward;
        ReloadStopIcon.Glyph = _activeTab.IsLoading ? "\uE711" : "\uE72C";
        ToolTipService.SetToolTip(ReloadStopButton, _activeTab.IsLoading ? "Stop" : "Reload (Ctrl+R)");

        UpdateAddressBarIfUnfocused(_activeTab.Url);
        UpdateSecurityIndicator(_activeTab);
        UpdateBookmarkIndicator(_activeTab.Url);
        SetLoadingBarVisible(_activeTab.IsLoading);

        if (_activeTab.HasNavigationError)
        {
            ErrorDetailsText.Text = _activeTab.ErrorMessage;
            ErrorOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateAddressBarIfUnfocused(string url)
    {
        if (AddressBox.FocusState == FocusState.Unfocused)
        {
            _suppressSuggestionFetch = true;
            AddressBox.Text = string.Equals(url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : url;
            UpdateUrlDisplay();
            _suppressSuggestionFetch = false;
        }
    }

    private void UpdateBookmarkIndicator(string? url)
    {
        bool bookmarked = _bookmarkService.IsBookmarked(url);
        BookmarkIcon.Glyph = bookmarked ? "\uE735" : "\uE734";
        BookmarkIcon.Foreground = bookmarked
            ? (Brush)Application.Current.Resources["FsBlueAccentLightBrush"]
            : (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
    }

    private void UpdateSecurityIndicator(BrowserTab tab)
    {
        // Domain in the site chip (http/https pages only).
        if (Uri.TryCreate(tab.Url, UriKind.Absolute, out Uri? chipUri) &&
            (chipUri.Scheme == Uri.UriSchemeHttps || chipUri.Scheme == Uri.UriSchemeHttp))
        {
            string host = chipUri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? chipUri.Host[4..] : chipUri.Host;
            SiteChipText.Text = host;
            SiteChipText.Visibility = Visibility.Visible;
        }
        else
        {
            SiteChipText.Visibility = Visibility.Collapsed;
        }

        if (string.IsNullOrEmpty(tab.Url) ||
            string.Equals(tab.Url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
        {
            SecurityIcon.Glyph = ""; // search: nothing to be secure or insecure about yet
            SecurityIcon.Foreground = (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
            return;
        }

        // A page that failed to load (e.g. invalid certificate) or was blocked must never show a padlock.
        if (tab.HasNavigationError || tab.BlockedUrl is not null)
        {
            SecurityIcon.Glyph = "\uE7BA"; // warning
            SecurityIcon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 179, 64));
            return;
        }

        SecurityIcon.Glyph = tab.IsSecure ? "\uE72E" : "\uE785";
        SecurityIcon.Foreground = tab.IsSecure
            ? (Brush)Application.Current.Resources["FsBlueAccentLightBrush"]
            : (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
    }

    private void SetLoadingBarVisible(bool isLoading)
    {
        // Respect Windows reduced-motion accessibility setting.
        // Loading is shown as a light sweep on the active tab's glow bar (no idle cost when off).
        SetSweep(isLoading);
    }

    // Background tabs keep running for a few minutes before they are throttled or put to sleep.
    private static readonly TimeSpan SuspendDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SleepGrace = TimeSpan.FromMinutes(5);
    private readonly Stack<string> _closedTabUrls = new();

    // Web apps that keep a live connection (mail, chat, calls). Pausing or unloading them breaks
    // that connection and they can hang on return, so they always stay awake (Chrome/Edge do similar).
    private static readonly string[] AlwaysAwakeHosts =
    {
        "mail.google.com", "calendar.google.com", "meet.google.com", "chat.google.com",
        "outlook.live.com", "outlook.office.com", "outlook.office365.com", "teams.microsoft.com",
        "teams.live.com", "web.whatsapp.com", "web.telegram.org", "discord.com", "app.slack.com",
        "messages.google.com"
    };

    private static bool IsAlwaysAwake(BrowserTab tab) =>
        Uri.TryCreate(tab.Url, UriKind.Absolute, out Uri? u) &&
        AlwaysAwakeHosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    private void ScheduleSuspend(BrowserTab tab)
    {
        CoreWebView2? core = tab.WebView?.CoreWebView2;
        if (core is null || IsAlwaysAwake(tab))
        {
            return;
        }

        tab.SuspendTimer ??= DispatcherQueue.CreateTimer();
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer = tab.SuspendTimer;
        timer.IsRepeating = false;
        timer.Interval = SuspendDelay;
        timer.Tick -= SuspendTimer_Tick;
        timer.Tick += SuspendTimer_Tick;
        timer.Stop();
        timer.Start();
    }

    private async void SuspendTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        BrowserTab? tab = _tabs.FirstOrDefault(t => ReferenceEquals(t.SuspendTimer, sender));
        CoreWebView2? core = tab?.WebView?.CoreWebView2;
        if (tab is null || core is null || tab == _activeTab || core.IsDocumentPlayingAudio || IsAlwaysAwake(tab))
        {
            return;
        }

        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await core.TrySuspendAsync();
        }
        catch
        {
            // Suspend is an optimization only.
        }
    }

    private void CancelSuspendAndResume(BrowserTab tab)
    {
        tab.SuspendTimer?.Stop();
        CoreWebView2? core = tab.WebView?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        if (core.IsSuspended)
        {
            core.Resume();
        }

        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
    }

    private BrowserTab? TabFromMenu(object sender) =>
        sender is MenuFlyoutItem { Tag: Guid id } ? _tabs.FirstOrDefault(t => t.Id == id) : null;

    private void TabMenuReload_Click(object sender, RoutedEventArgs e) =>
        TabFromMenu(sender)?.WebView?.CoreWebView2?.Reload();

    private async void TabMenuDuplicate_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? tab = TabFromMenu(sender);
        if (tab is not null)
        {
            await CreateAndSelectTabAsync(tab.Url);
        }
    }

    private void TabMenuClose_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? tab = TabFromMenu(sender);
        if (tab is not null)
        {
            CloseTab(tab);
        }
    }

    private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? keep = TabFromMenu(sender);
        if (keep is null)
        {
            return;
        }

        TabStrip.SelectedItem = keep;
        foreach (BrowserTab t in _tabs.Where(t => t != keep).ToList())
        {
            CloseTab(t);
        }
    }

    private void TabMenuCloseRight_Click(object sender, RoutedEventArgs e)
    {
        BrowserTab? from = TabFromMenu(sender);
        if (from is null)
        {
            return;
        }

        int index = _tabs.IndexOf(from);
        foreach (BrowserTab t in _tabs.Skip(index + 1).ToList())
        {
            CloseTab(t);
        }
    }

    private void OnPrevTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_tabs.Count <= 1 || _activeTab is null)
        {
            return;
        }

        int prev = (_tabs.IndexOf(_activeTab) - 1 + _tabs.Count) % _tabs.Count;
        TabStrip.SelectedItem = _tabs[prev];
    }

    private async void OnReopenTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_closedTabUrls.Count > 0)
        {
            await CreateAndSelectTabAsync(_closedTabUrls.Pop());
        }
    }

    /// <summary>
    /// Runs the browser's own shortcuts when a web page has focus (WebView2 raises accelerator keys
    /// as KeyDown on the control). Reload, Back and Forward are left to the page engine.
    /// </summary>
    // WebView2 doesn't pass keys to the app while a page has focus, so the page reports
    // just the browser's shortcut combos (real key presses only) and the app runs them.
    private const string PageShortcutScript = """
        (() => {
          if (window.top !== window) return;
          const keys = new Set(['t','w','l','d','f','b','h','tab','1','2','3','4','5','6','7','8','9']);
          addEventListener('keydown', (e) => {
            if (!e.isTrusted) return;
            const k = (e.key || '').toLowerCase();
            const app = (e.ctrlKey && !e.metaKey && keys.has(k)) || (e.altKey && !e.ctrlKey && k === 'd');
            if (!app) return;
            // Browser shortcuts win over the page's own handlers, like Chrome.
            e.preventDefault(); e.stopImmediatePropagation();
            try { chrome.webview.postMessage({ t: 'key', k, c: e.ctrlKey, s: e.shiftKey, a: e.altKey }); } catch (err) {}
          }, true);
        })();
        """;

    private void HookPageShortcuts(WebView2 webView)
    {
        _ = webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PageShortcutScript);
    }

    private DateTime _lastPageShortcut;

    /// <summary>Runs a shortcut reported by the active page (rate-limited so a page can't spam it).</summary>
    private void OnPageShortcut(BrowserTab tab, string k, bool ctrl, bool shift, bool alt)
    {
        if (tab != _activeTab || DateTime.UtcNow - _lastPageShortcut < TimeSpan.FromMilliseconds(120))
        {
            return;
        }

        _lastPageShortcut = DateTime.UtcNow;
        Windows.System.VirtualKey key = k switch
        {
            "tab" => Windows.System.VirtualKey.Tab,
            { Length: 1 } when k[0] is >= '1' and <= '9' => Windows.System.VirtualKey.Number1 + (k[0] - '1'),
            { Length: 1 } when k[0] is >= 'a' and <= 'z' => (Windows.System.VirtualKey)char.ToUpperInvariant(k[0]),
            _ => Windows.System.VirtualKey.None
        };

        if (key != Windows.System.VirtualKey.None)
        {
            TryRunShortcut(key, ctrl, shift, alt);
        }
    }

    private bool TryRunShortcut(Windows.System.VirtualKey key, bool ctrl, bool shift, bool alt)
    {
        switch (key)
        {
            case Windows.System.VirtualKey.T when ctrl && shift:
                if (_closedTabUrls.Count > 0)
                {
                    _ = CreateAndSelectTabAsync(_closedTabUrls.Pop());
                }

                return true;
            case Windows.System.VirtualKey.T when ctrl:
                _ = NewTabFromShortcutAsync();
                return true;
            case Windows.System.VirtualKey.W when ctrl && !shift:
                if (_activeTab is not null)
                {
                    CloseTab(_activeTab);
                }

                return true;
            case Windows.System.VirtualKey.L when ctrl:
            case Windows.System.VirtualKey.D when alt && !ctrl:
                AddressBox.Focus(FocusState.Keyboard);
                AddressBox.SelectAll();
                return true;
            case Windows.System.VirtualKey.D when ctrl && !shift:
                ToggleActiveBookmark();
                return true;
            case Windows.System.VirtualKey.F when ctrl && !shift:
                FindBar.Visibility = Visibility.Visible;
                FindBox.Focus(FocusState.Programmatic);
                FindBox.SelectAll();
                return true;
            case Windows.System.VirtualKey.B when ctrl && shift:
                ToggleBookmarksBar();
                return true;
            case Windows.System.VirtualKey.H when ctrl && !shift:
                LibraryButton.Flyout.ShowAt(LibraryButton);
                return true;
            case Windows.System.VirtualKey.Tab when ctrl:
                if (_tabs.Count > 1 && _activeTab is not null)
                {
                    int step = shift ? -1 : 1;
                    TabStrip.SelectedItem = _tabs[(_tabs.IndexOf(_activeTab) + step + _tabs.Count) % _tabs.Count];
                }

                return true;
            case >= Windows.System.VirtualKey.Number1 and <= Windows.System.VirtualKey.Number9 when ctrl && !shift && !alt:
                int n = key == Windows.System.VirtualKey.Number9 ? _tabs.Count - 1 : key - Windows.System.VirtualKey.Number1;
                if (n >= 0 && n < _tabs.Count)
                {
                    TabStrip.SelectedItem = _tabs[n];
                }

                return true;
            default:
                return false;
        }
    }

    private async Task NewTabFromShortcutAsync()
    {
        await CreateAndSelectTabAsync(NewTabPageService.NewTabUrl);
        FocusAddressBarQuietly();
        AddressBox.SelectAll();
    }

    private void OnNumberTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        int n = sender.Key - Windows.System.VirtualKey.Number1;
        if (n == 8)
        {
            n = _tabs.Count - 1; // Ctrl+9 = last tab, like Chrome
        }

        if (n >= 0 && n < _tabs.Count)
        {
            TabStrip.SelectedItem = _tabs[n];
        }
    }

    private void NavigateTab(BrowserTab tab, string rawInput)
    {
        string targetUrl = NavigationHelper.NormalizeAddressInput(rawInput);
        tab.Url = targetUrl;
        tab.HasNavigationError = false;

        if (tab.WebView?.CoreWebView2 is not null)
        {
            tab.WebView.CoreWebView2.Navigate(targetUrl);
        }
    }

    private void CloseTab(BrowserTab tab)
    {
        int index = _tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        // Last tab still standing (others may be mid-close): close the browser (or keep it for downloads).
        if (!_closingTabs.Contains(tab.Id) && _tabs.Count - _closingTabs.Count <= 1)
        {
            CloseLastTab(tab);
            return;
        }

        // Fluid close: fade and shrink the tab on the compositor (~140 ms), then remove it.
        // The neighbours then slide into the gap via the strip's reorder transition.
        if (MotionOn && !_closingTabs.Contains(tab.Id) &&
            TabStrip.ContainerFromItem(tab) is UIElement container)
        {
            _closingTabs.Add(tab.Id);
            Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(container);
            Microsoft.UI.Composition.Compositor comp = v.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.4f, 0f), new System.Numerics.Vector2(1f, 1f));
            v.CenterPoint = new System.Numerics.Vector3((float)(container.ActualSize.X / 2), (float)(container.ActualSize.Y / 2), 0);

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(140);
            var shrink = comp.CreateVector3KeyFrameAnimation();
            shrink.InsertKeyFrame(1f, new System.Numerics.Vector3(0.88f, 0.88f, 1f), ease);
            shrink.Duration = TimeSpan.FromMilliseconds(140);

            Microsoft.UI.Composition.CompositionScopedBatch batch = comp.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            v.StartAnimation("Opacity", fade);
            v.StartAnimation("Scale", shrink);
            batch.End();
            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                RemoveTabNow(tab);
                // The container may be reused for another tab: restore it.
                v.StopAnimation("Opacity");
                v.StopAnimation("Scale");
                v.Opacity = 1f;
                v.Scale = System.Numerics.Vector3.One;
                _closingTabs.Remove(tab.Id);
            });
            return;
        }

        if (_closingTabs.Contains(tab.Id))
        {
            return; // already closing (double-click on ✕)
        }

        RemoveTabNow(tab);
    }

    private readonly HashSet<Guid> _closingTabs = new();

    /// <summary>Quick opacity fade-in of the newly shown page (compositor only; no movement, no layout).</summary>
    private void FadeInPage(UIElement page)
    {
        if (!MotionOn)
        {
            return;
        }

        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(page);
        var fade = v.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0.35f);
        fade.InsertKeyFrame(1f, 1f, v.Compositor.CreateCubicBezierEasingFunction(
            new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0f, 1f)));
        fade.Duration = TimeSpan.FromMilliseconds(110);
        v.StartAnimation("Opacity", fade);
    }

    // ---- Auto-hide toolbar on scroll ----

    private bool _chromeHidden;
    private GridLength _toolbarRowHeight, _bookmarksRowHeight;

    private void OnPageScroll(BrowserTab tab, int direction)
    {
        // Keep the toolbar (and its download progress) visible while a download is running.
        if (direction > 0 && AllDownloads.Any(d => d.IsInProgress))
        {
            return;
        }

        if (tab != _activeTab || _pageFullScreen || !_settingsService.Current.AutoHideToolbar ||
            AddressBox.FocusState != FocusState.Unfocused || SuggestionsPopup.IsOpen)
        {
            return;
        }

        SetChromeHidden(direction > 0);
    }

    private void TabRow_PointerEntered(object sender, PointerRoutedEventArgs e) => SetChromeHidden(false);

    /// <summary>
    /// Seamless auto-hide. While animating, the toolbar and bookmarks bar float over the top of the
    /// page area and the page glides up/down underneath them in step with their fade, all on the
    /// compositor. Their rows are collapsed/restored in the same frame the page is offset to match,
    /// so the page never jumps and is resized only once.
    /// </summary>
    private void SetChromeHidden(bool hide)
    {
        if (hide == _chromeHidden || _pageFullScreen)
        {
            return;
        }

        _chromeHidden = hide;
        int version = ++_chromeAnimVersion;
        RowDefinitionCollection rows = RootGrid.RowDefinitions;

        if (!MotionOn)
        {
            if (hide)
            {
                _toolbarRowHeight = rows[1].Height;
                _bookmarksRowHeight = rows[2].Height;
                rows[1].Height = new GridLength(0);
                rows[2].Height = new GridLength(0);
            }
            else
            {
                rows[1].Height = _toolbarRowHeight;
                rows[2].Height = _bookmarksRowHeight;
            }

            return;
        }

        Microsoft.UI.Composition.Visual page = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(WebViewContainer);
        Microsoft.UI.Composition.Compositor comp = page.Compositor;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(WebViewContainer, true);
        var ease = comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.4f, 0f), new System.Numerics.Vector2(0.2f, 1f));
        TimeSpan duration = TimeSpan.FromMilliseconds(hide ? 260 : 280);

        if (hide)
        {
            float h = (float)(ToolbarRow.ActualHeight + (BookmarksBar.Visibility == Visibility.Visible ? BookmarksBar.ActualHeight : 0));
            _chromeLift = h;
            _toolbarRowHeight = rows[1].Height;
            _bookmarksRowHeight = rows[2].Height;

            // Same frame: bars float over the page, rows collapse, page offset down by h -> nothing moves yet.
            FloatChromeOverPage(true);
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);

            Microsoft.UI.Composition.CompositionScopedBatch batch = comp.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            var glide = comp.CreateVector3KeyFrameAnimation();
            glide.InsertKeyFrame(0f, new System.Numerics.Vector3(0, h, 0));
            glide.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, ease);
            glide.Duration = duration;
            page.StartAnimation("Translation", glide);
            AnimateChromeBars(comp, ease, duration, show: false);
            batch.End();
            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (version == _chromeAnimVersion)
                {
                    ToolbarRow.Visibility = Visibility.Collapsed;
                    BookmarksBarHiddenByScroll(true);
                }
            });
        }
        else
        {
            float h = _chromeLift > 0 ? _chromeLift : (float)ToolbarRow.ActualHeight;
            ToolbarRow.Visibility = Visibility.Visible;
            BookmarksBarHiddenByScroll(false);
            FloatChromeOverPage(true);

            Microsoft.UI.Composition.CompositionScopedBatch batch = comp.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            var glide = comp.CreateVector3KeyFrameAnimation();
            glide.InsertKeyFrame(0f, System.Numerics.Vector3.Zero);
            glide.InsertKeyFrame(1f, new System.Numerics.Vector3(0, h, 0), ease);
            glide.Duration = duration;
            page.StartAnimation("Translation", glide);
            AnimateChromeBars(comp, ease, duration, show: true);
            batch.End();
            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (version != _chromeAnimVersion)
                {
                    return;
                }

                // Same frame: bars back in their rows, rows restored, page offset cleared -> nothing moves.
                FloatChromeOverPage(false);
                rows[1].Height = _toolbarRowHeight;
                rows[2].Height = _bookmarksRowHeight;
                page.StopAnimation("Translation");
                page.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
            });
        }
    }

    private int _chromeAnimVersion;
    private float _chromeLift;
    private bool _bookmarksHiddenByScroll;

    private void BookmarksBarHiddenByScroll(bool hidden)
    {
        if (hidden)
        {
            if (BookmarksBar.Visibility == Visibility.Visible)
            {
                _bookmarksHiddenByScroll = true;
                BookmarksBar.Visibility = Visibility.Collapsed;
            }
        }
        else if (_bookmarksHiddenByScroll)
        {
            _bookmarksHiddenByScroll = false;
            BookmarksBar.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Moves the bars between their own rows and a floating layer on top of the page area.</summary>
    private void FloatChromeOverPage(bool floating)
    {
        if (floating)
        {
            double toolbarH = _toolbarRowHeight.IsAbsolute && _toolbarRowHeight.Value > 0 ? _toolbarRowHeight.Value : 42;
            Grid.SetRow(ToolbarRow, 5);
            ToolbarRow.VerticalAlignment = VerticalAlignment.Top;
            ToolbarRow.Height = toolbarH;
            ToolbarRow.Background = (Brush)Application.Current.Resources["FsCharcoalBaseBrush"]; // opaque over the page
            Canvas.SetZIndex(ToolbarRow, 50);
            Grid.SetRow(BookmarksBar, 5);
            BookmarksBar.VerticalAlignment = VerticalAlignment.Top;
            BookmarksBar.Margin = new Thickness(0, toolbarH, 0, 0);
            Canvas.SetZIndex(BookmarksBar, 50);
        }
        else
        {
            Grid.SetRow(ToolbarRow, 1);
            ToolbarRow.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            ToolbarRow.ClearValue(FrameworkElement.HeightProperty);
            ToolbarRow.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Canvas.SetZIndex(ToolbarRow, 0);
            Grid.SetRow(BookmarksBar, 2);
            BookmarksBar.ClearValue(FrameworkElement.VerticalAlignmentProperty);
            BookmarksBar.Margin = new Thickness(0);
            Canvas.SetZIndex(BookmarksBar, 0);
        }
    }

    /// <summary>The bars' soft fade-up (hide) / fade-down (show), bookmarks bar leading on hide.</summary>
    private void AnimateChromeBars(Microsoft.UI.Composition.Compositor comp, Microsoft.UI.Composition.CompositionEasingFunction ease,
        TimeSpan duration, bool show)
    {
        UIElement[] parts = show ? new UIElement[] { ToolbarRow, BookmarksBar } : new UIElement[] { BookmarksBar, ToolbarRow };
        const float lift = -10f;
        for (int i = 0; i < parts.Length; i++)
        {
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(parts[i], true);
            Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(parts[i]);
            TimeSpan delay = TimeSpan.FromMilliseconds(i * 40);

            var move = comp.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(0f, new System.Numerics.Vector3(0, show ? lift : 0, 0));
            move.InsertKeyFrame(1f, new System.Numerics.Vector3(0, show ? 0 : lift, 0), ease);
            move.Duration = duration;
            move.DelayTime = delay;
            move.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, show ? 0f : 1f);
            fade.InsertKeyFrame(1f, show ? 1f : 0f, ease);
            fade.Duration = duration;
            fade.DelayTime = delay;
            fade.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;

            v.StartAnimation("Translation", move);
            v.StartAnimation("Opacity", fade);
        }
    }

    private bool _quietOmniFocus;

    /// <summary>New tab: put the cursor in the address bar without popping the suggestions open.</summary>
    private void FocusAddressBarQuietly()
    {
        _quietOmniFocus = AddressBox.FocusState == FocusState.Unfocused; // GotFocus will consume it
        AddressBox.Focus(FocusState.Programmatic);
        SuggestionsPopup.IsOpen = false;
    }

    // Sign-in pages are steps on the way to a site, not destinations.
    private static bool IsSignInHost(string host) =>
        host.StartsWith("accounts.", StringComparison.OrdinalIgnoreCase) ||
        host.StartsWith("login.", StringComparison.OrdinalIgnoreCase) ||
        host.StartsWith("auth.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes a site from the New Tab tiles (remembered). Visiting it again does not bring it back.</summary>
    private void HideNewTabSite(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return;
        }

        List<string> hidden = _settingsService.Current.HiddenNewTabHosts;
        if (!hidden.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            hidden.Add(host);
            if (hidden.Count > 200)
            {
                hidden.RemoveAt(0);
            }

            _settingsService.Save();
        }
    }

    /// <summary>New Tab page with the 8 most recently visited sites (one tile per site).</summary>
    private string BuildNewTabHtml()
    {
        var tiles = new List<NewTabTile>();
        var seen = new HashSet<string>(_settingsService.Current.HiddenNewTabHosts, StringComparer.OrdinalIgnoreCase);
        foreach (Models.HistoryEntry e in _history.Entries)
        {
            if (!Uri.TryCreate(e.Url, UriKind.Absolute, out Uri? u) || IsSignInHost(u.Host) || !seen.Add(u.Host))
            {
                continue;
            }

            // Link to the site itself rather than a deep page, like Chrome's shortcuts.
            tiles.Add(new NewTabTile(e.Title, u.GetLeftPart(UriPartial.Authority) + "/"));
            if (tiles.Count == 8)
            {
                break;
            }
        }

        return NewTabPageService.BuildHtml(tiles);
    }

    /// <summary>
    /// Closing the last tab closes the browser, like Chrome/Edge. If downloads are still running,
    /// the window stays open on a New Tab page with the downloads panel shown, so nothing is cut off.
    /// </summary>
    private void CloseLastTab(BrowserTab tab)
    {
        if (AllDownloads.Any(d => d.IsInProgress))
        {
            tab.Url = NewTabPageService.NewTabUrl;
            tab.Title = "New Tab";
            tab.WebView?.CoreWebView2?.NavigateToString(BuildNewTabHtml());
            ShowDownloadsFlyout();
            return;
        }

        Close();
    }

    private void RemoveTabNow(BrowserTab tab)
    {
        int index = _tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        if (_tabs.Count == 1)
        {
            CloseLastTab(tab);
            return;
        }

        bool wasActive = tab == _activeTab;
        if (!string.IsNullOrEmpty(tab.Url) &&
            !string.Equals(tab.Url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
        {
            _closedTabUrls.Push(tab.Url);
        }

        tab.SuspendTimer?.Stop();
        double closedWidth = tab.TabWidth;
        _tabs.RemoveAt(index);
        DisposeTabWebView(tab);
        UpdateNewTabButtonState();
        SlideNewTabButton(closedWidth + 3);

        if (wasActive)
        {
            int nextIndex = Math.Min(index, _tabs.Count - 1);
            TabStrip.SelectedItem = _tabs[nextIndex];
        }
    }

    private void UpdateNewTabButtonState()
    {
        bool canAdd = _tabs.Count < MaxTabs;
        NewTabButton.IsEnabled = canAdd;
        NewTabButton.Visibility = canAdd ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabWidths(RootGrid.ActualWidth);
    }

    private void UpdateTabWidths(double rootWidth)
    {
        if (_tabs.Count == 0 || rootWidth <= 0)
        {
            return;
        }

        double plusReserve = _tabs.Count < MaxTabs ? 44 : 12;
        double available = rootWidth - RightInsetColumn.Width.Value - 48 - plusReserve;
        TabStrip.MaxWidth = Math.Max(180, available);
        double perTab = Math.Floor((available - Math.Max(0, _tabs.Count - 1) * 3 - 4) / _tabs.Count);
        _tabTargetWidth = Math.Clamp(perTab, 80, 168);

        // Layout is set once (no per-frame Width animation); motion runs on GPU transforms.
        foreach (BrowserTab tab in _tabs)
        {
            tab.TabWidth = _tabTargetWidth;
        }

        QueueTabPillUpdate();
    }

    private double _tabTargetWidth = 168;

    /// <summary>
    /// Slides the "+" button from where it used to be to its new place using a
    /// RenderTransform (no layout cost), with an Apple-style ease-out.
    /// </summary>
    private void SlideNewTabButton(double fromOffset)
    {
        if (!MotionOn || Math.Abs(fromOffset) < 1)
        {
            return;
        }

        SpringTranslate(NewTabButton, new System.Numerics.Vector3((float)fromOffset, 0, 0), 0.72f, 45);
    }

    // ---- Spring physics (Composition, runs on the GPU/compositor thread) ----

    /// <summary>Slides an element's Translation from <paramref name="from"/> to zero with a simple ease-out (no bounce).</summary>
    private static void SpringTranslate(UIElement element, System.Numerics.Vector3 from, float damping, double periodMs)
    {
        _ = damping;
        _ = periodMs;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        Microsoft.UI.Composition.Visual visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(element);
        Microsoft.UI.Composition.Compositor comp = visual.Compositor;
        var slide = comp.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0f, from);
        slide.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, comp.CreateCubicBezierEasingFunction(
            new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0f, 1f)));
        slide.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Translation", slide);
    }

    // ---- Living Glow: the chrome takes the active site's color ----

    private static readonly Windows.UI.Color DefaultAccent = Windows.UI.Color.FromArgb(255, 10, 132, 255);
    private readonly SolidColorBrush _siteBrush = new(DefaultAccent);
    private readonly SolidColorBrush _pillEdgeBrush = new(Windows.UI.Color.FromArgb(115, 10, 132, 255));
    private readonly SolidColorBrush _siteRingBrush = new(Windows.UI.Color.FromArgb(150, 10, 132, 255));
    private readonly GradientStop _hueTop = new() { Color = Windows.UI.Color.FromArgb(0, 10, 132, 255), Offset = 0.55 };
    private readonly GradientStop _hueBottom = new() { Color = Windows.UI.Color.FromArgb(66, 10, 132, 255), Offset = 1 };

    private void InitSiteVisuals()
    {
        TabBar.Background = _siteBrush;
        TabPillSurface.BorderBrush = _pillEdgeBrush;
        var hue = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        hue.GradientStops.Add(_hueTop);
        hue.GradientStops.Add(_hueBottom);
        TabHue.Background = hue;

        // Immersive chrome tint: strongest under the tabs, fading toward the page.
        var tint = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0.35, 1) };
        tint.GradientStops.Add(_chromeTop);
        tint.GradientStops.Add(_chromeBottom);
        ChromeTint.Background = tint;
    }

    private readonly GradientStop _chromeTop = new() { Color = Windows.UI.Color.FromArgb(40, 10, 132, 255), Offset = 0 };
    private readonly GradientStop _chromeBottom = new() { Color = Windows.UI.Color.FromArgb(10, 10, 132, 255), Offset = 1 };

    private void ApplySiteColor(Windows.UI.Color c, bool animate)
    {
        Windows.UI.Color hueBottom = Windows.UI.Color.FromArgb(66, c.R, c.G, c.B);
        Windows.UI.Color hueTop = Windows.UI.Color.FromArgb(0, c.R, c.G, c.B);
        _pillEdgeBrush.Color = Windows.UI.Color.FromArgb(115, c.R, c.G, c.B); // colored glass outline
        _siteRingBrush.Color = Windows.UI.Color.FromArgb(150, c.R, c.G, c.B);

        Windows.UI.Color chromeTop = Windows.UI.Color.FromArgb(40, c.R, c.G, c.B);
        Windows.UI.Color chromeBottom = Windows.UI.Color.FromArgb(10, c.R, c.G, c.B);

        if (!animate || !MotionOn)
        {
            _siteBrush.Color = c;
            _hueBottom.Color = hueBottom;
            _hueTop.Color = hueTop;
            _chromeTop.Color = chromeTop;
            _chromeBottom.Color = chromeBottom;
            return;
        }

        var sb = new Storyboard();
        void Add(DependencyObject target, Windows.UI.Color to)
        {
            var a = new ColorAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(420)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, "Color");
            sb.Children.Add(a);
        }

        Add(_siteBrush, c);
        Add(_hueBottom, hueBottom);
        Add(_hueTop, hueTop);
        Add(_chromeTop, chromeTop);
        Add(_chromeBottom, chromeBottom);
        sb.Begin();
    }

    /// <summary>Reads the favicon once and returns its dominant saturated color (cheap: 16x16 sample).</summary>
    private static async Task<Windows.UI.Color> ExtractAccentAsync(byte[] png)
    {
        try
        {
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(new MemoryStream(png).AsRandomAccessStream());
            var transform = new Windows.Graphics.Imaging.BitmapTransform { ScaledWidth = 16, ScaledHeight = 16 };
            var data = await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                transform,
                Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            byte[] px = data.DetachPixelData();

            // Bucket pixels by hue and keep the strongest bucket. Averaging all hues turns
            // multicolor logos (Google: blue/red/yellow/green) into a muddy olive.
            const int Bins = 12;
            var weight = new double[Bins];
            var sumR = new double[Bins];
            var sumG = new double[Bins];
            var sumB = new double[Bins];
            double total = 0;
            for (int i = 0; i + 3 < px.Length; i += 4)
            {
                if (px[i + 3] < 128)
                {
                    continue;
                }

                double bl = px[i], gr = px[i + 1], rd = px[i + 2];
                double max = Math.Max(rd, Math.Max(gr, bl));
                double min = Math.Min(rd, Math.Min(gr, bl));
                if (max < 64)
                {
                    continue;
                }

                double sat = (max - min) / max;
                if (sat < 0.3)
                {
                    continue;
                }

                double delta = max - min;
                double hue = max == rd ? (gr - bl) / delta % 6
                           : max == gr ? (bl - rd) / delta + 2
                           : (rd - gr) / delta + 4;
                hue = (hue * 60 + 360) % 360;
                int bin = (int)(hue / (360.0 / Bins)) % Bins;

                double w = sat * sat * (max / 255.0);
                weight[bin] += w;
                sumR[bin] += rd * w;
                sumG[bin] += gr * w;
                sumB[bin] += bl * w;
                total += w;
            }

            if (total <= 0)
            {
                return DefaultAccent;
            }

            int best = 0;
            for (int k = 1; k < Bins; k++)
            {
                if (weight[k] > weight[best])
                {
                    best = k;
                }
            }

            // No clear winner (multicolor logo): keep the neutral default instead of guessing.
            if (weight[best] / total < 0.45)
            {
                return DefaultAccent;
            }

            double r = sumR[best] / weight[best];
            double g = sumG[best] / weight[best];
            double b = sumB[best] / weight[best];
            double top = Math.Max(r, Math.Max(g, b));
            double scale = top > 0 ? 235.0 / top : 1; // keep the glow bright on dark chrome
            byte C(double v) => (byte)Math.Clamp(v * scale, 0, 255);
            return Windows.UI.Color.FromArgb(255, C(r), C(g), C(b));
        }
        catch
        {
            return DefaultAccent;
        }
    }

    private bool _sweepRunning;

    /// <summary>Loading shown as a light sweep along the active tab's glow bar (compositor-driven, no layout).</summary>
    private void SetSweep(bool on)
    {
        if (on == _sweepRunning)
        {
            return;
        }

        _sweepRunning = on;
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TabSweep);
        if (!on || !MotionOn)
        {
            v.StopAnimation("Translation");
            TabSweep.Opacity = 0;
            return;
        }

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(TabSweep, true);
        float travel = (float)Math.Max(48, TabPill.Width - 24 - 48);
        var anim = v.Compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(0, new System.Numerics.Vector3(0, 0, 0));
        anim.InsertKeyFrame(1, new System.Numerics.Vector3(travel, 0, 0),
            v.Compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.4f, 0), new System.Numerics.Vector2(0.2f, 1)));
        anim.Duration = TimeSpan.FromMilliseconds(1000);
        anim.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        TabSweep.Opacity = 1;
        v.StartAnimation("Translation", anim);
    }

    private bool _pillPlaced;
    private int _pillRetries;

    /// <summary>Glides the selection pill to the active tab with an elastic spring.</summary>
    private void UpdateTabPill()
    {
        if (_activeTab is null)
        {
            TabPill.Opacity = 0;
            _pillPlaced = false;
            return;
        }

        if (TabStrip.ContainerFromItem(_activeTab) is not FrameworkElement container || container.ActualWidth <= 0)
        {
            // New tab not laid out yet: try again right after the next layout pass.
            if (_pillRetries++ < 20)
            {
                void OnLayout(object? s, object a)
                {
                    TabStrip.LayoutUpdated -= OnLayout;
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTabPill);
                }

                TabStrip.LayoutUpdated += OnLayout;
                TabStrip.InvalidateMeasure();
            }

            return;
        }

        _pillRetries = 0;
        // Measure against the (static) tab strip, not the pill: the pill's own Translation would feed back in.
        // Measure relative to the pill's own parent grid (minus its column offset) so any margin or
        // padding on the tab strip cannot shift the pill off its tab.
        var parent = (Grid)TabPill.Parent;
        double colX = parent.ColumnDefinitions[0].ActualWidth;
        double x = Math.Max(0, container.TransformToVisual(parent).TransformPoint(new Windows.Foundation.Point(0, 0)).X - colX);
        double width = Math.Max(0, container.ActualWidth);
        ScheduleTabPillVerify(x, container.ActualWidth);

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(TabPill, true);
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TabPill);

        void Place()
        {
            TabPill.Width = width;
            v.StopAnimation("Translation");
            v.Properties.InsertVector3("Translation", new System.Numerics.Vector3((float)x, 0, 0));
            _pillX = x;
            _pillW = width;
        }

        _pillFade?.Stop();
        _pillFade = null;

        if (!_pillPlaced || !MotionOn)
        {
            _pillPlaced = true;
            Place();
            TabPill.Opacity = 1;
            return;
        }

        // Smooth glide. All tabs share one width, so only the position changes; the animation is
        // purely visual and always ends with an exact Place().
        TabPill.Opacity = 1;
        TabPill.Width = width;
        Microsoft.UI.Composition.Compositor comp = v.Compositor;
        var ease = comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.22f, 1f), new System.Numerics.Vector2(0.36f, 1f));
        var slide = comp.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(190);
        slide.InsertKeyFrame(1f, new System.Numerics.Vector3((float)x, 0, 0), ease);
        Microsoft.UI.Composition.CompositionScopedBatch batch = comp.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        v.StartAnimation("Translation", slide);
        batch.End();
        double fx = x, fw = width;
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            // Re-measure: layout may have changed while gliding.
            if (_activeTab is not null && TabStrip.ContainerFromItem(_activeTab) is FrameworkElement c && c.ActualWidth > 0)
            {
                fx = Math.Max(0, c.TransformToVisual(parent).TransformPoint(new Windows.Foundation.Point(0, 0)).X - colX);
                fw = c.ActualWidth;
            }

            TabPill.Width = fw;
            v.Properties.InsertVector3("Translation", new System.Numerics.Vector3((float)fx, 0, 0));
            _pillX = fx;
            _pillW = fw;
        });
    }

    private double _pillX, _pillW;

    /// <summary>Page content slides in from the side of the tab that was chosen (GPU translation, no layout).</summary>
    private void SlidePage(int direction)
    {
        if (!MotionOn)
        {
            return;
        }

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(WebViewContainer, true);
        Microsoft.UI.Composition.Visual pv = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(WebViewContainer);
        Microsoft.UI.Composition.Compositor comp = pv.Compositor;
        var ease = comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.22f, 1f), new System.Numerics.Vector2(0.36f, 1f));
        var anim = comp.CreateVector3KeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(260);
        anim.InsertKeyFrame(0f, new System.Numerics.Vector3(direction * 48f, 0, 0));
        anim.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, ease);
        pv.StartAnimation("Translation", anim);
    }
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _pillFade;

    /// <summary>After layout settles (tab widths change a moment after resize), snap the pill if it is off its tab.</summary>
    private void ScheduleTabPillVerify(double appliedX, double appliedWidth)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(350);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_activeTab is null || TabStrip.ContainerFromItem(_activeTab) is not FrameworkElement c || c.ActualWidth <= 0)
            {
                return;
            }

            var parent = (Grid)TabPill.Parent;
            double x = Math.Max(0, c.TransformToVisual(parent).TransformPoint(new Windows.Foundation.Point(0, 0)).X
                                   - parent.ColumnDefinitions[0].ActualWidth);
            if (Math.Abs(x - appliedX) > 1 || Math.Abs(c.ActualWidth - appliedWidth) > 1)
            {
                TabPill.Width = c.ActualWidth;
                Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TabPill);
                v.StopAnimation("Translation");
                v.Properties.InsertVector3("Translation", new System.Numerics.Vector3((float)x, 0, 0));
            }
        };
        timer.Start();
    }

    private void QueueTabPillUpdate()
    {
        _pillRetries = 0;
        // Normal priority: at Low the glide waited behind page work and started late.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, UpdateTabPill);
    }

    /// <summary>Starts the pill glide in the same frame as the click when the tab is already laid out.</summary>
    private void UpdateTabPillNow()
    {
        _pillRetries = 0;
        UpdateTabPill();
    }

    private void SpringPaneIn(FrameworkElement pane)
    {
        if (!MotionOn)
        {
            return;
        }

        pane.Opacity = 0;
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(pane);
        var fade = v.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(220);
        v.StartAnimation("Opacity", fade);
        pane.Opacity = 1;
        SpringTranslate(pane, new System.Numerics.Vector3(0, 14, 0), 0.7f, 50);
    }

    private void DisposeTabWebView(BrowserTab tab)
    {
        if (tab.WebView is null)
        {
            return;
        }

        WebViewContainer.Children.Remove(tab.WebView);
        tab.WebView.Close();
        tab.WebView = null;
    }

    private void TabItemGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid tabGrid || tabGrid.Tag is not null || !MotionOn)
        {
            return;
        }

        tabGrid.Tag = true;

        // Simple fade-in on the compositor thread. The element itself stays fully visible and
        // clickable, so a new tab can be clicked immediately.
        Microsoft.UI.Composition.Visual visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(tabGrid);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, visual.Compositor.CreateCubicBezierEasingFunction(
            new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0f, 1f)));
        fade.Duration = TimeSpan.FromMilliseconds(150);
        visual.StartAnimation("Opacity", fade);
    }

    /// <summary>
    /// Activate on mouse-down (like Chrome/Edge) instead of on release, so a tiny drag during
    /// the click can no longer swallow it. Middle-click closes the tab.
    /// </summary>
    private void TabItem_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BrowserTab tab } element)
        {
            return;
        }

        Microsoft.UI.Input.PointerPointProperties props = e.GetCurrentPoint(element).Properties;
        if (props.IsMiddleButtonPressed)
        {
            e.Handled = true;
            CloseTab(tab);
            return;
        }

        if (props.IsLeftButtonPressed && !ReferenceEquals(TabStrip.SelectedItem, tab))
        {
            TabStrip.SelectedItem = tab;
        }
    }

    private void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabStrip.SelectedItem is BrowserTab selected)
        {
            SwitchActiveTab(selected);
        }
    }

    private async void NewTabButton_Click(object sender, RoutedEventArgs e)
    {
        await CreateAndSelectTabAsync(NewTabPageService.NewTabUrl);
        FocusAddressBarQuietly();
        AddressBox.SelectAll();
    }

    private void CloseTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid tabId })
        {
            BrowserTab? tab = _tabs.FirstOrDefault(t => t.Id == tabId);
            if (tab is not null)
            {
                CloseTab(tab);
            }
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        _activeTab?.WebView?.CoreWebView2?.GoBack();
    }

    private void ForwardButton_Click(object sender, RoutedEventArgs e)
    {
        _activeTab?.WebView?.CoreWebView2?.GoForward();
    }

    private void ReloadStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView?.CoreWebView2 is null)
        {
            return;
        }

        if (_activeTab.IsLoading)
        {
            _activeTab.WebView.CoreWebView2.Stop();
        }
        else
        {
            _activeTab.WebView.CoreWebView2.Reload();
        }
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is not null)
        {
            NavigateTab(_activeTab, NavigationHelper.CurrentHomeUrl);
        }
    }

    private void RetryNavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab is null)
        {
            return;
        }

        string retryUrl = string.IsNullOrWhiteSpace(_activeTab.FailedUrl)
            ? _activeTab.Url
            : _activeTab.FailedUrl;
        NavigateTab(_activeTab, retryUrl);
    }

    private void PositionSuggestionsPopup()
    {
        // Sits flush under the bar so the two read as one panel.
        SuggestionsPopup.HorizontalOffset = 0;
        SuggestionsPopup.VerticalOffset = -1;
        SuggestionsBorder.Width = AddressBarBorder.ActualWidth;
    }

    // ---- Address bar look: rest / hover / focused / open (merged with the dropdown) ----

    private static readonly SolidColorBrush OmniRestBg = new(Windows.UI.Color.FromArgb(255, 0x1C, 0x1E, 0x23));
    private static readonly SolidColorBrush OmniHoverBg = new(Windows.UI.Color.FromArgb(255, 0x23, 0x26, 0x2C));
    private static readonly SolidColorBrush OmniOpenBg = new(Windows.UI.Color.FromArgb(255, 0x24, 0x27, 0x2D));
    private static readonly SolidColorBrush OmniOpenEdge = new(Windows.UI.Color.FromArgb(255, 0x2F, 0x33, 0x3A));
    private static readonly SolidColorBrush OmniNoEdge = new(Microsoft.UI.Colors.Transparent);
    private bool _omniHover;
    private bool _omniHooked;

    private void HookOmniboxPopup()
    {
        if (_omniHooked)
        {
            return;
        }

        _omniHooked = true;
        SuggestionsPopup.Opened += (_, _) =>
        {
            ApplyOmniboxLook();
            SlideDownSuggestions();
        };
        SuggestionsPopup.Closed += (_, _) => ApplyOmniboxLook();
    }

    private void ApplyOmniboxLook()
    {
        bool focused = AddressBox.FocusState != FocusState.Unfocused;
        bool open = SuggestionsPopup.IsOpen;

        // While editing, the box shows the full address, so the chip shows just the lock.
        SiteChipText.Opacity = focused ? 0 : 1;
        SiteChipText.Width = focused ? 0 : double.NaN;
        if (focused && open)
        {
            AddressBarBorder.CornerRadius = new CornerRadius(12, 12, 0, 0);
            AddressBarBorder.Background = OmniOpenBg;
            AddressBarBorder.BorderBrush = OmniOpenEdge;
            AddressBarBorder.BorderThickness = new Thickness(1, 1, 1, 0);
        }
        else if (focused)
        {
            AddressBarBorder.CornerRadius = new CornerRadius(16);
            AddressBarBorder.Background = OmniOpenBg;
            AddressBarBorder.BorderBrush = _siteBrush;
            AddressBarBorder.BorderThickness = new Thickness(1);
        }
        else
        {
            AddressBarBorder.CornerRadius = new CornerRadius(16);
            AddressBarBorder.Background = _omniHover ? OmniHoverBg : OmniRestBg;
            AddressBarBorder.BorderBrush = OmniNoEdge;
            AddressBarBorder.BorderThickness = new Thickness(1);
        }
    }

    /// <summary>Suggestions slide down from under the bar (compositor-driven, 200 ms, no bounce).</summary>
    private void SlideDownSuggestions()
    {
        if (!MotionOn)
        {
            return;
        }

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(SuggestionsBorder, true);
        Microsoft.UI.Composition.Visual v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SuggestionsBorder);
        Microsoft.UI.Composition.Compositor comp = v.Compositor;
        var ease = comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0f, 1f));

        var slide = comp.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0f, new System.Numerics.Vector3(0, -8, 0));
        slide.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, ease);
        slide.Duration = TimeSpan.FromMilliseconds(200);
        v.StartAnimation("Translation", slide);

        var fade = comp.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(140);
        v.StartAnimation("Opacity", fade);
    }

    private void AddressBar_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _omniHover = true;
        ApplyOmniboxLook();
    }

    private void AddressBar_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _omniHover = false;
        ApplyOmniboxLook();
    }

    /// <summary>Esc: put back the page's address and close the list (Chrome/Edge behaviour).</summary>
    private void RevertOmnibox()
    {
        SuggestionsPopup.IsOpen = false;
        _suppressSuggestionFetch = true;
        string url = _activeTab?.Url ?? string.Empty;
        AddressBox.Text = string.Equals(url, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase) ? string.Empty : url;
        AddressBox.SelectAll();
        _suppressSuggestionFetch = false;
    }

    /// <summary>
    /// The TextBox's built-in clear button appears on focus and is taller than the address bar,
    /// which shifted the text. Shrink it to nothing so focusing never changes the layout.
    /// </summary>
    private void AddressBox_Loaded(object sender, RoutedEventArgs e)
    {
        static DependencyObject? Find(DependencyObject root, string name)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement { Name: var nm } && nm == name)
                {
                    return child;
                }

                if (Find(child, name) is DependencyObject hit)
                {
                    return hit;
                }
            }

            return null;
        }

        // Right-clicking the unfocused bar: focus it and highlight the whole address (like Chrome/Edge)
        // so Copy/Cut act on something visible.
        AddressBox.ContextRequested += (_, _) =>
        {
            if (AddressBox.FocusState == FocusState.Unfocused)
            {
                AddressBox.Focus(FocusState.Programmatic);
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (AddressBox.SelectionLength == 0)
                {
                    AddressBox.SelectAll();
                }
            });
        };

        if (Find(AddressBox, "DeleteButton") is Button clear)
        {
            clear.Width = 0;
            clear.MinWidth = 0;
            clear.Height = 0;
            clear.Margin = new Thickness(0);
            clear.Padding = new Thickness(0);
        }
    }

    private void AddressBox_GotFocus(object sender, RoutedEventArgs e)
    {
        SetChromeHidden(false); // Ctrl+L etc. always brings the toolbar back
        AddressBox.PlaceholderText = string.Empty; // clean field while typing, like Chrome
        UrlDisplay.Visibility = Visibility.Collapsed;
        AddressBox.Opacity = 1;

        // Show recents only when the user clicks or tabs into the box. A new tab focuses it in
        // code (so you can type right away) and should not pop the list open.
        if (!_quietOmniFocus)
        {
            ShowRecentOmnibox();
        }

        _quietOmniFocus = false;
        AddressBox.SelectAll();
        HookOmniboxPopup();
        ApplyOmniboxLook();
    }

    private async void AddressBox_LostFocus(object sender, RoutedEventArgs e)
    {
        AddressBox.PlaceholderText = "Search or enter web address";
        UpdateUrlDisplay();
        ApplyOmniboxLook();

        await Task.Delay(140);
        if (AddressBox.FocusState == FocusState.Unfocused)
        {
            SuggestionsPopup.IsOpen = false;
        }
    }

    private void BookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleActiveBookmark();
    }

    private void ToggleActiveBookmark()
    {
        if (_activeTab is null)
        {
            return;
        }

        _bookmarkService.ToggleBookmark(_activeTab.Title, _activeTab.Url);
        UpdateBookmarkIndicator(_activeTab.Url);
    }

    private void BookmarkChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url } && _activeTab is not null)
        {
            NavigateTab(_activeTab, url);
        }
    }

    private void RemoveBookmarkMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: BookmarkItem item })
        {
            _bookmarkService.RemoveBookmark(item);
            UpdateBookmarkIndicator(_activeTab?.Url);
        }
    }

    private void ToggleBookmarksBarButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleBookmarksBar();
    }

    private void ToggleBookmarksBar()
    {
        BookmarksBar.Visibility = BookmarksBar.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        _settingsService.Current.ShowBookmarksBar = BookmarksBar.Visibility == Visibility.Visible;
        _settingsService.Save();
    }

    private void ApplySettings()
    {
        AppSettings s = _settingsService.Current;
        NavigationHelper.Configure(s.HomeUrl, s.SearchEngine);
        BookmarksBar.Visibility = s.ShowBookmarksBar ? Visibility.Visible : Visibility.Collapsed;
        UpdateNewTabButtonState();
    }

    private void SettingsFlyout_Opening(object? sender, object e)
    {
        AppSettings s = _settingsService.Current;
        SettingsHomeUrlBox.Text = s.HomeUrl;
        SettingsBookmarksToggle.IsOn = s.ShowBookmarksBar;
        SettingsAdGuardToggle.IsOn = s.AdGuardDnsEnabled;
        SettingsRestoreToggle.IsOn = s.RestoreSession;
        SettingsSuggestToggle.IsOn = s.SearchSuggestionsEnabled;
        SettingsHttpsOnlyToggle.IsOn = s.HttpsOnly;
        SettingsFastToggle.IsOn = s.FastDownloads;
        SettingsMediaToggle.IsOn = s.MediaDetection;
        foreach (object item in SettingsConnectionsCombo.Items)
        {
            if (item is ComboBoxItem cn && cn.Tag as string == s.DownloadConnections.ToString())
            {
                SettingsConnectionsCombo.SelectedItem = cn;
                break;
            }
        }
        foreach (object item in SettingsAwakeCombo.Items)
        {
            if (item is ComboBoxItem aw && aw.Tag as string == s.AwakeTabLimit.ToString())
            {
                SettingsAwakeCombo.SelectedItem = aw;
                break;
            }
        }

        SettingsStrictToggle.IsOn = s.StrictTracking;
        SettingsClearCookiesToggle.IsOn = s.ClearCookiesOnExit;
        SettingsPasswordsToggle.IsOn = s.SavePasswords;
        SettingsThreatToggle.IsOn = s.BlockDangerousSites;
        foreach (object item in SettingsHistoryCombo.Items)
        {
            if (item is ComboBoxItem h && h.Tag as string == s.HistoryRetentionDays.ToString())
            {
                SettingsHistoryCombo.SelectedItem = h;
                break;
            }
        }

        ClearDataStatusText.Visibility = Visibility.Collapsed;

        SettingsDohBox.Text = s.AdGuardDnsMode == "custom" ? s.CustomDohUrl : s.ResolveDohUrl();
        SettingsDohBox.IsReadOnly = s.AdGuardDnsMode != "custom";
        CurrentVersionText.Text = CurrentVersion.ToString(3);
        AboutVersionText.Text = $"Version {CurrentVersion.ToString(3)}";
        AboutEngineText.Text = _sharedEnvironment is null ? "WebView2" : $"WebView2 {_sharedEnvironment.BrowserVersionString}";
        AboutAwakeText.Text = $"{MaxAwakeTabs} tabs";
        AboutDnsText.Text = s.AdGuardDnsEnabled
            ? (s.AdGuardDnsMode == "custom" ? "Custom" : s.AdGuardDnsMode == "quad9" ? "Quad9" : $"AdGuard {char.ToUpper(s.AdGuardDnsMode[0])}{s.AdGuardDnsMode[1..]}")
            : "Off";
        DnsStatusText.Text = string.Empty;
        UpdateStatusText.Text = string.Empty;
        OpenUpdateButton.Visibility = Visibility.Collapsed;
        foreach (object item in SettingsDnsModeCombo.Items)
        {
            if (item is ComboBoxItem m && string.Equals(m.Tag as string, s.AdGuardDnsMode, StringComparison.OrdinalIgnoreCase))
            {
                SettingsDnsModeCombo.SelectedItem = m;
                break;
            }
        }

        foreach (object item in SettingsSearchEngineCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, s.SearchEngine, StringComparison.OrdinalIgnoreCase))
            {
                SettingsSearchEngineCombo.SelectedItem = cbi;
                break;
            }
        }
    }

    private static Version CurrentVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    private static readonly System.Net.Http.HttpClient Http = CreateHttp();
    private string? _updateUrl;

    private static System.Net.Http.HttpClient CreateHttp()
    {
        var c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("FSBrowser-Updater");
        return c;
    }

    private void SettingsNav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PaneGeneral is null)
        {
            return;
        }

        int i = SettingsNav.SelectedIndex;
        FrameworkElement[] panes = { PaneGeneral, PanePrivacy, PaneDns, PaneUpdates, PaneAbout };
        for (int k = 0; k < panes.Length; k++)
        {
            panes[k].Visibility = k == i ? Visibility.Visible : Visibility.Collapsed;
        }

        if (i >= 0)
        {
            SpringPaneIn(panes[i]);
        }
    }

    private void SettingsDnsModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsDohBox is null || SettingsDnsModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode })
        {
            return;
        }

        var preview = new AppSettings { AdGuardDnsMode = mode, CustomDohUrl = _settingsService.Current.CustomDohUrl };
        bool custom = mode == "custom";
        SettingsDohBox.IsReadOnly = !custom;
        SettingsDohBox.Text = custom ? _settingsService.Current.CustomDohUrl : preview.ResolveDohUrl();
    }

    private async void DnsTestButton_Click(object sender, RoutedEventArgs e)
    {
        string url = SettingsDohBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            DnsStatusText.Text = "Enter a full https:// address.";
            return;
        }

        DnsStatusText.Text = "Testing...";
        try
        {
            // Minimal DNS wire-format query for example.com (A record), sent as RFC 8484 GET.
            byte[] query =
            {
                0x00, 0x00, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
                3, (byte)'c', (byte)'o', (byte)'m', 0, 0x00, 0x01, 0x00, 0x01
            };
            string b64 = Convert.ToBase64String(query).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string sep = uri.Query.Length > 0 ? "&" : "?";
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"{uri.AbsoluteUri}{sep}dns={b64}");
            req.Headers.Accept.ParseAdd("application/dns-message");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using System.Net.Http.HttpResponseMessage resp = await Http.SendAsync(req);
            byte[] body = await resp.Content.ReadAsByteArrayAsync();
            sw.Stop();

            DnsStatusText.Text = resp.IsSuccessStatusCode && body.Length > 12
                ? $"Working ({sw.ElapsedMilliseconds} ms)"
                : $"Server answered {(int)resp.StatusCode}, not a DNS reply.";
        }
        catch (Exception ex)
        {
            DnsStatusText.Text = $"Failed: {ex.Message}";
        }
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // Release source is fixed in code and never shown in the UI.
        const string repo = "Fawazinn/FS_Browser";
        OpenUpdateButton.Visibility = Visibility.Collapsed;

        UpdateStatusText.Text = "Checking...";
        try
        {
            string json = await Http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
            using JsonDocument doc = JsonDocument.Parse(json);
            string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
            string page = doc.RootElement.GetProperty("html_url").GetString() ?? string.Empty;

            if (Version.TryParse(tag.TrimStart('v', 'V'), out Version? latest) && latest > CurrentVersion)
            {
                _updateUrl = page;
                UpdateStatusText.Text = $"Version {latest.ToString(3)} is available.";
                OpenUpdateButton.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = "You are on the latest version.";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Could not check: {ex.Message}";
        }
    }

    private async void OpenUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(_updateUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            await Windows.System.Launcher.LaunchUriAsync(uri);
        }
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettings s = _settingsService.Current;


        s.HomeUrl = NavigationHelper.IsAllowedUrl(SettingsHomeUrlBox.Text)
            ? SettingsHomeUrlBox.Text.Trim()
            : NavigationHelper.DefaultHomeUrl;

        if (SettingsSearchEngineCombo.SelectedItem is ComboBoxItem { Tag: string engine })
        {
            s.SearchEngine = engine;
        }

        s.ShowBookmarksBar = SettingsBookmarksToggle.IsOn;
        s.AdGuardDnsEnabled = SettingsAdGuardToggle.IsOn;
        s.RestoreSession = SettingsRestoreToggle.IsOn;
        s.SearchSuggestionsEnabled = SettingsSuggestToggle.IsOn;
        s.HttpsOnly = SettingsHttpsOnlyToggle.IsOn;
        s.FastDownloads = SettingsFastToggle.IsOn;
        s.MediaDetection = SettingsMediaToggle.IsOn;
        if (SettingsConnectionsCombo.SelectedItem is ComboBoxItem { Tag: string connTag } && int.TryParse(connTag, out int connN))
        {
            s.DownloadConnections = connN;
        }
        if (SettingsAwakeCombo.SelectedItem is ComboBoxItem { Tag: string awakeTag } && int.TryParse(awakeTag, out int awakeN))
        {
            s.AwakeTabLimit = awakeN;
        }

        s.StrictTracking = SettingsStrictToggle.IsOn;
        s.ClearCookiesOnExit = SettingsClearCookiesToggle.IsOn;
        s.SavePasswords = SettingsPasswordsToggle.IsOn;
        s.BlockDangerousSites = SettingsThreatToggle.IsOn;
        foreach (BrowserTab t in _tabs)
        {
            if (t.WebView?.CoreWebView2 is CoreWebView2 live)
            {
                live.Settings.IsPasswordAutosaveEnabled = s.SavePasswords;
            }
        }
        if (SettingsHistoryCombo.SelectedItem is ComboBoxItem { Tag: string days } && int.TryParse(days, out int d))
        {
            s.HistoryRetentionDays = d;
        }

        if (SettingsDnsModeCombo.SelectedItem is ComboBoxItem { Tag: string mode })
        {
            s.AdGuardDnsMode = mode;
        }

        if (s.AdGuardDnsMode == "custom")
        {
            string custom = SettingsDohBox.Text.Trim();
            bool valid = Uri.TryCreate(custom, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps;
            s.CustomDohUrl = valid ? custom : string.Empty;
            if (!valid)
            {
                s.AdGuardDnsMode = "default"; // invalid custom address: fall back safely
            }
        }

        _settingsService.Save();
        ApplySettings();
        ApplyPrivacySettings();
        SettingsFlyout.Hide();
    }

    private async void ClearBrowsingDataButton_Click(object sender, RoutedEventArgs e)
    {
        CoreWebView2? core = _activeTab?.WebView?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        int minutes = ClearRangeCombo.SelectedItem is ComboBoxItem { Tag: string t } && int.TryParse(t, out int m) ? m : 0;
        bool allTime = minutes == 0;
        DateTime sinceUtc = allTime ? DateTime.MinValue : DateTime.UtcNow.AddMinutes(-minutes);

        var kinds = (CoreWebView2BrowsingDataKinds)0;
        if (ClearHistoryCheck.IsChecked == true)
        {
            kinds |= CoreWebView2BrowsingDataKinds.BrowsingHistory;
        }

        if (ClearCookiesCheck.IsChecked == true)
        {
            kinds |= CoreWebView2BrowsingDataKinds.AllSite;
        }

        if (ClearPasswordsCheck.IsChecked == true)
        {
            kinds |= CoreWebView2BrowsingDataKinds.PasswordAutosave;
        }

        if (ClearCacheCheck.IsChecked == true)
        {
            kinds |= CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.CacheStorage;
        }

        ClearBrowsingDataButton.IsEnabled = false;
        try
        {
            if (ClearHistoryCheck.IsChecked == true)
            {
                _settingsService.Current.RecentSearches.Clear();
                _settingsService.Save();
                if (allTime)
                {
                    _history.Clear();
                }
                else
                {
                    _history.RemoveSince(sinceUtc);
                }

                _history.SaveIfDirty();
            }

            if (kinds != 0)
            {
                if (allTime)
                {
                    await core.Profile.ClearBrowsingDataAsync(kinds);
                }
                else
                {
                    await core.Profile.ClearBrowsingDataAsync(kinds, sinceUtc, DateTime.UtcNow);
                }
            }

            ClearDataStatusText.Text = "Cleared!";
        }
        catch (Exception ex)
        {
            ClearDataStatusText.Text = $"Failed: {ex.Message}";
        }
        finally
        {
            ClearBrowsingDataButton.IsEnabled = true;
            ClearDataStatusText.Visibility = Visibility.Visible;
        }
    }

    private bool _startupCleared;

    private void ApplyPrivacySettings()
    {
        _history.RetentionDays = _settingsService.Current.HistoryRetentionDays;
        _history.Prune();
        _history.SaveIfDirty();

        // Tracking level is a profile setting: apply to the live profile as soon as it is saved.
        CoreWebView2? core = _activeTab?.WebView?.CoreWebView2;
        if (core is not null)
        {
            core.Profile.PreferredTrackingPreventionLevel = TrackingLevel();
        }
    }

    private CoreWebView2TrackingPreventionLevel TrackingLevel() =>
        _settingsService.Current.StrictTracking
            ? CoreWebView2TrackingPreventionLevel.Strict
            : CoreWebView2TrackingPreventionLevel.Balanced;

    private async Task ApplyProfilePrivacyAsync(CoreWebView2 core)
    {
        core.Profile.PreferredTrackingPreventionLevel = TrackingLevel();

        if (!_startupCleared)
        {
            _startupCleared = true;
            if (_settingsService.Current.ClearCookiesOnExit)
            {
                try
                {
                    await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite);
                }
                catch
                {
                    // Best effort.
                }
            }
        }
    }

    private void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
    }

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseFindBar();
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ExecuteFindInPage(backwards: false);
        }
    }

    private void FindNextButton_Click(object sender, RoutedEventArgs e)
    {
        ExecuteFindInPage(backwards: false);
    }

    private void FindPreviousButton_Click(object sender, RoutedEventArgs e)
    {
        ExecuteFindInPage(backwards: true);
    }

    private void CloseFindBarButton_Click(object sender, RoutedEventArgs e)
    {
        CloseFindBar();
    }

    private void CloseFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        _activeTab?.WebView?.Focus(FocusState.Programmatic);
    }

    private async void ExecuteFindInPage(bool backwards)
    {
        if (_activeTab?.WebView?.CoreWebView2 is null || string.IsNullOrEmpty(FindBox.Text))
        {
            return;
        }

        string queryJson = JsonSerializer.Serialize(FindBox.Text);
        string backLiteral = backwards ? "true" : "false";
        await _activeTab.WebView.CoreWebView2.ExecuteScriptAsync(
            $"window.find({queryJson}, false, {backLiteral}, true, false, false, false);");
    }

    private async void OnNewTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await CreateAndSelectTabAsync(NewTabPageService.NewTabUrl);
        FocusAddressBarQuietly();
        AddressBox.SelectAll();
    }

    private void OnBookmarkAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleActiveBookmark();
    }

    private void OnFindAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void OnToggleBookmarksAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleBookmarksBar();
    }

    private void OnCloseTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_activeTab is not null)
        {
            CloseTab(_activeTab);
        }
    }

    private void OnFocusAddressBarAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        AddressBox.Focus(FocusState.Programmatic);
        AddressBox.SelectAll();
    }

    private void OnReloadAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _activeTab?.WebView?.CoreWebView2?.Reload();
    }

    private void OnBackAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_activeTab?.CanGoBack == true)
        {
            _activeTab.WebView?.CoreWebView2?.GoBack();
        }
    }

    private void OnForwardAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_activeTab?.CanGoForward == true)
        {
            _activeTab.WebView?.CoreWebView2?.GoForward();
        }
    }

    private void OnNextTabAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_tabs.Count <= 1 || _activeTab is null)
        {
            return;
        }

        int nextIndex = (_tabs.IndexOf(_activeTab) + 1) % _tabs.Count;
        TabStrip.SelectedItem = _tabs[nextIndex];
    }
}
