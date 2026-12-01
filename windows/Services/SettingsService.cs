using System.IO;
using System.Text.Json;
using SnapBeam.Models;

namespace SnapBeam.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _settingsPath;

    public AppSettings Settings { get; private set; }

    public event Action<AppSettings>? SettingsChanged;

    public SettingsService()
    {
        _settingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");
        Settings = Load();
        EnsureSaveFolder();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.SaveFolder))
                        loaded.SaveFolder = Path.Combine(AppContext.BaseDirectory, "Captures");
                    if (string.IsNullOrWhiteSpace(loaded.DeviceName))
                        loaded.DeviceName = Environment.MachineName;
                    if (string.IsNullOrWhiteSpace(loaded.InstanceId))
                        loaded.InstanceId = Guid.NewGuid().ToString("N")[..12];
                    loaded.MaxSavedPhotos = Math.Clamp(loaded.MaxSavedPhotos, 1, 500);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt file
        }

        var defaults = new AppSettings();
        SaveInternal(defaults);
        return defaults;
    }

    public void Save()
    {
        Settings.MaxSavedPhotos = Math.Clamp(Settings.MaxSavedPhotos, 1, 500);
        EnsureSaveFolder();
        SaveInternal(Settings);
        SettingsChanged?.Invoke(Settings);
    }

    private void SaveInternal(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore write errors
        }
    }

    public void EnsureSaveFolder()
    {
        if (string.IsNullOrWhiteSpace(Settings.SaveFolder))
            Settings.SaveFolder = Path.Combine(AppContext.BaseDirectory, "Captures");
        Directory.CreateDirectory(Settings.SaveFolder);
    }
}
