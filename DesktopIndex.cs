using System.IO;
using System.Runtime.InteropServices;

namespace DesktopSearch;

internal sealed class DesktopIndex : IDisposable
{
    private readonly string[] roots;
    private readonly bool useShellDesktop;
    private readonly FileNameIndex names;
    private readonly DesktopArchiveCache archiveCache = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly Task worker;
    private DesktopSurfaceItem[]? desktopItems;

    public event Action? Changed;
    public event Action? DesktopItemsChanged;
    public event Action<string, string>? Renamed;
    public DiskIndexStatus Status => names.Status;
    public DesktopSurfaceItem[]? DesktopItems => Volatile.Read(ref desktopItems);

    public DesktopIndex(IEnumerable<string> roots, bool useShellDesktop, string database)
    {
        this.useShellDesktop = useShellDesktop;
        this.roots = roots.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        names = new FileNameIndex(database, this.roots, desktopOnly: true);
        names.Changed += () => Changed?.Invoke();
        names.PathChanged += path =>
        {
            archiveCache.ObservePath(path);
            if (Path.GetDirectoryName(path) is { } parent && this.roots.Contains(parent, StringComparer.OrdinalIgnoreCase))
                SignalRefresh();
        };
        names.RescanRequested += archiveCache.InvalidateRoot;
        names.Renamed += (oldPath, newPath) => Renamed?.Invoke(oldPath, newPath);
        worker = Task.Run(() => RunAsync(cancellation.Token));
    }

    public SearchHit[] Search(string query, CancellationToken token, bool matchAnyTerm = false)
    {
        // 一次搜索回 3000～6000 行，多数命中挤在少数目录里；按目录缓存，避免每行都跑 GetRelativePath。
        var locations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return names.Search(query, path =>
        {
            var directory = Path.GetDirectoryName(path) ?? path;
            if (!locations.TryGetValue(directory, out var location))
                locations[directory] = location = GetLocation(path) ?? "桌面";
            return location;
        }, token, matchAnyTerm: matchAnyTerm);
    }

    public Dictionary<string, EntryKind> LookupKinds(IReadOnlyCollection<string> paths) => names.LookupKinds(paths);

    public DesktopArchiveContext GetArchiveContext(string desktop, IReadOnlyList<ArchiveMemoryEntry> memory) =>
        archiveCache.Get(desktop, memory, CanManage, names);

    public string? GetLocation(string path)
    {
        var root = FindRoot(path);
        if (root is null)
            return null;

        var directory = Path.GetDirectoryName(path);
        if (directory is null)
            return null;
        var relative = Path.GetRelativePath(root, directory);
        return relative == "." ? "桌面" : "桌面 / " + relative.Replace("\\", " / ");
    }

    public bool IsAvailable(string path)
    {
        var root = FindRoot(path);
        if (root is null || (!File.Exists(path) && !Directory.Exists(path)))
            return false;

        var directory = Path.GetDirectoryName(path);
        try
        {
            while (directory is not null && !directory.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    return false;
                directory = Path.GetDirectoryName(directory);
            }
            var attributes = File.GetAttributes(path);
            return !attributes.HasFlag(FileAttributes.ReparsePoint) ||
                   attributes.HasFlag(FileAttributes.Offline) ||
                   (attributes & (FileAttributes)0x00440000) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool CanManage(string path)
    {
        var root = FindRoot(path);
        if (root is null)
            return false;

        try
        {
            for (var candidate = path; candidate is not null && !candidate.Equals(root, StringComparison.OrdinalIgnoreCase);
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

    public void RequestRefresh() => SignalRefresh();

    public void TrimMemory() => names.TrimMemory();

    public Task OptimizeStorageAsync(CancellationToken ct = default) => names.OptimizeStorageAsync(ct);

    private string? FindRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            !path.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            return null;
        return roots.FirstOrDefault(root =>
            path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
    }

    private void SignalRefresh()
    {
        if (cancellation.IsCancellationRequested)
            return;
        try { refresh.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var desktop = DesktopSurface.Read(roots, useShellDesktop);
                if (DesktopItems is not { } previous || !previous.SequenceEqual(desktop))
                {
                    Volatile.Write(ref desktopItems, desktop);
                    DesktopItemsChanged?.Invoke();
                }
                // 桌面根目录的变动由 FileSystemWatcher 触发，这个定时器只是兜底，
                // 30 秒一轮等于每半分钟把所有桌面 shell 项重读一遍，没必要。
                await refresh.WaitAsync(TimeSpan.FromMinutes(3), token);
                await Task.Delay(450, token);
                refresh.Wait(0);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static bool CanIndexFile(string name, FileAttributes attributes) =>
        !name.StartsWith("~$", StringComparison.Ordinal) &&
        (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 &&
        ((attributes & FileAttributes.ReparsePoint) == 0 || IsPlaceholder(attributes));

    internal static bool IsPlaceholder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | (FileAttributes)0x00440000)) != 0;

    internal static EntryKind GetShortcutKind(string path)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return EntryKind.Software;
            shell = Activator.CreateInstance(shellType);
            shortcut = ((dynamic)shell!).CreateShortcut(path);
            string target = ((dynamic)shortcut!).TargetPath;
            if (target.Length == 0 || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                return EntryKind.Software;
            return DesktopFileTypes.Identify(target)?.Kind ?? EntryKind.Software;
        }
        catch (COMException)
        {
            return EntryKind.Software;
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
                Marshal.ReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.ReleaseComObject(shell);
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        names.Dispose();
        _ = worker.ContinueWith(_ =>
        {
            refresh.Dispose();
            cancellation.Dispose();
        }, TaskScheduler.Default);
    }
}
