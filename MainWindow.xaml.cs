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
        BookmarksItemsControl.ItemsSource = _bookmarkService.Bookmarks;
        DownloadsListView.ItemsSource = _downloads;
        ApplySettings();
        LoadedRootSetup();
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

        appWindow.Resize(new Windows.Graphics.SizeInt32(1360, 860));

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
            await CreateAndSelectTabAsync(NavigationHelper.CurrentHomeUrl);
            _isInitializing = false;
        };

        RootGrid.SizeChanged += (_, args) =>
        {
            UpdateTabWidths(args.NewSize.Width);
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

        if (_settingsService.Current.AdGuardDnsEnabled)
        {
            // DNS-level blocking: force DNS-over-HTTPS through AdGuard DNS (no fallback to the
            // system resolver, so blocked domains cannot leak through).
            string template = Uri.EscapeDataString(_settingsService.Current.ResolveDohUrl());
            options.AdditionalBrowserArguments =
                "--enable-features=DnsOverHttps<DohStudy " +
                "--force-fieldtrials=DohStudy/Group1 " +
                $"--force-fieldtrial-params=DohStudy.Group1:Fallback/false/Templates/{template}";
        }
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
            TabWidth = _uiSettings.AnimationsEnabled && _tabs.Count > 0 ? 0 : _tabTargetWidth
        };

        var webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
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

    private const int MaxAwakeTabs = 3;

    private async Task InitTabWebViewAsync(BrowserTab tab, WebView2 webView, string initialUrl)
    {
        try
        {
            await webView.EnsureCoreWebView2Async(_sharedEnvironment);
            AttachWebViewEvents(tab, webView);

            CoreWebView2Settings settings = webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = true;
            settings.AreDevToolsEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;

            if (string.Equals(initialUrl, NewTabPageService.NewTabUrl, StringComparison.OrdinalIgnoreCase))
            {
                webView.CoreWebView2.NavigateToString(NewTabPageService.BuildHtml());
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
            Visibility = tab == _activeTab ? Visibility.Visible : Visibility.Collapsed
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
                .Where(t => !t.IsSleeping && t != _activeTab &&
                            t.WebView?.CoreWebView2?.IsDocumentPlayingAudio != true)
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

    private void AttachWebViewEvents(BrowserTab tab, WebView2 webView)
    {
        CoreWebView2 core = webView.CoreWebView2;

        core.NavigationStarting += (_, args) =>
        {
            if (!NavigationHelper.IsAllowedUrl(args.Uri))
            {
                args.Cancel = true;
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                tab.IsLoading = true;
                tab.HasNavigationError = false;
                tab.ErrorMessage = string.Empty;
                tab.Url = args.Uri;
                tab.IsSecure = args.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                if (tab == _activeTab)
                {
                    UpdateActiveTabUi();
                }
            });
        };

        core.SourceChanged += (_, _) =>
        {
            string source = core.Source;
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

                var stream = await core.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
                DispatcherQueue.TryEnqueue(async () =>
                {
                    using (stream)
                    {
                        var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                        await bmp.SetSourceAsync(stream);
                        tab.Favicon = bmp;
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

                if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    tab.HasNavigationError = true;
                    tab.FailedUrl = tab.Url;
                    tab.ErrorMessage = $"Navigation failed ({args.WebErrorStatus}). Check your connection or the web address.";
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
                TotalBytes = op.TotalBytesToReceive
            };

            DispatcherQueue.TryEnqueue(() =>
            {
                _downloads.Insert(0, item);
                NoDownloadsText.Visibility = Visibility.Collapsed;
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
                    item.StateText = total > 0
                        ? $"{received / 1024} KB / {total / 1024} KB"
                        : $"{received / 1024} KB";
                });
            };

            op.StateChanged += (_, _) =>
            {
                CoreWebView2DownloadState state = op.State;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (state == CoreWebView2DownloadState.Completed)
                    {
                        item.IsInProgress = false;
                        item.IsCompleted = true;
                        item.StateText = "Completed";
                    }
                    else if (state == CoreWebView2DownloadState.Interrupted)
                    {
                        item.IsInProgress = false;
                        item.StateText = $"Interrupted ({op.InterruptReason})";
                    }
                });
            };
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
        }

        if (previous is not null)
        {
            previous.IsSelected = false;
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

        EnforceAwakeLimit();

        UpdateActiveTabUi();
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
        SecurityIcon.Glyph = tab.IsSecure ? "\uE72E" : "\uE785";
        SecurityIcon.Foreground = tab.IsSecure
            ? (Brush)Application.Current.Resources["FsBlueAccentLightBrush"]
            : (Brush)Application.Current.Resources["FsTextSecondaryBrush"];
    }

    private void SetLoadingBarVisible(bool isLoading)
    {
        // Respect Windows reduced-motion accessibility setting.
        // Collapsed bar = indeterminate animation fully stopped (no idle CPU/GPU use).
        LoadingProgressBar.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        LoadingProgressBar.Opacity = isLoading ? 1 : 0;
    }

    private static readonly TimeSpan SuspendDelay = TimeSpan.FromSeconds(30);
    private readonly Stack<string> _closedTabUrls = new();

    private void ScheduleSuspend(BrowserTab tab)
    {
        CoreWebView2? core = tab.WebView?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;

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
        if (tab is null || core is null || tab == _activeTab || core.IsDocumentPlayingAudio)
        {
            return;
        }

        try
        {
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

        if (_tabs.Count == 1)
        {
            NavigateTab(tab, NavigationHelper.CurrentHomeUrl);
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
    }

    private double _tabTargetWidth = 168;

    /// <summary>
    /// Slides the "+" button from where it used to be to its new place using a
    /// RenderTransform (no layout cost), with an Apple-style ease-out.
    /// </summary>
    private void SlideNewTabButton(double fromOffset)
    {
        if (!_uiSettings.AnimationsEnabled || Math.Abs(fromOffset) < 1)
        {
            return;
        }

        if (NewTabButton.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            NewTabButton.RenderTransform = tt;
        }

        var anim = new DoubleAnimation
        {
            From = fromOffset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(420)),
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = false
        };
        Storyboard.SetTarget(anim, tt);
        Storyboard.SetTargetProperty(anim, nameof(TranslateTransform.X));
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin(); // starts from the supplied value; a new Begin replaces any in-flight one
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
        if (sender is not Grid tabGrid || tabGrid.Tag is not null || !_uiSettings.AnimationsEnabled)
        {
            return;
        }

        tabGrid.Tag = true;
        tabGrid.Opacity = 0;

        // Subtle tactile overshoot (Apple pill-expansion feel) on a GPU transform.
        var storyboard = new Storyboard();
        if (tabGrid.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = 0.7;
            var scaleAnim = new DoubleAnimation
            {
                From = 0.7,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(400)),
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 }
            };
            Storyboard.SetTarget(scaleAnim, scale);
            Storyboard.SetTargetProperty(scaleAnim, nameof(ScaleTransform.ScaleX));
            storyboard.Children.Add(scaleAnim);
        }

        var opacityAnim = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(240)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(opacityAnim, tabGrid);
        Storyboard.SetTargetProperty(opacityAnim, nameof(Grid.Opacity));
        storyboard.Children.Add(opacityAnim);
        storyboard.Begin();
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
        AddressBox.Focus(FocusState.Programmatic);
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

    private async void AddressBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSuggestionFetch || AddressBox.FocusState == FocusState.Unfocused)
        {
            return;
        }

        _suggestionCts?.Cancel();
        string query = AddressBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query) || query.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || query.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _suggestionCts = cts;

        try
        {
            await Task.Delay(160, cts.Token);
            IReadOnlyList<string> suggestions = await _suggestionService.GetSuggestionsAsync(query, cts.Token);
            if (cts.IsCancellationRequested || AddressBox.FocusState == FocusState.Unfocused)
            {
                return;
            }

            if (suggestions.Count == 0)
            {
                SuggestionsPopup.IsOpen = false;
                return;
            }

            SuggestionsListView.ItemsSource = suggestions;
            PositionSuggestionsPopup();
            SuggestionsPopup.IsOpen = true;
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded typing requests.
        }
    }

    private void PositionSuggestionsPopup()
    {
        GeneralTransform transform = AddressBarBorder.TransformToVisual(RootGrid);
        Windows.Foundation.Point pos = transform.TransformPoint(new Windows.Foundation.Point(0, AddressBarBorder.ActualHeight + 4));
        SuggestionsPopup.HorizontalOffset = pos.X;
        SuggestionsPopup.VerticalOffset = pos.Y;
        SuggestionsBorder.Width = AddressBarBorder.ActualWidth;
    }

    private void SuggestionsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is string suggestion && _activeTab is not null)
        {
            SuggestionsPopup.IsOpen = false;
            NavigateTab(_activeTab, suggestion);
            _activeTab.WebView?.Focus(FocusState.Programmatic);
        }
    }

    private void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }

        if (e.Key != VirtualKey.Enter || _activeTab is null)
        {
            return;
        }

        e.Handled = true;
        SuggestionsPopup.IsOpen = false;
        NavigateTab(_activeTab, AddressBox.Text);
        _activeTab.WebView?.Focus(FocusState.Programmatic);
    }

    private void AddressBox_GotFocus(object sender, RoutedEventArgs e)
    {
        AddressBox.SelectAll();
        AddressBarBorder.BorderBrush = (Brush)Application.Current.Resources["FsChampagneGoldMutedBrush"];
        AddressBarBorder.Background = (Brush)Application.Current.Resources["FsCharcoalElevatedBrush"];
    }

    private async void AddressBox_LostFocus(object sender, RoutedEventArgs e)
    {
        AddressBarBorder.BorderBrush = (Brush)Application.Current.Resources["FsBorderSubtleBrush"];
        AddressBarBorder.Background = (Brush)Application.Current.Resources["FsCharcoalSurfaceBrush"];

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
        ClearDataStatusText.Visibility = Visibility.Collapsed;

        SettingsDohBox.Text = s.AdGuardDnsMode == "custom" ? s.CustomDohUrl : s.ResolveDohUrl();
        SettingsDohBox.IsReadOnly = s.AdGuardDnsMode != "custom";
        SettingsRepoBox.Text = s.UpdateRepo;
        CurrentVersionText.Text = CurrentVersion.ToString(3);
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

    private void SettingsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PaneGeneral is null)
        {
            return;
        }

        SelectorBarItem? sel = sender.SelectedItem;
        PaneGeneral.Visibility = sel == TabGeneral ? Visibility.Visible : Visibility.Collapsed;
        PaneDns.Visibility = sel == TabDns ? Visibility.Visible : Visibility.Collapsed;
        PaneUpdates.Visibility = sel == TabUpdates ? Visibility.Visible : Visibility.Collapsed;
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
        string repo = SettingsRepoBox.Text.Trim();
        OpenUpdateButton.Visibility = Visibility.Collapsed;
        if (!System.Text.RegularExpressions.Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
        {
            UpdateStatusText.Text = "Enter the repository as owner/name.";
            return;
        }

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

        s.UpdateRepo = SettingsRepoBox.Text.Trim();

        _settingsService.Save();
        ApplySettings();
        SettingsFlyout.Hide();
    }

    private async void ClearBrowsingDataButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab?.WebView?.CoreWebView2?.Profile is null)
        {
            return;
        }

        ClearBrowsingDataButton.IsEnabled = false;
        await _activeTab.WebView.CoreWebView2.Profile.ClearBrowsingDataAsync();
        ClearBrowsingDataButton.IsEnabled = true;
        ClearDataStatusText.Visibility = Visibility.Visible;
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
        AddressBox.Focus(FocusState.Programmatic);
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
