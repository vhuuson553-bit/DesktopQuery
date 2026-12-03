using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DesktopSearch;

internal readonly record struct TrayEntry(int Pid, string Tooltip, IntPtr Window);

internal static class TrayApps
{
    private const uint TbGetButton = 0x400 + 23;
    private const uint TbButtonCount = 0x400 + 24;
    private const uint TbGetButtonInfo = 0x400 + 63; // Unicode
    private const uint TbGetString = 0x400 + 91; // Unicode
    private const byte TbStateHidden = 0x08;
    private const uint TbifTextByIndex = 0x80000002;
    private const int ButtonSize = 32;
    private const int ButtonInfoSize = 48;
    private const int TooltipCharacters = 128; // NOTIFYICONDATAW.szTip
    private const uint ProcessVmAccess = 0x0008 | 0x0010 | 0x0020;
    private const int ErrorAccessDenied = 5;
    private const string ToolbarClass = "ToolbarWindow32";
    private const string ModernTrayClass = "WinUIDesktopWin32WindowClass";

    internal static IReadOnlyList<TrayEntry> Enumerate()
    {
        // The Explorer toolbar records below use the 64-bit ABI.
        if (!Environment.Is64BitProcess)
            return Array.Empty<TrayEntry>();

        var entries = new Dictionary<int, TrayEntry>();
        var explorerAccessDenied = false;
        var tray = FindWindow("Shell_TrayWnd", null);
        var notify = FindChild(tray, "TrayNotifyWnd");
        var pager = FindChild(notify, "SysPager");
        var overflow = FindWindow("NotifyIconOverflowWindow", null);
        var toolbars = new List<IntPtr>();
        AddToolbars(notify, toolbars);
        AddToolbars(pager, toolbars);
        AddToolbars(overflow, toolbars);
        for (var secondary = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_SecondaryTrayWnd", null);
             secondary != IntPtr.Zero;
             secondary = FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null))
        {
            EnumChildWindows(secondary, (window, _) =>
            {
                if (HasClass(window, ToolbarClass))
                    toolbars.Add(window);
                return true;
            }, IntPtr.Zero);
        }

        foreach (var toolbar in toolbars)
        {
            try
            {
                explorerAccessDenied |= !ReadToolbar(toolbar, entries);
            }
            catch (Exception error) when (error is ExternalException or InvalidOperationException)
            {
                // Explorer can recreate its windows between polls. Keep entries already read.
            }
        }

        if (explorerAccessDenied || FindWindow("TopLevelWindowForOverflowXamlIsland", null) != IntPtr.Zero ||
            HasModernTray(tray) || (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && toolbars.Count == 0))
        {
            foreach (var entry in EnumerateFromRegistry())
                entries.TryAdd(entry.Pid, entry);
        }
        return entries.Values.ToArray();
    }

    // Returns false only when Explorer's process handle was denied.
    private static bool ReadToolbar(IntPtr toolbar, Dictionary<int, TrayEntry> entries)
    {
        if (GetWindowThreadProcessId(toolbar, out var explorerPid) == 0 || explorerPid == 0)
            return true;

        using var process = OpenProcess(ProcessVmAccess, false, explorerPid);
        if (process.IsInvalid)
            return Marshal.GetLastPInvokeError() != ErrorAccessDenied;

        const uint timeoutFlags = 0x0001 | 0x0002 | 0x0020; // BLOCK, ABORTIFHUNG, ERRORONEXIT
        if (SendMessageTimeout(toolbar, TbButtonCount, IntPtr.Zero, IntPtr.Zero, timeoutFlags, 150, out var count) == IntPtr.Zero ||
            count.ToInt64() <= 0)
            return true;

        var memory = VirtualAllocEx(process, IntPtr.Zero, ButtonInfoSize + TooltipCharacters * sizeof(char), 0x3000, 0x04);
        if (memory == IntPtr.Zero)
            return true;

        try
        {
            var button = new byte[ButtonSize];
            var owner = new byte[sizeof(long)];
            var text = new byte[TooltipCharacters * sizeof(char)];
            var info = new byte[ButtonInfoSize];
            for (var index = 0; index < count.ToInt64(); index++)
            {
                if (GetWindowThreadProcessId(toolbar, out var currentPid) == 0 || currentPid != explorerPid)
                    break;
                // Wait for each pointer-bearing message to finish before reusing or freeing its buffer.
                if (SendMessage(toolbar, TbGetButton, (IntPtr)index, memory) == IntPtr.Zero ||
                    !ReadMemory(process, memory, button))
                    continue;

                // x64 TBBUTTON: fsState at 8, dwData at 16, iString at 24.
                var data = (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(button.AsSpan(16));
                if (data == IntPtr.Zero || !ReadMemory(process, data, owner))
                    continue;

                var window = (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(owner); // TRAYDATA starts with HWND.
                if (!IsWindow(window) || GetWindowThreadProcessId(window, out var pid) == 0 ||
                    pid == 0 || pid == explorerPid || pid == Environment.ProcessId)
                    continue;

                if (entries.TryGetValue((int)pid, out var existing) && existing.Tooltip.Length > 0)
                    continue;
                var tooltip = (button[8] & TbStateHidden) == 0
                    ? ReadTooltip(toolbar, process, index, BinaryPrimitives.ReadInt64LittleEndian(button.AsSpan(24)),
                        memory, info, text)
                    : "";
                if (existing.Pid == 0 || tooltip.Length > 0)
                    entries[(int)pid] = new TrayEntry((int)pid, tooltip, window);
            }
        }
        finally
        {
            VirtualFreeEx(process, memory, 0, 0x8000); // MEM_RELEASE
        }
        return true;
    }

    private static string ReadTooltip(IntPtr toolbar, SafeProcessHandle process, int index, long stringValue,
        IntPtr memory, byte[] info, byte[] text)
    {
        if (stringValue > ushort.MaxValue && ReadMemory(process, (IntPtr)stringValue, text))
        {
            var tooltip = DecodeTooltip(text);
            if (tooltip.Length > 0)
                return tooltip;
        }

        var textAddress = IntPtr.Add(memory, ButtonInfoSize);
        if (stringValue is >= 0 and <= ushort.MaxValue &&
            SendMessage(toolbar, TbGetString, (IntPtr)((stringValue << 16) | TooltipCharacters), textAddress).ToInt64() > 0 &&
            ReadMemory(process, textAddress, text))
            return DecodeTooltip(text);

        // x64 TBBUTTONINFOW: cbSize, dwMask, pszText, cchText.
        BinaryPrimitives.WriteInt32LittleEndian(info, ButtonInfoSize);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(4), TbifTextByIndex);
        BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(32), textAddress.ToInt64());
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(40), TooltipCharacters);
        // Clear the first WCHAR in case the toolbar returns details without any text.
        if (!WriteProcessMemory(process, textAddress, new byte[sizeof(char)], sizeof(char), out var cleared) ||
            cleared != sizeof(char) ||
            !WriteProcessMemory(process, memory, info, (nuint)info.Length, out var written) ||
            written != (nuint)info.Length ||
            SendMessage(toolbar, TbGetButtonInfo, (IntPtr)index, memory).ToInt64() < 0 ||
            !ReadMemory(process, textAddress, text))
            return "";
        return DecodeTooltip(text);
    }

    private static string DecodeTooltip(byte[] text)
    {
        var value = Encoding.Unicode.GetString(text);
        var end = value.IndexOf('\0');
        return (end < 0 ? value : value[..end]).Trim();
    }

    internal static IReadOnlyList<TrayEntry> EnumerateFromRegistry()
    {
        var entries = new List<TrayEntry>();
        var tooltips = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (settings is null)
                return entries;
            foreach (var key in settings.GetSubKeyNames())
            {
                try
                {
                    using var icon = settings.OpenSubKey(key);
                    if (icon?.GetValue("ExecutablePath") is not string executable ||
                        NormalizeRegistryPath(executable) is not { } path)
                        continue;
                    var tooltip = (icon.GetValue("InitialTooltip") as string)?.Trim() ?? "";
                    if (!tooltips.TryGetValue(path, out var first) || first.Length == 0)
                        tooltips[path] = tooltip;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
                {
                    // A key may disappear or be unreadable during enumeration.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Any successfully read paths are still usable.
        }
        if (tooltips.Count == 0)
            return entries;

        int sessionId;
        Process[] processes;
        try
        {
            using var current = Process.GetCurrentProcess();
            sessionId = current.SessionId;
            processes = Process.GetProcesses();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return entries;
        }

        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    var pid = process.Id;
                    if (pid == 0 || pid == Environment.ProcessId || process.SessionId != sessionId ||
                        string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (WindowsAppActivation.GetExecutablePath(pid) is { } path && !process.HasExited &&
                        tooltips.TryGetValue(path, out var tooltip))
                        entries.Add(new TrayEntry(pid, tooltip, IntPtr.Zero));
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Processes can exit or become inaccessible while querying their paths.
                }
            }
        }
        return entries;
    }

    private static string? NormalizeRegistryPath(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        var end = path.IndexOf('}');
        if (path.StartsWith('{') && end > 0 &&
            Guid.TryParse(path.AsSpan(0, end + 1), out var folder) &&
            path.Length > end + 2 && path[end + 1] == '\\')
        {
            var result = SHGetKnownFolderPath(in folder, 0x4000, IntPtr.Zero, out var knownPath); // KF_FLAG_DONT_VERIFY
            try
            {
                if (result < 0 || Marshal.PtrToStringUni(knownPath) is not { } root)
                    return null;
                path = Path.Combine(root, path[(end + 2)..]);
            }
            finally
            {
                Marshal.FreeCoTaskMem(knownPath);
            }
        }
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
    }

    private static void AddToolbars(IntPtr parent, List<IntPtr> toolbars)
    {
        if (parent == IntPtr.Zero)
            return;
        for (var toolbar = FindChild(parent, ToolbarClass); toolbar != IntPtr.Zero;
             toolbar = FindWindowEx(parent, toolbar, ToolbarClass, null))
            toolbars.Add(toolbar);
    }

    private static bool HasModernTray(IntPtr tray)
    {
        if (GetWindowThreadProcessId(tray, out var shellPid) == 0)
            return false;

        for (var window = FindWindow(ModernTrayClass, null); window != IntPtr.Zero;
             window = FindWindowEx(IntPtr.Zero, window, ModernTrayClass, null))
        {
            if (GetWindowThreadProcessId(window, out var pid) != 0 && pid == shellPid)
                return true;
        }

        var found = false;
        EnumChildWindows(tray, (window, _) => !(found = HasClass(window, ModernTrayClass)), IntPtr.Zero);
        return found;
    }

    private static bool HasClass(IntPtr window, string name)
    {
        var className = new StringBuilder(64);
        return GetClassName(window, className, className.Capacity) != 0 && className.ToString() == name;
    }

    private static IntPtr FindChild(IntPtr parent, string name) =>
        parent == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(parent, IntPtr.Zero, name, null);

    private static bool ReadMemory(SafeProcessHandle process, IntPtr address, byte[] buffer) =>
        ReadProcessMemory(process, address, buffer, (nuint)buffer.Length, out var read) && read == (nuint)buffer.Length;

    private delegate bool WindowVisitor(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int capacity);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, WindowVisitor callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint pid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAllocEx(SafeProcessHandle process, IntPtr address, nuint size,
        uint allocationType, uint protection);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualFreeEx(SafeProcessHandle process, IntPtr address, nuint size, uint freeType);

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, [Out] byte[] buffer,
        nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll")]
    private static extern bool WriteProcessMemory(SafeProcessHandle process, IntPtr address, byte[] buffer,
        nuint size, out nuint bytesWritten);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);
}
