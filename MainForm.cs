using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>Immutable UI state snapshot built by the controller on the UI thread.</summary>
public sealed record UiSnapshot(
    GpuSample? Sample,
    MonitorStatus Status,
    string? StatusDetail,
    bool AnomalyActive,
    PowerTelemetryEvent? PowerWarning,
    AnomalyEvent? LastAnomaly,
    double CommitUsedGiB,
    double CommitLimitGiB,
    TimeSpan? RestartIn = null,
    bool RestartHeld = false);

/// <summary>
/// The compact monitoring panel. Dark, tray-hosted: closing hides it.
///
/// Layout policy: rows are content-driven (AutoSize) except the charts, whose
/// design heights are scaled in OnScaled. The window height follows the content,
/// so nothing can clip and no space is wasted at any Windows display scaling.
/// </summary>
public sealed class MainForm : DpiScaledForm
{
    private const string Title = "SPARX GPU Monitor";

    private readonly AppController _controller;

    private TableLayoutPanel _root = null!;
    private DotPanel _statusDot = null!;
    private Label _statusText = null!;
    private Label _anomalyBadge = null!;
    private Label _uptime = null!;
    private TableLayoutPanel _restartBanner = null!;
    private Label _restartCountdown = null!;
    private Label _clockValue = null!;
    private HistoryChart _chart = null!;
    private MiniChart _temperatureChart = null!;
    private MiniChart _cpuChart = null!;
    private MiniChart _memoryChart = null!;
    private CheckBox _alwaysOnTop = null!;
    private Button _pauseButton = null!;
    private ContextMenuStrip? _restartMenu;
    private readonly ToolTip _toolTip = new();

    private readonly Dictionary<string, Label> _statValues = new();
    private readonly List<Label> _activityValues = new();
    private Label _activityCoverage = null!;
    private ActivityTimeline _activityTimeline = null!;
    private System.Windows.Forms.Timer _activityTimer = null!;
    private int _activityGeneration;
    private bool _suppressTopMostEvent;
    private readonly List<(RowStyle Row, float DesignHeight)> _fixedRows = new();
    private bool _recentered;

    public event Action? PauseRequested;
    public event Action? SettingsRequested;
    public event Action? OpenLogsRequested;
    public event Action? HistoryRequested;
    public event Action? CancelRestartRequested;
    public event Action<bool>? AlwaysOnTopChanged;

    public MainForm(AppController controller)
    {
        _controller = controller;

        // No built-in auto-scaling: DpiScaledForm scales the layout explicitly on
        // first show and on every WM_DPICHANGED (see that class for why the
        // built-in modes cannot be relied on for a form created hidden at start).
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9F);
        Text = Title;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        Icon = TrayIconFactory.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(400, 400); // height follows the content
        TopMost = _controller.Settings.AlwaysOnTop;

        BuildUi();
        NativeTitleBar.EnableDarkTitleBar(this);

        // The 24 h activity section is computed from the CSV telemetry in the
        // background; refresh it on show and once a minute while visible.
        _activityTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
        _activityTimer.Tick += (_, _) => RefreshActivityStats();
        VisibleChanged += (_, _) =>
        {
            if (Visible)
            {
                _activityTimer.Start();
                RefreshActivityStats();
            }
            else
            {
                _activityTimer.Stop();
            }
        };

        // Closing the panel hides it; the app keeps running in the tray. Exit and
        // Windows shutdown must go through.
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal double ChartThresholdMhz
    {
        set => _chart.ThresholdMhz = value;
    }

    public void SetAlwaysOnTopChecked(bool value)
    {
        _suppressTopMostEvent = true;
        _alwaysOnTop.Checked = value;
        _suppressTopMostEvent = false;
    }

    public void AppendChartPoint(DateTimeOffset timestamp, double? clockMhz, double? temperatureC, bool anomaly)
    {
        _temperatureChart.Add(timestamp, temperatureC, string.Empty);
        if (clockMhz is double mhz) _chart.AddPoint(timestamp, mhz, anomaly);
    }

    public void AppendSystemSample(SystemSample s)
    {
        _cpuChart.Add(s.Timestamp, s.CpuPct,
            (s.CpuTempC is double temp ? $"{temp:0} °C  " : "") +
            (s.CpuPct is double cpu ? $"{cpu:0} %" + (s.CpuGhz is double ghz ? $"  {ghz:0.00} GHz" : "") : "n/a"));
        _memoryChart.Add(s.Timestamp, s.MemoryPct,
            s.MemoryPct is double mem ? $"{mem:0} %  {s.MemoryUsedGiB:0.0} / {s.MemoryTotalGiB:0.0} GiB" : "n/a");
    }

    public void ClearChart()
    {
        _chart.ClearPoints();
        _temperatureChart.ClearPoints();
    }

    public void SetPauseButtonText(bool paused) =>
        _pauseButton.Text = paused ? "Resume" : "Pause";

    // --- GPU activity — last 24 hours -----------------------------------------

    /// <summary>
    /// Recomputes the rolling 24 h activity statistics from the CSV telemetry
    /// on a background thread. Only the newest computation is applied (a slow
    /// scan can never overwrite a newer result).
    /// </summary>
    private void RefreshActivityStats()
    {
        int generation = ++_activityGeneration;
        string logDirectory = _controller.LogDirectory;

        Task.Run(() =>
        {
            ActivitySummary? summary = null;
            try
            {
                DateTimeOffset now = DateTimeOffset.Now;
                summary = ActivityStats.ComputeRecent(logDirectory, now);
            }
            catch
            {
                // best-effort: keep showing the previous values
            }
            if (summary is null) return;
            ActivitySummary result = summary;

            try
            {
                if (IsDisposed || !IsHandleCreated) return; // refreshed again on show
                BeginInvoke(() =>
                {
                    if (generation == _activityGeneration && !IsDisposed)
                        ApplyActivitySummary(result);
                });
            }
            catch
            {
                // UI thread is shutting down
            }
        });
    }

    private void ApplyActivitySummary(ActivitySummary summary)
    {
        double windowSeconds = ActivityStats.WindowSeconds;
        string Format(double seconds) =>
            $"{FormatActivityDuration(seconds)} · {(seconds / windowSeconds * 100).ToString("0", CultureInfo.InvariantCulture)}%";
        _activityValues[0].Text = Format(summary.Above1000Seconds);
        _activityValues[1].Text = Format(summary.Above2000Seconds);
        _activityValues[2].Text = Format(summary.HighLoadSeconds);
        _activityCoverage.Text = "Monitored " + Format(summary.CoveredSeconds);
        _activityTimeline.SetSummary(summary);
    }

    private static string FormatActivityDuration(double seconds)
    {
        if (seconds < 0) seconds = 0;
        int minutes = (int)Math.Floor(seconds / 60);
        return $"{minutes / 60}h {minutes % 60}m";
    }

    public void ApplySnapshot(UiSnapshot snap)
    {
        GpuSample? s = snap.Sample;

        // --- status row -----------------------------------------------------
        bool prewarn = !snap.AnomalyActive && snap.PowerWarning is not null;

        _statusDot.DotColor = snap.AnomalyActive
            ? Theme.Red
            : prewarn ? Theme.Amber
            : snap.Status switch
            {
                MonitorStatus.Running => Theme.Green,
                MonitorStatus.Paused => Theme.Amber,
                MonitorStatus.Starting => Theme.Amber,
                _ => Theme.Red,
            };
        _statusDot.Invalidate();

        _statusText.Text = snap.AnomalyActive
            ? "Anomaly detected"
            : prewarn ? "Early warning"
            : snap.Status switch
            {
                MonitorStatus.Running => "Monitoring",
                MonitorStatus.Paused => "Paused",
                MonitorStatus.Starting => "Starting telemetry…",
                MonitorStatus.Unavailable => string.IsNullOrEmpty(snap.StatusDetail)
                    ? "Telemetry unavailable"
                    : $"Telemetry unavailable — {snap.StatusDetail}",
                _ => "Stopped",
            };
        _statusText.ForeColor = snap.AnomalyActive || snap.Status == MonitorStatus.Unavailable
            ? Theme.Red
            : prewarn ? Theme.Amber : Theme.Muted;

        // The badge replaces the status text, so uptime and the button always fit.
        _anomalyBadge.Text = snap.AnomalyActive ? "FREQUENCY LIMIT DETECTED" : "POWER READING LOST";
        _anomalyBadge.BackColor = snap.AnomalyActive ? Theme.Red : Theme.Amber;
        _anomalyBadge.ForeColor = snap.AnomalyActive ? Color.White : Color.Black;
        bool showBadge = snap.AnomalyActive || prewarn;
        _anomalyBadge.Visible = showBadge;
        _statusText.Visible = !showBadge;
        SetToolTip(_anomalyBadge, prewarn
            ? $"Early warning since {snap.PowerWarning!.Start.ToLocalTime():HH:mm:ss}: power reading lost under load"
            : "GPU clock is low under high load");
        SetToolTip(_statusText, snap.LastAnomaly is AnomalyEvent a
            ? $"{_statusText.Text}\nLast anomaly: {a.Start.ToLocalTime():HH:mm:ss} → {a.End?.ToString("HH:mm:ss") ?? "?"}" +
              $" ({a.DurationSeconds:0} s, min {a.MinClockMhz:0} MHz)"
            : _statusText.Text);

        // TickCount64 is what Task Manager shows as "Up time".
        _uptime.Text = "Uptime " + SystemMetrics.FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));

        // --- automatic restart countdown (title: also readable on the taskbar) ---
        if (snap.RestartIn is TimeSpan left)
        {
            string time = AppController.FormatRemaining(left);
            _restartCountdown.Text = snap.RestartHeld ? "Restart pending: waiting for GPU load" : $"Windows restarts in {time}";
            Text = snap.RestartHeld ? $"Restart pending: {Title}" : $"Restart in {time}: {Title}";
        }
        else
        {
            Text = Title;
        }
        _restartBanner.Visible = snap.RestartIn is not null;

        // --- headline clock --------------------------------------------------
        _clockValue.Text = s?.ClockGpuMhz is double mhz
            ? ((int)Math.Round(mhz)).ToString("0", CultureInfo.InvariantCulture)
            : "---";
        _clockValue.ForeColor = snap.AnomalyActive
            ? Theme.Red
            : s?.ClockGpuMhz is null ? Theme.Muted : Theme.Green;

        // --- statistics ------------------------------------------------------
        SetStat("util", s?.UtilizationGpuPct is double u ? $"{u:0} %" : "n/a");
        SetStat("temp", s?.TemperatureC is double t ? $"{t:0} °C" : "n/a");
        SetStat("power", s?.PowerDrawW is double p
            ? s.PowerLimitW is double pl ? $"{p:0} / {pl:0} W" : $"{p:0} W"
            : "n/a");
        SetStat("mem", s?.MemoryUsedMib is double mu && s.MemoryTotalMib is double mt
            ? $"{mu / 1024.0:0.0} / {mt / 1024.0:0.0} GiB"
            : "n/a");
        SetStat("pstate", s?.PerfState ?? "n/a");
        SetStat("commit", snap.CommitLimitGiB > 0
            ? $"{snap.CommitUsedGiB:0.0} / {snap.CommitLimitGiB:0.0} GiB"
            : "n/a");
    }

    private void SetStat(string key, string value) => _statValues[key].Text = value;

    /// <summary>Only on change: re-setting the same text makes an open tooltip flicker.</summary>
    private void SetToolTip(Control control, string text)
    {
        if (_toolTip.GetToolTip(control) != text) _toolTip.SetToolTip(control, text);
    }

    /// <summary>
    /// Called by DpiScaledForm after the layout was actually scaled. Table row
    /// styles and window position are not covered by the generic scale pass.
    /// </summary>
    protected override void OnScaled(float factor)
    {
        base.OnScaled(factor);
        foreach ((RowStyle row, float height) in _fixedRows) row.Height = height * factor;
        _root.PerformLayout();
        FitHeightToContent();
        if (!_recentered && IsHandleCreated)
        {
            _recentered = true;
            // Screen.WorkArea is absent from this SDK's reference assembly; Bounds
            // (full monitor rect) is sufficient for centering a compact dialog.
            Screen s = Screen.FromHandle(Handle);
            Location = new Point(
                s.Bounds.Left + (s.Bounds.Width - Width) / 2,
                s.Bounds.Top + (s.Bounds.Height - Height) / 2);
        }
    }

    /// <summary>The move loop ignores size changes, so fit the content once it is over.</summary>
    protected override void OnMoveEnded() => FitHeightToContent();

    private void FitHeightToContent()
    {
        if (_root.Height > 0 && ClientSize.Height != _root.Height)
            ClientSize = new Size(ClientSize.Width, _root.Height);
    }

    /// <summary>Drop-down with the last automatic restarts, newest first.</summary>
    internal ContextMenuStrip BuildRestartMenu(IReadOnlyList<DateTimeOffset> restarts)
    {
        var menu = new ContextMenuStrip
        {
            BackColor = Theme.Panel,
            ForeColor = Theme.Text,
            ShowImageMargin = false,
            Renderer = new ToolStripProfessionalRenderer(new Theme.MenuColors()),
        };
        menu.Items.Add(new ToolStripLabel("Last automatic restarts") { ForeColor = Theme.Muted });
        menu.Items.Add(new ToolStripSeparator());
        if (restarts.Count == 0) menu.Items.Add(new ToolStripLabel("None recorded") { ForeColor = Theme.Text });
        foreach (DateTimeOffset t in restarts)
        {
            TimeSpan ago = DateTimeOffset.Now - t;
            menu.Items.Add(new ToolStripLabel(
                $"{t.ToLocalTime().ToString("yyyy-MM-dd  HH:mm", CultureInfo.InvariantCulture)}   ({SystemMetrics.FormatUptime(ago)} ago)")
            {
                ForeColor = Theme.Text,
            });
        }
        return menu;
    }

    private void BuildUi()
    {
        _root = MakeGrid(100f);
        _root.Dock = DockStyle.Top;
        _root.SizeChanged += (_, _) => FitHeightToContent();
        Controls.Add(_root);

        // --- header: status (or anomaly badge), uptime, restart history ----------
        TableLayoutPanel header = MakeGrid(0f, 0f, 100f, 0f, 0f);
        header.BackColor = Theme.Panel;
        header.Padding = new Padding(12, 5, 12, 5);
        header.Margin = new Padding(0, 0, 0, 4);
        _statusDot = new DotPanel { Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 6, 0) };
        _anomalyBadge = MakeLabel("FREQUENCY LIMIT DETECTED", Color.White, 8.25f, bold: true);
        _anomalyBadge.BackColor = Theme.Red;
        _anomalyBadge.Padding = new Padding(4, 1, 4, 1);
        _anomalyBadge.Visible = false;
        _statusText = MakeLabel("Starting…", Theme.Muted, 9f);
        _statusText.AutoSize = false; // long "unavailable" details end in "…"; full text in the tooltip
        _statusText.AutoEllipsis = true;
        _statusText.TextAlign = ContentAlignment.MiddleLeft;
        _statusText.Dock = DockStyle.Fill;
        _uptime = MakeLabel("Uptime", Theme.Muted, 8.25f);
        _toolTip.SetToolTip(_uptime, "Time since Windows started");
        Button restartsButton = Theme.MakeCompactButton("Restarts");
        _toolTip.SetToolTip(restartsButton, $"Show the last {RestartHistory.MaxEntries} automatic restarts");
        restartsButton.Click += (_, _) =>
        {
            _restartMenu?.Dispose();
            _restartMenu = BuildRestartMenu(_controller.RecentAutoRestarts());
            _restartMenu.Show(restartsButton, new Point(restartsButton.Width, restartsButton.Height),
                ToolStripDropDownDirection.BelowLeft);
        };
        // Fixed height: switching between status text and badge must not move the panel.
        var headerRow = new RowStyle(SizeType.Absolute, 27f);
        _fixedRows.Add((headerRow, 27f));
        AddRow(header, headerRow, _statusDot, _anomalyBadge, _statusText, _uptime, restartsButton);
        AddRow(_root, header);

        // --- automatic restart countdown, only while one is running ----------------------
        _restartBanner = MakeGrid(100f, 0f);
        _restartBanner.BackColor = Color.FromArgb(150, 28, 28);
        _restartBanner.Padding = new Padding(12, 6, 12, 6);
        _restartBanner.Margin = new Padding(0, 0, 0, 4);
        _restartBanner.Visible = false;
        _restartCountdown = MakeLabel("Windows restarts", Color.White, 11f, bold: true);
        Button cancelRestart = Theme.MakeCompactButton("Cancel restart");
        cancelRestart.Click += (_, _) => CancelRestartRequested?.Invoke();
        AddRow(_restartBanner, _restartCountdown, cancelRestart);
        AddRow(_restartBanner, MakeLabel("Open apps are closed without saving.", Color.White, 8.25f));
        _restartBanner.SetRowSpan(cancelRestart, 2);
        AddRow(_root, _restartBanner);

        // --- headline: GPU clock, load, temperature, power --------------------------
        TableLayoutPanel headline = MakeGrid(0f, 100f, 0f, 0f, 0f);
        headline.Margin = new Padding(12, 0, 12, 2);
        _clockValue = MakeLabel("---", Theme.Green, 26f, bold: true);
        Label unit = MakeLabel("MHz", Theme.Muted, 10f);
        unit.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        unit.Margin = new Padding(0, 0, 0, 8);
        AddRow(headline, _clockValue, unit,
            MakeStat("util", "GPU load", 12f), MakeStat("temp", "Temp", 12f), MakeStat("power", "Power", 12f));
        AddRow(_root, headline);

        // --- 60 s GPU temperature, same time axis as the clock chart below ---------------
        _temperatureChart = new MiniChart("GPU temp, 40–100 °C", Theme.Orange, 40, 100, strip: true)
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(12, 0, 12, 3),
        };
        _toolTip.SetToolTip(_temperatureChart, "GPU temperature, last 60 seconds. Fixed scale: 40 to 100 °C.\nClick to see and zoom all measurements.");
        AddFixedRow(_root, 35f, _temperatureChart);

        // --- 60 s GPU clock history ------------------------------------------------------
        _chart = new HistoryChart
        {
            Dock = DockStyle.Fill,
            ThresholdMhz = _controller.Settings.ThresholdMhz,
            Margin = new Padding(12, 0, 12, 6),
        };
        _toolTip.SetToolTip(_chart, "GPU clock (MHz), last 60 seconds. Dashed line: anomaly threshold.\nClick to see and zoom all measurements.");
        AddFixedRow(_root, 72f, _chart);
        foreach (Control chart in new Control[] { _temperatureChart, _chart })
        {
            chart.Cursor = Cursors.Hand;
            chart.Click += (_, _) => HistoryRequested?.Invoke();
        }

        // --- CPU and memory history --------------------------------------------------------
        TableLayoutPanel system = MakeGrid(50f, 50f);
        system.AutoSize = false;
        system.Dock = DockStyle.Fill;
        system.Margin = new Padding(12, 0, 12, 6);
        system.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        _cpuChart = new MiniChart("CPU", Theme.Cyan) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 5, 0) };
        _toolTip.SetToolTip(_cpuChart, "CPU temperature (Windows thermal zone THRM), load and clock. Chart: load, last 60 seconds.");
        _memoryChart = new MiniChart("RAM", Theme.Blue) { Dock = DockStyle.Fill, Margin = new Padding(5, 0, 0, 0) };
        system.Controls.Add(_cpuChart, 0, 0);
        system.Controls.Add(_memoryChart, 1, 0);
        AddFixedRow(_root, 68f, system);

        // --- secondary GPU / memory values ---------------------------------------------------
        TableLayoutPanel details = MakeGrid(36f, 26f, 38f);
        details.Margin = new Padding(12, 0, 12, 6);
        AddRow(details, MakeStat("mem", "GPU memory", 8.25f), MakeStat("pstate", "P-state", 8.25f),
            MakeStat("commit", "Windows commit", 8.25f));
        AddRow(_root, details);

        // --- GPU activity, last 24 hours -------------------------------------------------------
        TableLayoutPanel activityHeader = MakeGrid(100f, 0f);
        activityHeader.Margin = new Padding(12, 0, 12, 2);
        activityHeader.Padding = new Padding(0, 5, 0, 0);
        activityHeader.Paint += (_, e) =>
        {
            using Pen pen = new(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, activityHeader.Width, 0);
        };
        _activityCoverage = MakeLabel("Monitored —", Theme.Muted, 8.25f);
        _activityCoverage.Anchor = AnchorStyles.Right;
        AddRow(activityHeader, MakeLabel("GPU activity, last 24 h", Theme.Text, 8.25f, bold: true), _activityCoverage);
        AddRow(_root, activityHeader);

        TableLayoutPanel activity = MakeGrid(36f, 34f, 30f);
        activity.Margin = new Padding(12, 0, 12, 3);
        var cells = new List<Control>();
        foreach (string caption in new[] { "> 1000 MHz", "> 2000 MHz", "Load ≥ 80%" })
        {
            Control cell = MakeStatCell(caption, 8.25f, out Label value);
            _activityValues.Add(value);
            cells.Add(cell);
        }
        AddRow(activity, cells.ToArray());
        AddRow(_root, activity);

        _activityTimeline = new ActivityTimeline { Dock = DockStyle.Fill, Margin = new Padding(12, 0, 12, 4) };
        _toolTip.SetToolTip(_activityTimeline, "Green: share of time above 1000 MHz. Amber: share of time at ≥ 80% load.");
        AddFixedRow(_root, 36f, _activityTimeline);

        // --- footer: one compact row --------------------------------------------------------------
        TableLayoutPanel footer = MakeGrid(100f, 0f, 0f, 0f);
        footer.Margin = new Padding(12, 0, 12, 8);
        _alwaysOnTop = new CheckBox
        {
            AutoSize = true,
            Text = "Always on top",
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = Theme.Text,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0),
            Checked = _controller.Settings.AlwaysOnTop,
        };
        _alwaysOnTop.CheckedChanged += (_, _) =>
        {
            if (!_suppressTopMostEvent) AlwaysOnTopChanged?.Invoke(_alwaysOnTop.Checked);
        };
        _pauseButton = Theme.MakeCompactButton("Pause");
        _pauseButton.Click += (_, _) => PauseRequested?.Invoke();
        Button settingsButton = Theme.MakeCompactButton("Settings…");
        settingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        Button logsButton = Theme.MakeCompactButton("Open logs");
        logsButton.Click += (_, _) => OpenLogsRequested?.Invoke();
        AddRow(footer, _alwaysOnTop, _pauseButton, settingsButton, logsButton);
        AddRow(_root, footer);
    }

    // --- layout helpers -----------------------------------------------------------------

    /// <summary>Full-width auto-height grid. Column widths in percent; 0 = size to content.</summary>
    private static TableLayoutPanel MakeGrid(params float[] columns)
    {
        var grid = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            ColumnCount = columns.Length,
            BackColor = Theme.Back,
            Margin = new Padding(0),
        };
        foreach (float c in columns)
            grid.ColumnStyles.Add(c > 0 ? new ColumnStyle(SizeType.Percent, c) : new ColumnStyle(SizeType.AutoSize));
        return grid;
    }

    private static void AddRow(TableLayoutPanel grid, params Control[] cells) =>
        AddRow(grid, new RowStyle(SizeType.AutoSize), cells);

    /// <summary>Row with a design height (96 DPI) that OnScaled multiplies by the display scale.</summary>
    private void AddFixedRow(TableLayoutPanel grid, float designHeight, Control cell)
    {
        var style = new RowStyle(SizeType.Absolute, designHeight);
        _fixedRows.Add((style, designHeight));
        AddRow(grid, style, cell);
    }

    private static void AddRow(TableLayoutPanel grid, RowStyle style, params Control[] cells)
    {
        int row = grid.RowStyles.Count;
        grid.RowStyles.Add(style);
        grid.RowCount = row + 1;
        for (int column = 0; column < cells.Length; column++) grid.Controls.Add(cells[column], column, row);
    }

    private static Label MakeLabel(string text, Color color, float size, bool bold = false) => new()
    {
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Text = text,
        ForeColor = color,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
        Margin = new Padding(0),
    };

    private Control MakeStat(string key, string caption, float valueSize)
    {
        Control cell = MakeStatCell(caption, valueSize, out Label value);
        _statValues[key] = value;
        return cell;
    }

    /// <summary>Small muted caption above a bold value.</summary>
    private static Control MakeStatCell(string caption, float valueSize, out Label value)
    {
        TableLayoutPanel cell = MakeGrid(0f);
        cell.Anchor = AnchorStyles.Left;
        if (valueSize > 9f) cell.Margin = new Padding(14, 0, 0, 0); // headline columns size to content
        value = MakeLabel("n/a", Theme.Text, valueSize, bold: true);
        AddRow(cell, MakeLabel(caption, Theme.Muted, 8f));
        AddRow(cell, value);
        return cell;
    }

    /// <summary>Small circular status indicator.</summary>
    private sealed class DotPanel : Panel
    {
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal Color DotColor { get; set; } = Theme.Green;

        public DotPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.Panel;
            Size = new Size(12, 12);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using Brush brush = new SolidBrush(DotColor);
            e.Graphics.FillEllipse(brush, 1, 1, Width - 2, Height - 2);
        }
    }
}
