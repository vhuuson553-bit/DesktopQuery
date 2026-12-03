using System.Diagnostics;
using System.IO;

namespace DesktopSearch;

internal sealed record DesktopSurfaceItem(string Name, string Target, string? Path, bool IsDirectory, bool IsShortcut,
    DateTime ModifiedUtc = default, long SizeBytes = -1)
{
    public string Type => IsShortcut ? "快捷方式" : Path is null ? "系统项目" :
        IsDirectory ? "文件夹" : DesktopFileTypes.Identify(Path)?.Type ?? "文件";

    public string ModifiedText
    {
        get
        {
            if (ModifiedUtc == default)
                return "";
            var local = ModifiedUtc.ToLocalTime();
            var today = DateTime.Today;
            if (local.Date == today)
                return $"今天 {local:HH:mm}";
            if (local.Date == today.AddDays(-1))
                return $"昨天 {local:HH:mm}";
            return local.Year == today.Year ? local.ToString("MM/dd HH:mm") : local.ToString("yyyy/MM/dd");
        }
    }

    public string SizeText
    {
        get
        {
            if (IsDirectory || SizeBytes < 0)
                return "";
            if (SizeBytes < 1024)
                return $"{SizeBytes} B";
            double kb = SizeBytes / 1024.0;
            if (kb < 1024)
                return $"{kb:0.#} KB";
            double mb = kb / 1024.0;
            if (mb < 1024)
                return $"{mb:0.#} MB";
            return $"{mb / 1024.0:0.##} GB";
        }
    }
}

internal sealed record BrowseLocation(string Name, string Target, string? Path);

internal static class DesktopSurface
{
    public static DesktopSurfaceItem[] Read(string[] roots, bool useShell)
    {
        var items = useShell ? WindowsDesktopView.TryRead() : null;
        return Sort((items ?? ReadFolders(roots)).Where(item => !IsDesktopQuery(item)));
    }

    private static bool IsDesktopQuery(DesktopSurfaceItem item)
    {
        if (item.IsDirectory || item.Path is not { } path)
            return false;

        var target = IsShellLink(path) ? WindowsDesktopView.ReadLaunchShortcut(path)?.Target : path;
        if (target is null || !Path.IsPathFullyQualified(target) ||
            target.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(target), "DesktopQuery.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var version = FileVersionInfo.GetVersionInfo(target);
            return string.Equals(version.ProductName, "DesktopQuery", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(version.OriginalFilename, "DesktopQuery.dll", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsShortcut(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant()
        is ".lnk" or ".url" or ".appref-ms";

    public static bool IsShellLink(string path) => Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase);

    public static BrowseLocation? ResolveFolder(DesktopSurfaceItem item)
    {
        if (item.IsDirectory)
            return new BrowseLocation(item.Name, item.Target, item.Path);
        return item.Path is { } path && IsShellLink(path) ? WindowsDesktopView.ReadShortcutFolder(item.Name, path) : null;
    }

    public static DesktopSurfaceItem[] ReadFolder(BrowseLocation location) =>
        Sort(location.Path is { } path ? ReadFileSystemFolder(path) : WindowsDesktopView.ReadFolder(location.Target));

    private static DesktopSurfaceItem[] Sort(IEnumerable<DesktopSurfaceItem> items) =>
        items.OrderByDescending(item => item.IsDirectory && !item.IsShortcut)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Target, StringComparer.OrdinalIgnoreCase).ToArray();

    private static List<DesktopSurfaceItem> ReadFolders(IEnumerable<string> roots)
    {
        var result = new List<DesktopSurfaceItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            try { result.AddRange(ReadFileSystemFolder(root).Where(item => seen.Add(item.Target))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
        }
        return result;
    }

    private static IEnumerable<DesktopSurfaceItem> ReadFileSystemFolder(string path)
    {
        foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((child.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                continue;
            var shortcut = IsShortcut(child.FullName);
            var name = shortcut ? Path.GetFileNameWithoutExtension(child.Name) : child.Name;
            yield return new DesktopSurfaceItem(name, child.FullName, child.FullName, child is DirectoryInfo, shortcut);
        }
    }
}
