using System.Drawing;
using System.Drawing.Drawing2D;

namespace Sparx.GpuMonitor;

/// <summary>
/// Small 0-100 % history chart for the previous 60 seconds with its title and
/// current value painted above the plot. All heights derive from the fonts, so
/// it scales with the display. Pure control, UI thread only.
/// </summary>
public sealed class MiniChart : Control
{
    private const double WindowSeconds = 60;

    private readonly Queue<(DateTimeOffset Ts, double Pct)> _points = new();
    private readonly string _title;
    private readonly Color _color;
    private string _value = "n/a";

    public MiniChart(string title, Color color)
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _title = title;
        _color = color;
        BackColor = Theme.Back;
    }

    /// <summary>Adds a reading; a null percentage only updates the text.</summary>
    public void Add(DateTimeOffset ts, double? pct, string value)
    {
        _value = value;
        if (pct is double p) _points.Enqueue((ts, Math.Clamp(p, 0, 100)));
        while (_points.Count > 0 && (ts - _points.Peek().Ts).TotalSeconds > WindowSeconds + 2) _points.Dequeue();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);

        using Font titleFont = new("Segoe UI", 8.25f);
        using Font valueFont = new("Segoe UI", 8.25f, FontStyle.Bold);
        int textHeight = TextRenderer.MeasureText(g, "Ag", valueFont).Height;
        var textArea = new Rectangle(0, 0, Width, textHeight);
        TextRenderer.DrawText(g, _title, titleFont, textArea, Theme.Muted, TextFormatFlags.Left | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, _value, valueFont, textArea, Theme.Text, TextFormatFlags.Right | TextFormatFlags.NoPadding);

        var plot = new Rectangle(0, textHeight + 2, Width - 1, Height - textHeight - 3);
        if (plot.Width < 20 || plot.Height < 10) return;

        using (Brush back = new SolidBrush(Theme.Panel)) g.FillRectangle(back, plot);
        using (Pen grid = new(Theme.Border))
        {
            g.DrawLine(grid, plot.Left, plot.Top + plot.Height / 2, plot.Right, plot.Top + plot.Height / 2);
            g.DrawRectangle(grid, plot);
        }

        if (_points.Count < 2) return;
        DateTimeOffset now = _points.Last().Ts;
        PointF[] line = _points.Select(p => new PointF(
            plot.Left + (float)(Math.Clamp(1 - (now - p.Ts).TotalSeconds / WindowSeconds, 0, 1) * plot.Width),
            plot.Bottom - (float)(p.Pct / 100 * plot.Height))).ToArray();
        PointF[] area = [new(line[0].X, plot.Bottom), .. line, new(line[^1].X, plot.Bottom)];

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (Brush fill = new SolidBrush(Color.FromArgb(50, _color))) g.FillPolygon(fill, area);
        using (Pen pen = new(_color, 1.5f)) g.DrawLines(pen, line);
    }
}
