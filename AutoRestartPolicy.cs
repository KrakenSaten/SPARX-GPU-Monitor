namespace Sparx.GpuMonitor;

public enum AutoRestartDecision
{
    /// <summary>Feature turned off in Settings.</summary>
    Disabled,
    /// <summary>A countdown was started by this anomaly.</summary>
    CountdownStarted,
    /// <summary>A countdown is already running; nothing changed.</summary>
    AlreadyCountingDown,
    /// <summary>An automatic restart happened too recently (restart-loop guard).</summary>
    SuppressedRecentRestart,
}

/// <summary>What a sample means for a running countdown.</summary>
public enum AutoRestartSampleResult
{
    /// <summary>Nothing changed.</summary>
    None,
    /// <summary>The GPU ran normally under load for <see cref="AutoRestartPolicy.RecoveryWindow"/>: countdown cancelled.</summary>
    RecoveredCancelled,
}

/// <summary>
/// Pure decision logic for "restart Windows after a frequency anomaly".
/// No timers, no I/O: the controller feeds it the current time and samples.
///
/// - An anomaly start begins ONE countdown of <see cref="Delay"/>. Later anomalies
///   while it runs do not extend or restart it.
/// - Recovery check (v0.4.1): while the countdown runs, a loaded sample (utilization
///   at/above the minimum) with the clock ABOVE the threshold counts as healthy. When
///   healthy loaded samples span <see cref="RecoveryWindow"/> without a loaded low-clock
///   sample in between, the GPU is back to normal and the countdown is cancelled.
///   Idle samples are neutral: at idle a low clock is normal and proves nothing.
/// - At the deadline the restart happens only if the anomaly is still active. If it is
///   not (and recovery is not yet proven, e.g. the GPU went idle), the restart is held:
///   it happens as soon as the anomaly is active again, or is cancelled once recovery
///   is proven under load.
/// - Restart-loop guard: no new countdown within <see cref="MinInterval"/> of the
///   previous automatic restart (persisted by the controller across reboots).
/// </summary>
public sealed class AutoRestartPolicy
{
    public bool Enabled { get; set; }
    public TimeSpan Delay { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromMinutes(60);
    public TimeSpan RecoveryWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Same meaning as the anomaly detector's settings.</summary>
    public double ThresholdMhz { get; set; } = 700;
    public double MinUtilizationPct { get; set; } = 80;

    /// <summary>When the last automatic restart was issued (null = never / unknown).</summary>
    public DateTimeOffset? LastAutoRestart { get; set; }

    /// <summary>When the restart is due; null when no countdown is running.</summary>
    public DateTimeOffset? Deadline { get; private set; }

    public bool IsCountingDown => Deadline is not null;

    private DateTimeOffset? _healthyStart;
    private DateTimeOffset? _healthyLast;

    /// <summary>Healthy loaded time observed in the current streak (for display/logging).</summary>
    public TimeSpan HealthyLoadedSpan =>
        _healthyStart is DateTimeOffset s && _healthyLast is DateTimeOffset l ? l - s : TimeSpan.Zero;

    public AutoRestartDecision OnAnomalyStarted(DateTimeOffset now)
    {
        if (!Enabled) return AutoRestartDecision.Disabled;
        if (Deadline is not null) return AutoRestartDecision.AlreadyCountingDown;
        if (LastAutoRestart is DateTimeOffset last && now - last < MinInterval && now >= last)
            return AutoRestartDecision.SuppressedRecentRestart;

        Deadline = now + Delay;
        ResetHealthy();
        return AutoRestartDecision.CountdownStarted;
    }

    /// <summary>Feeds one telemetry sample while a countdown may be running.</summary>
    public AutoRestartSampleResult OnSample(DateTimeOffset ts, double? clockMhz, double? utilizationPct)
    {
        if (Deadline is null || clockMhz is not double clock || utilizationPct is not double util)
            return AutoRestartSampleResult.None;          // missing fields: neutral
        if (util < MinUtilizationPct)
            return AutoRestartSampleResult.None;          // idle: neutral

        if (clock <= ThresholdMhz)
        {
            ResetHealthy();                               // loaded and low: not recovered
            return AutoRestartSampleResult.None;
        }

        _healthyStart ??= ts;
        _healthyLast = ts;
        if (_healthyLast.Value - _healthyStart.Value >= RecoveryWindow)
        {
            Deadline = null;
            ResetHealthy();
            return AutoRestartSampleResult.RecoveredCancelled;
        }

        return AutoRestartSampleResult.None;
    }

    public TimeSpan? Remaining(DateTimeOffset now) =>
        Deadline is DateTimeOffset d ? (d > now ? d - now : TimeSpan.Zero) : null;

    /// <summary>The countdown has run out (the restart may still be held, see <see cref="ShouldRestartNow"/>).</summary>
    public bool IsDue(DateTimeOffset now) => Deadline is DateTimeOffset d && now >= d;

    /// <summary>Due AND the GPU is still in the anomaly state: restart now.</summary>
    public bool ShouldRestartNow(DateTimeOffset now, bool anomalyActive) => IsDue(now) && anomalyActive;

    /// <summary>Due but the anomaly is not active: waiting for load to confirm either way.</summary>
    public bool IsHeld(DateTimeOffset now, bool anomalyActive) => IsDue(now) && !anomalyActive;

    /// <summary>Stops a running countdown. Returns true if one was running.</summary>
    public bool Cancel()
    {
        bool was = Deadline is not null;
        Deadline = null;
        ResetHealthy();
        return was;
    }

    /// <summary>Called right before the restart is issued.</summary>
    public void MarkRestarting(DateTimeOffset now)
    {
        LastAutoRestart = now;
        Deadline = null;
        ResetHealthy();
    }

    private void ResetHealthy()
    {
        _healthyStart = null;
        _healthyLast = null;
    }
}
