using System.Globalization;
using System.IO;
using System.Text;

namespace DesktopSearch;

internal sealed partial class DiskIndexStore : IDisposable
{
    internal const string PinyinIndexState = "pinyin_index_v1";
    private const ulong PinyinMarkerKey = 2UL << 32;
    private const string PinyinMarkerToken = "k200000000";
    // 单字查询两路候选各自的封顶：前缀走 name 索引按字母序取前 2 万，剩余用 FTS 补 2 万。
    private const int ShortQueryCandidates = 20_000;
    private const int PinyinQueryCandidates = 8_000;
    private readonly WindowsSqlite db;
    private readonly WindowsSqlite.Statement findFile, insertFile, updateFile, touchFile, deleteTerms, addTerms, enqueue, dequeue;
    private readonly WindowsSqlite.Statement children, touchFolder, findOneFile, removeOneFile;
    private long count;

    public DiskIndexStore(string path, bool compact = false)
    {
        db = new WindowsSqlite(path);
        try
        {
            var cacheKb = compact ? -1024 : -4096;
            var mmapBytes = compact ? 4_194_304 : 16_777_216;
            db.Execute($"""
                PRAGMA auto_vacuum=INCREMENTAL;
                PRAGMA journal_mode=WAL;
                PRAGMA journal_size_limit=16777216;
                PRAGMA wal_autocheckpoint=1000;
                PRAGMA synchronous=NORMAL;
                PRAGMA cache_size={cacheKb};
                PRAGMA mmap_size={mmapBytes};
                PRAGMA temp_store=MEMORY;
                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    name TEXT NOT NULL, kind INTEGER NOT NULL, type TEXT NOT NULL,
                    seen INTEGER NOT NULL, parent TEXT COLLATE NOCASE
                );
                CREATE TABLE IF NOT EXISTS dirs (id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE);
                CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE VIRTUAL TABLE IF NOT EXISTS terms USING fts5(keys, content='', detail=none, columnsize=0);
                """);
            // 旧库没有 parent 列：加列后不一次性全表回填，扫描到的行顺手补上，
            // 补上之前这些行继续走“按路径查一次”的旧路径。
            using (var columns = db.Prepare("PRAGMA table_info(files);"))
            {
                var hasParent = false;
                while (columns.Step())
                    if (columns.Text(1) == "parent")
                        hasParent = true;
                if (!hasParent)
                    db.Execute("ALTER TABLE files ADD COLUMN parent TEXT COLLATE NOCASE;");
            }
            // files_parent 供按目录做增量 diff，files_name 供单字查询的前缀范围扫描。
            // 首次升级时各建一次，百万级行是分钟级操作，之后每次启动只是查 schema。
            db.Execute("CREATE INDEX IF NOT EXISTS files_parent ON files(parent); CREATE INDEX IF NOT EXISTS files_name ON files(name);");
            using (var total = db.Prepare("SELECT count(*) FROM files;"))
                count = total.Step() ? total.Integer(0) : 0;
            if (count == 0 && State(PinyinIndexState) is null)
                SetState(PinyinIndexState, "ready");
            // 紧凑库（桌面 / Downloads）若因历史频繁写入膨胀超过 32 MB，在预编译语句前一次性合并收缩。
            if (compact && File.Exists(path) && new FileInfo(path).Length > 32L * 1024 * 1024)
            {
                try
                {
                    db.Execute("""
                        INSERT INTO terms(terms) VALUES('optimize');
                        PRAGMA wal_checkpoint(TRUNCATE);
                        PRAGMA incremental_vacuum(4000);
                        PRAGMA wal_checkpoint(TRUNCATE);
                        """);
                }
                catch (IOException) { }
            }
            CreateFolderCatalog();
            findFile = db.Prepare("SELECT id,path,name,kind,type,seen,parent FROM files WHERE path=?1;");
            insertFile = db.Prepare("INSERT INTO files(path,name,kind,type,seen,parent) VALUES(?1,?2,?3,?4,?5,?6) RETURNING id;");
            updateFile = db.Prepare("UPDATE files SET path=?1,name=?2,kind=?3,type=?4,seen=?5,parent=?6 WHERE id=?7;");
            touchFile = db.Prepare("UPDATE files SET seen=?1,parent=?2 WHERE id=?3;");
            deleteTerms = db.Prepare("INSERT INTO terms(terms,rowid,keys) VALUES('delete',?1,?2);");
            addTerms = db.Prepare("INSERT INTO terms(rowid,keys) VALUES(?1,?2);");
            enqueue = db.Prepare("INSERT OR IGNORE INTO dirs(path) VALUES(?1);");
            dequeue = db.Prepare("DELETE FROM dirs WHERE path=?1;");
            children = db.Prepare("SELECT path FROM files WHERE parent=?1;");
            touchFolder = db.Prepare("UPDATE files SET seen=?1 WHERE parent=?2 AND seen<>?1;");
            findOneFile = db.Prepare("SELECT id,name FROM files WHERE path=?1;");
            removeOneFile = db.Prepare("DELETE FROM files WHERE id=?1;");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // 只读连接统一从这里开：缓存、mmap 参数一次配好，Search / LookupKinds 共用。
    internal static WindowsSqlite OpenReader(string location)
    {
        var connection = new WindowsSqlite(location, readOnly: true);
        try
        {
            connection.Execute("PRAGMA cache_size=-2048; PRAGMA mmap_size=8388608; PRAGMA temp_store=MEMORY;");
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        return connection;
    }

    public void ShrinkMemory()
    {
        try
        {
            db.Execute("PRAGMA wal_checkpoint(PASSIVE); PRAGMA incremental_vacuum(1000); PRAGMA shrink_memory;");
        }
        catch (IOException) { }
    }

    private void CheckpointAndReclaim()
    {
        try
        {
            db.Execute("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA incremental_vacuum(4000); PRAGMA wal_checkpoint(TRUNCATE);");
        }
        catch (IOException) { }
    }

    public void OptimizeStorage()
    {
        try
        {
            Transaction(() =>
            {
                db.Execute("INSERT INTO terms(terms) VALUES('optimize');");
                if (folderCatalog)
                    db.Execute("INSERT INTO folder_terms(folder_terms) VALUES('optimize');");
            });
            db.Execute("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA incremental_vacuum; PRAGMA wal_checkpoint(TRUNCATE); PRAGMA shrink_memory;");
        }
        catch (IOException) { }
    }

    public string? State(string key)
    {
        using var statement = db.Prepare("SELECT value FROM state WHERE key=?1;");
        statement.Bind(1, key);
        return statement.Step() ? statement.Text(0) : null;
    }

    public void SetState(string key, string value)
    {
        using var statement = db.Prepare("INSERT OR REPLACE INTO state(key,value) VALUES(?1,?2);");
        statement.Bind(1, key);
        statement.Bind(2, value);
        statement.Run();
    }

    public void Transaction(Action action)
    {
        db.Execute("BEGIN IMMEDIATE;");
        try
        {
            action();
            db.Execute("COMMIT;");
        }
        catch
        {
            try { db.Execute("ROLLBACK;"); }
            catch (IOException) { }
            throw;
        }
    }

    public void StartSweep(string signature, string[] roots, long generation) => Transaction(() =>
    {
        db.Execute("DELETE FROM dirs;");
        SetState("roots", signature);
        SetState("generation", generation.ToString(CultureInfo.InvariantCulture));
        SetState("sweeping", "1");
        if (folderCatalog && State(FolderCatalogState) is null)
            SetState(FolderCatalogState, "building");
        foreach (var root in roots)
            Enqueue(root);
    });

    // watcher 缓冲区溢出时只重扫出问题的那一个根（通常是一块盘），不动其他卷。
    // 根之外的行先统一标记为本轮已确认，结束时 seen 剪枝就不会误删它们。
    public void StartSweepScoped(string signature, string root, long generation) => Transaction(() =>
    {
        db.Execute("DELETE FROM dirs;");
        SetState("roots", signature);
        SetState("generation", generation.ToString(CultureInfo.InvariantCulture));
        SetState("sweeping", "1");
        var lower = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var upper = lower[..^1] + ']';
        using var keep = db.Prepare("UPDATE files SET seen=?1 WHERE path<?2 OR path>=?3;");
        keep.Bind(1, generation);
        keep.Bind(2, lower);
        keep.Bind(3, upper);
        keep.Run();
        if (folderCatalog)
        {
            using var keepFolders = db.Prepare("UPDATE folder_names SET seen=?1 WHERE path<?2 OR path>=?3;");
            keepFolders.Bind(1, generation);
            keepFolders.Bind(2, lower);
            keepFolders.Bind(3, upper);
            keepFolders.Run();
        }
        Enqueue(root);
    });

    public void FinishSweep(long generation)
    {
        Transaction(() =>
        {
            var staleFiles = new List<(long Id, string Name)>();
            using (var scan = db.Prepare("SELECT id,name FROM files WHERE seen<>?1;"))
            {
                scan.Bind(1, generation);
                while (scan.Step())
                    staleFiles.Add((scan.Integer(0), scan.Text(1) ?? ""));
            }
            foreach (var (id, name) in staleFiles)
                DeleteTerms(id, name);

            using var files = db.Prepare("DELETE FROM files WHERE seen<>?1;");
            files.Bind(1, generation);
            files.Run();
            Interlocked.Add(ref count, -db.Changes());
            if (folderCatalog)
            {
                var staleFolders = new List<(long Id, string Name)>();
                using (var scan = db.Prepare("SELECT id,name FROM folder_names WHERE seen<>?1;"))
                {
                    scan.Bind(1, generation);
                    while (scan.Step())
                        staleFolders.Add((scan.Integer(0), scan.Text(1) ?? ""));
                }
                foreach (var (id, name) in staleFolders)
                    DeleteFolderTerms(id, name);

                using var folders = db.Prepare("DELETE FROM folder_names WHERE seen<>?1;");
                folders.Bind(1, generation);
                folders.Run();
                db.Execute("INSERT INTO folder_terms(folder_terms) VALUES('optimize');");
                SetState(FolderCatalogState, "ready");
            }
            db.Execute("INSERT INTO terms(terms) VALUES('optimize');");
            SetState(PinyinIndexState, "ready");
            SetState("sweeping", "0");
            SetState("lastSweep", DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
        });
        CheckpointAndReclaim();
    }

    // 针对已建好的存量库，仅挑出含中文字符的文件名与文件夹名原地补写拼音 FTS 词项，无需重扫百万磁盘文件。
    public void UpgradePinyinTerms(CancellationToken token)
    {
        Transaction(() =>
        {
            db.Execute("INSERT INTO terms(terms) VALUES('optimize');");
            if (folderCatalog)
                db.Execute("INSERT INTO folder_terms(folder_terms) VALUES('optimize');");
            SetState(PinyinIndexState, "ready");
        });
        CheckpointAndReclaim();
    }

    public void Enqueue(string path)
    {
        enqueue.Bind(1, path);
        enqueue.Run();
    }

    public void Dequeue(string path)
    {
        dequeue.Bind(1, path);
        dequeue.Run();
    }

    // 目录下已登记的文件路径集合，用于和磁盘枚举结果做 diff。
    public HashSet<string> Children(string parent)
    {
        children.Bind(1, parent);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (children.Step())
            known.Add(children.Text(0)!);
        children.Reset();
        return known;
    }

    // 一条语句把整目录的 seen 推到本轮，替代逐文件 SELECT + UPDATE。
    public void TouchFolder(string parent, long generation)
    {
        touchFolder.Bind(1, generation);
        touchFolder.Bind(2, parent);
        touchFolder.Run();
    }

    public void RemoveFile(string path)
    {
        findOneFile.Bind(1, path);
        var found = findOneFile.Step();
        var id = found ? findOneFile.Integer(0) : 0;
        var name = found ? findOneFile.Text(1) ?? "" : "";
        findOneFile.Reset();
        if (!found)
            return;
        DeleteTerms(id, name);
        removeOneFile.Bind(1, id);
        removeOneFile.Run();
        Interlocked.Add(ref count, -db.Changes());
    }

    public List<string> Directories()
    {
        // 每批目录数决定事务提交频率：批太小则每页目录都刷一次 WAL。
        using var statement = db.Prepare("SELECT path FROM dirs ORDER BY id LIMIT 64;");
        var result = new List<string>();
        while (statement.Step())
            result.Add(statement.Text(0)!);
        return result;
    }

    public void RemoveTree(string path)
    {
        const string predicate = "path=?1 OR (path>=?2 AND path<?3)";
        var lower = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var upper = lower[..^1] + ']';

        var victims = new List<(long Id, string Name)>();
        using (var scan = db.Prepare("SELECT id,name FROM files WHERE " + predicate + ";"))
        {
            scan.Bind(1, path);
            scan.Bind(2, lower);
            scan.Bind(3, upper);
            while (scan.Step())
                victims.Add((scan.Integer(0), scan.Text(1) ?? ""));
        }
        foreach (var (id, name) in victims)
            DeleteTerms(id, name);

        using var removeFiles = db.Prepare("DELETE FROM files WHERE " + predicate + ";");
        using var removeDirs = db.Prepare("DELETE FROM dirs WHERE " + predicate + ";");
        foreach (var statement in new[] { removeFiles, removeDirs })
        {
            statement.Bind(1, path);
            statement.Bind(2, lower);
            statement.Bind(3, upper);
            statement.Run();
            if (ReferenceEquals(statement, removeFiles))
                Interlocked.Add(ref count, -db.Changes());
        }
        if (folderCatalog)
            RemoveFolderTree(path);
    }

    public void Observe(string path, string name, string type, EntryKind kind, long generation, string? parent)
    {
        findFile.Bind(1, path);
        var exists = findFile.Step();
        var id = exists ? findFile.Integer(0) : 0;
        var oldName = exists ? findFile.Text(2) ?? "" : "";
        var unchanged = exists && findFile.Text(1) == path && findFile.Integer(3) == (int)kind && findFile.Text(4) == type;
        var seen = exists ? findFile.Integer(5) : 0;
        var knownParent = exists ? findFile.Text(6) : null;
        findFile.Reset();
        if (unchanged)
        {
            // 旧库回填 parent 也走这里：parent 还没写过的行顺手补上。
            if (seen != generation || !string.Equals(knownParent, parent, StringComparison.OrdinalIgnoreCase))
            {
                touchFile.Bind(1, generation);
                touchFile.Bind(2, parent);
                touchFile.Bind(3, id);
                touchFile.Run();
            }
            return;
        }

        var foldedName = name.ToUpperInvariant();
        var statement = exists ? updateFile : insertFile;
        statement.Bind(1, path);
        statement.Bind(2, foldedName);
        statement.Bind(3, (int)kind);
        statement.Bind(4, type);
        statement.Bind(5, generation);
        statement.Bind(6, parent);
        if (exists)
        {
            statement.Bind(7, id);
            statement.Run();
            DeleteTerms(id, oldName);
        }
        else
        {
            statement.Step();
            id = statement.Integer(0);
            statement.Step();
            statement.Reset();
            Interlocked.Increment(ref count);
        }
        AddTerms(id, foldedName);
    }

    private void DeleteTerms(long id, string foldedName)
    {
        if (string.IsNullOrEmpty(foldedName))
            return;
        deleteTerms.Bind(1, id);
        deleteTerms.Bind(2, NameKeys(foldedName));
        deleteTerms.Run();
    }

    private void AddTerms(long id, string foldedName)
    {
        addTerms.Bind(1, id);
        addTerms.Bind(2, NameKeys(foldedName));
        addTerms.Run();
    }

    private static string NameKeys(string foldedName)
    {
        var keys = new HashSet<ulong>();
        for (var i = 0; i < foldedName.Length; i++)
        {
            keys.Add(foldedName[i]);
            if (i > 0)
                keys.Add(Pair(foldedName[i - 1], foldedName[i]));
        }
        if (ChinesePinyin.ContainsChinese(foldedName))
        {
            keys.Add(PinyinMarkerKey);
            ChinesePinyin.AddIndexKeys(foldedName, keys, Pair);
        }
        var text = new StringBuilder();
        foreach (var key in keys)
            text.Append(Encode(key)).Append(' ');
        return text.ToString();
    }

    private static ulong Pair(uint first, uint second) => (1UL << 32) | ((ulong)first << 16) | second;
    private static string Encode(ulong key) => "k" + key.ToString("x", CultureInfo.InvariantCulture);

    private static string MatchKeys(string term)
    {
        var folded = term.ToUpperInvariant();
        if (folded.Length == 1)
            return Encode(folded[0]);
        var keys = new HashSet<ulong>();
        for (var i = 1; i < folded.Length; i++)
            keys.Add(Pair(folded[i - 1], folded[i]));
        return "(" + string.Join(" AND ", keys.Select(Encode)) + ")";
    }

    // 计数在内存里维护（建库时算一次），避免每 2.2 秒对 2.8GB 的表做一次 count(*) 全扫。
    public long Count() => Volatile.Read(ref count);

    public static Dictionary<string, EntryKind> LookupKinds(string location, IReadOnlyCollection<string> paths)
    {
        var kinds = new Dictionary<string, EntryKind>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return kinds;
        using var connection = OpenReader(location);
        using var statement = connection.Prepare("SELECT kind FROM files WHERE path=?1;");
        foreach (var path in paths)
        {
            statement.Bind(1, path);
            if (statement.Step())
                kinds[path] = (EntryKind)statement.Integer(0);
            statement.Reset();
        }
        return kinds;
    }

    public static Dictionary<string, string[]> ReadArchiveExamples(string location, string desktop,
        IReadOnlyList<string> folders)
    {
        var examples = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (folders.Count == 0)
            return examples;
        using var connection = OpenReader(location);
        using var statement = connection.Prepare("SELECT name FROM files WHERE parent=?1 AND kind=?2 ORDER BY id DESC LIMIT 16;");
        foreach (var folder in folders)
        {
            statement.Bind(1, Path.Combine(desktop, folder));
            statement.Bind(2, (int)EntryKind.Document);
            var sample = new List<string>();
            while (statement.Step())
                if (statement.Text(0) is { } name)
                    sample.Add(name);
            statement.Reset();
            if (sample.Count > 0)
                examples[folder] = sample.ToArray();
        }
        return examples;
    }

    public static SearchHit[] Search(string location, string query, Func<string, string> displayLocation, int limit,
        CancellationToken token, int extraSoftwareCandidates = 0, bool matchAnyTerm = false)
    {
        var words = DesktopSearchQuery.GetTerms(query);
        if (words.Length == 0)
            return [];
        using var connection = OpenReader(location);
        using var cancellation = token.Register(connection.Interrupt);
        token.ThrowIfCancellationRequested();
        var predicates = Enumerable.Range(0, words.Length)
            .Select(index => $"instr(f.name,?{index + 2})>0");
        var weights = Enumerable.Range(0, words.Length)
            .Select(index => $"(instr(f.name,?{index + 2})>0)");
        var exact = $"?{words.Length + 2}";
        var cutoff = extraSoftwareCandidates == 0 ? $"{limit}" :
            $"CASE WHEN f.kind={(int)EntryKind.Software} THEN {limit + extraSoftwareCandidates} ELSE {limit} END";
        // 单个汉字/字母：FTS 会命中几十万行，窗口排序把整个核吃掉。
        // 前缀命中走 files_name 索引，其余候选封顶 ShortQueryCandidates；总量仍受 limit 约束。
        var shortQuery = words.Length == 1 && words[0].Length == 1;
        // 常规查询在 SQL 封顶时沿用 Rank 的名称、路径比较，避免同分结果在截断时错位。
        if (!shortQuery)
            connection.RegisterOrdinalIgnoreCaseCollation();
        var sql = shortQuery ? $"""
            WITH cand AS MATERIALIZED (
                SELECT id FROM (SELECT id FROM files WHERE name>=?2 AND name<?3 LIMIT ?4)
                UNION
                SELECT rowid FROM (SELECT rowid FROM terms WHERE terms MATCH ?1 LIMIT ?4)
            ), best AS MATERIALIZED (
                SELECT cand.id, row_number() OVER (PARTITION BY f.kind ORDER BY
                    CASE WHEN f.name=?5 OR
                        (substr(f.name,1,length(?5)+1)=?5||'.' AND instr(substr(f.name,length(?5)+2),'.')=0)
                        THEN 2 WHEN instr(f.name,?5)=1 THEN 1 ELSE 0 END DESC,f.name,f.path) AS position
                FROM cand JOIN files f ON f.id=cand.id
            )
            SELECT f.path,f.kind,f.type
            FROM best JOIN files f ON f.id=best.id
            WHERE best.position<={cutoff};
            """ : matchAnyTerm ? $"""
            WITH ranked AS MATERIALIZED (
                SELECT f.id, {string.Join("+", weights)} AS matches
                FROM terms JOIN files f ON f.id=terms.rowid
                WHERE terms MATCH ?1
            ), best AS MATERIALIZED (
                SELECT ranked.id, row_number() OVER (PARTITION BY f.kind ORDER BY ranked.matches DESC,
                    CASE WHEN f.name={exact} OR
                        (substr(f.name,1,length({exact})+1)={exact}||'.' AND instr(substr(f.name,length({exact})+2),'.')=0)
                        THEN 3 WHEN instr(f.name,{exact})=1 THEN 2 WHEN instr(f.name,?2)=1 THEN 1 ELSE 0 END DESC,
                        f.name COLLATE ORDINAL_NOCASE,f.path COLLATE ORDINAL_NOCASE) AS position
                FROM ranked JOIN files f ON f.id=ranked.id
                WHERE ranked.matches>0
            )
            SELECT f.path,f.kind,f.type
            FROM best JOIN files f ON f.id=best.id
            WHERE best.position<={cutoff};
            """ : $"""
            WITH matched AS MATERIALIZED (
                SELECT f.id
                FROM terms JOIN files f ON f.id=terms.rowid
                WHERE terms MATCH ?1 AND {string.Join(" AND ", predicates)}
            ), best AS MATERIALIZED (
                SELECT matched.id, row_number() OVER (PARTITION BY f.kind ORDER BY
                    CASE WHEN f.name={exact} OR
                        (substr(f.name,1,length({exact})+1)={exact}||'.' AND instr(substr(f.name,length({exact})+2),'.')=0)
                        THEN 3 WHEN instr(f.name,{exact})=1 THEN 2 WHEN instr(f.name,?2)=1 THEN 1 ELSE 0 END DESC,
                        f.name COLLATE ORDINAL_NOCASE,f.path COLLATE ORDINAL_NOCASE) AS position
                FROM matched JOIN files f ON f.id=matched.id
            )
            SELECT f.path,f.kind,f.type
            FROM best JOIN files f ON f.id=best.id
            WHERE best.position<={cutoff};
            """;
        try
        {
            using var statement = connection.Prepare(sql);
            statement.Bind(1, string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)));
            if (shortQuery)
            {
                var first = char.ToUpperInvariant(words[0][0]);
                statement.Bind(2, first.ToString());
                statement.Bind(3, (first == char.MaxValue ? first : (char)(first + 1)).ToString());
                statement.Bind(4, (long)ShortQueryCandidates);
                statement.Bind(5, query.ToUpperInvariant());
            }
            else
            {
                for (var i = 0; i < words.Length; i++)
                    statement.Bind(i + 2, words[i].ToUpperInvariant());
                statement.Bind(words.Length + 2, query.ToUpperInvariant());
            }
            var results = new List<SearchHit>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (statement.Step())
            {
                token.ThrowIfCancellationRequested();
                var path = statement.Text(0)!;
                seenPaths.Add(path);
                var entry = new DesktopEntry(path, Path.GetFileName(path), displayLocation(path), statement.Text(2)!,
                    (EntryKind)statement.Integer(1));
                if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                    results.Add(hit);
            }

            // 含拼音候选词（如 wx、xmbg、wx 2026）时，通过 k200000000 中文标记精准召回中文文件候选，零英文库干扰。
            if (words.Any(word => ChinesePinyin.IsAsciiPinyinCandidate(word)))
            {
                ReadPinyinFileMatches(connection, query, words, displayLocation, matchAnyTerm, seenPaths, results, token);
            }

            // 合并文件夹目录索引（桌面、Downloads 与全盘统一搜出文件夹）。
            SearchGlobalFolders(connection, query, words, displayLocation, Math.Min(limit, 400), matchAnyTerm, seenPaths, results, token);

            return DesktopSearchQuery.Rank(results).ToArray();
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static void ReadPinyinFileMatches(WindowsSqlite connection, string query, string[] words,
        Func<string, string> displayLocation, bool matchAnyTerm, HashSet<string> seenPaths, List<SearchHit> results,
        CancellationToken token)
    {
        var ftsExpr = "(" + string.Join(matchAnyTerm ? " OR " : " AND ", words.Select(MatchKeys)) + ") AND " + PinyinMarkerToken;
        var literalWords = matchAnyTerm ? [] : words.Where(w => !ChinesePinyin.IsAsciiPinyinCandidate(w)).ToArray();
        var literalFilter = literalWords.Length == 0
            ? ""
            : " AND " + string.Join(" AND ", Enumerable.Range(0, literalWords.Length).Select(i => $"instr(f.name,?{i + 2})>0"));
        using var pyStmt = connection.Prepare($"""
            SELECT f.path,f.kind,f.type
            FROM terms CROSS JOIN files f ON f.id=terms.rowid
            WHERE terms MATCH ?1{literalFilter}
            LIMIT {PinyinQueryCandidates};
            """);
        pyStmt.Bind(1, ftsExpr);
        for (var i = 0; i < literalWords.Length; i++)
            pyStmt.Bind(i + 2, literalWords[i].ToUpperInvariant());

        var pyCount = 0;
        while (pyStmt.Step())
        {
            token.ThrowIfCancellationRequested();
            pyCount++;
            var path = pyStmt.Text(0)!;
            if (!seenPaths.Add(path))
                continue;
            var entry = new DesktopEntry(path, Path.GetFileName(path), displayLocation(path), pyStmt.Text(2)!,
                (EntryKind)pyStmt.Integer(1));
            if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                results.Add(hit);
        }

        // 若后台数秒的存量库拼音词补齐尚未跑完，利用已有的 files_name 索引对中文开头文件做首日兜底召回。
        if (pyCount == 0 && !IsPinyinReady(connection))
        {
            using var fallback = connection.Prepare("SELECT path,kind,type FROM files WHERE name>='一' AND name<='龥' LIMIT 50000;");
            while (fallback.Step())
            {
                token.ThrowIfCancellationRequested();
                var path = fallback.Text(0)!;
                if (!seenPaths.Add(path))
                    continue;
                var entry = new DesktopEntry(path, Path.GetFileName(path), displayLocation(path), fallback.Text(2)!,
                    (EntryKind)fallback.Integer(1));
                if (DesktopSearchQuery.Match(entry, query, words, matchAnyTerm) is { } hit)
                    results.Add(hit);
            }
        }
    }

    private static bool IsPinyinReady(WindowsSqlite connection)
    {
        using var check = connection.Prepare("SELECT value FROM state WHERE key=?1;");
        check.Bind(1, PinyinIndexState);
        return check.Step() && check.Text(0) == "ready";
    }

    public void Dispose()
    {
        findFile?.Dispose(); insertFile?.Dispose(); updateFile?.Dispose(); touchFile?.Dispose();
        deleteTerms?.Dispose(); addTerms?.Dispose(); enqueue?.Dispose(); dequeue?.Dispose();
        children?.Dispose(); touchFolder?.Dispose(); findOneFile?.Dispose(); removeOneFile?.Dispose();
        insertFolderName?.Dispose(); touchFolderName?.Dispose(); insertFolderKeys?.Dispose(); deleteFolderKeys?.Dispose();
        db.Dispose();
    }
}
