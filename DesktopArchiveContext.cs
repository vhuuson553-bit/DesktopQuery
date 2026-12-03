using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopSearch;

internal sealed record ArchiveMemoryEntry(string Family, string Extension, string Folder, int Confirmations);
internal sealed record ArchiveFolderHint(string Path, string[] IndexedTerms, int Confirmations);
internal sealed record ArchiveFileContext(string Name, ArchiveFolderHint[] Folders, string? PreferredFolder);
internal sealed record ArchiveRecommendation(string? Folder, string? Hint, bool HasPriority, ArchiveFileContext ModelContext);

internal sealed class DesktopArchiveContext
{
    private const int ChoiceLimit = 14;
    private const int MemoryLimit = 800;
    private static readonly Regex NameParts = new(@"[\p{IsCJKUnifiedIdeographs}]+|[A-Za-z]{2,}",
        RegexOptions.CultureInvariant);
    private static readonly HashSet<string> GenericTerms = new(StringComparer.Ordinal)
    {
        "文档", "文件", "资料", "其他", "归档", "附件", "副本", "版本", "最终", "目录", "整理",
        "DOCUMENT", "FILE", "COPY", "FINAL", "DRAFT", "FOLDER", "ARCHIVE", "DOCUMENTS", "FILES"
    };
    private static readonly string[][] RelatedTerms =
    [
        ["合同", "协议"], ["发票", "报销", "账单"], ["方案", "计划", "策划"],
        ["财务", "资金", "报表"], ["会议", "纪要"], ["报告", "总结", "汇报"]
    ];
    private static readonly HashSet<string> NoTerms = new(StringComparer.Ordinal);

    private readonly Dictionary<string, FolderProfile> profiles;
    private readonly LearnedRoute[] history;

    public string[] Folders { get; }

    public DesktopArchiveContext(string[] folders, IReadOnlyDictionary<string, string[]> indexedNames,
        IReadOnlyList<ArchiveMemoryEntry> memory)
    {
        Folders = folders;
        profiles = folders.ToDictionary(folder => folder, folder => new FolderProfile(
            Features(Signature(folder)), Features(Signature(Path.GetFileName(folder))),
            IndexedTerms(indexedNames.GetValueOrDefault(folder) ?? []),
            folder.Count(ch => ch == Path.DirectorySeparatorChar)), StringComparer.OrdinalIgnoreCase);
        history = PrepareMemory(memory);
    }

    private DesktopArchiveContext(string[] folders, Dictionary<string, FolderProfile> profiles, LearnedRoute[] history)
    {
        Folders = folders;
        this.profiles = profiles;
        this.history = history;
    }

    public DesktopArchiveContext WithMemory(IReadOnlyList<ArchiveMemoryEntry> memory) =>
        memory.Count == 0 && history.Length == 0 ? this : new(Folders, profiles, PrepareMemory(memory));

    public bool ContainsFolder(string folder) => profiles.ContainsKey(folder);

    public DesktopArchiveContext WithExamples(IReadOnlyDictionary<string, string[]> changedFolders)
    {
        if (changedFolders.Count == 0)
            return this;
        var updated = new Dictionary<string, FolderProfile>(profiles, StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, names) in changedFolders)
            if (updated.TryGetValue(folder, out var profile))
                updated[folder] = profile with { Indexed = IndexedTerms(names) };
        return new DesktopArchiveContext(Folders, updated, history);
    }

    private LearnedRoute[] PrepareMemory(IReadOnlyList<ArchiveMemoryEntry> memory) =>
        memory.Where(IsValidMemory)
            .Where(entry => profiles.ContainsKey(entry.Folder)).Take(MemoryLimit)
            .Select(entry => new LearnedRoute(entry, Features(entry.Family))).ToArray();

    private static HashSet<string> IndexedTerms(string[] names)
    {
        if (names.Length == 0)
            return NoTerms;
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            terms.UnionWith(Features(Signature(Path.GetFileNameWithoutExtension(name))));
        return terms;
    }

    public ArchiveRecommendation Recommend(string fileName, string[] availableFolders, string? ruleFolder,
        Func<string, bool> canUse)
    {
        var family = Signature(Path.GetFileNameWithoutExtension(fileName));
        var extension = Path.GetExtension(fileName);
        var terms = Features(family);
        var weightedSize = terms.Sum(Weight);
        var relatedTerms = RelatedTerms.Where(group => group.Any(terms.Contains)).ToArray();
        var memoryScores = new Dictionary<string, MemoryMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var learned in history)
        {
            var entry = learned.Entry;
            var exact = family == entry.Family;
            var overlap = Overlap(terms, learned.Terms);
            if (!exact && (overlap < 7 || overlap * 2 < weightedSize))
                continue;

            var confirmations = Math.Clamp(entry.Confirmations, 1, 20);
            var score = (exact ? 1000 : overlap) + confirmations + (extension.Equals(entry.Extension, StringComparison.OrdinalIgnoreCase) ? 3 : 0);
            if (!memoryScores.TryGetValue(entry.Folder, out var previous) || score > previous.Score)
                memoryScores[entry.Folder] = new MemoryMatch(score, confirmations);
        }

        var rankings = availableFolders.Select(folder =>
        {
            if (!profiles.TryGetValue(folder, out var profile))
                profile = new FolderProfile(NoTerms, NoTerms, NoTerms, folder.Count(ch => ch == Path.DirectorySeparatorChar));
            var memory = memoryScores.GetValueOrDefault(folder);
            var leaf = Overlap(terms, profile.Leaf);
            var indexed = Overlap(terms, profile.Indexed);
            var evidence = leaf * 3 + Overlap(terms, profile.Path) + indexed * 2;
            var relevance = evidence + relatedTerms.Count(group =>
                group.Any(profile.Path.Contains) || group.Any(profile.Indexed.Contains)) * 3;
            return new FolderMatch(folder, profile, memory, evidence, relevance);
        }).ToArray();

        var remembered = rankings.Where(match => match.Memory.Score > 0)
            .OrderByDescending(match => match.Memory.Score).Where(match => canUse(match.Folder)).Take(2).ToArray();
        var related = rankings.Where(match => match.Evidence >= 10).OrderByDescending(match => match.Evidence)
            .Where(match => canUse(match.Folder)).Take(2).ToArray();
        var learnedFolder = remembered.Length > 0 &&
            (remembered.Length == 1 || remembered[0].Memory.Score - remembered[1].Memory.Score >= 4)
            ? remembered[0].Folder : null;
        var indexedFolder = related.Length > 0 && related[0].Evidence >= 14 &&
            (related.Length == 1 || related[0].Evidence - related[1].Evidence >= 5)
            ? related[0].Folder : null;
        var preferred = ruleFolder ?? learnedFolder ?? indexedFolder;
        var hint = ruleFolder is not null ? "已匹配归类规则" :
            learnedFolder is not null ? "归档记忆 · 您曾将类似文件归入此处" :
            indexedFolder is not null ? "桌面索引 · 与目录或已归档文件相符" : null;

        var choices = rankings.OrderByDescending(match => match.Folder.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(match => match.Memory.Score).ThenByDescending(match => match.Relevance)
            .ThenBy(match => match.Profile.Depth).ThenBy(match => match.Folder, StringComparer.OrdinalIgnoreCase)
            .Where(match => canUse(match.Folder))
            .Take(ChoiceLimit)
            .Select(match => new ArchiveFolderHint(match.Folder,
                terms.Where(match.Profile.Indexed.Contains).OrderByDescending(Weight).ThenBy(term => term, StringComparer.Ordinal)
                    .Take(4).ToArray(), match.Memory.Confirmations))
            .ToArray();
        return new ArchiveRecommendation(preferred, hint, ruleFolder is not null || learnedFolder is not null,
            new ArchiveFileContext(fileName, choices, preferred));
    }

    public static ArchiveMemoryEntry[] Learn(IReadOnlyList<ArchiveMemoryEntry> memory, string desktop,
        IReadOnlyList<(string Source, string Target)> moved)
    {
        var entries = memory.Where(IsValidMemory).Take(MemoryLimit).ToList();
        foreach (var (source, target) in moved)
        {
            var family = Signature(Path.GetFileNameWithoutExtension(source));
            var extension = Path.GetExtension(source).ToUpperInvariant();
            var folder = Path.GetRelativePath(desktop, Path.GetDirectoryName(target)!);
            if (family.Length == 0 || !DesktopClassification.IsDesktopSubfolder(folder))
                continue;

            var previous = entries.Find(entry => entry.Family == family && entry.Extension == extension);
            entries.RemoveAll(entry => entry.Family == family && entry.Extension == extension);
            var count = previous?.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) == true
                ? Math.Clamp(previous.Confirmations, 1, 99_999) + 1 : 1;
            entries.Insert(0, new ArchiveMemoryEntry(family, extension, folder, count));
        }
        return entries.Take(MemoryLimit).ToArray();
    }

    private static bool IsValidMemory(ArchiveMemoryEntry? entry) => entry is { Confirmations: > 0 } &&
        !string.IsNullOrWhiteSpace(entry.Family) && entry.Extension is not null &&
        DesktopClassification.IsDesktopSubfolder(entry.Folder);

    private static string Signature(string value) => string.Join(" ",
        NameParts.Matches(value.Normalize(NormalizationForm.FormKC).ToUpperInvariant())
            .Select(match => match.Value).Where(part => part.Length > 1 && !GenericTerms.Contains(part)));

    private static HashSet<string> Features(string signature)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in signature.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            terms.Add(part);
            if (part[0] < '\u4E00' || part[0] > '\u9FFF')
                continue;
            for (var index = 0; index + 1 < part.Length; index++)
            {
                terms.Add(part.Substring(index, 2));
                if (index + 2 < part.Length)
                    terms.Add(part.Substring(index, 3));
            }
        }
        terms.ExceptWith(GenericTerms);
        return terms;
    }

    private static int Overlap(HashSet<string> query, HashSet<string> evidence) => query.Where(evidence.Contains).Sum(Weight);

    private static int Weight(string term) => Math.Min(term.Length - 1, 5);

    private sealed record FolderProfile(HashSet<string> Path, HashSet<string> Leaf, HashSet<string> Indexed, int Depth);
    private sealed record LearnedRoute(ArchiveMemoryEntry Entry, HashSet<string> Terms);
    private readonly record struct MemoryMatch(int Score, int Confirmations);
    private sealed record FolderMatch(string Folder, FolderProfile Profile, MemoryMatch Memory, int Evidence, int Relevance);
}
