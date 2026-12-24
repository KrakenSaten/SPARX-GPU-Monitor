using System.Drawing;
using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>
/// Compact dark settings dialog. Edits a clone of the current settings; on OK
/// the validated result is raised via SettingsSaved and persisted by the
/// controller. Content-driven AutoSize layout: nothing clips at any scaling.
/// </summary>
public sealed class SettingsForm : DpiScaledForm
{
    private readonly TextBox _threshold = null!;
    private readonly TextBox _utilization = null!;
    private readonly TextBox _sustained = null!;
    private readonly CheckBox _alwaysOnTop = null!;
    private readonly CheckBox _startWithWindows = null!;
    private readonly CheckBox _autoRestart = null!;
    private readonly TextBox _autoRestartDelay = null!;
    private readonly Label _error = null!;

    public event Action<AppSettings>? SettingsSaved;

    public SettingsForm(AppSettings current)
    {
        // Explicit DPI scaling via DpiScaledForm — see MainForm for rationale.
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9F);
        Text = "Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(360, 450);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            BackColor = Theme.Back,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        Controls.Add(root);

        int row = 0;
        void AddAutoSizeRow() => root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddAutoSizeRow();
        _threshold = MakeTextBox(current.ThresholdMhz.ToString("0.#", CultureInfo.CurrentCulture));
        root.Controls.Add(MakeFieldRow("Anomaly threshold (MHz)", _threshold), 0, row++);

        AddAutoSizeRow();
        _utilization = MakeTextBox(current.MinUtilizationPct.ToString("0.#", CultureInfo.CurrentCulture));
        root.Controls.Add(MakeFieldRow("Minimum GPU utilization (%)", _utilization), 0, row++);

        AddAutoSizeRow();
        _sustained = MakeTextBox(current.SustainedSeconds.ToString("0.#", CultureInfo.CurrentCulture));
        root.Controls.Add(MakeFieldRow("Sustained for (seconds)", _sustained), 0, row++);

        AddAutoSizeRow();
        var hint = new Label
        {
            AutoSize = true,
            ForeColor = Theme.Muted,
            Font = new Font("Segoe UI", 8.25f),
            BackColor = Theme.Back,
            Margin = new Padding(16, 6, 16, 10),
            Text = "Alert when the GPU clock stays at or below the threshold while utilization is at or above the minimum, for the sustained duration. Idle clocks can never trigger an alert.",
        };
        root.Controls.Add(hint, 0, row++);

        AddAutoSizeRow();
        _alwaysOnTop = new CheckBox
        {
            AutoSize = true,
            Text = "Always on top",
            ForeColor = Theme.Text,
            BackColor = Theme.Back,
            Checked = current.AlwaysOnTop,
            Margin = new Padding(16, 4, 0, 4),
        };
        root.Controls.Add(_alwaysOnTop, 0, row++);

        AddAutoSizeRow();
        _startWithWindows = new CheckBox
        {
            AutoSize = true,
            Text = "Start with Windows",
            ForeColor = Theme.Text,
            BackColor = Theme.Back,
            Checked = current.StartWithWindows,
            Margin = new Padding(16, 4, 0, 4),
        };
        root.Controls.Add(_startWithWindows, 0, row++);

        AddAutoSizeRow();
        _autoRestart = new CheckBox
        {
            AutoSize = true,
            Text = "Restart Windows automatically after an anomaly",
            ForeColor = Theme.Text,
            BackColor = Theme.Back,
            Checked = current.AutoRestartOnAnomaly,
            Margin = new Padding(16, 10, 0, 4),
        };
        root.Controls.Add(_autoRestart, 0, row++);

        AddAutoSizeRow();
        _autoRestartDelay = MakeTextBox(current.AutoRestartDelayMinutes.ToString("0.#", CultureInfo.CurrentCulture));
        _autoRestartDelay.Enabled = _autoRestart.Checked;
        _autoRestart.CheckedChanged += (_, _) => _autoRestartDelay.Enabled = _autoRestart.Checked;
        root.Controls.Add(MakeFieldRow("Restart after (minutes)", _autoRestartDelay), 0, row++);

        AddAutoSizeRow();
        var restartHint = new Label
        {
            AutoSize = true,
            ForeColor = Theme.Muted,
            Font = new Font("Segoe UI", 8.25f),
            BackColor = Theme.Back,
            Margin = new Padding(16, 6, 16, 6),
            Text = "Starts a countdown when an anomaly begins; apps are closed without saving when it ends. " +
                   "Cancel it from the tray menu. At most one automatic restart per hour.",
        };
        root.Controls.Add(restartHint, 0, row++);

        AddAutoSizeRow();
        _error = new Label
        {
            AutoSize = true,
            ForeColor = Theme.Red,
            Font = new Font("Segoe UI", 8.25f),
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 4),
            Text = string.Empty,
        };
        root.Controls.Add(_error, 0, row++);

        // Spacer keeps the buttons pinned to the bottom at any content height.
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var buttonRow = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Theme.Back,
        };
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var okButton = Theme.MakeButton("OK");
        okButton.Margin = new Padding(8, 8, 8, 14);
        okButton.Click += (_, _) => TrySave();
        var cancelButton = Theme.MakeButton("Cancel");
        cancelButton.Margin = new Padding(0, 8, 16, 14);
        cancelButton.Click += (_, _) => Close();
        // SetColumn/SetRow: unambiguous cell placement (see MainForm stats grid).
        buttonRow.Controls.Add(okButton);
        buttonRow.SetColumn(okButton, 1);
        buttonRow.SetRow(okButton, 0);
        buttonRow.Controls.Add(cancelButton);
        buttonRow.SetColumn(cancelButton, 2);
        buttonRow.SetRow(cancelButton, 0);
        root.Controls.Add(buttonRow, 0, row + 1);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        void UpdateWrapWidths()
        {
            int width = Math.Max(200, ClientSize.Width - 32);
            hint.MaximumSize = new Size(width, 0);
            restartHint.MaximumSize = new Size(width, 0);
            _error.MaximumSize = new Size(width, 0);
        }

        Load += (_, _) => UpdateWrapWidths();
        SizeChanged += (_, _) => UpdateWrapWidths();

        NativeTitleBar.EnableDarkTitleBar(this);
    }

    private static FlowLayoutPanel MakeFieldRow(string label, TextBox box)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, // FlowDirection defaults to LeftRight (horizontal)
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 0),
        };
        row.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = Theme.Muted,
            Text = label,
            Margin = new Padding(0, 6, 10, 0),
        });
        row.Controls.Add(box);
        return row;
    }

    private static TextBox MakeTextBox(string text) => new()
    {
        Text = text,
        Width = 100,
        BackColor = Theme.Panel,
        ForeColor = Theme.Text,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI", 9f),
        Margin = new Padding(0, 2, 0, 2),
    };

    private void TrySave()
    {
        _error.Text = string.Empty;

        if (!TryParseDouble(_threshold.Text, out double threshold) ||
            !TryParseDouble(_utilization.Text, out double utilization) ||
            !TryParseDouble(_sustained.Text, out double sustained) ||
            !TryParseDouble(_autoRestartDelay.Text, out double restartDelay))
        {
            _error.Text = "Enter valid numbers in all fields.";
            return;
        }

        var result = new AppSettings
        {
            ThresholdMhz = threshold,
            MinUtilizationPct = utilization,
            SustainedSeconds = sustained,
            AlwaysOnTop = _alwaysOnTop.Checked,
            StartWithWindows = _startWithWindows.Checked,
            AutoRestartOnAnomaly = _autoRestart.Checked,
            AutoRestartDelayMinutes = restartDelay,
        };
        result.Clamp();

        SettingsSaved?.Invoke(result);
        DialogResult = DialogResult.OK;
        Close();
    }

    private static bool TryParseDouble(string text, out double value)
    {
        text = text.Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
