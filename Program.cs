using System.Threading;

namespace Sparx.GpuMonitor;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\SPARX-GPU-Monitor-SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (Array.Exists(args, a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
                return SelfTest.Run();

            // --restart-drill: end-to-end rehearsal of the automatic restart (logs only, never restarts,
            // separate log folder). Runs beside a normal instance.
            bool drill = Array.Exists(args, a => string.Equals(a, "--restart-drill", StringComparison.OrdinalIgnoreCase));

            using var mutex = new Mutex(true, SingleInstanceMutexName + (drill ? "-Drill" : string.Empty), out bool createdNew);
            if (!createdNew)
                return 0; // another instance is already running

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Must be set before any Control is created on this thread.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            using var controller = new AppController(drill);
            controller.Run();
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(Path.GetTempPath(), "sparx-gpu-monitor-crash.txt"),
                    ex.ToString());
            }
            catch
            {
                // nothing more we can do
            }

            return 1;
        }
    }
}
