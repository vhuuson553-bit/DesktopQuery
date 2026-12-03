using System.IO;
using System.IO.Enumeration;

namespace DesktopSearch;

internal readonly record struct FolderSearchEntry(string Path, string Name, bool IsDirectory);
internal sealed record FolderSearchSnapshot(FolderSearchEntry[] Entries, bool Capped);

internal sealed class FolderSearchCache : IDisposable
{
    private const int MaxCachedEntries = 40_000;
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource<FolderSearchSnapshot> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private FileSystemWatcher? watcher;
    private int invalidated;
    private bool disposed;

    internal FolderSearchCache(string folder)
    {
        var token = stopping.Token;
        Complete = Task.Run(() => Build(folder, token));
    }

    internal Task<FolderSearchSnapshot> First => first.Task;
    internal Task<FolderSearchSnapshot> Complete { get; }
    internal bool Invalidated => Volatile.Read(ref invalidated) != 0;

    private FolderSearchSnapshot Build(string folder, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            StartWatching(folder);
            token.ThrowIfCancellationRequested();
            var entries = new List<FolderSearchEntry>();
            var subfolders = new List<string>();
            var files = new FileSystemEnumerable<FolderSearchEntry>(folder, ReadEntry, Options(recursive: false))
            {
                ShouldIncludePredicate = (ref FileSystemEntry item) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (item.IsDirectory && CanDescend(ref item))
                        subfolders.Add(item.ToFullPath());
                    return true;
                }
            };
            foreach (var file in files)
            {
                if (entries.Count == MaxCachedEntries)
                    return PublishFirst(entries, capped: true);
                entries.Add(file);
            }

            var initial = PublishFirst(entries, capped: false);
            if (subfolders.Count == 0)
                return initial;

            foreach (var subfolder in subfolders)
            {
                token.ThrowIfCancellationRequested();
                FileSystemEnumerable<FolderSearchEntry> children;
                try { children = new FileSystemEnumerable<FolderSearchEntry>(subfolder, ReadEntry, Options(recursive: true)); }
                catch (DirectoryNotFoundException) { continue; }
                children.ShouldRecursePredicate = CanDescend;
                foreach (var child in children)
                {
                    token.ThrowIfCancellationRequested();
                    if (entries.Count == MaxCachedEntries)
                        return new FolderSearchSnapshot(entries.ToArray(), true);
                    entries.Add(child);
                }
            }
            return new FolderSearchSnapshot(entries.ToArray(), false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            first.TrySetCanceled(token);
            throw;
        }
        catch (Exception error)
        {
            first.TrySetException(error);
            throw;
        }
    }

    private FolderSearchSnapshot PublishFirst(List<FolderSearchEntry> entries, bool capped)
    {
        var snapshot = new FolderSearchSnapshot(entries.ToArray(), capped);
        first.TrySetResult(snapshot);
        return snapshot;
    }

    private static FolderSearchEntry ReadEntry(ref FileSystemEntry entry) =>
        new(entry.ToFullPath(), entry.FileName.ToString(), entry.IsDirectory);

    private static bool CanDescend(ref FileSystemEntry entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) == 0;

    private static EnumerationOptions Options(bool recursive) => new()
    {
        RecurseSubdirectories = recursive,
        IgnoreInaccessible = true,
        AttributesToSkip = 0
    };

    private void StartWatching(string folder)
    {
        FileSystemWatcher? candidate = null;
        try
        {
            candidate = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
            };
            candidate.Created += (_, _) => MarkInvalidated();
            candidate.Deleted += (_, _) => MarkInvalidated();
            candidate.Renamed += (_, _) => MarkInvalidated();
            candidate.Error += (_, _) => MarkInvalidated();
            candidate.EnableRaisingEvents = true;
            lock (gate)
            {
                if (disposed)
                    return;
                watcher = candidate;
                candidate = null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MarkInvalidated();
        }
        finally { candidate?.Dispose(); }
    }

    private void MarkInvalidated() => Volatile.Write(ref invalidated, 1);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            watcher?.Dispose();
            watcher = null;
        }
        stopping.Cancel();
        _ = First.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _ = Complete.ContinueWith(task =>
        {
            _ = task.Exception;
            stopping.Dispose();
        }, TaskScheduler.Default);
    }
}
