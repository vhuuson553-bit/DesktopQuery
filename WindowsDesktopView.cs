using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace DesktopSearch;

internal sealed record ShortcutLaunchInfo(string Target, string Arguments);
internal sealed record ExplorerFolder(string Path, IntPtr Window, IntPtr View);

internal static class WindowsDesktopView
{
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid EnumItemsHandler = new("94F60519-2850-4924-AA5A-D15E84868039");
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    private const string RecycleBin = "::{645FF040-5081-101B-9F08-00AA002F954E}";
    private const uint FileSystem = 0x40000000;
    private const uint Folder = 0x20000000;
    private const uint Link = 0x00010000;

    internal static bool IsFavoriteLocation(string target) =>
        target.Equals(ThisPc, StringComparison.OrdinalIgnoreCase) ||
        target.Equals(RecycleBin, StringComparison.OrdinalIgnoreCase);

    internal static IntPtr ExplorerAtCursor(IntPtr floatingBall, IntPtr dropHighlight = default)
    {
        const uint rootAncestor = 2, nextWindow = 2, cloakedAttribute = 14;
        if (!GetCursorPos(out var cursor))
            return IntPtr.Zero;

        var window = GetAncestor(WindowFromPoint(cursor), rootAncestor);
        if (window != floatingBall && window != dropHighlight)
            return IsExplorerWindow(window) ? window : IntPtr.Zero;

        // The ball itself is topmost at the drop point. Stop at the first
        // visible window beneath it, even when that window is not Explorer.
        var visited = new HashSet<IntPtr> { window };
        while ((window = GetWindow(window, nextWindow)) != IntPtr.Zero && visited.Add(window))
        {
            if (window == floatingBall || window == dropHighlight || !IsWindowVisible(window) || IsIconic(window) ||
                (DwmGetWindowAttribute(window, cloakedAttribute, out int cloaked, sizeof(int)) == 0 && cloaked != 0) ||
                !GetWindowRect(window, out var bounds) ||
                cursor.X < bounds.Left || cursor.X >= bounds.Right || cursor.Y < bounds.Top || cursor.Y >= bounds.Bottom)
                continue;
            return IsExplorerWindow(window) ? window : IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    internal static (int Left, int Top, int Right, int Bottom)? ExplorerBounds(IntPtr explorer)
    {
        const uint extendedFrameBounds = 9;
        if (DwmGetWindowAttribute(explorer, extendedFrameBounds, out NativeRect native, Marshal.SizeOf<NativeRect>()) != 0 &&
            !GetWindowRect(explorer, out native))
            return null;
        return VisibleBounds(native);
    }

    internal static (int Left, int Top, int Right, int Bottom)? ExplorerViewBounds(ExplorerFolder folder) =>
        IsWindowVisible(folder.View) && GetAncestor(folder.View, 2) == folder.Window &&
        GetWindowRect(folder.View, out var bounds) ? VisibleBounds(bounds) : null;

    private static (int Left, int Top, int Right, int Bottom)? VisibleBounds(NativeRect bounds) =>
        bounds.Right > bounds.Left && bounds.Bottom > bounds.Top
            ? (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)
            : null;

    private static bool IsExplorerWindow(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return false;
        var className = new StringBuilder(64);
        return GetClassName(window, className, className.Capacity) > 0 &&
            className.ToString() is "CabinetWClass" or "ExploreWClass";
    }

    internal static Task<ExplorerFolder?> ReadExplorerFolderAsync(IntPtr explorer)
    {
        // Explorer's automation objects need an STA, while its COM calls can
        // take time when a folder is loading.
        var completion = new TaskCompletionSource<ExplorerFolder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(ReadExplorerFolder(explorer)); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static ExplorerFolder? ReadExplorerFolder(IntPtr explorer)
    {
        IShellWindows? windows = null;
        try
        {
            windows = (IShellWindows?)Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass, throwOnError: true)!);
            if (windows is null || windows.GetCount(out var count) < 0)
                return null;
            for (var i = 0; i < count; i++)
            {
                object? shellWindow = null;
                try
                {
                    if (windows.Item(i, out shellWindow) == 0 && shellWindow is IServiceProvider services &&
                        FolderFromBrowser(services, explorer) is { } folder)
                        return folder;
                }
                catch (Exception error) when (error is COMException or InvalidCastException) { }
                finally { Release(shellWindow); }
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { }
        finally { Release(windows); }
        return null;
    }

    private static ExplorerFolder? FolderFromBrowser(IServiceProvider services, IntPtr explorer)
    {
        const uint rootAncestor = 2, fileSystemPath = 0x80058000;
        IShellBrowser? browser = null;
        object? shellView = null;
        IPersistFolder2? folder = null;
        IShellItem? item = null;
        var folderId = IntPtr.Zero;
        try
        {
            if (services.QueryService(TopLevelBrowser, typeof(IShellBrowser).GUID, out browser) < 0 ||
                browser is null || browser.GetWindow(out var browserWindow) < 0 ||
                GetAncestor(browserWindow, rootAncestor) != explorer ||
                browser.QueryActiveShellView(out shellView) < 0 ||
                shellView is not IShellViewWindow viewWindow || viewWindow.GetWindow(out var viewHandle) < 0 ||
                !IsWindowVisible(viewHandle) || shellView is not IFolderView view ||
                view.GetFolder(typeof(IPersistFolder2).GUID, out folder) < 0 || folder is null ||
                folder.GetCurFolder(out folderId) < 0 || folderId == IntPtr.Zero ||
                SHCreateItemFromIDList(folderId, typeof(IShellItem).GUID, out item) < 0 || item is null)
                return null;
            return NameOf(item, fileSystemPath) is { } path && Path.IsPathFullyQualified(path)
                ? new ExplorerFolder(path, explorer, viewHandle)
                : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(folderId);
            Release(item);
            Release(folder);
            Release(shellView);
            Release(browser);
        }
    }

    public static List<DesktopSurfaceItem>? TryRead()
    {
        IShellWindows? windows = null;
        object? desktop = null;
        IShellBrowser? browser = null;
        object? activeView = null;
        IShellItemArray? items = null;
        try
        {
            windows = (IShellWindows?)Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass, throwOnError: true)!);
            object location = 0;
            object? root = null;
            // SWC_DESKTOP | SWFO_NEEDDISPATCH identifies Explorer's live desktop view.
            if (windows is null || windows.FindWindowSW(ref location, ref root, 8, out _, 1, out desktop) != 0 ||
                desktop is not IServiceProvider services ||
                services.QueryService(TopLevelBrowser, typeof(IShellBrowser).GUID, out browser) < 0 ||
                browser is null || browser.QueryActiveShellView(out activeView) < 0 ||
                activeView is not IFolderView view ||
                view.Items(2, typeof(IShellItemArray).GUID, out items) < 0 || items is null ||
                items.GetCount(out var count) < 0)
                return null;

            var entries = new List<DesktopSurfaceItem>();
            for (uint i = 0; i < count; i++)
            {
                if (items.GetItemAt(i, out var item) < 0 || item is null)
                    continue;
                try
                {
                    if (Describe(item) is { } entry)
                        entries.Add(entry);
                }
                finally { Release(item); }
            }
            return entries;
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            Release(items);
            Release(activeView);
            Release(browser);
            Release(desktop);
            Release(windows);
        }
    }

    public static IReadOnlyList<DesktopSurfaceItem> ReadFolder(string target)
    {
        IShellItem? folder = null;
        IEnumShellItems? children = null;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(target, IntPtr.Zero, typeof(IShellItem).GUID, out folder));
            if (folder is null)
                throw new DirectoryNotFoundException();
            Marshal.ThrowExceptionForHR(folder.BindToHandler(IntPtr.Zero, EnumItemsHandler, typeof(IEnumShellItems).GUID, out children));
            var entries = new List<DesktopSurfaceItem>();
            if (children is null)
                return entries;
            while (true)
            {
                var status = children.Next(1, out var item, out var count);
                try
                {
                    Marshal.ThrowExceptionForHR(status);
                    if (count == 0 || item is null)
                        break;
                    if (Describe(item) is { } entry)
                        entries.Add(entry);
                }
                finally { Release(item); }
            }
            return entries;
        }
        finally
        {
            Release(children);
            Release(folder);
        }
    }

    public static BrowseLocation? ReadShortcutFolder(string title, string path)
    {
        object? instance = null;
        IShellItem? target = null;
        var id = IntPtr.Zero;
        try
        {
            instance = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClass, throwOnError: true)!);
            if (instance is not IPersistFile storage || instance is not IShellLink link)
                return null;
            storage.Load(path, 0);
            if (link.GetIdList(out id) < 0 || id == IntPtr.Zero ||
                SHCreateItemFromIDList(id, typeof(IShellItem).GUID, out target) < 0 || target is null ||
                Describe(target) is not { } entry)
                return null;
            if (entry.IsDirectory)
                return new BrowseLocation(title, entry.Target, entry.Path);
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!string.Equals(entry.Path, explorer, StringComparison.OrdinalIgnoreCase))
                return null;
            var arguments = new StringBuilder(2048);
            if (link.GetArguments(arguments, arguments.Capacity) < 0)
                return new BrowseLocation(title, ThisPc, null);
            var command = arguments.ToString();
            return LaunchAppId(command.Trim().Trim('"')) is null ? ReadExplorerLocation(title, command) : null;
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (id != IntPtr.Zero)
                Marshal.FreeCoTaskMem(id);
            Release(target);
            Release(instance);
        }
    }

    public static ShortcutLaunchInfo? ReadLaunchShortcut(string path)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            if (Type.GetTypeFromProgID("WScript.Shell") is not { } type)
                return null;
            shell = Activator.CreateInstance(type);
            shortcut = ((dynamic)shell!).CreateShortcut(path);
            return new ShortcutLaunchInfo((string)((dynamic)shortcut!).TargetPath, (string)((dynamic)shortcut).Arguments);
        }
        catch (COMException) { return null; }
        finally
        {
            Release(shortcut);
            Release(shell);
        }
    }

    public static string? LaunchAppId(string target)
    {
        const string appsFolder = "shell:AppsFolder\\";
        const string folderGuid = "::{4234D49B-0245-4DF3-B780-3893943456E1}\\";
        var id = target.StartsWith(appsFolder, StringComparison.OrdinalIgnoreCase) ? target[appsFolder.Length..] :
            target.StartsWith(folderGuid, StringComparison.OrdinalIgnoreCase) ? target[folderGuid.Length..] : null;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static BrowseLocation ReadExplorerLocation(string title, string arguments)
    {
        var location = arguments.Trim();
        var select = false;
        while (location.StartsWith('/') && location.IndexOf(',') is var comma && comma >= 0)
        {
            select |= location[..comma].Equals("/select", StringComparison.OrdinalIgnoreCase);
            location = location[(comma + 1)..].TrimStart();
        }
        location = Environment.ExpandEnvironmentVariables(location.Trim('"'));
        if (location.Length == 0)
            return new BrowseLocation(title, ThisPc, null);
        if (!Path.IsPathFullyQualified(location))
            return new BrowseLocation(title, location, null);
        if (select && Path.GetDirectoryName(location) is { } parent)
            location = parent;
        return new BrowseLocation(title, location, location);
    }

    private static DesktopSurfaceItem? Describe(IShellItem item)
    {
        var name = NameOf(item, 0); // SIGDN_NORMALDISPLAY
        var target = NameOf(item, 0x80028000); // SIGDN_DESKTOPABSOLUTEPARSING
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(target))
            return null;
        item.GetAttributes(FileSystem | Folder | Link, out var attributes);
        var path = (attributes & FileSystem) != 0 ? NameOf(item, 0x80058000) : null;
        var shortcut = (attributes & Link) != 0 || (path is not null && DesktopSurface.IsShortcut(path));
        var directory = (attributes & Folder) != 0 && (path is null || Directory.Exists(path));
        return new DesktopSurfaceItem(name, target, path, directory, shortcut);
    }

    private static string? NameOf(IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out var text) < 0 || text == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    private static void Release(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance))
            Marshal.ReleaseComObject(instance);
    }

    public static void OpenNamespaceItem(string target)
    {
        var result = Parse(target, out var id);
        Marshal.ThrowExceptionForHR(result);
        try
        {
            var info = new ShellExecuteInfo
            {
                Size = Marshal.SizeOf<ShellExecuteInfo>(),
                Mask = 0xC, // SEE_MASK_INVOKEIDLIST
                ItemId = id,
                Show = 1
            };
            if (!ShellExecuteEx(ref info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    internal static int Parse(string target, out IntPtr id) => SHParseDisplayName(target, IntPtr.Zero, out id, 0, IntPtr.Zero);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr id, uint attributes, IntPtr result);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string name, IntPtr context, in Guid iid, out IShellItem? item);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateItemFromIDList(IntPtr id, in Guid iid, out IShellItem? item);

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Window, Verb, File, Parameters, Directory;
        public int Show;
        public IntPtr Instance, ItemId, Class, KeyClass;
        public uint HotKey;
        public IntPtr Icon, Process;
    }

    // Unused native methods reserve their vtable slots. Only the methods we
    // call declare marshaling for their arguments.
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item([MarshalAs(UnmanagedType.Struct)] object index,
            [MarshalAs(UnmanagedType.IDispatch)] out object? dispatch);
        [PreserveSig] int NewEnum();
        [PreserveSig] int Register();
        [PreserveSig] int RegisterPending();
        [PreserveSig] int Revoke();
        [PreserveSig] int OnNavigate();
        [PreserveSig] int OnActivated();
        [PreserveSig] int FindWindowSW([MarshalAs(UnmanagedType.Struct)] ref object location,
            [MarshalAs(UnmanagedType.Struct)] ref object? root, int windowClass, out int window, int flags,
            [MarshalAs(UnmanagedType.IDispatch)] out object? dispatch);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(in Guid service, in Guid iid, out IShellBrowser? browser);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        [PreserveSig] int ContextSensitiveHelp();
        [PreserveSig] int InsertMenusSB();
        [PreserveSig] int SetMenuSB();
        [PreserveSig] int RemoveMenusSB();
        [PreserveSig] int SetStatusTextSB();
        [PreserveSig] int EnableModelessSB();
        [PreserveSig] int TranslateAcceleratorSB();
        [PreserveSig] int BrowseObject();
        [PreserveSig] int GetViewStateStream();
        [PreserveSig] int GetControlWindow();
        [PreserveSig] int SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object? view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellViewWindow
    {
        [PreserveSig] int GetWindow(out IntPtr window);
    }

    [ComImport, Guid("1AC3D9F0-175C-11D1-95BE-00609797EA4F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFolder2
    {
        [PreserveSig] int GetClassID();
        [PreserveSig] int Initialize();
        [PreserveSig] int GetCurFolder(out IntPtr folder);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode();
        [PreserveSig] int SetCurrentViewMode();
        [PreserveSig] int GetFolder(in Guid iid, out IPersistFolder2? folder);
        [PreserveSig] int Item();
        [PreserveSig] int ItemCount();
        [PreserveSig] int Items(uint flags, in Guid iid, out IShellItemArray? items);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int length);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out NativeRect value, int length);

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler();
        [PreserveSig] int GetPropertyStore();
        [PreserveSig] int GetPropertyDescriptionList();
        [PreserveSig] int GetAttributes();
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetItemAt(uint index, out IShellItem? item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, in Guid handler, in Guid iid, out IEnumShellItems? enumerator);
        [PreserveSig] int GetParent();
        [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    }

    [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint requested, out IShellItem? item, out uint fetched);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        [PreserveSig] int GetPath();
        [PreserveSig] int GetIdList(out IntPtr id);
        [PreserveSig] int SetIdList();
        [PreserveSig] int GetDescription();
        [PreserveSig] int SetDescription();
        [PreserveSig] int GetWorkingDirectory();
        [PreserveSig] int SetWorkingDirectory();
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int capacity);
    }
}
