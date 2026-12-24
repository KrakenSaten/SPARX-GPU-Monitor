using System.Globalization;
using System.Text;

namespace Sparx.GpuMonitor;

/// <summary>
/// Local-only logging: rotating CSV telemetry, an anomaly event log and a small
/// app diagnostics log, all under %LOCALAPPDATA%\SPARX-GPU-Monitor\logs.
/// No uploads, no analytics, no network — everything stays on this machine.
/// </summary>
public sealed class TelemetryLogger : IDisposable
{
    public string LogDirectory { get; }

    private const long MaxTelemetryBytes = 5 * 1024 * 1024; // ~27 h at 1 sample/s per file
    private const int MaxTelemetryRotations = 6;            // hard disk cap ~35 MB
    private const long MaxEventBytes = 1024 * 1024;
    private const long MaxAppLogBytes = 512 * 1024;

    private const string TelemetryHeader =
        "timestamp,clock_mhz,clock_mem_mhz,util_gpu_pct,util_mem_pct,temp_c,power_draw_w,power_limit_w,mem_used_mib,mem_total_mib,pstate,status";

    private readonly object _lock = new();
    private StreamWriter? _telemetry;
    private long _telemetryBytes;
    private bool _disposed;

    /// <param name="subdirectory">Log folder name under %LOCALAPPDATA%\SPARX-GPU-Monitor (default "logs").</param>
    public TelemetryLogger(string subdirectory = "logs")
    {
        LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SPARX-GPU-Monitor", subdirectory);
        Directory.CreateDirectory(LogDirectory);
    }

    /// <summary>Appends one telemetry row. Called at ~1 Hz from the monitor loop.</summary>
    public void WriteTelemetry(GpuSample sample, string status)
    {
        lock (_lock)
        {
            if (_disposed) return;
            EnsureTelemetryWriter();
            if (_telemetry is null) return;

            var sb = new StringBuilder(192);
            sb.Append(Fmt(sample.Timestamp)).Append(',');
            AppendNum(sb, sample.ClockGpuMhz).Append(',');
            AppendNum(sb, sample.ClockMemMhz).Append(',');
            AppendNum(sb, sample.UtilizationGpuPct).Append(',');
            AppendNum(sb, sample.UtilizationMemPct).Append(',');
            AppendNum(sb, sample.TemperatureC).Append(',');
            AppendNum(sb, sample.PowerDrawW).Append(',');
            AppendNum(sb, sample.PowerLimitW).Append(',');
            AppendNum(sb, sample.MemoryUsedMib).Append(',');
            AppendNum(sb, sample.MemoryTotalMib).Append(',');
            sb.Append(Escape(sample.PerfState)).Append(',');
            sb.Append(status);

            WriteTelemetryLine(sb.ToString());
        }
    }

    /// <summary>Records one completed anomaly episode (start, end, duration, observations).</summary>
    public void WriteAnomaly(AnomalyEvent anomaly, string note)
    {
        lock (_lock)
        {
            if (_disposed) return;
            string path = Path.Combine(LogDirectory, "anomalies.csv");
            try
            {
                long len = SafeLength(path);
                bool isNew = len == 0 && !File.Exists(path);

                var sb = new StringBuilder(160);
                sb.Append(Fmt(anomaly.Start)).Append(',')
                  .Append(anomaly.End.HasValue ? Fmt(anomaly.End.Value) : string.Empty).Append(',')
                  .Append(anomaly.DurationSeconds?.ToString("0.#", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(anomaly.MinClockMhz?.ToString("0.#", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(anomaly.AvgUtilizationPct?.ToString("0.#", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(Escape(note));
                string line = sb.ToString();

                if (len > 0 && len + line.Length + 2 > MaxEventBytes)
                {
                    // single-generation rotation
                    try
                    {
                        string rotated = Path.Combine(LogDirectory, "anomalies-001.csv");
                        if (File.Exists(rotated)) File.Delete(rotated);
                        if (File.Exists(path)) File.Move(path, rotated, overwrite: true);
                        isNew = true;
                    }
                    catch
                    {
                        // keep appending to the existing file
                    }
                }

                using (var writer = new StreamWriter(path, append: true, Encoding.UTF8))
                {
                    if (isNew) writer.WriteLine("start_local,end_local,duration_s,min_clock_mhz,avg_util_pct,note");
                    writer.WriteLine(line);
                }
            }
            catch
            {
                // best-effort logging
            }
        }
    }

    /// <summary>Diagnostics line (monitor lifecycle, restarts, errors, user actions).</summary>
    public void AppLog(string message)
    {
        lock (_lock)
        {
            if (_disposed) return;
            string path = Path.Combine(LogDirectory, "app.log");
            try
            {
                if (SafeLength(path) > MaxAppLogBytes)
                {
                    string rotated = Path.Combine(LogDirectory, "app-001.log");
                    try
                    {
                        if (File.Exists(rotated)) File.Delete(rotated);
                        if (File.Exists(path)) File.Move(path, rotated, overwrite: true);
                    }
                    catch
                    {
                        // continue without rotation
                    }
                }

                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // best-effort logging
            }
        }
    }

    private void WriteTelemetryLine(string line)
    {
        int lineBytes = Encoding.UTF8.GetByteCount(line) + 2; // CRLF + slack
        if (_telemetryBytes + lineBytes > MaxTelemetryBytes) RotateTelemetry();
        _telemetry!.WriteLine(line);
        _telemetryBytes += lineBytes;
    }

    private void EnsureTelemetryWriter()
    {
        if (_telemetry is not null) return;
        string path = Path.Combine(LogDirectory, "gpu-telemetry.csv");
        try
        {
            bool needsHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
            _telemetry = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = true };
            if (needsHeader) _telemetry.WriteLine(TelemetryHeader);
            _telemetryBytes = SafeLength(path);
        }
        catch
        {
            _telemetry = null;
        }
    }

    private void RotateTelemetry()
    {
        _telemetry?.Flush();
        _telemetry?.Dispose();
        _telemetry = null;
        _telemetryBytes = 0;

        string current = Path.Combine(LogDirectory, "gpu-telemetry.csv");
        string oldest = Path.Combine(LogDirectory, $"gpu-telemetry-{MaxTelemetryRotations:D3}.csv");
        try { if (File.Exists(oldest)) File.Delete(oldest); } catch { }

        for (int i = MaxTelemetryRotations - 1; i >= 1; i--)
        {
            string src = Path.Combine(LogDirectory, $"gpu-telemetry-{i:D3}.csv");
            string dst = Path.Combine(LogDirectory, $"gpu-telemetry-{i + 1:D3}.csv");
            try { if (File.Exists(src)) File.Move(src, dst, overwrite: true); } catch { }
        }

        try
        {
            if (File.Exists(current))
                File.Move(current, Path.Combine(LogDirectory, "gpu-telemetry-001.csv"), overwrite: true);
        }
        catch
        {
            // rotation is best-effort; a fresh file will be created anyway
        }

        EnsureTelemetryWriter();
    }

    private static string Fmt(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static StringBuilder AppendNum(StringBuilder sb, double? value)
    {
        if (value.HasValue) sb.Append(value.Value.ToString("0.###", CultureInfo.InvariantCulture));
        return sb;
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value!.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _telemetry?.Flush();
                _telemetry?.Dispose();
            }
            catch
            {
                // ignore
            }
            _telemetry = null;
        }
    }
}
