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

/// <summary>
/// Full-resolution interactive image viewer &amp; quick editor with:
/// - Direct drag-out to external Windows applications (OLE DoDragDrop)
/// - Interactive Crop with rule-of-thirds overlay
/// - Rotate 90° CW/CCW &amp; Flip
/// - Freehand Pen, Vector Arrow, Rectangle, Real Pixelation Mosaic, Text stamp
/// - Multi-level Undo / Redo stack
/// </summary>
public sealed class ImageEditorCanvas : Grid
{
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

    // Crop state (in image pixel coordinates)
    private Rect _cropRect = Rect.Empty;
    private System.Windows.Shapes.Rectangle? _cropBox;
    private Path? _cropDimPath;
    private bool _isDrawingCrop;

    // Text input state
    private System.Windows.Controls.TextBox? _activeTextBox;
    private System.Windows.Point _textImagePoint;

    public event Action<BitmapSource>? BitmapModified;
    public event Action? UndoRedoStateChanged;
    public event Action? ExternalDragRequested;
    public event Action<bool>? CropModeChanged;

    public BitmapSource? CurrentBitmap => _currentBitmap;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public bool HasActiveCrop => _activeTool == EditorTool.Crop && _cropRect.Width >= 8 && _cropRect.Height >= 8;

    public EditorTool ActiveTool
    {
        get => _activeTool;
        set
        {
            if (_activeTool == value) return;
            CommitActiveTextBox();
            ClearCropOverlay();
            _activeTool = value;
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
            ClipToBounds = true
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
        _undoStack.Clear();
        _redoStack.Clear();

        _currentBitmap = bitmap;
        _imageView.Source = bitmap;
        ResetZoom();
        FitStageToViewport();
        UndoRedoStateChanged?.Invoke();
    }

    public void ResetZoom()
    {
        _zoom = 1.0;
        _zoomTransform.ScaleX = 1.0;
        _zoomTransform.ScaleY = 1.0;
        _panTransform.X = 0;
        _panTransform.Y = 0;
    }

    public void ZoomBy(double factor)
    {
        _zoom = Math.Clamp(_zoom * factor, 0.25, 6.0);
        _zoomTransform.ScaleX = _zoom;
        _zoomTransform.ScaleY = _zoom;
        if (Math.Abs(_zoom - 1.0) < 0.05)
        {
            _panTransform.X = 0;
            _panTransform.Y = 0;
        }
    }

    private void FitStageToViewport()
    {
        if (_currentBitmap is null || ActualWidth < 20 || ActualHeight < 20)
        {
            _stageGrid.Width = 0;
            _stageGrid.Height = 0;
            return;
        }

        double pad = 28;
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
    }

    private void UpdateCursor()
    {
        _overlayCanvas.Cursor = _activeTool switch
        {
            EditorTool.DragOut => System.Windows.Input.Cursors.Hand,
            EditorTool.Text => System.Windows.Input.Cursors.IBeam,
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
        UndoRedoStateChanged?.Invoke();
        BitmapModified?.Invoke(_currentBitmap);
    }

    public void Rotate(double angleDegrees)
    {
        if (_currentBitmap is null) return;
        CommitActiveTextBox();
        ClearCropOverlay();
        var tb = new TransformedBitmap(_currentBitmap, new RotateTransform(angleDegrees));
        var converted = new FormatConvertedBitmap(tb, PixelFormats.Pbgra32, null, 0);
        PushUndoAndApply(converted);
    }

    public void FlipHorizontal()
    {
        if (_currentBitmap is null) return;
        CommitActiveTextBox();
        ClearCropOverlay();
        var tb = new TransformedBitmap(_currentBitmap, new ScaleTransform(-1, 1));
        var converted = new FormatConvertedBitmap(tb, PixelFormats.Pbgra32, null, 0);
        PushUndoAndApply(converted);
    }

    public void ApplyCrop()
    {
        if (_currentBitmap is null || !HasActiveCrop) return;

        int x = Math.Clamp((int)Math.Round(_cropRect.X), 0, _currentBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Round(_cropRect.Y), 0, _currentBitmap.PixelHeight - 1);
        int w = Math.Clamp((int)Math.Round(_cropRect.Width), 1, _currentBitmap.PixelWidth - x);
        int h = Math.Clamp((int)Math.Round(_cropRect.Height), 1, _currentBitmap.PixelHeight - y);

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
        _isDrawingCrop = false;
        if (_cropBox is not null) { _overlayCanvas.Children.Remove(_cropBox); _cropBox = null; }
        if (_cropDimPath is not null) { _overlayCanvas.Children.Remove(_cropDimPath); _cropDimPath = null; }
    }

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        if (_currentBitmap is null) return;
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
        _isPointerDown = true;
        _overlayCanvas.CaptureMouse();

        switch (_activeTool)
        {
            case EditorTool.DragOut:
                break;

            case EditorTool.Crop:
                ClearCropOverlay();
                _isDrawingCrop = true;
                _cropRect = new Rect(_dragStartImage, new System.Windows.Size(0, 0));
                RedrawCropVisual();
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
                    Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 165, 250)),
                    StrokeThickness = 1.5,
                    StrokeDashArray = [4, 3],
                    Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(60, 59, 130, 246))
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
                    StrokeThickness = 1
                };
                _overlayCanvas.Children.Add(_activeArrowPath);
                break;
        }

        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || _currentBitmap is null) return;

        var screenPt = e.GetPosition(this);
        var canvasPt = e.GetPosition(_overlayCanvas);
        canvasPt = new System.Windows.Point(
            Math.Clamp(canvasPt.X, 0, _overlayCanvas.Width),
            Math.Clamp(canvasPt.Y, 0, _overlayCanvas.Height));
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
            case EditorTool.Crop when _isDrawingCrop:
                _cropRect = new Rect(_dragStartImage, imgPt);
                RedrawCropVisual();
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

        var canvasPt = e.GetPosition(_overlayCanvas);
        canvasPt = new System.Windows.Point(
            Math.Clamp(canvasPt.X, 0, _overlayCanvas.Width),
            Math.Clamp(canvasPt.Y, 0, _overlayCanvas.Height));
        var imgPt = CanvasToImagePoint(canvasPt);

        switch (_activeTool)
        {
            case EditorTool.Crop:
                _isDrawingCrop = false;
                _cropRect = new Rect(_dragStartImage, imgPt);
                RedrawCropVisual();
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
                if ((imgPt - _dragStartImage).Length >= 10)
                {
                    double imgStroke = ScaleCanvasThicknessToImage(_strokeThickness);
                    var baked = RenderVectorOntoBitmap(_currentBitmap, dc =>
                    {
                        var geom = BuildArrowGeometry(_dragStartImage, imgPt, imgStroke);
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

    private void RedrawCropVisual()
    {
        if (_cropDimPath is not null) _overlayCanvas.Children.Remove(_cropDimPath);
        if (_cropBox is not null) _overlayCanvas.Children.Remove(_cropBox);

        var tl = ImageToCanvasPoint(_cropRect.TopLeft);
        var br = ImageToCanvasPoint(_cropRect.BottomRight);
        var cRect = new Rect(tl, br);

        var outer = new RectangleGeometry(new Rect(0, 0, _overlayCanvas.Width, _overlayCanvas.Height));
        var inner = new RectangleGeometry(cRect);
        var combined = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);

        _cropDimPath = new Path
        {
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, 0, 0, 0)),
            Data = combined,
            IsHitTestVisible = false
        };
        _overlayCanvas.Children.Add(_cropDimPath);

        _cropBox = new System.Windows.Shapes.Rectangle
        {
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 1.8,
            Width = cRect.Width,
            Height = cRect.Height,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_cropBox, cRect.X);
        Canvas.SetTop(_cropBox, cRect.Y);
        _overlayCanvas.Children.Add(_cropBox);
    }

    private void SpawnTextBoxAt(System.Windows.Point canvasPt, System.Windows.Point imagePt)
    {
        _textImagePoint = imagePt;
        var tb = new System.Windows.Controls.TextBox
        {
            MinWidth = 110,
            FontSize = Math.Max(15, _strokeThickness * 3.8),
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(_strokeColor),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(185, 15, 17, 23)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246)),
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

    private static Geometry BuildArrowGeometry(System.Windows.Point start, System.Windows.Point end, double thickness)
    {
        Vector dir = end - start;
        double len = dir.Length;
        if (len < 1) return Geometry.Empty;

        dir.Normalize();
        Vector perp = new(-dir.Y, dir.X);

        double headLen = Math.Clamp(thickness * 4.2, 14, len * 0.48);
        double headHalfW = headLen * 0.48;
        double shaftHalfW = Math.Max(1.2, thickness * 0.52);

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

        int rx0 = Math.Clamp((int)Math.Floor(region.Left), 0, w - 1);
        int ry0 = Math.Clamp((int)Math.Floor(region.Top), 0, h - 1);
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
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }
}
