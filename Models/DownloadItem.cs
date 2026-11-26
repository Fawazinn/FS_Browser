using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FSBrowser.Models;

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

    public string FileName { get; set; } = string.Empty;
    public string ResultFilePath { get; set; } = string.Empty;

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

    public bool IsCompleted
    {
        get => _isCompleted;
        set => SetProperty(ref _isCompleted, value);
    }

    public bool IsInProgress
    {
        get => _isInProgress;
        set => SetProperty(ref _isInProgress, value);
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
