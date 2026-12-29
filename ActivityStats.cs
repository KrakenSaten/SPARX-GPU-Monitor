using System.Text;

namespace Sparx.GpuMonitor;

/// <summary>One 15-minute bucket of the 24 h activity timeline.</summary>
public readonly record struct ActivitySegment(double CoveredSeconds, double Above1000Seconds, double HighLoadSeconds);

/// <summary>
/// Immutable result of the rolling 24 h activity computation. All durations are
/// accumulated seconds; percentages of the window are derived by the UI.
/// </summary>
public sealed record ActivitySummary
{
    public required double CoveredSeconds { get; init; }
    public required double Above1000Seconds { get; init; }
    public required double Above2000Seconds { get; init; }
    public required double HighLoadSeconds { get; init; }
    public required IReadOnlyList<ActivitySegment> Segments { get; init; }

    /// <summary>A summary with no data: every timeline segment lacks coverage.</summary>
    public static ActivitySummary Empty { get; } = CreateEmpty();

    private static ActivitySummary CreateEmpty()
    {
        var segments = new ActivitySegment[ActivityStats.SegmentCount];
        return new ActivitySummary
        {
            CoveredSeconds = 0,
            Above1000Seconds = 0,
            Above2000Seconds = 0,
            HighLoadSeconds = 0,
            Segments = segments,
        };
    }
}

/// <summary>
/// Rolling 24 h GPU activity statistics computed from the telemetry that
/// <see cref="TelemetryLogger"/> already writes (~1 Hz). No additional GPU
/// polling, no additional nvidia-smi processes, no additional storage: the
/// rotating gpu-telemetry*.csv files are the single source of truth, so the
/// statistics survive restarts and stay bounded by the existing log rotation.
///
/// Time accounting (elapsed-time, not sample counting):
/// - The interval between two consecutive samples is attributed to the state
///   of the EARLIER sample (step-hold): a sample describes the GPU until the
///   next sample arrives.
/// - Intervals longer than <see cref="MaxGapSeconds"/> are NOT attributed:
///   application downtime, Windows sleep and telemetry outages (nvidia-smi
///   stalls/restarts) become missing coverage, never idle GPU time.
/// - The trailing interval [last sample, now] is attributed only while the
///   last sample is fresh (within MaxGapSeconds of now).
/// - GpuSample fields that are null ([N/A] on some drivers) contribute
///   coverage time but never count towards the clock/load thresholds.
///
/// All logic is pure and exercised by the self-test without a GPU.
/// </summary>
public static class ActivityStats
{
    public const double WindowSeconds = 24 * 3600;
    public const double ClockThresholdMhz = 1000;
    public const double ClockHighThresholdMhz = 2000;
    public const double HighLoadUtilizationPct = 80;
    public const int SegmentCount = 96; // 96 x 15 min = 24 h

    /// <summary>
    /// Normal nvidia-smi cadence is ~1.00-1.02 s. Consecutive samples further
    /// apart than this indicate a real outage (stall restart, sleep, downtime),
    /// not GPU state; the interval is treated as missing coverage.
    /// </summary>
    internal const double MaxGapSeconds = 3.0;

    /// <summary>Loads samples from gpu-telemetry*.csv and computes the summary.</summary>
    public static ActivitySummary ComputeRecent(string logDirectory, DateTimeOffset windowEnd)
    {
        DateTimeOffset windowStart = windowEnd.AddSeconds(-WindowSeconds);
        List<GpuSample> samples = LoadWindowSamples(logDirectory, windowStart, windowEnd);
        return Compute(samples, windowEnd);
    }

    /// <summary>
    /// Reads every gpu-telemetry*.csv in <paramref name="logDirectory"/> (the
    /// file being written plus rotated generations) and returns the samples
    /// whose timestamp falls inside [windowStart, windowEnd]. Tolerates the
    /// UTF-8 BOM, header lines, truncated/partial lines and unreadable files;
    /// the file currently being appended to is opened with FileShare.ReadWrite.
    /// </summary>
    public static List<GpuSample> LoadWindowSamples(string logDirectory, DateTimeOffset windowStart, DateTimeOffset windowEnd)
    {
        var result = new List<GpuSample>();

        string[] files;
        try
        {
            files = Directory.GetFiles(logDirectory, "gpu-telemetry*.csv");
        }
        catch
        {
            return result; // directory gone/unreadable: no data
        }

        // A small tolerance keeps samples whose driver-clock timestamp is
        // slightly ahead of the system clock inside the window; attribution
        // later clamps everything to windowEnd.
        DateTimeOffset upperBound = windowEnd.AddSeconds(60);

        foreach (string path in files)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

                string? line;
                bool firstLine = true;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (firstLine)
                    {
                        firstLine = false;
                        if (line.StartsWith("timestamp", StringComparison.Ordinal)) continue; // header
                    }

                    GpuSample? sample = ParseTelemetryLine(line);
                    if (sample is null) continue;

                    if (sample.Timestamp < windowStart || sample.Timestamp > upperBound) continue;
                    result.Add(sample);
                }
            }
            catch
            {
                // file vanished (rotation) or is locked by someone else: skip it
            }
        }

        return result;
    }

    /// <summary>
    /// Computes the activity summary for the window [windowEnd - 24 h, windowEnd].
    /// Input order does not matter (samples are sorted); samples outside the
    /// window are ignored.
    /// </summary>
    public static ActivitySummary Compute(IReadOnlyList<GpuSample> samples, DateTimeOffset windowEnd)
    {
        DateTimeOffset windowStart = windowEnd.AddSeconds(-WindowSeconds);

        // Keep in-window samples, ascending.
        var window = new List<GpuSample>(samples.Count);
        foreach (GpuSample sample in samples)
        {
            if (sample.Timestamp >= windowStart && sample.Timestamp <= windowEnd.AddSeconds(60))
                window.Add(sample);
        }
        if (window.Count == 0) return ActivitySummary.Empty;

        window.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));

        double covered = 0, above1000 = 0, above2000 = 0, highLoad = 0;
        var segCovered = new double[SegmentCount];
        var segAbove1000 = new double[SegmentCount];
        var segHighLoad = new double[SegmentCount];
        double segmentLength = WindowSeconds / SegmentCount; // 900 s

        // Attributes one elapsed interval [t0, t1] to the state of the earlier
        // sample, split across timeline segments at segment boundaries.
        void Attribute(DateTimeOffset t0, DateTimeOffset t1, GpuSample sample)
        {
            if (t0 < windowStart) t0 = windowStart;
            if (t1 > windowEnd) t1 = windowEnd;
            double duration = (t1 - t0).TotalSeconds;
            if (duration <= 0) return;

            bool over1000 = sample.ClockGpuMhz is double c1 && c1 > ClockThresholdMhz;
            bool over2000 = sample.ClockGpuMhz is double c2 && c2 > ClockHighThresholdMhz;
            bool highLoadSample = sample.UtilizationGpuPct is double u && u >= HighLoadUtilizationPct;

            covered += duration;
            if (over1000) above1000 += duration;
            if (over2000) above2000 += duration;
            if (highLoadSample) highLoad += duration;

            int index = (int)Math.Floor((t0 - windowStart).TotalSeconds / segmentLength);
            if (index < 0) index = 0;
            while (index < SegmentCount)
            {
                DateTimeOffset segmentStart = windowStart.AddSeconds(index * segmentLength);
                DateTimeOffset segmentEnd = segmentStart.AddSeconds(segmentLength);
                DateTimeOffset overlapStart = t0 > segmentStart ? t0 : segmentStart;
                DateTimeOffset overlapEnd = t1 < segmentEnd ? t1 : segmentEnd;
                double overlap = (overlapEnd - overlapStart).TotalSeconds;
                if (overlap > 0)
                {
                    segCovered[index] += overlap;
                    if (over1000) segAbove1000[index] += overlap;
                    if (highLoadSample) segHighLoad[index] += overlap;
                }
                if (segmentEnd >= t1) break; // interval fully within processed segments
                index++;
            }
        }

        for (int i = 1; i < window.Count; i++)
        {
            double gap = (window[i].Timestamp - window[i - 1].Timestamp).TotalSeconds;
            if (gap <= MaxGapSeconds)
                Attribute(window[i - 1].Timestamp, window[i].Timestamp, window[i - 1]);
            // gap > MaxGapSeconds: missing coverage (sleep, downtime, outage)
        }

        // Trailing interval: attribute [last sample, now] only while fresh.
        if (window.Count > 0)
        {
            double age = (windowEnd - window[^1].Timestamp).TotalSeconds;
            if (age >= 0 && age <= MaxGapSeconds)
                Attribute(window[^1].Timestamp, windowEnd, window[^1]);
        }

        var segments = new ActivitySegment[SegmentCount];
        for (int i = 0; i < SegmentCount; i++)
            segments[i] = new ActivitySegment(segCovered[i], segAbove1000[i], segHighLoad[i]);

        return new ActivitySummary
        {
            CoveredSeconds = covered,
            Above1000Seconds = above1000,
            Above2000Seconds = above2000,
            HighLoadSeconds = highLoad,
            Segments = segments,
        };
    }

    /// <summary>
    /// Parses one gpu-telemetry.csv row (fixed 12-column writer format).
    /// Returns null for malformed/truncated lines. Allocation-light: the
    /// timestamp is parsed from fixed positions, numeric fields from spans.
    /// </summary>
    private static GpuSample? ParseTelemetryLine(ReadOnlySpan<char> line)
    {
        // Layout: [0..23) timestamp "yyyy-MM-dd HH:mm:ss.fff" (23 chars), then
        // columns 1=clock_mhz, 2=clock_mem_mhz, 3=util_gpu_pct, ... (12 total).
        if (line.Length < 25) return null;
        if (line[23] != ',') return null;
        DateTimeOffset? timestamp = ParseFixedTimestamp(line[..23]);
        if (timestamp is null) return null;

        int column1Start = 24;
        int column1End = line[column1Start..].IndexOf(',');
        if (column1End < 0) return null; // truncated line
        column1End += column1Start;

        int column2Start = column1End + 1;
        int column2End = line[column2Start..].IndexOf(',');
        if (column2End < 0) return null; // truncated line
        column2End += column2Start;

        int column3Start = column2End + 1;
        int column3End = line[column3Start..].IndexOf(',');
        int column3AbsEnd = column3End < 0 ? line.Length : column3Start + column3End;

        return new GpuSample
        {
            Timestamp = timestamp.Value,
            ClockGpuMhz = ParseNumberSpan(line[column1Start..column1End]),
            UtilizationGpuPct = ParseNumberSpan(line[column3Start..column3AbsEnd]),
        };
    }

    private static double? ParseNumberSpan(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return null;
        return double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// Parses the writer's fixed timestamp format "yyyy-MM-dd HH:mm:ss.fff"
    /// (23 chars, local wall time, no offset in the file) much faster than a
    /// generic DateTimeOffset.TryParse on ~240k rows per refresh.
    /// </summary>
    internal static DateTimeOffset? ParseFixedTimestamp(ReadOnlySpan<char> value)
    {
        if (value.Length != 23 ||
            value[4] != '-' || value[7] != '-' || value[10] != ' ' ||
            value[13] != ':' || value[16] != ':' || value[19] != '.')
            return null;

        if (!TryFixedDigits(value, 0, 4, out int year) ||
            !TryFixedDigits(value, 5, 2, out int month) ||
            !TryFixedDigits(value, 8, 2, out int day) ||
            !TryFixedDigits(value, 11, 2, out int hour) ||
            !TryFixedDigits(value, 14, 2, out int minute) ||
            !TryFixedDigits(value, 17, 2, out int second) ||
            !TryFixedDigits(value, 20, 3, out int milliseconds))
            return null;

        if (month is < 1 or > 12 || day is < 1 or > 31 ||
            hour > 23 || minute > 59 || second > 59)
            return null;

        try
        {
            var wallTime = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
            return new DateTimeOffset(wallTime, TimeZoneInfo.Local.GetUtcOffset(wallTime));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // e.g. February 30
        }
    }

    private static bool TryFixedDigits(ReadOnlySpan<char> value, int start, int length, out int result)
    {
        result = 0;
        if (start + length > value.Length) return false;
        for (int i = 0; i < length; i++)
        {
            char c = value[start + i];
            if (c < '0' || c > '9') return false;
            result = result * 10 + (c - '0');
        }
        return true;
    }
}
