using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace SnapBeam.Services;

/// <summary>
/// Manages dynamic Light / Dark / System Windows 11 Fluent theming and native DWM window frame sync.
/// </summary>
public static class ThemeService
{
    private static readonly Uri DarkUri = new("Themes/DarkTheme.xaml", UriKind.Relative);
    private static readonly Uri LightUri = new("Themes/LightTheme.xaml", UriKind.Relative);

    public static bool IsCurrentlyDark { get; private set; } = true;

    public static event Action<bool>? ThemeApplied;

    public static bool ResolveIsDark(string? themeMode)
    {
        if (string.Equals(themeMode, "Light", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase))
            return true;

        // "System": read Windows AppsUseLightTheme (1 = Light, 0 = Dark)
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i) return i == 0;
        }
        catch { }

        return true;
    }

    public static void ApplyTheme(string? themeMode)
    {
        bool isDark = ResolveIsDark(themeMode);
        IsCurrentlyDark = isDark;

        var app = System.Windows.Application.Current;
        if (app is null) return;

        var merged = app.Resources.MergedDictionaries;
        var targetUri = isDark ? DarkUri : LightUri;

        // Remove any previous theme dictionary
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString;
            if (src is not null &&
                (src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Insert(0, new ResourceDictionary { Source = targetUri });

        // Sync native DWM dark/light window frame on all open WPF windows
        foreach (Window win in app.Windows)
        {
            ApplyDwmFrame(win, isDark);
        }

        ThemeApplied?.Invoke(isDark);
    }

    public static void ApplyDwmFrame(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int darkMode = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));
            int cornerPref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
