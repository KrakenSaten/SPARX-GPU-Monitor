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
            for (int i = 0; i < 4; i++) // 3 s span < 5 s sustained
                det.Feed(Sample(t0.AddSeconds(10 + i), 650, 92));
            for (int i = 0; i < 5; i++)
                det.Feed(Sample(t0.AddSeconds(14 + i), 1750, 90));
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
            for (int i = 0; i < 10; i++) // t = 5..14 s at 663 MHz / 92 %
                det.Feed(Sample(t0.AddSeconds(5 + i), 663, 92));

            Assert(counters.Started == 1, $"exactly one start (got {counters.Started})");
            Assert(counters.FirstStart?.Start == t0.AddSeconds(5), "start = first qualifying sample");
            Assert(counters.Recovered == 0, "not recovered while conditions hold");

            for (int i = 0; i < 3; i++)
                det.Feed(Sample(t0.AddSeconds(15 + i), 1500, 88));

            Assert(counters.Recovered == 1, $"exactly one recovery (got {counters.Recovered})");
            Assert(counters.FirstRecovery?.End == t0.AddSeconds(15), "recovery at first normal sample");
            Assert(Math.Abs((counters.FirstRecovery?.DurationSeconds ?? -1) - 10.0) < 0.001,
                $"duration 10 s (got {counters.FirstRecovery?.DurationSeconds})");
            Assert(!det.IsAnomalyActive, "inactive after recovery");

            // a new streak must be able to fire a second episode
            for (int i = 0; i < 8; i++)
                det.Feed(Sample(t0.AddSeconds(18 + i), 660, 90));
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
            for (int i = 0; i < 8; i++)
                det.Feed(Sample(t0.AddSeconds(i), 660, 90));
            Assert(counters.Started == 0, "660 MHz above a 400 MHz threshold ignored");

            det.ThresholdMhz = 700;
            for (int i = 0; i < 8; i++)
                det.Feed(Sample(t0.AddSeconds(8 + i), 660, 90));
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
