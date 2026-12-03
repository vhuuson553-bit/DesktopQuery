using System.IO;
using System.Text.Json;

namespace DesktopSearch;

internal sealed record FavoriteFolder(Guid Id, string Name, bool Pinned = false);
internal sealed record FavoriteItem(Guid FolderId, DesktopEntry File, bool Pinned = false);
internal sealed record RecentItem(DesktopEntry File, DateTimeOffset OpenedAt);
internal sealed record UserData(FavoriteFolder[] Folders, FavoriteItem[] Favorites, RecentItem[] Recent,
    bool FullDiskSearch = false, bool DesktopSectionCollapsed = false)
{
    public const int DefaultDesktopCollapsedItemCount = 20;
    public int DesktopCollapsedItemCount { get; init; } = DefaultDesktopCollapsedItemCount;
    public DesktopClassificationRule[]? DesktopClassificationRules { get; init; }
    public bool ArchiveLearningEnabled { get; init; } = true;
    public ArchiveMemoryEntry[]? ArchiveMemory { get; init; }
    public string? AccentColor { get; init; }
    public string? CardColor { get; init; }
    public Guid[]? QuickPanelFolderIds { get; init; }
    public bool SearchDownloads { get; init; }
    public string? DownloadsViewMode { get; init; }
    public string? DownloadsSortBy { get; init; }
    public bool? DownloadsSortDescending { get; init; }
    public string? SpotlightHotkey { get; init; }
    public string? MainWindowHotkey { get; init; }
    public string? ScreenshotHotkey { get; init; }
    public string? TogglePinsHotkey { get; init; }
    public string? ClipboardHotkey { get; init; }
    public string? UpdateFeedUrl { get; init; }
    public string? OcrEngineMode { get; init; }
    public string? HeatmapRange { get; init; }
    public DesktopEntry[]? SpotlightShortcuts { get; init; }
    public string? DeepSeekApiKey { get; init; }
    public string? DeepSeekBaseUrl { get; init; }
    public string? DeepSeekModel { get; init; }
    public string? DeepSeekReasoningEffort { get; init; }
    public bool AllowAgentCreateFolder { get; init; }
    public string? AgentFolderPriority { get; init; }
    public string? ClassificationTargetRoot { get; init; }
    public int ClassificationHistoryRetentionDays { get; init; } = 3;
    public bool SearchMatchAnyTerm { get; init; }
    public bool SidebarCollapsed { get; init; }
}

internal sealed class UserDataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;
    private bool invalidFile;

    public UserData Current { get; private set; }
    public string? LoadMessage { get; private set; }

    public UserDataStore(string path)
    {
        this.path = path;
        Current = Load();
    }

    private UserData Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            var data = JsonSerializer.Deserialize<UserData>(stream, JsonOptions);
            if (data is null || data.Folders is null || data.Favorites is null || data.Recent is null ||
                data.Folders.Any(folder => folder is null || string.IsNullOrWhiteSpace(folder.Name)) ||
                data.Favorites.Any(item => item is null || !ValidEntry(item.File)) ||
                data.Recent.Any(item => item is null || !ValidEntry(item.File)))
                throw new JsonException("Invalid favorites file.");
            return data.DesktopCollapsedItemCount > 0
                ? data
                : data with { DesktopCollapsedItemCount = UserData.DefaultDesktopCollapsedItemCount };
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException)
        {
            invalidFile = true;
            LoadMessage = "收藏记录无法读取。保存新记录时会先备份原记录。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            invalidFile = true;
            LoadMessage = "收藏记录暂时无法访问。";
        }

        return new UserData([new(Guid.NewGuid(), "工作资料"), new(Guid.NewGuid(), "常用软件")], [], []);
    }

    private static bool ValidEntry(DesktopEntry? entry) => entry is not null &&
        !string.IsNullOrWhiteSpace(entry.Path) && !string.IsNullOrWhiteSpace(entry.Name) &&
        entry.Location is not null && entry.FileType is not null;

    public void Commit(UserData next)
    {
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        if (invalidFile && File.Exists(path))
        {
            File.Copy(path, path + ".backup-" + Guid.NewGuid().ToString("N"));
            invalidFile = false;
        }
        var temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            Current = next;
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public void RecordOpen(DesktopEntry file)
    {
        var recent = Current.Recent.Where(item => !SamePath(item.File.Path, file.Path))
            .Prepend(new RecentItem(file, DateTimeOffset.Now)).Take(30).ToArray();
        Commit(Current with { Recent = recent });
    }

    public bool RemoveRecent(string path)
    {
        var recent = Current.Recent.Where(item => !SamePath(item.File.Path, path)).ToArray();
        if (recent.Length == Current.Recent.Length)
            return false;
        Commit(Current with { Recent = recent });
        return true;
    }

    public bool AddToFolder(DesktopEntry file, Guid folder, FavoriteFolder? createFolder = null)
    {
        var previous = Current.Favorites.FirstOrDefault(item => SamePath(item.File.Path, file.Path));
        if (previous?.FolderId == folder)
            return false;
        var favorites = previous is null
            ? [.. Current.Favorites, new FavoriteItem(folder, file)]
            : Current.Favorites.Select(item => item == previous ? item with { FolderId = folder, File = file } : item).ToArray();
        Commit(Current with { Favorites = favorites,
            Folders = createFolder is null ? Current.Folders : [.. Current.Folders, createFolder] });
        return true;
    }

    public void Relocate(string oldPath, string newPath, Func<string, string?> getLocation)
    {
        var next = Relocate(Current, oldPath, newPath, getLocation);
        if (!ReferenceEquals(next, Current))
            Commit(next);
    }

    public bool ReplaceSoftwareShortcut(string oldPath, DesktopEntry replacement)
    {
        var changed = false;
        var shortcuts = Current.SpotlightShortcuts is { } existingShortcuts
            ? existingShortcuts.Select(item =>
            {
                if (!SamePath(item.Path, oldPath))
                    return item;
                changed = true;
                return replacement;
            }).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;
        var favorites = Current.Favorites.Select(item =>
        {
            if (!SamePath(item.File.Path, oldPath))
                return item;
            changed = true;
            return item with { File = replacement };
        }).DistinctBy(item => item.File.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var recent = Current.Recent.Select(item =>
        {
            if (!SamePath(item.File.Path, oldPath))
                return item;
            changed = true;
            return item with { File = replacement };
        }).DistinctBy(item => item.File.Path, StringComparer.OrdinalIgnoreCase).ToArray();

        if (!changed)
            return false;
        Commit(Current with { SpotlightShortcuts = shortcuts, Favorites = favorites, Recent = recent });
        return true;
    }

    public void RecordClassification(string desktop, IReadOnlyList<(string Source, string Target)> moved,
        Func<string, string?> getLocation)
    {
        if (moved.Count == 0)
            return;
        var next = Current;
        foreach (var (source, target) in moved)
            next = Relocate(next, source, target, getLocation);
        if (next.ArchiveLearningEnabled)
            next = next with { ArchiveMemory = DesktopArchiveContext.Learn(next.ArchiveMemory ?? [], desktop, moved) };
        if (!ReferenceEquals(next, Current))
            Commit(next);
    }

    public void RelocateBatch(IReadOnlyList<(string OldPath, string NewPath)> moves, Func<string, string?> getLocation)
    {
        if (moves.Count == 0)
            return;
        var next = Current;
        foreach (var (oldPath, newPath) in moves)
            next = Relocate(next, oldPath, newPath, getLocation);
        if (!ReferenceEquals(next, Current))
            Commit(next);
    }

    private static UserData Relocate(UserData current, string oldPath, string newPath, Func<string, string?> getLocation)
    {
        DesktopEntry RelocateEntry(DesktopEntry file)
        {
            var isSelf = SamePath(file.Path, oldPath);
            var isChild = file.Path.StartsWith(oldPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!isSelf && !isChild)
                return file;

            var path = isSelf ? newPath : newPath + file.Path[oldPath.Length..];
            if (file.Path.Equals(path, StringComparison.Ordinal))
                return file;
            var location = getLocation(path) ?? Path.GetDirectoryName(path);
            var type = DesktopFileTypes.Identify(path);
            if (string.IsNullOrEmpty(location))
                return file;
            return file with { Path = path, Name = Path.GetFileName(path), Location = location,
                FileType = isSelf ? type?.Type ?? file.FileType : file.FileType,
                Kind = isSelf && type is { Type: not "快捷方式" } known ? known.Kind : file.Kind };
        }

        var changed = false;
        var favorites = current.Favorites.Select(item =>
        {
            var file = RelocateEntry(item.File);
            changed |= !ReferenceEquals(file, item.File);
            return item with { File = file };
        }).DistinctBy(item => item.File.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var recent = current.Recent.Select(item =>
        {
            var file = RelocateEntry(item.File);
            changed |= !ReferenceEquals(file, item.File);
            return item with { File = file };
        }).DistinctBy(item => item.File.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var shortcuts = current.SpotlightShortcuts;
        if (shortcuts is { Length: > 0 })
        {
            shortcuts = shortcuts.Select(item =>
            {
                var file = RelocateEntry(item);
                changed |= !ReferenceEquals(file, item);
                return file;
            }).DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return changed ? current with { Favorites = favorites, Recent = recent, SpotlightShortcuts = shortcuts } : current;
    }

    public static bool SamePath(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
