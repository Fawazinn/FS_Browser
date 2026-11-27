using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FSBrowser.Models;

/// <summary>One connection's slice of a segmented download, drawn as a strip in the progress bar.</summary>
public sealed class SegmentSlot : INotifyPropertyChanged
{
    private double _fillWidth;

    public double Width { get; init; }

    public double FillWidth
    {
        get => _fillWidth;
        set
        {
            if (Math.Abs(_fillWidth - value) > 0.25)
            {
                _fillWidth = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FillWidth)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Represents an active or completed file download.
/// </summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    private long _bytesReceived;
    private long _totalBytes;
    private string _stateText = "Starting...";
    private bool _isCompleted;
    private bool _isInProgress = true;
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _sizeText = string.Empty;
    private Microsoft.UI.Xaml.Media.PointCollection _sparkPoints = new();

    /// <summary>The live WebView2 download operation (used for Cancel).</summary>
    public Microsoft.Web.WebView2.Core.CoreWebView2DownloadOperation? Operation { get; set; }

    /// <summary>Cancels a segmented (fast) download.</summary>
    public Action? CancelAction { get; set; }

    /// <summary>Tab that started a browser-managed download (kept awake until it finishes).</summary>
    public Guid? OwnerTabId { get; set; }

    /// <summary>For segmented downloads: each connection's progress (0..1).</summary>
    public Func<double[]>? SegmentReader { get; set; }

    /// <summary>Strips of the segmented progress bar (empty for single-connection downloads).</summary>
    public ObservableCollection<SegmentSlot> Segments { get; } = new();

    public bool IsSegmented => Segments.Count > 1;

    public string FileName { get; set; } = string.Empty;
    public string ResultFilePath { get; set; } = string.Empty;

    // Speed tracking (updated by the window's download ticker).
    internal long LastBytes { get; set; }
    internal double SpeedEma { get; set; }
    internal List<double> SpeedHistory { get; } = new();

    public long BytesReceived
    {
        get => _bytesReceived;
        set
        {
            if (SetProperty(ref _bytesReceived, value))
            {
                OnPropertyChanged(nameof(ProgressPercent));
            }
        }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (SetProperty(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(ProgressPercent));
            }
        }
    }

    public double ProgressPercent => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes * 100.0, 0, 100) : 0;

    public string StateText
    {
        get => _stateText;
        set => SetProperty(ref _stateText, value);
    }

    public string SpeedText
    {
        get => _speedText;
        set => SetProperty(ref _speedText, value);
    }

    public string EtaText
    {
        get => _etaText;
        set => SetProperty(ref _etaText, value);
    }

    public string SizeText
    {
        get => _sizeText;
        set => SetProperty(ref _sizeText, value);
    }

    public Microsoft.UI.Xaml.Media.PointCollection SparkPoints
    {
        get => _sparkPoints;
        set
        {
            _sparkPoints = value;
            OnPropertyChanged(nameof(SparkPoints));
        }
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set
        {
            if (SetProperty(ref _isCompleted, value))
            {
                OnPropertyChanged(nameof(ShowDone));
                OnPropertyChanged(nameof(ShowStateLine));
            }
        }
    }

    public bool IsInProgress
    {
        get => _isInProgress;
        set
        {
            if (SetProperty(ref _isInProgress, value))
            {
                OnPropertyChanged(nameof(ShowSegments));
                OnPropertyChanged(nameof(ShowSingleBar));
                OnPropertyChanged(nameof(ShowLiveStats));
                OnPropertyChanged(nameof(ShowStateLine));
            }
        }
    }

    public bool ShowSegments => _isInProgress && IsSegmented;
    public bool ShowSingleBar => _isInProgress && !IsSegmented;
    public bool ShowLiveStats => _isInProgress;
    public bool ShowDone => _isCompleted;
    public bool ShowStateLine => !_isInProgress && !_isCompleted; // canceled / failed / interrupted

    /// <summary>File-type icon (Segoe Fluent glyph) shown on the card.</summary>
    public string Glyph => System.IO.Path.GetExtension(FileName).ToLowerInvariant() switch
    {
        ".mp4" or ".mkv" or ".webm" or ".mov" or ".avi" => "",
        ".mp3" or ".flac" or ".wav" or ".m4a" or ".ogg" => "",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" => "",
        ".zip" or ".rar" or ".7z" or ".iso" => "",
        ".exe" or ".msi" => "",
        _ => ""
    };

    /// <summary>Creates the strips for a segmented download; call once, on the UI thread.</summary>
    public void InitSegments(int count, double barWidth, double gap)
    {
        Segments.Clear();
        if (count > 1)
        {
            double w = (barWidth - gap * (count - 1)) / count;
            for (int i = 0; i < count; i++)
            {
                Segments.Add(new SegmentSlot { Width = w });
            }
        }

        OnPropertyChanged(nameof(IsSegmented));
        OnPropertyChanged(nameof(ShowSegments));
        OnPropertyChanged(nameof(ShowSingleBar));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
