using System.Text.Json;

namespace Sparx.GpuMonitor;

/// <summary>
/// What the monitor sees right now, for other programs on this computer.
/// Null members were unavailable. Times are local with offset.
/// </summary>
/// <param name="State">"ok", "warning" (power reading lost), "anomaly", "paused" or "nodata".</param>
/// <param name="RestartAt">When a pending automatic restart is due, else null.</param>
/// <param name="RestartHeld">The countdown has ended, but the restart waits for the anomaly to return.</param>
/// <param name="Restarts">The last automatic restarts, newest first.</param>
public sealed record StatusSnapshot(
    DateTimeOffset Written,
    string State,
    string? GpuName,
    double? ClockMhz,
    double? LoadPct,
    double? TemperatureC,
    double? PowerW,
    double? MemoryUsedMib,
    double? MemoryTotalMib,
    double? CpuPct,
    double? CpuTemperatureC,
    double? RamUsedGib,
    double? RamTotalGib,
    DateTimeOffset? RestartAt,
    bool RestartHeld,
    IReadOnlyList<DateTimeOffset> Restarts)
{
    /// <summary>A sample older than this says nothing about now.</summary>
    public static readonly TimeSpan MaxSampleAge = TimeSpan.FromSeconds(10);

    public static StatusSnapshot From(
        DateTimeOffset now, GpuSample? sample, SystemSample? system, bool paused, bool anomaly, bool warning,
        DateTimeOffset? restartAt, bool restartHeld, IReadOnlyList<DateTimeOffset> restarts)
    {
        if (paused || (sample is not null && now - sample.Timestamp > MaxSampleAge)) sample = null;
        string state = paused ? "paused" : sample is null ? "nodata" : anomaly ? "anomaly" : warning ? "warning" : "ok";
        return new StatusSnapshot(
            now, state, sample?.GpuName, sample?.ClockGpuMhz, sample?.UtilizationGpuPct, sample?.TemperatureC,
            sample?.PowerDrawW, sample?.MemoryUsedMib, sample?.MemoryTotalMib,
            system?.CpuPct, system?.CpuTempC, system?.MemoryUsedGiB, system?.MemoryTotalGiB,
            restartAt, restartHeld, restarts);
    }
}

/// <summary>
/// Keeps status.json in the log folder up to date (about once per second), so another local
/// program can show the monitor's readings. The monitor itself still opens no network port.
/// </summary>
public static class StatusFile
{
    public const string Name = "status.json";

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string Serialize(StatusSnapshot status) => JsonSerializer.Serialize(status, Options);

    /// <summary>Replaces the file whole, so a reader never sees half of it. Best effort: the next second tries again.</summary>
    public static void Write(string directory, StatusSnapshot status)
    {
        try
        {
            string path = Path.Combine(directory, Name);
            File.WriteAllText(path + ".tmp", Serialize(status));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a reader holds the file for a moment, or the disk is full
        }
    }
}
