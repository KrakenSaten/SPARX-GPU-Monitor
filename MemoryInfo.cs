using System.Runtime.InteropServices;

namespace Sparx.GpuMonitor;

/// <summary>
/// Windows commit charge / commit limit via GlobalMemoryStatusEx.
/// Read-only; used for the "Windows committed memory" display.
/// </summary>
public static class MemoryInfo
{
    public static (double CommitUsedGiB, double CommitLimitGiB, uint LoadPercent) GetCommit()
    {
        if (TryGlobalMemoryStatusEx(out MEMORYSTATUSEX status))
        {
            double limitGiB = status.ullTotalPageFile / 1024.0 / 1024.0 / 1024.0;
            double usedGiB = (status.ullTotalPageFile - status.ullAvailPageFile) / 1024.0 / 1024.0 / 1024.0;
            return (usedGiB, limitGiB, status.dwMemoryLoad);
        }

        return (0, 0, 0);
    }

    /// <summary>Physical memory in use / installed for Windows, as shown by Task Manager.</summary>
    public static (double UsedGiB, double TotalGiB) GetPhysical()
    {
        const double GiB = 1024.0 * 1024.0 * 1024.0;
        return TryGlobalMemoryStatusEx(out MEMORYSTATUSEX status)
            ? ((status.ullTotalPhys - status.ullAvailPhys) / GiB, status.ullTotalPhys / GiB)
            : (0, 0);
    }

    private static bool TryGlobalMemoryStatusEx(out MEMORYSTATUSEX status)
    {
        status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusExNative(ref status);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GlobalMemoryStatusEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusExNative([In, Out] ref MEMORYSTATUSEX lpBuffer);
}
