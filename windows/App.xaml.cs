using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SnapBeam.Services;

namespace SnapBeam;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\SnapBeam_SingleInstance_Mutex";
    private const string WakeEventName = "Global\\SnapBeam_WakeExisting_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    private SettingsService? _settingsService;
    private PhotoStorageService? _storageService;
    private DiscoveryService? _discoveryService;
    private LanServerService? _serverService;
    private OcrModelManager? _ocrModelManager;
    private OcrService? _ocrService;
    private MainWindow? _mainWindow;
    private System.Windows.Forms.NotifyIcon? _trayIcon;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Single-instance check
        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        StartWakeListener();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        _settingsService = new SettingsService();
        ThemeService.ApplyTheme(_settingsService.Settings.ThemeMode);
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        _storageService = new PhotoStorageService(_settingsService);
        _storageService.LoadExistingPhotos();

        _ocrModelManager = new OcrModelManager();
        _ocrService = new OcrService(_ocrModelManager);

        _serverService = new LanServerService(_settingsService, _storageService);
        _discoveryService = new DiscoveryService(_settingsService);

        _mainWindow = new MainWindow(_settingsService, _storageService, _serverService, _ocrService);
        MainWindow = _mainWindow;

        _serverService.PhotoReceived += photo =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow.ShowAndPresentPhoto(photo, _settingsService.Settings.PopupOnReceive);
            });
        };

        _serverService.ServerError += msg =>
        {
            Dispatcher.Invoke(() => _mainWindow.ShowToast(msg));
        };

        SetupTrayIcon();

        await _serverService.StartAsync();
        _discoveryService.Start();

        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        if (_settingsService is null) return;
        if (string.Equals(_settingsService.Settings.ThemeMode, "System", StringComparison.OrdinalIgnoreCase))
        {
            Dispatcher.Invoke(() => ThemeService.ApplyTheme("System"));
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "snapbeam.log"),
                $"[{DateTime.Now:O}] UI Exception: {e.Exception}\n");
        }
        catch { }

        _mainWindow?.ShowToast($"操作异常：{e.Exception.Message}");
        e.Handled = true;
    }

    private void StartWakeListener()
    {
        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeCts = new CancellationTokenSource();
        var token = _wakeCts.Token;

        _ = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                if (_wakeEvent.WaitOne(500))
                {
                    Dispatcher.Invoke(() => _mainWindow?.BringToForegroundCleanly());
                }
            }
        }, token);
    }

    private void SetupTrayIcon()
    {
        Icon? appIcon = null;
        try
        {
            var streamInfo = GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (streamInfo is not null)
                appIcon = new Icon(streamInfo.Stream);
        }
        catch { }

        appIcon ??= SystemIcons.Application;

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开 SnapBeam", null, (_, _) => Dispatcher.Invoke(() => _mainWindow?.BringToForegroundCleanly()));
        menu.Items.Add("打开照片保存目录", null, (_, _) =>
        {
            if (_settingsService is not null)
            {
                _settingsService.EnsureSaveFolder();
                Process.Start(new ProcessStartInfo("explorer.exe", _settingsService.Settings.SaveFolder) { UseShellExecute = true });
            }
        });
        menu.Items.Add("设置...", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _mainWindow?.BringToForegroundCleanly();
            _mainWindow?.OpenSettingsModal();
        }));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出 SnapBeam", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        var primaryIp = DiscoveryService.GetPrimaryLanIp();
        var port = _settingsService?.Settings.Port ?? 27451;

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = appIcon,
            Text = $"SnapBeam · {primaryIp}:{port}",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => _mainWindow?.BringToForegroundCleanly());
    }

    private async void ExitApplication()
    {
        try
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            _wakeCts?.Cancel();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _discoveryService?.Dispose();
            _ocrService?.Dispose();
            if (_serverService is not null)
                await _serverService.DisposeAsync();
            _mainWindow?.AllowRealClose();
            _mainWindow?.Close();
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        finally
        {
            Shutdown();
        }
    }
}
