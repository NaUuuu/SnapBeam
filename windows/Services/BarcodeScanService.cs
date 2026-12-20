using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnapBeam.Models;
using ZXing;
using ZXing.Common;
using ZXing.Multi;
using ZXing.Multi.QrCode;

namespace SnapBeam.Services;

/// <summary>
/// High-accuracy asynchronous multi-QR &amp; multi-barcode scanner built on pure-managed ZXing.Net.
/// Supports QR, EAN-13/8, UPC-A/E, Code128/39/93, ITF, Codabar, DataMatrix, PDF417, Aztec.
/// Runs entirely off the UI thread so dragging, zooming, and editing stay 100% smooth.
/// </summary>
public static partial class BarcodeScanService
{
    private static readonly BarcodeFormat[] SupportedFormats =
    [
        BarcodeFormat.QR_CODE,
        BarcodeFormat.EAN_13,
        BarcodeFormat.EAN_8,
        BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E,
        BarcodeFormat.CODE_128,
        BarcodeFormat.CODE_39,
        BarcodeFormat.CODE_93,
        BarcodeFormat.ITF,
        BarcodeFormat.CODABAR,
        BarcodeFormat.DATA_MATRIX,
        BarcodeFormat.PDF_417,
        BarcodeFormat.AZTEC,
        BarcodeFormat.RSS_14
    ];

    [GeneratedRegex(@"https?://[^\s""'<>（）()\[\]【】]+", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedUrlRegex();

    /// <summary>
    /// Extracts pixel data safely from a frozen WPF BitmapSource and scans for one or more QR/barcodes asynchronously.
    /// </summary>
    public static Task<List<DetectedCode>> ScanAsync(BitmapSource source, CancellationToken ct = default)
    {
        // Prepare downscaled working frames quickly before hopping to thread pool
        var primaryFrame = ExtractBgraPixels(source, maxDimension: 1600);
        PixelFrame? highResFrame = (source.PixelWidth > 1600 || source.PixelHeight > 1600)
            ? ExtractBgraPixels(source, maxDimension: 2600)
            : null;

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var found = new List<RawDetection>();

            // Pass 1: Fast multi-code scan on 1600px frame (typically 30-70ms)
            ScanFrameInto(primaryFrame, found, rotated90CW: false, ct);

            // Pass 2: If nothing found (or very small dense codes on 12MP iPhone photos), try higher-res frame
            if (found.Count == 0 && highResFrame is not null)
            {
                ct.ThrowIfCancellationRequested();
                ScanFrameInto(highResFrame.Value, found, rotated90CW: false, ct);
            }

            // Pass 3: If still nothing found, try 90° rotated pass for vertical 1D barcodes (e.g. shipping labels)
            if (found.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                var rotated = RotateBgra90CW(primaryFrame);
                ScanFrameInto(rotated, found, rotated90CW: true, ct);
            }

            // Sort top-to-bottom, then left-to-right so #1, #2, #3 match natural visual reading order
            var ordered = found
                .OrderBy(d => d.Bounds.HasValue ? Math.Round(d.Bounds.Value.Y * 6) : 99)
                .ThenBy(d => d.Bounds.HasValue ? d.Bounds.Value.X : 99)
                .ToList();

            var results = new List<DetectedCode>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                var item = ordered[i];
                var (url, isPureUrl) = ExtractSafeHttpUrl(item.Text);
                results.Add(new DetectedCode
                {
                    Index = i + 1,
                    FormatLabel = FormatFriendlyName(item.Format),
                    RawText = item.Text,
                    UrlToOpen = url,
                    IsPureUrl = isPureUrl,
                    NormalizedBounds = item.Bounds
                });
            }

            return results;
        }, ct);
    }

    private readonly record struct PixelFrame(byte[] Pixels, int Width, int Height);
    private sealed record RawDetection(BarcodeFormat Format, string Text, Rect? Bounds);

    private static PixelFrame ExtractBgraPixels(BitmapSource source, int maxDimension)
    {
        BitmapSource working = source;
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        int longest = Math.Max(w, h);

        if (longest > maxDimension && longest > 0)
        {
            double scale = (double)maxDimension / longest;
            working = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        var formatted = working.Format == PixelFormats.Bgra32
            ? working
            : new FormatConvertedBitmap(working, PixelFormats.Bgra32, null, 0);

        int outW = formatted.PixelWidth;
        int outH = formatted.PixelHeight;
        int stride = outW * 4;
        var pixels = new byte[outH * stride];
        formatted.CopyPixels(pixels, stride, 0);
        return new PixelFrame(pixels, outW, outH);
    }

    private static PixelFrame RotateBgra90CW(PixelFrame src)
    {
        int dstW = src.Height;
        int dstH = src.Width;
        var dst = new byte[dstW * dstH * 4];

        for (int y = 0; y < src.Height; y++)
        {
            int srcRow = y * src.Width * 4;
            int dstX = src.Height - 1 - y;
            for (int x = 0; x < src.Width; x++)
            {
                int srcIdx = srcRow + x * 4;
                int dstIdx = (x * dstW + dstX) * 4;
                dst[dstIdx] = src.Pixels[srcIdx];
                dst[dstIdx + 1] = src.Pixels[srcIdx + 1];
                dst[dstIdx + 2] = src.Pixels[srcIdx + 2];
                dst[dstIdx + 3] = src.Pixels[srcIdx + 3];
            }
        }

        return new PixelFrame(dst, dstW, dstH);
    }

    private static void ScanFrameInto(PixelFrame frame, List<RawDetection> sink, bool rotated90CW, CancellationToken ct)
    {
        var luminance = new RGBLuminanceSource(frame.Pixels, frame.Width, frame.Height, RGBLuminanceSource.BitmapFormat.BGRA32);

        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.POSSIBLE_FORMATS] = SupportedFormats,
            [DecodeHintType.CHARACTER_SET] = "UTF-8"
        };

        // 1. Dedicated Multi-QR reader (excels at finding 2..N QR codes in one photo)
        TryRunMultiReader(new QRCodeMultiReader(), luminance, hints, frame.Width, frame.Height, rotated90CW, sink);
        ct.ThrowIfCancellationRequested();

        // 2. Generic Multi-Barcode reader (1D barcodes + DataMatrix/PDF417/Aztec + fallback QR)
        var multiFormat = new MultiFormatReader { Hints = hints };
        TryRunMultiReader(new GenericMultipleBarcodeReader(multiFormat), luminance, hints, frame.Width, frame.Height, rotated90CW, sink);
        ct.ThrowIfCancellationRequested();

        // 3. Inverted luminance pass for white-on-dark QR codes (common on dark screens/packaging)
        if (sink.Count == 0)
        {
            var inverted = luminance.invert();
            TryRunMultiReader(new QRCodeMultiReader(), inverted, hints, frame.Width, frame.Height, rotated90CW, sink);
            TryRunMultiReader(new GenericMultipleBarcodeReader(new MultiFormatReader { Hints = hints }), inverted, hints, frame.Width, frame.Height, rotated90CW, sink);
        }

        // 4. GlobalHistogramBinarizer fallback (better on uneven shadows / curved bottles)
        if (sink.Count == 0)
        {
            try
            {
                var globalBmp = new BinaryBitmap(new GlobalHistogramBinarizer(luminance));
                var single = new MultiFormatReader().decode(globalBmp, hints);
                if (single is not null)
                    AddIfUnique(single, frame.Width, frame.Height, rotated90CW, sink);
            }
            catch { }
        }
    }

    private static void TryRunMultiReader(
        MultipleBarcodeReader reader,
        LuminanceSource luminance,
        IDictionary<DecodeHintType, object> hints,
        int width,
        int height,
        bool rotated90CW,
        List<RawDetection> sink)
    {
        try
        {
            var bitmap = new BinaryBitmap(new HybridBinarizer(luminance));
            var results = reader.decodeMultiple(bitmap, hints);
            if (results is null) return;
            foreach (var r in results)
            {
                if (r is not null)
                    AddIfUnique(r, width, height, rotated90CW, sink);
            }
        }
        catch
        {
            // ZXing throws NotFoundException / ReaderException when no code matches; expected
        }
    }

    private static void AddIfUnique(Result r, int width, int height, bool rotated90CW, List<RawDetection> sink)
    {
        var text = r.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;

        var bounds = ComputeNormalizedBounds(r.ResultPoints, width, height, rotated90CW);

        // Avoid duplicate entries from QRCodeMultiReader + GenericMultipleBarcodeReader
        foreach (var existing in sink)
        {
            if (string.Equals(existing.Text, text, StringComparison.Ordinal) && existing.Format == r.BarcodeFormat)
            {
                // If same text & format and close (or no distinct bounds), skip duplicate
                if (!existing.Bounds.HasValue || !bounds.HasValue)
                    return;
                var c1 = new System.Windows.Point(existing.Bounds.Value.X + existing.Bounds.Value.Width / 2, existing.Bounds.Value.Y + existing.Bounds.Value.Height / 2);
                var c2 = new System.Windows.Point(bounds.Value.X + bounds.Value.Width / 2, bounds.Value.Y + bounds.Value.Height / 2);
                if ((c1 - c2).Length < 0.12)
                    return;
            }
        }

        sink.Add(new RawDetection(r.BarcodeFormat, text, bounds));
    }

    private static Rect? ComputeNormalizedBounds(ResultPoint[]? points, int width, int height, bool rotated90CW)
    {
        if (points is null || points.Length == 0 || width <= 0 || height <= 0) return null;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var pt in points)
        {
            if (pt is null) continue;
            double nx = Math.Clamp(pt.X / width, 0.0, 1.0);
            double ny = Math.Clamp(pt.Y / height, 0.0, 1.0);

            if (rotated90CW)
            {
                // Inverse of 90° CW rotation: (x', y') = (1 - y, x) => (x, y) = (y', 1 - x')
                (nx, ny) = (ny, 1.0 - nx);
            }

            if (nx < minX) minX = nx;
            if (ny < minY) minY = ny;
            if (nx > maxX) maxX = nx;
            if (ny > maxY) maxY = ny;
        }

        if (minX > maxX || minY > maxY) return null;

        // Give 1D barcodes (where points lie on a single scanline) a visible minimum box height/padding
        double padX = Math.Max(0.025, (maxX - minX) * 0.12);
        double padY = Math.Max(0.03, (maxY - minY) * 0.14);

        double x0 = Math.Clamp(minX - padX, 0.0, 1.0);
        double y0 = Math.Clamp(minY - padY, 0.0, 1.0);
        double x1 = Math.Clamp(maxX + padX, 0.0, 1.0);
        double y1 = Math.Clamp(maxY + padY, 0.0, 1.0);

        return new Rect(x0, y0, Math.Max(0.04, x1 - x0), Math.Max(0.04, y1 - y0));
    }

    private static (string? Url, bool IsPureUrl) ExtractSafeHttpUrl(string text)
    {
        var trimmed = text.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var directUri) &&
            (directUri.Scheme == Uri.UriSchemeHttp || directUri.Scheme == Uri.UriSchemeHttps))
        {
            return (directUri.AbsoluteUri, true);
        }

        var match = EmbeddedUrlRegex().Match(trimmed);
        if (match.Success &&
            Uri.TryCreate(match.Value, UriKind.Absolute, out var embeddedUri) &&
            (embeddedUri.Scheme == Uri.UriSchemeHttp || embeddedUri.Scheme == Uri.UriSchemeHttps))
        {
            return (embeddedUri.AbsoluteUri, false);
        }

        return (null, false);
    }

    private static string FormatFriendlyName(BarcodeFormat fmt) => fmt switch
    {
        BarcodeFormat.QR_CODE => "二维码",
        BarcodeFormat.EAN_13 => "EAN-13",
        BarcodeFormat.EAN_8 => "EAN-8",
        BarcodeFormat.UPC_A => "UPC-A",
        BarcodeFormat.UPC_E => "UPC-E",
        BarcodeFormat.CODE_128 => "Code 128",
        BarcodeFormat.CODE_39 => "Code 39",
        BarcodeFormat.CODE_93 => "Code 93",
        BarcodeFormat.ITF => "ITF 条码",
        BarcodeFormat.CODABAR => "Codabar",
        BarcodeFormat.DATA_MATRIX => "DataMatrix",
        BarcodeFormat.PDF_417 => "PDF417",
        BarcodeFormat.AZTEC => "Aztec",
        BarcodeFormat.RSS_14 => "GS1 条码",
        _ => fmt.ToString()
    };
}
