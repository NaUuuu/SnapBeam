using System.IO;

namespace SnapBeam.Models;

public sealed class AppSettings
{
    public int MaxSavedPhotos { get; set; } = 20;
    public bool AutoStart { get; set; } = false;
    public bool PopupOnReceive { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = false;
    public bool AutoCopyOnReceive { get; set; } = false;
    public bool AutoOcrOnReceive { get; set; } = false;
    public string ThemeMode { get; set; } = "Dark"; // "Dark" | "Light" | "System"
    public string OcrLanguageMode { get; set; } = "Auto"; // "Auto" | "CjkEn" | "KoreanEn"
    public int Port { get; set; } = 27451;
    public int DiscoveryPort { get; set; } = 27450;
    public string DeviceName { get; set; } = Environment.MachineName;
    public string InstanceId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string SaveFolder { get; set; } = Path.Combine(AppContext.BaseDirectory, "Captures");
}
