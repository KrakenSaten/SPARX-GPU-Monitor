namespace Sparx.GpuMonitor;

/// <summary>Recorded facts about one "power telemetry lost under load" episode.</summary>
public sealed record PowerTelemetryEvent
{
    public required DateTimeOffset Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public double? ClockMhzAtStart { get; init; }
    public double? TemperatureCAtStart { get; init; }

    public double? DurationSeconds => End.HasValue ? (End.Value - Start).TotalSeconds : null;
}

/// <summary>
/// Early-warning logic for the precursor observed before frequency-limit
/// episodes: the reported GPU power draw collapses to ~0 W while the GPU is
/// still fully loaded at a normal clock, and stays there.
///
/// A sample is "blind" when utilization is at/above <see cref="MinUtilizationPct"/>,
/// the clock is at/above <see cref="MinClockMhz"/> and the reported power draw is
/// below <see cref="DeadPowerW"/>. The warning fires once blind samples have run
/// consecutively for <see cref="SustainedSeconds"/>.
///
/// Design notes:
/// - Idle samples never count either way: an idle GPU legitimately draws ~1 W,
///   so low power alone is not evidence. Idle samples neither build nor break
///   the streak and never clear an active warning.
/// - The low-clock state itself is not this detector's business (the
///   AnomalyDetector owns it): a loaded sample below MinClockMhz is ignored.
/// - A missing power reading ([N/A]) never triggers.
/// - The warning latches. It clears only when <see cref="AliveSamplesToClear"/>
///   consecutive loaded samples show the power reading alive again (at/above
///   <see cref="AlivePowerW"/>), or on Reset(). A single stray live reading
///   does not clear it.
/// - Observations only: this reports what the telemetry shows, not a cause.
/// </summary>
public sealed class PowerTelemetryWatch
{
    private readonly object _lock = new();
    private DateTimeOffset? _streakStart;
    private double? _streakClock;
    private double? _streakTemp;
    private PowerTelemetryEvent? _active;
    private int _aliveRun;

    public double MinUtilizationPct { get; set; } = 90;
    public double MinClockMhz { get; set; } = 1500;
    public double DeadPowerW { get; set; } = 1.5;
    public double AlivePowerW { get; set; } = 5;
    public double SustainedSeconds { get; set; } = 10;

    /// <summary>Consecutive loaded samples with a living power reading needed to clear.</summary>
    public int AliveSamplesToClear { get; set; } = 3;

    public bool IsWarningActive
    {
        get { lock (_lock) return _active is not null; }
    }

    public PowerTelemetryEvent? CurrentEpisode
    {
        get { lock (_lock) return _active; }
    }

    public event Action<PowerTelemetryEvent>? WarningStarted;
    public event Action<PowerTelemetryEvent>? WarningCleared;

    /// <summary>Feeds one sample. Returns true while the warning is active.</summary>
    public bool Feed(GpuSample sample)
    {
        lock (_lock)
        {
            if (sample.UtilizationGpuPct is not double util ||
                sample.ClockGpuMhz is not double clock ||
                sample.PowerDrawW is not double power)
            {
                _streakStart = null; // incomplete telemetry: no evidence either way
                return _active is not null;
            }

            bool loaded = util >= MinUtilizationPct && clock >= MinClockMhz;
            if (!loaded)
                return _active is not null; // idle or low-clock: neutral

            if (power >= AlivePowerW)
            {
                _streakStart = null;
                _aliveRun++;
                if (_active is not null && _aliveRun < AliveSamplesToClear)
                    return true; // one stray live reading is not a recovery
                if (_active is not null)
                {
                    PowerTelemetryEvent cleared = _active with { End = sample.Timestamp };
                    _active = null;
                    WarningCleared?.Invoke(cleared);
                }

                return false;
            }

            _aliveRun = 0;

            if (power >= DeadPowerW)
            {
                _streakStart = null; // between the two thresholds: break the streak, keep any warning
                return _active is not null;
            }

            // loaded and blind
            if (_active is not null) return true;

            if (_streakStart is null)
            {
                _streakStart = sample.Timestamp;
                _streakClock = clock;
                _streakTemp = sample.TemperatureC;
            }
            else if ((sample.Timestamp - _streakStart.Value).TotalSeconds >= SustainedSeconds)
            {
                _active = new PowerTelemetryEvent
                {
                    Start = _streakStart.Value,
                    ClockMhzAtStart = _streakClock,
                    TemperatureCAtStart = _streakTemp,
                };
                _streakStart = null;
                WarningStarted?.Invoke(_active);
                return true;
            }

            return false;
        }
    }

    /// <summary>Clears all state (used when monitoring is paused).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _streakStart = null;
            _active = null;
            _aliveRun = 0;
        }
    }
}
