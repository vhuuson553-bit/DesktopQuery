using System.IO;
using System.IO.Enumeration;

namespace DesktopSearch;

internal sealed record SearchResults(SearchHit[] Hits, bool Building, bool Limited);

internal sealed class SearchSession(DesktopIndex desktop, FileNameIndex? disk,
    FileNameIndex? downloads = null, string? downloadsRoot = null, Func<UserData>? getUserData = null)
{
    public bool UseFullDisk { get; set; }
    public bool UseDownloads { get; set; }
    public bool MatchAnyTerm { get; set; }
    public bool FullDiskAvailable => disk is not null;
    public bool DownloadsAvailable => downloads is not null;

    public string ScopeText
    {
        get
        {
            if (!UseFullDisk || disk is null)
            {
                var baseScope = UseDownloads && downloads is not null
                    ? "范围：桌面及 Downloads"
                    : "范围：桌面及子文件夹";
                if (desktop.Status.Error is { } error)
                    return $"{baseScope} · {error}";
                if (UseDownloads && downloads?.Status is { Building: true, Error: null })
                    return $"{baseScope} · 正在索引 Downloads";
                return disk?.Status is { Building: true, Error: null }
                    ? $"{baseScope} · 正在后台准备全盘索引"
                    : baseScope;
            }
            var status = disk.Status;
            return status.Error ?? (status.Building
                ? $"范围：本机固定磁盘 · 后台索引中（已登记 {status.Count:N0} 项）"
                : $"范围：本机固定磁盘 · 已索引 {status.Count:N0} 项");
        }
    }

    public bool Building => desktop.Status.Building ||
        (UseDownloads && downloads?.Status.Building == true) ||
        (UseFullDisk && disk?.Status.Building == true);

    public bool CanOpenOutsideDesktop(string path) =>
        disk?.CanOpen(path) == true || downloads?.CanOpen(path) == true;

    public bool CoversIndexedFolder(string folder) => disk?.CoversFolder(folder) == true;

    public SearchResults? FindIndexedFolder(string folder, string query, int limit, CancellationToken token) =>
        disk?.SearchIndexedFolder(folder, query, limit, MatchAnyTerm, token);

    public SearchResults FindCachedFolder(FolderSearchSnapshot snapshot, string query, int limit, bool building,
        CancellationToken token)
    {
        var terms = DesktopSearchQuery.GetTerms(query);
        if (terms.Length == 0)
            return new SearchResults([], false, false);
        var anyTerm = MatchAnyTerm;

        IEnumerable<SearchHit> Matches()
        {
            foreach (var entry in snapshot.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (MatchesTerms(entry.Name, terms, anyTerm) &&
                    DesktopSearchQuery.Match(DescribeFolderEntry(entry), query, terms, anyTerm) is { } hit)
                    yield return hit;
            }
        }
        return RankFolderResults(Matches(), limit, building);
    }

    public SearchResults FindInFolder(string folder, string query, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var terms = DesktopSearchQuery.GetTerms(query);
        if (terms.Length == 0)
            return new SearchResults([], false, false);

        var anyTerm = MatchAnyTerm;
        var entries = new FileSystemEnumerable<SearchHit?>(folder, (ref FileSystemEntry item) =>
        {
            var entry = new FolderSearchEntry(item.ToFullPath(), item.FileName.ToString(), item.IsDirectory);
            return DesktopSearchQuery.Match(DescribeFolderEntry(entry), query, terms, anyTerm);
        }, new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        })
        {
            ShouldIncludePredicate = (ref FileSystemEntry item) =>
            {
                token.ThrowIfCancellationRequested();
                return MatchesTerms(item.FileName, terms, anyTerm);
            },
            ShouldRecursePredicate = (ref FileSystemEntry item) =>
                (item.Attributes & FileAttributes.ReparsePoint) == 0
        };
        return RankFolderResults(entries.OfType<SearchHit>(), limit, building: false);
    }

    private static bool MatchesTerms(ReadOnlySpan<char> name, string[] terms, bool anyTerm)
    {
        var hasChinese = ChinesePinyin.ContainsChinese(name);
        foreach (var term in terms)
        {
            var matched = name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (hasChinese && ChinesePinyin.TryMatch(name, term, out _, out _));
            if (matched == anyTerm)
                return anyTerm;
        }
        return !anyTerm;
    }

    private static DesktopEntry DescribeFolderEntry(FolderSearchEntry entry)
    {
        var (type, kind) = entry.IsDirectory
            ? ("文件夹", EntryKind.Document)
            : DesktopFileTypes.Identify(entry.Path) ?? ("文件", EntryKind.Document);
        return new DesktopEntry(entry.Path, entry.Name, Path.GetDirectoryName(entry.Path) ?? entry.Path, type, kind);
    }

    private static SearchResults RankFolderResults(IEnumerable<SearchHit> matches, int limit, bool building)
    {
        var hits = DesktopSearchQuery.Rank(matches).Take(limit + 1).ToArray();
        return new SearchResults(hits.Take(limit).ToArray(), building, hits.Length > limit);
    }

    public SearchResults Find(string query, bool fullDisk, CancellationToken token)
    {
        var anyTerm = MatchAnyTerm;
        var desktopHits = desktop.Search(query, token, anyTerm);
        var hits = desktopHits.AsEnumerable();
        if (!fullDisk || disk is null)
        {
            if (!UseDownloads || downloads is null)
                return LimitResults(hits, desktop.Status.Building);
            var downloadHits = downloads.Search(query,
                path => DownloadsFolder.GetLocation(downloadsRoot, path) ?? Path.GetDirectoryName(path) ?? "Downloads",
                token, matchAnyTerm: anyTerm);
            return LimitResults(hits.Concat(downloadHits).DistinctBy(hit => hit.File.Path, StringComparer.OrdinalIgnoreCase),
                desktop.Status.Building || downloads.Status.Building);
        }
        // 桌面索引把指向文档的 .lnk 归为文档，全盘索引把同一路径归为软件。
        // 为合并时会被移除的重复软件候选留出补位，最终仍由 LimitResults 按类别封顶。
        var extraSoftwareCandidates = desktopHits.Count(hit =>
            hit.File.Kind == EntryKind.Document && DesktopSurface.IsShellLink(hit.File.Path));
        var diskHits = disk.Search(query,
            path => desktop.GetLocation(path) ?? DownloadsFolder.GetLocation(downloadsRoot, path) ?? Path.GetDirectoryName(path) ?? path,
            token, extraSoftwareCandidates, anyTerm);
        return LimitResults(hits.Concat(diskHits).DistinctBy(hit => hit.File.Path, StringComparer.OrdinalIgnoreCase),
            desktop.Status.Building || disk.Status.Building);
    }

    private SearchResults LimitResults(IEnumerable<SearchHit> hits, bool building)
    {
        var boosted = ApplyUsageBoost(hits);
        var groups = boosted.GroupBy(hit => hit.File.Kind).ToArray();
        var limited = groups.Any(group => group.Count() >= FileNameIndex.ResultLimit);
        var ranked = DesktopSearchQuery.Rank(groups.SelectMany(group =>
            DesktopSearchQuery.Rank(group).Take(FileNameIndex.ResultLimit))).ToArray();
        return new SearchResults(ranked, building, limited);
    }

    private IEnumerable<SearchHit> ApplyUsageBoost(IEnumerable<SearchHit> hits)
    {
        var state = getUserData?.Invoke();
        if (state is null || (state.Favorites.Length == 0 && state.Recent.Length == 0))
            return hits;

        var favoriteBoost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var fav in state.Favorites)
            favoriteBoost[fav.File.Path] = fav.Pinned ? 56 : 48;

        var recentBoost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < state.Recent.Length; i++)
            recentBoost.TryAdd(state.Recent[i].File.Path, Math.Max(24, 40 - i));

        return hits.Select(hit =>
        {
            var bonus = 0;
            if (favoriteBoost.TryGetValue(hit.File.Path, out var favBonus))
                bonus += favBonus;
            if (recentBoost.TryGetValue(hit.File.Path, out var recBonus))
                bonus += recBonus;
            return bonus == 0 ? hit : hit with { Score = hit.Score + bonus };
        });
    }
}
