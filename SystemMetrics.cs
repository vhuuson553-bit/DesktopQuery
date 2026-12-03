using System.Runtime.InteropServices;

namespace DesktopSearch;

internal readonly record struct SystemMetricsSnapshot(
    double CpuPercent,
    int MemoryLoadPercent,
    ulong TotalMemoryBytes,
    ulong UsedMemoryBytes,
    ulong AvailableMemoryBytes,
    int LogicalProcessors);

internal static class SystemMetrics
{
    private static readonly object Gate = new();
    private static ulong prevIdle;
    private static ulong prevKernel;
    private static ulong prevUser;
    private static bool hasCpuBaseline;
    private static ulong cachedTotalMemory;

    internal static ulong TotalMemoryBytes
    {
        get
        {
            if (cachedTotalMemory != 0)
                return cachedTotalMemory;
            var mem = ReadMemory();
            cachedTotalMemory = mem.TotalPhys;
            return cachedTotalMemory;
        }
    }

    internal static SystemMetricsSnapshot Sample()
    {
        var cpu = SampleCpuPercent();
        var mem = ReadMemory();
        if (mem.TotalPhys != 0)
            cachedTotalMemory = mem.TotalPhys;
        var used = mem.TotalPhys > mem.AvailPhys ? mem.TotalPhys - mem.AvailPhys : 0;
        return new SystemMetricsSnapshot(
            cpu,
            (int)Math.Clamp(mem.MemoryLoad, 0, 100),
            mem.TotalPhys,
            used,
            mem.AvailPhys,
            Environment.ProcessorCount);
    }

    private static double SampleCpuPercent()
    {
        lock (Gate)
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
                return 0;

            var idle = ToUInt64(idleFt);
            var kernel = ToUInt64(kernelFt);
            var user = ToUInt64(userFt);

            if (!hasCpuBaseline)
            {
                prevIdle = idle;
                prevKernel = kernel;
                prevUser = user;
                hasCpuBaseline = true;

                // 首次采样短暂等待 80ms，让用户打开「运行中」页面第一帧就能看到真实 CPU 占用率。
                Thread.Sleep(80);
                if (!GetSystemTimes(out idleFt, out kernelFt, out userFt))
                    return 0;
                idle = ToUInt64(idleFt);
                kernel = ToUInt64(kernelFt);
                user = ToUInt64(userFt);
            }

            var deltaIdle = idle >= prevIdle ? idle - prevIdle : 0;
            var deltaKernel = kernel >= prevKernel ? kernel - prevKernel : 0;
            var deltaUser = user >= prevUser ? user - prevUser : 0;

            prevIdle = idle;
            prevKernel = kernel;
            prevUser = user;

            var total = deltaKernel + deltaUser;
            if (total == 0)
                return 0;
            var busy = total > deltaIdle ? total - deltaIdle : 0;
            return Math.Clamp(busy * 100.0 / total, 0.0, 100.0);
        }
    }

    private static MemoryStatusEx ReadMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref status);
        return status;
    }

    private static ulong ToUInt64(FileTime ft) => ((ulong)ft.High << 32) | ft.Low;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
