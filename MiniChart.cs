using System.Drawing;
using System.Drawing.Drawing2D;

namespace Sparx.GpuMonitor;

/// <summary>
/// Small history chart for the previous 60 seconds with a fixed scale (default
/// 0-100 %). Title and current value are painted above the plot, or as a strip:
/// only the plot, with the title inside it. All heights derive from the fonts, so
/// it scales with the display. Pure control, UI thread only.
/// </summary>
public sealed class MiniChart : Control
{
    private const double WindowSeconds = 60;

    private readonly Queue<(DateTimeOffset Ts, double Value)> _points = new();
    private readonly string _title;
    private readonly Color _color;
    private readonly double _min;
    private readonly double _max;
    private readonly bool _strip;
    private string _value = "n/a";

    public MiniChart(string title, Color color, double min = 0, double max = 100, bool strip = false)
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _title = title;
        _color = color;
        _min = min;
        _max = max;
        _strip = strip;
        BackColor = Theme.Back;
    }

    /// <summary>Adds a reading; a null reading only updates the text.</summary>
    public void Add(DateTimeOffset ts, double? reading, string value)
    {
        _value = value;
        if (reading is double r) _points.Enqueue((ts, Math.Clamp(r, _min, _max)));
        while (_points.Count > 0 && (ts - _points.Peek().Ts).TotalSeconds > WindowSeconds + 2) _points.Dequeue();
        Invalidate();
    }

    public void ClearPoints()
    {
        _points.Clear();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);

        using Font titleFont = new("Segoe UI", 8.25f);
        using Font valueFont = new("Segoe UI", 8.25f, FontStyle.Bold);
        int textHeight = _strip ? 0 : TextRenderer.MeasureText(g, "Ag", valueFont).Height;
        if (!_strip)
        {
            var textArea = new Rectangle(0, 0, Width, textHeight);
            TextRenderer.DrawText(g, _title, titleFont, textArea, Theme.Muted, TextFormatFlags.Left | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, _value, valueFont, textArea, Theme.Text, TextFormatFlags.Right | TextFormatFlags.NoPadding);
        }

        int top = _strip ? 0 : textHeight + 2;
        var plot = new Rectangle(0, top, Width - 1, Height - top - 1);
        if (plot.Width < 20 || plot.Height < 10) return;

        using (Brush back = new SolidBrush(Theme.Panel)) g.FillRectangle(back, plot);
        using (Pen grid = new(Theme.Border))
        {
            g.DrawLine(grid, plot.Left, plot.Top + plot.Height / 2, plot.Right, plot.Top + plot.Height / 2);
            g.DrawRectangle(grid, plot);
        }

        if (_strip) // bottom left: a warm GPU keeps the line in the upper half
        {
            using Font stripFont = new("Segoe UI", 7f);
            TextRenderer.DrawText(g, _title, stripFont, Rectangle.Inflate(plot, -3, -1), Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPadding);
        }

        if (_points.Count < 2) return;
        DateTimeOffset now = _points.Last().Ts;
        PointF[] line = _points.Select(p => new PointF(
            plot.Left + (float)(Math.Clamp(1 - (now - p.Ts).TotalSeconds / WindowSeconds, 0, 1) * plot.Width),
            plot.Bottom - (float)((p.Value - _min) / (_max - _min) * plot.Height))).ToArray();
        PointF[] area = [new(line[0].X, plot.Bottom), .. line, new(line[^1].X, plot.Bottom)];

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (Brush fill = new SolidBrush(Color.FromArgb(50, _color))) g.FillPolygon(fill, area);
        using (Pen pen = new(_color, 1.5f)) g.DrawLines(pen, line);
    }
}
