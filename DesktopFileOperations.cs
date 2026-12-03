using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace DesktopSearch;

internal static class DesktopFileOperations
{
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private const string PreferredDropEffectFormat = "Preferred DropEffect";
    private const int DropEffectCopy = 5; // DROPEFFECT_COPY | DROPEFFECT_LINK
    private const int DropEffectMove = 2; // DROPEFFECT_MOVE

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    public static string? ValidateName(string path, string name)
    {
        if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            ReservedNames.Contains(name.Split('.')[0].TrimEnd()))
            return "请输入 Windows 支持的名称，名称末尾不能有句点。";

        var destination = Destination(path, name);
        if (!path.Equals(destination, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(destination) || Directory.Exists(destination)))
            return "此位置已有同名项目。";
        return null;
    }

    public static string Rename(string path, string name, bool directory)
    {
        var error = ValidateName(path, name);
        if (error is not null)
            throw new IOException(error);
        var destination = Destination(path, name);
        if (path.Equals(destination, StringComparison.Ordinal))
            return path;
        MoveWithoutOverwrite(path, destination, directory);
        return destination;
    }

    public static void MoveWithoutOverwrite(string path, string destination, bool directory = false)
    {
        // MOVEFILE_COPY_ALLOWED (0x2) 支持跨盘符移动，同时不传 MOVEFILE_REPLACE_EXISTING 确保绝不覆盖同名文件。
        const uint moveFileCopyAllowed = 0x2;
        if (!MoveFileEx(path, destination, directory ? 0u : moveFileCopyAllowed))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        SHChangeNotify(directory ? 0x20000u : 1u, 5, path, destination);
    }

    public static void SetClipboardFiles(string[] paths, bool cut)
    {
        var list = new StringCollection();
        foreach (var path in paths)
            list.Add(path);
        var data = new DataObject();
        data.SetFileDropList(list);
        data.SetData(PreferredDropEffectFormat, new MemoryStream(BitConverter.GetBytes(cut ? DropEffectMove : DropEffectCopy)));
        Clipboard.SetDataObject(data, true);
    }

    public static bool TryGetClipboardFiles(out string[] paths, out bool cut)
    {
        paths = [];
        cut = false;
        try
        {
            if (!Clipboard.ContainsFileDropList())
                return false;
            var dropList = Clipboard.GetFileDropList();
            if (dropList is null || dropList.Count == 0)
                return false;
            paths = dropList.Cast<string>().Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            if (paths.Length == 0)
                return false;
            if (Clipboard.GetDataObject() is { } data &&
                data.GetDataPresent(PreferredDropEffectFormat) &&
                data.GetData(PreferredDropEffectFormat) is MemoryStream stream &&
                stream.Length >= 4)
            {
                var bytes = stream.ToArray();
                cut = (BitConverter.ToInt32(bytes, 0) & DropEffectMove) != 0;
            }
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    public static bool IsSameOrSubPath(string candidate, string parent)
    {
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        if (fullCandidate.Equals(fullParent, StringComparison.OrdinalIgnoreCase))
            return true;
        return fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static Task<bool> TransferAsync(string[] sources, string destinationFolder, bool move, IntPtr owner)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(Transfer(sources, destinationFolder, move, owner));
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = move ? "Desktop Search Move" : "Desktop Search Copy" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool Transfer(string[] sources, string destinationFolder, bool move, IntPtr owner)
    {
        if (!Directory.Exists(destinationFolder))
            throw new IOException("目标文件夹不存在。");

        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        IntPtr destinationItem = IntPtr.Zero;
        try
        {
            const uint allowUndo = 0x0040, renameOnCollision = 0x0008, noConfirmation = 0x0010, noConfirmMkdir = 0x0200;
            const uint undoRecord = 0x20000000;
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(
                allowUndo | undoRecord | renameOnCollision | noConfirmation | noConfirmMkdir));
            if (owner != IntPtr.Zero)
                Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));

            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(destinationFolder, IntPtr.Zero, ShellItemInterface, out destinationItem));
            if (destinationItem == IntPtr.Zero)
                throw new IOException("无法访问目标文件夹。");

            var queued = 0;
            foreach (var source in sources)
            {
                if (!File.Exists(source) && !Directory.Exists(source))
                    continue;
                if (Directory.Exists(source) && IsSameOrSubPath(destinationFolder, source))
                    throw new IOException("无法将文件夹复制到其自身或子文件夹中。");
                if (move && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source)) is { } sourceDir &&
                    Path.TrimEndingDirectorySeparator(sourceDir).Equals(
                        Path.TrimEndingDirectorySeparator(destinationFolder), StringComparison.OrdinalIgnoreCase))
                    continue;

                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(source, IntPtr.Zero, ShellItemInterface, out var item));
                if (item == IntPtr.Zero)
                    continue;
                try
                {
                    if (move)
                        Marshal.ThrowExceptionForHR(operation.MoveItem(item, destinationItem, null, IntPtr.Zero));
                    else
                        Marshal.ThrowExceptionForHR(operation.CopyItem(item, destinationItem, null, IntPtr.Zero));
                    queued++;
                }
                finally { Marshal.Release(item); }
            }

            if (queued == 0)
                return false;

            Marshal.ThrowExceptionForHR(operation.PerformOperations());
            Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
            return !aborted;
        }
        finally
        {
            if (destinationItem != IntPtr.Zero)
                Marshal.Release(destinationItem);
            Marshal.ReleaseComObject(operation);
        }
    }

    private static string Destination(string path, string name) => Path.Combine(Path.GetDirectoryName(path)!, name);

    public static bool CanRecycleVolume(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        try { return new DriveInfo(root).DriveType == DriveType.Fixed; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    public static Task<bool> RecycleAsync(string[] paths, IntPtr owner, Func<string, bool> canManage,
        Action<double?, int>? onProgress = null)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (paths.Any(path => !canManage(path) || !CanRecycleVolume(path)))
                    throw new IOException("项目已移动，或当前磁盘不支持此操作。");
                completion.SetResult(Recycle(paths, owner, onProgress));
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "Desktop Search Recycle Bin" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool Recycle(string[] paths, IntPtr owner, Action<double?, int>? onProgress)
    {
        var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        uint cookie = 0;
        var advised = false;
        try
        {
            const uint recycleOnDelete = 0x00080000, undoRecord = 0x20000000;
            const uint noConnectedElements = 0x2000, permanentDeleteWarning = 0x4000;
            const uint silent = 0x0004, noConfirmation = 0x0010, noErrorUi = 0x0400;
            // The app confirms recycle operations. Keep the Shell warning if recycling is unavailable.
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(recycleOnDelete | undoRecord | noConnectedElements |
                permanentDeleteWarning | silent | noConfirmation | noErrorUi));
            if (owner != IntPtr.Zero)
                Marshal.ThrowExceptionForHR(operation.SetOwnerWindow(owner));
            if (onProgress is not null)
            {
                var sink = new RecycleProgressSink(onProgress);
                if (operation.Advise(sink, out cookie) == 0)
                    advised = true;
            }
            foreach (var path in paths)
            {
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ShellItemInterface, out var item));
                if (item == IntPtr.Zero)
                    throw new IOException("无法访问要移到回收站的项目。");
                try { Marshal.ThrowExceptionForHR(operation.DeleteItem(item, IntPtr.Zero)); }
                finally { Marshal.Release(item); }
            }
            Marshal.ThrowExceptionForHR(operation.PerformOperations());
            Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
            return !aborted && paths.All(path => !File.Exists(path) && !Directory.Exists(path));
        }
        finally
        {
            if (advised)
                operation.Unadvise(cookie);
            Marshal.ReleaseComObject(operation);
        }
    }

    private sealed class RecycleProgressSink(Action<double?, int> onProgress) : IFileOperationProgressSink
    {
        private int completedItems;

        public int StartOperations() { onProgress(null, 0); return 0; }
        public int FinishOperations(int hrResult) { onProgress(1.0, completedItems); return 0; }
        public int PreRenameItem(uint dwFlags, IntPtr psiItem, string? pszNewName) => 0;
        public int PostRenameItem(uint dwFlags, IntPtr psiItem, string? pszNewName, int hrRename, IntPtr psiNewlyCreated) => 0;
        public int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName) => 0;
        public int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName, int hrMove, IntPtr psiNewlyCreated) => 0;
        public int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName) => 0;
        public int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, string? pszNewName, int hrCopy, IntPtr psiNewlyCreated) => 0;
        public int PreDeleteItem(uint dwFlags, IntPtr psiItem) => 0;
        public int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
        {
            if (hrDelete >= 0)
                completedItems++;
            return 0;
        }
        public int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, string? pszNewName) => 0;
        public int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem) => 0;
        public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar)
        {
            var ratio = iWorkTotal > 0 ? Math.Clamp((double)iWorkSoFar / iWorkTotal, 0.0, 1.0) : (double?)null;
            onProgress(ratio, completedItems);
            return 0;
        }
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string destination, uint flags);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint change, uint flags, string oldPath, string newPath);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid iid, out IntPtr item);

    [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostRenameItem(uint dwFlags, IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrRename, IntPtr psiNewlyCreated);
        [PreserveSig] int PreMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostMoveItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IntPtr psiNewlyCreated);
        [PreserveSig] int PreCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostCopyItem(uint dwFlags, IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IntPtr psiNewlyCreated);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IntPtr psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostNewItem(uint dwFlags, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IntPtr psiNewItem);
        [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    // Unused methods reserve their original COM slots.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage();
        [PreserveSig] int SetProgressDialog();
        [PreserveSig] int SetProperties();
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem();
        [PreserveSig] int ApplyPropertiesToItems();
        [PreserveSig] int RenameItem();
        [PreserveSig] int RenameItems();
        [PreserveSig] int MoveItem(IntPtr psiItem, IntPtr psiDestinationFolder,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems();
        [PreserveSig] int CopyItem(IntPtr psiItem, IntPtr psiDestinationFolder,
            [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems();
        [PreserveSig] int DeleteItem(IntPtr shellItem, IntPtr progress);
        [PreserveSig] int DeleteItems();
        [PreserveSig] int NewItem();
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
