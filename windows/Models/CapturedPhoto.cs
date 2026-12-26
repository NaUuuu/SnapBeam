using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace SnapBeam.Models;

public sealed class CapturedPhoto : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;
    private int _width;
    private int _height;
    private long _fileSizeBytes;
    private DateTime _modifiedAt;
    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string FilePath { get; init; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public DateTime CapturedAt { get; init; } = DateTime.Now;
    public string SourceDevice { get; init; } = "iPhone";

    public DateTime ModifiedAt
    {
        get => _modifiedAt;
        set { _modifiedAt = value; OnPropertyChanged(); }
    }

    public int Width
    {
        get => _width;
        set { _width = value; OnPropertyChanged(); OnPropertyChanged(nameof(ResolutionText)); }
    }

    public int Height
    {
        get => _height;
        set { _height = value; OnPropertyChanged(); OnPropertyChanged(nameof(ResolutionText)); }
    }

    public long FileSizeBytes
    {
        get => _fileSizeBytes;
        set { _fileSizeBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(FileSizeText)); }
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// Optional pre-decoded frozen bitmap handed off from incoming upload for instant zero-redecode presentation.
    /// Cleared immediately once displayed so memory stays minimal.
    /// </summary>
    internal BitmapSource? PendingDisplayBitmap { get; set; }

    public string ResolutionText => Width > 0 && Height > 0 ? $"{Width} × {Height}" : "";
    public string TimeText => CapturedAt.ToString("HH:mm:ss");

    public string FileSizeText
    {
        get
        {
            if (FileSizeBytes < 1024) return $"{FileSizeBytes} B";
            if (FileSizeBytes < 1024 * 1024) return $"{FileSizeBytes / 1024.0:F1} KB";
            return $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
