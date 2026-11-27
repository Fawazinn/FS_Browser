using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Controls;

namespace FSBrowser.Models;

/// <summary>
/// Represents a single browser tab and its live navigation state.
/// </summary>
public sealed class BrowserTab : INotifyPropertyChanged
{
    private string _title = "New Tab";
    private string _url = string.Empty;
    private bool _isLoading;
    private Microsoft.UI.Xaml.Media.ImageSource? _favicon;
    private bool _isSelected;
    private double _tabWidth = 168;
    private bool _canGoBack;
    private bool _canGoForward;
    private bool _isSecure;
    private bool _hasNavigationError;
    private string _errorMessage = string.Empty;
    private string _failedUrl = string.Empty;

    public Guid Id { get; } = Guid.NewGuid();

    public WebView2? WebView { get; set; }

    public Microsoft.UI.Dispatching.DispatcherQueueTimer? SuspendTimer { get; set; }

    /// <summary>Dominant favicon color; drives the glow bar, hue and address focus ring.</summary>
    public Windows.UI.Color AccentColor { get; set; } = Windows.UI.Color.FromArgb(255, 10, 132, 255);

    /// <summary>Current browser zoom (1.0 = 100%), reported by the page.</summary>
    public double Zoom { get; set; } = 1.0;

    /// <summary>Set when a dangerous link was stopped in this tab.</summary>
    public string? BlockedUrl { get; set; }

    /// <summary>Video/audio files seen on the current page.</summary>
    public List<MediaCandidate> Media { get; } = new();

    public DateTime LastActive { get; set; } = DateTime.UtcNow;

    private bool _isSleeping;

    /// <summary>True when the tab's WebView has been released to save RAM/CPU.</summary>
    public bool IsSleeping
    {
        get => _isSleeping;
        set
        {
            if (SetProperty(ref _isSleeping, value))
            {
                OnPropertyChanged(nameof(TitleOpacity));
                OnPropertyChanged(nameof(TitleBrush));
                OnPropertyChanged(nameof(ShowGlobe));
                OnPropertyChanged(nameof(ShowFavicon));
            }
        }
    }

    public double TitleOpacity => _isSleeping ? 0.75 : 1.0;

    /// <summary>Sleeping tabs use the muted grey; awake tabs use the primary text color.</summary>
    public Microsoft.UI.Xaml.Media.Brush TitleBrush =>
        (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources[
            _isSleeping ? "FsTextMutedBrush" : "FsTextPrimaryBrush"];

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, string.IsNullOrWhiteSpace(value) ? "New Tab" : value);
    }

    public string Url
    {
        get => _url;
        set => SetProperty(ref _url, value);
    }

    public Microsoft.UI.Xaml.Media.ImageSource? Favicon
    {
        get => _favicon;
        set
        {
            if (SetProperty(ref _favicon, value))
            {
                OnPropertyChanged(nameof(HasFavicon));
                OnPropertyChanged(nameof(ShowGlobe));
                OnPropertyChanged(nameof(ShowFavicon));
            }
        }
    }

    public bool HasFavicon => _favicon is not null;

    // A sleeping tab shows the moon in the icon slot instead of its favicon.
    public bool ShowGlobe => _favicon is null && !_isSleeping && !ShowSpinner;

    public bool ShowFavicon => _favicon is not null && !_isSleeping && !ShowSpinner;

    // The active tab shows loading as the sweep on its glow bar, so only background tabs spin
    // (and the spinner takes the icon's place instead of drawing over it).
    public bool ShowSpinner => _isLoading && !_isSelected && !_isSleeping;

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            SetProperty(ref _isLoading, value);
            NotifyIconSlot();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            SetProperty(ref _isSelected, value);
            NotifyIconSlot();
        }
    }

    private void NotifyIconSlot()
    {
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ShowGlobe));
        OnPropertyChanged(nameof(ShowFavicon));
    }

    public double TabWidth
    {
        get => _tabWidth;
        set => SetProperty(ref _tabWidth, value);
    }

    public bool CanGoBack
    {
        get => _canGoBack;
        set => SetProperty(ref _canGoBack, value);
    }

    public bool CanGoForward
    {
        get => _canGoForward;
        set => SetProperty(ref _canGoForward, value);
    }

    public bool IsSecure
    {
        get => _isSecure;
        set => SetProperty(ref _isSecure, value);
    }

    public bool HasNavigationError
    {
        get => _hasNavigationError;
        set => SetProperty(ref _hasNavigationError, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public string FailedUrl
    {
        get => _failedUrl;
        set => SetProperty(ref _failedUrl, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
