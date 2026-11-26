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
            }
        }
    }

    public double TitleOpacity => _isSleeping ? 0.5 : 1.0;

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
            }
        }
    }

    public bool HasFavicon => _favicon is not null;

    public bool ShowGlobe => _favicon is null;

    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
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
