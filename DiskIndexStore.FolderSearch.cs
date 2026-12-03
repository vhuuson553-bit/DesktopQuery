using System.IO;

namespace DesktopSearch;

internal sealed partial class DiskIndexStore
{
    internal const string FolderCatalogState = "folder_catalog_v1";
    private const int SmallFolderCandidateLimit = 4096;
    private bool folderCatalog;
    private WindowsSqlite.Statement? insertFolderName, touchFolderName, insertFolderKeys, deleteFolderKeys;

    private void CreateFolderCatalog()
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS folder_names (
                id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                name TEXT NOT NULL, seen INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS folder_names_name ON folder_names(name);
            CREATE VIRTUAL TABLE IF NOT EXISTS folder_terms USING fts5(keys, content='', detail=none, columnsize=0);
            """);
        insertFolderName = db.Prepare("INSERT OR IGNORE INTO folder_names(path,name,seen) VALUES(?1,?2,?3) RETURNING id;");
        touchFolderName = db.Prepare("UPDATE folder_names SET seen=?1 WHERE path=?2 AND seen<>?1;");
        insertFolderKeys = db.Prepare("INSERT INTO folder_terms(rowid,keys) VALUES(?1,?2);");
        deleteFolderKeys = db.Prepare("INSERT INTO folder_terms(folder_terms,rowid,keys) VALUES('delete',?1,?2);");
        folderCatalog = true;
    }

    private void DeleteFolderTerms(long id, string foldedName)
    {
        if (deleteFolderKeys is null || string.IsNullOrEmpty(foldedName))
            return;
        deleteFolderKeys.Bind(1, id);
        deleteFolderKeys.Bind(2, NameKeys(foldedName));
        deleteFolderKeys.Run();
    }

    public void ObserveDirectory(string path, long generation)
    {
        if (insertFolderName is null || touchFolderName is null || insertFolderKeys is null)
            return;
        var name = Path.GetFileName(path).ToUpperInvariant();
        insertFolderName.Bind(1, path);
        insertFolderName.Bind(2, name);
        insertFolderName.Bind(3, generation);
        if (insertFolderName.Step())
        {
            var id = insertFolderName.Integer(0);
            insertFolderName.Step();
            insertFolderName.Reset();
            insertFolderKeys.Bind(1, id);
            insertFolderKeys.Bind(2, NameKeys(name));
            insertFolderKeys.Run();
            return;
        }
        insertFolderName.Reset();
        touchFolderName.Bind(1, generation);
        touchFolderName.Bind(2, path);
        touchFolderName.Run();
    }

    private void RemoveFolderTree(string path)
    {
        const string predicate = "path=?1 OR (path>=?2 AND path<?3)";
        var lower = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var upper = lower[..^1] + ']';
        var victims = new List<(long Id, string Name)>();
        using (var scan = db.Prepare("SELECT id,name FROM folder_names WHERE " + predicate + ";"))
        {
            scan.Bind(1, path);
            scan.Bind(2, lower);
            scan.Bind(3, upper);
            while (scan.Step())
                victims.Add((scan.Integer(0), scan.Text(1) ?? ""));
        }
        foreach (var (id, name) in victims)
            DeleteFolderTerms(id, name);

        using var folders = db.Prepare("DELETE FROM folder_names WHERE " + predicate + ";");
        folders.Bind(1, path);
        folders.Bind(2, lower);
        folders.Bind(3, upper);
        folders.Run();
    }

    internal static SearchResults SearchFolder(string database, string folder, string query, int limit,
        bool building, bool matchAnyTerm, CancellationToken token)
    {
        var words = DesktopSearchQuery.GetTerms(query);
        if (words.Length == 0)
            return new SearchResults([], building, false);
        var lower = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        var upper = lower[..^1] + ']';

        using var connection = OpenReader(database);
        using var cancellation = token.Register(connection.Interrupt);
        token.ThrowIfCancellationRequested();
        connection.RegisterOrdinalIgnoreCaseCollation();
        try
        {
            var files = ReadFolderMatches(connection, "files", "terms", lower, upper, query, words, limit,
                matchAnyTerm, directory: false, token);
            var folders = ReadFolderMatches(connection, "folder_names", "folder_terms", lower, upper, query, words, limit,
                matchAnyTerm, directory: true, token);
            var hits = DesktopSearchQuery.Rank(files.Concat(folders)).Take(limit + 1).ToArray();
            return new SearchResults(hits.Take(limit).ToArray(), building, hits.Length > limit);
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static List<SearchHit> ReadFolderMatches(WindowsSqlite connection, string table, string terms,
        string lower, string upper, string query, string[] words, int limit, bool matchAnyTerm, bool directory,
        CancellationToken token)
    {
        const string pathRange = "f.path>=?1 AND f.path<?2";
        var positions = words.Select((_, i) => $"instr(f.name,?{i + 3})").ToArray();
        var hasTerms = string.Join(matchAnyTerm ? " OR " : " AND ", positions.Select(p => $"{p}>0"));
        var matchCount = string.Join("+", positions.Select(p => $"({p}>0)"));
        var exact = $"?{words.Length + 3}";
        var ftsParameter = words.Length + 4;
        var select = directory ? $"f.path AS matched_path,{(int)EntryKind.Document},'文件夹'" : "f.path AS matched_path,f.kind,f.type";
        var useFts = !IsSmallFolderRange(connection, table, lower, upper);
        var shortFts = useFts && words.Length == 1 && words[0].Length == 1;
        var source = useFts ? $"{terms} CROSS JOIN {table} f ON f.id={terms}.rowid" : $"{table} f";
        var filter = useFts ? $"{terms} MATCH ?{ftsParameter} AND " : "";
        var score = $"({matchCount})*{DesktopSearchQuery.TermWeight}+CASE WHEN f.name={exact} OR " +
            $"(substr(f.name,1,length({exact})+1)={exact}||'.' AND instr(substr(f.name,length({exact})+2),'.')=0) " +
            $"THEN 32 WHEN instr(f.name,{exact})=1 THEN 16 WHEN instr(f.name,?3)=1 THEN 8 ELSE 0 END";
        if (positions.Length > 1)
        {
            var inOrder = positions.Skip(1).Select((position, i) =>
            {
                var prior = i == 0 ? positions[0] : $"max({string.Join(",", positions.Take(i + 1))})";
                return $"({position}=0 OR {position}>{prior})";
            });
            score += $"+CASE WHEN ({matchCount})>1 AND {string.Join(" AND ", inOrder)} THEN 4 ELSE 0 END";
        }
        var candidates = "";
        if (shortFts)
        {
            // Keep name prefixes even when the one-character match has millions of postings.
            var prefixFilter = char.ToUpperInvariant(words[0][0]) == char.MaxValue
                ? "f.name>=?3" : $"f.name>=?3 AND f.name<?{ftsParameter + 1}";
            candidates = $"""
                WITH candidates AS MATERIALIZED (
                    SELECT id FROM (SELECT f.id FROM {table} f WHERE {prefixFilter} AND {pathRange} LIMIT {ShortQueryCandidates})
                    UNION
                    SELECT id FROM (SELECT f.id FROM {source} WHERE {filter}{pathRange} AND ({hasTerms}) LIMIT {ShortQueryCandidates})
                )
                """;
            source = $"candidates CROSS JOIN {table} f ON f.id=candidates.id";
            filter = "";
        }
        using var statement = connection.Prepare($"""
            {candidates}
            SELECT {select},f.name AS filename,{score} AS score
            FROM {source}
            WHERE {filter}{pathRange} AND ({hasTerms})
            ORDER BY score DESC,filename COLLATE ORDINAL_NOCASE,matched_path COLLATE ORDINAL_NOCASE
            LIMIT {limit + 1};
            """);
        statement.Bind(1, lower);
        statement.Bind(2, upper);
        for (var i = 0; i < words.Length; i++)
            statement.Bind(i + 3, words[i].ToUpperInvariant());
        statement.Bind(words.Length + 3, query.ToUpperInvariant());
        if (useFts)
            statement.Bind(ftsParameter, string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)));
        if (shortFts && char.ToUpperInvariant(words[0][0]) is var first && first != char.MaxValue)
            statement.Bind(ftsParameter + 1, ((char)(first + 1)).ToString());

        var hits = new List<SearchHit>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (statement.Step())
        {
            token.ThrowIfCancellationRequested();
            var path = statement.Text(0)!;
            seenPaths.Add(path);
            var entry = new DesktopEntry(path, Path.GetFileName(path), Path.GetDirectoryName(path) ?? path,
                statement.Text(2)!, (EntryKind)statement.Integer(1));
            if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                hits.Add(hit);
        }

        if (words.Any(word => ChinesePinyin.IsAsciiPinyinCandidate(word)))
        {
            var pySelect = directory ? $"f.path,{(int)EntryKind.Document},'文件夹'" : "f.path,f.kind,f.type";
            var pySql = useFts
                ? $"SELECT {pySelect} FROM {terms} CROSS JOIN {table} f ON f.id={terms}.rowid WHERE {terms} MATCH ?3 AND {pathRange} LIMIT {PinyinQueryCandidates};"
                : $"SELECT {pySelect} FROM {table} f WHERE {pathRange};";
            using var pyStatement = connection.Prepare(pySql);
            pyStatement.Bind(1, lower);
            pyStatement.Bind(2, upper);
            if (useFts)
                pyStatement.Bind(3, "(" + string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)) + ") AND " + PinyinMarkerToken);
            while (pyStatement.Step())
            {
                token.ThrowIfCancellationRequested();
                var path = pyStatement.Text(0)!;
                if (!seenPaths.Add(path))
                    continue;
                var entry = new DesktopEntry(path, Path.GetFileName(path), Path.GetDirectoryName(path) ?? path,
                    pyStatement.Text(2)!, (EntryKind)pyStatement.Integer(1));
                if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                    hits.Add(hit);
            }
        }
        return hits;
    }

    private static void SearchGlobalFolders(WindowsSqlite connection, string query, string[] words,
        Func<string, string> displayLocation, int limit, bool matchAnyTerm, HashSet<string> seenPaths,
        List<SearchHit> results, CancellationToken token)
    {
        using (var tableCheck = connection.Prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name='folder_names';"))
            if (!tableCheck.Step())
                return;

        var shortQuery = words.Length == 1 && words[0].Length == 1;
        var positions = Enumerable.Range(0, words.Length).Select(i => $"instr(f.name,?{i + 2})").ToArray();
        var hasTerms = string.Join(matchAnyTerm ? " OR " : " AND ", positions.Select(p => $"{p}>0"));
        var matchCount = string.Join("+", positions.Select(p => $"({p}>0)"));
        var exact = $"?{words.Length + 2}";

        var sql = shortQuery ? $"""
            WITH cand AS MATERIALIZED (
                SELECT id FROM (SELECT id FROM folder_names WHERE name>=?2 AND name<?3 LIMIT ?4)
                UNION
                SELECT rowid FROM (SELECT rowid FROM folder_terms WHERE folder_terms MATCH ?1 LIMIT ?4)
            )
            SELECT f.path
            FROM cand JOIN folder_names f ON f.id=cand.id
            ORDER BY CASE WHEN f.name=?5 THEN 2 WHEN instr(f.name,?5)=1 THEN 1 ELSE 0 END DESC,f.name,f.path
            LIMIT {limit};
            """ : $"""
            SELECT f.path
            FROM folder_terms JOIN folder_names f ON f.id=folder_terms.rowid
            WHERE folder_terms MATCH ?1 AND ({hasTerms})
            ORDER BY ({matchCount}) DESC,
                CASE WHEN f.name={exact} THEN 3 WHEN instr(f.name,{exact})=1 THEN 2 WHEN instr(f.name,?2)=1 THEN 1 ELSE 0 END DESC,
                f.name COLLATE ORDINAL_NOCASE,f.path COLLATE ORDINAL_NOCASE
            LIMIT {limit};
            """;

        using (var stmt = connection.Prepare(sql))
        {
            stmt.Bind(1, string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)));
            if (shortQuery)
            {
                var first = char.ToUpperInvariant(words[0][0]);
                stmt.Bind(2, first.ToString());
                stmt.Bind(3, (first == char.MaxValue ? first : (char)(first + 1)).ToString());
                stmt.Bind(4, (long)ShortQueryCandidates);
                stmt.Bind(5, query.ToUpperInvariant());
            }
            else
            {
                for (var i = 0; i < words.Length; i++)
                    stmt.Bind(i + 2, words[i].ToUpperInvariant());
                stmt.Bind(words.Length + 2, query.ToUpperInvariant());
            }

            while (stmt.Step())
            {
                token.ThrowIfCancellationRequested();
                var path = stmt.Text(0)!;
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name) || !seenPaths.Add(path))
                    continue;
                var entry = new DesktopEntry(path, name, displayLocation(path), "文件夹", EntryKind.Document);
                if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                    results.Add(hit);
            }
        }

        if (words.Any(word => ChinesePinyin.IsAsciiPinyinCandidate(word)))
        {
            var ftsExpr = "(" + string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)) + ") AND " + PinyinMarkerToken;
            using var pyStmt = connection.Prepare($"""
                SELECT f.path
                FROM folder_terms CROSS JOIN folder_names f ON f.id=folder_terms.rowid
                WHERE folder_terms MATCH ?1
                LIMIT {PinyinQueryCandidates};
                """);
            pyStmt.Bind(1, ftsExpr);
            var pyCount = 0;
            while (pyStmt.Step())
            {
                token.ThrowIfCancellationRequested();
                pyCount++;
                var path = pyStmt.Text(0)!;
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name) || !seenPaths.Add(path))
                    continue;
                var entry = new DesktopEntry(path, name, displayLocation(path), "文件夹", EntryKind.Document);
                if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                    results.Add(hit);
            }

            if (pyCount == 0 && !IsPinyinReady(connection))
            {
                using var fallback = connection.Prepare("SELECT path FROM folder_names WHERE name>='一' AND name<='龥' LIMIT 30000;");
                while (fallback.Step())
                {
                    token.ThrowIfCancellationRequested();
                    var path = fallback.Text(0)!;
                    var name = Path.GetFileName(path);
                    if (string.IsNullOrEmpty(name) || !seenPaths.Add(path))
                        continue;
                    var entry = new DesktopEntry(path, name, displayLocation(path), "文件夹", EntryKind.Document);
                    if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                        results.Add(hit);
                }
            }
        }
    }

    private static bool IsSmallFolderRange(WindowsSqlite connection, string table, string lower, string upper)
    {
        using var count = connection.Prepare(
            $"SELECT count(*) FROM (SELECT 1 FROM {table} WHERE path>=?1 AND path<?2 LIMIT {SmallFolderCandidateLimit + 1});");
        count.Bind(1, lower);
        count.Bind(2, upper);
        return count.Step() && count.Integer(0) <= SmallFolderCandidateLimit;
    }
}
