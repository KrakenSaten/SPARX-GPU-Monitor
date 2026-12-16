using System.Drawing;

namespace Sparx.GpuMonitor;

/// <summary>
/// Compact 24 h activity timeline: two horizontal strips of 96 x 15-minute
/// segments painted with GDI+.
/// - Top strip: share of covered time above 1000 MHz (grey -> green).
/// - Bottom strip: share of covered time at >= 80 % utilization (grey -> amber).
/// Segments without telemetry are left empty (panel background); covered but
/// inactive segments get the subtle base grey. Pure control — no dependencies.
/// </summary>
public sealed class ActivityTimeline : Control
{
    // Interpolation base for "covered but inactive"; clearly lighter than the
    // panel background so empty (no data) and idle (monitored) stay distinct.
    private static readonly Color BaseCovered = Color.FromArgb(40, 40, 48);

    private ActivitySummary _summary = ActivitySummary.Empty;

    public ActivityTimeline()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Back;
        Height = 28; // design height within the 36 px hosting row (scaled in OnScaled)
    }

    /// <summary>Sets the data to paint; null is treated as "no data".</summary>
    public void SetSummary(ActivitySummary? summary)
    {
        _summary = summary ?? ActivitySummary.Empty;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);

        ActivitySummary summary = _summary;
        int segmentCount = summary.Segments.Count;
        if (segmentCount == 0 || Width < 20 || Height < 14) return;

        // Proportional layout so the control scales correctly at any DPI:
        // the label band grows with the height, the two strips split the rest.
        int labelBand = Math.Max(12, (int)(Height * 0.38f));
        int gap = 2;
        int stripsHeight = Height - labelBand;
        int stripHeight = Math.Max(3, (stripsHeight - gap) / 2);

        DrawStrip(g, summary.Segments, 0, stripHeight, segmentCount, clockStrip: true);
        DrawStrip(g, summary.Segments, stripHeight + gap, stripHeight, segmentCount, clockStrip: false);

        using Font smallFont = new("Segoe UI", 7f);
        using Brush labelBrush = new SolidBrush(Theme.Muted);
        int labelY = Height - labelBand;
        SizeF nowSize = g.MeasureString("now", smallFont);
        g.DrawString("-24 h", smallFont, labelBrush, 0, labelY + Math.Max(0, (labelBand - nowSize.Height) / 2));
        g.DrawString("now", smallFont, labelBrush, Width - nowSize.Width, labelY + Math.Max(0, (labelBand - nowSize.Height) / 2));
    }

    private void DrawStrip(Graphics g, IReadOnlyList<ActivitySegment> segments, int top, int height, int segmentCount, bool clockStrip)
    {
        // Integer segment boundaries keep adjacent fills seam-free.
        for (int i = 0; i < segmentCount; i++)
        {
            double x0 = (double)i / segmentCount * Width;
            double x1 = (double)(i + 1) / segmentCount * Width;
            int left = (int)Math.Round(x0);
            int right = (int)Math.Round(x1);
            if (right <= left) continue;

            ActivitySegment segment = segments[i];
            if (segment.CoveredSeconds > 0)
            {
                double share = clockStrip
                    ? segment.Above1000Seconds / segment.CoveredSeconds
                    : segment.HighLoadSeconds / segment.CoveredSeconds;
                using Brush brush = new SolidBrush(Lerp(BaseCovered, clockStrip ? Theme.Green : Theme.Amber, share));
                g.FillRectangle(brush, left, top, right - left, height);
            }
            // CoveredSeconds == 0: leave the panel background = "no data".
        }

        using Pen border = new(Theme.Border);
        g.DrawRectangle(border, 0, top, Width - 1, height);
    }

    private static Color Lerp(Color from, Color to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            from.A + (int)Math.Round((to.A - from.A) * t),
            from.R + (int)Math.Round((to.R - from.R) * t),
            from.G + (int)Math.Round((to.G - from.G) * t),
            from.B + (int)Math.Round((to.B - from.B) * t));
    }
}
