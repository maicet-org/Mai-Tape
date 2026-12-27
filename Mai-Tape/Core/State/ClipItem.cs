using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MaiTape.Core.State;

public sealed class ClipItem : INotifyPropertyChanged
{
    private bool _isCompressing;
    private double _compressionProgress;
    private string? _compressionStatusText;

    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public DateTime LastModified { get; init; }

    public string SizeDisplay => FormatBytes(SizeBytes);
    public string DateDisplay => LastModified.ToString("dd/MM/yyyy · HH:mm");

    public bool IsCompressing
    {
        get => _isCompressing;
        set
        {
            if (_isCompressing != value)
            {
                _isCompressing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsNotCompressing));
            }
        }
    }

    public bool IsNotCompressing => !IsCompressing;

    public double CompressionProgress
    {
        get => _compressionProgress;
        set
        {
            if (Math.Abs(_compressionProgress - value) > 0.01)
            {
                _compressionProgress = value;
                OnPropertyChanged();
            }
        }
    }

    public string? CompressionStatusText
    {
        get => _compressionStatusText;
        set
        {
            if (!string.Equals(_compressionStatusText, value, StringComparison.Ordinal))
            {
                _compressionStatusText = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }
}
