using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace SnapBeam.Controls;

public enum EditorTool
{
    DragOut,
    Crop,
    Pen,
    Arrow,
    Rectangle,
    Mosaic,
    Text
}

public enum CropAspectPreset
{
    Free,
    Original,
    Square1x1,
    Ratio4x3,
    Ratio16x9
}

/// <summary>
/// Windows 11 Photos style interactive image viewer &amp; quick editor:
/// - Direct drag-out to external Windows apps (OLE DoDragDrop)
/// - Immediate interactive Crop Box with 8 drag handles (4 corners + 4 edges), interior pan,
///   3x3 rule-of-thirds grid, live dimension badge, and aspect ratio presets
/// - Bulletproof Pen, Arrow, Rectangle, Pixelate Mosaic, Text annotations
/// - Rotate 90°, Flip, Zoom slider sync, and multi-level Undo/Redo
/// </summary>
public sealed class ImageEditorCanvas : Grid
{
    private enum CropDragHandle
    {
        None,
        Move,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }

    private readonly System.Windows.Controls.Image _imageView;
    private readonly Canvas _overlayCanvas;
    private readonly Grid _stageGrid;
    private readonly ScaleTransform _zoomTransform;
    private readonly TranslateTransform _panTransform;

    private readonly Stack<BitmapSource> _undoStack = new();
    private readonly Stack<BitmapSource> _redoStack = new();
    private const int MaxUndoDepth = 20;

    private BitmapSource? _currentBitmap;
    private EditorTool _activeTool = EditorTool.DragOut;
    private System.Windows.Media.Color _strokeColor = System.Windows.Media.Color.FromRgb(239, 68, 68);
    private double _strokeThickness = 4.0;
    private double _zoom = 1.0;

    // Pointer state
    private bool _isPointerDown;
    private System.Windows.Point _dragStartScreen;
    private System.Windows.Point _dragStartImage;
    private bool _didInitiateExternalDrag;

    // Live drawing previews
    private Polyline? _activePolyline;
    private readonly List<System.Windows.Point> _activePenPoints = [];
    private Shape? _activePreviewShape;
    private Path? _activeArrowPath;

    // Interactive Crop state (in image pixel coordinates)
    private Rect _cropRect = Rect.Empty;
    private Rect _cropRectAtDragStart = Rect.Empty;
    private CropDragHandle _activeCropHandle = CropDragHandle.None;
    private CropAspectPreset _cropAspect = CropAspectPreset.Free;
    private readonly List<UIElement> _cropVisuals = [];

    // Non-intrusive QR/Barcode hover highlight visuals (always IsHitTestVisible=False)
    private Rect? _highlightNormBounds;
    private string? _highlightBadgeText;
    private readonly List<UIElement> _highlightVisuals = [];

    // Text input state
    private System.Windows.Controls.TextBox? _activeTextBox;
    private System.Windows.Point _textImagePoint;

    public event Action<BitmapSource>? BitmapModified;
    public event Action? UndoRedoStateChanged;
    public event Action? ExternalDragRequested;
    public event Action<bool>? CropModeChanged;
    public event Action<double>? ZoomChanged;

    public BitmapSource? CurrentBitmap => _currentBitmap;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public bool HasActiveCrop => _activeTool == EditorTool.Crop && _cropRect.Width >= 8 && _cropRect.Height >= 8;
    public double ZoomLevel => _zoom;

    public EditorTool ActiveTool
    {
        get => _activeTool;
        set
        {
            if (_activeTool == value) return;
            CommitActiveTextBox();
            ClearCropOverlay();
            ClearCodeHighlight();
            _activeTool = value;

            if (_activeTool == EditorTool.Crop && _currentBitmap is not null)
            {
                ResetZoom();
                _cropAspect = CropAspectPreset.Free;
                InitDefaultCropBox();
            }

            UpdateCursor();
            CropModeChanged?.Invoke(_activeTool == EditorTool.Crop);
        }
    }

    public System.Windows.Media.Color StrokeColor
    {
        get => _strokeColor;
        set => _strokeColor = value;
    }

    public double StrokeThickness
    {
        get => _strokeThickness;
        set => _strokeThickness = Math.Clamp(value, 2.0, 24.0);
    }

    public ImageEditorCanvas()
    {
        Background = System.Windows.Media.Brushes.Transparent;
        ClipToBounds = true;

        _zoomTransform = new ScaleTransform(1, 1);
        _panTransform = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(_zoomTransform);
        tg.Children.Add(_panTransform);

        _imageView = new System.Windows.Controls.Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(_imageView, BitmapScalingMode.HighQuality);

        _overlayCanvas = new Canvas
        {
            Background = System.Windows.Media.Brushes.Transparent,
            IsHitTestVisible = true,
            ClipToBounds = false
        };

        _stageGrid = new Grid
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            RenderTransform = tg,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5)
        };

        _stageGrid.Children.Add(_imageView);
        _stageGrid.Children.Add(_overlayCanvas);
        Children.Add(_stageGrid);

        _overlayCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        _overlayCanvas.MouseMove += OnCanvasMouseMove;
        _overlayCanvas.MouseLeftButtonUp += OnCanvasMouseUp;
        MouseWheel += OnMouseWheelZoom;
        SizeChanged += (_, _) => FitStageToViewport();

        UpdateCursor();
    }

    public void LoadBitmap(BitmapSource? bitmap)
    {
        CommitActiveTextBox();
        ClearCropOverlay();
        ClearCodeHighlight();
        _undoStack.Clear();
        _redoStack.Clear();

        _currentBitmap = bitmap;
        _imageView.Source = bitmap;
        ResetZoom();
        FitStageToViewport();
        UndoRedoStateChanged?.Invoke();
    }

    public void ResetZoom() => SetZoom(1.0);

    public void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.25, 4.0);
        _zoomTransform.ScaleX = _zoom;
        _zoomTransform.ScaleY = _zoom;
        if (Math.Abs(_zoom - 1.0) < 0.03)
        {
            _panTransform.X = 0;
            _panTransform.Y = 0;
        }
        ZoomChanged?.Invoke(_zoom);
    }

    public void ZoomBy(double factor) => SetZoom(_zoom * factor);

    private void FitStageToViewport()
    {
        if (_currentBitmap is null || ActualWidth < 20 || ActualHeight < 20)
        {
            _stageGrid.Width = 0;
            _stageGrid.Height = 0;
            return;
        }

        double pad = 16;
        double availW = Math.Max(40, ActualWidth - pad * 2);
        double availH = Math.Max(40, ActualHeight - pad * 2);
        double imgW = _currentBitmap.PixelWidth;
        double imgH = _currentBitmap.PixelHeight;
        if (imgW <= 0 || imgH <= 0) return;

        double scale = Math.Min(availW / imgW, availH / imgH);
        double displayW = Math.Max(20, imgW * scale);
        double displayH = Math.Max(20, imgH * scale);

        _stageGrid.Width = displayW;
        _stageGrid.Height = displayH;
        _imageView.Width = displayW;
        _imageView.Height = displayH;
        _overlayCanvas.Width = displayW;
        _overlayCanvas.Height = displayH;

        if (_activeTool == EditorTool.Crop && !_cropRect.IsEmpty)
            RedrawCropVisual();

        if (_highlightNormBounds.HasValue)
            RedrawCodeHighlight();
    }

    public void HighlightNormalizedRegion(Rect? normalizedBounds, string? badgeText = null)
    {
        _highlightNormBounds = normalizedBounds;
        _highlightBadgeText = badgeText;
        RedrawCodeHighlight();
    }

    public void ClearCodeHighlight()
    {
        _highlightNormBounds = null;
        _highlightBadgeText = null;
        foreach (var el in _highlightVisuals)
            _overlayCanvas.Children.Remove(el);
        _highlightVisuals.Clear();
    }

    private void RedrawCodeHighlight()
    {
        foreach (var el in _highlightVisuals)
            _overlayCanvas.Children.Remove(el);
        _highlightVisuals.Clear();

        if (!_highlightNormBounds.HasValue || _overlayCanvas.Width <= 0 || _overlayCanvas.Height <= 0)
            return;

        var norm = _highlightNormBounds.Value;
        double x = norm.X * _overlayCanvas.Width;
        double y = norm.Y * _overlayCanvas.Height;
        double w = Math.Max(18, norm.Width * _overlayCanvas.Width);
        double h = Math.Max(18, norm.Height * _overlayCanvas.Height);

        var accent = SnapBeam.Services.ThemeService.IsCurrentlyDark
            ? System.Windows.Media.Color.FromRgb(96, 205, 255)
            : System.Windows.Media.Color.FromRgb(0, 103, 192);
        var badgeFg = SnapBeam.Services.ThemeService.IsCurrentlyDark
            ? System.Windows.Media.Brushes.Black
            : System.Windows.Media.Brushes.White;
        var box = new System.Windows.Shapes.Rectangle
        {
            Width = w,
            Height = h,
            RadiusX = 6,
            RadiusY = 6,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = 2.2,
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, accent.R, accent.G, accent.B)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y);
        _highlightVisuals.Add(box);
        _overlayCanvas.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(_highlightBadgeText))
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(accent),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = _highlightBadgeText,
                    Foreground = badgeFg,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold
                }
            };
            Canvas.SetLeft(badge, Math.Clamp(x, 2, Math.Max(2, _overlayCanvas.Width - 36)));
            Canvas.SetTop(badge, y > 22 ? y - 20 : y + 4);
            _highlightVisuals.Add(badge);
            _overlayCanvas.Children.Add(badge);
        }
    }

    private void UpdateCursor()
    {
        _overlayCanvas.Cursor = _activeTool switch
        {
            EditorTool.DragOut => System.Windows.Input.Cursors.Hand,
            EditorTool.Text => System.Windows.Input.Cursors.IBeam,
            EditorTool.Crop => System.Windows.Input.Cursors.Arrow,
            _ => System.Windows.Input.Cursors.Cross
        };
    }

    private void PushUndoAndApply(BitmapSource nextBitmap)
    {
        if (_currentBitmap is not null)
        {
            _undoStack.Push(_currentBitmap);
            if (_undoStack.Count > MaxUndoDepth)
            {
                var kept = _undoStack.Take(MaxUndoDepth).Reverse().ToList();
                _undoStack.Clear();
                foreach (var item in kept) _undoStack.Push(item);
            }
        }

        _redoStack.Clear();
        nextBitmap.Freeze();
        _currentBitmap = nextBitmap;
        _imageView.Source = nextBitmap;
        FitStageToViewport();
        UndoRedoStateChanged?.Invoke();
        BitmapModified?.Invoke(nextBitmap);
    }

    public void Undo()
    {
        if (_undoStack.Count == 0 || _currentBitmap is null) return;
        CommitActiveTextBox();
        ClearCropOverlay();
        _redoStack.Push(_currentBitmap);
        _currentBitmap = _undoStack.Pop();
        _imageView.Source = _currentBitmap;
        FitStageToViewport();
        if (_activeTool == EditorTool.Crop) InitDefaultCropBox();
        UndoRedoStateChanged?.Invoke();
        BitmapModified?.Invoke(_currentBitmap);
    }

    public void Redo()
    {
        if (_redoStack.Count == 0 || _currentBitmap is null) return;
        CommitActiveTextBox();
        ClearCropOverlay();
        _undoStack.Push(_currentBitmap);
        _currentBitmap = _redoStack.Pop();
        _imageView.Source = _currentBitmap;
        FitStageToViewport();
        if (_activeTool == EditorTool.Crop) InitDefaultCropBox();
        UndoRedoStateChanged?.Invoke();
        BitmapModified?.Invoke(_currentBitmap);
    }

    public void Rotate(double angleDegrees)
    {
        if (_currentBitmap is null) return;
        CommitActiveTextBox();
        bool wasCrop = _activeTool == EditorTool.Crop;
        ClearCropOverlay();
        var tb = new TransformedBitmap(_currentBitmap, new RotateTransform(angleDegrees));
        var converted = new FormatConvertedBitmap(tb, PixelFormats.Pbgra32, null, 0);
        PushUndoAndApply(converted);
        if (wasCrop) InitDefaultCropBox();
    }

    public void FlipHorizontal()
    {
        if (_currentBitmap is null) return;
        CommitActiveTextBox();
        bool wasCrop = _activeTool == EditorTool.Crop;
        ClearCropOverlay();
        var tb = new TransformedBitmap(_currentBitmap, new ScaleTransform(-1, 1));
        var converted = new FormatConvertedBitmap(tb, PixelFormats.Pbgra32, null, 0);
        PushUndoAndApply(converted);
        if (wasCrop) InitDefaultCropBox();
    }

    // --- Interactive Crop Box (Windows 11 Photos Style) ---

    public void InitDefaultCropBox()
    {
        if (_currentBitmap is null) return;
        // Start with the full image framed (or clean 94% inset if desired; full image edge-to-edge matches Win11 Photos)
        double w = _currentBitmap.PixelWidth;
        double h = _currentBitmap.PixelHeight;
        _cropRect = new Rect(0, 0, w, h);
        RedrawCropVisual();
    }

    public void ResetCropBox()
    {
        _cropAspect = CropAspectPreset.Free;
        InitDefaultCropBox();
    }

    public void SetCropAspectPreset(CropAspectPreset preset)
    {
        _cropAspect = preset;
        if (_currentBitmap is null || _activeTool != EditorTool.Crop) return;

        double imgW = _currentBitmap.PixelWidth;
        double imgH = _currentBitmap.PixelHeight;

        double? ratio = GetLockedAspectRatio();
        if (ratio is null)
        {
            RedrawCropVisual();
            return;
        }

        double targetW, targetH;
        if (imgW / imgH > ratio.Value)
        {
            targetH = imgH;
            targetW = targetH * ratio.Value;
        }
        else
        {
            targetW = imgW;
            targetH = targetW / ratio.Value;
        }

        double x = (imgW - targetW) / 2.0;
        double y = (imgH - targetH) / 2.0;
        _cropRect = new Rect(x, y, targetW, targetH);
        RedrawCropVisual();
    }

    private double? GetLockedAspectRatio()
    {
        if (_currentBitmap is null) return null;
        return _cropAspect switch
        {
            CropAspectPreset.Original => (double)_currentBitmap.PixelWidth / Math.Max(1, _currentBitmap.PixelHeight),
            CropAspectPreset.Square1x1 => 1.0,
            CropAspectPreset.Ratio4x3 => 4.0 / 3.0,
            CropAspectPreset.Ratio16x9 => 16.0 / 9.0,
            _ => null
        };
    }

    public void ApplyCrop()
    {
        if (_currentBitmap is null || !HasActiveCrop) return;

        int maxW = _currentBitmap.PixelWidth;
        int maxH = _currentBitmap.PixelHeight;
        int x = Math.Clamp((int)Math.Round(_cropRect.X), 0, Math.Max(0, maxW - 1));
        int y = Math.Clamp((int)Math.Round(_cropRect.Y), 0, Math.Max(0, maxH - 1));
        int w = Math.Clamp((int)Math.Round(_cropRect.Width), 1, Math.Max(1, maxW - x));
        int h = Math.Clamp((int)Math.Round(_cropRect.Height), 1, Math.Max(1, maxH - y));

        if (w < 4 || h < 4) return;

        var cropped = new CroppedBitmap(_currentBitmap, new Int32Rect(x, y, w, h));
        var materialized = MaterializeBitmap(cropped);
        ClearCropOverlay();
        PushUndoAndApply(materialized);
        ActiveTool = EditorTool.DragOut;
    }

    public void CancelCrop()
    {
        ClearCropOverlay();
        ActiveTool = EditorTool.DragOut;
    }

    private void ClearCropOverlay()
    {
        _cropRect = Rect.Empty;
        _activeCropHandle = CropDragHandle.None;
        foreach (var el in _cropVisuals)
            _overlayCanvas.Children.Remove(el);
        _cropVisuals.Clear();
    }

    private CropDragHandle HitTestCropHandle(System.Windows.Point canvasPt)
    {
        if (_cropRect.IsEmpty || _currentBitmap is null) return CropDragHandle.None;

        var tl = ImageToCanvasPoint(_cropRect.TopLeft);
        var br = ImageToCanvasPoint(_cropRect.BottomRight);
        double left = tl.X, top = tl.Y, right = br.X, bottom = br.Y;
        const double hit = 14.0;

        bool nearLeft = Math.Abs(canvasPt.X - left) <= hit;
        bool nearRight = Math.Abs(canvasPt.X - right) <= hit;
        bool nearTop = Math.Abs(canvasPt.Y - top) <= hit;
        bool nearBottom = Math.Abs(canvasPt.Y - bottom) <= hit;

        if (nearLeft && nearTop) return CropDragHandle.TopLeft;
        if (nearRight && nearTop) return CropDragHandle.TopRight;
        if (nearLeft && nearBottom) return CropDragHandle.BottomLeft;
        if (nearRight && nearBottom) return CropDragHandle.BottomRight;

        if (nearTop && canvasPt.X >= left - hit && canvasPt.X <= right + hit) return CropDragHandle.Top;
        if (nearBottom && canvasPt.X >= left - hit && canvasPt.X <= right + hit) return CropDragHandle.Bottom;
        if (nearLeft && canvasPt.Y >= top - hit && canvasPt.Y <= bottom + hit) return CropDragHandle.Left;
        if (nearRight && canvasPt.Y >= top - hit && canvasPt.Y <= bottom + hit) return CropDragHandle.Right;

        if (canvasPt.X > left && canvasPt.X < right && canvasPt.Y > top && canvasPt.Y < bottom)
            return CropDragHandle.Move;

        return CropDragHandle.None;
    }

    private void UpdateCropHoverCursor(System.Windows.Point canvasPt)
    {
        var handle = HitTestCropHandle(canvasPt);
        _overlayCanvas.Cursor = handle switch
        {
            CropDragHandle.TopLeft or CropDragHandle.BottomRight => System.Windows.Input.Cursors.SizeNWSE,
            CropDragHandle.TopRight or CropDragHandle.BottomLeft => System.Windows.Input.Cursors.SizeNESW,
            CropDragHandle.Top or CropDragHandle.Bottom => System.Windows.Input.Cursors.SizeNS,
            CropDragHandle.Left or CropDragHandle.Right => System.Windows.Input.Cursors.SizeWE,
            CropDragHandle.Move => System.Windows.Input.Cursors.SizeAll,
            _ => System.Windows.Input.Cursors.Arrow
        };
    }

    private void UpdateCropRectFromDrag(System.Windows.Point currentImgPt)
    {
        if (_currentBitmap is null) return;
        double imgW = _currentBitmap.PixelWidth;
        double imgH = _currentBitmap.PixelHeight;
        double minSize = Math.Min(Math.Min(imgW, imgH), Math.Max(24.0, Math.Min(imgW, imgH) * 0.05));

        double dx = currentImgPt.X - _dragStartImage.X;
        double dy = currentImgPt.Y - _dragStartImage.Y;
        var r = _cropRectAtDragStart;

        if (_activeCropHandle == CropDragHandle.Move)
        {
            double nx = Math.Clamp(r.X + dx, 0, Math.Max(0, imgW - r.Width));
            double ny = Math.Clamp(r.Y + dy, 0, Math.Max(0, imgH - r.Height));
            _cropRect = new Rect(nx, ny, r.Width, r.Height);
            RedrawCropVisual();
            return;
        }

        double left = r.Left;
        double top = r.Top;
        double right = r.Right;
        double bottom = r.Bottom;

        switch (_activeCropHandle)
        {
            case CropDragHandle.Left:
                left = Math.Clamp(r.Left + dx, 0, right - minSize);
                break;
            case CropDragHandle.Right:
                right = Math.Clamp(r.Right + dx, left + minSize, imgW);
                break;
            case CropDragHandle.Top:
                top = Math.Clamp(r.Top + dy, 0, bottom - minSize);
                break;
            case CropDragHandle.Bottom:
                bottom = Math.Clamp(r.Bottom + dy, top + minSize, imgH);
                break;
            case CropDragHandle.TopLeft:
                left = Math.Clamp(r.Left + dx, 0, right - minSize);
                top = Math.Clamp(r.Top + dy, 0, bottom - minSize);
                break;
            case CropDragHandle.TopRight:
                right = Math.Clamp(r.Right + dx, left + minSize, imgW);
                top = Math.Clamp(r.Top + dy, 0, bottom - minSize);
                break;
            case CropDragHandle.BottomLeft:
                left = Math.Clamp(r.Left + dx, 0, right - minSize);
                bottom = Math.Clamp(r.Bottom + dy, top + minSize, imgH);
                break;
            case CropDragHandle.BottomRight:
                right = Math.Clamp(r.Right + dx, left + minSize, imgW);
                bottom = Math.Clamp(r.Bottom + dy, top + minSize, imgH);
                break;
        }

        // Enforce locked aspect ratio when a preset is selected
        double? locked = GetLockedAspectRatio();
        if (locked is double ratio)
        {
            double w = right - left;
            double h = bottom - top;

            if (_activeCropHandle is CropDragHandle.Left or CropDragHandle.Right)
            {
                h = w / ratio;
                double cy = (r.Top + r.Bottom) / 2.0;
                top = Math.Clamp(cy - h / 2.0, 0, imgH - minSize);
                bottom = Math.Clamp(top + h, minSize, imgH);
                if (bottom - top < h)
                {
                    h = bottom - top;
                    w = h * ratio;
                    if (_activeCropHandle == CropDragHandle.Left) left = right - w;
                    else right = left + w;
                }
            }
            else if (_activeCropHandle is CropDragHandle.Top or CropDragHandle.Bottom)
            {
                w = h * ratio;
                double cx = (r.Left + r.Right) / 2.0;
                left = Math.Clamp(cx - w / 2.0, 0, imgW - minSize);
                right = Math.Clamp(left + w, minSize, imgW);
                if (right - left < w)
                {
                    w = right - left;
                    h = w / ratio;
                    if (_activeCropHandle == CropDragHandle.Top) top = bottom - h;
                    else bottom = top + h;
                }
            }
            else
            {
                // Corner drag: adjust height to match width/ratio while staying within image bounds
                double targetH = w / ratio;
                if (_activeCropHandle is CropDragHandle.TopLeft or CropDragHandle.TopRight)
                {
                    if (bottom - targetH < 0)
                    {
                        top = 0;
                        targetH = bottom;
                        w = targetH * ratio;
                        if (_activeCropHandle == CropDragHandle.TopLeft) left = Math.Max(0, right - w);
                        else right = Math.Min(imgW, left + w);
                    }
                    else
                    {
                        top = bottom - targetH;
                    }
                }
                else
                {
                    if (top + targetH > imgH)
                    {
                        bottom = imgH;
                        targetH = bottom - top;
                        w = targetH * ratio;
                        if (_activeCropHandle == CropDragHandle.BottomLeft) left = Math.Max(0, right - w);
                        else right = Math.Min(imgW, left + w);
                    }
                    else
                    {
                        bottom = top + targetH;
                    }
                }
            }
        }

        _cropRect = new Rect(
            Math.Clamp(left, 0, imgW),
            Math.Clamp(top, 0, imgH),
            Math.Max(minSize, right - left),
            Math.Max(minSize, bottom - top));

        RedrawCropVisual();
    }

    private void RedrawCropVisual()
    {
        foreach (var el in _cropVisuals)
            _overlayCanvas.Children.Remove(el);
        _cropVisuals.Clear();

        if (_cropRect.IsEmpty || _overlayCanvas.Width <= 0 || _overlayCanvas.Height <= 0) return;

        var tl = ImageToCanvasPoint(_cropRect.TopLeft);
        var br = ImageToCanvasPoint(_cropRect.BottomRight);
        var cRect = new Rect(tl, br);

        // 1. Darkened mask outside crop area
        var outer = new RectangleGeometry(new Rect(0, 0, _overlayCanvas.Width, _overlayCanvas.Height));
        var inner = new RectangleGeometry(cRect);
        var dimPath = new Path
        {
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(160, 0, 0, 0)),
            Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner),
            IsHitTestVisible = false
        };
        AddCropVisual(dimPath);

        // 2. Subtle 3x3 rule-of-thirds grid inside crop area
        var gridBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(95, 255, 255, 255));
        for (int i = 1; i <= 2; i++)
        {
            double vx = cRect.Left + cRect.Width * i / 3.0;
            AddCropVisual(new Line { X1 = vx, Y1 = cRect.Top, X2 = vx, Y2 = cRect.Bottom, Stroke = gridBrush, StrokeThickness = 0.8, IsHitTestVisible = false });

            double hy = cRect.Top + cRect.Height * i / 3.0;
            AddCropVisual(new Line { X1 = cRect.Left, Y1 = hy, X2 = cRect.Right, Y2 = hy, Stroke = gridBrush, StrokeThickness = 0.8, IsHitTestVisible = false });
        }

        // 3. Crisp outer frame border
        var borderRect = new System.Windows.Shapes.Rectangle
        {
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 1.5,
            Width = Math.Max(1, cRect.Width),
            Height = Math.Max(1, cRect.Height),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(borderRect, cRect.Left);
        Canvas.SetTop(borderRect, cRect.Top);
        AddCropVisual(borderRect);

        // 4. Windows 11 Photos style white corner L-handles & edge midpoint bars
        double cornerLen = Math.Min(18.0, Math.Min(cRect.Width, cRect.Height) * 0.28);
        double thick = 3.5;

        // Top-Left L
        AddCropBar(cRect.Left - 1, cRect.Top - 1, cornerLen, thick);
        AddCropBar(cRect.Left - 1, cRect.Top - 1, thick, cornerLen);
        // Top-Right L
        AddCropBar(cRect.Right - cornerLen + 1, cRect.Top - 1, cornerLen, thick);
        AddCropBar(cRect.Right - thick + 1, cRect.Top - 1, thick, cornerLen);
        // Bottom-Left L
        AddCropBar(cRect.Left - 1, cRect.Bottom - thick + 1, cornerLen, thick);
        AddCropBar(cRect.Left - 1, cRect.Bottom - cornerLen + 1, thick, cornerLen);
        // Bottom-Right L
        AddCropBar(cRect.Right - cornerLen + 1, cRect.Bottom - thick + 1, cornerLen, thick);
        AddCropBar(cRect.Right - thick + 1, cRect.Bottom - cornerLen + 1, thick, cornerLen);

        // 4 Edge midpoint pills
        double edgeBarLen = Math.Min(22.0, Math.Min(cRect.Width, cRect.Height) * 0.25);
        if (edgeBarLen >= 8)
        {
            AddCropBar(cRect.Left + (cRect.Width - edgeBarLen) / 2, cRect.Top - 1.5, edgeBarLen, thick, 2);
            AddCropBar(cRect.Left + (cRect.Width - edgeBarLen) / 2, cRect.Bottom - thick + 1.5, edgeBarLen, thick, 2);
            AddCropBar(cRect.Left - 1.5, cRect.Top + (cRect.Height - edgeBarLen) / 2, thick, edgeBarLen, 2);
            AddCropBar(cRect.Right - thick + 1.5, cRect.Top + (cRect.Height - edgeBarLen) / 2, thick, edgeBarLen, 2);
        }

        // 5. Live crop size pill badge
        int pxW = (int)Math.Round(_cropRect.Width);
        int pxH = (int)Math.Round(_cropRect.Height);
        var badge = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(205, 24, 24, 24)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = $"{pxW} × {pxH}",
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.Medium
            }
        };
        double badgeX = Math.Clamp(cRect.Left + cRect.Width / 2.0 - 38, 4, Math.Max(4, _overlayCanvas.Width - 82));
        double badgeY = cRect.Bottom + 8 < _overlayCanvas.Height - 24 ? cRect.Bottom + 8 : Math.Max(6, cRect.Bottom - 28);
        Canvas.SetLeft(badge, badgeX);
        Canvas.SetTop(badge, badgeY);
        AddCropVisual(badge);
    }

    private void AddCropBar(double x, double y, double w, double h, double radius = 1)
    {
        var bar = new System.Windows.Shapes.Rectangle
        {
            Fill = System.Windows.Media.Brushes.White,
            Width = Math.Max(1, w),
            Height = Math.Max(1, h),
            RadiusX = radius,
            RadiusY = radius,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(bar, x);
        Canvas.SetTop(bar, y);
        AddCropVisual(bar);
    }

    private void AddCropVisual(UIElement el)
    {
        _cropVisuals.Add(el);
        _overlayCanvas.Children.Add(el);
    }

    // --- Pointer & Zoom Handling ---

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        if (_currentBitmap is null || _activeTool == EditorTool.Crop) return;
        ZoomBy(e.Delta > 0 ? 1.12 : 1.0 / 1.12);
        e.Handled = true;
    }

    private System.Windows.Point CanvasToImagePoint(System.Windows.Point canvasPt)
    {
        if (_currentBitmap is null || _overlayCanvas.Width <= 0 || _overlayCanvas.Height <= 0)
            return new System.Windows.Point(0, 0);

        double sx = _currentBitmap.PixelWidth / _overlayCanvas.Width;
        double sy = _currentBitmap.PixelHeight / _overlayCanvas.Height;
        return new System.Windows.Point(
            Math.Clamp(canvasPt.X * sx, 0, _currentBitmap.PixelWidth),
            Math.Clamp(canvasPt.Y * sy, 0, _currentBitmap.PixelHeight));
    }

    private System.Windows.Point ImageToCanvasPoint(System.Windows.Point imgPt)
    {
        if (_currentBitmap is null || _currentBitmap.PixelWidth <= 0 || _currentBitmap.PixelHeight <= 0)
            return new System.Windows.Point(0, 0);

        double sx = _overlayCanvas.Width / _currentBitmap.PixelWidth;
        double sy = _overlayCanvas.Height / _currentBitmap.PixelHeight;
        return new System.Windows.Point(imgPt.X * sx, imgPt.Y * sy);
    }

    private double ScaleCanvasThicknessToImage(double canvasThickness)
    {
        if (_currentBitmap is null || _overlayCanvas.Width <= 0) return canvasThickness;
        return Math.Max(2.0, canvasThickness * (_currentBitmap.PixelWidth / _overlayCanvas.Width));
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentBitmap is null) return;

        if (e.ClickCount == 2 && _activeTool == EditorTool.DragOut)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        var pt = e.GetPosition(_overlayCanvas);
        _dragStartScreen = e.GetPosition(this);
        _dragStartImage = CanvasToImagePoint(pt);
        _didInitiateExternalDrag = false;

        if (_activeTool == EditorTool.Text)
        {
            CommitActiveTextBox();
            SpawnTextBoxAt(pt, _dragStartImage);
            e.Handled = true;
            return;
        }

        CommitActiveTextBox();

        if (_activeTool == EditorTool.Crop)
        {
            _activeCropHandle = HitTestCropHandle(pt);
            if (_activeCropHandle != CropDragHandle.None)
            {
                _cropRectAtDragStart = _cropRect;
                _isPointerDown = true;
                _overlayCanvas.CaptureMouse();
            }
            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _overlayCanvas.CaptureMouse();

        switch (_activeTool)
        {
            case EditorTool.DragOut:
                break;

            case EditorTool.Pen:
                _activePenPoints.Clear();
                _activePenPoints.Add(_dragStartImage);
                _activePolyline = new Polyline
                {
                    Stroke = new SolidColorBrush(_strokeColor),
                    StrokeThickness = _strokeThickness,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                _activePolyline.Points.Add(pt);
                _overlayCanvas.Children.Add(_activePolyline);
                break;

            case EditorTool.Rectangle:
                _activePreviewShape = new System.Windows.Shapes.Rectangle
                {
                    Stroke = new SolidColorBrush(_strokeColor),
                    StrokeThickness = _strokeThickness,
                    RadiusX = 3,
                    RadiusY = 3
                };
                Canvas.SetLeft(_activePreviewShape, pt.X);
                Canvas.SetTop(_activePreviewShape, pt.Y);
                _overlayCanvas.Children.Add(_activePreviewShape);
                break;

            case EditorTool.Mosaic:
                _activePreviewShape = new System.Windows.Shapes.Rectangle
                {
                    Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255)),
                    StrokeThickness = 1.5,
                    StrokeDashArray = [4, 3],
                    Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 96, 205, 255))
                };
                Canvas.SetLeft(_activePreviewShape, pt.X);
                Canvas.SetTop(_activePreviewShape, pt.Y);
                _overlayCanvas.Children.Add(_activePreviewShape);
                break;

            case EditorTool.Arrow:
                _activeArrowPath = new Path
                {
                    Fill = new SolidColorBrush(_strokeColor),
                    Stroke = new SolidColorBrush(_strokeColor),
                    StrokeThickness = 0.5,
                    IsHitTestVisible = false
                };
                _overlayCanvas.Children.Add(_activeArrowPath);
                break;
        }

        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_currentBitmap is null) return;

        var canvasPtRaw = e.GetPosition(_overlayCanvas);

        // Update hover cursor for crop handles even when mouse button is up
        if (_activeTool == EditorTool.Crop && !_isPointerDown)
        {
            UpdateCropHoverCursor(canvasPtRaw);
            return;
        }

        if (!_isPointerDown) return;

        var screenPt = e.GetPosition(this);
        var canvasPt = new System.Windows.Point(
            Math.Clamp(canvasPtRaw.X, 0, Math.Max(0, _overlayCanvas.Width)),
            Math.Clamp(canvasPtRaw.Y, 0, Math.Max(0, _overlayCanvas.Height)));
        var imgPt = CanvasToImagePoint(canvasPt);

        if (_activeTool == EditorTool.DragOut)
        {
            if (!_didInitiateExternalDrag && (screenPt - _dragStartScreen).Length > 7)
            {
                _didInitiateExternalDrag = true;
                _isPointerDown = false;
                _overlayCanvas.ReleaseMouseCapture();
                ExternalDragRequested?.Invoke();
            }
            return;
        }

        switch (_activeTool)
        {
            case EditorTool.Crop when _activeCropHandle != CropDragHandle.None:
                UpdateCropRectFromDrag(imgPt);
                break;

            case EditorTool.Pen when _activePolyline is not null:
                _activePenPoints.Add(imgPt);
                _activePolyline.Points.Add(canvasPt);
                break;

            case EditorTool.Rectangle or EditorTool.Mosaic when _activePreviewShape is not null:
                var startCanvas = ImageToCanvasPoint(_dragStartImage);
                double x = Math.Min(startCanvas.X, canvasPt.X);
                double y = Math.Min(startCanvas.Y, canvasPt.Y);
                double w = Math.Abs(canvasPt.X - startCanvas.X);
                double h = Math.Abs(canvasPt.Y - startCanvas.Y);
                Canvas.SetLeft(_activePreviewShape, x);
                Canvas.SetTop(_activePreviewShape, y);
                _activePreviewShape.Width = w;
                _activePreviewShape.Height = h;
                break;

            case EditorTool.Arrow when _activeArrowPath is not null:
                var sCanvas = ImageToCanvasPoint(_dragStartImage);
                _activeArrowPath.Data = BuildArrowGeometry(sCanvas, canvasPt, _strokeThickness);
                break;
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown || _currentBitmap is null) return;
        _isPointerDown = false;
        _overlayCanvas.ReleaseMouseCapture();

        var canvasPtRaw = e.GetPosition(_overlayCanvas);
        var canvasPt = new System.Windows.Point(
            Math.Clamp(canvasPtRaw.X, 0, Math.Max(0, _overlayCanvas.Width)),
            Math.Clamp(canvasPtRaw.Y, 0, Math.Max(0, _overlayCanvas.Height)));
        var imgPt = CanvasToImagePoint(canvasPt);

        switch (_activeTool)
        {
            case EditorTool.Crop:
                _activeCropHandle = CropDragHandle.None;
                break;

            case EditorTool.Pen:
                if (_activePolyline is not null)
                {
                    _overlayCanvas.Children.Remove(_activePolyline);
                    _activePolyline = null;
                }
                if (_activePenPoints.Count >= 2)
                {
                    double imgStroke = ScaleCanvasThicknessToImage(_strokeThickness);
                    var pointsCopy = _activePenPoints.ToList();
                    var baked = RenderVectorOntoBitmap(_currentBitmap, dc =>
                    {
                        var pen = new System.Windows.Media.Pen(new SolidColorBrush(_strokeColor), imgStroke)
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round
                        };
                        var geom = new StreamGeometry();
                        using (var ctx = geom.Open())
                        {
                            ctx.BeginFigure(pointsCopy[0], false, false);
                            ctx.PolyLineTo(pointsCopy.Skip(1).ToList(), true, true);
                        }
                        geom.Freeze();
                        dc.DrawGeometry(null, pen, geom);
                    });
                    PushUndoAndApply(baked);
                }
                _activePenPoints.Clear();
                break;

            case EditorTool.Rectangle:
                if (_activePreviewShape is not null)
                {
                    _overlayCanvas.Children.Remove(_activePreviewShape);
                    _activePreviewShape = null;
                }
                var rect = new Rect(_dragStartImage, imgPt);
                if (rect.Width >= 4 && rect.Height >= 4)
                {
                    double imgStroke = ScaleCanvasThicknessToImage(_strokeThickness);
                    var baked = RenderVectorOntoBitmap(_currentBitmap, dc =>
                    {
                        var pen = new System.Windows.Media.Pen(new SolidColorBrush(_strokeColor), imgStroke);
                        dc.DrawRoundedRectangle(null, pen, rect, imgStroke * 0.6, imgStroke * 0.6);
                    });
                    PushUndoAndApply(baked);
                }
                break;

            case EditorTool.Arrow:
                if (_activeArrowPath is not null)
                {
                    _overlayCanvas.Children.Remove(_activeArrowPath);
                    _activeArrowPath = null;
                }
                if ((imgPt - _dragStartImage).Length >= 8)
                {
                    double imgStroke = ScaleCanvasThicknessToImage(_strokeThickness);
                    var baked = RenderVectorOntoBitmap(_currentBitmap, dc =>
                    {
                        var geom = BuildArrowGeometry(_dragStartImage, imgPt, imgStroke);
                        if (!geom.IsEmpty())
                            dc.DrawGeometry(new SolidColorBrush(_strokeColor), null, geom);
                    });
                    PushUndoAndApply(baked);
                }
                break;

            case EditorTool.Mosaic:
                if (_activePreviewShape is not null)
                {
                    _overlayCanvas.Children.Remove(_activePreviewShape);
                    _activePreviewShape = null;
                }
                var mosaicRect = new Rect(_dragStartImage, imgPt);
                if (mosaicRect.Width >= 6 && mosaicRect.Height >= 6)
                {
                    var pixelated = ApplyPixelateMosaic(_currentBitmap, mosaicRect);
                    PushUndoAndApply(pixelated);
                }
                break;
        }
    }

    // --- Text Annotation ---

    private void SpawnTextBoxAt(System.Windows.Point canvasPt, System.Windows.Point imagePt)
    {
        _textImagePoint = imagePt;
        var tb = new System.Windows.Controls.TextBox
        {
            MinWidth = 110,
            FontSize = Math.Max(15, _strokeThickness * 3.8),
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_strokeColor),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 32, 32, 32)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(6, 3, 6, 3),
            CaretBrush = System.Windows.Media.Brushes.White,
            AcceptsReturn = false
        };

        tb.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                CommitActiveTextBox();
                ke.Handled = true;
            }
            else if (ke.Key == Key.Escape)
            {
                if (_activeTextBox is not null)
                {
                    _overlayCanvas.Children.Remove(_activeTextBox);
                    _activeTextBox = null;
                }
                ke.Handled = true;
            }
        };

        Canvas.SetLeft(tb, Math.Clamp(canvasPt.X, 4, Math.Max(4, _overlayCanvas.Width - 130)));
        Canvas.SetTop(tb, Math.Clamp(canvasPt.Y - 16, 4, Math.Max(4, _overlayCanvas.Height - 40)));
        _overlayCanvas.Children.Add(tb);
        _activeTextBox = tb;
        tb.Focus();
    }

    public void CommitActiveTextBox()
    {
        if (_activeTextBox is null) return;
        var text = _activeTextBox.Text.Trim();
        var fontSizeCanvas = _activeTextBox.FontSize;
        _overlayCanvas.Children.Remove(_activeTextBox);
        _activeTextBox = null;

        if (string.IsNullOrEmpty(text) || _currentBitmap is null) return;

        double imgFontSize = ScaleCanvasThicknessToImage(fontSizeCanvas);
        var pt = _textImagePoint;
        var color = _strokeColor;

        var baked = RenderVectorOntoBitmap(_currentBitmap, dc =>
        {
            var typeface = new Typeface(new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var shadow = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight, typeface, imgFontSize,
                new SolidColorBrush(System.Windows.Media.Color.FromArgb(170, 0, 0, 0)), 1.0);
            var main = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight, typeface, imgFontSize,
                new SolidColorBrush(color), 1.0);

            double offset = Math.Max(1.5, imgFontSize * 0.06);
            dc.DrawText(shadow, new System.Windows.Point(pt.X + offset, pt.Y - imgFontSize * 0.5 + offset));
            dc.DrawText(main, new System.Windows.Point(pt.X, pt.Y - imgFontSize * 0.5));
        });

        PushUndoAndApply(baked);
    }

    // --- Bulletproof Vector Arrow Geometry (Fixed min>max Clamp Bug) ---

    private static Geometry BuildArrowGeometry(System.Windows.Point start, System.Windows.Point end, double thickness)
    {
        Vector dir = end - start;
        double len = dir.Length;
        if (double.IsNaN(len) || double.IsInfinity(len) || len < 2.0)
            return Geometry.Empty;

        dir.Normalize();
        Vector perp = new(-dir.Y, dir.X);

        // Safe bounding: NEVER throws when len is short!
        double desiredHead = Math.Max(thickness * 3.8, 12.0);
        double headLen = Math.Min(desiredHead, len * 0.48);
        double headHalfW = Math.Max(2.0, headLen * 0.46);
        double shaftHalfW = Math.Min(headHalfW * 0.48, Math.Max(1.2, thickness * 0.52));

        System.Windows.Point shaftEnd = end - dir * headLen;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(start + perp * shaftHalfW, true, true);
            ctx.LineTo(shaftEnd + perp * shaftHalfW, true, false);
            ctx.LineTo(shaftEnd + perp * headHalfW, true, false);
            ctx.LineTo(end, true, false);
            ctx.LineTo(shaftEnd - perp * headHalfW, true, false);
            ctx.LineTo(shaftEnd - perp * shaftHalfW, true, false);
            ctx.LineTo(start - perp * shaftHalfW, true, false);
        }
        geom.Freeze();
        return geom;
    }

    private static BitmapSource RenderVectorOntoBitmap(BitmapSource source, Action<DrawingContext> drawAction)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, w, h));
            drawAction(dc);
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource ApplyPixelateMosaic(BitmapSource source, Rect region)
    {
        var formatted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int w = formatted.PixelWidth;
        int h = formatted.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[h * stride];
        formatted.CopyPixels(pixels, stride, 0);

        int rx0 = Math.Clamp((int)Math.Floor(region.Left), 0, Math.Max(0, w - 1));
        int ry0 = Math.Clamp((int)Math.Floor(region.Top), 0, Math.Max(0, h - 1));
        int rx1 = Math.Clamp((int)Math.Ceiling(region.Right), 0, w);
        int ry1 = Math.Clamp((int)Math.Ceiling(region.Bottom), 0, h);

        int blockSize = Math.Clamp(Math.Max(w, h) / 70, 10, 36);

        for (int by = ry0; by < ry1; by += blockSize)
        {
            int byEnd = Math.Min(by + blockSize, ry1);
            for (int bx = rx0; bx < rx1; bx += blockSize)
            {
                int bxEnd = Math.Min(bx + blockSize, rx1);
                long sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                int count = 0;

                for (int y = by; y < byEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < bxEnd; x++)
                    {
                        int idx = row + x * 4;
                        sumB += pixels[idx];
                        sumG += pixels[idx + 1];
                        sumR += pixels[idx + 2];
                        sumA += pixels[idx + 3];
                        count++;
                    }
                }

                if (count == 0) continue;
                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);
                byte avgA = (byte)(sumA / count);

                for (int y = by; y < byEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < bxEnd; x++)
                    {
                        int idx = row + x * 4;
                        pixels[idx] = avgB;
                        pixels[idx + 1] = avgG;
                        pixels[idx + 2] = avgR;
                        pixels[idx + 3] = avgA;
                    }
                }
            }
        }

        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static BitmapSource MaterializeBitmap(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        int w = converted.PixelWidth;
        int h = converted.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[h * stride];
        converted.CopyPixels(pixels, stride, 0);
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }
}
