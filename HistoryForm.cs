using System.Drawing;
using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>
/// Resizable window with the recorded measurements (<see cref="HistoryView"/>),
/// opened by clicking a GPU chart in the panel. Reads the logs in the background
/// and then follows the live samples.
/// </summary>
public sealed class HistoryForm : DpiScaledForm
{
    private readonly HistoryView _view = new() { Dock = DockStyle.Fill };
    private readonly Label _range;

    public HistoryForm(string logDirectory, double thresholdMhz)
    {
        AutoScaleMode = AutoScaleMode.None; // see DpiScaledForm
        Font = new Font("Segoe UI", 9F);
        Text = "SPARX GPU Monitor: measurements";
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(960, 600);
        MinimumSize = new Size(560, 420);
        Icon = TrayIconFactory.AppIcon;
        Padding = new Padding(8, 0, 0, 6);
        _view.ThresholdMhz = thresholdMhz;

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(4, 8, 8, 4),
        };
        AddButton(bar, "+", "Zoom in (mouse wheel or +)", v => v.Zoom(0.5, 0.5));
        AddButton(bar, "−", "Zoom out (mouse wheel or -)", v => v.Zoom(2, 0.5));
        AddSpan(bar, "1 min", TimeSpan.FromMinutes(1));
        AddSpan(bar, "10 min", TimeSpan.FromMinutes(10));
        AddSpan(bar, "1 h", TimeSpan.FromHours(1));
        AddSpan(bar, "24 h", TimeSpan.FromHours(24));
        AddButton(bar, "All", "Show everything that is recorded", v => v.SetSpan(v.MaxSpan));
        AddButton(bar, "Latest", "Go to the newest measurement and follow it (End)", v => v.ShowLatest());
        _range = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = Theme.Muted,
            Margin = new Padding(12, 0, 0, 0),
        };
        bar.Controls.Add(_range);

        Controls.Add(_view); // docking runs from the last control: the bar takes the top first
        Controls.Add(bar);
        _view.ViewChanged += UpdateRange;
        NativeTitleBar.EnableDarkTitleBar(this);

        Shown += async (_, _) =>
        {
            List<HistoryPoint> points = await Task.Run(() => MeasurementHistory.Load(logDirectory));
            if (!IsDisposed) _view.SetPoints(points);
        };
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal double ThresholdMhz
    {
        set
        {
            _view.ThresholdMhz = value;
            _view.Invalidate();
        }
    }

    internal HistoryView View => _view;

    internal void Append(HistoryPoint point) => _view.Append(point);

    private readonly ToolTip _toolTip = new();

    private void AddButton(FlowLayoutPanel bar, string text, string toolTip, Action<TimeViewport> change)
    {
        Button button = Theme.MakeCompactButton(text);
        button.Margin = new Padding(0, 0, 4, 0);
        button.Click += (_, _) => _view.Change(change);
        _toolTip.SetToolTip(button, toolTip);
        bar.Controls.Add(button);
    }

    private void AddSpan(FlowLayoutPanel bar, string text, TimeSpan span) =>
        AddButton(bar, text, $"Show {text}", v => v.SetSpan(span.Ticks));

    private void UpdateRange()
    {
        if (!_view.HasData) return;
        TimeViewport v = _view.Viewport;
        DateTimeOffset start = HistoryView.Local(v.Start), end = HistoryView.Local(v.End);
        string endFormat = start.Date == end.Date ? "HH:mm:ss" : "yyyy-MM-dd HH:mm:ss";
        _range.Text = start.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " – " +
                      end.ToString(endFormat, CultureInfo.InvariantCulture) + (v.Following ? "  (live)" : "");
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Action<TimeViewport>? change = keyData switch
        {
            Keys.Add or Keys.Oemplus or (Keys.Oemplus | Keys.Shift) => v => v.Zoom(0.5, 0.5),
            Keys.Subtract or Keys.OemMinus => v => v.Zoom(2, 0.5),
            Keys.Left => v => v.Pan(-v.Span / 5),
            Keys.Right => v => v.Pan(v.Span / 5),
            Keys.End => v => v.ShowLatest(),
            _ => null,
        };
        if (change is not null)
        {
            _view.Change(change);
            return true;
        }
        if (keyData == Keys.Escape)
        {
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _toolTip.Dispose();
        base.Dispose(disposing);
    }
}
