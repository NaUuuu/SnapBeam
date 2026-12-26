using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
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
            var photo = CreatePhotoModelFromDisk(fi.FullName, "已保存", fi.CreationTime);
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

        // Decode + normalize EXIF orientation off the UI thread so iPhone can send raw hardware JPEG with zero re-encode delay!
        var (uprightBitmap, finalBytes, thumb) = await Task.Run(() => DecodeNormalizeAndPrepare(imageBytes, extension));

        await File.WriteAllBytesAsync(fullPath, finalBytes);

        var photo = new CapturedPhoto
        {
            FilePath = fullPath,
            SourceDevice = string.IsNullOrWhiteSpace(sourceDevice) ? "iPhone" : sourceDevice,
            CapturedAt = timestamp,
            ModifiedAt = timestamp,
            Width = uprightBitmap?.PixelWidth ?? 0,
            Height = uprightBitmap?.PixelHeight ?? 0,
            FileSizeBytes = finalBytes.Length,
            Thumbnail = thumb,
            PendingDisplayBitmap = uprightBitmap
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

        var thumb = CreateThumbnailFromBitmap(editedBitmap, 160);
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            photo.Width = editedBitmap.PixelWidth;
            photo.Height = editedBitmap.PixelHeight;
            photo.FileSizeBytes = bytes.Length;
            photo.ModifiedAt = DateTime.Now;
            photo.Thumbnail = thumb;
            photo.PendingDisplayBitmap = null;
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
            var (bmp, _, _) = DecodeNormalizeAndPrepare(bytes, Path.GetExtension(filePath), reencodeIfRotated: false, buildThumb: false);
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

    private static (BitmapSource? Upright, byte[] FinalBytes, BitmapSource? Thumb) DecodeNormalizeAndPrepare(
        byte[] rawBytes,
        string extension,
        bool reencodeIfRotated = true,
        bool buildThumb = true)
    {
        try
        {
            using var ms = new MemoryStream(rawBytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return (null, rawBytes, null);

            BitmapFrame frame = decoder.Frames[0];
            ushort orientation = ReadExifOrientation(frame);
            BitmapSource upright = ApplyExifOrientation(frame, orientation);
            if (upright.CanFreeze) upright.Freeze();

            byte[] finalBytes = rawBytes;
            if (reencodeIfRotated && orientation != 1)
            {
                // Persist upright pixels so dragging out into apps that ignore EXIF orientation always shows upright
                BitmapEncoder encoder = extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                    ? new PngBitmapEncoder()
                    : new JpegBitmapEncoder { QualityLevel = 92 };
                encoder.Frames.Add(BitmapFrame.Create(upright));
                using var outMs = new MemoryStream(rawBytes.Length);
                encoder.Save(outMs);
                finalBytes = outMs.ToArray();
            }

            BitmapSource? thumb = buildThumb ? CreateThumbnailFromBitmap(upright, 160) : null;
            return (upright, finalBytes, thumb);
        }
        catch
        {
            return (null, rawBytes, null);
        }
    }

    private static ushort ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("System.Photo.Orientation"))
            {
                var val = meta.GetQuery("System.Photo.Orientation");
                if (val is ushort u) return u;
            }
            if (frame.Metadata is BitmapMetadata meta2 && meta2.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                var val = meta2.GetQuery("/app1/ifd/{ushort=274}");
                if (val is ushort u) return u;
            }
        }
        catch { }
        return 1;
    }

    private static BitmapSource ApplyExifOrientation(BitmapSource source, ushort orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => CreateGroup(new RotateTransform(90), new ScaleTransform(-1, 1)),
            6 => new RotateTransform(90),
            7 => CreateGroup(new RotateTransform(270), new ScaleTransform(-1, 1)),
            8 => new RotateTransform(270),
            _ => null
        };

        if (transform is null) return source;
        var transformed = new TransformedBitmap(source, transform);
        // Materialize into Pbgra32/Bgr32 once so subsequent renders and crops don't recompute transform
        var formatted = new FormatConvertedBitmap(transformed, PixelFormats.Bgr32, null, 0);
        if (formatted.CanFreeze) formatted.Freeze();
        return formatted;
    }

    private static TransformGroup CreateGroup(params Transform[] transforms)
    {
        var tg = new TransformGroup();
        foreach (var t in transforms) tg.Children.Add(t);
        return tg;
    }

    private static CapturedPhoto? CreatePhotoModelFromDisk(string fullPath, string sourceDevice, DateTime capturedAt)
    {
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            int width = 0, height = 0;
            ushort orientation = 1;
            using (var ms = new MemoryStream(bytes))
            {
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    var f = decoder.Frames[0];
                    width = f.PixelWidth;
                    height = f.PixelHeight;
                    orientation = ReadExifOrientation(f);
                    if (orientation is 5 or 6 or 7 or 8)
                        (width, height) = (height, width);
                }
            }

            var thumb = CreateThumbnail(bytes, 160, orientation);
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

    private static BitmapSource? CreateThumbnailFromBitmap(BitmapSource source, int maxWidth)
    {
        try
        {
            if (source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;
            double scale = Math.Min(1.0, (double)maxWidth / source.PixelWidth);
            BitmapSource thumb = scale < 0.99
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;
            if (thumb.CanFreeze) thumb.Freeze();
            return thumb;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? CreateThumbnail(byte[] bytes, int decodePixelWidth, ushort orientation = 1)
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
            var oriented = ApplyExifOrientation(bmp, orientation);
            if (oriented.CanFreeze) oriented.Freeze();
            return oriented;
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
