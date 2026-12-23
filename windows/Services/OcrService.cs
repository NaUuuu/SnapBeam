using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RapidOcrNet;
using SkiaSharp;
using SnapBeam.Models;

namespace SnapBeam.Services;

/// <summary>
/// High-accuracy local OCR engine powered by PP-OCRv5 Server (Simplified/Traditional Chinese,
/// Japanese Hiragana/Katakana/Kanji, English, full punctuation, photographed scenes &amp; handwriting)
/// seamlessly fused with PP-OCRv5 Korean (11,172 Hangul syllables + English).
/// </summary>
public sealed class OcrService : IDisposable
{
    private readonly OcrModelManager _modelManager;
    private readonly object _initLock = new();
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);

    private RapidOcr? _cjkOcr;
    private TextRecognizer? _koreanRec;
    private bool _disposed;

    public OcrModelManager ModelManager => _modelManager;

    public OcrService(OcrModelManager modelManager)
    {
        _modelManager = modelManager;
    }

    public bool IsCoreReady => _modelManager.IsCoreReady();
    public bool IsKoreanReady => _modelManager.IsKoreanReady();

    private void EnsureEnginesInitialized(OcrLanguageMode mode)
    {
        lock (_initLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OcrService));

            if (!_modelManager.IsCoreReady())
                throw new InvalidOperationException("OCR 核心模型尚未下载，请先下载模型后再识别。");

            int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

            if (_cjkOcr is null)
            {
                var v6ModelSet = RapidOcrModelSet.PPOCRv6Small with
                {
                    DetModelPath = _modelManager.GetPath(OcrModelManager.DetFileName),
                    ClsModelPath = _modelManager.GetPath(OcrModelManager.ClsFileName),
                    RecModelPath = _modelManager.GetPath(OcrModelManager.RecV6FileName),
                    KeysPath = _modelManager.GetPath(OcrModelManager.DictV6FileName)
                };
                var ocr = new RapidOcr();
                ocr.InitModels(v6ModelSet, numThread: threads);
                _cjkOcr = ocr;
            }

            if ((mode is OcrLanguageMode.Auto or OcrLanguageMode.KoreanEn) &&
                _koreanRec is null && _modelManager.IsKoreanReady())
            {
                var rec = new TextRecognizer();
                rec.InitModel(
                    path: _modelManager.GetPath(OcrModelManager.RecKoreanFileName),
                    keysPath: _modelManager.GetPath(OcrModelManager.DictKoreanFileName),
                    numThread: threads);
                _koreanRec = rec;
            }
        }
    }

    /// <summary>
    /// Runs high-accuracy OCR asynchronously off the UI thread.
    /// </summary>
    public async Task<OcrRecognitionResult> RecognizeAsync(
        BitmapSource source,
        OcrLanguageMode mode,
        IProgress<(int Completed, int Total, string Stage)>? progress = null,
        CancellationToken ct = default)
    {
        // Convert WPF BitmapSource to SKBitmap on caller thread quickly before hopping to thread pool
        var skBitmap = ConvertToSkBitmap(source, maxDimension: 2400);

        return await Task.Run(async () =>
        {
            await _inferenceLock.WaitAsync(ct);
            try
            {
                using (skBitmap)
                {
                    var sw = Stopwatch.StartNew();
                    progress?.Report((0, 0, "正在加载高精度 OCR 引擎..."));
                    EnsureEnginesInitialized(mode);
                    ct.ThrowIfCancellationRequested();

                    progress?.Report((0, 0, "正在检测文字区域..."));

                    // Official PP-OCRv6 preprocessing (short-side adaptive 736, no outer border distortion)
                    // with sequential rec so ONNX Runtime intra-op thread pool runs at peak throughput without contention.
                    var detOptions = RapidOcrOptions.PPOCRv6 with
                    {
                        BoxScoreThresh = 0.45f,
                        BoxThresh = 0.28f,
                        UnClipRatio = 1.6f,
                        DoAngle = true,
                        MostAngle = false,
                        ClsThresh = 0.90f,
                        ClsPreserveAspectRatio = true,
                        TextScore = 0.0f, // Filter after optional Korean fusion so Hangul boxes aren't dropped prematurely
                        RecMaxDegreeOfParallelism = 1
                    };

                    var lineProgress = new Progress<(int Completed, int Total)>(p =>
                    {
                        progress?.Report((p.Completed, p.Total, $"正在识别文字 ({p.Completed}/{p.Total} 行)..."));
                    });

                    List<RawOcrBox> rawBoxes;
                    bool usedKoreanFallback = false;

                    if (mode == OcrLanguageMode.KoreanEn && _koreanRec is not null)
                    {
                        rawBoxes = RunKoreanOnly(skBitmap, detOptions, 1, lineProgress, ct);
                        usedKoreanFallback = true;
                    }
                    else
                    {
                        var cjkResult = _cjkOcr!.Detect(skBitmap, detOptions, lineProgress, ct);
                        rawBoxes = ExtractRawBoxes(cjkResult);

                        if (mode == OcrLanguageMode.Auto && _koreanRec is not null && rawBoxes.Count > 0)
                        {
                            usedKoreanFallback = ApplyKoreanFusion(skBitmap, rawBoxes, 1, progress, ct);
                        }
                    }

                    ct.ThrowIfCancellationRequested();

                    // Filter low-noise garbage while preserving real handwritten & punctuation lines
                    var filtered = rawBoxes
                        .Where(b => !string.IsNullOrWhiteSpace(b.Text) && b.Confidence >= 0.35f)
                        .ToList();

                    var arranged = ArrangeReadingOrderAndBuild(filtered, skBitmap.Width, skBitmap.Height, sw.ElapsedMilliseconds, mode, usedKoreanFallback);
                    return arranged;
                }
            }
            finally
            {
                _inferenceLock.Release();
            }
        }, ct);
    }

    private sealed class RawOcrBox
    {
        public required SKPointI[] Points { get; init; }
        public required string Text { get; set; }
        public required float Confidence { get; set; }
        public required int AngleIndex { get; init; }
        public bool FromKoreanModel { get; set; }
    }

    private static List<RawOcrBox> ExtractRawBoxes(OcrResult result)
    {
        var list = new List<RawOcrBox>(result.TextBlocks.Length);
        foreach (var blk in result.TextBlocks)
        {
            float score = blk.CharScores is { Length: > 0 } ? blk.CharScores.Average() : 0f;
            list.Add(new RawOcrBox
            {
                Points = blk.BoxPoints,
                Text = (blk.Text ?? string.Empty).Trim(),
                Confidence = score,
                AngleIndex = blk.AngleIndex
            });
        }
        return list;
    }

    private List<RawOcrBox> RunKoreanOnly(
        SKBitmap src,
        RapidOcrOptions options,
        int recParallel,
        IProgress<(int Completed, int Total)> progress,
        CancellationToken ct)
    {
        var boxes = _cjkOcr!.DetectBoxes(src, options, ct);
        if (boxes.Count == 0) return [];

        var crops = new SKBitmap[boxes.Count];
        try
        {
            for (int i = 0; i < boxes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                crops[i] = CropPolygonBox(src, boxes[i].BoxPoints, rotate180: false);
            }

            var lines = _koreanRec!.GetTextLines(crops, recParallel, progress, ct);
            var list = new List<RawOcrBox>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                float score = lines[i].CharScores is { Length: > 0 } scores ? scores.Average() : 0f;
                string lineText = lines[i].Chars is { Length: > 0 } chars ? string.Concat(chars).Trim() : string.Empty;
                list.Add(new RawOcrBox
                {
                    Points = boxes[i].BoxPoints,
                    Text = lineText,
                    Confidence = score,
                    AngleIndex = 0,
                    FromKoreanModel = true
                });
            }
            return list;
        }
        finally
        {
            foreach (var c in crops) c?.Dispose();
        }
    }

    private bool ApplyKoreanFusion(
        SKBitmap src,
        List<RawOcrBox> boxes,
        int recParallel,
        IProgress<(int Completed, int Total, string Stage)>? progress,
        CancellationToken ct)
    {
        // Step 1: Check lines where PP-OCRv5 CJK had uncertain confidence (< 0.87) or empty output
        var candidateIndices = new List<int>();
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            if (string.IsNullOrWhiteSpace(b.Text) || b.Confidence < 0.87f)
                candidateIndices.Add(i);
        }

        if (candidateIndices.Count == 0) return false;

        progress?.Report((0, candidateIndices.Count, "正在自动校验韩语文字..."));
        int koreanWins = EvaluateKoreanSubset(src, boxes, candidateIndices, recParallel, ct);

        // Step 2: If a meaningful portion of the photo is Korean, verify remaining lines too
        // (catches short Hangul syllables that occasionally resemble simple Kanji strokes)
        if (koreanWins >= 2 || (boxes.Count > 0 && koreanWins >= Math.Ceiling(boxes.Count * 0.30)))
        {
            var remaining = new List<int>();
            var checkedSet = candidateIndices.ToHashSet();
            for (int i = 0; i < boxes.Count; i++)
            {
                if (!checkedSet.Contains(i) && boxes[i].Confidence < 0.94f && !ContainsJapaneseKana(boxes[i].Text))
                    remaining.Add(i);
            }
            if (remaining.Count > 0)
            {
                koreanWins += EvaluateKoreanSubset(src, boxes, remaining, recParallel, ct);
            }
        }

        return koreanWins > 0;
    }

    private int EvaluateKoreanSubset(
        SKBitmap src,
        List<RawOcrBox> boxes,
        List<int> indices,
        int recParallel,
        CancellationToken ct)
    {
        var crops = new SKBitmap[indices.Count];
        try
        {
            for (int i = 0; i < indices.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var b = boxes[indices[i]];
                crops[i] = CropPolygonBox(src, b.Points, rotate180: b.AngleIndex == 1);
            }

            var koLines = _koreanRec!.GetTextLines(crops, recParallel, null, ct);
            int wins = 0;

            for (int i = 0; i < indices.Count; i++)
            {
                var box = boxes[indices[i]];
                var koText = koLines[i].Chars is { Length: > 0 } chars ? string.Concat(chars).Trim() : string.Empty;
                float koScore = koLines[i].CharScores is { Length: > 0 } scores ? scores.Average() : 0f;

                if (string.IsNullOrWhiteSpace(koText)) continue;

                bool hasHangul = ContainsHangul(koText);
                bool adopt = false;

                if (hasHangul)
                {
                    // Hangul doesn't exist in CJK dict; if Korean model reads Hangul confidently, prefer it
                    if (koScore >= 0.62f && (koScore >= box.Confidence - 0.04f || box.Confidence < 0.80f))
                        adopt = true;
                }
                else if (string.IsNullOrWhiteSpace(box.Text) && koScore >= 0.55f)
                {
                    adopt = true;
                }
                else if (box.Confidence < 0.50f && koScore > box.Confidence + 0.12f)
                {
                    adopt = true;
                }

                if (adopt)
                {
                    box.Text = koText;
                    box.Confidence = koScore;
                    box.FromKoreanModel = true;
                    wins++;
                }
            }

            return wins;
        }
        finally
        {
            foreach (var c in crops) c?.Dispose();
        }
    }

    /// <summary>
    /// Crops a quadrilateral text box cleanly into an upright horizontal SKBitmap for recognition.
    /// Uses affine/perspective alignment when tilted, and rotates vertical text boxes (h/w >= 1.5).
    /// </summary>
    private static SKBitmap CropPolygonBox(SKBitmap src, SKPointI[] pts, bool rotate180)
    {
        if (pts.Length < 4)
        {
            var fallback = new SKBitmap(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul);
            return fallback;
        }

        float wTop = Dist(pts[0], pts[1]);
        float wBot = Dist(pts[3], pts[2]);
        float hLeft = Dist(pts[0], pts[3]);
        float hRight = Dist(pts[1], pts[2]);

        int cropW = Math.Max(8, (int)Math.Round(Math.Max(wTop, wBot)));
        int cropH = Math.Max(8, (int)Math.Round(Math.Max(hLeft, hRight)));

        // Compute oriented crop by rotating around box top-left angle (fast, crisp, handles skewed phone photos)
        float angleRad = MathF.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X);
        float angleDeg = angleRad * (180f / MathF.PI);

        // Add subtle 2px margin so edge strokes / punctuation aren't clipped
        int pad = 2;
        var cropped = new SKBitmap(cropW + pad * 2, cropH + pad * 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(cropped))
        {
            canvas.Clear(SKColors.White);
            canvas.Translate(pad, pad);
            canvas.RotateDegrees(-angleDeg);
            canvas.Translate(-pts[0].X, -pts[0].Y);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(src, 0, 0, paint);
        }

        // Handle vertical text strip (common in Japanese/Chinese vertical columns)
        if (cropH >= cropW * 1.5f)
        {
            var rotated = RotateBitmap90CCW(cropped);
            cropped.Dispose();
            cropped = rotated;
        }

        if (rotate180)
        {
            var flipped = RotateBitmap180(cropped);
            cropped.Dispose();
            cropped = flipped;
        }

        return cropped;
    }

    private static float Dist(SKPointI a, SKPointI b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static SKBitmap RotateBitmap90CCW(SKBitmap src)
    {
        var dst = new SKBitmap(src.Height, src.Width, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(dst);
        canvas.Translate(0, dst.Height);
        canvas.RotateDegrees(-90);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    private static SKBitmap RotateBitmap180(SKBitmap src)
    {
        var dst = new SKBitmap(src.Width, src.Height, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(dst);
        canvas.Translate(dst.Width, dst.Height);
        canvas.RotateDegrees(180);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    private static OcrRecognitionResult ArrangeReadingOrderAndBuild(
        List<RawOcrBox> boxes,
        int imgWidth,
        int imgHeight,
        long elapsedMs,
        OcrLanguageMode mode,
        bool usedKoreanFallback)
    {
        if (boxes.Count == 0)
        {
            return new OcrRecognitionResult
            {
                Lines = [],
                FullText = string.Empty,
                MergedParagraphText = string.Empty,
                ElapsedMs = elapsedMs,
                Mode = mode,
                UsedKoreanFallback = usedKoreanFallback
            };
        }

        // Compute bounding boxes in image pixels
        var items = boxes.Select(b =>
        {
            int minX = b.Points.Min(p => p.X);
            int maxX = b.Points.Max(p => p.X);
            int minY = b.Points.Min(p => p.Y);
            int maxY = b.Points.Max(p => p.Y);
            double cy = (minY + maxY) / 2.0;
            double h = Math.Max(1.0, maxY - minY);
            return (Box: b, MinX: minX, MaxX: maxX, MinY: minY, MaxY: maxY, CenterY: cy, Height: h);
        }).OrderBy(x => x.CenterY).ToList();

        // Cluster boxes that sit on the same visual horizontal line
        var visualRows = new List<List<(RawOcrBox Box, int MinX, int MaxX, int MinY, int MaxY, double CenterY, double Height)>>();
        foreach (var item in items)
        {
            var matchingRow = visualRows.LastOrDefault(row =>
            {
                double rowCy = row.Average(r => r.CenterY);
                double rowH = row.Average(r => r.Height);
                return Math.Abs(item.CenterY - rowCy) <= Math.Max(rowH, item.Height) * 0.52;
            });

            if (matchingRow is not null)
                matchingRow.Add(item);
            else
                visualRows.Add([item]);
        }

        var orderedLines = new List<OcrLineResult>(items.Count);
        var fullTextBuilder = new StringBuilder();
        var mergedBuilder = new StringBuilder();

        int idx = 1;
        foreach (var row in visualRows)
        {
            row.Sort((a, b) => a.MinX.CompareTo(b.MinX));

            var rowTextBuilder = new StringBuilder();
            for (int j = 0; j < row.Count; j++)
            {
                var seg = row[j];
                if (j > 0)
                {
                    var prev = row[j - 1];
                    int gap = seg.MinX - prev.MaxX;
                    bool needsSpace = gap > seg.Height * 0.45 ||
                                      (IsLatinWordBoundary(prev.Box.Text, seg.Box.Text));
                    if (needsSpace) rowTextBuilder.Append(' ');
                }
                rowTextBuilder.Append(seg.Box.Text);

                Rect? normRect = null;
                if (imgWidth > 0 && imgHeight > 0)
                {
                    double nx = Math.Clamp((double)seg.MinX / imgWidth, 0, 1);
                    double ny = Math.Clamp((double)seg.MinY / imgHeight, 0, 1);
                    double nw = Math.Clamp((double)(seg.MaxX - seg.MinX) / imgWidth, 0.01, 1 - nx);
                    double nh = Math.Clamp((double)(seg.MaxY - seg.MinY) / imgHeight, 0.01, 1 - ny);
                    normRect = new Rect(nx, ny, nw, nh);
                }

                orderedLines.Add(new OcrLineResult
                {
                    Index = idx++,
                    Text = seg.Box.Text,
                    Confidence = seg.Box.Confidence,
                    ScriptTag = ClassifyScript(seg.Box.Text),
                    NormalizedBounds = normRect
                });
            }

            var rowStr = rowTextBuilder.ToString().Trim();
            if (string.IsNullOrEmpty(rowStr)) continue;

            if (fullTextBuilder.Length > 0)
                fullTextBuilder.AppendLine();
            fullTextBuilder.Append(rowStr);

            if (mergedBuilder.Length > 0)
            {
                char prevLast = mergedBuilder[^1];
                char nextFirst = rowStr[0];
                if (ShouldInsertSpaceBetween(prevLast, nextFirst))
                    mergedBuilder.Append(' ');
            }
            mergedBuilder.Append(rowStr);
        }

        return new OcrRecognitionResult
        {
            Lines = orderedLines,
            FullText = fullTextBuilder.ToString(),
            MergedParagraphText = mergedBuilder.ToString(),
            ElapsedMs = elapsedMs,
            Mode = mode,
            UsedKoreanFallback = usedKoreanFallback
        };
    }

    private static bool IsLatinWordBoundary(string prev, string next)
    {
        if (string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(next)) return false;
        return ShouldInsertSpaceBetween(prev[^1], next[0]);
    }

    private static bool ShouldInsertSpaceBetween(char a, char b)
    {
        if (char.IsWhiteSpace(a) || char.IsWhiteSpace(b)) return false;
        // Never insert spaces between CJK/Kana characters or CJK punctuation
        if (IsCjkOrKana(a) || IsCjkOrKana(b)) return false;
        // Insert space between Hangul words across lines, or Latin/digit words
        return (char.IsLetterOrDigit(a) || IsHangul(a)) && (char.IsLetterOrDigit(b) || IsHangul(b));
    }

    private static bool IsCjkOrKana(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\u3040' && c <= '\u30FF') ||
        (c >= '\u3000' && c <= '\u303F') ||
        (c >= '\uFF00' && c <= '\uFFEF');

    private static bool IsHangul(char c) =>
        (c >= '\uAC00' && c <= '\uD7AF') || (c >= '\u3130' && c <= '\u318F');

    private static bool ContainsHangul(string text)
    {
        foreach (char c in text)
            if (IsHangul(c)) return true;
        return false;
    }

    private static bool ContainsJapaneseKana(string text)
    {
        foreach (char c in text)
            if (c >= '\u3040' && c <= '\u30FF') return true;
        return false;
    }

    private static string ClassifyScript(string text)
    {
        bool hasZh = false, hasKana = false, hasKo = false, hasEn = false;
        foreach (char c in text)
        {
            if (c >= '\uAC00' && c <= '\uD7AF') hasKo = true;
            else if (c >= '\u3040' && c <= '\u30FF') hasKana = true;
            else if (c >= '\u4E00' && c <= '\u9FFF') hasZh = true;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) hasEn = true;
        }

        if (hasKo && !hasZh && !hasKana) return "韩语";
        if (hasKana) return "日语";
        if (hasZh && hasEn) return "中/英";
        if (hasZh) return "中文";
        if (hasEn) return "English";
        return "文本";
    }

    private static SKBitmap ConvertToSkBitmap(BitmapSource source, int maxDimension)
    {
        BitmapSource working = source;
        int longest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longest > maxDimension && longest > 0)
        {
            double scale = (double)maxDimension / longest;
            working = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        var bgra = working.Format == PixelFormats.Bgra32
            ? working
            : new FormatConvertedBitmap(working, PixelFormats.Bgra32, null, 0);

        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[h * stride];
        bgra.CopyPixels(pixels, stride, 0);

        var skBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, skBmp.GetPixels(), pixels.Length);
        return skBmp;
    }

    public void Dispose()
    {
        lock (_initLock)
        {
            if (_disposed) return;
            _disposed = true;
            _cjkOcr?.Dispose();
            _cjkOcr = null;
            _koreanRec?.Dispose();
            _koreanRec = null;
        }
        _inferenceLock.Dispose();
    }
}
