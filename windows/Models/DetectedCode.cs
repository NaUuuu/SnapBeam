using System.Windows;

namespace SnapBeam.Models;

public sealed class DetectedCode
{
    public int Index { get; init; }
    public string IndexBadge => $"#{Index}";
    public string FormatLabel { get; init; } = "QR";
    public string RawText { get; init; } = string.Empty;
    public string? UrlToOpen { get; init; }
    public bool HasUrl => !string.IsNullOrWhiteSpace(UrlToOpen);
    public bool IsPureUrl { get; init; }

    /// <summary>
    /// Normalized bounding box [0..1] in image coordinates for non-intrusive hover highlighting.
    /// </summary>
    public Rect? NormalizedBounds { get; init; }

    public string SingleLinePreview
    {
        get
        {
            var single = RawText.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return single.Length > 68 ? single[..68] + "…" : single;
        }
    }
}
