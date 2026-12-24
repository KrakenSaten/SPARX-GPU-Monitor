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
    double CommitLimitGiB);

/// <summary>
/// The compact monitoring panel. Dark, tray-hosted, no taskbar entry.
///
/// Layout policy: every row is content-driven (AutoSize TableLayoutPanel rows,
/// AutoSize labels and AutoSize buttons) with a single Percent spacer row above
/// the footer, so nothing can clip at any Windows display scaling level. The
/// clock and its MHz unit share one band, so they can never overlap the chart.
/// </summary>
public sealed class MainForm : DpiScaledForm
{
    private readonly AppController _controller;

    private DotPanel _statusDot = null!;
    private Label _statusText = null!;
    private Label _anomalyBadge = null!;
    private Label _clockValue = null!;
    private Label _unitLabel = null!;
    private HistoryChart _chart = null!;
    private Label _gpuName = null!;
    private Label _anomalySummary = null!;
    private CheckBox _alwaysOnTop = null!;
    private Button _pauseButton = null!;

    private readonly Dictionary<string, Label> _statValues = new();
    private readonly List<(Label Time, Label Percent)> _activityRows = new();
    private ActivityTimeline _activityTimeline = null!;
    private System.Windows.Forms.Timer _activityTimer = null!;
    private RowStyle _activityTimelineRow = null!;
    private int _activityGeneration;
    private bool _suppressTopMostEvent;
    private RowStyle _chartRow = null!;
    private bool _recentered;

    public event Action? PauseRequested;
    public event Action? SettingsRequested;
    public event Action? OpenLogsRequested;
    public event Action<bool>? AlwaysOnTopChanged;

    public MainForm(AppController controller)
    {
        _controller = controller;

        // No built-in auto-scaling: DpiScaledForm scales the layout explicitly on
        // first show and on every WM_DPICHANGED (see that class for why the
        // built-in modes cannot be relied on for a form created hidden at start).
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9F);
        Text = "SPARX GPU Monitor";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(400, 680);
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

        Load += (_, _) => UpdateWrapWidths();
        SizeChanged += (_, _) => UpdateWrapWidths();

        // Closing the panel hides it; the app keeps running in the tray.
        FormClosing += (_, e) =>
        {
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

    public void AppendChartPoint(DateTimeOffset timestamp, double? clockMhz, bool anomaly)
    {
        if (clockMhz is double mhz) _chart.AddPoint(timestamp, mhz, anomaly);
    }

    public void ClearChart() => _chart.ClearPoints();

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
        double[] values =
        {
            summary.Above1000Seconds,
            summary.Above2000Seconds,
            summary.HighLoadSeconds,
            summary.CoveredSeconds,
        };
        for (int i = 0; i < _activityRows.Count && i < values.Length; i++)
        {
            _activityRows[i].Time.Text = FormatActivityDuration(values[i]);
            _activityRows[i].Percent.Text =
                (values[i] / windowSeconds * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }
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
            : prewarn ? $"Early warning since {snap.PowerWarning!.Start.ToLocalTime():HH:mm:ss} — power reading lost under load"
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

        // The badge lives in the header grid (Anchor=Right): no manual placement.
        _anomalyBadge.Text = snap.AnomalyActive ? "FREQUENCY LIMIT DETECTED" : "EARLY WARNING";
        _anomalyBadge.BackColor = snap.AnomalyActive ? Theme.Red : Theme.Amber;
        _anomalyBadge.ForeColor = snap.AnomalyActive ? Color.White : Color.Black;
        _anomalyBadge.Visible = snap.AnomalyActive || prewarn;

        // --- headline clock --------------------------------------------------
        // Clock and MHz unit share one AutoSize band; the unit is bottom-aligned
        // next to the digits, so neither can overlap the chart below.
        _clockValue.Text = s?.ClockGpuMhz is double mhz
            ? ((int)Math.Round(mhz)).ToString("0", CultureInfo.InvariantCulture)
            : "---";
        _clockValue.ForeColor = snap.AnomalyActive
            ? Theme.Red
            : s?.ClockGpuMhz is null ? Theme.Muted : Theme.Green;

        // --- statistics ------------------------------------------------------
        SetStat("util", s?.UtilizationGpuPct is double u ? $"{u:0.#} %" : "n/a");
        SetStat("temp", s?.TemperatureC is double t ? $"{t:0.#} °C" : "n/a");
        SetStat("power", s?.PowerDrawW is double p
            ? s.PowerLimitW is double pl ? $"{p:0.#} W / {pl:0} W limit" : $"{p:0.#} W"
            : "n/a");
        SetStat("mem", s?.MemoryUsedMib is double mu && s.MemoryTotalMib is double mt
            ? $"{mu / 1024.0:0.0} / {mt / 1024.0:0.0} GiB"
            : "n/a");
        SetStat("pstate", s?.PerfState ?? "n/a");
        SetStat("commit", snap.CommitLimitGiB > 0
            ? $"{snap.CommitUsedGiB:0.0} / {snap.CommitLimitGiB:0.0} GiB"
            : "n/a");

        _gpuName.Text = s?.GpuName ?? string.Empty;

        _anomalySummary.Text = snap.LastAnomaly is AnomalyEvent a
            ? $"Last anomaly: {a.Start.ToLocalTime():HH:mm:ss} → {(a.End?.ToString("HH:mm:ss") ?? "?")}" +
              $" ({a.DurationSeconds:0} s, min {a.MinClockMhz:0} MHz)"
            : "No anomalies recorded.";
    }

    private void SetStat(string key, string value) => _statValues[key].Text = value;

    private void UpdateWrapWidths()
    {
        int width = Math.Max(160, ClientSize.Width - 32);
        _gpuName.MaximumSize = new Size(width, 0);
        _anomalySummary.MaximumSize = new Size(width, 0);
    }

    /// <summary>
    /// Called by DpiScaledForm after the layout was actually scaled. Table row
    /// styles and window position are not covered by the generic scale pass.
    /// </summary>
    protected override void OnScaled(float factor)
    {
        base.OnScaled(factor);
        _chartRow.Height = 96f * factor; // design band height x DPI factor
        _activityTimelineRow.Height = 36f * factor;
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

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            BackColor = Theme.Back,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        Controls.Add(root);

        // --- row 0: header (status dot, status text, anomaly badge) -----------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var header = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Theme.Panel,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Paint += (_, e) =>
        {
            using Pen pen = new(Theme.Border);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        _statusDot = new DotPanel
        {
            Margin = new Padding(14, 10, 8, 10),
            Anchor = AnchorStyles.Left,
        };
        _statusText = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = Theme.Muted,
            Text = "Starting…",
            BackColor = Theme.Panel,
            Margin = new Padding(0, 10, 8, 10),
        };
        _anomalyBadge = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Text = "FREQUENCY LIMIT DETECTED",
            Font = new Font("Segoe UI", 8.25f, FontStyle.Bold),
            BackColor = Theme.Red,
            ForeColor = Color.White,
            Padding = new Padding(8, 3, 8, 3),
            Margin = new Padding(0, 8, 14, 8),
            Visible = false,
        };
        header.Controls.Add(_statusDot, 0, 0);
        header.Controls.Add(_statusText, 1, 0);
        header.Controls.Add(_anomalyBadge, 2, 0);
        root.Controls.Add(header, 0, 0);

        // --- row 1: headline clock + MHz unit (one band, no overlap) ----------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var clockRow = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 0),
        };
        clockRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        clockRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        clockRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _clockValue = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 40f, FontStyle.Bold),
            ForeColor = Theme.Green,
            Text = "---",
            BackColor = Theme.Back,
            Margin = new Padding(0),
        };
        _unitLabel = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 12f),
            ForeColor = Theme.Muted,
            Text = "MHz",
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
            BackColor = Theme.Back,
            Margin = new Padding(6, 0, 0, 12),
        };
        clockRow.Controls.Add(_clockValue, 0, 0);
        clockRow.Controls.Add(_unitLabel, 1, 0);
        root.Controls.Add(clockRow, 0, 1);

        // --- row 2: caption ---------------------------------------------------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = Theme.Muted,
            Text = "GPU graphics clock",
            BackColor = Theme.Back,
            Margin = new Padding(18, 0, 0, 8),
        }, 0, 2);

        // --- row 3: 60 s history chart (fixed design band) ---------------------
        _chartRow = new RowStyle(SizeType.Absolute, 96f); // scaled in OnScaled
        root.RowStyles.Add(_chartRow);
        var chartHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Back,
            Padding = new Padding(16, 0, 16, 12),
        };
        _chart = new HistoryChart
        {
            Dock = DockStyle.Fill,
            ThresholdMhz = _controller.Settings.ThresholdMhz,
        };
        chartHost.Controls.Add(_chart);
        root.Controls.Add(chartHost, 0, 3);

        // --- row 4: GPU name ----------------------------------------------------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _gpuName = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = Theme.Muted,
            BackColor = Theme.Back,
            Margin = new Padding(16, 2, 16, 0),
            Text = string.Empty,
        };
        root.Controls.Add(_gpuName, 0, 4);

        // --- row 5: anomaly summary ----------------------------------------------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _anomalySummary = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = Theme.Muted,
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 6),
            Text = "No anomalies recorded.",
        };
        root.Controls.Add(_anomalySummary, 0, 5);

        // --- row 6: statistics grid -------------------------------------------------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var stats = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            BackColor = Theme.Back,
        };
        stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));
        stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));

        (string Key, string Label)[] rows =
        {
            ("util", "GPU utilization"),
            ("temp", "Temperature"),
            ("power", "Power"),
            ("mem", "GPU memory"),
            ("pstate", "Performance state"),
            ("commit", "Windows commit"),
        };
        // Explicit cell placement via SetColumn/SetRow (the unambiguous API):
        // Controls.Add(control, column, row) laid multi-row cells out unpredictably.
        int rowIndex = 0;
        foreach ((string key, string label) in rows)
        {
            stats.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var labelControl = new Label
            {
                AutoSize = true,
                ForeColor = Theme.Muted,
                Text = label,
                Margin = new Padding(16, 2, 0, 2),
            };
            stats.Controls.Add(labelControl);
            stats.SetColumn(labelControl, 0);
            stats.SetRow(labelControl, rowIndex);

            var value = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Text = "n/a",
                Margin = new Padding(0, 2, 16, 2),
            };
            _statValues[key] = value;
            stats.Controls.Add(value);
            stats.SetColumn(value, 1);
            stats.SetRow(value, rowIndex);

            rowIndex++;
        }
        root.Controls.Add(stats, 0, 6);

        // --- row 7: GPU activity — last 24 hours ----------------------------------
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var activity = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Theme.Back,
            Margin = new Padding(0, 8, 0, 0),
        };
        activity.Paint += (_, e) =>
        {
            using Pen pen = new(Theme.Border);
            e.Graphics.DrawLine(pen, 16, 0, activity.Width - 16, 0); // top separator
        };
        activity.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // header
        activity.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // stat rows
        _activityTimelineRow = new RowStyle(SizeType.Absolute, 36f); // scaled in OnScaled
        activity.RowStyles.Add(_activityTimelineRow);

        var activityHeader = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = Theme.Text,
            Text = "GPU ACTIVITY — LAST 24 HOURS",
            BackColor = Theme.Back,
            Margin = new Padding(16, 8, 0, 2),
        };
        activity.Controls.Add(activityHeader);
        activity.SetColumn(activityHeader, 0);
        activity.SetRow(activityHeader, 0);

        var activityGrid = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            BackColor = Theme.Back,
        };
        activityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52f));
        activityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24f));
        activityGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24f));

        foreach (string rowLabel in new[]
        {
            "Clock > 1000 MHz",
            "Clock > 2000 MHz",
            "GPU load ≥ 80%",
            "Monitoring coverage",
        })
        {
            activityGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            int row = activityGrid.RowStyles.Count - 1;

            var labelControl = new Label
            {
                AutoSize = true,
                ForeColor = Theme.Muted,
                Text = rowLabel,
                Margin = new Padding(16, 1, 0, 1),
            };
            activityGrid.Controls.Add(labelControl);
            activityGrid.SetColumn(labelControl, 0);
            activityGrid.SetRow(labelControl, row);

            var timeValue = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Text = "—",
                Margin = new Padding(0, 1, 14, 1),
            };
            activityGrid.Controls.Add(timeValue);
            activityGrid.SetColumn(timeValue, 1);
            activityGrid.SetRow(timeValue, row);

            var percentValue = new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Text = "—",
                Margin = new Padding(0, 1, 16, 1),
            };
            activityGrid.Controls.Add(percentValue);
            activityGrid.SetColumn(percentValue, 2);
            activityGrid.SetRow(percentValue, row);

            _activityRows.Add((timeValue, percentValue));
        }
        activity.Controls.Add(activityGrid);
        activity.SetColumn(activityGrid, 0);
        activity.SetRow(activityGrid, 1);

        var timelineHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Back,
            Padding = new Padding(16, 2, 16, 6),
            Margin = new Padding(0),
        };
        _activityTimeline = new ActivityTimeline { Dock = DockStyle.Fill };
        timelineHost.Controls.Add(_activityTimeline);
        activity.Controls.Add(timelineHost);
        activity.SetColumn(timelineHost, 0);
        activity.SetRow(timelineHost, 2);

        root.Controls.Add(activity, 0, 7);

        // --- row 8: spacer (Percent) — keeps the footer always visible ------------
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        // --- row 9: footer — two rows with percent columns -----------------------
        // One row of checkbox + 3 buttons needs ~540 px at design scale and clips
        // in the 400 px panel. Two rows with 50/50 percent columns always fit:
        // column widths are relative to the container, so the fit is preserved at
        // every DPI scale. Row 0: checkbox left, Pause right. Row 1: Settings and
        // Open logs, spanning both halves, right-aligned.
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var footer = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Theme.Back,
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _alwaysOnTop = new CheckBox
        {
            AutoSize = true,
            Text = "Always on top",
            ForeColor = Theme.Text,
            BackColor = Theme.Back,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(16, 6, 0, 2),
        };
        _alwaysOnTop.Checked = _controller.Settings.AlwaysOnTop;
        _alwaysOnTop.CheckedChanged += (_, _) =>
        {
            if (!_suppressTopMostEvent) AlwaysOnTopChanged?.Invoke(_alwaysOnTop.Checked);
        };
        footer.Controls.Add(_alwaysOnTop);
        footer.SetColumn(_alwaysOnTop, 0);
        footer.SetRow(_alwaysOnTop, 0);

        _pauseButton = Theme.MakeButton("Pause");
        _pauseButton.Anchor = AnchorStyles.Right; // right-align within the right half
        _pauseButton.Margin = new Padding(0, 6, 16, 2);
        _pauseButton.Click += (_, _) => PauseRequested?.Invoke();
        footer.Controls.Add(_pauseButton);
        footer.SetColumn(_pauseButton, 1);
        footer.SetRow(_pauseButton, 0);

        var buttonRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, // FlowDirection defaults to LeftRight (horizontal)
            Anchor = AnchorStyles.Right,
            BackColor = Theme.Back,
            Margin = new Padding(0, 2, 16, 12),
        };
        var settingsButton = Theme.MakeButton("Settings…");
        settingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        var logsButton = Theme.MakeButton("Open logs");
        logsButton.Margin = new Padding(0); // last button: no trailing gap
        logsButton.Click += (_, _) => OpenLogsRequested?.Invoke();
        buttonRow.Controls.Add(settingsButton);
        buttonRow.Controls.Add(logsButton);
        footer.Controls.Add(buttonRow);
        footer.SetColumn(buttonRow, 0);
        footer.SetRow(buttonRow, 1);
        footer.SetColumnSpan(buttonRow, 2);

        root.Controls.Add(footer, 0, 9);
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
