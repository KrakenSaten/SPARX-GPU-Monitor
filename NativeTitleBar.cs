using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>
/// Enables the native dark title bar (Windows 11 immersive dark mode) via
/// DwmSetWindowAttribute. Purely cosmetic: failures are ignored silently.
/// </summary>
internal static class NativeTitleBar
{
    private const int DwmWindowAttributeUseImmersiveDarkMode = 20;

    public static void EnableDarkTitleBar(Control control)
    {
        control.HandleCreated += (_, _) => TryEnable(control);
        if (control.IsHandleCreated) TryEnable(control);
    }

    private static void TryEnable(Control control)
    {
        try
        {
            if (!control.IsHandleCreated || control.IsDisposed) return;
            int useDark = 1;
            DwmSetWindowAttribute(control.Handle, DwmWindowAttributeUseImmersiveDarkMode,
                ref useDark, Marshal.SizeOf<int>());
        }
        catch
        {
            // cosmetic only; ignore (e.g. very old Windows builds)
        }
    }

    [DllImport("dwmapi.dll", SetLastError = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
