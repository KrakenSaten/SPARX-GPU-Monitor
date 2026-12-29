using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>
/// Wires everything together: tray icon, menu, notifications, monitoring
/// panel, settings, logging and the anomaly detector. All UI state changes
/// are marshalled onto the UI thread via the hidden PowerBroadcastWindow.
/// </summary>
public sealed class AppController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly NvSmiMonitor _monitor;
    private readonly AnomalyDetector _detector;
    private readonly PowerTelemetryWatch _powerWatch = new();
    private readonly TelemetryLogger _logger;
    private readonly PowerBroadcastWindow _powerWindow;
    private readonly SystemMetrics _systemMetrics = new(); // UI thread only
    private bool _systemTick;
    private IReadOnlyList<DateTimeOffset> _restarts = Array.Empty<DateTimeOffset>(); // for status.json; read once, at start

    private NotifyIcon? _tray;
    private MainForm? _panel;
    private SettingsForm? _settingsForm;
    private HistoryForm? _history; // open measurement window, else null
    private ContextMenuStrip? _menu;
    private ToolStripMenuItem? _pauseItem;
    private System.Windows.Forms.Timer? _uiTimer;

    private readonly List<AnomalyEvent> _recentAnomalies = new(); // UI thread only
    private (int Clock, bool Anomaly, bool Warning, bool Paused, bool HasData)? _iconKey;
    private MonitorStatus _lastLoggedStatus = MonitorStatus.Stopped;
    private bool _disposed;

    // Automatic restart after an anomaly (UI thread only).
    private readonly AutoRestartPolicy _restart = new();
    private readonly bool _drill;
    private ToolStripMenuItem? _cancelRestartItem;
    private bool _finalWarningShown;
    private bool _holdLogged;
    private DateTimeOffset? _restarting; // the deadline of a restart being carried out, so status.json does not call it cancelled
    private const string ShutdownComment = "SPARX GPU Monitor: automatic restart after a GPU frequency anomaly";

    public AppSettings Settings => _settings;

    /// <summary>Log directory, used by the panel's rolling 24 h activity computation.</summary>
    internal string LogDirectory => _logger.LogDirectory;

    /// <summary>Persisted time of the last automatic restart (restart-loop guard).</summary>
    private string RestartMarkerPath => Path.Combine(_logger.LogDirectory, "auto-restart-last.txt");

    /// <summary>The last automatic restarts, newest first (read from the logs on demand).</summary>
    internal IReadOnlyList<DateTimeOffset> RecentAutoRestarts() =>
        RestartHistory.Load(_logger.LogDirectory, _drill ? null : ReadRestartMarker());

    /// <param name="drill">
    /// Restart drill (--restart-drill): every sample counts as an anomaly, the countdown is 20 s and the
    /// restart is only logged, never executed. Settings are not loaded from or saved to disk.
    /// </param>
    public AppController(bool drill = false)
    {
        _drill = drill;
        _settings = drill
            ? new AppSettings { ThresholdMhz = 3000, MinUtilizationPct = 0, SustainedSeconds = 1, AutoRestartOnAnomaly = true }
            : AppSettings.Load();
        _logger = new TelemetryLogger(drill ? "drill-logs" : "logs"); // the drill never touches real logs or statistics
        _detector = new AnomalyDetector
        {
            ThresholdMhz = _settings.ThresholdMhz,
            MinUtilizationPct = _settings.MinUtilizationPct,
            SustainedSeconds = _settings.SustainedSeconds,
        };
        _monitor = new NvSmiMonitor();
        _powerWindow = new PowerBroadcastWindow();

        _restart.Enabled = _settings.AutoRestartOnAnomaly;
        _restart.Delay = drill ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(_settings.AutoRestartDelayMinutes);
        _restart.ThresholdMhz = _settings.ThresholdMhz;
        _restart.MinUtilizationPct = _settings.MinUtilizationPct;
        if (!drill) _restart.LastAutoRestart = ReadRestartMarker();
    }

    private void Log(string message) => _logger.AppLog(_drill ? $"[DRILL] {message}" : message);

    private void SaveSettings()
    {
        if (!_drill) _settings.Save();
    }

    public void Run()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";
        _logger.AppLog($"SPARX GPU Monitor {version} starting " +
                       $"(pid {Environment.ProcessId}, arch {RuntimeInformation.OSArchitecture}, .NET {Environment.Version})");

        // Exception mode is already CatchException (set in Program.Main before
        // any Control existed); just attach the handlers here.
        Application.ThreadException += (_, e) => _logger.AppLog($"UI thread exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => _logger.AppLog($"fatal exception: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _logger.AppLog($"unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        _monitor.SampleReceived += OnSample;
        _monitor.StatusChanged += OnStatusChanged;
        _detector.AnomalyStarted += OnAnomalyStarted;
        _detector.AnomalyRecovered += OnAnomalyRecovered;
        _powerWatch.WarningStarted += OnPowerWarningStarted;
        _powerWatch.WarningCleared += OnPowerWarningCleared;
        _powerWindow.SystemResumed += OnSystemResumed;

        BuildTray();

        _panel = new MainForm(this);
        _panel.PauseRequested += TogglePause;
        _panel.SettingsRequested += ShowSettings;
        _panel.OpenLogsRequested += OpenLogs;
        _panel.HistoryRequested += ShowHistory;
        _panel.CancelRestartRequested += () =>
        {
            CancelAutoRestart("cancelled from the panel");
            RefreshUi();
        };
        _panel.AlwaysOnTopChanged += value =>
        {
            _settings.AlwaysOnTop = value;
            SaveSettings();
            _panel.TopMost = value;
            if (_history is not null) _history.TopMost = value;
        };

        _restarts = RecentAutoRestarts();
        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += (_, _) =>
        {
            TickAutoRestart();
            // Every other tick (1 Hz), also while hidden: the charts are filled when the panel opens.
            _systemTick = !_systemTick;
            if (_systemTick)
            {
                SystemSample system = _systemMetrics.Read();
                _panel.AppendSystemSample(system);
                WriteStatusFile(system);
            }
            RefreshUi();
        };
        _uiTimer.Start();

        Log($"automatic restart after anomaly: {(_restart.Enabled ? $"ON, {_restart.Delay.TotalMinutes:0.##} min" : "off")}" +
            (_restart.LastAutoRestart is DateTimeOffset last ? $"; last automatic restart {last:yyyy-MM-dd HH:mm:ss}" : string.Empty));

        Application.ApplicationExit += (_, _) => Dispose();
        Application.Run(); // message loop; the tray icon keeps the app alive
    }

    // --- tray ---------------------------------------------------------------

    private void BuildTray()
    {
        _menu = new ContextMenuStrip { BackColor = Theme.Panel, ForeColor = Theme.Text };

        var settingsItem = new ToolStripMenuItem("Settings…");
        var showItem = new ToolStripMenuItem("Show Monitor");
        _pauseItem = new ToolStripMenuItem("Pause Monitoring");
        var logsItem = new ToolStripMenuItem("Open Logs");
        var exitItem = new ToolStripMenuItem("Exit");
        _cancelRestartItem = new ToolStripMenuItem("Cancel automatic restart")
        {
            Visible = false,
            Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold),
        };

        _cancelRestartItem.Click += (_, _) => CancelAutoRestart("cancelled from the tray menu");
        settingsItem.Click += (_, _) => ShowSettings();
        showItem.Click += (_, _) => ShowPanel();
        _pauseItem.Click += (_, _) => TogglePause();
        logsItem.Click += (_, _) => OpenLogs();
        exitItem.Click += (_, _) => ExitApp();

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _cancelRestartItem, settingsItem, showItem, _pauseItem, logsItem, new ToolStripSeparator(), exitItem,
        });

        _tray = new NotifyIcon
        {
            Icon = TrayIconFactory.Create(null, false, false, false),
            Text = "SPARX GPU Monitor",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowPanel();
        };

        UpdateTrayTooltip();
    }

    private void ShowPanel()
    {
        if (_panel is null) return;
        if (!_panel.Visible) _panel.Show();
        if (_panel.WindowState == FormWindowState.Minimized) _panel.WindowState = FormWindowState.Normal;
        _panel.Activate();
    }

    private void UpdateTrayIcon()
    {
        if (_tray is null) return;
        GpuSample? s = _monitor.LatestSample;
        var key = (
            Clock: s?.ClockGpuMhz is double m ? (int)Math.Round(m) : -1,
            Anomaly: _detector.IsAnomalyActive,
            Warning: _powerWatch.IsWarningActive,
            Paused: _monitor.IsPaused,
            HasData: s is not null);
        if (_iconKey == key) return;
        _iconKey = key;
        _tray.Icon = TrayIconFactory.Create(s?.ClockGpuMhz, key.Anomaly, key.Paused, key.HasData, key.Warning);
    }

    private void UpdateTrayTooltip()
    {
        if (_tray is null) return;
        GpuSample? s = _monitor.LatestSample;
        string tip = "SPARX GPU Monitor";
        if (s is not null)
        {
            tip += $"\nGPU clock: {(s.ClockGpuMhz is double m ? $"{m:0} MHz" : "n/a")}";
            tip += $"\nUtilization: {(s.UtilizationGpuPct is double u ? $"{u:0} %" : "n/a")}";
            tip += $"\nTemperature: {(s.TemperatureC is double t ? $"{t:0.#} °C" : "n/a")}";
        }

        if (_restart.IsHeld(DateTimeOffset.Now, _detector.IsAnomalyActive))
            tip += "\nRESTART PENDING: waiting for GPU load to verify";
        else if (_restart.Remaining(DateTimeOffset.Now) is TimeSpan left)
            tip += $"\nAUTOMATIC RESTART in {FormatRemaining(left)}";

        if (_monitor.IsPaused) tip += "\n(monitoring paused)";
        else if (_detector.IsAnomalyActive) tip += "\npossible frequency limitation (see monitor)";
        else if (_powerWatch.IsWarningActive) tip += "\nearly warning: power reading lost under load";

        _tray.Text = Truncate(tip, 127);
    }

    // --- telemetry pipeline (monitor thread -> UI thread) ---------------------

    private void OnSample(GpuSample sample)
    {
        bool qualifies = _detector.Feed(sample);
        bool powerWarning = _powerWatch.Feed(sample);
        bool anomaly = _detector.IsAnomalyActive;
        _logger.WriteTelemetry(sample, anomaly ? "ANOMALY" : powerWarning ? "PREWARN" : "OK");

        SafeUiInvoke(() => FeedAutoRestart(sample));
        SafeUiInvoke(() => _panel?.AppendChartPoint(sample.Timestamp, sample.ClockGpuMhz, sample.TemperatureC, qualifies));
        SafeUiInvoke(() => _history?.Append(HistoryPoint.From(sample, anomaly)));
        SafeUiInvoke(UpdateTrayIcon);
        SafeUiInvoke(UpdateTrayTooltip);
    }

    private void OnStatusChanged(MonitorStatus status, string? detail)
    {
        if (status != _lastLoggedStatus)
        {
            _lastLoggedStatus = status;
            _logger.AppLog($"monitor status: {status}{(detail is null ? string.Empty : $" — {detail}")}");
        }

        SafeUiInvoke(() =>
        {
            UpdateTrayIcon();
            UpdateTrayTooltip();
        });
    }

    private void OnAnomalyStarted(AnomalyEvent anomaly)
    {
        _logger.AppLog($"ANOMALY started {anomaly.Start:yyyy-MM-dd HH:mm:ss} " +
                       $"(clock ≤ {anomaly.ThresholdMhz:0} MHz, util ≥ {anomaly.MinUtilizationPct:0}%, " +
                       $"sustained {anomaly.SustainedSeconds:0} s)");

        SafeUiInvoke(() =>
        {
            _tray?.ShowBalloonTip(
                10000,
                "SPARX GPU Monitor — possible frequency limitation",
                $"GPU clock sustained at or below {anomaly.ThresholdMhz:0} MHz while utilization was at " +
                $"least {anomaly.MinUtilizationPct:0}% (since {anomaly.Start.ToLocalTime():HH:mm:ss}). " +
                "This is an observation, not a diagnosis — it does not confirm a hardware cause.",
                ToolTipIcon.Warning);
            UpdateTrayIcon();
            UpdateTrayTooltip();
            HandleAutoRestartOnAnomaly();
        });
    }

    // --- automatic restart -------------------------------------------------------

    private void HandleAutoRestartOnAnomaly()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        switch (_restart.OnAnomalyStarted(now))
        {
            case AutoRestartDecision.CountdownStarted:
                _finalWarningShown = false;
                _holdLogged = false;
                Log($"AUTO-RESTART countdown started: Windows restarts at {_restart.Deadline:yyyy-MM-dd HH:mm:ss} " +
                    $"(in {FormatRemaining(_restart.Delay)}) unless cancelled");
                _tray?.ShowBalloonTip(
                    15000,
                    "SPARX GPU Monitor — automatic restart",
                    $"Windows will restart at {_restart.Deadline!.Value.ToLocalTime():HH:mm:ss} " +
                    $"(in {FormatRemaining(_restart.Delay)}) if the GPU is still limited then; it is cancelled if the GPU " +
                    $"runs normally under load for {_restart.RecoveryWindow.TotalSeconds:0} s. Open apps are closed without saving. " +
                    "To cancel: open the panel, or right-click the tray icon → Cancel automatic restart.",
                    ToolTipIcon.Warning);
                UpdateRestartMenu();
                break;
            case AutoRestartDecision.SuppressedRecentRestart:
                Log($"AUTO-RESTART suppressed: the last automatic restart was at {_restart.LastAutoRestart:yyyy-MM-dd HH:mm:ss} " +
                    $"(less than {_restart.MinInterval.TotalMinutes:0} min ago). Restart-loop guard; no restart.");
                _tray?.ShowBalloonTip(
                    15000,
                    "SPARX GPU Monitor — no automatic restart",
                    $"The anomaly returned within {_restart.MinInterval.TotalMinutes:0} minutes of the last automatic restart, " +
                    "so the monitor will not restart Windows again. A restart does not seem to help; check the GPU.",
                    ToolTipIcon.Warning);
                break;
        }
    }

    private void TickAutoRestart()
    {
        if (!_restart.IsCountingDown) return;
        DateTimeOffset now = DateTimeOffset.Now;
        TimeSpan left = _restart.Remaining(now) ?? TimeSpan.Zero;

        if (!_finalWarningShown && left <= TimeSpan.FromSeconds(60) && _restart.Delay > TimeSpan.FromSeconds(60))
        {
            _finalWarningShown = true;
            _tray?.ShowBalloonTip(
                15000,
                "SPARX GPU Monitor — restarting in 1 minute",
                "If the GPU is still limited, Windows restarts in one minute. Save your work now, or cancel in the panel or the tray menu.",
                ToolTipIcon.Warning);
        }

        if (_restart.ShouldRestartNow(now, _detector.IsAnomalyActive))
        {
            IssueRestart(now);
            return;
        }

        if (!_holdLogged && _restart.IsHeld(now, _detector.IsAnomalyActive))
        {
            _holdLogged = true;
            Log("AUTO-RESTART held: countdown ended but the anomaly is not active. Restarting only if it returns; " +
                $"cancelling once the GPU runs normally under load for {_restart.RecoveryWindow.TotalSeconds:0} s");
        }

        UpdateRestartMenu();
        UpdateTrayTooltip();
    }

    /// <summary>Recovery check: a GPU that runs normally under load cancels the pending restart.</summary>
    private void FeedAutoRestart(GpuSample sample)
    {
        if (_restart.OnSample(sample.Timestamp, sample.ClockGpuMhz, sample.UtilizationGpuPct)
            != AutoRestartSampleResult.RecoveredCancelled) return;

        Log($"AUTO-RESTART cancelled: GPU back to normal (clock above {_restart.ThresholdMhz:0} MHz at " +
            $"≥ {_restart.MinUtilizationPct:0}% load for {_restart.RecoveryWindow.TotalSeconds:0} s; now {sample.ClockGpuMhz:0} MHz)");
        _tray?.ShowBalloonTip(
            8000,
            "SPARX GPU Monitor — restart cancelled",
            $"The GPU is running normally again under load ({sample.ClockGpuMhz:0} MHz). No restart needed.",
            ToolTipIcon.Info);
        UpdateRestartMenu();
        UpdateTrayTooltip();
    }

    private void CancelAutoRestart(string reason)
    {
        if (!_restart.Cancel()) return;
        Log($"AUTO-RESTART cancelled: {reason}");
        _tray?.ShowBalloonTip(5000, "SPARX GPU Monitor", "Automatic restart cancelled.", ToolTipIcon.Info);
        UpdateRestartMenu();
        UpdateTrayTooltip();
    }

    private void UpdateRestartMenu()
    {
        if (_cancelRestartItem is null) return;
        TimeSpan? left = _restart.Remaining(DateTimeOffset.Now);
        _cancelRestartItem.Visible = left is not null;
        if (left is TimeSpan l)
            _cancelRestartItem.Text = _restart.IsHeld(DateTimeOffset.Now, _detector.IsAnomalyActive)
                ? "Cancel pending restart (waiting for GPU load)"
                : $"Cancel automatic restart ({FormatRemaining(l)})";
    }

    private void IssueRestart(DateTimeOffset now)
    {
        DateTimeOffset? due = _restart.Deadline;
        _restart.MarkRestarting(now);
        UpdateRestartMenu();
        string args = $"/r /f /t 0 /c \"{ShutdownComment}\"";

        if (_drill)
        {
            Log($"AUTO-RESTART due: would run shutdown.exe {args} (drill: not executed, marker not written). Exiting drill.");
            var exitTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            exitTimer.Tick += (_, _) => { exitTimer.Stop(); Application.Exit(); };
            exitTimer.Start();
            return;
        }

        // The restart-loop guard must be persisted first; without it, refuse to restart.
        try
        {
            File.WriteAllText(RestartMarkerPath, now.ToString("o"));
        }
        catch (Exception ex)
        {
            Log($"AUTO-RESTART aborted: could not record the restart time ({ex.Message}); restart-loop guard unavailable");
            _tray?.ShowBalloonTip(15000, "SPARX GPU Monitor — restart not performed",
                "The automatic restart was aborted because its safety record could not be written. See app.log.",
                ToolTipIcon.Error);
            return;
        }

        Log($"AUTO-RESTART: restarting Windows now (shutdown.exe {args})");
        _restarting = due;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is not null && p.WaitForExit(15000) && p.ExitCode != 0)
            {
                _restarting = null;
                Log($"AUTO-RESTART failed: shutdown.exe exit code {p.ExitCode}");
                _tray?.ShowBalloonTip(15000, "SPARX GPU Monitor — restart failed",
                    $"Windows refused the restart (shutdown.exe exit code {p.ExitCode}). Restart manually.", ToolTipIcon.Error);
            }
        }
        catch (Exception ex)
        {
            _restarting = null;
            Log($"AUTO-RESTART failed: {ex.Message}");
            _tray?.ShowBalloonTip(15000, "SPARX GPU Monitor — restart failed",
                "Could not start shutdown.exe. Restart manually. See app.log.", ToolTipIcon.Error);
        }
    }

    private DateTimeOffset? ReadRestartMarker()
    {
        try
        {
            if (File.Exists(RestartMarkerPath) &&
                DateTimeOffset.TryParse(File.ReadAllText(RestartMarkerPath).Trim(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset t))
                return t;
        }
        catch
        {
            // unreadable marker: treat as "never"
        }

        return null;
    }

    internal static string FormatRemaining(TimeSpan t) =>
        $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void OnAnomalyRecovered(AnomalyEvent anomaly)
    {
        _logger.WriteAnomaly(anomaly, "recovered");
        _logger.AppLog($"ANOMALY recovered {anomaly.End:yyyy-MM-dd HH:mm:ss} " +
                       $"(duration {anomaly.DurationSeconds:0.#} s, min clock {anomaly.MinClockMhz:0.#} MHz)");

        SafeUiInvoke(() =>
        {
            _recentAnomalies.Add(anomaly);
            UpdateTrayIcon();
        });
    }

    private void OnPowerWarningStarted(PowerTelemetryEvent warning)
    {
        _logger.AppLog($"EARLY WARNING started {warning.Start:yyyy-MM-dd HH:mm:ss} " +
                       $"(power < {_powerWatch.DeadPowerW:0.#} W while util ≥ {_powerWatch.MinUtilizationPct:0}% and " +
                       $"clock ≥ {_powerWatch.MinClockMhz:0} MHz, sustained {_powerWatch.SustainedSeconds:0} s; " +
                       $"clock {warning.ClockMhzAtStart:0} MHz, temp {warning.TemperatureCAtStart:0.#} °C)");

        SafeUiInvoke(() =>
        {
            _tray?.ShowBalloonTip(
                15000,
                "SPARX GPU Monitor — early warning",
                $"Reported GPU power fell below {_powerWatch.DeadPowerW:0.#} W while the GPU is still fully loaded " +
                $"(since {warning.Start.ToLocalTime():HH:mm:ss}). On this machine a frequency limit has usually " +
                "followed within minutes to hours. Finish the current job, let the GPU idle, then shut down fully " +
                "and start again. This is an observation, not a diagnosis.",
                ToolTipIcon.Warning);
            UpdateTrayIcon();
            UpdateTrayTooltip();
        });
    }

    private void OnPowerWarningCleared(PowerTelemetryEvent warning)
    {
        _logger.AppLog($"EARLY WARNING cleared {warning.End:yyyy-MM-dd HH:mm:ss} " +
                       $"(power reading alive again under load after {warning.DurationSeconds:0} s)");
        SafeUiInvoke(() =>
        {
            UpdateTrayIcon();
            UpdateTrayTooltip();
        });
    }

    private void OnSystemResumed()
    {
        _logger.AppLog("system resume detected — restarting telemetry process");
        _monitor.Kick();
    }

    // --- user actions ----------------------------------------------------------

    private void TogglePause()
    {
        if (_monitor.IsPaused)
        {
            _monitor.Resume();
            _logger.AppLog("monitoring resumed");
        }
        else
        {
            AnomalyEvent? active = _detector.CurrentEpisode;
            if (active is not null)
            {
                AnomalyEvent ended = active with { End = DateTimeOffset.Now };
                _logger.WriteAnomaly(ended, "monitoring paused");
                _logger.AppLog($"ANOMALY ended by pause {ended.End:yyyy-MM-dd HH:mm:ss} " +
                               $"(duration {ended.DurationSeconds:0.#} s)");
                _recentAnomalies.Add(ended);
            }

            _detector.Reset();
            CancelAutoRestart("monitoring paused");
            if (_powerWatch.IsWarningActive)
                _logger.AppLog("EARLY WARNING state dropped by pause");
            _powerWatch.Reset();
            _monitor.Pause();
            _logger.AppLog("monitoring paused");
        }

        bool paused = _monitor.IsPaused;
        if (_pauseItem is not null) _pauseItem.Text = paused ? "Resume Monitoring" : "Pause Monitoring";
        _panel?.SetPauseButtonText(paused);
        SafeUiInvoke(() =>
        {
            UpdateTrayIcon();
            UpdateTrayTooltip();
        });
    }

    private void ShowSettings()
    {
        ShowPanel(); // the dialog is owned by the panel and hidden while that is minimized
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }

        _settingsForm = new SettingsForm(CloneSettings(_settings))
        {
            StartPosition = FormStartPosition.CenterScreen,
        };
        _settingsForm.SettingsSaved += ApplySettings;
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show(_panel);
    }

    /// <summary>Opens the window with all recorded measurements, or brings it to the front.</summary>
    private void ShowHistory()
    {
        if (_history is not null)
        {
            if (_history.WindowState == FormWindowState.Minimized) _history.WindowState = FormWindowState.Normal;
            _history.Activate();
            return;
        }

        // Not owned by the panel: minimizing the panel must not hide this window.
        _history = new HistoryForm(_logger.LogDirectory, _settings.ThresholdMhz) { TopMost = _settings.AlwaysOnTop };
        _history.FormClosed += (_, _) => _history = null;
        _history.Show();
    }

    private void ApplySettings(AppSettings newSettings)
    {
        bool startupChanged = newSettings.StartWithWindows != _settings.StartWithWindows;

        _settings.ThresholdMhz = newSettings.ThresholdMhz;
        _settings.MinUtilizationPct = newSettings.MinUtilizationPct;
        _settings.SustainedSeconds = newSettings.SustainedSeconds;
        _settings.AlwaysOnTop = newSettings.AlwaysOnTop;
        _settings.StartWithWindows = newSettings.StartWithWindows;
        _settings.AutoRestartOnAnomaly = newSettings.AutoRestartOnAnomaly;
        _settings.AutoRestartDelayMinutes = newSettings.AutoRestartDelayMinutes;
        SaveSettings();

        _detector.ThresholdMhz = _settings.ThresholdMhz;
        _detector.MinUtilizationPct = _settings.MinUtilizationPct;
        _detector.SustainedSeconds = _settings.SustainedSeconds;

        _restart.Enabled = _settings.AutoRestartOnAnomaly;
        _restart.ThresholdMhz = _settings.ThresholdMhz;
        _restart.MinUtilizationPct = _settings.MinUtilizationPct;
        if (!_drill) _restart.Delay = TimeSpan.FromMinutes(_settings.AutoRestartDelayMinutes); // a running countdown keeps its deadline
        if (!_restart.Enabled) CancelAutoRestart("turned off in Settings");

        if (_panel is not null)
        {
            _panel.TopMost = _settings.AlwaysOnTop;
            _panel.ChartThresholdMhz = _settings.ThresholdMhz;
            _panel.SetAlwaysOnTopChecked(_settings.AlwaysOnTop);
        }
        if (_history is not null)
        {
            _history.ThresholdMhz = _settings.ThresholdMhz;
            _history.TopMost = _settings.AlwaysOnTop;
        }

        if (startupChanged && !_drill)
        {
            bool ok = StartupManager.SetEnabled(_settings.StartWithWindows);
            _logger.AppLog($"start-with-Windows {(_settings.StartWithWindows ? "enabled" : "disabled")} " +
                           $"({(ok ? "ok" : "FAILED")})");
        }

        _logger.AppLog($"settings updated (threshold {_settings.ThresholdMhz:0} MHz, " +
                       $"util ≥ {_settings.MinUtilizationPct:0}%, sustained {_settings.SustainedSeconds:0} s, " +
                       $"automatic restart {(_settings.AutoRestartOnAnomaly ? $"on after {_settings.AutoRestartDelayMinutes:0.#} min" : "off")})");
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(_logger.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_logger.LogDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.AppLog($"open logs failed: {ex.Message}");
        }
    }

    private void ExitApp()
    {
        _logger.AppLog("exit requested");
        Application.Exit();
    }

    /// <summary>Tells other local programs (SPARX Projects on the phone, by way of sparx-sync) how things stand.</summary>
    private void WriteStatusFile(SystemSample system)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        StatusFile.Write(_logger.LogDirectory, StatusSnapshot.From(
            now, _monitor.LatestSample, system, _monitor.IsPaused, _detector.IsAnomalyActive, _powerWatch.IsWarningActive,
            _restart.Deadline ?? _restarting, _restart.IsHeld(now, _detector.IsAnomalyActive), _restarts));
    }

    // --- UI refresh ----------------------------------------------------------------

    private void RefreshUi()
    {
        // Tray-only idle (the common case): the panel is hidden, so skip all
        // snapshot work. The tray icon/tooltip and the chart buffer stay
        // current through the event path regardless of panel visibility.
        if (_panel is null || !_panel.Visible) return;

        GpuSample? sample = _monitor.LatestSample;
        var (commitUsed, commitLimit, _) = MemoryInfo.GetCommit();
        AnomalyEvent? last = _recentAnomalies.Count > 0 ? _recentAnomalies[^1] : null;

        _panel?.ApplySnapshot(new UiSnapshot(
            sample,
            _monitor.Status,
            _monitor.StatusDetail,
            _detector.IsAnomalyActive,
            _powerWatch.CurrentEpisode,
            last,
            commitUsed,
            commitLimit,
            _restart.Remaining(DateTimeOffset.Now),
            _restart.IsHeld(DateTimeOffset.Now, _detector.IsAnomalyActive)));
    }

    private void SafeUiInvoke(Action action)
    {
        try
        {
            if (_powerWindow.IsHandleCreated && !_powerWindow.IsDisposed)
                _powerWindow.BeginInvoke(action);
            else
                action(); // UI window not ready yet (early startup): run inline
        }
        catch
        {
            // UI thread is shutting down
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        ThresholdMhz = s.ThresholdMhz,
        MinUtilizationPct = s.MinUtilizationPct,
        SustainedSeconds = s.SustainedSeconds,
        AlwaysOnTop = s.AlwaysOnTop,
        StartWithWindows = s.StartWithWindows,
        AutoRestartOnAnomaly = s.AutoRestartOnAnomaly,
        AutoRestartDelayMinutes = s.AutoRestartDelayMinutes,
    };

    // --- shutdown -------------------------------------------------------------------

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _uiTimer?.Stop(); } catch { }
        _monitor.Dispose(); // cleanly terminates the nvidia-smi process
        _tray?.Dispose();
        TrayIconFactory.DestroyCurrent();
        try { _powerWindow.DisposeWindow(); } catch { }
        _panel?.Dispose();
        _systemMetrics.Dispose();
        _logger.AppLog("shutdown complete");
        _logger.Dispose();
    }
}
