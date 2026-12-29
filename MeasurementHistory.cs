using System.Globalization;
using System.Text;

namespace Sparx.GpuMonitor;

/// <summary>One logged measurement, compact (all retained logs are ~500k rows). NaN = not available.</summary>
public readonly record struct HistoryPoint(
    long UtcTicks, float ClockMhz, float LoadPct, float TemperatureC, float PowerW, bool Anomaly)
{
    public static HistoryPoint From(GpuSample s, bool anomaly) => new(
        s.Timestamp.UtcTicks, ToFloat(s.ClockGpuMhz), ToFloat(s.UtilizationGpuPct),
        ToFloat(s.TemperatureC), ToFloat(s.PowerDrawW), anomaly);

    private static float ToFloat(double? value) => value is double v ? (float)v : float.NaN;
}

/// <summary>Reads every retained measurement from the rotating gpu-telemetry*.csv files. Pure logic.</summary>
public static class MeasurementHistory
{
    /// <summary>All measurements in time order, without duplicates. Unreadable files and lines are skipped.</summary>
    public static List<HistoryPoint> Load(string logDirectory)
    {
        var points = new List<HistoryPoint>();
        string[] files;
        try
        {
            files = Directory.GetFiles(logDirectory, "gpu-telemetry*.csv");
        }
        catch
        {
            return points;
        }

        foreach (string path in files)
        {
            try
            {
                // FileShare.Delete: reading must never block the logger's rotation (rename).
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is string line)
                {
                    if (ParseLine(line) is HistoryPoint p) points.Add(p);
                }
            }
            catch
            {
                // vanished (rotation) or locked: skip it
            }
        }

        points.Sort((a, b) => a.UtcTicks.CompareTo(b.UtcTicks));
        int kept = 0;
        for (int i = 0; i < points.Count; i++)
        {
            if (kept == 0 || points[i].UtcTicks != points[kept - 1].UtcTicks) points[kept++] = points[i];
        }
        points.RemoveRange(kept, points.Count - kept);
        return points;
    }

    /// <summary>Parses one row; null for the header and for malformed or truncated lines.</summary>
    internal static HistoryPoint? ParseLine(ReadOnlySpan<char> line)
    {
        if (line.Length < 25 || line[23] != ',') return null;
        if (ActivityStats.ParseFixedTimestamp(line[..23]) is not DateTimeOffset timestamp) return null;

        // 1 clock, 2 memory clock, 3 load, 4 memory load, 5 temperature, 6 power, ... 11 status
        float clock = float.NaN, load = float.NaN, temperature = float.NaN, power = float.NaN;
        ReadOnlySpan<char> rest = line[24..];
        for (int column = 1; column < 11; column++)
        {
            int comma = rest.IndexOf(',');
            if (comma < 0) return null;
            ReadOnlySpan<char> field = rest[..comma];
            switch (column)
            {
                case 1: clock = ParseNumber(field); break;
                case 3: load = ParseNumber(field); break;
                case 5: temperature = ParseNumber(field); break;
                case 6: power = ParseNumber(field); break;
            }
            rest = rest[(comma + 1)..];
        }
        return new HistoryPoint(timestamp.UtcTicks, clock, load, temperature, power, rest.SequenceEqual("ANOMALY"));
    }

    private static float ParseNumber(ReadOnlySpan<char> field) =>
        float.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : float.NaN;

    /// <summary>Index of the first point at or after <paramref name="utcTicks"/> (Count if none).</summary>
    public static int LowerBound(List<HistoryPoint> points, long utcTicks)
    {
        int low = 0, high = points.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (points[mid].UtcTicks < utcTicks) low = mid + 1;
            else high = mid;
        }
        return low;
    }
}

/// <summary>
/// The visible time range over the recorded range, in UTC ticks. Pure logic.
/// While the right edge is at the newest measurement, the view follows new ones.
/// </summary>
public sealed class TimeViewport
{
    public static readonly long MinSpan = TimeSpan.FromSeconds(10).Ticks;

    private long _dataStart, _dataEnd;

    public long Start { get; private set; }
    public long End { get; private set; }
    public long Span => End - Start;
    public bool Following { get; private set; } = true;

    /// <summary>Longest useful span: everything recorded, at least one minute.</summary>
    public long MaxSpan => Math.Max(_dataEnd - _dataStart, TimeSpan.TicksPerMinute);

    public TimeViewport(TimeSpan initialSpan) => End = initialSpan.Ticks;

    /// <summary>Updates the recorded range; moves the view only while it follows.</summary>
    public void SetData(long start, long end)
    {
        _dataStart = start;
        _dataEnd = end;
        if (Following) Apply(end - Span, Span);
    }

    /// <summary>Zooms by <paramref name="factor"/> (below 1 = in); the time at <paramref name="anchor"/> (0..1) stays put.</summary>
    public void Zoom(double factor, double anchor)
    {
        long span = Clamp((long)(Span * factor));
        Apply(Start + (long)((Span - span) * anchor), span);
    }

    /// <summary>Sets the span: at the newest measurement while following, else around the current centre.</summary>
    public void SetSpan(long span)
    {
        span = Clamp(span);
        Apply(Following ? _dataEnd - span : Start + (Span - span) / 2, span);
    }

    public void Pan(long ticks) => Apply(Start + ticks, Span);

    public void ShowLatest() => Apply(_dataEnd - Span, Span);

    private long Clamp(long span) => Math.Clamp(span, MinSpan, MaxSpan);

    private void Apply(long start, long span)
    {
        start = Math.Max(start, _dataStart);
        start = Math.Min(start, _dataEnd - span); // also when the span is longer than the data
        Start = start;
        End = start + span;
        Following = End >= _dataEnd;
    }
}
