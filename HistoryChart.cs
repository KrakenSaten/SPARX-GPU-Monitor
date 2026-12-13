using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace Sparx.GpuMonitor;

/// <summary>
/// Compact GPU-clock history for the previous 60 seconds, painted with GDI+.
/// Anomaly segments are drawn in red; the configured threshold is a dashed
/// amber line. Pure control — no dependencies.
/// </summary>
public sealed class HistoryChart : Control
{
    private const double WindowSeconds = 60;

    private readonly LinkedList<(DateTimeOffset Ts, double Mhz, bool Anomaly)> _points = new();
    private readonly object _lock = new();

    /// <summary>Threshold drawn as a dashed line (runtime knob, not a designer property).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal double ThresholdMhz { get; set; } = 700;

    public HistoryChart()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Panel;
        Height = 96;
    }

    public void AddPoint(DateTimeOffset ts, double mhz, bool anomaly)
    {
        lock (_lock)
        {
            _points.AddLast((ts, mhz, anomaly));
            while (_points.First is { } first && (ts - first.Value.Ts).TotalSeconds > WindowSeconds + 2)
                _points.RemoveFirst();
        }

        Invalidate();
    }

    public void ClearPoints()
    {
        lock (_lock) _points.Clear();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        using (Pen border = new(Theme.Border))
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        Rectangle plot = new(1, 1, Width - 2, Height - 15); // room for x labels
        if (plot.Width < 20 || plot.Height < 20) return;

        List<(DateTimeOffset Ts, double Mhz, bool Anomaly)> snapshot;
        lock (_lock) snapshot = _points.ToList();

        if (snapshot.Count == 0)
        {
            DrawCentered(g, "waiting for telemetry…");
            return;
        }

        DateTimeOffset now = snapshot[^1].Ts;
        double minMhz = double.MaxValue;
        double maxMhz = double.MinValue;
        foreach ((_, double mhz, _) in snapshot)
        {
            minMhz = Math.Min(minMhz, mhz);
            maxMhz = Math.Max(maxMhz, mhz);
        }

        // keep the threshold line in view
        minMhz = Math.Min(minMhz, ThresholdMhz * 0.85);
        maxMhz = Math.Max(maxMhz, ThresholdMhz * 1.05);
        double pad = Math.Max(20, (maxMhz - minMhz) * 0.15);
        minMhz -= pad;
        maxMhz += pad;
        if (maxMhz <= minMhz) maxMhz = minMhz + 100;

        using (Font smallFont = new("Segoe UI", 7f))
        using (Brush labelBrush = new SolidBrush(Theme.Muted))
        {
            // horizontal gridlines + y labels
            double step = NiceStep((maxMhz - minMhz) / 3);
            for (double v = Math.Ceiling(minMhz / step) * step; v <= maxMhz; v += step)
            {
                int y = (int)MapY(v, plot, minMhz, maxMhz);
                using (Pen grid = new(Color.FromArgb(32, 32, 40)))
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                g.DrawString(v.ToString("0", CultureInfo.InvariantCulture), smallFont, labelBrush,
                    plot.Right - 32, y - 7);
            }

            // threshold line
            int thresholdY = (int)MapY(ThresholdMhz, plot, minMhz, maxMhz);
            using (Pen threshold = new(Theme.Amber))
            {
                threshold.DashStyle = DashStyle.Dash;
                g.DrawLine(threshold, plot.Left, thresholdY, plot.Right, thresholdY);
            }

            // x labels
            g.DrawString("-60 s", smallFont, labelBrush, plot.Left + 2, plot.Bottom + 2);
            SizeF nowSize = g.MeasureString("0 s", smallFont);
            g.DrawString("0 s", smallFont, labelBrush, plot.Right - nowSize.Width - 2, plot.Bottom + 2);
        }

        // clock trace (red where the sample was part of a suspicious streak)
        for (int i = 1; i < snapshot.Count; i++)
        {
            (DateTimeOffset Ts, double Mhz, bool Anomaly) prev = snapshot[i - 1];
            (DateTimeOffset Ts, double Mhz, bool Anomaly) curr = snapshot[i];
            float x0 = MapX(prev.Ts, now, plot);
            float x1 = MapX(curr.Ts, now, plot);
            float y0 = MapY(prev.Mhz, plot, minMhz, maxMhz);
            float y1 = MapY(curr.Mhz, plot, minMhz, maxMhz);
            using Pen pen = new(prev.Anomaly && curr.Anomaly ? Theme.Red : Theme.Green, 2f);
            g.DrawLine(pen, x0, y0, x1, y1);
        }

        // latest value dot
        (DateTimeOffset Ts, double Mhz, bool Anomaly) last = snapshot[^1];
        float lx = MapX(last.Ts, now, plot);
        float ly = MapY(last.Mhz, plot, minMhz, maxMhz);
        using (Brush dot = new SolidBrush(last.Anomaly ? Theme.Red : Theme.Green))
            g.FillEllipse(dot, lx - 2.5f, ly - 2.5f, 5, 5);
    }

    private static float MapX(DateTimeOffset ts, DateTimeOffset now, Rectangle plot)
    {
        double secondsAgo = (now - ts).TotalSeconds;
        double frac = Math.Clamp(1.0 - secondsAgo / WindowSeconds, 0, 1);
        return plot.Left + (float)(frac * plot.Width);
    }

    private static float MapY(double mhz, Rectangle plot, double min, double max)
    {
        double frac = (mhz - min) / (max - min);
        return plot.Bottom - (float)(frac * plot.Height);
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0) return 100;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normalized = raw / magnitude;
        double step = normalized < 1.5 ? 1 : normalized < 3.5 ? 2 : normalized < 7.5 ? 5 : 10;
        return step * magnitude;
    }

    private void DrawCentered(Graphics g, string text)
    {
        using Font font = new("Segoe UI", 8.5f);
        using Brush brush = new SolidBrush(Theme.Muted);
        using StringFormat format = new()
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(text, font, brush, new RectangleF(0, 0, Width, Height), format);
    }
}
