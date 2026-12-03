using System.IO;
using System.Windows;
using System.Windows.Input;

namespace DesktopSearch;

internal partial class ClassificationHistoryDialog : Window
{
    private readonly ClassificationHistoryStore store;
    private readonly string desktopPath;
    private readonly int retentionDays;
    private readonly Action<IReadOnlyList<(string From, string To)>> onRestored;

    public ClassificationHistoryDialog(ClassificationHistoryStore store, string desktopPath, int retentionDays,
        Action<IReadOnlyList<(string From, string To)>> onRestored)
    {
        this.store = store;
        this.desktopPath = desktopPath;
        this.retentionDays = ClassificationHistoryStore.NormalizeRetentionDays(retentionDays);
        this.onRestored = onRestored;
        InitializeComponent();
        LoadBatches();
    }

    private void LoadBatches()
    {
        var batches = store.Load(retentionDays);
        var views = batches.Select(b => new BatchView(b, desktopPath)).ToArray();
        BatchList.ItemsSource = views;
        EmptyState.Visibility = views.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryScroll.Visibility = views.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (string.IsNullOrEmpty(StatusText.Text))
            StatusText.Text = views.Length == 0
                ? $"暂无记录（自动保留最近 {retentionDays} 天）"
                : $"共 {views.Length} 次归类记录 · 自动保留最近 {retentionDays} 天";
    }

    private void HeaderDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void RestoreBatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BatchView batch })
            return;

        var pending = batch.Items.Where(i => i.CanRestore).ToArray();
        if (pending.Length == 0)
            return;

        var restoredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restoredPairs = new List<(string From, string To)>();
        var skipped = 0;
        foreach (var item in pending)
        {
            if (TryRestoreFile(item.SourcePath, item.TargetPath, out _))
            {
                restoredPaths.Add(item.SourcePath);
                restoredPairs.Add((item.TargetPath, item.SourcePath));
            }
            else
                skipped++;
        }

        if (restoredPaths.Count > 0)
        {
            var removedDirs = CleanupEmptyCreatedFolders(batch.CreatedFolders);
            store.MarkRestored(batch.Id, restoredPaths, retentionDays);
            onRestored(restoredPairs);
            var dirNote = removedDirs > 0 ? $"，并清理了 {removedDirs} 个新建的空文件夹" : "";
            StatusText.Text = skipped == 0
                ? $"已还原 {restoredPaths.Count} 个文件到桌面{dirNote}。"
                : $"已还原 {restoredPaths.Count} 个文件{dirNote}，{skipped} 个文件因缺失或桌面已有同名文件未还原。";
        }
        else
        {
            StatusText.Text = $"有 {skipped} 个文件因缺失或桌面已有同名文件未还原。";
        }
        LoadBatches();
    }

    private void RestoreItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ItemView item } || !item.CanRestore)
            return;

        if (TryRestoreFile(item.SourcePath, item.TargetPath, out var error))
        {
            var removedDirs = CleanupEmptyCreatedFolders(item.BatchCreatedFolders);
            store.MarkRestored(item.BatchId, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.SourcePath }, retentionDays);
            onRestored([(item.TargetPath, item.SourcePath)]);
            var dirNote = removedDirs > 0 ? "，并清理了新建的空文件夹" : "";
            StatusText.Text = $"已将「{item.FileName}」还原到桌面{dirNote}。";
            LoadBatches();
        }
        else
        {
            StatusText.Text = error;
        }
    }

    private static int CleanupEmptyCreatedFolders(string[]? createdFolders)
    {
        if (createdFolders is not { Length: > 0 })
            return 0;

        var removed = 0;
        foreach (var dir in createdFolders.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                    removed++;
                }
            }
            catch (Exception) { }
        }
        return removed;
    }

    private static bool TryRestoreFile(string sourcePath, string targetPath, out string error)
    {
        error = string.Empty;
        try
        {
            if (!File.Exists(targetPath))
            {
                error = "目标文件已不存在或已被移动，无法还原。";
                return false;
            }
            if (File.Exists(sourcePath) || Directory.Exists(sourcePath))
            {
                error = "桌面原位置已存在同名文件，请先处理后再还原。";
                return false;
            }
            var sourceDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(sourceDir))
                Directory.CreateDirectory(sourceDir);
            File.Move(targetPath, sourcePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"还原失败：{ex.Message}";
            return false;
        }
    }

    private sealed class BatchView
    {
        public BatchView(ClassificationHistoryBatch batch, string desktopPath)
        {
            Id = batch.Id;
            CreatedFolders = batch.CreatedFolders;
            var local = batch.TimestampUtc.ToLocalTime();
            TimeText = local.Date == DateTime.Today
                ? $"今天 {local:HH:mm:ss}"
                : local.ToString("yyyy-MM-dd HH:mm");
            Items = batch.Items.Select(i => new ItemView(batch.Id, i, desktopPath, batch.CreatedFolders)).ToArray();
            var restorableCount = Items.Count(i => i.CanRestore);
            SummaryText = $"{Items.Length} 个文件";
            CanRestoreBatch = restorableCount > 0;
            BatchButtonText = restorableCount > 0 ? $"全部还原 ({restorableCount})" : "已全部还原";
        }

        public Guid Id { get; }
        public string[]? CreatedFolders { get; }
        public string TimeText { get; }
        public string SummaryText { get; }
        public ItemView[] Items { get; }
        public bool CanRestoreBatch { get; }
        public string BatchButtonText { get; }
    }

    private sealed class ItemView
    {
        public ItemView(Guid batchId, ClassificationHistoryItem item, string desktopPath, string[]? batchCreatedFolders)
        {
            BatchId = batchId;
            BatchCreatedFolders = batchCreatedFolders;
            FileName = item.FileName;
            SourcePath = item.SourcePath;
            TargetPath = item.TargetPath;

            var targetDir = Path.GetDirectoryName(item.TargetPath) ?? "";
            var underDesktop = !string.IsNullOrEmpty(desktopPath) &&
                targetDir.StartsWith(desktopPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            var displayTarget = underDesktop ? Path.GetRelativePath(desktopPath, targetDir) : targetDir;
            MoveDetail = $"原位置: 桌面  →  目标: {displayTarget}";

            var existsAtTarget = File.Exists(item.TargetPath);
            CanRestore = !item.Restored && existsAtTarget;
            ActionText = item.Restored ? "已还原" : existsAtTarget ? "还原" : "文件已不在";
        }

        public Guid BatchId { get; }
        public string[]? BatchCreatedFolders { get; }
        public string FileName { get; }
        public string SourcePath { get; }
        public string TargetPath { get; }
        public string MoveDetail { get; }
        public bool CanRestore { get; }
        public string ActionText { get; }
    }
}
