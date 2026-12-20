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

    public MainWindow(SettingsService settingsService, PhotoStorageService storageService, LanServerService serverService)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _storageService = storageService;
        _serverService = serverService;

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
                _isBarcodeDrawerOpen = false;
            UpdateHeaderModeHighlights();
            RefreshBarcodeUiVisibility();
        };
        EditorCanvas.ZoomChanged += zoom =>
        {
            _syncingZoomSlider = true;
            ZoomSlider.Value = Math.Clamp(zoom, ZoomSlider.Minimum, ZoomSlider.Maximum);
            ZoomPercentBtn.Content = $"{(int)Math.Round(zoom * 100)}%";
            _syncingZoomSlider = false;
        };

        _serverService.ClientsChanged += clients => Dispatcher.Invoke(() => UpdateConnectionStatus(clients));
        _settingsService.SettingsChanged += _ => Dispatcher.Invoke(() =>
        {
            UpdateHistoryCount();
            RefreshEmptyStateNetworkInfo();
            UpdateConnectionStatus(_serverService.GetConnectedClients());
        });

        Topmost = _settingsService.Settings.AlwaysOnTop;
        UpdatePinVisual();
        UpdateActiveMarkupToolVisuals(EditorTool.Pen);
        UpdateCropAspectVisuals(CropAspectPreset.Free);
        UpdateStrokeSizeVisuals(5);
        RefreshEmptyStateNetworkInfo();
        UpdateConnectionStatus(_serverService.GetConnectedClients());
        UpdateHistoryCount();

        if (_storageService.Photos.Count > 0)
            SelectPhoto(_storageService.Photos[0], adaptWindow: true);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int darkMode = 1;
            DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));
            int cornerPref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
        catch { }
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

        bool showLabels = w >= 840;
        bool showPinInline = w >= 780;
        bool showSecondaryTier2 = w >= 700; // Flip, SaveAs, Delete
        bool showSecondaryTier1 = w >= 590; // Rotate, Undo, Redo

        CropLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        MarkupLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        DragLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        CopyLabel.Visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;

        RotateCmdBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        UndoDivider.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        UndoBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;
        RedoBtn.Visibility = showSecondaryTier1 ? Visibility.Visible : Visibility.Collapsed;

        FlipCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;
        SaveAsCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;
        DeleteCmdBtn.Visibility = showSecondaryTier2 ? Visibility.Visible : Visibility.Collapsed;

        PinButton.Visibility = showPinInline ? Visibility.Visible : Visibility.Collapsed;

        // Populate overflow menu visibility (show only items hidden from the inline bar)
        MenuRotateBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuUndoBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuRedoBtn.Visibility = showSecondaryTier1 ? Visibility.Collapsed : Visibility.Visible;
        MenuFlipBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuSaveAsBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuDeleteBtn.Visibility = showSecondaryTier2 ? Visibility.Collapsed : Visibility.Visible;
        MenuPinBtn.Visibility = showPinInline ? Visibility.Collapsed : Visibility.Visible;

        bool hasOverflow = !showPinInline || !showSecondaryTier2 || !showSecondaryTier1;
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

        var bmp = PhotoStorageService.LoadFullImage(photo.FilePath);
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
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(45, 96, 205, 255));
        var transparent = System.Windows.Media.Brushes.Transparent;

        CropCmdBtn.Background = EditorCanvas.ActiveTool == EditorTool.Crop ? activeBg : transparent;
        MarkupCmdBtn.Background = _isMarkupOpen ? activeBg : transparent;
    }

    private void UpdateActiveMarkupToolVisuals(EditorTool tool)
    {
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 96, 205, 255));
        var transparent = System.Windows.Media.Brushes.Transparent;

        ToolPenBtn.Background = tool == EditorTool.Pen ? activeBg : transparent;
        ToolArrowBtn.Background = tool == EditorTool.Arrow ? activeBg : transparent;
        ToolRectBtn.Background = tool == EditorTool.Rectangle ? activeBg : transparent;
        ToolMosaicBtn.Background = tool == EditorTool.Mosaic ? activeBg : transparent;
        ToolTextBtn.Background = tool == EditorTool.Text ? activeBg : transparent;
    }

    private void UpdateCropAspectVisuals(CropAspectPreset preset)
    {
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 96, 205, 255));
        var transparent = System.Windows.Media.Brushes.Transparent;

        RatioFreeBtn.Background = preset == CropAspectPreset.Free ? activeBg : transparent;
        RatioOrigBtn.Background = preset == CropAspectPreset.Original ? activeBg : transparent;
        Ratio1x1Btn.Background = preset == CropAspectPreset.Square1x1 ? activeBg : transparent;
        Ratio4x3Btn.Background = preset == CropAspectPreset.Ratio4x3 ? activeBg : transparent;
        Ratio16x9Btn.Background = preset == CropAspectPreset.Ratio16x9 ? activeBg : transparent;
    }

    private void UpdateStrokeSizeVisuals(double px)
    {
        var activeBg = new SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 96, 205, 255));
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

    // --- Header, LED Popup, Overflow Menu & Window Controls ---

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
    private void MenuSaveAs_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; SaveAs_Click(sender, e); }
    private void MenuPin_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; PinButton_Click(sender, e); }
    private void MenuDelete_Click(object sender, RoutedEventArgs e) { OverflowPopup.IsOpen = false; DeleteCurrent_Click(sender, e); }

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
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 205, 255))
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsModal();

    public void OpenSettingsModal()
    {
        var dlg = new SettingsWindow(_settingsService, _storageService) { Owner = this };
        dlg.ShowDialog();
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
        MarkupSubBar.Visibility = Visibility.Collapsed;
        UpdateCropAspectVisuals(CropAspectPreset.Free);
        EditorCanvas.ActiveTool = EditorTool.Crop;
        UpdateHeaderModeHighlights();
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
        MarkupSubBar.Visibility = Visibility.Visible;
        EditorCanvas.ActiveTool = _lastMarkupTool;
        UpdateActiveMarkupToolVisuals(_lastMarkupTool);
        UpdateHeaderModeHighlights();
        RefreshBarcodeUiVisibility();
    }

    private void ExitMarkup_Click(object sender, RoutedEventArgs e) => ExitMarkupMode();

    private void ExitMarkupMode()
    {
        _isMarkupOpen = false;
        MarkupSubBar.Visibility = Visibility.Collapsed;
        EditorCanvas.ActiveTool = EditorTool.DragOut;
        UpdateHeaderModeHighlights();
        RefreshBarcodeUiVisibility();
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

            foreach (var child in ColorSwatchesPanel.Children)
            {
                if (child is System.Windows.Controls.Button b && b.Content is Ellipse el)
                {
                    bool selected = ReferenceEquals(b, btn);
                    el.Stroke = selected
                        ? System.Windows.Media.Brushes.White
                        : (b.Tag as string == "#111111" ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(136, 136, 136)) : null);
                    el.StrokeThickness = selected ? 1.8 : 1.0;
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
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.C) { CopyCurrentImageToClipboard(); e.Handled = true; }
            else if (e.Key == Key.Z) { EditorCanvas.Undo(); e.Handled = true; }
            else if (e.Key == Key.Y) { EditorCanvas.Redo(); e.Handled = true; }
            else if (e.Key == Key.S) { SaveAs_Click(this, new RoutedEventArgs()); e.Handled = true; }
        }
        else if (e.Key == Key.Enter && EditorCanvas.HasActiveCrop)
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
            if (_isBarcodeDrawerOpen)
            {
                _isBarcodeDrawerOpen = false;
                EditorCanvas.ClearCodeHighlight();
                RefreshBarcodeUiVisibility();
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
        else if (e.Key == Key.Delete && EditorCanvas.ActiveTool == EditorTool.DragOut)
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
        RefreshBarcodeUiVisibility();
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
        RefreshBarcodeUiVisibility();

        try
        {
            var results = await BarcodeScanService.ScanAsync(bitmap, cts.Token);
            if (cts.IsCancellationRequested) return;

            _detectedCodes = results;
            BarcodeResultsList.ItemsSource = _detectedCodes;
            UpdateBarcodeContentDisplay();
            RefreshBarcodeUiVisibility();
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

    private void RefreshBarcodeUiVisibility()
    {
        bool hasCodes = _detectedCodes.Count > 0 && _currentPhoto is not null;
        bool isEditing = _isMarkupOpen || EditorCanvas.ActiveTool != EditorTool.DragOut;

        BarcodeStatusBtn.Visibility = hasCodes ? Visibility.Visible : Visibility.Collapsed;

        if (!hasCodes || isEditing)
        {
            BarcodeQuickBar.Visibility = Visibility.Collapsed;
            BarcodeDrawer.Visibility = Visibility.Collapsed;
            EditorCanvas.ClearCodeHighlight();
            return;
        }

        BarcodeDrawer.Visibility = _isBarcodeDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        BarcodeQuickBar.Visibility = (!_isBarcodeDrawerOpen && !_barcodeQuickBarDismissed)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CopyDetectedText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            ShowToast("✓ 已复制识别内容");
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

        // If user clicks bottom bar icon while editing, exit edit mode cleanly first
        if (EditorCanvas.ActiveTool == EditorTool.Crop)
            EditorCanvas.CancelCrop();
        if (_isMarkupOpen)
            ExitMarkupMode();

        _isBarcodeDrawerOpen = !_isBarcodeDrawerOpen;
        if (!_isBarcodeDrawerOpen)
            EditorCanvas.ClearCodeHighlight();
        RefreshBarcodeUiVisibility();
    }

    private void CloseBarcodeDrawer_Click(object sender, RoutedEventArgs e)
    {
        _isBarcodeDrawerOpen = false;
        EditorCanvas.ClearCodeHighlight();
        RefreshBarcodeUiVisibility();
    }

    private void DismissBarcodeQuickBar_Click(object sender, RoutedEventArgs e)
    {
        _barcodeQuickBarDismissed = true;
        EditorCanvas.ClearCodeHighlight();
        RefreshBarcodeUiVisibility();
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
