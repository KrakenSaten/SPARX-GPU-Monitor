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

    private NotifyIcon? _tray;
    private MainForm? _panel;
    private SettingsForm? _settingsForm;
    private ContextMenuStrip? _menu;
    private ToolStripMenuItem? _pauseItem;
    private System.Windows.Forms.Timer? _uiTimer;

    private readonly List<AnomalyEvent> _recentAnomalies = new(); // UI thread only
    private (int Clock, bool Anomaly, bool Warning, bool Paused, bool HasData)? _iconKey;
    private MonitorStatus _lastLoggedStatus = MonitorStatus.Stopped;
    private bool _disposed;

    public AppSettings Settings => _settings;

    /// <summary>Log directory, used by the panel's rolling 24 h activity computation.</summary>
    internal string LogDirectory => _logger.LogDirectory;

    public AppController()
    {
        _settings = AppSettings.Load();
        _logger = new TelemetryLogger();
        _detector = new AnomalyDetector
        {
            ThresholdMhz = _settings.ThresholdMhz,
            MinUtilizationPct = _settings.MinUtilizationPct,
            SustainedSeconds = _settings.SustainedSeconds,
        };
        _monitor = new NvSmiMonitor();
        _powerWindow = new PowerBroadcastWindow();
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
        _panel.AlwaysOnTopChanged += value =>
        {
            _settings.AlwaysOnTop = value;
            _settings.Save();
            _panel.TopMost = value;
        };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();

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

        settingsItem.Click += (_, _) => ShowSettings();
        showItem.Click += (_, _) => ShowPanel();
        _pauseItem.Click += (_, _) => TogglePause();
        logsItem.Click += (_, _) => OpenLogs();
        exitItem.Click += (_, _) => ExitApp();

        _menu.Items.AddRange(new ToolStripItem[]
        {
            settingsItem, showItem, _pauseItem, logsItem, new ToolStripSeparator(), exitItem,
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
        _logger.WriteTelemetry(sample, _detector.IsAnomalyActive ? "ANOMALY" : powerWarning ? "PREWARN" : "OK");

        SafeUiInvoke(() => _panel?.AppendChartPoint(sample.Timestamp, sample.ClockGpuMhz, qualifies));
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
        });
    }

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
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }

        ShowPanel();
        _settingsForm = new SettingsForm(CloneSettings(_settings))
        {
            StartPosition = FormStartPosition.CenterScreen,
        };
        _settingsForm.SettingsSaved += ApplySettings;
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show(_panel);
    }

    private void ApplySettings(AppSettings newSettings)
    {
        bool startupChanged = newSettings.StartWithWindows != _settings.StartWithWindows;

        _settings.ThresholdMhz = newSettings.ThresholdMhz;
        _settings.MinUtilizationPct = newSettings.MinUtilizationPct;
        _settings.SustainedSeconds = newSettings.SustainedSeconds;
        _settings.AlwaysOnTop = newSettings.AlwaysOnTop;
        _settings.StartWithWindows = newSettings.StartWithWindows;
        _settings.Save();

        _detector.ThresholdMhz = _settings.ThresholdMhz;
        _detector.MinUtilizationPct = _settings.MinUtilizationPct;
        _detector.SustainedSeconds = _settings.SustainedSeconds;

        if (_panel is not null)
        {
            _panel.TopMost = _settings.AlwaysOnTop;
            _panel.ChartThresholdMhz = _settings.ThresholdMhz;
            _panel.SetAlwaysOnTopChecked(_settings.AlwaysOnTop);
        }

        if (startupChanged)
        {
            bool ok = StartupManager.SetEnabled(_settings.StartWithWindows);
            _logger.AppLog($"start-with-Windows {(_settings.StartWithWindows ? "enabled" : "disabled")} " +
                           $"({(ok ? "ok" : "FAILED")})");
        }

        _logger.AppLog($"settings updated (threshold {_settings.ThresholdMhz:0} MHz, " +
                       $"util ≥ {_settings.MinUtilizationPct:0}%, sustained {_settings.SustainedSeconds:0} s)");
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
            commitLimit));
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
        _logger.AppLog("shutdown complete");
        _logger.Dispose();
    }
}
