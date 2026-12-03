using System.IO;
using System.Text.Json;

namespace DesktopSearch;

internal sealed record DailyUsageRecord(
    string Date,
    int ActiveMinutes,
    int PeakApps,
    int[]? HourlyMinutes = null,
    int[]? HourlyPeakApps = null);

internal sealed class UsageTracker
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;
    private readonly object gate = new();
    private Dictionary<string, DailyUsageRecord> records;

    public UsageTracker(string path)
    {
        this.path = path;
        records = Load();
    }

    public Dictionary<string, DailyUsageRecord> Snapshot()
    {
        lock (gate)
            return new Dictionary<string, DailyUsageRecord>(records, StringComparer.Ordinal);
    }

    public DailyUsageRecord RecordSample(int runningAppCount, DateTime? earliestStartTodayLocal, int incrementMinutes)
    {
        var nowLocal = DateTime.Now;
        var today = DateOnly.FromDateTime(nowLocal).ToString("yyyy-MM-dd");
        var currentHour = Math.Clamp(nowLocal.Hour, 0, 23);
        DailyUsageRecord updated;
        Dictionary<string, DailyUsageRecord> copy;

        lock (gate)
        {
            records.TryGetValue(today, out var existing);
            var hourlyMins = Normalize24(existing?.HourlyMinutes);
            var hourlyPeaks = Normalize24(existing?.HourlyPeakApps);

            if (incrementMinutes > 0)
                hourlyMins[currentHour] = Math.Min(60, hourlyMins[currentHour] + incrementMinutes);
            if (runningAppCount > hourlyPeaks[currentHour])
                hourlyPeaks[currentHour] = runningAppCount;

            // Backfill today's elapsed hours from the earliest running app started today.
            if (earliestStartTodayLocal is { } start)
            {
                var todayStart = nowLocal.Date;
                var effectiveStart = start < todayStart ? todayStart : start;
                if (effectiveStart <= nowLocal)
                {
                    for (var h = effectiveStart.Hour; h <= currentHour; h++)
                    {
                        var slotStart = todayStart.AddHours(h);
                        var slotEnd = slotStart.AddHours(1);
                        var from = effectiveStart > slotStart ? effectiveStart : slotStart;
                        var to = nowLocal < slotEnd ? nowLocal : slotEnd;
                        var mins = (int)Math.Clamp(Math.Round((to - from).TotalMinutes), 0, 60);
                        if (mins > hourlyMins[h])
                            hourlyMins[h] = mins;
                        if (mins > 0 && runningAppCount > hourlyPeaks[h])
                            hourlyPeaks[h] = runningAppCount;
                    }
                }
            }

            var totalFromHours = hourlyMins.Sum();
            var nextMinutes = Math.Clamp(Math.Max(existing?.ActiveMinutes ?? 0, totalFromHours), 0, 24 * 60);
            var nextPeak = Math.Max(existing?.PeakApps ?? 0, runningAppCount);

            if (existing is not null &&
                existing.ActiveMinutes == nextMinutes &&
                existing.PeakApps == nextPeak &&
                existing.HourlyMinutes is { Length: 24 } oldM && oldM.SequenceEqual(hourlyMins) &&
                existing.HourlyPeakApps is { Length: 24 } oldP && oldP.SequenceEqual(hourlyPeaks))
                return existing;

            updated = new DailyUsageRecord(today, nextMinutes, nextPeak, hourlyMins, hourlyPeaks);
            records[today] = updated;

            if (records.Count > 400)
            {
                var cutoff = DateOnly.FromDateTime(nowLocal).AddDays(-400).ToString("yyyy-MM-dd");
                foreach (var key in records.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToArray())
                    records.Remove(key);
            }
            copy = new Dictionary<string, DailyUsageRecord>(records, StringComparer.Ordinal);
        }

        Save(copy);
        return updated;
    }

    private static int[] Normalize24(int[]? source)
    {
        var result = new int[24];
        if (source is not null)
            Array.Copy(source, result, Math.Min(source.Length, 24));
        return result;
    }

    private Dictionary<string, DailyUsageRecord> Load()
    {
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, DailyUsageRecord>(StringComparer.Ordinal);
            using var stream = File.OpenRead(path);
            var list = JsonSerializer.Deserialize<DailyUsageRecord[]>(stream, JsonOptions);
            if (list is null)
                return new Dictionary<string, DailyUsageRecord>(StringComparer.Ordinal);
            var map = new Dictionary<string, DailyUsageRecord>(StringComparer.Ordinal);
            foreach (var item in list)
                if (item is not null && !string.IsNullOrWhiteSpace(item.Date))
                    map[item.Date] = item;
            return map;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, DailyUsageRecord>(StringComparer.Ordinal);
        }
    }

    private void Save(Dictionary<string, DailyUsageRecord> snapshot)
    {
        try
        {
            var parent = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(parent);
            var temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, snapshot.Values.OrderBy(item => item.Date, StringComparer.Ordinal).ToArray(), JsonOptions);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
