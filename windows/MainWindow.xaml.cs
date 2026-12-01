using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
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

    // Drag initiation helpers
    private System.Windows.Point _pillDragStart;
    private bool _pillMouseDown;
    private System.Windows.Point _thumbDragStart;
    private CapturedPhoto? _thumbDragCandidate;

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
            CropConfirmBar.Visibility = inCrop ? Visibility.Visible : Visibility.Collapsed;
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
        UpdateActiveToolButtons(EditorTool.DragOut);
        RefreshEmptyStateNetworkInfo();
        UpdateConnectionStatus(_serverService.GetConnectedClients());
        UpdateHistoryCount();

        if (_storageService.Photos.Count > 0)
            SelectPhoto(_storageService.Photos[0]);
    }

    public void AllowRealClose() => _allowClose = true;

    public void ShowAndPresentPhoto(CapturedPhoto photo, bool forcePopup)
    {
        SelectPhoto(photo);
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

        // Briefly pulse Topmost so Windows allows popping above other apps cleanly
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

    private void SelectPhoto(CapturedPhoto? photo)
    {
        _currentPhoto = photo;

        if (photo is null)
        {
            EditorCanvas.LoadBitmap(null);
            EditorCanvas.Visibility = Visibility.Collapsed;
            FloatingToolbarHost.Visibility = Visibility.Collapsed;
            QuickActionsBar.Visibility = Visibility.Collapsed;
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
        UpdateActiveToolButtons(EditorTool.DragOut);
        EditorCanvas.LoadBitmap(bmp);

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        EditorCanvas.Visibility = Visibility.Visible;
        FloatingToolbarHost.Visibility = Visibility.Visible;
        QuickActionsBar.Visibility = Visibility.Visible;
        UpdatePhotoMetaText();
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
        EmptyQrImage.Source = QrHelper.GeneratePairingQr(ip, s.Port, s.DeviceName);
    }

    private void UpdateConnectionStatus(IReadOnlyList<ConnectedClientInfo> clients)
    {
        if (clients.Count > 0)
        {
            ConnectionDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
            var names = string.Join(", ", clients.Select(c => c.DeviceName).Distinct());
            ConnectionStatusText.Text = $"{names} 已连接";
            ConnectionStatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(167, 243, 208));
        }
        else
        {
            ConnectionDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
            var ip = DiscoveryService.GetPrimaryLanIp();
            ConnectionStatusText.Text = $"局域网待命 · {ip}";
            ConnectionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        }
    }

    private async void OnEditorBitmapModified(BitmapSource editedBitmap)
    {
        if (_currentPhoto is null) return;
        try
        {
            await _storageService.OverwritePhotoAsync(_currentPhoto, editedBitmap);
            UpdatePhotoMetaText();
        }
        catch
        {
            // Ignore transient IO conflicts
        }
    }

    private void UpdateUndoRedoButtons()
    {
        UndoBtn.IsEnabled = EditorCanvas.CanUndo;
        RedoBtn.IsEnabled = EditorCanvas.CanRedo;
    }

    private void UpdateActiveToolButtons(EditorTool tool)
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;

        ToolDragBtn.Background = tool == EditorTool.DragOut ? accent : transparent;
        ToolCropBtn.Background = tool == EditorTool.Crop ? accent : transparent;
        ToolPenBtn.Background = tool == EditorTool.Pen ? accent : transparent;
        ToolArrowBtn.Background = tool == EditorTool.Arrow ? accent : transparent;
        ToolRectBtn.Background = tool == EditorTool.Rectangle ? accent : transparent;
        ToolMosaicBtn.Background = tool == EditorTool.Mosaic ? accent : transparent;
        ToolTextBtn.Background = tool == EditorTool.Text ? accent : transparent;

        bool needsDrawOptions = tool is EditorTool.Pen or EditorTool.Arrow or EditorTool.Rectangle or EditorTool.Text;
        DrawOptionsBar.Visibility = needsDrawOptions ? Visibility.Visible : Visibility.Collapsed;
        CropConfirmBar.Visibility = tool == EditorTool.Crop ? Visibility.Visible : Visibility.Collapsed;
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
        catch
        {
            // Ignore external drag cancellation
        }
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

            // Also attach PNG stream for apps that prefer lossless PNG from clipboard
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

    // --- Event Handlers ---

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
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 165, 250))
            : (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsModal();
    private void ConnectionPill_Click(object sender, MouseButtonEventArgs e) => OpenSettingsModal();

    public void OpenSettingsModal()
    {
        var dlg = new SettingsWindow(_settingsService, _storageService) { Owner = this };
        dlg.ShowDialog();
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag && Enum.TryParse<EditorTool>(tag, out var tool))
        {
            EditorCanvas.ActiveTool = tool;
            UpdateActiveToolButtons(tool);
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            var col = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            EditorCanvas.StrokeColor = col;
            ShowToast("已切换标注颜色");
        }
    }

    private void StrokeSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string val && double.TryParse(val, out var px))
        {
            EditorCanvas.StrokeThickness = px;
        }
    }

    private void RotateRight_Click(object sender, RoutedEventArgs e) => EditorCanvas.Rotate(90);
    private void FlipH_Click(object sender, RoutedEventArgs e) => EditorCanvas.FlipHorizontal();
    private void Undo_Click(object sender, RoutedEventArgs e) => EditorCanvas.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => EditorCanvas.Redo();
    private void ApplyCrop_Click(object sender, RoutedEventArgs e) { EditorCanvas.ApplyCrop(); UpdateActiveToolButtons(EditorTool.DragOut); }
    private void CancelCrop_Click(object sender, RoutedEventArgs e) { EditorCanvas.CancelCrop(); UpdateActiveToolButtons(EditorTool.DragOut); }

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
            BitmapEncoder encoder = Path.GetExtension(dlg.FileName).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = 95 };
            encoder.Frames.Add(BitmapFrame.Create(EditorCanvas.CurrentBitmap));
            using var fs = File.Create(dlg.FileName);
            encoder.Save(fs);
            ShowToast($"✓ 已保存到 {Path.GetFileName(dlg.FileName)}");
        }
    }

    private void DeleteCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhoto is null) return;
        var toDelete = _currentPhoto;
        int idx = _storageService.Photos.IndexOf(toDelete);
        _storageService.DeletePhoto(toDelete);

        if (_storageService.Photos.Count > 0)
            SelectPhoto(_storageService.Photos[Math.Clamp(idx, 0, _storageService.Photos.Count - 1)]);
        else
            SelectPhoto(null);

        ShowToast("已删除照片");
    }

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
            SelectPhoto(_thumbDragCandidate);
            _thumbDragCandidate = null;
        }
    }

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
            UpdateActiveToolButtons(EditorTool.DragOut);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (EditorCanvas.ActiveTool == EditorTool.Crop)
            {
                EditorCanvas.CancelCrop();
                UpdateActiveToolButtons(EditorTool.DragOut);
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
