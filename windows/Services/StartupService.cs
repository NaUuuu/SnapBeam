using System.Diagnostics;
using Microsoft.Win32;

namespace SnapBeam.Services;

public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "SnapBeam";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var val = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key is null) return false;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return false;
                key.SetValue(AppValueName, $"\"{exePath}\" --minimized");
            }
            else
            {
                if (key.GetValue(AppValueName) is not null)
                    key.DeleteValue(AppValueName, false);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Prompts UAC elevation once if needed to add Windows Firewall inbound rules for LAN discovery and upload.
    /// </summary>
    public static bool AddFirewallRulesElevated(int tcpPort, int udpPort)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            var cmd = string.IsNullOrWhiteSpace(exePath)
                ? $"netsh advfirewall firewall delete rule name=\"SnapBeam TCP\" & " +
                  $"netsh advfirewall firewall delete rule name=\"SnapBeam UDP\" & " +
                  $"netsh advfirewall firewall add rule name=\"SnapBeam TCP\" dir=in action=allow protocol=TCP localport={tcpPort} profile=private,domain,public & " +
                  $"netsh advfirewall firewall add rule name=\"SnapBeam UDP\" dir=in action=allow protocol=UDP localport={udpPort} profile=private,domain,public & " +
                  $"netsh advfirewall firewall delete rule name=\"SnapBeam mDNS\" & " +
                  $"netsh advfirewall firewall add rule name=\"SnapBeam mDNS\" dir=in action=allow protocol=UDP localport=5353 profile=private,domain,public"
                : $"netsh advfirewall firewall delete rule name=\"SnapBeam\" & " +
                  $"netsh advfirewall firewall add rule name=\"SnapBeam\" dir=in action=allow program=\"{exePath}\" enable=yes profile=private,domain,public";

            var psi = new ProcessStartInfo("cmd.exe", $"/c {cmd}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(10000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
