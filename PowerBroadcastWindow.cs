namespace Sparx.GpuMonitor;

/// <summary>
/// A hidden zero-size top-level window that (a) receives WM_POWERBROADCAST so
/// telemetry can be restarted after sleep/resume, and (b) serves as the
/// marshalling target (BeginInvoke) for background threads.
/// </summary>
public sealed class PowerBroadcastWindow : Control
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMRESUMECRITICAL = 0x0006;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_APMRESUMESTANDBY = 0x0013;

    /// <summary>Raised on the UI thread when the system resumes from sleep.</summary>
    public event Action? SystemResumed;

    /// <summary>Destroys the underlying window handle during shutdown.</summary>
    public void DisposeWindow() => DestroyHandle();

    public PowerBroadcastWindow()
    {
        // Never shown; a zero-size top-level control that still receives
        // power broadcasts. The Handle access forces creation on the UI thread.
        Visible = false;
        Size = Size.Empty;
        _ = Handle;
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (m.Msg == WM_POWERBROADCAST)
        {
            int eventCode = m.WParam.ToInt32();
            if (eventCode is PBT_APMRESUMECRITICAL or PBT_APMRESUMESUSPEND
                or PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESTANDBY)
            {
                SystemResumed?.Invoke();
                m.Result = (IntPtr)1; // TRUE: event handled
            }
        }
    }
}
