using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>
/// Parses a single CSV line produced by
/// nvidia-smi --query-gpu=... --format=csv,noheader,nounits.
/// Pure logic so it can be exercised by the self-test without a GPU.
/// </summary>
public static class NvSmiLineParser
{
    /// <summary>
    /// Field order requested from nvidia-smi. The GPU name may itself contain
    /// commas on other hardware, so the parser anchors on the first field and
    /// the last ten fields and treats everything in between as the name.
    /// </summary>
    public const string QueryFields =
        "timestamp,name,pstate,temperature.gpu,utilization.gpu,utilization.memory,memory.used,memory.total,clocks.gr,clocks.mem,power.draw,power.limit";

    /// <summary>Number of fixed fields that follow the (possibly comma-containing) name.</summary>
    private const int TrailingFieldCount = 10;

    public static GpuSample? Parse(string line, DateTimeOffset fallbackTime)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        string[] parts = line.Split(',');
        if (parts.Length < TrailingFieldCount + 2)
            return null; // malformed line

        string[] trailing = parts[^TrailingFieldCount..];
        string[] nameParts = parts[1..^TrailingFieldCount];
        string name = string.Join(",", nameParts).Trim();

        return new GpuSample
        {
            Timestamp = ParseTimestamp(parts[0].Trim()) ?? fallbackTime,
            GpuName = name.Length == 0 ? null : name,
            PerfState = NullIfNa(trailing[0]),
            TemperatureC = ParseNumber(trailing[1]),
            UtilizationGpuPct = ParseNumber(trailing[2]),
            UtilizationMemPct = ParseNumber(trailing[3]),
            MemoryUsedMib = ParseNumber(trailing[4]),
            MemoryTotalMib = ParseNumber(trailing[5]),
            ClockGpuMhz = ParseNumber(trailing[6]),
            ClockMemMhz = ParseNumber(trailing[7]),
            PowerDrawW = ParseNumber(trailing[8]),
            PowerLimitW = ParseNumber(trailing[9]),
        };
    }

    public static string? NullIfNa(string value)
    {
        string t = value.Trim();
        if (t.Length == 0 ||
            t.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("[", StringComparison.Ordinal))
        {
            return null;
        }

        return t;
    }

    public static double? ParseNumber(string value)
    {
        string t = value.Trim();
        if (t.Length == 0 ||
            t.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("[", StringComparison.Ordinal))
        {
            return null;
        }

        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
    }

    private static DateTimeOffset? ParseTimestamp(string value)
    {
        if (value.Length == 0)
            return null;

        string[] formats =
        {
            "yyyy/MM/dd HH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy/MM/dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss",
        };

        if (DateTimeOffset.TryParseExact(value, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out DateTimeOffset exact))
        {
            return exact;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out DateTimeOffset loose))
        {
            return loose;
        }

        return null;
    }
}
