using System.Runtime.InteropServices;
using System.Text;

namespace Sparx.GpuMonitor;

/// <summary>
/// Headless verification of the anomaly detector and the nvidia-smi line
/// parser using simulated telemetry. It never touches the GPU, never
/// reproduces a real fault and performs no stress tests — it only exercises
/// the detection logic against synthetic samples.
///
/// Run:  SPARX-GPU-Monitor.exe --selftest
/// </summary>
public static class SelfTest
{
    private static int _failures;
    private static readonly StringBuilder Report = new();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    private sealed class Counters
    {
        public int Started;
        public int Recovered;
        public AnomalyEvent? FirstStart;
        public AnomalyEvent? FirstRecovery;
    }

    public static int Run()
    {
        bool allocated = !AttachConsole(-1);
        if (allocated) AllocConsole();

        DateTimeOffset t0 = new(2026, 12, 13, 10, 0, 0, TimeSpan.FromHours(1));

        // --- parser -----------------------------------------------------------

        Check("parser: real-world line with [N/A] fields", () =>
        {
            string line = "2026-12-13 10:56:51.234, NVIDIA RTX Spark N1X (6144-core Blackwell RTX GPU), " +
                          "P8, 60.39, 9, 5, 33512, 98304, 266, [N/A], 1.91, [N/A]";
            GpuSample? s = NvSmiLineParser.Parse(line, t0);
            Assert(s is not null, "sample parsed");
            Assert(s!.ClockGpuMhz == 266, $"clock 266 (got {s.ClockGpuMhz})");
            Assert(s.ClockMemMhz is null, "unsupported mem clock -> null");
            Assert(s.PowerLimitW is null, "unsupported power limit -> null");
            Assert(s.PerfState == "P8", "pstate P8");
            Assert(s.UtilizationGpuPct == 9, "utilization 9");
            Assert(s.TemperatureC == 60.39, "temperature 60.39");
            Assert(s.GpuName == "NVIDIA RTX Spark N1X (6144-core Blackwell RTX GPU)", "name preserved");
        });

        Check("parser: malformed lines rejected", () =>
        {
            Assert(NvSmiLineParser.Parse("too,few", t0) is null, "short line -> null");
            Assert(NvSmiLineParser.Parse(string.Empty, t0) is null, "empty -> null");
        });

        // --- status file --------------------------------------------------------

        Check("status file: state, readings and a pending restart", () =>
        {
            GpuSample s = Sample(t0, 663, 95);
            var system = new SystemSample(t0, 12, 3.1, 60, 40, 128);
            StatusSnapshot Of(bool paused = false, bool anomaly = false, bool warning = false, int age = 1) =>
                StatusSnapshot.From(t0.AddSeconds(age), s, system, paused, anomaly, warning, t0.AddMinutes(5), false, new[] { t0.AddDays(-1) });
            Assert(Of().State == "ok", "ok");
            Assert(Of(warning: true).State == "warning", "warning");
            Assert(Of(anomaly: true, warning: true).State == "anomaly", "an anomaly outranks the warning");
            Assert(Of(paused: true, anomaly: true) is { State: "paused", ClockMhz: null, CpuPct: 12 }, "paused hides old GPU readings");
            Assert(Of(age: 30) is { State: "nodata", LoadPct: null }, "an old sample is not shown as current");
            string json = StatusFile.Serialize(Of(anomaly: true));
            Assert(json.Contains("\"clockMhz\":663") && json.Contains("\"restartAt\":\"2026-12-13T10:05:00+01:00\""), $"json: {json}");
        });

        // --- detector scenarios -------------------------------------------------

        Check("idle clocks never trigger", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 40; i++)
                det.Feed(Sample(t0.AddSeconds(i), 266 + i % 40, 5 + i % 8));
            Assert(counters.Started == 0 && counters.Recovered == 0, "no events for idle GPU");
            Assert(!det.IsAnomalyActive, "detector not active");
        });

        Check("normal sustained load does not trigger", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 40; i++)
                det.Feed(Sample(t0.AddSeconds(i), 1750 + i % 150, 90 + i % 10));
            Assert(counters.Started == 0, "no events under normal load");
        });

        Check("short fluctuation (< sustained window) does not trigger", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 10; i++)
                det.Feed(Sample(t0.AddSeconds(i), 1800, 95));
            for (int i = 0; i < 10; i++) // 9 s span < 10 s sustained
                det.Feed(Sample(t0.AddSeconds(10 + i), 650, 92));
            for (int i = 0; i < 5; i++)
                det.Feed(Sample(t0.AddSeconds(20 + i), 1750, 90));
            Assert(counters.Started == 0, "short dip ignored");
            Assert(counters.Recovered == 0, "no spurious recovery");
        });

        Check("low clock with idle utilization does not trigger", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 30; i++)
                det.Feed(Sample(t0.AddSeconds(i), 400, 25));
            Assert(counters.Started == 0, "idle GPU at low clock ignored");
        });

        Check("sustained anomaly triggers exactly once and recovers", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);

            for (int i = 0; i < 5; i++)
                det.Feed(Sample(t0.AddSeconds(i), 1800, 95));
            for (int i = 0; i < 15; i++) // t = 5..19 s at 663 MHz / 92 %
                det.Feed(Sample(t0.AddSeconds(5 + i), 663, 92));

            Assert(counters.Started == 1, $"exactly one start (got {counters.Started})");
            Assert(counters.FirstStart?.Start == t0.AddSeconds(5), "start = first qualifying sample");
            Assert(counters.Recovered == 0, "not recovered while conditions hold");

            for (int i = 0; i < 3; i++)
                det.Feed(Sample(t0.AddSeconds(20 + i), 1500, 88));

            Assert(counters.Recovered == 1, $"exactly one recovery (got {counters.Recovered})");
            Assert(counters.FirstRecovery?.End == t0.AddSeconds(20), "recovery at first normal sample");
            Assert(Math.Abs((counters.FirstRecovery?.DurationSeconds ?? -1) - 15.0) < 0.001,
                $"duration 15 s (got {counters.FirstRecovery?.DurationSeconds})");
            Assert(!det.IsAnomalyActive, "inactive after recovery");

            // a new streak must be able to fire a second episode
            for (int i = 0; i < 12; i++)
                det.Feed(Sample(t0.AddSeconds(23 + i), 660, 90));
            Assert(counters.Started == 2, $"second episode fires (got {counters.Started})");
        });

        Check("clock just above threshold does not trigger", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 20; i++)
                det.Feed(Sample(t0.AddSeconds(i), 701, 95));
            Assert(counters.Started == 0, "701 MHz > 700 MHz threshold ignored");
        });

        Check("missing telemetry fields are tolerated", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);
            for (int i = 0; i < 10; i++)
            {
                det.Feed(new GpuSample { Timestamp = t0.AddSeconds(i) }); // all fields null
                det.Feed(new GpuSample
                {
                    Timestamp = t0.AddSeconds(i).AddSeconds(0.5),
                    ClockGpuMhz = null,
                    UtilizationGpuPct = 95,
                });
            }

            Assert(counters.Started == 0, "null clock never triggers");
            Assert(!det.IsAnomalyActive, "no crash, no state");
        });

        Check("threshold changes take effect", () =>
        {
            var counters = new Counters();
            AnomalyDetector det = NewDetector(counters);

            det.ThresholdMhz = 400;
            for (int i = 0; i < 12; i++)
                det.Feed(Sample(t0.AddSeconds(i), 660, 90));
            Assert(counters.Started == 0, "660 MHz above a 400 MHz threshold ignored");

            det.ThresholdMhz = 700;
            for (int i = 0; i < 12; i++)
                det.Feed(Sample(t0.AddSeconds(12 + i), 660, 90));
            Assert(counters.Started == 1, "660 MHz below a 700 MHz threshold triggers");
        });

        // --- power-telemetry early warning -------------------------------------------

        Check("prewarn: loaded GPU with dead power reading triggers once after the window", () =>
        {
            var w = new PowerTelemetryWatch();
            int started = 0, cleared = 0;
            w.WarningStarted += _ => started++;
            w.WarningCleared += _ => cleared++;

            for (int i = 0; i < 20; i++) w.Feed(PowerSample(t0.AddSeconds(i), 2400, 96, 45));
            Assert(started == 0, "healthy load never warns");
            for (int i = 0; i < 9; i++) w.Feed(PowerSample(t0.AddSeconds(20 + i), 2440, 96, 0.15));
            Assert(started == 0, "under 10 s of blind samples does not warn");
            for (int i = 9; i < 30; i++) w.Feed(PowerSample(t0.AddSeconds(20 + i), 2440, 96, 0.15));
            Assert(started == 1 && w.IsWarningActive, "sustained blind load warns exactly once");
            Assert(w.CurrentEpisode!.Start == t0.AddSeconds(20), "episode starts at the first blind sample");
            Assert(cleared == 0, "no clear while blind");
        });

        Check("prewarn: idle low power never triggers and never clears", () =>
        {
            var w = new PowerTelemetryWatch();
            int started = 0, cleared = 0;
            w.WarningStarted += _ => started++;
            w.WarningCleared += _ => cleared++;

            for (int i = 0; i < 60; i++) w.Feed(PowerSample(t0.AddSeconds(i), 560, 5, 0.9));
            Assert(started == 0, "idle GPU at ~1 W is normal");

            for (int i = 0; i < 15; i++) w.Feed(PowerSample(t0.AddSeconds(100 + i), 2440, 96, 0.15));
            Assert(started == 1, "warning raised");
            for (int i = 0; i < 60; i++) w.Feed(PowerSample(t0.AddSeconds(200 + i), 560, 5, 0.0));
            Assert(w.IsWarningActive && cleared == 0, "warning latches through idle");
            for (int i = 0; i < 30; i++) w.Feed(PowerSample(t0.AddSeconds(300 + i), 663, 96, 0.0));
            Assert(w.IsWarningActive && cleared == 0, "the low-clock state does not clear it either");
        });

        Check("prewarn: a living power reading under load clears the warning", () =>
        {
            var w = new PowerTelemetryWatch();
            int started = 0, cleared = 0;
            w.WarningStarted += _ => started++;
            w.WarningCleared += _ => cleared++;

            for (int i = 0; i < 15; i++) w.Feed(PowerSample(t0.AddSeconds(i), 2440, 96, 0.15));
            Assert(started == 1, "warning raised");
            w.Feed(PowerSample(t0.AddSeconds(20), 2300, 96, 3.0));
            Assert(w.IsWarningActive, "power between the thresholds does not clear");
            w.Feed(PowerSample(t0.AddSeconds(21), 2300, 96, 48));
            w.Feed(PowerSample(t0.AddSeconds(22), 2440, 96, 0.15));
            Assert(w.IsWarningActive && cleared == 0, "one stray live reading does not clear");
            for (int i = 0; i < 3; i++) w.Feed(PowerSample(t0.AddSeconds(23 + i), 2300, 96, 48));
            Assert(!w.IsWarningActive && cleared == 1, "three live readings in a row under load clear");
        });

        Check("prewarn: interrupted streaks, missing power and low clocks do not trigger", () =>
        {
            var w = new PowerTelemetryWatch();
            int started = 0;
            w.WarningStarted += _ => started++;

            for (int i = 0; i < 40; i++)
                w.Feed(PowerSample(t0.AddSeconds(i), 2440, 96, i % 8 == 7 ? 45 : 0.15));
            Assert(started == 0, "a live reading every 8 s keeps breaking the streak");

            for (int i = 0; i < 40; i++)
                w.Feed(new GpuSample { Timestamp = t0.AddSeconds(100 + i), ClockGpuMhz = 2440, UtilizationGpuPct = 96 });
            Assert(started == 0, "missing power reading ([N/A]) never triggers");

            for (int i = 0; i < 40; i++) w.Feed(PowerSample(t0.AddSeconds(200 + i), 663, 96, 0.0));
            Assert(started == 0, "the frequency-limit state itself is left to the anomaly detector");

            w.Feed(PowerSample(t0.AddSeconds(300), 2440, 96, 0.15));
            w.Reset();
            for (int i = 1; i < 9; i++) w.Feed(PowerSample(t0.AddSeconds(300 + i), 2440, 96, 0.15));
            Assert(started == 0, "Reset drops a pending streak");
        });

        // --- 24 h activity statistics ----------------------------------------------

        Check("activity: steady cadence attributes elapsed time to the earlier sample", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var samples = new List<GpuSample>();
            for (int i = 0; i <= 10; i++)
                samples.Add(Sample(t0.AddSeconds(i), 1500, 90));

            // windowEnd is 1 s after the last sample: the trailing interval is fresh.
            ActivitySummary summary = ActivityStats.Compute(samples, t0.AddSeconds(11));
            Assert(summary.CoveredSeconds == 11.0, $"covered 11 s (got {summary.CoveredSeconds})");
            Assert(summary.Above1000Seconds == 11.0, $"above 1000 MHz: 11 s (got {summary.Above1000Seconds})");
            Assert(summary.Above2000Seconds == 0, "nothing above 2000 MHz");
            Assert(summary.HighLoadSeconds == 11.0, $"high load: 11 s (got {summary.HighLoadSeconds})");
        });

        Check("activity: gaps become missing coverage, not idle time", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var samples = new List<GpuSample>
            {
                Sample(t0, 1500, 90),
                Sample(t0.AddSeconds(1), 1500, 90),
                Sample(t0.AddSeconds(2), 1500, 90),
                // 100 s outage (sleep / downtime / telemetry stall)
                Sample(t0.AddSeconds(102), 300, 5),
                Sample(t0.AddSeconds(103), 300, 5),
            };
            ActivitySummary summary = ActivityStats.Compute(samples, t0.AddSeconds(104));
            // [0,1)+[1,2): high clock/high load; [2,102): missing; [102,104): low clock/idle.
            Assert(summary.CoveredSeconds == 4.0, $"covered 4 s (got {summary.CoveredSeconds})");
            Assert(summary.Above1000Seconds == 2.0, $"above 1000 MHz: 2 s (got {summary.Above1000Seconds})");
            Assert(summary.HighLoadSeconds == 2.0, $"high load: 2 s (got {summary.HighLoadSeconds})");
        });

        Check("activity: missing telemetry fields count as coverage, never as elevated clock/load", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var samples = new List<GpuSample>
            {
                new() { Timestamp = t0 }, // clock and utilization unavailable
                new() { Timestamp = t0.AddSeconds(1), ClockGpuMhz = null, UtilizationGpuPct = 90 },
                new() { Timestamp = t0.AddSeconds(2), ClockGpuMhz = 1500, UtilizationGpuPct = null },
            };
            ActivitySummary summary = ActivityStats.Compute(samples, t0.AddSeconds(2));
            Assert(summary.CoveredSeconds == 2.0, $"covered 2 s (got {summary.CoveredSeconds})");
            Assert(summary.Above1000Seconds == 0, "null clock never counts as above 1000 MHz");
            Assert(summary.HighLoadSeconds == 1.0, $"only the 90 % interval counts (got {summary.HighLoadSeconds})");
        });

        Check("activity: threshold boundaries are exclusive/inclusive as specified", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var samples = new List<GpuSample>
            {
                Sample(t0, 1000.0, 80.0),           // clock NOT above 1000 (strict >), util IS at 80 (>=)
                Sample(t0.AddSeconds(1), 1000.1, 79.9), // clock above, util below
            };
            ActivitySummary summary = ActivityStats.Compute(samples, t0.AddSeconds(1));
            Assert(summary.CoveredSeconds == 1.0, $"covered 1 s (got {summary.CoveredSeconds})");
            Assert(summary.Above1000Seconds == 0, "clock exactly 1000 MHz is not 'above 1000'");
            Assert(summary.HighLoadSeconds == 1.0, "utilization exactly 80 % counts as high load");
        });

        Check("activity: unsorted input and out-of-window samples are handled", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset windowEnd = t0.AddHours(1);
            DateTimeOffset windowStart = windowEnd.AddSeconds(-ActivityStats.WindowSeconds);

            var samples = new List<GpuSample> // deliberately out of order
            {
                Sample(windowEnd.AddSeconds(120), 1500, 90),  // beyond window -> ignored
                Sample(windowStart.AddSeconds(-1), 1500, 90), // before window -> ignored
                Sample(windowStart.AddSeconds(2), 1500, 90),
                Sample(windowStart, 1500, 90),
                Sample(windowStart.AddSeconds(1), 1500, 90),
            };
            ActivitySummary summary = ActivityStats.Compute(samples, windowEnd);
            // Sorted in-window samples: [windowStart, +1 s, +2 s] -> two 1 s intervals.
            // The last sample is ~1 h old, so no trailing interval is attributed.
            Assert(summary.CoveredSeconds == 2.0, $"covered 2 s (got {summary.CoveredSeconds})");
        });

        Check("activity: a stale last sample stops trailing attribution", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
            var samples = new List<GpuSample> { Sample(t0, 1500, 90) };
            ActivitySummary summary = ActivityStats.Compute(samples, t0.AddSeconds(10));
            Assert(summary.CoveredSeconds == 0, $"no coverage from a stale single sample (got {summary.CoveredSeconds})");
        });

        Check("activity: timeline segments accumulate per 15-minute bucket", () =>
        {
            DateTimeOffset t0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
            DateTimeOffset windowEnd = t0.AddSeconds(1);
            // windowStart = t0 - 86399 s; segment 94 = [t0-1799, t0-899), segment 95 = [t0-899, t0+1)
            var samples = new List<GpuSample>();
            for (int i = 0; i < 6; i++)
                samples.Add(Sample(t0.AddSeconds(-1795 + i), 1500, 90)); // run in segment 94
            for (int i = 0; i < 4; i++)
                samples.Add(Sample(t0.AddSeconds(-3 + i), 2500, 50));    // run in segment 95

            ActivitySummary summary = ActivityStats.Compute(samples, windowEnd);
            Assert(summary.CoveredSeconds == 9.0, $"covered 9 s (got {summary.CoveredSeconds})");
            Assert(summary.Above1000Seconds == 9.0, $"above 1000 MHz: 9 s (got {summary.Above1000Seconds})");
            Assert(summary.Above2000Seconds == 4.0, $"above 2000 MHz: 4 s (got {summary.Above2000Seconds})");
            Assert(summary.HighLoadSeconds == 5.0, $"high load: 5 s (got {summary.HighLoadSeconds})");
            Assert(summary.Segments.Count == ActivityStats.SegmentCount, "96 timeline segments");

            ActivitySegment seg94 = summary.Segments[94];
            ActivitySegment seg95 = summary.Segments[95];
            Assert(seg94.CoveredSeconds == 5.0 && seg94.Above1000Seconds == 5.0 && seg94.HighLoadSeconds == 5.0,
                $"segment 94 (got {seg94})");
            Assert(seg95.CoveredSeconds == 4.0 && seg95.Above1000Seconds == 4.0 && seg95.HighLoadSeconds == 0,
                $"segment 95 (got {seg95})");
            Assert(summary.Segments[0].CoveredSeconds == 0, "segment 0 has no coverage");
        });

        Check("activity: telemetry CSV loader parses BOM, header, rows and skips junk", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "sparx-activity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                static DateTimeOffset Ts(int hour, int minute, int second)
                {
                    var wall = new DateTime(2026, 12, 16, hour, minute, second);
                    return new DateTimeOffset(wall, TimeZoneInfo.Local.GetUtcOffset(wall));
                }

                const string header = "timestamp,clock_mhz,clock_mem_mhz,util_gpu_pct,util_mem_pct,temp_c," +
                                      "power_draw_w,power_limit_w,mem_used_mib,mem_total_mib,pstate,status";

                // BOM + header + two good rows (one with empty clock) + one truncated row
                File.WriteAllText(Path.Combine(dir, "gpu-telemetry.csv"),
                    "\uFEFF" + header + "\r\n" +
                    "2026-12-16 10:00:00.000,1500,,90,0,60.5,20,,100,1000,P0,OK\r\n" +
                    "2026-12-16 10:00:01.000,,,5,0,55,,10,,100,1000,P8,OK\r\n" +
                    "2026-12-16 10:00:02.000,1500\r\n");

                // Rotated generation: one row before the window, one at its boundary
                File.WriteAllText(Path.Combine(dir, "gpu-telemetry-001.csv"),
                    header + "\r\n" +
                    "2026-12-16 08:59:59.000,1500,,90,0,60,20,,100,1000,P0,OK\r\n" +
                    "2026-12-16 09:00:00.000,2100,,95,0,70,30,,100,1000,P0,OK\r\n");

                // Unrelated file must be ignored by the gpu-telemetry*.csv pattern
                File.WriteAllText(Path.Combine(dir, "anomalies.csv"), "start_local,end_local\n");

                DateTimeOffset windowStart = Ts(9, 0, 0);
                DateTimeOffset windowEnd = Ts(11, 0, 0);
                List<GpuSample> samples = ActivityStats.LoadWindowSamples(dir, windowStart, windowEnd);

                Assert(samples.Count == 3, $"3 in-window samples (got {samples.Count})");
                Assert(samples.Any(s => s.Timestamp == Ts(9, 0, 0) && s.ClockGpuMhz == 2100 && s.UtilizationGpuPct == 95),
                    "row from the rotated file parsed");
                Assert(samples.Any(s => s.Timestamp == Ts(10, 0, 0) && s.ClockGpuMhz == 1500 && s.UtilizationGpuPct == 90),
                    "BOM + header file: first data row parsed");
                Assert(samples.Any(s => s.Timestamp == Ts(10, 0, 1) && s.ClockGpuMhz is null && s.UtilizationGpuPct == 5),
                    "empty clock field -> null");
                Assert(!samples.Any(s => s.Timestamp == Ts(8, 59, 59)), "out-of-window row skipped");

                // End-to-end over the loaded rows: only the two 1 s-apart rows are
                // close enough to attribute an interval; the trailing gap is stale.
                ActivitySummary summary = ActivityStats.Compute(samples, windowEnd);
                Assert(summary.CoveredSeconds == 1.0, $"covered 1 s (got {summary.CoveredSeconds})");
                Assert(summary.Above1000Seconds == 1.0, $"above 1000 MHz: 1 s (got {summary.Above1000Seconds})");
                Assert(summary.HighLoadSeconds == 1.0, $"high load: 1 s (got {summary.HighLoadSeconds})");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        });

        // --- automatic restart policy -------------------------------------------------

        Check("restart: disabled policy never starts a countdown", () =>
        {
            var p = new AutoRestartPolicy { Enabled = false };
            Assert(p.OnAnomalyStarted(t0) == AutoRestartDecision.Disabled, "decision Disabled");
            Assert(!p.IsCountingDown && !p.IsDue(t0.AddHours(1)), "no countdown, never due");
        });

        Check("restart: anomaly starts one 5-minute countdown that is due exactly at the deadline", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            Assert(p.OnAnomalyStarted(t0) == AutoRestartDecision.CountdownStarted, "countdown started");
            Assert(p.Deadline == t0.AddMinutes(5), $"deadline t0+5 min (got {p.Deadline})");
            Assert(!p.IsDue(t0.AddSeconds(299)), "not due at 4:59");
            Assert(p.Remaining(t0.AddSeconds(240)) == TimeSpan.FromSeconds(60), "1:00 remaining at 4:00");
            Assert(p.IsDue(t0.AddMinutes(5)), "due at 5:00");
            Assert(p.Remaining(t0.AddMinutes(6)) == TimeSpan.Zero, "remaining never negative");
        });

        Check("restart: later anomalies neither extend nor restart a running countdown", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            p.OnAnomalyStarted(t0);
            Assert(p.OnAnomalyStarted(t0.AddMinutes(3)) == AutoRestartDecision.AlreadyCountingDown, "already counting");
            Assert(p.Deadline == t0.AddMinutes(5), "deadline unchanged");
        });

        Check("restart: cancel stops the countdown and a new anomaly can start a fresh one", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            p.OnAnomalyStarted(t0);
            Assert(p.Cancel(), "cancel reports a running countdown");
            Assert(!p.Cancel(), "second cancel is a no-op");
            Assert(!p.IsDue(t0.AddMinutes(10)), "not due after cancel");
            Assert(p.OnAnomalyStarted(t0.AddMinutes(10)) == AutoRestartDecision.CountdownStarted, "fresh countdown");
            Assert(p.Deadline == t0.AddMinutes(15), "fresh deadline");
        });

        Check("restart: loop guard blocks a new countdown within 60 min of the last automatic restart", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true, LastAutoRestart = t0 };
            Assert(p.OnAnomalyStarted(t0.AddMinutes(3)) == AutoRestartDecision.SuppressedRecentRestart, "suppressed at +3 min");
            Assert(p.OnAnomalyStarted(t0.AddMinutes(59)) == AutoRestartDecision.SuppressedRecentRestart, "suppressed at +59 min");
            Assert(!p.IsCountingDown, "no countdown while suppressed");
            Assert(p.OnAnomalyStarted(t0.AddMinutes(60)) == AutoRestartDecision.CountdownStarted, "allowed at +60 min");
        });

        Check("restart: marking the restart records the time and clears the countdown", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            p.OnAnomalyStarted(t0);
            p.MarkRestarting(t0.AddMinutes(5));
            Assert(p.LastAutoRestart == t0.AddMinutes(5), "time recorded");
            Assert(!p.IsCountingDown, "countdown cleared");
            Assert(p.OnAnomalyStarted(t0.AddMinutes(6)) == AutoRestartDecision.SuppressedRecentRestart, "guard active right after");
        });

        Check("restart: a marker in the future (clock change) does not block forever", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true, LastAutoRestart = t0.AddDays(1) };
            Assert(p.OnAnomalyStarted(t0) == AutoRestartDecision.CountdownStarted, "future marker ignored");
        });

        Check("restart: replay of 2026-12-24 21:34 (6 s blip, then ~2400 MHz under load) cancels instead of restarting", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true, Delay = TimeSpan.FromMinutes(2) };
            DateTimeOffset a = t0;                                   // anomaly confirmed (21:34:43)
            p.OnAnomalyStarted(a);
            Assert(p.OnSample(a, 663, 95) == AutoRestartSampleResult.None, "low loaded sample: nothing");
            AutoRestartSampleResult r = AutoRestartSampleResult.None;
            int i = 1;
            for (; i <= 40 && r == AutoRestartSampleResult.None; i++)
                r = p.OnSample(a.AddSeconds(i), i == 8 ? 2398 : 2390, i == 8 ? 88 : 95);
            Assert(r == AutoRestartSampleResult.RecoveredCancelled, "recovery detected");
            Assert(i - 1 == 31, $"cancelled after 30 s of healthy load (sample {i - 1})");
            Assert(!p.IsCountingDown && !p.ShouldRestartNow(a.AddMinutes(2), true), "no countdown, no restart");
        });

        Check("restart: deadline with the anomaly still active restarts (2026-12-24 18:23 case)", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true, Delay = TimeSpan.FromMinutes(2) };
            p.OnAnomalyStarted(t0);
            for (int i = 0; i < 120; i += 1) p.OnSample(t0.AddSeconds(i), i % 40 < 30 ? 663 : 2400, 95); // healthy < 30 s each time
            Assert(p.IsCountingDown, "never 30 s of healthy load: still counting");
            Assert(p.ShouldRestartNow(t0.AddMinutes(2), anomalyActive: true), "restart at deadline");
        });

        Check("restart: idle samples are neutral and a loaded low clock resets the recovery streak", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            p.OnAnomalyStarted(t0);
            p.OnSample(t0.AddSeconds(1), 2400, 95);
            p.OnSample(t0.AddSeconds(10), 663, 5);                 // idle 663: neutral
            p.OnSample(t0.AddSeconds(20), null, 95);               // missing field: neutral
            Assert(p.HealthyLoadedSpan == TimeSpan.FromSeconds(0), "span from first healthy sample only");
            p.OnSample(t0.AddSeconds(25), 2400, 95);
            Assert(p.HealthyLoadedSpan == TimeSpan.FromSeconds(24), "idle/missing samples did not break the streak");
            p.OnSample(t0.AddSeconds(26), 663, 95);                // loaded + low: reset
            Assert(p.HealthyLoadedSpan == TimeSpan.Zero, "streak reset");
            Assert(p.OnSample(t0.AddSeconds(50), 2400, 95) == AutoRestartSampleResult.None, "new streak starts at 0");
            Assert(p.IsCountingDown, "still counting");
        });

        Check("restart: deadline while idle is held, then resolved by load (recovery cancels, anomaly restarts)", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true, Delay = TimeSpan.FromMinutes(2) };
            p.OnAnomalyStarted(t0);
            DateTimeOffset due = t0.AddMinutes(2);
            Assert(p.IsHeld(due, anomalyActive: false) && !p.ShouldRestartNow(due, false), "held, not restarting");
            Assert(p.ShouldRestartNow(due.AddMinutes(30), anomalyActive: true), "anomaly returns later: restart");

            var q = new AutoRestartPolicy { Enabled = true, Delay = TimeSpan.FromMinutes(2) };
            q.OnAnomalyStarted(t0);
            AutoRestartSampleResult r = AutoRestartSampleResult.None;
            for (int i = 0; i <= 30; i++) r = q.OnSample(due.AddMinutes(10).AddSeconds(i), 2400, 95);
            Assert(r == AutoRestartSampleResult.RecoveredCancelled && !q.IsCountingDown, "healthy load later: cancelled");
        });

        Check("restart: samples without a countdown change nothing", () =>
        {
            var p = new AutoRestartPolicy { Enabled = true };
            for (int i = 0; i <= 60; i++)
                Assert(p.OnSample(t0.AddSeconds(i), 2400, 95) == AutoRestartSampleResult.None, "no result without countdown");
            Assert(p.OnAnomalyStarted(t0.AddSeconds(61)) == AutoRestartDecision.CountdownStarted, "fresh countdown works");
            Assert(p.HealthyLoadedSpan == TimeSpan.Zero, "no carried-over streak");
        });

        Check("restart: settings clamp the delay to 1-60 minutes and default to off / 5 min", () =>
        {
            var d = new AppSettings();
            Assert(!d.AutoRestartOnAnomaly && d.AutoRestartDelayMinutes == 5, "defaults off, 5 min");
            var s = new AppSettings { AutoRestartDelayMinutes = 0 };
            s.Clamp();
            Assert(s.AutoRestartDelayMinutes == 1, "lower clamp");
            s.AutoRestartDelayMinutes = 500;
            s.Clamp();
            Assert(s.AutoRestartDelayMinutes == 60, "upper clamp");
        });

        // --- restart history and system metrics ------------------------------------------

        Check("restart history: newest first, max 10, tolerates NUL bytes, ignores other entries", () =>
        {
            var lines = new List<string>
            {
                "[2026-12-01 10:00:00.000] AUTO-RESTART countdown started: Windows restarts at 2026-12-01 10:02:00",
                "[2026-12-01 10:01:00.000] AUTO-RESTART suppressed: the last automatic restart was at 2026-12-01",
            };
            for (int day = 1; day <= 12; day++)
                lines.Add($"\0\0[2026-12-{day:00} 12:00:00.000] AUTO-RESTART: restarting Windows now (shutdown.exe /r)");
            IReadOnlyList<DateTimeOffset> r = RestartHistory.Parse(lines, null);
            Assert(r.Count == 10, $"10 entries, got {r.Count}");
            Assert(r[0].Day == 12 && r[9].Day == 3, "newest first");
        });

        Check("restart history: failed restarts are dropped, the marker fills a lost log line only", () =>
        {
            string[] lines =
            {
                "[2026-12-01 12:00:00.100] AUTO-RESTART: restarting Windows now (shutdown.exe /r)",
                "[2026-12-02 12:00:00.100] AUTO-RESTART: restarting Windows now (shutdown.exe /r)",
                "[2026-12-02 12:00:01.000] AUTO-RESTART failed: shutdown.exe exit code 5",
            };
            static DateTimeOffset Local(int day) => new(new DateTime(2026, 12, day, 12, 0, 0, DateTimeKind.Local));
            Assert(RestartHistory.Parse(lines, Local(2)).Count == 1, "marker of a failed restart is not listed");
            Assert(RestartHistory.Parse(lines, Local(3)) is { Count: 2 } r && r[0].Day == 3, "unlogged marker is listed");
            Assert(RestartHistory.Parse(lines[..1], Local(1)).Count == 1, "marker is not listed twice");
        });

        Check("system metrics: memory is plausible and uptime is formatted", () =>
        {
            using var metrics = new SystemMetrics();
            SystemSample s = metrics.Read();
            Assert(s.MemoryPct is > 0 and <= 100, "memory percentage");
            Assert(s.CpuPct is null or (>= 0 and <= 100), "CPU percentage range");
            Assert(s.CpuTempC is null or (> 0 and < 150), "CPU temperature range");
            Assert(SystemMetrics.ToCelsius(3642) is double c && Math.Abs(c - 91.05) < 0.001, "tenths of a kelvin to Celsius");
            Assert(SystemMetrics.ToCelsius(0) is null && SystemMetrics.ToCelsius(null) is null, "missing temperature");
            Assert(SystemMetrics.FormatUptime(TimeSpan.FromMinutes(22)) == "22m", "minutes");
            Assert(SystemMetrics.FormatUptime(new TimeSpan(4, 5, 0)) == "4h 5m", "hours");
            Assert(SystemMetrics.FormatUptime(new TimeSpan(3, 0, 7, 0)) == "3d 0h 7m", "days");
        });

        // --- measurement window ----------------------------------------------------------

        Check("measurements: log rows are parsed, sorted and de-duplicated; junk is skipped", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "sparx-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                const string header = "timestamp,clock_mhz,clock_mem_mhz,util_gpu_pct,util_mem_pct,temp_c,power_draw_w,power_limit_w,mem_used_mib,mem_total_mib,pstate,status\n";
                File.WriteAllText(Path.Combine(dir, "gpu-telemetry.csv"), header +
                    "2026-12-01 10:00:02.000,663,,95,0,80.5,0,,1,2,P0,ANOMALY\n2026-12-01 10:00:03.000,66", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "gpu-telemetry-001.csv"), header +
                    "2026-12-01 10:00:01.000,,,5,0,50,1.5,,1,2,P8,OK\njunk\n2026-12-01 10:00:02.000,663,,95,0,80.5,0,,1,2,P0,ANOMALY\n", Encoding.UTF8);
                List<HistoryPoint> p = MeasurementHistory.Load(dir);
                Assert(p.Count == 2, $"2 points, got {p.Count}");
                Assert(float.IsNaN(p[0].ClockMhz) && p[0].PowerW == 1.5f && !p[0].Anomaly, "missing clock, power");
                Assert(p[1] is { ClockMhz: 663, LoadPct: 95, TemperatureC: 80.5f, PowerW: 0, Anomaly: true }, "all columns");
                Assert(MeasurementHistory.LowerBound(p, p[1].UtcTicks) == 1, "search: exact");
                Assert(MeasurementHistory.LowerBound(p, p[1].UtcTicks + 1) == 2, "search: past the end");
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        });

        Check("measurements: zoom keeps the pointer time, limits hold, live view follows", () =>
        {
            const long s = TimeSpan.TicksPerSecond;
            var v = new TimeViewport(TimeSpan.FromSeconds(600));
            v.SetData(0, 10_000 * s);
            Assert(v.Start == 9_400 * s && v.End == 10_000 * s && v.Following, "starts at the newest measurement");
            v.SetData(0, 10_001 * s);
            Assert(v.End == 10_001 * s && v.Span == 600 * s, "follows");

            v.Pan(-1_001 * s);
            Assert(!v.Following && v.End == 9_000 * s, "moving back stops following");
            v.Zoom(0.5, 0.25);
            Assert(v.Start == 8_475 * s && v.Span == 300 * s, "time at the pointer stays put");
            v.SetData(0, 10_002 * s);
            Assert(v.Start == 8_475 * s, "new data does not move the view");

            v.Zoom(1e-9, 0.5);
            Assert(v.Span == TimeViewport.MinSpan, "zoom-in limit");
            v.Zoom(1e6, 0.5);
            Assert(v.Start == 0 && v.End == 10_002 * s, "zoom-out limit is everything recorded");
            v.SetSpan(60 * s);
            v.Pan(-20_000 * s);
            Assert(v.Start == 0 && v.Span == 60 * s, "stops at the oldest measurement");
            v.ShowLatest();
            Assert(v.End == 10_002 * s && v.Following, "back to live");
        });

        // --- output ---------------------------------------------------------------

        Report.AppendLine();
        Report.AppendLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} TEST(S) FAILED");
        string result = Report.ToString();

        try
        {
            Console.Out.WriteLine(result);
        }
        catch
        {
            // no console available; the file below is the reliable channel
        }

        try
        {
            string path = Path.Combine(Path.GetTempPath(), "sparx-selftest-result.txt");
            File.WriteAllText(path, result);
            try { Console.Out.WriteLine($"(result also written to {path})"); } catch { }
        }
        catch
        {
            // ignore
        }

        if (allocated) FreeConsole();
        return _failures == 0 ? 0 : 1;
    }

    private static AnomalyDetector NewDetector(Counters counters)
    {
        var det = new AnomalyDetector();
        det.AnomalyStarted += e =>
        {
            counters.Started++;
            counters.FirstStart ??= e;
        };
        det.AnomalyRecovered += e =>
        {
            counters.Recovered++;
            counters.FirstRecovery ??= e;
        };
        return det;
    }

    private static GpuSample Sample(DateTimeOffset ts, double clock, double util) => new()
    {
        Timestamp = ts,
        ClockGpuMhz = clock,
        UtilizationGpuPct = util,
        TemperatureC = 55,
        PowerDrawW = 20,
        MemoryUsedMib = 1000,
        MemoryTotalMib = 98304,
        PerfState = "P0",
    };

    private static GpuSample PowerSample(DateTimeOffset ts, double clock, double util, double power) => new()
    {
        Timestamp = ts,
        ClockGpuMhz = clock,
        UtilizationGpuPct = util,
        TemperatureC = 70,
        PowerDrawW = power,
        PerfState = "P0",
    };

    private static void Check(string name, Action body)
    {
        try
        {
            body();
            Report.AppendLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            _failures++;
            Report.AppendLine($"FAIL  {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
