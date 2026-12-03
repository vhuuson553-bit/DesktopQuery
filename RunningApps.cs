using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace DesktopSearch;

internal sealed record RunningApp(int Pid, string Name, string Title, string Path, bool HasWindow,
    bool Minimized, long WorkingSet, DateTime? StartedAt, ImageSource? Icon)
{
    public bool HasTray { get; init; }
    public IntPtr TrayWindow { get; init; }
    public string TrayTooltip { get; init; } = "";
    public double CpuPercent { get; init; }
}

internal enum EndRunningAppResult { Exited, Unavailable, AccessDenied, Failed }

internal static class RunningApps
{
    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiLargeIcon = 0;
    private const uint QueryAndSynchronize = 0x00100000 | 0x1000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const int CoInitMultithreaded = 0;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int CloseGraceMilliseconds = 1200;
    private static readonly int SessionId = ReadSessionId();
    private static readonly ConcurrentDictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CpuGate = new();
    private static readonly Dictionary<int, (TimeSpan CpuTime, long TimestampTicks)> ProcessCpuSamples = [];

    internal static RunningApp[] Enumerate(CancellationToken cancellationToken = default)
    {
        var windows = new Dictionary<int, (string Title, bool Minimized)>();
        WindowsAppActivation.VisitTaskbarWindows((id, _, title, minimized) =>
        {
            var pid = (int)id;
            if (pid != Environment.ProcessId &&
                (!windows.TryGetValue(pid, out var current) || current.Minimized && !minimized))
                windows[pid] = (title, minimized);
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        var trays = TrayApps.Enumerate().ToDictionary(entry => entry.Pid);
        var apps = new List<RunningApp>(windows.Count + trays.Count);
        var com = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
        try
        {
            var canExtractIcon = com >= 0 || com == RpcEChangedMode;
            foreach (var pid in windows.Keys.Union(trays.Keys))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hasWindow = windows.TryGetValue(pid, out var window);
                var hasTray = trays.TryGetValue(pid, out var tray);
                var tooltip = tray.Tooltip ?? "";
                if (ReadApp(pid, hasWindow ? window.Title : tooltip, hasWindow, window.Minimized, canExtractIcon) is { } app)
                {
                    app = app with { HasTray = hasTray, TrayWindow = tray.Window, TrayTooltip = tooltip };
                    apps.Add(app);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            PruneCpuSamples(apps);
            return apps.OrderBy(app => app.HasWindow ? app.Minimized ? 1 : 0 : app.HasTray ? 2 : 3)
                .ThenByDescending(app => app.StartedAt)
                .ThenBy(app => app.Pid)
                .ToArray();
        }
        finally
        {
            if (com >= 0)
                CoUninitialize();
        }
    }

    internal static async Task<bool> RestoreAsync(RunningApp app)
    {
        if (app.Pid == Environment.ProcessId)
            return false;

        try
        {
            using var process = Process.GetProcessById(app.Pid);
            if (process.SessionId != SessionId || app.StartedAt is { } startedAt && process.StartTime != startedAt)
                return false;
        }
        catch (Exception error) when (error is ArgumentException || IsProcessError(error))
        {
            return false;
        }

        var target = FindTaskbarWindow(app.Pid);
        if (target != IntPtr.Zero)
            return await WindowsAppActivation.RestoreAsync(new AppActivationTarget(target, true, (uint)app.Pid));

        // 托盘或无可见任务栏窗口的程序：优先通过重新拉起可执行文件触发单实例置顶唤醒（适配 Win11 现代托盘与 Electron/微信/Everything 等常见软件）。
        if (!string.IsNullOrWhiteSpace(app.Path) && File.Exists(app.Path))
        {
            try
            {
                var workingDir = Path.GetDirectoryName(app.Path);
                Process.Start(new ProcessStartInfo(app.Path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = string.IsNullOrEmpty(workingDir) ? "" : workingDir
                });
                await Task.Delay(250).ConfigureAwait(false);
                var awakened = FindTaskbarWindow(app.Pid);
                if (awakened != IntPtr.Zero)
                    await WindowsAppActivation.RestoreAsync(new AppActivationTarget(awakened, true, (uint)app.Pid));
                return true;
            }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
        }

        if (app.TrayWindow != IntPtr.Zero)
            return await WindowsAppActivation.RestoreAsync(new AppActivationTarget(app.TrayWindow, true, (uint)app.Pid));

        return false;
    }

    private static IntPtr FindTaskbarWindow(int pid)
    {
        var target = IntPtr.Zero;
        var targetMinimized = true;
        WindowsAppActivation.VisitTaskbarWindows((windowPid, window, _, minimized) =>
        {
            if (windowPid != (uint)pid || (target != IntPtr.Zero && (!targetMinimized || minimized)))
                return;
            target = window;
            targetMinimized = minimized;
        });
        return target;
    }

    internal static async Task<EndRunningAppResult> EndAsync(RunningApp app)
    {
        if (app.Pid <= 0 || app.Pid == Environment.ProcessId)
            return EndRunningAppResult.Unavailable;

        // Keep the process object alive while using its PID for the window messages and tree kill.
        using var handle = OpenProcess(QueryAndSynchronize, false, (uint)app.Pid);
        if (handle.IsInvalid)
            return Marshal.GetLastPInvokeError() switch
            {
                ErrorInvalidParameter => EndRunningAppResult.Exited,
                ErrorAccessDenied => EndRunningAppResult.AccessDenied,
                _ => EndRunningAppResult.Failed
            };

        try
        {
            using var process = Process.GetProcessById(app.Pid);
            if (process.HasExited)
                return EndRunningAppResult.Exited;
            if (app.StartedAt is not { } startedAt)
                return EndRunningAppResult.AccessDenied;
            if (process.SessionId != SessionId || process.StartTime != startedAt)
                return EndRunningAppResult.Unavailable;
            if (string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase) ||
                WindowsAppActivation.IsShellProcess(app.Pid))
            {
                // 安全关闭资源管理器的所有文件夹窗口，不强杀桌面/任务栏壳进程
                if (WindowsAppActivation.CloseTaskbarWindows(app.Pid) == 0)
                    return EndRunningAppResult.Exited;

                var explorerGrace = Stopwatch.StartNew();
                while (WindowsAppActivation.HasTaskbarWindow(app.Pid) && explorerGrace.ElapsedMilliseconds < CloseGraceMilliseconds)
                    await Task.Delay((int)Math.Clamp(CloseGraceMilliseconds - explorerGrace.ElapsedMilliseconds, 1, 50))
                        .ConfigureAwait(false);

                return WindowsAppActivation.HasTaskbarWindow(app.Pid)
                    ? EndRunningAppResult.Failed
                    : EndRunningAppResult.Exited;
            }

            WindowsAppActivation.RequestWindowClose(app.Pid, app.TrayWindow);
            var grace = Stopwatch.StartNew();
            while (!process.HasExited && grace.ElapsedMilliseconds < CloseGraceMilliseconds)
                await Task.Delay((int)Math.Clamp(CloseGraceMilliseconds - grace.ElapsedMilliseconds, 1, 50))
                    .ConfigureAwait(false);
            if (process.HasExited)
                return EndRunningAppResult.Exited;

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (IsProcessError(error) && process.HasExited)
            {
                return EndRunningAppResult.Exited;
            }
            return process.WaitForExit(2000) ? EndRunningAppResult.Exited : EndRunningAppResult.Failed;
        }
        catch (ArgumentException)
        {
            return EndRunningAppResult.Exited;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorAccessDenied)
        {
            return EndRunningAppResult.AccessDenied;
        }
        catch (AggregateException error)
        {
            return error.Flatten().InnerExceptions.Any(cause => cause is Win32Exception { NativeErrorCode: ErrorAccessDenied })
                ? EndRunningAppResult.AccessDenied : EndRunningAppResult.Failed;
        }
        catch (Exception error) when (IsProcessError(error))
        {
            return EndRunningAppResult.Failed;
        }
    }

    private static RunningApp? ReadApp(int pid, string title, bool hasWindow, bool minimized, bool canExtractIcon)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.SessionId != SessionId)
                return null;

            var path = WindowsAppActivation.GetExecutablePath(pid) ?? "";
            var name = ReadDisplayName(path) ?? ReadOr(() => process.ProcessName, null) ?? $"进程 {pid}";
            var workingSet = ReadOr(() => process.WorkingSet64, 0L);
            var startedAt = ReadOr<DateTime?>(() => process.StartTime, null);
            var cpuPercent = SampleProcessCpu(pid, ReadOr<TimeSpan?>(() => process.TotalProcessorTime, null));
            if (Icons.Count >= 256)
                Icons.Clear();
            var icon = canExtractIcon && path.Length > 0 ? Icons.GetOrAdd(path, ExtractIcon) : null;
            return new RunningApp(pid, name, title, path, hasWindow, minimized, workingSet, startedAt, icon)
            {
                CpuPercent = cpuPercent
            };
        }
        catch (Exception error) when (error is ArgumentException || IsProcessError(error))
        {
            return null;
        }
    }

    private static string? ReadDisplayName(string path)
    {
        if (path.Length == 0)
            return null;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            return !string.IsNullOrWhiteSpace(version.FileDescription) ? version.FileDescription.Trim() :
                !string.IsNullOrWhiteSpace(version.ProductName) ? version.ProductName.Trim() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    private static ImageSource? ExtractIcon(string path)
    {
        var result = SHGetFileInfo(path, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), ShgfiIcon | ShgfiLargeIcon);
        if (info.Icon == IntPtr.Zero)
            return null;
        try
        {
            if (result == IntPtr.Zero)
                return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally { DestroyIcon(info.Icon); }
    }

    private static double SampleProcessCpu(int pid, TimeSpan? totalCpuTime)
    {
        if (totalCpuTime is not { } cpuTime)
            return 0;

        var nowTicks = Stopwatch.GetTimestamp();
        lock (CpuGate)
        {
            var hasPrev = ProcessCpuSamples.TryGetValue(pid, out var prev);
            ProcessCpuSamples[pid] = (cpuTime, nowTicks);
            if (!hasPrev)
                return 0;

            var elapsedSeconds = (nowTicks - prev.TimestampTicks) / (double)Stopwatch.Frequency;
            if (elapsedSeconds <= 0.05)
                return 0;
            var deltaCpuSeconds = (cpuTime - prev.CpuTime).TotalSeconds;
            if (deltaCpuSeconds < 0)
                return 0;
            return Math.Clamp(deltaCpuSeconds / (elapsedSeconds * Environment.ProcessorCount) * 100.0, 0.0, 100.0);
        }
    }

    private static void PruneCpuSamples(List<RunningApp> apps)
    {
        var alive = new HashSet<int>(apps.Count);
        foreach (var app in apps)
            alive.Add(app.Pid);

        lock (CpuGate)
        {
            if (ProcessCpuSamples.Count <= alive.Count + 8)
                return;
            var stale = ProcessCpuSamples.Keys.Where(pid => !alive.Contains(pid)).ToArray();
            foreach (var pid in stale)
                ProcessCpuSamples.Remove(pid);
        }
    }

    private static T ReadOr<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception error) when (IsProcessError(error)) { return fallback; }
    }

    private static bool IsProcessError(Exception error) => error is Win32Exception or InvalidOperationException or NotSupportedException;

    private static int ReadSessionId()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
}
