using System.ComponentModel;
using System.IO;

namespace DesktopSearch;

internal sealed record DesktopClassificationRule(string Folder, string[] Keywords, bool ImagesOnly = false);

internal static class DesktopClassification
{
    internal sealed record Candidate(string Path, long Length, DateTime Created, DateTime Modified,
        string[] AvailableFolders, string? SuggestedFolder, string Hint)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public ArchiveFileContext? ModelContext { get; init; }
        public bool KeepLocalSuggestion { get; init; }
    }

    internal sealed record MoveRequest(Candidate File, string Folder);
    internal sealed record MoveResult(List<(string Source, string Target)> Moved, List<string> Skipped, List<string> CreatedFolders);

    private const FileAttributes ExcludedAttributes =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    public static IReadOnlyList<DesktopClassificationRule> DefaultRules { get; } = [];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic", ".svg"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar"
    };

    private const int MaxTargetFolderDepth = 4;
    private const int MaxTargetFolders = 600;
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "release", "debug", "dist", "build", "out", "target",
        "packages", "vendor", "venv", "__pycache__", "site-packages", "bower_components"
    };

    public static string[] CollectTargetFolders(string desktop, IReadOnlyList<DesktopClassificationRule> savedRules,
        Func<string, bool> canManage)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();

        foreach (var rule in savedRules)
        {
            if (rule is null || !IsDesktopSubfolder(rule.Folder))
                continue;
            if (IsAvailableFolder(desktop, rule.Folder, canManage) && set.Add(rule.Folder))
                ordered.Add(rule.Folder);
        }

        var directories = new Queue<(string FullPath, int Depth)>();
        directories.Enqueue((desktop, 0));
        var options = new EnumerationOptions { AttributesToSkip = ExcludedAttributes, IgnoreInaccessible = true };
        while (directories.TryDequeue(out var current))
        {
            if (current.Depth >= MaxTargetFolderDepth || ordered.Count >= MaxTargetFolders)
                continue;
            try
            {
                foreach (var dir in new DirectoryInfo(current.FullPath).EnumerateDirectories("*", options))
                {
                    var name = dir.Name;
                    if (name.StartsWith('.') || SkippedDirectoryNames.Contains(name))
                        continue;
                    var relative = Path.GetRelativePath(desktop, dir.FullName);
                    if (!IsDesktopSubfolder(relative))
                        continue;
                    if (set.Add(relative))
                    {
                        ordered.Add(relative);
                        if (ordered.Count >= MaxTargetFolders)
                            break;
                    }
                    if (current.Depth + 1 < MaxTargetFolderDepth)
                        directories.Enqueue((dir.FullName, current.Depth + 1));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        return ordered.ToArray();
    }

    public static Candidate[] Preview(string desktop, IReadOnlyList<DesktopClassificationRule> savedRules,
        Func<string, bool> canManage, DesktopArchiveContext? archive = null, bool allowCreateFolder = false,
        string? targetRoot = null)
    {
        var destinationRoot = string.IsNullOrWhiteSpace(targetRoot) ? desktop : NormalizeRoot(targetRoot);
        var rules = savedRules.Where(rule => rule is not null && rule.Keywords is { Length: > 0 } &&
            IsDesktopSubfolder(rule.Folder)).ToArray();
        var folders = archive?.Folders ?? rules.Select(rule => rule.Folder).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(folder => IsAvailableFolder(destinationRoot, folder, canManage)).ToArray();
        if (folders.Length == 0 && !allowCreateFolder)
            throw new DirectoryNotFoundException();

        var files = new DirectoryInfo(desktop).EnumerateFiles("*", new EnumerationOptions
        {
            AttributesToSkip = ExcludedAttributes,
            IgnoreInaccessible = false
        });
        var candidates = new List<Candidate>();
        foreach (var file in files)
        {
            if (file.Name.StartsWith("~$", StringComparison.Ordinal))
                continue;
            var isImage = ImageExtensions.Contains(file.Extension);
            if (!isImage && !ArchiveExtensions.Contains(file.Extension) &&
                DesktopFileTypes.Identify(file.FullName) is not { Kind: EntryKind.Document })
                continue;

            var checks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool CanUseFolder(string folder)
            {
                if (!checks.TryGetValue(folder, out var ready))
                {
                    ready = IsAvailableFolder(destinationRoot, folder, canManage) && !HasDestinationConflict(destinationRoot, folder, file.Name);
                    checks.Add(folder, ready);
                }
                return ready;
            }

            // The full directory tree is shared by the preview rows. Only shortlisted or
            // explicitly chosen destinations need a live file check before the final move.
            var available = archive is null ? folders.Where(CanUseFolder).ToArray() : folders;
            var name = Path.GetFileNameWithoutExtension(file.Name);
            var matches = rules.Where(rule => (!rule.ImagesOnly || isImage) && rule.Keywords.Any(keyword =>
                    !string.IsNullOrWhiteSpace(keyword) && name.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                .Select(rule => rule.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var ruleFolder = matches is [var match]
                ? available.FirstOrDefault(folder => folder.Equals(match, StringComparison.OrdinalIgnoreCase) && CanUseFolder(folder))
                : null;
            var recommendation = archive?.Recommend(file.Name, available, ruleFolder, CanUseFolder);
            var suggested = recommendation?.Folder ?? ruleFolder;
            var hint = recommendation?.Hint ?? (matches.Length switch
            {
                0 => "待确认 · 未找到合适的目标",
                > 1 => "待确认 · 匹配多个类别",
                _ when suggested is null => "待确认 · 建议目标不可用或已有同名项目",
                _ => "已匹配归类规则"
            });

            if ((available.Length == 0 || recommendation?.ModelContext.Folders.Length == 0) && !allowCreateFolder)
                hint = "没有可用的归档目标，保留原位";
            candidates.Add(new(file.FullName, file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc,
                available, suggested, hint)
            {
                ModelContext = recommendation?.ModelContext ?? (allowCreateFolder ? new ArchiveFileContext(file.Name, [], null) : null),
                KeepLocalSuggestion = recommendation?.HasPriority == true
            });
        }

        return Sort(candidates);
    }

    public static Candidate[] ApplyAiSuggestions(Candidate[] candidates,
        IReadOnlyDictionary<string, AiClassificationSuggestion> suggestions, string? desktop = null) =>
        Sort(candidates.Select(candidate =>
        {
            if (candidate.KeepLocalSuggestion || !suggestions.TryGetValue(candidate.Name, out var ai))
                return candidate;
            if (ai.Folder is { } folder)
            {
                if (candidate.AvailableFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                    return candidate with { SuggestedFolder = folder, Hint = $"DeepSeek · {ai.Reason}" };
                if (ai.IsNewFolder && IsDesktopSubfolder(folder) &&
                    (desktop is null || !HasDestinationConflict(desktop, folder, candidate.Name)))
                {
                    var expanded = new[] { folder }.Concat(candidate.AvailableFolders)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    return candidate with
                    {
                        AvailableFolders = expanded,
                        SuggestedFolder = folder,
                        Hint = $"DeepSeek · 新建文件夹 · {ai.Reason}"
                    };
                }
            }
            return candidate.SuggestedFolder is not null || candidate.AvailableFolders.Length == 0
                ? candidate : candidate with { Hint = $"待确认 · {ai.Reason}" };
        }));

    private static Candidate[] Sort(IEnumerable<Candidate> candidates) =>
        candidates.OrderByDescending(file => file.SuggestedFolder is not null)
            .ThenBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public static MoveResult Move(string desktop, MoveRequest[] requests, Func<string, bool> canManageSource,
        string? targetRoot = null, Func<string, bool>? canManageTarget = null)
    {
        var destinationRoot = string.IsNullOrWhiteSpace(targetRoot) ? desktop : NormalizeRoot(targetRoot);
        var checkTarget = canManageTarget ?? canManageSource;
        var result = new MoveResult([], [], []);
        var createdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            var file = request.File;
            try
            {
                var source = new FileInfo(file.Path);
                var folder = Path.Combine(destinationRoot, request.Folder);
                var folderAllowed = file.AvailableFolders.Contains(request.Folder, StringComparer.OrdinalIgnoreCase)
                    || (Directory.Exists(folder) && checkTarget(folder));
                if (!IsDesktopSubfolder(request.Folder) || !folderAllowed ||
                    !string.Equals(source.DirectoryName, desktop, StringComparison.OrdinalIgnoreCase) ||
                    !canManageSource(file.Path) || !source.Exists || (source.Attributes & ExcludedAttributes) != 0 ||
                    source.Length != file.Length || source.CreationTimeUtc != file.Created || source.LastWriteTimeUtc != file.Modified)
                {
                    result.Skipped.Add($"{file.Name} · 文件已变动或不可访问");
                    continue;
                }
                var target = Path.Combine(folder, file.Name);
                var createdNow = false;
                if (!Directory.Exists(folder) && !File.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                    createdNow = true;
                }
                if (!IsAvailableFolder(destinationRoot, request.Folder, checkTarget) || Exists(target))
                {
                    if (createdNow)
                    {
                        try { Directory.Delete(folder, false); } catch { }
                    }
                    result.Skipped.Add($"{file.Name} · 目标不可用或已有同名项目");
                    continue;
                }
                DesktopFileOperations.MoveWithoutOverwrite(file.Path, target);
                result.Moved.Add((file.Path, target));
                if (createdNow && createdSet.Add(folder))
                    result.CreatedFolders.Add(folder);
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 80 or 183)
            {
                result.Skipped.Add($"{file.Name} · 目标已有同名项目");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                result.Skipped.Add($"{file.Name} · 无法移动，请检查文件占用和权限");
            }
        }
        return result;
    }

    public static string NormalizeRoot(string root)
    {
        var full = Path.GetFullPath(root);
        return Path.GetPathRoot(full)?.Equals(full, StringComparison.OrdinalIgnoreCase) == true
            ? full
            : Path.TrimEndingDirectorySeparator(full);
    }

    public static bool CanManageUnderRoot(string root, string path)
    {
        var normalizedRoot = NormalizeRoot(root);
        var fullPath = NormalizeRoot(path);
        var prefix = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        if (!fullPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            for (var part = fullPath; part is not null && !NormalizeRoot(part).Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase);
                 part = Path.GetDirectoryName(part))
            {
                if (Exists(part) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsDesktopSubfolder(string? relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) && relativePath.Split(Path.DirectorySeparatorChar).All(part =>
            part is not ("" or "." or "..") &&
            !part.EndsWith(' ') && !part.EndsWith('.') && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    private static bool IsAvailableFolder(string root, string relativePath, Func<string, bool> canManage)
    {
        var normalizedRoot = NormalizeRoot(root);
        var path = Path.Combine(normalizedRoot, relativePath);
        if (!Directory.Exists(path) || !canManage(path))
            return false;
        try
        {
            for (var part = path; part is not null && !NormalizeRoot(part).Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase);
                 part = Path.GetDirectoryName(part))
                if ((File.GetAttributes(part) & ExcludedAttributes) != 0)
                    return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public static bool HasDestinationConflict(string desktop, string folder, string fileName) =>
        Exists(Path.Combine(desktop, folder, fileName));
}
