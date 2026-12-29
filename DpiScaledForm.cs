using System.Drawing;
using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>
/// Base form that scales its layout explicitly for HighDpiMode.PerMonitorV2.
///
/// Why not AutoScaleMode.Dpi/Font: the process creates this form hidden at
/// startup, in the 96 DPI context of the primary monitor, and shows it later on
/// whichever monitor StartPosition picks. When that monitor runs at 150/175/200 %,
/// the built-in scaling modes have already settled on a 1.0 factor (or never
/// observe a DPI change at all), while fonts — being point based — do render at
/// the window DPI. Result: design-size bounds with oversized text, i.e. clipped
/// controls (observed live: footer buttons pushed outside the window, the stats
/// grid overflowing below its bottom edge).
///
/// This class therefore owns the scaling:
/// - OnShown: scale once by (window DPI / 96).
/// - WM_DPICHANGED (window moved to a monitor with a different scale): scale by
///   the ratio of the new to the previously applied factor and adopt the
///   suggested bounds.
/// - WM_GETDPISCALEDSIZE: tell Windows the new size beforehand. While the user
///   drags the window, the move loop dictates the size; without an answer it kept
///   the old size around the scaled content and cut off the bottom.
/// The applied factor is tracked so no factor can ever be applied twice: a
/// spurious WM_DPICHANGED for an unchanged DPI, or a re-show after hide, is a
/// no-op. Subclasses override OnScaled for pixel arithmetic the generic scale
/// pass cannot reach (table row styles, re-centering, ...).
/// </summary>
public class DpiScaledForm : Form
{
    private const int WmDpiChanged = 0x02E0;
    private const int WmGetDpiScaledSize = 0x02E4;
    private const int WmExitSizeMove = 0x0232;
    private float _appliedFactor = 1f;

    /// <summary>Window DPI divided by 96: 1.0 at 100 %, 1.75 at 175 %.</summary>
    private float CurrentFactor => IsHandleCreated ? GetDpiForWindow(Handle) / 96f : 1f;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        FitToDpi();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmGetDpiScaledSize && m.LParam != IntPtr.Zero && WindowState == FormWindowState.Normal)
        {
            Marshal.StructureToPtr(SizeAtDpi((int)m.WParam), m.LParam, false);
            m.Result = 1;
            return;
        }

        base.WndProc(ref m);
        if (m.Msg == WmExitSizeMove) OnMoveEnded();
        if (m.Msg != WmDpiChanged || m.LParam == IntPtr.Zero) return;

        float factor = CurrentFactor;
        bool scaled = false;
        if (factor > 0f && Math.Abs(factor - _appliedFactor) > 0.001f)
        {
            float ratio = factor / _appliedFactor;
            Scale(new SizeF(ratio, ratio));
            _appliedFactor = factor;
            scaled = true;
        }

        // Adopt the suggested bounds: their size is our own WM_GETDPISCALEDSIZE answer.
        try
        {
            var suggested = Marshal.PtrToStructure<SuggestedRect>(m.LParam);
            if (WindowState == FormWindowState.Normal)
                Bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
        }
        catch (ArgumentException)
        {
            // A malformed lParam is not worth crashing over.
        }

        if (scaled) OnScaled(factor);
    }

    /// <summary>Outer window size at another DPI: scaled client area plus the frame at that DPI.</summary>
    private Size SizeAtDpi(int dpi)
    {
        float ratio = dpi / 96f / _appliedFactor;
        var frame = new SuggestedRect();
        CreateParams cp = CreateParams;
        AdjustWindowRectExForDpi(ref frame, cp.Style, false, cp.ExStyle, (uint)dpi);
        return new Size(
            (int)Math.Round(ClientSize.Width * ratio) + frame.Right - frame.Left,
            (int)Math.Round(ClientSize.Height * ratio) + frame.Bottom - frame.Top);
    }

    /// <summary>Raised when the user has finished moving or resizing the window.</summary>
    protected virtual void OnMoveEnded()
    {
    }

    /// <summary>Scale the layout to the window's current DPI (idempotent per factor).</summary>
    protected void FitToDpi()
    {
        if (!IsHandleCreated) return;
        float factor = CurrentFactor;
        if (factor <= 1.001f || Math.Abs(factor - _appliedFactor) <= 0.001f) return;
        Scale(new SizeF(factor / _appliedFactor, factor / _appliedFactor));
        _appliedFactor = factor;
        OnScaled(factor);
    }

    /// <summary>Raised after a scale was actually applied; override for extra pixel math.</summary>
    protected virtual void OnScaled(float factor)
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SuggestedRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AdjustWindowRectExForDpi(ref SuggestedRect rect, int style, bool menu, int exStyle, uint dpi);
}
