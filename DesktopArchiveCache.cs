using System.IO;

namespace DesktopSearch;

internal sealed class DesktopArchiveCache
{
    private static readonly TimeSpan ValidationInterval = TimeSpan.FromMinutes(15);
    private readonly object gate = new();
    private readonly object refreshGate = new();
    private string? desktop;
    private string? prefix;
    private DesktopArchiveContext? catalog;
    private DesktopArchiveContext? context;
    private IReadOnlyList<ArchiveMemoryEntry>? contextMemory;
    private HashSet<string> changedSamples = new(StringComparer.OrdinalIgnoreCase);
    private bool changedDirectories;
    private bool sampledCompleteIndex;
    private DateTimeOffset validatedAt;

    public DesktopArchiveContext Get(string root, IReadOnlyList<ArchiveMemoryEntry> memory,
        Func<string, bool> canManage, FileNameIndex index)
    {
        lock (refreshGate)
        {
            var rootWatched = index.IsWatchingRoot(root);
            DesktopArchiveContext? previous;
            HashSet<string> samples;
            bool rebuild;
            lock (gate)
            {
                if (!string.Equals(desktop, root, StringComparison.OrdinalIgnoreCase))
                {
                    desktop = root;
                    prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
                    catalog = null;
                    changedSamples.Clear();
                }
                previous = catalog;
                samples = changedSamples;
                changedSamples = new(StringComparer.OrdinalIgnoreCase);
                rebuild = previous is null || changedDirectories ||
                    (!rootWatched && DateTimeOffset.UtcNow - validatedAt >= ValidationInterval);
                changedDirectories = false;
            }

            DesktopArchiveContext next;
            try
            {
                var completeIndex = index.Status is { Ready: true, Building: false };
                if (rebuild || (!sampledCompleteIndex && completeIndex))
                {
                    var folders = rebuild
                        ? DesktopClassification.CollectTargetFolders(root, [], canManage)
                        : previous!.Folders;
                    var examples = index.ReadArchiveExamples(root, folders);
                    if (samples.Count > 0)
                    {
                        var currentFolders = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
                        foreach (var folder in samples)
                            if (currentFolders.Contains(folder))
                                examples[folder] = ReadChangedExamples(root, folder, canManage);
                    }
                    next = new DesktopArchiveContext(folders, examples, []);
                    sampledCompleteIndex = completeIndex;
                    if (rebuild)
                        validatedAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    var touched = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var folder in samples)
                        if (previous!.ContainsFolder(folder))
                            touched[folder] = ReadChangedExamples(root, folder, canManage);
                    next = previous!.WithExamples(touched);
                }
            }
            catch
            {
                lock (gate)
                {
                    changedDirectories |= rebuild;
                    changedSamples.UnionWith(samples);
                }
                throw;
            }

            lock (gate)
                catalog = next;
            if (!ReferenceEquals(previous, next) || !ReferenceEquals(memory, contextMemory))
            {
                context = next.WithMemory(memory);
                contextMemory = memory;
            }
            return context!;
        }
    }

    public void ObservePath(string path)
    {
        lock (gate)
        {
            if (prefix is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;
            var relative = path[prefix.Length..];
            if (catalog is null || catalog.ContainsFolder(relative) || Directory.Exists(path))
                changedDirectories = true;
            else if (Path.GetDirectoryName(relative) is { Length: > 0 } folder && catalog.ContainsFolder(folder))
                changedSamples.Add(folder);
        }
    }

    public void InvalidateRoot(string root)
    {
        lock (gate)
            if (string.Equals(desktop, root, StringComparison.OrdinalIgnoreCase))
                changedDirectories = true;
    }

    private static string[] ReadChangedExamples(string root, string folder, Func<string, bool> canManage)
    {
        var path = Path.Combine(root, folder);
        if (!canManage(path))
            return [];
        try
        {
            return new DirectoryInfo(path).EnumerateFiles()
                .Where(file => DesktopIndex.CanIndexFile(file.Name, file.Attributes) &&
                    DesktopFileTypes.Identify(file.Name) is { Kind: EntryKind.Document })
                .Take(16).Select(file => file.Name).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
}
