namespace Sparx.GpuMonitor;

/// <summary>
/// Recorded facts about one sustained anomaly episode. Deliberately contains
/// observations only — never a root-cause claim about the hardware.
/// </summary>
public sealed record AnomalyEvent
{
    public required DateTimeOffset Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public double? MinClockMhz { get; init; }
    public double? AvgUtilizationPct { get; init; }
    public double ThresholdMhz { get; init; }
    public double MinUtilizationPct { get; init; }
    public double SustainedSeconds { get; init; }

    public double? DurationSeconds => End.HasValue ? (End.Value - Start).TotalSeconds : null;
}

/// <summary>
/// Pure detection logic. An anomaly is a GPU clock at or below the threshold
/// while GPU utilization is at or above the configured minimum, sustained for
/// the configured number of seconds of consecutive samples.
///
/// Design notes:
/// - Idle clocks (low utilization) can never trigger an alert: the utilization
///   gate rejects them regardless of how low the clock is.
/// - Short frequency fluctuations cannot trigger an alert: a single
///   non-qualifying sample breaks the streak, and the streak must span at
///   least SustainedSeconds before anything fires.
/// - Exactly one AnomalyStarted per episode; AnomalyRecovered when the
///   conditions stop holding.
/// </summary>
public sealed class AnomalyDetector
{
    private readonly object _lock = new();
    private readonly List<(DateTimeOffset Ts, double Clock, double Util)> _pending = new();
    private AnomalyEvent? _active;
    private double _episodeUtilSum;
    private int _episodeCount;

    public double ThresholdMhz { get; set; } = 700;
    public double MinUtilizationPct { get; set; } = 80;
    public double SustainedSeconds { get; set; } = 10;

    public bool IsAnomalyActive
    {
        get { lock (_lock) return _active is not null; }
    }

    public AnomalyEvent? CurrentEpisode
    {
        get { lock (_lock) return _active; }
    }

    public event Action<AnomalyEvent>? AnomalyStarted;
    public event Action<AnomalyEvent>? AnomalyRecovered;

    /// <summary>
    /// Feeds one sample. Returns true when the sample qualifies as suspicious
    /// (clock at/below threshold AND utilization at/above minimum).
    /// </summary>
    public bool Feed(GpuSample sample)
    {
        lock (_lock)
        {
            double clock = sample.ClockGpuMhz ?? double.NaN;
            double util = sample.UtilizationGpuPct ?? double.NaN;
            bool qualifies =
                !double.IsNaN(clock) &&
                !double.IsNaN(util) &&
                clock <= ThresholdMhz &&
                util >= MinUtilizationPct;

            if (!qualifies)
            {
                _pending.Clear();
                if (_active is not null)
                {
                    AnomalyEvent recovered = _active with { End = sample.Timestamp };
                    _active = null;
                    AnomalyRecovered?.Invoke(recovered);
                }

                return false;
            }

            _pending.Add((sample.Timestamp, clock, util));

            if (_active is null)
            {
                if (_pending.Count >= 2 &&
                    (_pending[^1].Ts - _pending[0].Ts).TotalSeconds >= SustainedSeconds)
                {
                    _episodeCount = _pending.Count;
                    _episodeUtilSum = _pending.Sum(p => p.Util);
                    _active = new AnomalyEvent
                    {
                        Start = _pending[0].Ts,
                        MinClockMhz = _pending.Min(p => p.Clock),
                        AvgUtilizationPct = _episodeUtilSum / _episodeCount,
                        ThresholdMhz = ThresholdMhz,
                        MinUtilizationPct = MinUtilizationPct,
                        SustainedSeconds = SustainedSeconds,
                    };
                    AnomalyStarted?.Invoke(_active);
                }
            }
            else
            {
                _episodeCount++;
                _episodeUtilSum += util;
                _active = _active with
                {
                    MinClockMhz = Math.Min(_active.MinClockMhz ?? clock, clock),
                    AvgUtilizationPct = _episodeUtilSum / _episodeCount,
                };
            }

            return true;
        }
    }

    /// <summary>Clears all state (used when monitoring is paused).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _pending.Clear();
            _active = null;
            _episodeCount = 0;
            _episodeUtilSum = 0;
        }
    }
}
