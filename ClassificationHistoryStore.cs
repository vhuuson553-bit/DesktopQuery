using System.IO;
using System.Text.Json;

namespace DesktopSearch;

internal sealed record ClassificationHistoryItem(
    string FileName,
    string SourcePath,
    string TargetPath,
    bool Restored = false);

internal sealed record ClassificationHistoryBatch(
    Guid Id,
    DateTimeOffset TimestampUtc,
    ClassificationHistoryItem[] Items,
    string[]? CreatedFolders = null);

internal sealed class ClassificationHistoryStore
{
    private const int MaxBatches = 50;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;

    public ClassificationHistoryStore(string path)
    {
        this.path = path;
    }

    public List<ClassificationHistoryBatch> Load(int retentionDays = 3)
    {
        try
        {
            if (!File.Exists(path))
                return [];
            using var stream = File.OpenRead(path);
            var list = JsonSerializer.Deserialize<List<ClassificationHistoryBatch>>(stream, JsonOptions);
            var valid = list?.Where(b => b is not null && b.Items is { Length: > 0 }).ToList() ?? [];
            var cutoff = DateTimeOffset.UtcNow.AddDays(-NormalizeRetentionDays(retentionDays));
            var kept = valid.Where(b => b.TimestampUtc >= cutoff).ToList();
            if (kept.Count != valid.Count)
                Save(kept);
            return kept;
        }
        catch (Exception)
        {
            return [];
        }
    }

    public static int NormalizeRetentionDays(int days) => days is 3 or 7 or 30 ? days : 3;

    public void PruneExpired(int retentionDays) => _ = Load(retentionDays);

    public void Save(IReadOnlyList<ClassificationHistoryBatch> batches)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var trimmed = batches.Take(MaxBatches).ToList();
            using var stream = File.Create(path);
            JsonSerializer.Serialize(stream, trimmed, JsonOptions);
        }
        catch (Exception) { }
    }

    public void Append(IReadOnlyList<(string Source, string Target)> moved, IReadOnlyList<string>? createdFolders = null, int retentionDays = 3)
    {
        if (moved.Count == 0)
            return;
        var list = Load(retentionDays);
        var items = moved.Select(m => new ClassificationHistoryItem(
            Path.GetFileName(m.Source),
            m.Source,
            m.Target,
            false)).ToArray();
        var created = createdFolders is { Count: > 0 } ? createdFolders.ToArray() : null;
        list.Insert(0, new ClassificationHistoryBatch(Guid.NewGuid(), DateTimeOffset.UtcNow, items, created));
        Save(list);
    }

    public void MarkRestored(Guid batchId, ISet<string> sourcePaths, int retentionDays = 3)
    {
        var list = Load(retentionDays);
        var idx = list.FindIndex(b => b.Id == batchId);
        if (idx < 0)
            return;
        var batch = list[idx];
        var updated = batch.Items.Select(item =>
            sourcePaths.Contains(item.SourcePath) ? item with { Restored = true } : item).ToArray();
        list[idx] = batch with { Items = updated };
        Save(list);
    }
}
