using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>
/// Zoomable chart of the recorded measurements: clock, load, temperature and
/// power in stacked lanes on one time axis. Mouse wheel zooms at the pointer,
/// dragging moves in time, hovering reads out the nearest measurement.
/// Zoomed out, each pixel column shows its lowest and highest value, so short
/// dips stay visible. Outages are gaps, never lines. UI thread only.
/// </summary>
public sealed class HistoryView : Control
{
    private sealed record Lane(string Title, string Unit, string Format, Color Color, float Weight, Func<HistoryPoint, float> Value);

    private static readonly Lane[] Lanes =
    {
        new("GPU clock", "MHz", "0", Theme.Green, 2.6f, p => p.ClockMhz),
        new("GPU load", "%", "0", Theme.Cyan, 1f, p => p.LoadPct),
        new("GPU temperature", "°C", "0.0", Theme.Orange, 1f, p => p.TemperatureC),
        new("GPU power", "W", "0.0", Theme.Blue, 1f, p => p.PowerW),
    };

    private static readonly int[] TimeStepsSeconds =
        { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800 };

    private static readonly long MaxGapTicks = (long)(ActivityStats.MaxGapSeconds * TimeSpan.TicksPerSecond);

    private readonly TimeViewport _view = new(TimeSpan.FromMinutes(10));
    private List<HistoryPoint> _points = new();
    private bool _loaded;
    private int? _hoverX;
    private int? _dragX;
    private Rectangle _plotArea; // all lanes, from the last paint

    /// <summary>Raised when the visible range changed.</summary>
    public event Action? ViewChanged;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal double ThresholdMhz { get; set; } = 700;

    internal TimeViewport Viewport => _view;
    internal bool HasData => _loaded && _points.Count > 0;

    public HistoryView()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Back;
        Font = new Font("Segoe UI", 8.25f);
        Cursor = Cursors.Cross;
    }

    /// <summary>Sets the loaded log; measurements that arrived while it was read are kept.</summary>
    internal void SetPoints(List<HistoryPoint> points)
    {
        List<HistoryPoint> arrived = _points;
        _points = points;
        _loaded = true;
        foreach (HistoryPoint p in arrived) AddNewer(p);
        DataChanged();
    }

    internal void Append(HistoryPoint point)
    {
        AddNewer(point);
        if (_loaded) DataChanged();
    }

    private void AddNewer(HistoryPoint p)
    {
        // The log stores whole milliseconds, a live sample may carry more digits.
        if (_points.Count == 0 || p.UtcTicks >= _points[^1].UtcTicks + TimeSpan.TicksPerMillisecond) _points.Add(p);
    }

    private void DataChanged()
    {
        if (_points.Count > 0) _view.SetData(_points[0].UtcTicks, _points[^1].UtcTicks);
        Refreshed();
    }

    /// <summary>Applies a zoom or pan to the viewport and repaints.</summary>
    internal void Change(Action<TimeViewport> change)
    {
        if (!HasData) return;
        change(_view);
        Refreshed();
    }

    private void Refreshed()
    {
        Invalidate();
        ViewChanged?.Invoke();
    }

    // --- mouse ------------------------------------------------------------------

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_plotArea.Width <= 0) return;
        double anchor = Math.Clamp((e.X - _plotArea.Left) / (double)_plotArea.Width, 0, 1);
        Change(v => v.Zoom(Math.Pow(0.8, e.Delta / 120.0), anchor));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || !HasData) return;
        _dragX = e.X;
        Cursor = Cursors.SizeWE;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hoverX = e.X;
        if (_dragX is int from && _plotArea.Width > 0)
        {
            _dragX = e.X;
            Change(v => v.Pan((long)((from - e.X) / (double)_plotArea.Width * v.Span)));
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        EndDrag();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) EndDrag();
    }

    private void EndDrag()
    {
        _dragX = null;
        Cursor = Cursors.Cross;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = null;
        Invalidate();
    }

    // --- painting ---------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        if (!HasData)
        {
            TextRenderer.DrawText(g, _loaded ? "No measurements recorded yet" : "Reading measurements…", Font, ClientRectangle,
                Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        int text = TextRenderer.MeasureText(g, "Ag", Font).Height;
        int gutter = TextRenderer.MeasureText(g, "00000", Font).Width;
        int laneGap = text + 6; // the lane title sits above its plot
        _plotArea = new Rectangle(gutter, 0, Width - gutter - text, Height - text - 6);
        float plotHeight = _plotArea.Height - Lanes.Length * laneGap;
        if (_plotArea.Width < 50 || plotHeight < 80) return;

        int first = Math.Max(0, MeasurementHistory.LowerBound(_points, _view.Start) - 1); // one outside: lines reach the edge
        int last = Math.Min(_points.Count - 1, MeasurementHistory.LowerBound(_points, _view.End + 1));
        int hover = FindHovered();
        float unit = plotHeight / Lanes.Sum(l => l.Weight);

        List<(int X, string Label)> times = TimeTicks(g);
        float top = 0;
        foreach (Lane lane in Lanes)
        {
            var plot = new Rectangle(_plotArea.Left, (int)top + laneGap, _plotArea.Width, (int)(unit * lane.Weight));
            DrawLane(g, lane, plot, text, first, last, hover, times);
            top += laneGap + unit * lane.Weight;
        }

        int axisY = _plotArea.Bottom + 3;
        int labelRight = int.MinValue;
        foreach ((int x, string label) in times)
        {
            int width = TextRenderer.MeasureText(g, label, Font).Width;
            int left = x - width / 2;
            if (left < labelRight || left + width > Width) continue;
            TextRenderer.DrawText(g, label, Font, new Point(left, axisY), Theme.Muted);
            labelRight = left + width;
        }

        if (_hoverX is int hx && hx >= _plotArea.Left && hx <= _plotArea.Right) DrawHoverTime(g, hx, hover, axisY);
    }

    private void DrawLane(Graphics g, Lane lane, Rectangle plot, int text, int first, int last, int hover,
        List<(int X, string Label)> times)
    {
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        int count = 0;
        for (int i = first; i <= last; i++)
        {
            HistoryPoint p = _points[i];
            if (p.UtcTicks < _view.Start || p.UtcTicks > _view.End) continue;
            float v = lane.Value(p);
            if (float.IsNaN(v)) continue;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
            sum += v;
            count++;
        }

        bool isClock = lane == Lanes[0];
        (double low, double high) = Scale(lane, min, max, count);
        float Y(double v) => plot.Bottom - (float)((v - low) / (high - low) * plot.Height);

        using (Brush back = new SolidBrush(Theme.Panel)) g.FillRectangle(back, plot);
        using (Pen grid = new(Theme.Border))
        {
            foreach ((int x, _) in times) g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
            double step = NiceStep((high - low) / Math.Max(1, plot.Height / (text * 2.2)));
            for (double v = Math.Ceiling(low / step) * step; v <= high + step * 1e-6; v += step)
            {
                int y = (int)Y(v);
                g.DrawLine(grid, plot.Left, y, plot.Right, y);
                TextRenderer.DrawText(g, v.ToString(step < 1 ? "0.0" : "0", CultureInfo.InvariantCulture), Font,
                    new Rectangle(0, y - text / 2, plot.Left - 2, text), Theme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }
            g.DrawRectangle(grid, plot);
        }

        GraphicsState state = g.Save();
        g.SetClip(Rectangle.Inflate(plot, 0, 2)); // a line at 0 stays visible on the frame
        // Several points per pixel fill solid areas: smoothing them is slow and shows nothing.
        bool dense = last - first > plot.Width * 4;
        g.SmoothingMode = dense ? SmoothingMode.None : SmoothingMode.AntiAlias;
        if (isClock)
        {
            using Pen threshold = new(Theme.Amber) { DashStyle = DashStyle.Dash };
            g.DrawLine(threshold, plot.Left, Y(ThresholdMhz), plot.Right, Y(ThresholdMhz));
        }
        DrawTrace(g, lane, first, last, Y, isClock, dense ? 1f : 1.6f);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float hoverValue = hover >= 0 ? lane.Value(_points[hover]) : float.NaN;
        if (_hoverX is int hx)
        {
            float x = hover >= 0 ? X(_points[hover].UtcTicks) : hx;
            using Pen cross = new(Theme.Muted);
            g.DrawLine(cross, x, plot.Top, x, plot.Bottom);
            if (!float.IsNaN(hoverValue))
            {
                using Brush dot = new SolidBrush(Theme.Text);
                g.FillEllipse(dot, x - 3.5f, Y(hoverValue) - 3.5f, 7, 7);
            }
        }
        g.Restore(state);

        // title row: the hovered value, else the range of the visible period
        string Text(double v) => v.ToString(lane.Format, CultureInfo.InvariantCulture);
        string right = _hoverX is not null
            ? float.IsNaN(hoverValue) ? "no measurement" : $"{Text(hoverValue)} {lane.Unit}"
            : count == 0 ? "no measurement"
            : $"min {Text(min)}   avg {Text(sum / count)}   max {Text(max)} {lane.Unit}";
        var title = new Rectangle(plot.Left, plot.Top - text - 2, plot.Width, text);
        TextRenderer.DrawText(g, $"{lane.Title} ({lane.Unit})", Font, title, lane.Color, TextFormatFlags.Left | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, right, Font, title, Theme.Text, TextFormatFlags.Right | TextFormatFlags.NoPadding);
    }

    /// <summary>Load is always 0-100 %, power starts at 0; clock and temperature fit the visible values.</summary>
    private (double Low, double High) Scale(Lane lane, double min, double max, int count)
    {
        if (lane == Lanes[1]) return (0, 105);
        if (lane == Lanes[3]) return (0, Math.Max(10, count > 0 ? max * 1.1 : 0));
        if (count == 0) (min, max) = lane == Lanes[0] ? (0, 1000) : (40, 100);
        if (lane == Lanes[0])
        {
            min = Math.Min(min, ThresholdMhz);
            max = Math.Max(max, ThresholdMhz);
        }
        double pad = Math.Max(lane == Lanes[0] ? 20 : 1, (max - min) * 0.08);
        return (Math.Max(0, min - pad), max + pad);
    }

    /// <summary>Lines through the points, at most four per pixel column (first, lowest, highest, last).</summary>
    private void DrawTrace(Graphics g, Lane lane, int first, int last, Func<double, float> y, bool markAnomalies, float width)
    {
        var normal = new List<PointF[]>();
        var anomalies = new List<PointF[]>();
        var run = new List<PointF>();
        bool runAnomaly = false;
        int column = int.MinValue, colFirst = -1, colMin = -1, colMax = -1, colLast = -1;

        PointF At(int i) => new(X(_points[i].UtcTicks), y(lane.Value(_points[i])));

        void FlushColumn()
        {
            if (colFirst < 0) return;
            int a = Math.Min(colMin, colMax), b = Math.Max(colMin, colMax);
            run.Add(At(colFirst));
            if (a != colFirst) run.Add(At(a));
            if (b != a && b != colLast) run.Add(At(b));
            if (colLast != colFirst && colLast != a) run.Add(At(colLast));
            colFirst = -1;
        }

        void Add(int i)
        {
            int c = (int)X(_points[i].UtcTicks);
            if (c != column) FlushColumn();
            column = c;
            if (colFirst < 0)
            {
                colFirst = colMin = colMax = colLast = i;
                return;
            }
            float v = lane.Value(_points[i]);
            if (v < lane.Value(_points[colMin])) colMin = i;
            if (v > lane.Value(_points[colMax])) colMax = i;
            colLast = i;
        }

        void EndRun()
        {
            FlushColumn();
            if (run.Count > 0) (runAnomaly ? anomalies : normal).Add(run.ToArray());
            run.Clear();
        }

        int previous = -1;
        for (int i = first; i <= last; i++)
        {
            HistoryPoint p = _points[i];
            if (float.IsNaN(lane.Value(p)))
            {
                EndRun();
                previous = -1;
                continue;
            }

            bool anomaly = markAnomalies && p.Anomaly;
            if (previous < 0 || p.UtcTicks - _points[previous].UtcTicks > MaxGapTicks)
            {
                EndRun();
                runAnomaly = anomaly;
            }
            else if (anomaly && !runAnomaly)
            {
                Add(i); // the step into the anomaly is still normal
                EndRun();
                runAnomaly = true;
            }
            else if (!anomaly && runAnomaly)
            {
                EndRun();
                runAnomaly = false;
                Add(previous);
            }
            Add(i);
            previous = i;
        }
        EndRun();

        DrawRuns(g, normal, lane.Color, width);
        DrawRuns(g, anomalies, Theme.Red, 1.6f); // last: never hidden behind normal values
    }

    private static void DrawRuns(Graphics g, List<PointF[]> runs, Color color, float width)
    {
        using Pen pen = new(color, width) { LineJoin = LineJoin.Round };
        using Brush brush = new SolidBrush(color);
        foreach (PointF[] run in runs)
        {
            if (run.Length > 1) g.DrawLines(pen, run);
            else g.FillEllipse(brush, run[0].X - 1.5f, run[0].Y - 1.5f, 3, 3);
        }
    }

    private void DrawHoverTime(Graphics g, int hoverX, int hover, int y)
    {
        long ticks = hover >= 0
            ? _points[hover].UtcTicks
            : _view.Start + (long)((hoverX - _plotArea.Left) / (double)_plotArea.Width * _view.Span);
        string label = Local(ticks).ToString("yyyy-MM-dd  HH:mm:ss", CultureInfo.InvariantCulture);
        Size size = TextRenderer.MeasureText(g, label, Font);
        int x = Math.Clamp((int)X(ticks) - size.Width / 2, 0, Math.Max(0, Width - size.Width));
        var box = new Rectangle(x, y - 1, size.Width, size.Height + 2);
        using (Brush back = new SolidBrush(Theme.Border)) g.FillRectangle(back, box);
        TextRenderer.DrawText(g, label, Font, box, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    /// <summary>Nearest measurement to the pointer, or -1 when the pointer is in a gap.</summary>
    private int FindHovered()
    {
        if (_hoverX is not int x || x < _plotArea.Left || x > _plotArea.Right) return -1;
        long ticks = _view.Start + (long)((x - _plotArea.Left) / (double)_plotArea.Width * _view.Span);
        int i = MeasurementHistory.LowerBound(_points, ticks);
        if (i == _points.Count || (i > 0 && ticks - _points[i - 1].UtcTicks < _points[i].UtcTicks - ticks)) i--;
        long tolerance = Math.Max(MaxGapTicks / 2, _view.Span / _plotArea.Width * 2);
        return Math.Abs(_points[i].UtcTicks - ticks) <= tolerance ? i : -1;
    }

    private List<(int X, string Label)> TimeTicks(Graphics g)
    {
        int labelWidth = TextRenderer.MeasureText(g, "00:00:00", Font).Width * 3 / 2;
        double secondsPerLabel = _view.Span / (double)TimeSpan.TicksPerSecond * labelWidth / _plotArea.Width;
        int seconds = Array.Find(TimeStepsSeconds, s => s >= secondsPerLabel);
        if (seconds == 0) seconds = TimeStepsSeconds[^1];
        long step = seconds * TimeSpan.TicksPerSecond;

        var ticks = new List<(int, string)>();
        long offset = Local(_view.Start).Offset.Ticks; // align to local time
        for (long t = ((_view.Start + offset) / step + 1) * step - offset; t <= _view.End; t += step)
        {
            DateTimeOffset local = Local(t);
            string format = local.TimeOfDay == TimeSpan.Zero ? "d MMM" : seconds < 60 ? "HH:mm:ss" : "HH:mm";
            ticks.Add(((int)X(t), local.ToString(format, CultureInfo.InvariantCulture)));
        }
        return ticks;
    }

    private float X(long utcTicks) =>
        _plotArea.Left + (float)((utcTicks - _view.Start) / (double)_view.Span * _plotArea.Width);

    internal static DateTimeOffset Local(long utcTicks) => new DateTimeOffset(utcTicks, TimeSpan.Zero).ToLocalTime();

    private static double NiceStep(double raw)
    {
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normalized = raw / magnitude;
        return (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10) * magnitude;
    }
}
