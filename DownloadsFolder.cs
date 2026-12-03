using System.IO;
using System.Runtime.InteropServices;

namespace DesktopSearch;

internal static class DownloadsFolder
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public static string? ResolvePath()
    {
        if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out var pointer) == 0 && pointer != IntPtr.Zero)
        {
            try
            {
                var known = Marshal.PtrToStringUni(pointer);
                if (!string.IsNullOrWhiteSpace(known) && Directory.Exists(known))
                    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(known));
            }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(fallback) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(fallback)) : null;
    }

    public static string? GetLocation(string? downloadsRoot, string path)
    {
        if (!IsUnderRoot(downloadsRoot, path))
            return null;
        var directory = Path.GetDirectoryName(path);
        if (directory is null)
            return null;
        var relative = Path.GetRelativePath(downloadsRoot!, directory);
        return relative == "." ? "Downloads" : "Downloads / " + relative.Replace("\\", " / ");
    }

    public static bool CanManage(string? downloadsRoot, string path)
    {
        if (!IsUnderRoot(downloadsRoot, path))
            return false;
        try
        {
            for (var candidate = path; candidate is not null && !candidate.Equals(downloadsRoot, StringComparison.OrdinalIgnoreCase);
                 candidate = Path.GetDirectoryName(candidate))
                if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                    return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static DesktopSurfaceItem[] ReadFolder(string path, string sortBy = "Date", bool descending = true)
    {
        var items = new List<DesktopSurfaceItem>();
        foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((child.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                continue;
            var shortcut = DesktopSurface.IsShortcut(child.FullName);
            var name = shortcut ? Path.GetFileNameWithoutExtension(child.Name) : child.Name;
            long size = -1;
            if (child is FileInfo fileInfo)
            {
                try { size = fileInfo.Length; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            items.Add(new DesktopSurfaceItem(name, child.FullName, child.FullName, child is DirectoryInfo, shortcut,
                child.LastWriteTimeUtc, size));
        }

        return Sort(items, sortBy, descending);
    }

    public static DesktopSurfaceItem[] Sort(IEnumerable<DesktopSurfaceItem> items, string sortBy, bool descending)
    {
        IOrderedEnumerable<DesktopSurfaceItem> ordered = sortBy switch
        {
            "Name" => descending
                ? items.OrderByDescending(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "Type" => descending
                ? items.OrderByDescending(item => item.Type, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(item => item.Type, StringComparer.CurrentCultureIgnoreCase),
            "Size" => descending
                ? items.OrderByDescending(item => item.SizeBytes)
                : items.OrderBy(item => item.SizeBytes),
            _ => descending
                ? items.OrderByDescending(item => item.ModifiedUtc)
                : items.OrderBy(item => item.ModifiedUtc)
        };
        return ordered.ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static bool IsUnderRoot(string? root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            !path.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            return false;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);
}
