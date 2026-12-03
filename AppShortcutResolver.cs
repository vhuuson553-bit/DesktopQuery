using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopSearch;

// 通用软件快捷方式自愈器：
// 解决软件更新/重装/迁目录后，极速搜索框、收藏夹或最近打开中仍指向旧版 .lnk/.exe 或失效目标的问题。
internal static class AppShortcutResolver
{
    private static readonly HashSet<string> SkippedDesktopDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", ".idea", ".vscode", ".venv", "venv",
        "node_modules", "bin", "obj", "release", "packages", "__pycache__",
        "target", "build", "dist", ".gradle", "gradle", "$RECYCLE.BIN"
    };

    private static readonly HashSet<string> GenericLauncherStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "wscript", "cscript", "rundll32", "mshta", "conhost", "wt",
        "update", "squirrel", "msedge_proxy", "chrome_proxy", "brave_proxy"
    };

    private readonly record struct CanonicalShortcut(
        string LinkPath,
        string DisplayName,
        string TargetPath,
        string TargetStem,
        Version? TargetVersion,
        DateTime TargetWriteUtc,
        DateTime LinkWriteUtc,
        int Priority);

    public static DesktopEntry? TryRelocateOnDesktop(DesktopEntry entry, Func<string, string?> getLocation)
    {
        if (entry.IsSystemLocation || string.IsNullOrWhiteSpace(entry.Path))
            return null;
        if (File.Exists(entry.Path) || Directory.Exists(entry.Path))
            return null;

        var targetFileName = Path.GetFileName(entry.Path);
        if (string.IsNullOrWhiteSpace(targetFileName))
            targetFileName = entry.Name;
        if (string.IsNullOrWhiteSpace(targetFileName))
            return null;

        var isFolder = entry.FileType == "文件夹";
        var isShortcut = DesktopSurface.IsShellLink(targetFileName) ||
                         targetFileName.EndsWith(".url", StringComparison.OrdinalIgnoreCase);
        var normalizedDisplay = NormalizeName(entry.DisplayName);

        (string Root, int RootPriority)[] desktopRoots =
        [
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 2),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), 1)
        ];

        string? bestPath = null;
        var bestScore = (Exact: -1, RootPriority: -1, NegDepth: int.MinValue, WriteUtc: DateTime.MinValue);

        foreach (var (root, rootPriority) in desktopRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            if (isFolder)
            {
                foreach (var (dirPath, depth) in EnumerateDesktopDirectoriesSafe(root, maxDepth: 5))
                {
                    if (!Path.GetFileName(dirPath).Equals(targetFileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var score = (Exact: 1, RootPriority: rootPriority, NegDepth: -depth, WriteUtc: SafeDirectoryWriteTimeUtc(dirPath));
                    if (score.CompareTo(bestScore) > 0)
                    {
                        bestScore = score;
                        bestPath = dirPath;
                    }
                }
            }
            else
            {
                foreach (var (filePath, depth) in EnumerateDesktopFilesSafe(root, maxDepth: 5))
                {
                    var name = Path.GetFileName(filePath);
                    var exact = name.Equals(targetFileName, StringComparison.OrdinalIgnoreCase);
                    var stemMatch = false;
                    if (!exact && isShortcut &&
                        (DesktopSurface.IsShellLink(filePath) || filePath.EndsWith(".url", StringComparison.OrdinalIgnoreCase)))
                    {
                        stemMatch = NormalizeName(Path.GetFileNameWithoutExtension(filePath))
                            .Equals(normalizedDisplay, StringComparison.OrdinalIgnoreCase);
                    }
                    if (!exact && !stemMatch)
                        continue;

                    var score = (Exact: exact ? 1 : 0, RootPriority: rootPriority, NegDepth: -depth, WriteUtc: SafeWriteTimeUtc(filePath));
                    if (score.CompareTo(bestScore) > 0)
                    {
                        bestScore = score;
                        bestPath = filePath;
                    }
                }
            }
        }

        if (bestPath is null || UserDataStore.SamePath(entry.Path, bestPath))
            return null;

        var location = getLocation(bestPath) ?? Path.GetDirectoryName(bestPath) ?? "";
        var fileType = isFolder
            ? "文件夹"
            : DesktopSurface.IsShellLink(bestPath)
                ? "快捷方式"
                : entry.FileType;
        return new DesktopEntry(bestPath, Path.GetFileName(bestPath), location, fileType, entry.Kind);
    }

    public static DesktopEntry? TryResolveUpgradedEntry(DesktopEntry entry, Func<string, string?> getLocation)
    {
        if (entry.IsSystemLocation || entry.Kind != EntryKind.Software)
            return null;

        var candidates = EnumerateCanonicalShortcuts();
        return TryResolveFromCatalog(entry, candidates, getLocation);
    }

    public static bool TryReconcileUserData(UserData current, Func<string, string?> getLocation,
        out UserData updated, out List<string> upgradedNames)
    {
        updated = current;
        upgradedNames = [];

        var shortcuts = current.SpotlightShortcuts ?? [];
        var hasEntries = shortcuts.Any(s => !s.IsSystemLocation) ||
            current.Favorites.Any(f => !f.File.IsSystemLocation) ||
            current.Recent.Any(r => !r.File.IsSystemLocation);
        if (!hasEntries)
            return false;

        List<CanonicalShortcut>? catalog = null;
        var map = new Dictionary<string, DesktopEntry>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();

        void Inspect(DesktopEntry file)
        {
            if (file.IsSystemLocation || map.ContainsKey(file.Path))
                return;

            // 1. 若原路径已失效，优先在桌面本体及所有桌面子文件夹中自动寻回
            if (!File.Exists(file.Path) && !Directory.Exists(file.Path))
            {
                if (TryRelocateOnDesktop(file, getLocation) is { } relocated)
                {
                    map[file.Path] = relocated;
                    names.Add(relocated.DisplayName);
                    return;
                }
            }

            // 2. 软件条目进一步检查是否有新版/正式快捷方式
            if (file.Kind != EntryKind.Software)
                return;
            catalog ??= EnumerateCanonicalShortcuts();
            if (catalog.Count == 0)
                return;
            if (TryResolveFromCatalog(file, catalog, getLocation) is { } better)
            {
                map[file.Path] = better;
                names.Add(better.DisplayName);
            }
        }

        foreach (var item in shortcuts)
            Inspect(item);
        foreach (var fav in current.Favorites)
            Inspect(fav.File);
        foreach (var rec in current.Recent)
            Inspect(rec.File);

        if (map.Count == 0)
            return false;

        var nextShortcuts = shortcuts.Length == 0
            ? current.SpotlightShortcuts
            : shortcuts.Select(item => map.TryGetValue(item.Path, out var rep) ? rep : item)
                .DistinctBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var nextFavorites = current.Favorites
            .Select(fav => map.TryGetValue(fav.File.Path, out var rep) ? fav with { File = rep } : fav)
            .DistinctBy(fav => fav.File.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var nextRecent = current.Recent
            .Select(rec => map.TryGetValue(rec.File.Path, out var rep) ? rec with { File = rep } : rec)
            .DistinctBy(rec => rec.File.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        updated = current with
        {
            SpotlightShortcuts = nextShortcuts,
            Favorites = nextFavorites,
            Recent = nextRecent
        };
        upgradedNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return true;
    }

    private static DesktopEntry? TryResolveFromCatalog(DesktopEntry entry, List<CanonicalShortcut> catalog,
        Func<string, string?> getLocation)
    {
        var currentPathExists = File.Exists(entry.Path);
        var currentIsLink = DesktopSurface.IsShellLink(entry.Path);
        var currentTarget = currentIsLink
            ? (currentPathExists ? ResolveLinkTarget(entry.Path) : null)
            : (currentPathExists ? entry.Path : null);
        var currentTargetExists = !string.IsNullOrWhiteSpace(currentTarget) && File.Exists(currentTarget);
        var currentTargetBroken = currentIsLink && !string.IsNullOrWhiteSpace(currentTarget) && !File.Exists(currentTarget);

        var entryDisplay = NormalizeName(entry.DisplayName);
        var rawTargetStem = !string.IsNullOrWhiteSpace(currentTarget)
            ? NormalizeName(Path.GetFileNameWithoutExtension(currentTarget))
            : "";
        var currentTargetStem = GenericLauncherStems.Contains(rawTargetStem) ? "" : rawTargetStem;

        var matching = catalog.Where(c =>
            c.DisplayName.Equals(entryDisplay, StringComparison.OrdinalIgnoreCase) ||
            (currentTargetStem.Length > 0 && c.TargetStem.Length > 0 &&
             c.TargetStem.Equals(currentTargetStem, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (matching.Count == 0)
            return null;

        // 选出最优官方候选：优先版本号更高 -> 目标修改时间更新 -> 快捷方式修改时间更新 -> 桌面/开始菜单优先级
        var best = matching
            .OrderByDescending(c => c.TargetVersion ?? new Version(0, 0))
            .ThenByDescending(c => c.TargetWriteUtc)
            .ThenByDescending(c => c.LinkWriteUtc)
            .ThenByDescending(c => c.Priority)
            .First();

        if (UserDataStore.SamePath(entry.Path, best.LinkPath))
            return null;

        // 若已指向同一个有效目标且当前路径本身已是正式桌面/开始菜单快捷方式，则保持不动
        if (currentTargetExists && !string.IsNullOrWhiteSpace(currentTarget) &&
            !string.IsNullOrWhiteSpace(best.TargetPath) &&
            UserDataStore.SamePath(currentTarget, best.TargetPath) && !IsStaleOrSecondaryPath(entry.Path))
            return null;

        var shouldUpgrade = false;
        if (!currentPathExists || currentTargetBroken)
        {
            // 1. 原快捷方式或目标程序已失效/被更新器移走 -> 自动自愈
            shouldUpgrade = true;
        }
        else if (IsStaleOrSecondaryPath(entry.Path) || (!string.IsNullOrWhiteSpace(currentTarget) && IsStaleOrSecondaryPath(currentTarget)))
        {
            // 2. 原条目来自 SendTo / Debug / Downloads / Temp 等非正式路径，自动迁移到桌面或开始菜单正式快捷方式
            shouldUpgrade = true;
        }
        else if (currentTargetExists && !string.IsNullOrWhiteSpace(best.TargetPath))
        {
            // 3. 比较版本与更新时间：若官方快捷方式指向了更高版本或刚更新的新目标程序，自动跟进新版
            var curVer = ReadFileVersion(currentTarget!);
            var curTargetTime = SafeWriteTimeUtc(currentTarget!);
            var curLinkTime = SafeWriteTimeUtc(entry.Path);
            if (best.TargetVersion is not null && curVer is not null && best.TargetVersion > curVer)
                shouldUpgrade = true;
            else if (best.TargetWriteUtc > curTargetTime.AddMinutes(1) && best.LinkWriteUtc > curLinkTime.AddMinutes(1))
                shouldUpgrade = true;
        }

        if (!shouldUpgrade)
            return null;

        var location = getLocation(best.LinkPath) ?? Path.GetDirectoryName(best.LinkPath) ?? "";
        return new DesktopEntry(best.LinkPath, Path.GetFileName(best.LinkPath), location, "快捷方式", EntryKind.Software);
    }

    private static bool IsStaleOrSecondaryPath(string path) =>
        path.Contains("\\Windows\\SendTo\\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("\\build\\windows\\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("\\runner\\Debug\\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("\\bin\\Debug\\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("\\AppData\\Local\\Temp\\", StringComparison.OrdinalIgnoreCase) ||
        path.Contains("\\Downloads\\", StringComparison.OrdinalIgnoreCase);

    private static List<CanonicalShortcut> EnumerateCanonicalShortcuts()
    {
        var result = new List<CanonicalShortcut>();
        (string Dir, int Priority, bool IsDesktop)[] sources =
        [
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 5, true),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), 4, true),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"), 2, false),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"), 1, false)
        ];

        object? shell = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return result;
            shell = Activator.CreateInstance(shellType);

            foreach (var (dir, priority, isDesktop) in sources)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    continue;
                IEnumerable<(string Path, int Depth)> links;
                if (isDesktop)
                {
                    links = EnumerateDesktopFilesSafe(dir, maxDepth: 5)
                        .Where(item => item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    try { links = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories).Select(p => (p, 0)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                }

                foreach (var (linkPath, depth) in links)
                {
                    var name = Path.GetFileNameWithoutExtension(linkPath);
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("卸载", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var target = ResolveLinkTargetWithShell(shell!, linkPath);
                    var effectivePriority = isDesktop && depth > 0 ? Math.Max(3, priority - 1) : priority;

                    if (string.IsNullOrWhiteSpace(target))
                    {
                        // UWP / MSIX / Store 应用快捷方式常无传统 TargetPath，仍按名称纳入候选
                        result.Add(new CanonicalShortcut(
                            linkPath,
                            NormalizeName(name),
                            "",
                            "",
                            null,
                            DateTime.MinValue,
                            SafeWriteTimeUtc(linkPath),
                            effectivePriority));
                        continue;
                    }

                    if (!File.Exists(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rawStem = NormalizeName(Path.GetFileNameWithoutExtension(target));
                    var stem = GenericLauncherStems.Contains(rawStem) ? "" : rawStem;

                    result.Add(new CanonicalShortcut(
                        linkPath,
                        NormalizeName(name),
                        target,
                        stem,
                        ReadFileVersion(target),
                        SafeWriteTimeUtc(target),
                        SafeWriteTimeUtc(linkPath),
                        effectivePriority));
                }
            }
        }
        catch (COMException) { }
        finally
        {
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.ReleaseComObject(shell);
        }
        return result;
    }

    private static IEnumerable<(string Path, int Depth)> EnumerateDesktopFilesSafe(string root, int maxDepth)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
                yield return (file, depth);

            if (depth >= maxDepth)
                continue;

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var subDir in subDirs)
            {
                if (ShouldSkipDesktopDirectory(subDir))
                    continue;
                queue.Enqueue((subDir, depth + 1));
            }
        }
    }

    private static IEnumerable<(string Path, int Depth)> EnumerateDesktopDirectoriesSafe(string root, int maxDepth)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            if (depth >= maxDepth)
                continue;

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

            foreach (var subDir in subDirs)
            {
                if (ShouldSkipDesktopDirectory(subDir))
                    continue;
                yield return (subDir, depth);
                queue.Enqueue((subDir, depth + 1));
            }
        }
    }

    private static bool ShouldSkipDesktopDirectory(string dirPath)
    {
        var name = Path.GetFileName(dirPath);
        if (string.IsNullOrWhiteSpace(name) || SkippedDesktopDirectories.Contains(name))
            return true;
        try
        {
            var attrs = File.GetAttributes(dirPath);
            if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.System))
                return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
        return false;
    }

    private static string NormalizeName(string name) => name.Trim();

    private static DateTime SafeWriteTimeUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static DateTime SafeDirectoryWriteTimeUtc(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static Version? ReadFileVersion(string exePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (TryParseLooseVersion(info.ProductVersion, out var prod))
                return prod;
            if (TryParseLooseVersion(info.FileVersion, out var file))
                return file;
            if (info.FileMajorPart > 0 || info.FileMinorPart > 0 || info.FileBuildPart > 0)
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, Math.Max(0, info.FilePrivatePart));
        }
        catch { }
        return null;
    }

    private static bool TryParseLooseVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var clean = raw.Trim();
        var cut = clean.IndexOfAny(['+', '-', ' ']);
        if (cut > 0)
            clean = clean[..cut];
        if (Version.TryParse(clean, out var parsed) && (parsed.Major > 0 || parsed.Minor > 0 || parsed.Build > 0))
        {
            version = parsed;
            return true;
        }
        return false;
    }

    internal static string? ResolveLinkTarget(string lnkPath)
    {
        object? shell = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return null;
            shell = Activator.CreateInstance(shellType);
            return ResolveLinkTargetWithShell(shell!, lnkPath);
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.ReleaseComObject(shell);
        }
    }

    private static string? ResolveLinkTargetWithShell(object shell, string lnkPath)
    {
        object? shortcut = null;
        try
        {
            shortcut = ((dynamic)shell).CreateShortcut(lnkPath);
            string target = ((dynamic)shortcut!).TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
                Marshal.ReleaseComObject(shortcut);
        }
    }
}
