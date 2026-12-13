using System.Diagnostics;
using System.Text;

namespace Sparx.GpuMonitor;

public enum MonitorStatus
{
    Stopped,
    Starting,
    Running,
    Paused,
    Unavailable,
}

/// <summary>
/// Keeps ONE persistent hidden nvidia-smi loop process alive (-lms 1000) and
/// streams its CSV output. It never spawns a process per sample.
///
/// Reliability behaviour:
/// - Restarts with exponential backoff when the process dies or cannot start.
/// - Detects stalls (no output for StallTimeoutMs, e.g. after sleep/resume)
///   and restarts the process.
/// - Supports pause/resume and an explicit Kick() after system resume.
/// - Terminates the child process cleanly on Dispose.
/// </summary>
public sealed class NvSmiMonitor : IDisposable
{
    private const int StallTimeoutMs = 6000;
    private const int MaxRestartBackoffMs = 15000;

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _supervisor;
    private readonly object _stateLock = new();

    private Process? _process;
    private volatile bool _paused;
    private volatile bool _killExpected;
    private int _restartAttempts;
    private volatile string? _lastStdError;

    public event Action<GpuSample>? SampleReceived;
    public event Action<MonitorStatus, string?>? StatusChanged;

    private volatile GpuSample? _latestSample;
    private volatile MonitorStatus _status = MonitorStatus.Stopped;
    private volatile string? _statusDetail;

    public MonitorStatus Status => _status;
    public string? StatusDetail => _statusDetail;
    public GpuSample? LatestSample => _latestSample;
    public bool IsPaused => _paused;

    public NvSmiMonitor()
    {
        _supervisor = Task.Run(() => SuperviseAsync(_cts.Token));
    }

    public void Pause()
    {
        if (_paused) return;
        _paused = true;
        KillProcess();
        SetStatus(MonitorStatus.Paused, null);
    }

    public void Resume()
    {
        if (!_paused) return;
        _paused = false;
        _restartAttempts = 0;
        SetStatus(MonitorStatus.Starting, null);
    }

    /// <summary>Forces the telemetry process to restart (used after sleep/resume).</summary>
    public void Kick()
    {
        if (_paused) return;
        KillProcess();
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_paused)
            {
                await SafeDelay(500, ct);
                continue;
            }

            string? errorDetail = null;
            try
            {
                await RunOneAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                errorDetail = ex.Message;
            }

            if (ct.IsCancellationRequested) break;
            if (_paused) continue; // killed by Pause(): just wait until Resume()

            SetStatus(MonitorStatus.Unavailable,
                errorDetail ?? "nvidia-smi loop process ended unexpectedly");
            int delay = Math.Min(MaxRestartBackoffMs, 1000 * (1 << Math.Min(_restartAttempts, 4)));
            _restartAttempts++;
            await SafeDelay(delay, ct);
        }
    }

    private async Task RunOneAsync(CancellationToken ct)
    {
        string? exe = ResolveNvidiaSmi();
        if (exe is null)
        {
            SetStatus(MonitorStatus.Unavailable, "nvidia-smi executable not found");
            await SafeDelay(MaxRestartBackoffMs, ct);
            return;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--query-gpu=" + NvSmiLineParser.QueryFields);
        psi.ArgumentList.Add("--format=csv,noheader,nounits");
        psi.ArgumentList.Add("-lms");
        psi.ArgumentList.Add("1000");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("0");

        Process process;
        try
        {
            process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex)
        {
            SetStatus(MonitorStatus.Unavailable, $"could not start nvidia-smi: {ex.Message}");
            await SafeDelay(MaxRestartBackoffMs, ct);
            return;
        }

        lock (_stateLock) _process = process;
        _lastStdError = null;
        SetStatus(MonitorStatus.Running, null);

        // The app may be shutting down while we start: never leave an orphan.
        if (ct.IsCancellationRequested || _paused)
        {
            KillProcess();
            return;
        }

        // Fresh run: a kill expected by a previous run must not swallow this
        // process's exit-code check.
        _killExpected = false;

        // Drain stderr in the background so its pipe buffer can never
        // deadlock the child process.
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (!string.IsNullOrWhiteSpace(line)) _lastStdError = line.Trim();
                }
            }
            catch
            {
                // process gone; nothing to do
            }
        });

        bool stalled = false;
        string? stallDetail = null;
        try
        {
            using var reader = process.StandardOutput;
            while (!ct.IsCancellationRequested)
            {
                Task<string?> readTask = reader.ReadLineAsync();
                if (readTask is null) break;

                Task completed = await Task.WhenAny(readTask, Task.Delay(StallTimeoutMs, ct)).ConfigureAwait(false);
                if (!ReferenceEquals(completed, readTask))
                {
                    stalled = true; // no output for StallTimeoutMs
                    break;
                }

                string? line = await readTask.ConfigureAwait(false);
                if (line is null) break; // EOF: the process exited on its own

                line = line.Trim();
                if (line.Length == 0) continue;

                GpuSample? sample = NvSmiLineParser.Parse(line, DateTimeOffset.Now);
                if (sample is null) continue; // unparsable line; keep streaming

                _latestSample = sample;
                _restartAttempts = 0;
                SampleReceived?.Invoke(sample);
            }
        }
        catch (IOException)
        {
            // Stream closed because we killed the process.
        }
        finally
        {
            if (stalled && !ct.IsCancellationRequested)
            {
                KillProcess();
                stallDetail = $"no telemetry for {StallTimeoutMs / 1000} s — restarting the monitoring process";
            }
        }

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }

        // A stall must surface as the stall message, not the generic
        // "ended unexpectedly" fallback in the supervisor.
        if (stallDetail is not null)
        {
            throw new InvalidOperationException(stallDetail);
        }

        if (_killExpected)
        {
            _killExpected = false;
            return;
        }

        if (!ct.IsCancellationRequested)
        {
            int code;
            try { code = process.ExitCode; }
            catch { code = -1; }

            if (code != 0)
            {
                string detail = string.IsNullOrEmpty(_lastStdError)
                    ? $"nvidia-smi exited with code {code}"
                    : $"nvidia-smi exited with code {code}: {_lastStdError}";
                throw new InvalidOperationException(detail);
            }
        }
    }

    private void KillProcess()
    {
        _killExpected = true;
        Process? p;
        lock (_stateLock) p = _process;
        if (p is null) return;
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch
        {
            // already gone
        }
    }

    private static string? ResolveNvidiaSmi()
    {
        string system32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "nvidia-smi.exe");
        if (File.Exists(system32)) return system32;

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                if (dir.Length > 0 && File.Exists(candidate)) return candidate;
            }
            catch
            {
                // skip invalid path entries
            }
        }

        return null;
    }

    private static async Task SafeDelay(int milliseconds, CancellationToken ct)
    {
        try
        {
            await Task.Delay(milliseconds, ct);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private void SetStatus(MonitorStatus status, string? detail)
    {
        _status = status;
        _statusDetail = detail;
        StatusChanged?.Invoke(status, detail);
    }

    public void Dispose()
    {
        _paused = true; // prevent restarts while we tear down
        _cts.Cancel();
        KillProcess();
        try { _supervisor.Wait(TimeSpan.FromSeconds(3)); }
        catch { /* supervisor already finished or faulted */ }
        KillProcess(); // safety net: the process may have started after the first kill
        lock (_stateLock)
        {
            _process?.Dispose();
            _process = null;
        }
        SetStatus(MonitorStatus.Stopped, null);
        _cts.Dispose();
    }
}
