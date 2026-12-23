using System.Windows;

namespace SnapBeam.Models;

public enum OcrLanguageMode
{
    Auto,     // PP-OCRv5 Server (中/日/英/手写/标点) + 自动韩语识别融合
    CjkEn,    // PP-OCRv5 Server (中/日/英/手写/标点 高精度)
    KoreanEn  // PP-OCRv5 Korean (韩语/英文/标点)
}

public sealed class OcrLineResult
{
    public int Index { get; init; }
    public string Text { get; init; } = string.Empty;
    public float Confidence { get; init; }
    public string ScriptTag { get; init; } = "中/日/英";
    public Rect? NormalizedBounds { get; init; }

    public string IndexBadge => $"#{Index}";
    public string ConfidenceText => $"{Math.Clamp((int)Math.Round(Confidence * 100), 0, 100)}%";
}

public sealed class OcrRecognitionResult
{
    public List<OcrLineResult> Lines { get; init; } = [];
    public string FullText { get; init; } = string.Empty;
    public string MergedParagraphText { get; init; } = string.Empty;
    public long ElapsedMs { get; init; }
    public OcrLanguageMode Mode { get; init; }
    public bool UsedKoreanFallback { get; init; }

    public int LineCount => Lines.Count;
    public int CharCount => FullText.Replace("\r", "").Replace("\n", "").Length;
}

public sealed record OcrDownloadProgress(
    string FileName,
    int FileIndex,
    int TotalFiles,
    double OverallPercent,
    string StatusText);
