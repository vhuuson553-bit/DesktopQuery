using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesktopSearch;

internal enum EntryKind { Document, Software }
internal enum SearchFilter { All, Document, Software }

internal sealed record DesktopEntry(string Path, string Name, string Location, string FileType, EntryKind Kind)
{
    private string? quickMeta;

    internal bool IsSystemLocation => WindowsDesktopView.IsFavoriteLocation(Path);

    public string DisplayName => Kind == EntryKind.Software && FileType == "快捷方式"
        ? System.IO.Path.GetFileNameWithoutExtension(Name)
        : Name;

    [JsonIgnore]
    public string QuickMeta => quickMeta ??= ReadQuickMeta();

    private string ReadQuickMeta()
    {
        if (IsSystemLocation || FileType == "快捷方式")
            return "";
        try
        {
            if (FileType == "文件夹")
            {
                var dir = new DirectoryInfo(Path);
                return dir.Exists ? FormatTime(dir.LastWriteTime) : "";
            }
            var info = new FileInfo(Path);
            return info.Exists ? $"{FormatTime(info.LastWriteTime)} · {FormatSize(info.Length)}" : "";
        }
        catch
        {
            return "";
        }
    }

    private static string FormatTime(DateTime time) =>
        time.Year == DateTime.Now.Year ? time.ToString("MM-dd HH:mm") : time.ToString("yyyy-MM-dd");

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{Math.Max(1, (bytes + 512) / 1024)} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB"
    };
}

internal static class DesktopFileTypes
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = "Word", [".docm"] = "Word", [".doc"] = "Word", [".dotx"] = "Word",
        [".xlsx"] = "Excel", [".xlsm"] = "Excel", [".xls"] = "Excel", [".xlsb"] = "Excel", [".xltx"] = "Excel",
        [".pptx"] = "PowerPoint", [".pptm"] = "PowerPoint", [".ppt"] = "PowerPoint", [".ppsx"] = "PowerPoint",
        [".pdf"] = "PDF", [".xps"] = "XPS", [".oxps"] = "XPS",
        [".txt"] = "文本", [".log"] = "文本", [".md"] = "Markdown", [".markdown"] = "Markdown",
        [".csv"] = "CSV", [".tsv"] = "TSV", [".rtf"] = "RTF",
        [".odt"] = "文本文档", [".ods"] = "电子表格", [".odp"] = "演示文稿",
        [".wps"] = "WPS 文档", [".et"] = "WPS 表格", [".dps"] = "WPS 演示",
        [".html"] = "网页", [".htm"] = "网页", [".mht"] = "网页",
        [".xml"] = "XML", [".json"] = "JSON", [".yaml"] = "YAML", [".yml"] = "YAML",
        [".epub"] = "电子书", [".chm"] = "帮助文档", [".eml"] = "邮件", [".msg"] = "邮件",
        [".one"] = "OneNote", [".pub"] = "Publisher", [".vsdx"] = "Visio",
        [".ofd"] = "OFD", [".dwg"] = "CAD", [".dxf"] = "CAD",
        [".exe"] = "可执行程序", [".com"] = "可执行程序",
        [".lnk"] = "快捷方式", [".appref-ms"] = "快捷方式"
    };

    public static (string Type, EntryKind Kind)? Identify(string path)
    {
        var extension = Path.GetExtension(path);
        if (!Types.TryGetValue(extension, out var type))
            return null;

        return (type, type is "可执行程序" or "快捷方式" ? EntryKind.Software : EntryKind.Document);
    }
}

internal readonly record struct MatchSpan(int Start, int Length);

internal sealed record MatchText(string Text, IReadOnlyList<MatchSpan> Spans)
{
    public bool Equals(MatchText? other) =>
        other is not null && Text == other.Text && Spans.SequenceEqual(other.Spans);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Text);
        foreach (var span in Spans)
            hash.Add(span);
        return hash.ToHashCode();
    }
}

internal sealed record SearchHit(DesktopEntry File, MatchText Title, int Score);

internal static partial class DesktopSearchQuery
{
    public const int TermWeight = 128;

    public static string[] GetTerms(string query) => Separators().Split(query)
        .Where(term => term.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();

    // 结果集动辄数千条，ICU 文化比较是排序热点；OrdinalIgnoreCase 快一个数量级。
    internal static IOrderedEnumerable<SearchHit> Rank(IEnumerable<SearchHit> hits) =>
        hits.OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.File.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(hit => hit.File.Path, StringComparer.OrdinalIgnoreCase);

    internal static SearchHit? Match(DesktopEntry file, string query, string[] terms, bool matchAnyTerm = false)
    {
        var name = file.Name;
        if (terms.Length == 0)
            return null;

        // 默认 AND 模式：首个关键词为前提，其余关键词依次缩小范围；OR 模式则命中任意关键词即可。
        var matches = 0;
        var prevIndex = -1;
        var inOrder = true;
        var pinyinUsed = false;
        var firstStartsAtZero = false;
        var hasChineseName = ChinesePinyin.ContainsChinese(name);
        for (var t = 0; t < terms.Length; t++)
        {
            var term = terms[t];
            var idx = name.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 && hasChineseName && ChinesePinyin.TryMatch(name, term, out var pyStart, out _))
            {
                idx = pyStart;
                pinyinUsed = true;
            }
            if (idx < 0)
            {
                if (!matchAnyTerm)
                    return null;
                continue;
            }
            if (t == 0 && idx == 0)
                firstStartsAtZero = true;
            matches++;
            if (idx <= prevIndex)
                inOrder = false;
            prevIndex = idx;
        }
        if (matches == 0)
            return null;

        var stem = Path.GetFileNameWithoutExtension(name);
        var exact = name.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            stem.Equals(query, StringComparison.OrdinalIgnoreCase);
        var startsWith = name.StartsWith(query, StringComparison.OrdinalIgnoreCase);
        if (!exact && pinyinUsed && terms.Length == 1 && ChinesePinyin.TryMatch(stem, query, out var qStart, out var qLen))
        {
            if (qStart == 0 && qLen == stem.Length)
                exact = true;
            else if (qStart == 0)
                startsWith = true;
        }
        var startsWithFirst = firstStartsAtZero || name.StartsWith(terms[0], StringComparison.OrdinalIgnoreCase);
        var score = matches * TermWeight
            + (exact ? 32 : startsWith ? 16 : startsWithFirst ? 8 : 0)
            + (inOrder && matches > 1 ? 4 : 0)
            + (pinyinUsed ? -2 : 0)
            + GetPathQualityDelta(file.Path);
        var title = file.DisplayName;
        var titleHasChinese = ChinesePinyin.ContainsChinese(title);
        var spans = new List<MatchSpan>();
        foreach (var term in terms)
        {
            var foundLiteral = false;
            for (var start = title.IndexOf(term, StringComparison.OrdinalIgnoreCase); start >= 0;
                start = title.IndexOf(term, start + 1, StringComparison.OrdinalIgnoreCase))
            {
                spans.Add(new MatchSpan(start, term.Length));
                foundLiteral = true;
            }
            if (!foundLiteral && titleHasChinese && ChinesePinyin.TryMatch(title, term, out var pyStart, out var pyLength))
                spans.Add(new MatchSpan(pyStart, pyLength));
        }

        var merged = new List<MatchSpan>();
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (merged.Count > 0)
            {
                var previous = merged[^1];
                var previousEnd = previous.Start + previous.Length;
                if (span.Start < previousEnd)
                {
                    var end = Math.Max(previousEnd, span.Start + span.Length);
                    merged[^1] = new MatchSpan(previous.Start, end - previous.Start);
                    continue;
                }
            }
            merged.Add(span);
        }

        return new SearchHit(file, new MatchText(title, merged.AsReadOnly()), score);
    }

    // 压低系统组件仓、包缓存与开发依赖目录噪音，同时微幅提权用户桌面与 Downloads。
    internal static int GetPathQualityDelta(string path)
    {
        if (path.Contains("\\Windows\\WinSxS\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\Windows\\servicing\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\Windows\\SystemApps\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\Windows\\Installer\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\Windows\\diagnostics\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\ProgramData\\Package Cache\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\AppData\\Local\\Packages\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\AppData\\Local\\Temp\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\.venv\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\NuGet\\Packages\\", StringComparison.OrdinalIgnoreCase))
        {
            return -90;
        }
        if (path.Contains("\\Windows\\SendTo\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\build\\windows\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\runner\\Debug\\", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("\\bin\\Debug\\", StringComparison.OrdinalIgnoreCase))
        {
            return -75;
        }
        if (path.Contains("\\Desktop\\", StringComparison.OrdinalIgnoreCase))
            return 12;
        if (path.Contains("\\Start Menu\\Programs\\", StringComparison.OrdinalIgnoreCase))
            return 10;
        if (path.Contains("\\Downloads\\", StringComparison.OrdinalIgnoreCase))
            return 10;
        return 0;
    }

    [GeneratedRegex("[\\s,，、;；\"“”‘’]+")]
    private static partial Regex Separators();
}
