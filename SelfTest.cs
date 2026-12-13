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
