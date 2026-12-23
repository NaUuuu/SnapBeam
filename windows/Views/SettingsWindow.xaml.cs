using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using SnapBeam.Models;
using SnapBeam.Services;

namespace SnapBeam.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly PhotoStorageService _storageService;
    private readonly OcrModelManager _ocrModelManager;
    private bool _initializing = true;

    private string _selectedThemeMode = "Dark";
    private string _originalThemeMode = "Dark";
    private string _selectedOcrLang = "Auto";
    private CancellationTokenSource? _downloadCts;

    public SettingsWindow(SettingsService settingsService, PhotoStorageService storageService, OcrModelManager ocrModelManager)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _storageService = storageService;
        _ocrModelManager = ocrModelManager;

        LoadValues();
        _initializing = false;
    }

    private void LoadValues()
    {
        var s = _settingsService.Settings;
        _originalThemeMode = string.IsNullOrWhiteSpace(s.ThemeMode) ? "Dark" : s.ThemeMode;
        _selectedThemeMode = _originalThemeMode;
        _selectedOcrLang = string.IsNullOrWhiteSpace(s.OcrLanguageMode) ? "Auto" : s.OcrLanguageMode;

        AutoStartCheck.IsChecked = StartupService.IsAutoStartEnabled() || s.AutoStart;
        PopupOnReceiveCheck.IsChecked = s.PopupOnReceive;
        AutoCopyCheck.IsChecked = s.AutoCopyOnReceive;
        AutoOcrCheck.IsChecked = s.AutoOcrOnReceive;
        MaxPhotosBox.Text = s.MaxSavedPhotos.ToString();
        MaxPhotosSlider.Value = Math.Clamp(s.MaxSavedPhotos, 1, 200);
        SaveFolderBox.Text = s.SaveFolder;
        DeviceNameBox.Text = s.DeviceName;

        UpdateThemeSegmentVisuals();
        UpdateOcrLangSegmentVisuals();
        RefreshOcrModelStatus();

        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = ver is not null ? $"SnapBeam v{ver.Major}.{ver.Minor}.{ver.Build}" : "SnapBeam";

        var primaryIp = DiscoveryService.GetPrimaryLanIp();
        LanInfoText.Text = $"局域网地址: {primaryIp}:{s.Port}\n支持 mDNS 与 UDP 广播自动秒连，或用 iPhone 扫描右侧二维码";
        QrImage.Source = QrHelper.GeneratePairingQr(primaryIp, s.Port, s.DeviceName);
    }

    private void UpdateThemeSegmentVisuals()
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var activeFg = (System.Windows.Media.Brush)FindResource("AccentForegroundBrush");
        var normalFg = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");

        void StyleBtn(System.Windows.Controls.Button btn, string tag)
        {
            bool active = string.Equals(_selectedThemeMode, tag, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = active ? activeFg : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        StyleBtn(ThemeLightBtn, "Light");
        StyleBtn(ThemeDarkBtn, "Dark");
        StyleBtn(ThemeSystemBtn, "System");
    }

    private void UpdateOcrLangSegmentVisuals()
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var activeFg = (System.Windows.Media.Brush)FindResource("AccentForegroundBrush");
        var normalFg = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");

        void StyleBtn(System.Windows.Controls.Button btn, string tag)
        {
            bool active = string.Equals(_selectedOcrLang, tag, StringComparison.OrdinalIgnoreCase);
            btn.Background = active ? activeBg : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = active ? activeFg : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        StyleBtn(OcrAutoBtn, "Auto");
        StyleBtn(OcrCjkBtn, "CjkEn");
        StyleBtn(OcrKoBtn, "KoreanEn");
    }

    private void RefreshOcrModelStatus()
    {
        OcrModelStatusText.Text = _ocrModelManager.GetStatusSummary();
        OcrDownloadBtn.Content = _ocrModelManager.IsAllReady() ? "验证模型" : "下载模型";
    }

    private void ThemeOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string mode)
        {
            _selectedThemeMode = mode;
            ThemeService.ApplyTheme(mode); // Live instant preview!
            UpdateThemeSegmentVisuals();
            UpdateOcrLangSegmentVisuals();
        }
    }

    private void OcrLangOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string lang)
        {
            _selectedOcrLang = lang;
            UpdateOcrLangSegmentVisuals();
        }
    }

    private async void DownloadOcrModels_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadCts is not null)
        {
            _downloadCts.Cancel();
            return;
        }

        if (_ocrModelManager.IsAllReady())
        {
            RefreshOcrModelStatus();
            System.Windows.MessageBox.Show(
                "PP-OCRv6 + 韩语高精度模型包（中/日/韩/英 + 手写）均已完整就绪。",
                "SnapBeam OCR",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _downloadCts = new CancellationTokenSource();
        OcrDownloadBtn.Content = "取消下载";
        OcrDownloadProgress.Visibility = Visibility.Visible;
        OcrDownloadProgress.Value = 0;

        var progress = new Progress<OcrDownloadProgress>(p =>
        {
            OcrDownloadProgress.Value = p.OverallPercent;
            OcrModelStatusText.Text = p.StatusText;
        });

        try
        {
            await _ocrModelManager.EnsureModelsDownloadedAsync(progress, _downloadCts.Token);
            RefreshOcrModelStatus();
        }
        catch (OperationCanceledException)
        {
            OcrModelStatusText.Text = "已取消模型下载";
        }
        catch (Exception ex)
        {
            OcrModelStatusText.Text = $"下载失败：{ex.Message}";
        }
        finally
        {
            _downloadCts.Dispose();
            _downloadCts = null;
            OcrDownloadProgress.Visibility = Visibility.Collapsed;
            OcrDownloadBtn.Content = _ocrModelManager.IsAllReady() ? "验证模型" : "重试下载";
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void MaxPhotosSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing || MaxPhotosBox is null) return;
        MaxPhotosBox.Text = ((int)Math.Round(e.NewValue)).ToString();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.EnsureSaveFolder();
        Process.Start(new ProcessStartInfo("explorer.exe", _settingsService.Settings.SaveFolder) { UseShellExecute = true });
    }

    private void AddFirewallRule_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Settings;
        bool ok = StartupService.AddFirewallRulesElevated(s.Port, s.DiscoveryPort);
        System.Windows.MessageBox.Show(
            ok ? "已成功配置 Windows 防火墙放行规则！" : "防火墙配置已取消或失败，请以管理员权限重试。",
            "SnapBeam",
            MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        var s = _settingsService.Settings;

        if (int.TryParse(MaxPhotosBox.Text.Trim(), out int maxPhotos))
            s.MaxSavedPhotos = Math.Clamp(maxPhotos, 1, 500);

        s.AutoStart = AutoStartCheck.IsChecked == true;
        s.PopupOnReceive = PopupOnReceiveCheck.IsChecked == true;
        s.AutoCopyOnReceive = AutoCopyCheck.IsChecked == true;
        s.AutoOcrOnReceive = AutoOcrCheck.IsChecked == true;
        s.ThemeMode = _selectedThemeMode;
        s.OcrLanguageMode = _selectedOcrLang;

        if (!string.IsNullOrWhiteSpace(DeviceNameBox.Text))
            s.DeviceName = DeviceNameBox.Text.Trim();

        StartupService.SetAutoStart(s.AutoStart);
        _settingsService.Save();
        _storageService.PruneToLimit(s.MaxSavedPhotos);

        DialogResult = true;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        // Revert live preview theme if user cancelled
        if (!string.Equals(_selectedThemeMode, _originalThemeMode, StringComparison.OrdinalIgnoreCase))
        {
            ThemeService.ApplyTheme(_originalThemeMode);
        }
        Close();
    }
}
