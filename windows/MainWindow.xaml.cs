using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SnapBeam.Controls;
using SnapBeam.Models;
using SnapBeam.Services;
using SnapBeam.Views;

namespace SnapBeam;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly PhotoStorageService _storageService;
    private readonly LanServerService _serverService;
    private readonly OcrService _ocrService;
    private readonly DispatcherTimer _toastTimer;

    private CapturedPhoto? _currentPhoto;
    private bool _allowClose;
    private bool _syncingZoomSlider;
    private bool _isMarkupOpen;
    private EditorTool _lastMarkupTool = EditorTool.Pen;

    // Drag initiation helpers
    private System.Windows.Point _pillDragStart;
    private bool _pillMouseDown;
    private System.Windows.Point _thumbDragStart;
    private CapturedPhoto? _thumbDragCandidate;

    // QR / Barcode auto-recognition state
    private CancellationTokenSource? _barcodeScanCts;
    private List<DetectedCode> _detectedCodes = [];
    private bool _barcodeQuickBarDismissed;
    private bool _isBarcodeDrawerOpen;

    // High-accuracy OCR state
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _ocrDownloadCts;
    private OcrRecognitionResult? _currentOcrResult;
    private string? _ocrResultPhotoId;
    private OcrLanguageMode _ocrLanguageMode = OcrLanguageMode.Auto;
    private bool _isOcrDrawerOpen;
    private bool _isOcrRunning;
    private bool _ocrShowLinesView;

    public MainWindow(
        SettingsService settingsService,
        PhotoStorageService storageService,
        LanServerService serverService,
        OcrService ocrService)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _storageService = storageService;
        _serverService = serverService;
        _ocrService = ocrService;

        if (Enum.TryParse<OcrLanguageMode>(_settingsService.Settings.OcrLanguageMode, true, out var savedMode))
            _ocrLanguageMode = savedMode;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        FilmstripItems.ItemsSource = _storageService.Photos;
        _storageService.Photos.CollectionChanged += (_, _) => UpdateHistoryCount();

        EditorCanvas.BitmapModified += OnEditorBitmapModified;
        EditorCanvas.UndoRedoStateChanged += UpdateUndoRedoButtons;
        EditorCanvas.ExternalDragRequested += () => BeginExternalDrag(_currentPhoto);
        EditorCanvas.CropModeChanged += inCrop =>
        {
            CropSubBar.Visibility = inCrop ? Visibility.Visible : Visibility.Collapsed;
            if (inCrop)
            {
                _isBarcodeDrawerOpen = false;
                _isOcrDrawerOpen = false;
            }
            UpdateHeaderModeHighlights();
            RefreshOverlayDrawersVisibility();
        };
        EditorCanvas.ZoomChanged += zoom =>
        {
            _syncingZoomSlider = true;
            ZoomSlider.Value = Math.Clamp(zoom, ZoomSlider.Minimum, ZoomSlider.Maximum);
            ZoomPercentBtn.Content = $"{(int)Math.Round(zoom * 100)}%";
            _syncingZoomSlider = false;
        };

        _serverService.ClientsChanged += clients => Dispatcher.Invoke(() => UpdateConnectionStatus(clients));
        _settingsService.SettingsChanged += s => Dispatcher.Invoke(() =>
        {
            if (Enum.TryParse<OcrLanguageMode>(s.OcrLanguageMode, true, out var m))
                _ocrLanguageMode = m;
            UpdateHistoryCount();
            RefreshEmptyStateNetworkInfo();
            UpdateConnectionStatus(_serverService.GetConnectedClients());
            UpdateOcrSegmentVisuals();
        });
        ThemeService.ThemeApplied += _ => Dispatcher.Invoke(RefreshThemeDynamicBrushes);

        Topmost = _settingsService.Settings.AlwaysOnTop;
        RefreshThemeDynamicBrushes();
        UpdateActiveMarkupToolVisuals(EditorTool.Pen);
        UpdateCropAspectVisuals(CropAspectPreset.Free);
        UpdateStrokeSizeVisuals(5);
        UpdateOcrSegmentVisuals();
        RefreshEmptyStateNetworkInfo();
        UpdateConnectionStatus(_serverService.GetConnectedClients());
        UpdateHistoryCount();

        if (_storageService.Photos.Count > 0)
            SelectPhoto(_storageService.Photos[0], adaptWindow: true);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        ThemeService.ApplyDwmFrame(this, ThemeService.IsCurrentlyDark);
    }

    private void RefreshThemeDynamicBrushes()
    {
        bool isDark = ThemeService.IsCurrentlyDark;
        ThemeToggleIcon.Text = isDark ? "\uE706" : "\uE708";
        ThemeToggleButton.ToolTip = isDark ? "切换为浅色主题" : "切换为深色主题";
        MenuThemeIcon.Text = isDark ? "\uE706" : "\uE708";
        MenuThemeLabel.Text = isDark ? "切换浅色主题" : "切换深色主题";

        UpdatePinVisual();
        UpdateHeaderModeHighlights();
        UpdateActiveMarkupToolVisuals(_lastMarkupTool);
        UpdateStrokeSizeVisuals(EditorCanvas.StrokeThickness);
        UpdateOcrSegmentVisuals();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveHeader();
    }

    /// <summary>
    /// Progressively moves secondary top-bar buttons into the "..." overflow flyout as the window narrows
    /// so no button is ever clipped, even on narrow vertical portrait windows.
    /// </summary>
    private void UpdateResponsiveHeader()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;

        bool showLabels = w >= 940;
        bool showRightUtilsInline = w >= 830; // Pin + Theme toggle
        bool showSecondaryTier2 = w >= 750;   // Flip, OpenViewer, SaveAs, Delete
        bool showSecondaryTier1 = w >= 630;   // Rotate, Undo, Redo

        CropLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        MarkupLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        OcrLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        DragLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        CopyLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;

        RotateCmdBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        UndoDivider.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        UndoBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        RedoBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;

        FlipCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;
        OpenViewerCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;
        SaveAsCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;
        DeleteCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;

        PinButton.Visibility = showRightUtilsInline ? Visibility.Visible : Visibility.Collapsed;
        ThemeToggleButton.Visibility = showRightUtilsInline ? Visibility.Visible : Visibility.Collapsed;

        // Populate overflow menu visibility (show only items hidden from the inline bar)
        MenuRotateBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuUndoBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuRedoBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuFlipBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuOpenViewerBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuSaveAsBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuDeleteBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuThemeBtn.Visibility = showRightUtilsInline ? Visibility.Collapsed : Visibility.Visible;
        MenuPinBtn.Visibility = showRightUtilsInline ? Visibility.Collapsed : Visibility.Visible;

        bool hasOverflow = !showRightUtilsInline || !showSecondaryTier2 || !showSecondaryTier1;
        MoreOverflowBtn.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        if (!hasOverflow && OverflowPopup.IsOpen)
            OverflowPopup.IsOpen = false;
    }

    public void AllowRealClose() => _allowClose = true;

    public void ShowAndPresentPhoto(CapturedPhoto photo, bool forcePopup)
    {
        bool wasHidden = !IsVisible || WindowState == WindowState.Minimized;
        SelectPhoto(photo, adaptWindow: true, centerOnScreen: wasHidden);
        ShowToast($"✓ 已收到来自 {photo.SourceDevice} 的照片");

        if (_settingsService.Settings.AutoCopyOnReceive)
        {
            CopyCurrentImageToClipboard(silent: true);
        }

        if (_settingsService.Settings.AutoOcrOnReceive && _ocrService.IsCoreReady)
        {
            _ = RunOcrForCurrentPhotoAsync(openDrawer: false);
        }

        if (forcePopup)
        {
            BringToForegroundCleanly();
        }
    }

    public void BringToForegroundCleanly()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        bool wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Focus();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }

        if (!wasTopmost)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Topmost = false);
        }
    }

    private void SelectPhoto(CapturedPhoto? photo, bool adaptWindow = true, bool centerOnScreen = false)
    {
        foreach (var item in _storageService.Photos)
            item.IsSelected = ReferenceEquals(item, photo);

        _currentPhoto = photo;
        _isMarkupOpen = false;
        MarkupSubBar.Visibility = Visibility.Collapsed;
        CropSubBar.Visibility = Visibility.Collapsed;
        ResetOcrForPhotoChange();

        if (photo is null)
        {
            ClearBarcodeResults();
            EditorCanvas.LoadBitmap(null);
            EditorCanvas.Visibility = Visibility.Collapsed;
            TopCommandBar.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            PhotoMetaText.Text = "";
            return;
        }

        var bmp = photo.PendingDisplayBitmap ?? PhotoStorageService.LoadFullImage(photo.FilePath);
        photo.PendingDisplayBitmap = null;
        if (bmp is null)
        {
            ShowToast("无法读取图片文件");
            return;
        }

        EditorCanvas.ActiveTool = EditorTool.DragOut;
        EditorCanvas.LoadBitmap(bmp);

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        EditorCanvas.Visibility = Visibility.Visible;
        TopCommandBar.Visibility = Visibility.Visible;
        UpdateHeaderModeHighlights();
        UpdatePhotoMetaText();

        if (adaptWindow)
            AdaptWindowToPhotoAspect(bmp.PixelWidth, bmp.PixelHeight, centerOnScreen);
        else
            UpdateResponsiveHeader();

        StartBarcodeScan(bmp, resetDismissed: true);
    }

    private void AdaptWindowToPhotoAspect(int pixelWidth, int pixelHeight, bool centerOnScreen = false)
    {
        if (WindowState == WindowState.Maximized || pixelWidth <= 0 || pixelHeight <= 0)
            return;

        Rect workArea = GetCurrentMonitorWorkAreaDip();

        double chromeW = 36;
        double chromeH = 46 + 36 + 36 + (FilmstripPanel.Visibility == Visibility.Visible ? 74 : 0);

        double maxWinW = Math.Max(MinWidth, workArea.Width * 0.80);
        double maxWinH = Math.Max(MinHeight, workArea.Height * 0.86);

        double maxCanvasW = Math.Max(200, maxWinW - chromeW);
        double maxCanvasH = Math.Max(200, maxWinH - chromeH);

        double aspect = (double)pixelWidth / pixelHeight;
        double targetCanvasW, targetCanvasH;

        if (aspect < 0.92)
        {
            targetCanvasH = Math.Min(maxCanvasH, Math.Max(460, workArea.Height * 0.68));
            targetCanvasW = targetCanvasH * aspect;
        }
        else if (aspect > 1.15)
        {
            targetCanvasW = Math.Min(maxCanvasW, Math.Max(680, workArea.Width * 0.62));
            targetCanvasH = targetCanvasW / aspect;
        }
        else
        {
            double side = Math.Min(Math.Min(maxCanvasW, maxCanvasH), workArea.Height * 0.64);
            targetCanvasW = side * Math.Min(aspect, 1.0);
            targetCanvasH = side / Math.Max(aspect, 1.0);
        }

        double fitScale = Math.Min(1.0, Math.Min(maxCanvasW / Math.Max(1, targetCanvasW), maxCanvasH / Math.Max(1, targetCanvasH)));
        targetCanvasW *= fitScale;
        targetCanvasH *= fitScale;

        double newW = Math.Clamp(Math.Round(targetCanvasW + chromeW), MinWidth, maxWinW);
        double newH = Math.Clamp(Math.Round(targetCanvasH + chromeH), MinHeight, maxWinH);

        double prevCenterX = (IsVisible && !centerOnScreen && !double.IsNaN(Left))
            ? Left + ActualWidth / 2.0
            : workArea.Left + workArea.Width / 2.0;
        double prevCenterY = (IsVisible && !centerOnScreen && !double.IsNaN(Top))
            ? Top + ActualHeight / 2.0
            : workArea.Top + workArea.Height / 2.0;

        Width = newW;
        Height = newH;

        Left = Math.Clamp(Math.Round(prevCenterX - newW / 2.0), workArea.Left + 8, Math.Max(workArea.Left + 8, workArea.Right - newW - 8));
        Top = Math.Clamp(Math.Round(prevCenterY - newH / 2.0), workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - newH - 8));

        UpdateResponsiveHeader();
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var screen = hwnd != IntPtr.Zero
                ? System.Windows.Forms.Screen.FromHandle(hwnd)
                : System.Windows.Forms.Screen.PrimaryScreen;

            if (screen is not null)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                var wa = screen.WorkingArea;
                return new Rect(wa.Left / sx, wa.Top / sy, wa.Width / sx, wa.Height / sy);
            }
        }
        catch { }

        return SystemParameters.WorkArea;
    }

    private void UpdatePhotoMetaText()
    {
        if (_currentPhoto is null)
        {
            PhotoMetaText.Text = "";
            return;
        }
        PhotoMetaText.Text = $"{_currentPhoto.ResolutionText}  ·  {_currentPhoto.FileSizeText}  ·  {_currentPhoto.TimeText}";
    }

    private void UpdateHistoryCount()
    {
        HistoryCountText.Text = $"{_storageService.Photos.Count} / {_settingsService.Settings.MaxSavedPhotos} 张";
    }

    private void RefreshEmptyStateNetworkInfo()
    {
        var ip = DiscoveryService.GetPrimaryLanIp();
        var s = _settingsService.Settings;
        EmptyLanAddressText.Text = $"{ip} : {s.Port}";
        var qr = QrHelper.GeneratePairingQr(ip, s.Port, s.DeviceName);
        EmptyQrImage.Source = qr;
        PopupQrImage.Source = qr;
        PopupPcNameText.Text = $"电脑名称：{s.DeviceName}";
        PopupLanAddrText.Text = $"{ip}:{s.Port}";
    }

    private void UpdateConnectionStatus(IReadOnlyList<ConnectedClientInfo> clients)
    {
        var ip = DiscoveryService.GetPrimaryLanIp();
        var port = _settingsService.Settings.Port;

        if (clients.Count > 0)
        {
            var green = new SolidColorBrush(System.Windows.Media.Color.FromRgb(108, 203, 95));
            ConnectionDot.Fill = green;
            ConnectionDotHalo.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(65, 108, 203, 95));
            PopupStatusDot.Fill = green;

            var names = string.Join(", ", clients.Select(c => c.DeviceName).Distinct());
            ConnectionLedBtn.ToolTip = $"已连接：{names}（点击查看详情）";
            PopupStatusTitle.Text = "iPhone 已连接";
            PopupStatusDetail.Text = $"当前设备：{names}";
        }
        else
        {
            var gray = new SolidColorBrush(System.Windows.Media.Color.FromRgb(138, 138, 138));
            ConnectionDot.Fill = gray;
            ConnectionDotHalo.Fill = System.Windows.Media.Brushes.Transparent;
            PopupStatusDot.Fill = gray;

            ConnectionLedBtn.ToolTip = $"局域网待命 · {ip}:{port}（点击查看详情）";
            PopupStatusTitle.Text = "局域网待命";
            PopupStatusDetail.Text = "在 iPhone 打开 SnapBeam 即可自动连接，或扫描下方二维码配对";
        }
    }

    private async void OnEditorBitmapModified(BitmapSource editedBitmap)
    {
        if (_currentPhoto is null) return;
        try
        {
            await _storageService.OverwritePhotoAsync(_currentPhoto, editedBitmap);
            UpdatePhotoMetaText();
            // Invalidate cached OCR result because photo content changed (cropped/rotated/annotated)
            _currentOcrResult = null;
            _ocrResultPhotoId = null;
            OcrStatusBtn.Visibility = Visibility.Collapsed;
            StartBarcodeScan(editedBitmap, resetDismissed: false);
        }
        catch { }
    }

    private void UpdateUndoRedoButtons()
    {
        UndoBtn.IsEnabled = EditorCanvas.CanUndo;
        RedoBtn.IsEnabled = EditorCanvas.CanRedo;
        MenuUndoBtn.IsEnabled = EditorCanvas.CanUndo;
        MenuRedoBtn.IsEnabled = EditorCanvas.CanRedo;
    }

    private void UpdateHeaderModeHighlights()
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentTintBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;

        CropCmdBtn.Background = EditorCanvas.ActiveTool == EditorTool.Crop ? activeBg : transparent;
        MarkupCmdBtn.Background = _isMarkupOpen ? activeBg : transparent;
        OcrCmdBtn.Background = _isOcrDrawerOpen ? activeBg : transparent;
    }

    private void UpdateActiveMarkupToolVisuals(EditorTool tool)
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentTintStrongBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;

        ToolPenBtn.Background = tool == EditorTool.Pen ? activeBg : transparent;
        ToolArrowBtn.Background = tool == EditorTool.Arrow ? activeBg : transparent;
        ToolRectBtn.Background = tool == EditorTool.Rectangle ? activeBg : transparent;
        ToolMosaicBtn.Background = tool == EditorTool.Mosaic ? activeBg : transparent;
        ToolTextBtn.Background = tool == EditorTool.Text ? activeBg : transparent;
    }

    private void UpdateCropAspectVisuals(CropAspectPreset preset)
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentTintStrongBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;

        RatioFreeBtn.Background = preset == CropAspectPreset.Free ? activeBg : transparent;
        RatioOrigBtn.Background = preset == CropAspectPreset.Original ? activeBg : transparent;
        Ratio1x1Btn.Background = preset == CropAspectPreset.Square1x1 ? activeBg : transparent;
        Ratio4x3Btn.Background = preset == CropAspectPreset.Ratio4x3 ? activeBg : transparent;
        Ratio16x9Btn.Background = preset == CropAspectPreset.Ratio16x9 ? activeBg : transparent;
    }

    private void UpdateStrokeSizeVisuals(double px)
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentTintStrongBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;

        SizeThinBtn.Background = Math.Abs(px - 3) < 0.5 ? activeBg : transparent;
        SizeMedBtn.Background = Math.Abs(px - 5) < 0.5 ? activeBg : transparent;
        SizeThickBtn.Background = Math.Abs(px - 9) < 0.5 ? activeBg : transparent;
    }

    private void BeginExternalDrag(CapturedPhoto? photo)
    {
        if (photo is null || !File.Exists(photo.FilePath)) return;
        EditorCanvas.CommitActiveTextBox();

        try
        {
            var data = new System.Windows.DataObject();
            data.SetData(System.Windows.DataFormats.FileDrop, new[] { photo.FilePath });
            DragDrop.DoDragDrop(this, data, System.Windows.DragDropEffects.Copy);
        }
        catch { }
    }

    private void CopyCurrentImageToClipboard(bool silent = false)
    {
        if (_currentPhoto is null || EditorCanvas.CurrentBitmap is null) return;
        EditorCanvas.CommitActiveTextBox();

        try
        {
            var bmp = EditorCanvas.CurrentBitmap;
            var dataObj = new System.Windows.DataObject();
            dataObj.SetImage(bmp);

            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(bmp));
            var ms = new MemoryStream();
            pngEncoder.Save(ms);
            ms.Position = 0;
            dataObj.SetData("PNG", ms);

            System.Windows.Clipboard.SetDataObject(dataObj, true);
            if (!silent) ShowToast("✓ 已复制图片到剪贴板");
        }
        catch
        {
            if (!silent) ShowToast("复制失败，请重试");
        }
    }

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // --- Header, LED Popup, Overflow Menu, Theme Toggle & Window Controls ---

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void ConnectionLedBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshEmptyStateNetworkInfo();
        UpdateConnectionStatus(_serverService.GetConnectedClients());
        ConnectionPopup.IsOpen = !ConnectionPopup.IsOpen;
    }

    private void PopupOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        ConnectionPopup.IsOpen = false;
        OpenSettingsModal();
    }

    private void MoreOverflowBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateUndoRedoButtons();
        MenuPinLabel.Text = Topmost ? "取消窗口置顶" : "窗口置顶";
        OverflowPopup.IsOpen = !OverflowPopup.IsOpen;
    }

    private void MenuRotate_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; RotateRight_Click(sender, e); }
    private void MenuFlip_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; FlipH_Click(sender, e); }
    private void MenuUndo_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; Undo_Click(sender, e); }
    private void MenuRedo_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; Redo_Click(sender, e); }
    private void MenuOpenViewer_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; OpenInDefaultViewer_Click(sender, e); }
    private void MenuSaveAs_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; SaveAs_Click(sender, e); }
    private void MenuThemeToggle_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; ThemeToggleButton_Click(sender, e); }
    private void MenuPin_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; PinButton_Click(sender, e); }
    private void MenuDelete_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; DeleteCurrent_Click(sender, e); }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        string nextMode = ThemeService.IsCurrentlyDark ? "Light" : "Dark";
        _settingsService.Settings.ThemeMode = nextMode;
        _settingsService.Save();
        ThemeService.ApplyTheme(nextMode);
        ShowToast(nextMode == "Light" ? "已切换为浅色主题" : "已切换为深色主题");
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxRestoreButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxRestoreButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseToTrayButton_Click(object sender, RoutedEventArgs e) => Hide();

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settingsService.Settings.AlwaysOnTop = Topmost;
        _settingsService.Save();
        UpdatePinVisual();
        ShowToast(Topmost ? "窗口已置顶" : "已取消窗口置顶");
    }

    private void UpdatePinVisual()
    {
        PinButton.Foreground = Topmost
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsModal();

    public void OpenSettingsModal()
    {
        var dlg = new SettingsWindow(_settingsService, _storageService, _ocrService.ModelManager) { Owner = this };
        dlg.ShowDialog();
    }

    // --- Open with Windows Default Image Viewer ---

    private void OpenInDefaultViewer_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null || !File.Exists(_currentPhoto.FilePath))
        {
            ShowToast("未找到当前图片文件");
            return;
        }

        EditorCanvas.CommitActiveTextBox();
        try
        {
            Process.Start(new ProcessStartInfo(_currentPhoto.FilePath) { UseShellExecute = true });
            ShowToast("✓ 已使用系统默认图片查看器打开");
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开图片查看器：{ex.Message}");
        }
    }

    // --- Crop & Markup Commands ---

    private void CropCmd_Click(object sender, RoutedEventArgs e)
    {
        if (EditorCanvas.ActiveTool == EditorTool.Crop)
        {
            EditorCanvas.CancelCrop();
            return;
        }

        _isMarkupOpen = false;
        _isOcrDrawerOpen = false;
        MarkupSubBar.Visibility = Visibility.Collapsed;
        UpdateCropAspectVisuals(CropAspectPreset.Free);
        EditorCanvas.ActiveTool = EditorTool.Crop;
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void CropAspect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag &&
            Enum.TryParse<CropAspectPreset>(tag, out var preset))
        {
            EditorCanvas.SetCropAspectPreset(preset);
            UpdateCropAspectVisuals(preset);
        }
    }

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        EditorCanvas.ResetCropBox();
        UpdateCropAspectVisuals(CropAspectPreset.Free);
    }

    private void ApplyCrop_Click(object sender, RoutedEventArgs e)
    {
        EditorCanvas.ApplyCrop();
        UpdateHeaderModeHighlights();
        if (EditorCanvas.CurrentBitmap is { } bmp)
            AdaptWindowToPhotoAspect(bmp.PixelWidth, bmp.PixelHeight);
    }

    private void CancelCrop_Click(object sender, RoutedEventArgs e)
    {
        EditorCanvas.CancelCrop();
        UpdateHeaderModeHighlights();
    }

    private void MarkupCmd_Click(object sender, RoutedEventArgs e)
    {
        if (_isMarkupOpen)
        {
            ExitMarkupMode();
            return;
        }

        if (EditorCanvas.ActiveTool == EditorTool.Crop)
            EditorCanvas.CancelCrop();

        _isMarkupOpen = true;
        _isBarcodeDrawerOpen = false;
        _isOcrDrawerOpen = false;
        MarkupSubBar.Visibility = Visibility.Visible;
        EditorCanvas.ActiveTool = _lastMarkupTool;
        UpdateActiveMarkupToolVisuals(_lastMarkupTool);
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void ExitMarkup_Click(object sender, RoutedEventArgs e) => ExitMarkupMode();

    private void ExitMarkupMode()
    {
        _isMarkupOpen = false;
        MarkupSubBar.Visibility = Visibility.Collapsed;
        EditorCanvas.ActiveTool = EditorTool.DragOut;
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag &&
            Enum.TryParse<EditorTool>(tag, out var tool))
        {
            _lastMarkupTool = tool;
            EditorCanvas.ActiveTool = tool;
            UpdateActiveMarkupToolVisuals(tool);
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            var col = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            EditorCanvas.StrokeColor = col;
            var selectedStroke = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");

            foreach (var child in ColorSwatchesPanel.Children)
            {
                if (child is System.Windows.Controls.Button b && b.Content is Ellipse el)
                {
                    bool selected = ReferenceEquals(b, btn);
                    el.Stroke = selected
                        ? selectedStroke
                        : (b.Tag as string == "#111111" || b.Tag as string == "#FFFFFF"
                            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(136, 136, 136))
                            : null);
                    el.StrokeThickness = selected ? 1.8 : 0.9;
                }
            }
        }
    }

    private void StrokeSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string val && double.TryParse(val, out var px))
        {
            EditorCanvas.StrokeThickness = px;
            UpdateStrokeSizeVisuals(px);
        }
    }

    private void RotateRight_Click(object sender, RoutedEventArgs e)
    {
        EditorCanvas.Rotate(90);
        if (EditorCanvas.CurrentBitmap is { } bmp)
            AdaptWindowToPhotoAspect(bmp.PixelWidth, bmp.PixelHeight);
    }

    private void FlipH_Click(object sender, RoutedEventArgs e) => EditorCanvas.FlipHorizontal();
    private void Undo_Click(object sender, RoutedEventArgs e) => EditorCanvas.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => EditorCanvas.Redo();

    private void CopyImage_Click(object sender, RoutedEventArgs e) => CopyCurrentImageToClipboard();

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null || EditorCanvas.CurrentBitmap is null) return;
        EditorCanvas.CommitActiveTextBox();

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = _currentPhoto.FileName,
            Filter = "JPEG 图片 (*.jpg)|*.jpg|PNG 图片 (*.png)|*.png",
            DefaultExt = ".jpg"
        };

        if (dlg.ShowDialog(this) == true)
        {
            BitmapEncoder encoder = System.IO.Path.GetExtension(dlg.FileName).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = 95 };
            encoder.Frames.Add(BitmapFrame.Create(EditorCanvas.CurrentBitmap));
            using var fs = File.Create(dlg.FileName);
            encoder.Save(fs);
            ShowToast($"✓ 已保存到 {System.IO.Path.GetFileName(dlg.FileName)}");
        }
    }

    private void DeleteCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null) return;
        var toDelete = _currentPhoto;
        int idx = _storageService.Photos.IndexOf(toDelete);
        _storageService.DeletePhoto(toDelete);

        if (_storageService.Photos.Count > 0)
            SelectPhoto(_storageService.Photos[Math.Clamp(idx, 0, _storageService.Photos.Count - 1)], adaptWindow: true);
        else
            SelectPhoto(null, adaptWindow: false);

        ShowToast("已删除照片");
    }

    // --- Drag-Out & Filmstrip & Zoom Bar ---

    private void DragOutPill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pillMouseDown = true;
        _pillDragStart = e.GetPosition(this);
    }

    private void DragOutPill_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_pillMouseDown || e.LeftButton != MouseButtonState.Pressed) return;
        if ((e.GetPosition(this) - _pillDragStart).Length > 5)
        {
            _pillMouseDown = false;
            BeginExternalDrag(_currentPhoto);
        }
    }

    private void FilmstripItem_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is CapturedPhoto photo)
        {
            _thumbDragCandidate = photo;
            _thumbDragStart = e.GetPosition(this);
        }
    }

    private void FilmstripItem_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_thumbDragCandidate is null || e.LeftButton != MouseButtonState.Pressed) return;
        if ((e.GetPosition(this) - _thumbDragStart).Length > 7)
        {
            var photo = _thumbDragCandidate;
            _thumbDragCandidate = null;
            BeginExternalDrag(photo);
        }
    }

    private void FilmstripItem_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_thumbDragCandidate is not null)
        {
            SelectPhoto(_thumbDragCandidate, adaptWindow: true);
            _thumbDragCandidate = null;
        }
    }

    private void ToggleFilmstrip_Click(object sender, RoutedEventArgs e)
    {
        FilmstripPanel.Visibility = FilmstripPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingZoomSlider || EditorCanvas is null) return;
        EditorCanvas.SetZoom(e.NewValue);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => EditorCanvas.ZoomBy(1.0 / 1.2);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => EditorCanvas.ZoomBy(1.2);
    private void ResetZoom_Click(object sender, RoutedEventArgs e) => EditorCanvas.ResetZoom();

    private void OpenCapturesFolder_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.EnsureSaveFolder();
        Process.Start(new ProcessStartInfo("explorer.exe", _settingsService.Settings.SaveFolder) { UseShellExecute = true });
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Don't hijack Ctrl+C / Delete / Enter when the user is selecting/editing text inside OcrFullTextBox
        bool focusInOcrTextBox = ReferenceEquals(Keyboard.FocusedElement, OcrFullTextBox);

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.C && !focusInOcrTextBox) { CopyCurrentImageToClipboard(); e.Handled = true; }
            else if (e.Key == Key.Z && !focusInOcrTextBox) { EditorCanvas.Undo(); e.Handled = true; }
            else if (e.Key == Key.Y && !focusInOcrTextBox) { EditorCanvas.Redo(); e.Handled = true; }
            else if (e.Key == Key.S) { SaveAs_Click(this, new RoutedEventArgs()); e.Handled = true; }
            else if (e.Key == Key.O) { OpenInDefaultViewer_Click(this, new RoutedEventArgs()); e.Handled = true; }
            else if (e.Key == Key.T) { OcrCmd_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
        else if (e.Key == Key.Enter && EditorCanvas.HasActiveCrop && !focusInOcrTextBox)
        {
            EditorCanvas.ApplyCrop();
            UpdateHeaderModeHighlights();
            if (EditorCanvas.CurrentBitmap is { } bmp)
                AdaptWindowToPhotoAspect(bmp.PixelWidth, bmp.PixelHeight);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (ConnectionPopup.IsOpen) { ConnectionPopup.IsOpen = false; e.Handled = true; return; }
            if (OverflowPopup.IsOpen) { OverflowPopup.IsOpen = false; e.Handled = true; return; }
            if (_isOcrDrawerOpen)
            {
                CloseOcrDrawer();
                e.Handled = true;
                return;
            }
            if (_isBarcodeDrawerOpen)
            {
                _isBarcodeDrawerOpen = false;
                EditorCanvas.ClearCodeHighlight();
                RefreshOverlayDrawersVisibility();
                e.Handled = true;
                return;
            }

            if (EditorCanvas.ActiveTool == EditorTool.Crop)
            {
                EditorCanvas.CancelCrop();
                UpdateHeaderModeHighlights();
                e.Handled = true;
            }
            else if (_isMarkupOpen)
            {
                ExitMarkupMode();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Delete && EditorCanvas.ActiveTool == EditorTool.DragOut && !focusInOcrTextBox)
        {
            DeleteCurrent_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    // --- High-Accuracy Multi-Language OCR (PP-OCRv5 Server + Korean) ---

    private void ResetOcrForPhotoChange()
    {
        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        _ocrCts = null;
        _isOcrRunning = false;
        _currentOcrResult = null;
        _ocrResultPhotoId = null;
        _isOcrDrawerOpen = false;
        OcrLinesList.ItemsSource = null;
        OcrFullTextBox.Text = string.Empty;
        OcrMetaBadgeText.Text = string.Empty;
        OcrStatusBtn.Visibility = Visibility.Collapsed;
        EditorCanvas.ClearCodeHighlight();
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void OcrCmd_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null || EditorCanvas.CurrentBitmap is null) return;

        // Exit edit modes cleanly so user isn't stuck
        if (EditorCanvas.ActiveTool == EditorTool.Crop)
            EditorCanvas.CancelCrop();
        if (_isMarkupOpen)
            ExitMarkupMode();

        if (_isOcrDrawerOpen && !_isOcrRunning)
        {
            CloseOcrDrawer();
            return;
        }

        _isBarcodeDrawerOpen = false;
        _isOcrDrawerOpen = true;
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();

        // If we already have a cached result for this exact photo & mode, show it immediately!
        if (_currentOcrResult is not null &&
            _ocrResultPhotoId == _currentPhoto.Id &&
            _currentOcrResult.Mode == _ocrLanguageMode)
        {
            RenderOcrResultView();
            return;
        }

        if (!_ocrService.IsCoreReady)
        {
            ShowOcrState(missingModel: true);
            return;
        }

        _ = RunOcrForCurrentPhotoAsync(openDrawer: true);
    }

    private void CloseOcrDrawer()
    {
        _isOcrDrawerOpen = false;
        EditorCanvas.ClearCodeHighlight();
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void CloseOcrDrawer_Click(object sender, RoutedEventArgs e) => CloseOcrDrawer();

    private void OcrRerun_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null || EditorCanvas.CurrentBitmap is null) return;
        if (!_ocrService.IsCoreReady)
        {
            ShowOcrState(missingModel: true);
            return;
        }
        _ = RunOcrForCurrentPhotoAsync(openDrawer: true);
    }

    private void OcrCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _ocrCts?.Cancel(); } catch { }
    }

    private void OcrModeSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag &&
            Enum.TryParse<OcrLanguageMode>(tag, true, out var nextMode))
        {
            if (_ocrLanguageMode == nextMode && _currentOcrResult is not null) return;
            _ocrLanguageMode = nextMode;
            _settingsService.Settings.OcrLanguageMode = nextMode.ToString();
            _settingsService.Save();
            UpdateOcrSegmentVisuals();

            if (_currentPhoto is not null && EditorCanvas.CurrentBitmap is not null && _ocrService.IsCoreReady)
            {
                _ = RunOcrForCurrentPhotoAsync(openDrawer: true);
            }
        }
    }

    private void OcrViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            _ocrShowLinesView = string.Equals(tag, "Lines", StringComparison.OrdinalIgnoreCase);
            if (!_ocrShowLinesView) EditorCanvas.ClearCodeHighlight();
            UpdateOcrSegmentVisuals();
            if (_currentOcrResult is not null && _currentOcrResult.LineCount > 0)
                RenderOcrResultView();
        }
    }

    private void UpdateOcrSegmentVisuals()
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var activeFg = (System.Windows.Media.Brush)FindResource("AccentForegroundBrush");
        var normalFg = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");

        void StyleBtn(System.Windows.Controls.Button btn, bool active)
        {
            btn.Background = active ? activeBg : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = active ? activeFg : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        StyleBtn(OcrModeAutoBtn, _ocrLanguageMode == OcrLanguageMode.Auto);
        StyleBtn(OcrModeCjkBtn, _ocrLanguageMode == OcrLanguageMode.CjkEn);
        StyleBtn(OcrModeKoBtn, _ocrLanguageMode == OcrLanguageMode.KoreanEn);

        StyleBtn(OcrViewFullBtn, !_ocrShowLinesView);
        StyleBtn(OcrViewLinesBtn, _ocrShowLinesView);
    }

    private async void OcrDrawerDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_ocrDownloadCts is not null)
        {
            _ocrDownloadCts.Cancel();
            return;
        }

        _ocrDownloadCts = new CancellationTokenSource();
        OcrDrawerDownloadBtn.Content = "取消下载";
        OcrDrawerDownloadBar.Visibility = Visibility.Visible;
        OcrDrawerDownloadStatus.Visibility = Visibility.Visible;
        OcrDrawerDownloadBar.Value = 0;
        OcrDrawerDownloadStatus.Text = "正在连接模型源...";

        var progress = new Progress<OcrDownloadProgress>(p =>
        {
            OcrDrawerDownloadBar.Value = p.OverallPercent;
            OcrDrawerDownloadStatus.Text = p.StatusText;
        });

        try
        {
            await _ocrService.ModelManager.EnsureModelsDownloadedAsync(progress, _ocrDownloadCts.Token);
            ShowToast("✓ OCR 高精度模型已就绪");
            if (_currentPhoto is not null && EditorCanvas.CurrentBitmap is not null)
            {
                await RunOcrForCurrentPhotoAsync(openDrawer: true);
            }
        }
        catch (OperationCanceledException)
        {
            OcrDrawerDownloadStatus.Text = "已取消模型下载";
        }
        catch (Exception ex)
        {
            OcrDrawerDownloadStatus.Text = $"下载失败：{ex.Message}";
        }
        finally
        {
            _ocrDownloadCts.Dispose();
            _ocrDownloadCts = null;
            OcrDrawerDownloadBtn.Content = "一键下载并识别";
        }
    }

    private async Task RunOcrForCurrentPhotoAsync(bool openDrawer)
    {
        var photo = _currentPhoto;
        var bitmap = EditorCanvas.CurrentBitmap;
        if (photo is null || bitmap is null) return;

        try { _ocrCts?.Cancel(); _ocrCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _ocrCts = cts;
        _isOcrRunning = true;

        if (openDrawer)
        {
            _isBarcodeDrawerOpen = false;
            _isOcrDrawerOpen = true;
            UpdateHeaderModeHighlights();
            RefreshOverlayDrawersVisibility();
        }

        ShowOcrState(loading: true);
        OcrLoadingStatusText.Text = "正在高精度分析图像...";
        OcrLoadingBar.IsIndeterminate = true;
        OcrMetaBadgeText.Text = "识别中...";

        var progress = new Progress<(int Completed, int Total, string Stage)>(p =>
        {
            if (cts.IsCancellationRequested) return;
            OcrLoadingStatusText.Text = p.Stage;
            if (p.Total > 0)
            {
                OcrLoadingBar.IsIndeterminate = false;
                OcrLoadingBar.Value = Math.Clamp((double)p.Completed / p.Total * 100.0, 0, 100);
            }
            else
            {
                OcrLoadingBar.IsIndeterminate = true;
            }
        });

        try
        {
            var result = await _ocrService.RecognizeAsync(bitmap, _ocrLanguageMode, progress, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_currentPhoto, photo)) return;

            _currentOcrResult = result;
            _ocrResultPhotoId = photo.Id;
            _isOcrRunning = false;

            if (result.LineCount > 0)
            {
                OcrStatusCountText.Text = $"{result.LineCount} 行";
                OcrStatusBtn.Visibility = Visibility.Visible;
            }
            else
            {
                OcrStatusBtn.Visibility = Visibility.Collapsed;
            }

            RenderOcrResultView();
        }
        catch (OperationCanceledException)
        {
            _isOcrRunning = false;
            OcrMetaBadgeText.Text = "";
            if (_currentOcrResult is not null && _ocrResultPhotoId == _currentPhoto?.Id)
                RenderOcrResultView();
            else
                ShowOcrState(empty: true, emptyMessage: "已取消文字识别");
        }
        catch (Exception ex)
        {
            _isOcrRunning = false;
            OcrMetaBadgeText.Text = "";
            ShowOcrState(empty: true, emptyMessage: $"识别失败：{ex.Message}");
        }
    }

    private void RenderOcrResultView()
    {
        if (_currentOcrResult is null || _currentOcrResult.LineCount == 0)
        {
            OcrMetaBadgeText.Text = _currentOcrResult is not null ? $"0 行 · {_currentOcrResult.ElapsedMs / 1000.0:F1}s" : "";
            ShowOcrState(empty: true, emptyMessage: "未检测到可识别的文字");
            return;
        }

        var r = _currentOcrResult;
        string koTag = r.UsedKoreanFallback && r.Mode == OcrLanguageMode.Auto ? " · 含韩语" : "";
        OcrMetaBadgeText.Text = $"{r.LineCount} 行 · {r.ElapsedMs / 1000.0:F1}s{koTag}";

        OcrFullTextBox.Text = r.FullText;
        OcrLinesList.ItemsSource = r.Lines;

        ShowOcrState(showResults: true);
    }

    private void ShowOcrState(
        bool missingModel = false,
        bool loading = false,
        bool empty = false,
        bool showResults = false,
        string? emptyMessage = null)
    {
        OcrModelMissingPanel.Visibility = missingModel ? Visibility.Visible : Visibility.Collapsed;
        OcrLoadingPanel.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        OcrEmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrEmpty(emptyMessage)) OcrEmptyText.Text = emptyMessage;

        OcrFullTextBox.Visibility = showResults && !_ocrShowLinesView ? Visibility.Visible : Visibility.Collapsed;
        OcrLinesScroll.Visibility = showResults && _ocrShowLinesView ? Visibility.Visible : Visibility.Collapsed;
        OcrFooterBar.Visibility = showResults ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OcrCopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = OcrFullTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        CopyDetectedText(text, "✓ 已复制全部识别文字");
    }

    private void OcrCopyMerged_Click(object sender, RoutedEventArgs e)
    {
        if (_currentOcrResult is null || string.IsNullOrWhiteSpace(_currentOcrResult.MergedParagraphText)) return;
        CopyDetectedText(_currentOcrResult.MergedParagraphText, "✓ 已复制合并后的连贯段落");
    }

    private void OcrLineCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is OcrLineResult line)
            EditorCanvas.HighlightNormalizedRegion(line.NormalizedBounds, line.IndexBadge);
    }

    private void OcrLineCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        EditorCanvas.ClearCodeHighlight();
    }

    private void OcrLineText_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is OcrLineResult line)
            CopyDetectedText(line.Text, "✓ 已复制该行文字");
    }

    private void OcrLineCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is OcrLineResult line)
            CopyDetectedText(line.Text, "✓ 已复制该行文字");
    }

    // --- QR / Barcode Auto-Recognition & Selective Actions ---

    private void ClearBarcodeResults()
    {
        try { _barcodeScanCts?.Cancel(); _barcodeScanCts?.Dispose(); } catch { }
        _barcodeScanCts = null;
        _detectedCodes = [];
        _barcodeQuickBarDismissed = false;
        _isBarcodeDrawerOpen = false;
        BarcodeResultsList.ItemsSource = null;
        EditorCanvas.ClearCodeHighlight();
        RefreshOverlayDrawersVisibility();
    }

    private async void StartBarcodeScan(BitmapSource bitmap, bool resetDismissed)
    {
        try { _barcodeScanCts?.Cancel(); _barcodeScanCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _barcodeScanCts = cts;

        if (resetDismissed)
        {
            _barcodeQuickBarDismissed = false;
            _isBarcodeDrawerOpen = false;
        }

        _detectedCodes = [];
        BarcodeResultsList.ItemsSource = null;
        EditorCanvas.ClearCodeHighlight();
        RefreshOverlayDrawersVisibility();

        try
        {
            var results = await BarcodeScanService.ScanAsync(bitmap, cts.Token);
            if (cts.IsCancellationRequested) return;

            _detectedCodes = results;
            BarcodeResultsList.ItemsSource = _detectedCodes;
            UpdateBarcodeContentDisplay();
            RefreshOverlayDrawersVisibility();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer photo/edit
        }
        catch
        {
            // Ignore malformed image decode errors
        }
    }

    private void UpdateBarcodeContentDisplay()
    {
        int count = _detectedCodes.Count;
        if (count == 0) return;

        BarcodeStatusCountText.Text = count.ToString();
        DrawerTitleText.Text = $"识别结果 ({count})";
        DrawerCopyAllBtn.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (count == 1)
        {
            var item = _detectedCodes[0];
            SingleCodeFormatText.Text = item.FormatLabel;
            SingleCodePreviewText.Text = item.SingleLinePreview;
            SingleCodePreviewText.ToolTip = $"{item.RawText}\n\n点击直接复制";
            SingleCodeOpenBtn.Visibility = item.HasUrl ? Visibility.Visible : Visibility.Collapsed;
            SingleCodePanel.Visibility = Visibility.Visible;
            MultiCodePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            MultiCodeSummaryText.Text = $"识别到 {count} 个码";
            SingleCodePanel.Visibility = Visibility.Collapsed;
            MultiCodePanel.Visibility = Visibility.Visible;
        }
    }

    private void RefreshOverlayDrawersVisibility()
    {
        bool hasPhoto = _currentPhoto is not null;
        bool hasCodes = _detectedCodes.Count > 0 && hasPhoto;
        bool isEditing = _isMarkupOpen || EditorCanvas.ActiveTool != EditorTool.DragOut;

        BarcodeStatusBtn.Visibility = hasCodes ? Visibility.Visible : Visibility.Collapsed;
        OcrStatusBtn.Visibility = (hasPhoto && _currentOcrResult is { LineCount: > 0 } && _ocrResultPhotoId == _currentPhoto?.Id)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!hasPhoto || isEditing)
        {
            BarcodeQuickBar.Visibility = Visibility.Collapsed;
            BarcodeDrawer.Visibility = Visibility.Collapsed;
            OcrDrawer.Visibility = Visibility.Collapsed;
            EditorCanvas.ClearCodeHighlight();
            return;
        }

        OcrDrawer.Visibility = _isOcrDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        BarcodeDrawer.Visibility = (!_isOcrDrawerOpen && hasCodes && _isBarcodeDrawerOpen) ? Visibility.Visible : Visibility.Collapsed;
        BarcodeQuickBar.Visibility = (hasCodes && !_isBarcodeDrawerOpen && !_barcodeQuickBarDismissed)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CopyDetectedText(string text, string toastMsg = "✓ 已复制识别内容")
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            ShowToast(toastMsg);
        }
        catch
        {
            ShowToast("复制失败，请重试");
        }
    }

    private void OpenDetectedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ShowToast("链接格式不受支持");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            ShowToast("✓ 已在浏览器中打开链接");
        }
        catch
        {
            ShowToast("无法启动浏览器打开链接");
        }
    }

    private void BarcodeQuickBar_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_detectedCodes.Count == 1)
            EditorCanvas.HighlightNormalizedRegion(_detectedCodes[0].NormalizedBounds, _detectedCodes[0].FormatLabel);
    }

    private void BarcodeQuickBar_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isBarcodeDrawerOpen)
            EditorCanvas.ClearCodeHighlight();
    }

    private void SingleCodePreview_Click(object sender, MouseButtonEventArgs e)
    {
        if (_detectedCodes.Count == 1)
            CopyDetectedText(_detectedCodes[0].RawText);
    }

    private void SingleCodeCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_detectedCodes.Count == 1)
            CopyDetectedText(_detectedCodes[0].RawText);
    }

    private void SingleCodeOpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_detectedCodes.Count == 1)
            OpenDetectedUrl(_detectedCodes[0].UrlToOpen);
    }

    private void CopyAllCodes_Click(object sender, RoutedEventArgs e)
    {
        if (_detectedCodes.Count == 0) return;
        var all = string.Join(Environment.NewLine, _detectedCodes.Select(c => c.RawText));
        try
        {
            System.Windows.Clipboard.SetText(all);
            ShowToast($"✓ 已复制全部 {_detectedCodes.Count} 条识别内容");
        }
        catch
        {
            ShowToast("复制失败，请重试");
        }
    }

    private void ToggleBarcodeDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (_detectedCodes.Count == 0) return;

        if (EditorCanvas.ActiveTool == EditorTool.Crop)
            EditorCanvas.CancelCrop();
        if (_isMarkupOpen)
            ExitMarkupMode();

        _isOcrDrawerOpen = false;
        _isBarcodeDrawerOpen = !_isBarcodeDrawerOpen;
        if (!_isBarcodeDrawerOpen)
            EditorCanvas.ClearCodeHighlight();
        UpdateHeaderModeHighlights();
        RefreshOverlayDrawersVisibility();
    }

    private void CloseBarcodeDrawer_Click(object sender, RoutedEventArgs e)
    {
        _isBarcodeDrawerOpen = false;
        EditorCanvas.ClearCodeHighlight();
        RefreshOverlayDrawersVisibility();
    }

    private void DismissBarcodeQuickBar_Click(object sender, RoutedEventArgs e)
    {
        _barcodeQuickBarDismissed = true;
        EditorCanvas.ClearCodeHighlight();
        RefreshOverlayDrawersVisibility();
    }

    private void BarcodeCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DetectedCode code)
            EditorCanvas.HighlightNormalizedRegion(code.NormalizedBounds, code.IndexBadge);
    }

    private void BarcodeCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        EditorCanvas.ClearCodeHighlight();
    }

    private void BarcodeCardText_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DetectedCode code)
            CopyDetectedText(code.RawText);
    }

    private void BarcodeCardCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DetectedCode code)
            CopyDetectedText(code.RawText);
    }

    private void BarcodeCardOpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DetectedCode code)
            OpenDetectedUrl(code.UrlToOpen);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
