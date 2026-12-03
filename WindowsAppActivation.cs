using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopSearch;

internal readonly record struct AppActivationTarget(IntPtr Window, bool Detected, uint ProcessId);

internal static class WindowsAppActivation
{
    private const uint DwmaCloaked = 14;
    private const uint WmNull = 0;
    private const uint WmClose = 0x0010;
    private const int MinimumWindowSize = 60;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private const uint GwOwner = 4;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int SwRestore = 9;
    private static readonly Guid PropertyStoreId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey AppIdKey = new() { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Property = 5 };
    private static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "pwsh", "powershell", "wscript", "cscript", "rundll32", "dllhost", "python", "pythonw", "java", "javaw", "dotnet"
    };

    public static bool CanIdentify(DesktopEntry file) => Path.GetExtension(file.Path).ToLowerInvariant()
        is ".exe" or ".com" or ".lnk" or ".appref-ms";

    public static AppActivationTarget Find(DesktopEntry entry)
    {
        var identity = Resolve(entry);
        if (identity is null)
            return default;

        var processes = new Dictionary<uint, ProcessIdentity>();
        var best = default(AppActivationTarget);
        var bestScore = -1;
        EnumWindows((window, _) =>
        {
            var extendedStyle = GetWindowLong(window, GwlExStyle);
            if ((extendedStyle & (WsExToolWindow | WsExNoActivate)) != 0 || GetWindow(window, GwOwner) != IntPtr.Zero)
                return true;

            var visible = IsWindowVisible(window);
            var minimized = IsIconic(window);
            if ((!visible && !minimized) || IsCloaked(window))
                return true;
            if (!HasUsableBounds(window, minimized))
                return true;

            var title = ReadTitle(window);
            GetWindowThreadProcessId(window, out var pid);
            if (pid == 0)
                return true;
            if (!processes.TryGetValue(pid, out var process))
                processes[pid] = process = ReadProcess(pid, identity.AppId is not null);

            var appId = identity.AppId is null ? null : ReadWindowAppId(window) ?? process.AppId;
            var appIdMatch = identity.AppId is not null && EqualsIgnoreCase(appId, identity.AppId);
            var exeMatch = identity.MatchesExecutable(process.Executable);
            var titleMatch = title.Equals(identity.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                title.EndsWith(" - " + identity.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith(identity.DisplayName + " - ", StringComparison.OrdinalIgnoreCase);
            if (!appIdMatch && (!exeMatch || (identity.TitleRequired && !titleMatch)))
                return true;

            var score = (appIdMatch ? 100 : 0) + (titleMatch ? 25 : 0) + (visible ? 12 : 0) + (minimized ? 0 : 3);
            if (score > bestScore)
            {
                bestScore = score;
                best = new AppActivationTarget(window, true, pid);
            }
            return true;
        }, IntPtr.Zero);

        if (best.Detected)
            return best;
        if (identity.AppId?.Contains('!') == true)
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var pid = (uint)process.Id;
                    if (EqualsIgnoreCase(identity.AppId, ReadProcess(pid, true).AppId))
                        return new AppActivationTarget(IntPtr.Zero, true, pid);
                }
            }
        }
        if (identity.ExecutableName is not { } name)
            return default;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
        {
            using (process)
            {
                var pid = (uint)process.Id;
                if (identity.MatchesExecutable(ReadProcess(pid, false).Executable))
                    return new AppActivationTarget(IntPtr.Zero, true, pid);
            }
        }
        return default;
    }

    internal static void VisitTaskbarWindows(Action<uint, IntPtr, string, bool> visit, CancellationToken cancellationToken = default)
    {
        var shellWindow = GetShellWindow();
        EnumWindows((window, _) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return false;
            if (window == shellWindow || (GetWindowLong(window, GwlExStyle) & WsExToolWindow) != 0 ||
                GetWindow(window, GwOwner) != IntPtr.Zero)
                return true;

            var minimized = IsIconic(window);
            if ((!IsWindowVisible(window) && !minimized) || !TryGetCloaked(window, out var cloaked) || cloaked != 0 ||
                !HasUsableBounds(window, minimized))
                return true;

            var title = ReadTitle(window).Trim();
            if (title.Length != 0 && GetWindowThreadProcessId(window, out var pid) != 0 && pid != 0)
                visit(pid, window, title, minimized);
            return true;
        }, IntPtr.Zero);
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static string? GetExecutablePath(int pid) => ReadProcess((uint)pid, false).Executable;

    internal static bool IsShellProcess(int pid) =>
        GetWindowThreadProcessId(GetShellWindow(), out var shellPid) != 0 && shellPid == (uint)pid;

    internal static int CloseTaskbarWindows(int pid)
    {
        if (pid <= 0)
            return 0;

        var targets = new List<IntPtr>();
        VisitTaskbarWindows((windowPid, window, _, _) =>
        {
            if (windowPid == (uint)pid)
                targets.Add(window);
        });

        foreach (var window in targets)
            PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);

        return targets.Count;
    }

    internal static bool HasTaskbarWindow(int pid)
    {
        var found = false;
        VisitTaskbarWindows((windowPid, _, _, _) =>
        {
            if (windowPid == (uint)pid)
                found = true;
        });
        return found;
    }

    internal static void RequestWindowClose(int pid, IntPtr trayWindow)
    {
        if (pid <= 0 || IsShellProcess(pid) ||
            string.Equals(Path.GetFileName(GetExecutablePath(pid)), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            return;

        EnumWindows((window, _) =>
        {
            if (window != trayWindow && (IsWindowVisible(window) || IsIconic(window)) && !IsCloaked(window) &&
                GetWindow(window, GwOwner) == IntPtr.Zero &&
                GetWindowThreadProcessId(window, out var ownerPid) != 0 && ownerPid == (uint)pid)
                PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);

        if (trayWindow != IntPtr.Zero &&
            GetWindowThreadProcessId(trayWindow, out var trayPid) != 0 && trayPid == (uint)pid)
            PostMessage(trayWindow, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    public static async Task<bool> RestoreAsync(AppActivationTarget app)
    {
        var window = app.Window;
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId != app.ProcessId ||
            !IsWindowVisible(window) || IsCloaked(window) || !IsResponsive(window))
            return false;

        var popup = GetLastActivePopup(window);
        var target = popup != IntPtr.Zero && IsWindowVisible(popup) && !IsCloaked(popup) ? popup : window;
        if (target != window && !IsResponsive(target))
            return false;
        if (!IsWindowVisible(window) || (IsIconic(window) && !ShowWindowAsync(window, SwRestore)))
            return false;
        if (!SetForegroundWindow(target))
            return false;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(45);
            GetWindowThreadProcessId(GetForegroundWindow(), out var foregroundId);
            if (foregroundId == app.ProcessId && IsWindowVisible(window) && !IsIconic(window))
                return true;
        }
        return false;
    }

    private static bool IsCloaked(IntPtr window) => TryGetCloaked(window, out var cloaked) && cloaked != 0;

    private static bool TryGetCloaked(IntPtr window, out int cloaked) =>
        DwmGetWindowAttribute(window, DwmaCloaked, out cloaked, sizeof(int)) == 0;

    private static bool IsResponsive(IntPtr window) =>
        SendMessageTimeout(window, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung | SmtoBlock, 120, out _) != IntPtr.Zero;

    private static bool HasUsableBounds(IntPtr window, bool minimized) =>
        TryGetWindowBounds(window, minimized, out var bounds) &&
        bounds.Right - bounds.Left >= MinimumWindowSize && bounds.Bottom - bounds.Top >= MinimumWindowSize;

    private static bool TryGetWindowBounds(IntPtr window, bool minimized, out WindowRect bounds)
    {
        if (!minimized)
            return GetWindowRect(window, out bounds);

        // Use the restore bounds because a minimized window's current rectangle can be too small.
        var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
        var found = GetWindowPlacement(window, ref placement);
        bounds = placement.NormalPosition;
        return found;
    }

    private static AppIdentity? Resolve(DesktopEntry entry)
    {
        if (!CanIdentify(entry))
            return null;
        var extension = Path.GetExtension(entry.Path);
        var fromLink = DesktopSurface.IsShellLink(entry.Path);
        var link = fromLink ? WindowsDesktopView.ReadLaunchShortcut(entry.Path) : null;
        var target = link?.Target ?? entry.Path;
        var arguments = link?.Arguments ?? "";
        var targetAppId = WindowsDesktopView.LaunchAppId(target) ?? WindowsDesktopView.LaunchAppId(arguments.Trim().Trim('"'));
        var appId = targetAppId ?? (fromLink || extension.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase)
            ? ReadFileAppId(entry.Path) : null);
        var executable = targetAppId is null && Path.IsPathFullyQualified(target) &&
            Path.GetExtension(target).ToLowerInvariant() is ".exe" or ".com"
            ? Path.GetFullPath(target) : null;
        string? installRoot = null;
        string? executableName = executable is null ? null : Path.GetFileName(executable);

        // Squirrel shortcuts start Update.exe and identify the real rotating app executable in their arguments.
        if (executableName?.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) == true &&
            ReadProcessStart(arguments) is { } child)
        {
            installRoot = Path.GetDirectoryName(executable);
            executable = null;
            executableName = child;
        }

        if (appId is null && executableName is null)
            return null;
        var useTitle = executableName is not null &&
            ((!string.IsNullOrWhiteSpace(arguments) && SharedHosts.Contains(Path.GetFileNameWithoutExtension(executableName))) ||
                arguments.Contains("--app-id", StringComparison.OrdinalIgnoreCase) ||
                arguments.Contains("--app=", StringComparison.OrdinalIgnoreCase));
        return new AppIdentity(executable, executableName, installRoot, appId,
            Path.GetFileNameWithoutExtension(entry.Name), useTitle);
    }

    private static string? ReadProcessStart(string arguments)
    {
        if (arguments.Length == 0)
            return null;
        var argv = CommandLineToArgv("program " + arguments, out var count);
        if (argv == IntPtr.Zero)
            return null;
        try
        {
            for (var i = 1; i < count - 1; i++)
            {
                var argument = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                if (!EqualsIgnoreCase(argument, "--processStart"))
                    continue;
                var next = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, (i + 1) * IntPtr.Size));
                return next is not null && Path.GetExtension(next).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(next) : null;
            }
            return null;
        }
        finally { LocalFree(argv); }
    }

    private static string ReadTitle(IntPtr window)
    {
        var text = new StringBuilder(512);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private static ProcessIdentity ReadProcess(uint pid, bool readAppId)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero)
            return default;
        try
        {
            var buffer = new StringBuilder(1024);
            uint capacity = (uint)buffer.Capacity;
            var executable = QueryFullProcessImageName(handle, 0, buffer, ref capacity) ? buffer.ToString() : null;
            if (!readAppId)
                return new ProcessIdentity(executable, null);
            buffer.Clear();
            capacity = (uint)buffer.Capacity;
            return new ProcessIdentity(executable, GetApplicationUserModelId(handle, ref capacity, buffer) == 0
                ? buffer.ToString() : null);
        }
        finally { CloseHandle(handle); }
    }

    private static string? ReadFileAppId(string path)
    {
        if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, PropertyStoreId, out var store) < 0)
            return null;
        return ReadAppId(store);
    }

    private static string? ReadWindowAppId(IntPtr window)
    {
        if (SHGetPropertyStoreForWindow(window, PropertyStoreId, out var store) < 0)
            return null;
        return ReadAppId(store);
    }

    private static string? ReadAppId(IPropertyStore? store)
    {
        if (store is null)
            return null;
        try
        {
            var status = store.GetValue(AppIdKey, out var value);
            try { return status >= 0 && value.Type == 31 ? Marshal.PtrToStringUni(value.Value) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static bool EqualsIgnoreCase(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private readonly record struct ProcessIdentity(string? Executable, string? AppId);

    private sealed record AppIdentity(string? Executable, string? ExecutableName, string? InstallRoot,
        string? AppId, string DisplayName, bool TitleRequired)
    {
        public bool MatchesExecutable(string? candidate) => candidate is not null &&
            (Executable is not null && EqualsIgnoreCase(Executable, candidate) ||
                InstallRoot is not null && candidate.StartsWith(InstallRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                EqualsIgnoreCase(Path.GetFileName(candidate), ExecutableName));
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount();
        [PreserveSig] int GetAt();
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Property; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Value;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public uint Length, Flags, ShowCommand;
        public int MinX, MinY, MaxX, MaxY;
        public WindowRect NormalPosition;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr window, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out UIntPtr result);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int length);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder filename, ref uint capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint capacity, StringBuilder appId);
    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgv(string commandLine, out int count);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, uint flags, in Guid iid, out IPropertyStore? store);
    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, in Guid iid, out IPropertyStore? store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
