using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>
/// Draws the dynamic tray icon: the current GPU clock in GHz notation
/// (e.g. "0.66"), colour-coded by state. GHz notation keeps the glyph count
/// small enough to stay readable at tray icon sizes; the tooltip carries the
/// exact MHz value.
/// </summary>
public static class TrayIconFactory
{
    private static Icon? _currentIcon;
    private static IntPtr _currentHandle;

    private static Icon? _appIcon;

    /// <summary>Fixed icon for title bars and the taskbar: a clock trace. Lives as long as the app.</summary>
    public static Icon AppIcon => _appIcon ??= CreateAppIcon();

    private static Icon CreateAppIcon()
    {
        const int size = 64;
        using Bitmap bmp = new(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using GraphicsPath path = RoundedRect(new Rectangle(2, 2, size - 5, size - 5), 16);
            using Brush bg = new SolidBrush(Color.FromArgb(22, 22, 28));
            using Pen border = new(Color.FromArgb(110, 255, 255, 255), 2f);
            using Pen trace = new(Theme.Green, 6f)
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.FillPath(bg, path);
            g.DrawPath(border, path);
            g.DrawLines(trace, new PointF[] { new(11, 24), new(23, 24), new(30, 46), new(39, 16), new(45, 32), new(53, 32) });
        }

        return Icon.FromHandle(bmp.GetHicon());
    }

    public static Icon Create(double? clockMhz, bool anomaly, bool paused, bool hasData, bool warning = false)
    {
        const int size = 32;
        using Bitmap bmp = new(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            using (GraphicsPath path = RoundedRect(new Rectangle(1, 1, size - 3, size - 3), 8))
            using (Brush bg = new SolidBrush(Color.FromArgb(240, 22, 22, 28)))
            using (Pen border = new(Color.FromArgb(70, 255, 255, 255), 1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }

            string text;
            Color color;
            if (paused)
            {
                text = "--";
                color = Theme.Amber;
            }
            else if (!hasData || clockMhz is null)
            {
                text = "--";
                color = Theme.Muted;
            }
            else
            {
                text = (clockMhz.Value / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);
                color = anomaly ? Theme.Red : warning ? Theme.Amber : Theme.Green;
            }

            using Brush brush = new SolidBrush(color);
            using StringFormat format = new(StringFormatFlags.NoWrap)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };

            float fontSize = 12f;
            Font font = new("Segoe UI Semibold", fontSize, GraphicsUnit.Pixel);
            try
            {
                while (fontSize > 7f && MeasureWidth(g, font, text) > size - 6)
                {
                    font.Dispose();
                    fontSize -= 0.5f;
                    font = new("Segoe UI Semibold", fontSize, GraphicsUnit.Pixel);
                }

                g.DrawString(text, font, brush, new Rectangle(0, -1, size, size), format);
            }
            finally
            {
                font.Dispose();
            }
        }

        IntPtr handle = bmp.GetHicon();
        Icon icon = Icon.FromHandle(handle);

        if (_currentIcon is not null)
        {
            try { _currentIcon.Dispose(); } catch { }
            if (_currentHandle != IntPtr.Zero) DestroyIcon(_currentHandle);
        }

        _currentIcon = icon;
        _currentHandle = handle;
        return icon;
    }

    /// <summary>Releases the HICON owned by the factory (call on exit).</summary>
    public static void DestroyCurrent()
    {
        if (_currentIcon is not null)
        {
            try { _currentIcon.Dispose(); } catch { }
            _currentIcon = null;
        }

        if (_currentHandle != IntPtr.Zero)
        {
            DestroyIcon(_currentHandle);
            _currentHandle = IntPtr.Zero;
        }
    }

    private static float MeasureWidth(Graphics g, Font font, string text)
    {
        SizeF size = g.MeasureString(text, font, int.MaxValue, StringFormat.GenericTypographic);
        return size.Width;
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        GraphicsPath path = new();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
