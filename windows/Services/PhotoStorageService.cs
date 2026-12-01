using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using SnapBeam.Models;

namespace SnapBeam.Services;

public sealed class PhotoStorageService
{
    private readonly SettingsService _settingsService;
    private readonly object _lock = new();

    public ObservableCollection<CapturedPhoto> Photos { get; } = [];

    public PhotoStorageService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public void LoadExistingPhotos()
    {
        _settingsService.EnsureSaveFolder();
        var folder = _settingsService.Settings.SaveFolder;
        var allowedExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };

        var files = Directory.EnumerateFiles(folder)
            .Where(f => allowedExt.Contains(Path.GetExtension(f)))
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTimeUtc)
            .ThenByDescending(fi => fi.LastWriteTimeUtc)
            .ToList();

        var maxCount = _settingsService.Settings.MaxSavedPhotos;
        var toKeep = files.Take(maxCount).ToList();
        var toPrune = files.Skip(maxCount).ToList();

        foreach (var old in toPrune)
        {
            TryDeleteFile(old.FullName);
        }

        var items = new List<CapturedPhoto>();
        foreach (var fi in toKeep)
        {
            var photo = CreatePhotoModel(fi.FullName, "已保存", fi.CreationTime);
            if (photo is not null)
                items.Add(photo);
        }

        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            Photos.Clear();
            foreach (var item in items)
                Photos.Add(item);
        });
    }

    public async Task<CapturedPhoto> SaveIncomingPhotoAsync(byte[] imageBytes, string sourceDevice, string extension = ".jpg")
    {
        _settingsService.EnsureSaveFolder();
        if (!extension.StartsWith('.')) extension = "." + extension;
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp"))
            extension = ".jpg";

        var timestamp = DateTime.Now;
        var fileName = $"SnapBeam_{timestamp:yyyyMMdd_HHmmss_fff}{extension}";
        var fullPath = Path.Combine(_settingsService.Settings.SaveFolder, fileName);

        await File.WriteAllBytesAsync(fullPath, imageBytes);

        var photo = CreatePhotoModel(fullPath, string.IsNullOrWhiteSpace(sourceDevice) ? "iPhone" : sourceDevice, timestamp)
                    ?? new CapturedPhoto
                    {
                        FilePath = fullPath,
                        SourceDevice = sourceDevice,
                        CapturedAt = timestamp,
                        ModifiedAt = timestamp,
                        FileSizeBytes = imageBytes.Length
                    };

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            Photos.Insert(0, photo);
            PruneCollectionAndDiskLocked(_settingsService.Settings.MaxSavedPhotos);
        });

        return photo;
    }

    public async Task OverwritePhotoAsync(CapturedPhoto photo, BitmapSource editedBitmap)
    {
        var ext = Path.GetExtension(photo.FilePath).ToLowerInvariant();
        BitmapEncoder encoder = ext == ".png"
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = 94 };

        encoder.Frames.Add(BitmapFrame.Create(editedBitmap));

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            encoder.Save(ms);
            bytes = ms.ToArray();
        }

        await File.WriteAllBytesAsync(photo.FilePath, bytes);

        var thumb = CreateThumbnail(bytes, 160);
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            photo.Width = editedBitmap.PixelWidth;
            photo.Height = editedBitmap.PixelHeight;
            photo.FileSizeBytes = bytes.Length;
            photo.ModifiedAt = DateTime.Now;
            photo.Thumbnail = thumb;
        });
    }

    public void PruneToLimit(int maxCount)
    {
        maxCount = Math.Clamp(maxCount, 1, 500);
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            PruneCollectionAndDiskLocked(maxCount);
        });
    }

    public void DeletePhoto(CapturedPhoto photo)
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            Photos.Remove(photo);
        });
        TryDeleteFile(photo.FilePath);
    }

    public void ClearAll()
    {
        List<string> paths;
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            paths = Photos.Select(p => p.FilePath).ToList();
            Photos.Clear();
            foreach (var p in paths) TryDeleteFile(p);
        });
    }

    public static BitmapSource? LoadFullImage(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void PruneCollectionAndDiskLocked(int maxCount)
    {
        lock (_lock)
        {
            while (Photos.Count > maxCount)
            {
                var oldest = Photos[^1];
                Photos.RemoveAt(Photos.Count - 1);
                TryDeleteFile(oldest.FilePath);
            }
        }
    }

    private static CapturedPhoto? CreatePhotoModel(string fullPath, string sourceDevice, DateTime capturedAt)
    {
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            int width = 0, height = 0;
            using (var ms = new MemoryStream(bytes))
            {
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    width = decoder.Frames[0].PixelWidth;
                    height = decoder.Frames[0].PixelHeight;
                }
            }

            var thumb = CreateThumbnail(bytes, 160);
            return new CapturedPhoto
            {
                FilePath = fullPath,
                SourceDevice = sourceDevice,
                CapturedAt = capturedAt,
                ModifiedAt = File.GetLastWriteTime(fullPath),
                Width = width,
                Height = height,
                FileSizeBytes = bytes.Length,
                Thumbnail = thumb
            };
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? CreateThumbnail(byte[] bytes, int decodePixelWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodePixelWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore locked file errors
        }
    }
}
