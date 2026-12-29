using System.Text.Json;

namespace Sparx.GpuMonitor;

/// <summary>Persisted user settings (JSON, %APPDATA%\SPARX-GPU-Monitor\settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Anomaly threshold: clock at or below this value is "low".</summary>
    public double ThresholdMhz { get; set; } = 700;

    /// <summary>Anomaly requires GPU utilization at or above this percentage.</summary>
    public double MinUtilizationPct { get; set; } = 80;

    /// <summary>Qualifying samples must span at least this many seconds.</summary>
    public double SustainedSeconds { get; set; } = 10;

    /// <summary>Keep the monitoring panel always on top.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>Start the app with Windows (registry HKCU Run key). Off by default.</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>Restart Windows automatically after a frequency anomaly. Off by default.</summary>
    public bool AutoRestartOnAnomaly { get; set; }

    /// <summary>Countdown between the anomaly and the automatic restart.</summary>
    public double AutoRestartDelayMinutes { get; set; } = 5;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SPARX-GPU-Monitor", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(
                    File.ReadAllText(SettingsPath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch
        {
            // corrupted or unreadable settings: fall back to defaults
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Clamp();
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // settings persistence is best-effort
        }
    }

    public void Clamp()
    {
        ThresholdMhz = Math.Clamp(ThresholdMhz, 100, 3000);
        MinUtilizationPct = Math.Clamp(MinUtilizationPct, 0, 100);
        SustainedSeconds = Math.Clamp(SustainedSeconds, 1, 300);
        AutoRestartDelayMinutes = Math.Clamp(AutoRestartDelayMinutes, 1, 60);
    }
}
