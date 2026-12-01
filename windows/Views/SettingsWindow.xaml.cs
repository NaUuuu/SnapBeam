using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using SnapBeam.Services;

namespace SnapBeam.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly PhotoStorageService _storageService;
    private bool _initializing = true;

    public SettingsWindow(SettingsService settingsService, PhotoStorageService storageService)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _storageService = storageService;

        LoadValues();
        _initializing = false;
    }

    private void LoadValues()
    {
        var s = _settingsService.Settings;
        AutoStartCheck.IsChecked = StartupService.IsAutoStartEnabled() || s.AutoStart;
        PopupOnReceiveCheck.IsChecked = s.PopupOnReceive;
        AutoCopyCheck.IsChecked = s.AutoCopyOnReceive;
        MaxPhotosBox.Text = s.MaxSavedPhotos.ToString();
        MaxPhotosSlider.Value = Math.Clamp(s.MaxSavedPhotos, 1, 200);
        SaveFolderBox.Text = s.SaveFolder;
        DeviceNameBox.Text = s.DeviceName;

        var primaryIp = DiscoveryService.GetPrimaryLanIp();
        LanInfoText.Text = $"局域网地址: {primaryIp}:{s.Port}\n支持 mDNS 与 UDP 广播自动秒连，或用 iPhone 扫描右侧二维码";
        QrImage.Source = QrHelper.GeneratePairingQr(primaryIp, s.Port, s.DeviceName);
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

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在通过代理检查 GitHub Release...";
        var s = _settingsService.Settings;
        var res = await UpdateCheckService.CheckLatestReleaseAsync(s.GitHubRepo, s.ProxyUrl);
        UpdateStatusText.Text = res.Message;
        CheckUpdateBtn.IsEnabled = true;

        if (res.HasUpdate && !string.IsNullOrWhiteSpace(res.ReleaseUrl))
        {
            if (System.Windows.MessageBox.Show($"发现新版本 v{res.LatestVersion}，是否打开 GitHub 下载页面？",
                "SnapBeam 更新", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo(res.ReleaseUrl) { UseShellExecute = true });
            }
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Settings;

        if (int.TryParse(MaxPhotosBox.Text.Trim(), out int maxPhotos))
            s.MaxSavedPhotos = Math.Clamp(maxPhotos, 1, 500);

        s.AutoStart = AutoStartCheck.IsChecked == true;
        s.PopupOnReceive = PopupOnReceiveCheck.IsChecked == true;
        s.AutoCopyOnReceive = AutoCopyCheck.IsChecked == true;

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
        Close();
    }
}
