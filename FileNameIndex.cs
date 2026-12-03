using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace DesktopSearch;

internal sealed record DiskIndexStatus(bool Ready, bool Building, long Count, string? Error = null);

internal sealed class FileNameIndex : IDisposable
{
    public const int ResultLimit = 3000;
    private sealed record FileChange(string Path, bool ScanFolder);
    private readonly record struct FileScan(string Path, string Name, FileAttributes Attributes);
    private sealed record FolderScan(string Path, string[] Folders, string[] FolderLinks, FileScan[] Files, bool Skipped);
    // 枚举阶段按目录并行；写库仍然只有一个线程（SQLite 单写者）。
    private static readonly int ScanWorkers = Math.Clamp(Environment.ProcessorCount, 2, 6);
    private readonly bool desktopOnly;
    private readonly TimeSpan reconcileInterval;
    private readonly string database;
    private readonly string excludedPath;
    private readonly Func<IEnumerable<string>>? rootProvider;
    private volatile string[] roots;
    private string signature;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly ConcurrentDictionary<string, FileChange> changes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object watchersLock = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private bool disposed;
    private readonly object kindsLock = new();
    private WindowsSqlite? kindsConnection;
    private WindowsSqlite.Statement? kindsStatement;
    private readonly Task worker;
    private DiskIndexStatus status = new(false, true, 0);
    private int reconcileRequested;
    private int shrinkRequested;
    private readonly ConcurrentQueue<string> rescans = new();
    private readonly ConcurrentQueue<TaskCompletionSource> optimizeRequests = new();

    public DiskIndexStatus Status => Volatile.Read(ref status);
    public event Action? Changed;
    public event Action<string>? PathChanged;
    public event Action<string>? RescanRequested;
    public event Action<string, string>? Renamed;

    public FileNameIndex(string database, IEnumerable<string> roots, bool desktopOnly = false)
        : this(database, roots, null, desktopOnly)
    {
    }

    public FileNameIndex(string database, Func<IEnumerable<string>> rootProvider, bool desktopOnly = false)
        : this(database, [], rootProvider, desktopOnly)
    {
    }

    private FileNameIndex(string database, IEnumerable<string> initialRoots, Func<IEnumerable<string>>? rootProvider, bool desktopOnly)
    {
        this.desktopOnly = desktopOnly;
        this.rootProvider = rootProvider;
        reconcileInterval = desktopOnly ? TimeSpan.FromMinutes(30) : TimeSpan.FromDays(7);
        this.database = Path.GetFullPath(database);
        excludedPath = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(this.database)!);
        roots = NormalizeRoots(initialRoots);
        signature = string.Join("|", roots);
        worker = Task.Run(() => RunAsync(stopping.Token));
    }

    private static string[] NormalizeRoots(IEnumerable<string> raw) => raw
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static string[] FixedDrives() => DriveInfo.GetDrives()
        .Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady).Select(drive => drive.RootDirectory.FullName).ToArray();

    public bool CanOpen(string path) => Path.IsPathFullyQualified(path) &&
        roots.Any(root => IsUnder(path, root)) && !Ignored(path) && (File.Exists(path) || Directory.Exists(path));

    public bool CoversFolder(string folder) => Path.IsPathFullyQualified(folder) && !Ignored(folder) &&
        roots.Any(root => folder.Equals(root, StringComparison.OrdinalIgnoreCase) || IsUnder(folder, root));

    public SearchResults? SearchIndexedFolder(string folder, string query, int limit, bool matchAnyTerm, CancellationToken token)
    {
        if (!CoversFolder(folder))
            return null;
        var state = Status;
        if (state.Error is not null)
            return null;
        if (!state.Ready)
            return new SearchResults([], true, false);
        try
        {
            // A mount point or directory link can lead outside the indexed tree.
            for (var part = folder; part is not null && !roots.Contains(part, StringComparer.OrdinalIgnoreCase);
                 part = Path.GetDirectoryName(part))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }
            return DiskIndexStore.SearchFolder(database, folder, query, limit, state.Building, matchAnyTerm, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public SearchHit[] Search(string query, Func<string, string> displayLocation, CancellationToken token,
        int extraSoftwareCandidates = 0, bool matchAnyTerm = false)
    {
        if (!Status.Ready)
            return [];
        try { return DiskIndexStore.Search(database, query, displayLocation, ResultLimit, token, extraSoftwareCandidates, matchAnyTerm); }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
            return [];
        }
    }

    public Dictionary<string, EntryKind> LookupKinds(IReadOnlyCollection<string> paths)
    {
        var kinds = new Dictionary<string, EntryKind>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0 || !Status.Ready)
            return kinds;
        lock (kindsLock)
        {
            try
            {
                // 复用同一条只读连接：最近列表、右键菜单每次调用都重新 open + prepare 是纯浪费。
                kindsConnection ??= DiskIndexStore.OpenReader(database);
                kindsStatement ??= kindsConnection.Prepare("SELECT kind FROM files WHERE path=?1;");
                foreach (var path in paths)
                {
                    kindsStatement.Bind(1, path);
                    if (kindsStatement.Step())
                        kinds[path] = (EntryKind)kindsStatement.Integer(0);
                    kindsStatement.Reset();
                }
            }
            catch (IOException)
            {
                // 库暂时读不了就丢掉句柄，下次调用重开；已查到的部分照常返回。
                kindsStatement?.Dispose();
                kindsConnection?.Dispose();
                kindsStatement = null;
                kindsConnection = null;
            }
        }
        return kinds;
    }

    public Dictionary<string, string[]> ReadArchiveExamples(string desktop, IReadOnlyList<string> folders)
    {
        if (!Status.Ready)
            return new(StringComparer.OrdinalIgnoreCase);
        try { return DiskIndexStore.ReadArchiveExamples(database, desktop, folders); }
        catch (IOException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    public bool IsWatchingRoot(string root)
    {
        lock (watchersLock)
            return watchers.Any(watcher => watcher.EnableRaisingEvents &&
                watcher.Path.Equals(root, StringComparison.OrdinalIgnoreCase));
    }

    public void TrimMemory()
    {
        lock (kindsLock)
        {
            kindsStatement?.Dispose();
            kindsConnection?.Dispose();
            kindsStatement = null;
            kindsConnection = null;
        }
        Interlocked.Exchange(ref shrinkRequested, 1);
        Wake();
    }

    public Task OptimizeStorageAsync(CancellationToken ct = default)
    {
        if (disposed || stopping.IsCancellationRequested)
            return Task.CompletedTask;
        lock (kindsLock)
        {
            kindsStatement?.Dispose();
            kindsConnection?.Dispose();
            kindsStatement = null;
            kindsConnection = null;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.CanBeCanceled)
            ct.Register(() => tcs.TrySetResult());
        optimizeRequests.Enqueue(tcs);
        Wake();
        return tcs.Task;
    }

    private void Watch(string root)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes
            };
            watcher.Created += (_, args) => Record(args.FullPath, true);
            watcher.Changed += (_, args) => Record(args.FullPath, true);
            watcher.Deleted += (_, args) => Record(args.FullPath, false);
            watcher.Renamed += (_, args) =>
            {
                Record(args.OldFullPath, false);
                Record(args.FullPath, true);
                Renamed?.Invoke(args.OldFullPath, args.FullPath);
            };
            // 溢出只需重扫出错的那个根（通常是一块盘），不必让全部卷重新走一遍。
            watcher.Error += (_, _) => RequestRescan(root);
            watcher.EnableRaisingEvents = true;
            lock (watchersLock)
            {
                if (disposed)
                    watcher.Dispose();
                else
                    watchers.Add(watcher);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
        }
    }

    private void Record(string path, bool scanFolder)
    {
        if (Ignored(path))
            return;
        if (changes.Count >= 20_000)
            Interlocked.Exchange(ref reconcileRequested, 1);
        else
            changes.AddOrUpdate(path, new FileChange(path, scanFolder),
                (_, previous) => new FileChange(path, previous.ScanFolder || scanFolder));
        Wake();
        PathChanged?.Invoke(path);
    }

    private void Wake()
    {
        try { signal.Release(); }
        catch (Exception error) when (error is SemaphoreFullException or ObjectDisposedException) { }
    }

    private void RequestRescan(string root)
    {
        rescans.Enqueue(root);
        RescanRequested?.Invoke(root);
        Wake();
    }

    private bool Ignored(string path)
    {
        if (path.Equals(excludedPath, StringComparison.OrdinalIgnoreCase) || IsUnder(path, excludedPath))
            return true;
        return ContainsDirectorySegment(path, "\\$RECYCLE.BIN") ||
               ContainsDirectorySegment(path, "\\System Volume Information") ||
               ContainsDirectorySegment(path, "\\AppData\\Local\\Temp") ||
               ContainsDirectorySegment(path, "\\Windows\\Temp") ||
               ContainsDirectorySegment(path, "\\Windows\\WinSxS") ||
               ContainsDirectorySegment(path, "\\Windows\\servicing") ||
               ContainsDirectorySegment(path, "\\Windows\\Installer") ||
               ContainsDirectorySegment(path, "\\Windows\\SoftwareDistribution") ||
               ContainsDirectorySegment(path, "\\Windows\\assembly") ||
               ContainsDirectorySegment(path, "\\Windows\\System32\\DriverStore") ||
               ContainsDirectorySegment(path, "\\ProgramData\\Package Cache") ||
               ContainsDirectorySegment(path, "\\INetCache") ||
               ContainsDirectorySegment(path, "\\Cache\\Cache_Data") ||
               ContainsDirectorySegment(path, "\\Code Cache") ||
               ContainsDirectorySegment(path, "\\GPUCache") ||
               ContainsDirectorySegment(path, "\\DawnCache") ||
               ContainsDirectorySegment(path, "\\Service Worker\\CacheStorage") ||
               ContainsDirectorySegment(path, "\\node_modules") ||
               ContainsDirectorySegment(path, "\\.pnpm-store") ||
               ContainsDirectorySegment(path, "\\.pnpm") ||
               ContainsDirectorySegment(path, "\\.npm") ||
               ContainsDirectorySegment(path, "\\.yarn") ||
               ContainsDirectorySegment(path, "\\.venv") ||
               ContainsDirectorySegment(path, "\\venv") ||
               ContainsDirectorySegment(path, "\\__pycache__") ||
               ContainsDirectorySegment(path, "\\site-packages") ||
               ContainsDirectorySegment(path, "\\.git") ||
               ContainsDirectorySegment(path, "\\.vs") ||
               ContainsDirectorySegment(path, "\\.nuget") ||
               ContainsDirectorySegment(path, "\\.gradle") ||
               ContainsDirectorySegment(path, "\\.cargo") ||
               ContainsDirectorySegment(path, "\\.m2") ||
               ContainsDirectorySegment(path, "\\.next") ||
               ContainsDirectorySegment(path, "\\.nuxt") ||
               ContainsDirectorySegment(path, "\\.cache") ||
               ContainsDirectorySegment(path, "\\obj") ||
               ContainsDirectorySegment(path, "\\bin\\Debug") ||
               ContainsDirectorySegment(path, "\\bin\\Release") ||
               ContainsDirectorySegment(path, "\\target\\debug") ||
               ContainsDirectorySegment(path, "\\target\\release");
    }

    private static bool ContainsDirectorySegment(string path, string segment)
    {
        var idx = path.IndexOf(segment, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return false;
        var end = idx + segment.Length;
        return end == path.Length || path[end] == Path.DirectorySeparatorChar || path[end] == Path.AltDirectorySeparatorChar;
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            if (!desktopOnly)
                await Task.Delay(250, token);
            if (rootProvider is not null)
            {
                roots = NormalizeRoots(rootProvider());
                signature = string.Join("|", roots);
            }
            foreach (var root in roots)
            {
                if (token.IsCancellationRequested)
                    return;
                Watch(root);
            }

            Directory.CreateDirectory(excludedPath);
            using var store = new DiskIndexStore(database, compact: desktopOnly);
            var generation = ReadNumber(store, "generation");
            var lastSweep = ReadNumber(store, "lastSweep");
            var sweeping = store.State("sweeping") == "1";
            if (store.State("roots") != signature || generation == 0 ||
                store.State(DiskIndexStore.FolderCatalogState) is null)
            {
                generation = DateTime.UtcNow.Ticks;
                store.StartSweep(signature, roots, generation);
                sweeping = true;
            }
            Publish(new DiskIndexStatus(true, sweeping, store.Count()));
            if (!sweeping && store.State(DiskIndexStore.PinyinIndexState) != "ready")
            {
                store.UpgradePinyinTerms(token);
                Publish(new DiskIndexStatus(true, false, store.Count()), indexChanged: true);
            }

            var notify = Stopwatch.StartNew();
            var batch = 0;
            var pendingNotification = false;
            while (!token.IsCancellationRequested)
            {
                if (!optimizeRequests.IsEmpty)
                {
                    var waiters = new List<TaskCompletionSource>();
                    while (optimizeRequests.TryDequeue(out var waiter))
                        waiters.Add(waiter);
                    store.OptimizeStorage();
                    foreach (var waiter in waiters)
                        waiter.TrySetResult();
                }

                if (Interlocked.Exchange(ref shrinkRequested, 0) != 0)
                    store.ShrinkMemory();

                if (batch % 12 == 0 && new DriveInfo(Path.GetPathRoot(database)!).AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                {
                    Publish(new DiskIndexStatus(true, true, Status.Count, "索引磁盘空间不足，已暂停"));
                    await Task.Delay(TimeSpan.FromMinutes(1), token);
                    continue;
                }

                var due = DateTime.UtcNow.Ticks - lastSweep > reconcileInterval.Ticks;
                var overflow = !sweeping && DateTime.UtcNow.Ticks - lastSweep > TimeSpan.FromMinutes(1).Ticks &&
                    Interlocked.Exchange(ref reconcileRequested, 0) != 0;
                if (!sweeping && (due || overflow))
                {
                    generation = DateTime.UtcNow.Ticks;
                    store.StartSweep(signature, roots, generation);
                    sweeping = true;
                }
                else if (!sweeping && rescans.TryDequeue(out var rescanRoot))
                {
                    generation = DateTime.UtcNow.Ticks;
                    store.StartSweepScoped(signature, rescanRoot, generation);
                    sweeping = true;
                }

                var updates = ProcessChanges(store, generation, token);
                var work = store.Directories();
                if (work.Count > 0)
                {
                    // 先并行枚举一批目录（纯 I/O + 属性判断），再单线程把结果写进库。
                    var scans = new FolderScan[work.Count];
                    Parallel.For(0, work.Count,
                        new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = ScanWorkers },
                        index => scans[index] = EnumerateFolder(work[index], token));
                    store.Transaction(() =>
                    {
                        foreach (var scan in scans)
                        {
                            token.ThrowIfCancellationRequested();
                            ApplyScan(store, scan, generation, token);
                        }
                    });
                }
                else if (sweeping)
                {
                    store.FinishSweep(generation);
                    lastSweep = ReadNumber(store, "lastSweep");
                    sweeping = false;
                }

                batch++;
                var didWork = work.Count > 0 || updates;
                var building = sweeping || work.Count > 0;
                pendingNotification |= didWork;
                if (notify.ElapsedMilliseconds > 2200 || (!didWork && Status.Building))
                {
                    Publish(new DiskIndexStatus(true, building, store.Count()), pendingNotification);
                    pendingNotification = false;
                    notify.Restart();
                }

                if (didWork || pendingNotification)
                    await Task.Delay(didWork ? 4 : 300, token);
                else
                {
                    store.ShrinkMemory();
                    await signal.WaitAsync(TimeSpan.FromMinutes(5), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            Debug.WriteLine($"Full disk index unavailable: {error.Message}");
            Publish(new DiskIndexStatus(Status.Ready, false, Status.Count, desktopOnly ? "桌面索引暂不可用" : "全盘索引暂不可用"));
        }
        finally
        {
            while (optimizeRequests.TryDequeue(out var waiter))
                waiter.TrySetResult();
        }
    }

    private static long ReadNumber(DiskIndexStore store, string key) =>
        long.TryParse(store.State(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    // 枚举阶段不碰数据库，可以多线程跑。
    private FolderScan EnumerateFolder(string path, CancellationToken token)
    {
        try
        {
            if (Ignored(path) || (!roots.Contains(path, StringComparer.OrdinalIgnoreCase) &&
                (!CanTraverse(File.GetAttributes(path)) || !CanIndexParents(path))))
                return new FolderScan(path, [], [], [], true);
            var folders = new List<string>();
            var folderLinks = new List<string>();
            var files = new List<FileScan>();
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (Ignored(item.FullName))
                    continue;
                if (item is DirectoryInfo folder)
                {
                    if (CanTraverse(folder.Attributes))
                        folders.Add(folder.FullName);
                    else if (!desktopOnly)
                        folderLinks.Add(folder.FullName);
                }
                else if (item is FileInfo file && (!desktopOnly || DesktopIndex.CanIndexFile(file.Name, file.Attributes)))
                    files.Add(new FileScan(file.FullName, file.Name, file.Attributes));
            }
            return new FolderScan(path, folders.ToArray(), folderLinks.ToArray(), files.ToArray(), false);
        }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            return new FolderScan(path, [], [], [], true);
        }
    }

    // 写库阶段单线程执行：整目录 seen 一条 UPDATE，和磁盘枚举结果做 diff，只写新增/删除的项。
    private void ApplyScan(DiskIndexStore store, FolderScan scan, long generation, CancellationToken token)
    {
        if (!scan.Skipped)
        {
            var known = store.Children(scan.Path);
            store.TouchFolder(scan.Path, generation);
            foreach (var folder in scan.Folders)
            {
                store.ObserveDirectory(folder, generation);
                store.Enqueue(folder);
            }
            foreach (var link in scan.FolderLinks)
                store.ObserveDirectory(link, generation);
            foreach (var file in scan.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!known.Remove(file.Path))
                    ObserveFile(store, file, generation, scan.Path);
            }
            // 索引里有、磁盘上没有：这一轮里被删掉的文件。
            foreach (var stale in known)
                store.RemoveFile(stale);
        }
        store.Dequeue(scan.Path);
    }

    private bool CanTraverse(FileAttributes attributes) =>
        (attributes & FileAttributes.ReparsePoint) == 0 &&
        (!desktopOnly || (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0);

    private bool CanIndexParents(string path)
    {
        if (!desktopOnly || roots.Contains(path, StringComparer.OrdinalIgnoreCase))
            return true;
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (roots.Contains(parent, StringComparer.OrdinalIgnoreCase))
                return true;
            if (!CanTraverse(File.GetAttributes(parent)))
                break;
        }
        return false;
    }

    private void ObserveFile(DiskIndexStore store, FileScan file, long generation, string? parent)
    {
        try
        {
            var (type, kind) = DesktopFileTypes.Identify(file.Name) ??
                (DesktopSurface.IsShortcut(file.Path) ? ("快捷方式", EntryKind.Software) : ("文件", EntryKind.Document));
            // 占位符文件不解析快捷方式目标，避免触发云盘按需下载。
            if (desktopOnly && !DesktopIndex.IsPlaceholder(file.Attributes) && DesktopSurface.IsShellLink(file.Path))
                kind = DesktopIndex.GetShortcutKind(file.Path);
            store.Observe(file.Path, file.Name, type, kind, generation, parent);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { }
    }

    private bool ProcessChanges(DiskIndexStore store, long generation, CancellationToken token)
    {
        var paths = changes.Take(300).ToArray();
        if (paths.Length == 0)
            return false;
        store.Transaction(() =>
        {
            foreach (var entry in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!changes.TryRemove(entry.Key, out var change))
                    continue;
                try
                {
                    var attributes = File.GetAttributes(change.Path);
                    if (!CanIndexParents(change.Path))
                    {
                        store.RemoveTree(change.Path);
                        continue;
                    }
                    if (attributes.HasFlag(FileAttributes.Directory))
                    {
                        if (!CanTraverse(attributes))
                        {
                            store.RemoveTree(change.Path);
                            if (!desktopOnly)
                                store.ObserveDirectory(change.Path, generation);
                        }
                        else
                        {
                            store.ObserveDirectory(change.Path, generation);
                            if (change.ScanFolder)
                                store.Enqueue(change.Path);
                        }
                    }
                    else if (desktopOnly && !DesktopIndex.CanIndexFile(Path.GetFileName(change.Path), attributes))
                        store.RemoveTree(change.Path);
                    else
                        ObserveFile(store, new FileScan(change.Path, Path.GetFileName(change.Path), attributes),
                            generation, Path.GetDirectoryName(change.Path));
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    store.RemoveTree(change.Path);
                }
                catch (UnauthorizedAccessException) { }
            }
        });
        return true;
    }

    private void Publish(DiskIndexStatus next, bool indexChanged = false)
    {
        var previous = Status;
        Volatile.Write(ref status, next);
        if (next != previous || indexChanged)
            Changed?.Invoke();
    }

    public void Dispose()
    {
        stopping.Cancel();
        lock (watchersLock)
        {
            disposed = true;
            foreach (var watcher in watchers)
                watcher.Dispose();
            watchers.Clear();
        }
        lock (kindsLock)
        {
            kindsStatement?.Dispose();
            kindsConnection?.Dispose();
            kindsStatement = null;
            kindsConnection = null;
        }
        _ = worker.ContinueWith(_ =>
        {
            signal.Dispose();
            stopping.Dispose();
        }, TaskScheduler.Default);
    }
}
