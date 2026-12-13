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
///   suggested position.
/// The applied factor is tracked so no factor can ever be applied twice: a
/// spurious WM_DPICHANGED for an unchanged DPI, or a re-show after hide, is a
/// no-op. Subclasses override OnScaled for pixel arithmetic the generic scale
/// pass cannot reach (table row styles, re-centering, ...).
/// </summary>
public class DpiScaledForm : Form
{
    private const int WmDpiChanged = 0x02E0;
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
        base.WndProc(ref m);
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

        // Keep the window on the monitor Windows just suggested, at our (already
        // scaled) size: fixed-size dialogs should not adopt the OS width/height.
        try
        {
            var suggested = Marshal.PtrToStructure<SuggestedRect>(m.LParam);
            Location = new Point(suggested.Left, suggested.Top);
        }
        catch (ArgumentException)
        {
            // A malformed lParam is not worth crashing over.
        }

        if (scaled) OnScaled(factor);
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
}
