using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>One CPU / physical memory reading. Null members were unavailable.</summary>
public sealed record SystemSample(
    DateTimeOffset Timestamp,
    double? CpuPct,
    double? CpuGhz,
    double? CpuTempC,
    double MemoryUsedGiB,
    double MemoryTotalGiB)
{
    public double? MemoryPct => MemoryTotalGiB > 0 ? MemoryUsedGiB / MemoryTotalGiB * 100.0 : null;
}

/// <summary>
/// CPU load and clock from the Windows performance counters (PDH), physical
/// memory from GlobalMemoryStatusEx. CPU temperature is the ACPI thermal zone
/// THRM; other machines may not have it, then it is null. Uses "% Processor Utility", the counter
/// Task Manager shows, and language-neutral counter names, so it also works on
/// a non-English Windows. Read-only, no child processes, no admin rights.
/// </summary>
public sealed class SystemMetrics : IDisposable
{
    private const uint FormatDoubleNoCap = 0x00000200 | 0x00008000; // PDH_FMT_DOUBLE | PDH_FMT_NOCAP100

    private IntPtr _query;
    private readonly IntPtr _utility;
    private readonly IntPtr _frequency;
    private readonly IntPtr _temperature;

    public SystemMetrics()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        _utility = AddCounter(@"\Processor Information(_Total)\% Processor Utility");
        _frequency = AddCounter(@"\Processor Information(_Total)\Actual Frequency");
        _temperature = AddCounter(@"\Thermal Zone Information(\_TZ.THRM)\High Precision Temperature");
        PdhCollectQueryData(_query); // baseline: utility is a rate and needs two collections
    }

    public SystemSample Read()
    {
        double? cpu = null, mhz = null, temp = null;
        if (_query != IntPtr.Zero && PdhCollectQueryData(_query) == 0)
        {
            cpu = ReadCounter(_utility);
            mhz = ReadCounter(_frequency);
            temp = ReadCounter(_temperature);
        }

        var (used, total) = MemoryInfo.GetPhysical();
        return new SystemSample(
            DateTimeOffset.Now,
            cpu is double c ? Math.Clamp(c, 0, 100) : null, // utility exceeds 100 while boosting
            mhz is double m && m > 0 ? m / 1000.0 : null,
            ToCelsius(temp),
            used,
            total);
    }

    /// <summary>Tenths of a kelvin to °C; null for missing or implausible readings.</summary>
    public static double? ToCelsius(double? tenthsKelvin) =>
        tenthsKelvin / 10.0 - 273.15 is double c and > 0 and < 150 ? c : null;

    /// <summary>Time since Windows started, e.g. "3d 4h 12m", "4h 12m" or "12m".</summary>
    public static string FormatUptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h {t.Minutes}m"
        : t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes}m"
        : $"{t.Minutes}m";

    private IntPtr AddCounter(string path) =>
        PdhAddEnglishCounter(_query, path, IntPtr.Zero, out IntPtr counter) == 0 ? counter : IntPtr.Zero;

    private static double? ReadCounter(IntPtr counter) =>
        counter != IntPtr.Zero
        && PdhGetFormattedCounterValue(counter, FormatDoubleNoCap, IntPtr.Zero, out CounterValue v) == 0
        && v.Status <= 1 // PDH_CSTATUS_VALID_DATA / PDH_CSTATUS_NEW_DATA
            ? v.Value
            : null;

    public void Dispose()
    {
        if (_query == IntPtr.Zero) return;
        PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Value; // 8-byte aligned, as in PDH_FMT_COUNTERVALUE
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")]
    private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
