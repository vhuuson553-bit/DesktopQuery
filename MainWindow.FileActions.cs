using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;

namespace DesktopSearch;

public partial class MainWindow
{
    private bool changingFileItems;
    private bool fileActionInProgress;

    private ListBox? ActiveFileList => IsSearching
        ? collectInto is null ? SearchItems : null
        : page switch
        {
            Page.Home => desktopFolderPath.Count > 0 ? DesktopFolderTiles : DesktopTiles,
            Page.Downloads => DownloadsTiles,
            Page.Recordings => RecordingsList,
            _ => null
        };

    private static bool IsRecordingPath(string path)
    {
        try
        {
            var root = Path.GetFullPath(RecordingsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool CanManagePath(string path) =>
        index.CanManage(path) || DownloadsFolder.CanManage(downloadsPath, path) || IsRecordingPath(path);

    private string? GetManagedLocation(string path) =>
        index.GetLocation(path) ?? DownloadsFolder.GetLocation(downloadsPath, path) ?? (IsRecordingPath(path) ? "录屏" : null);

    private static ListBoxItem? GetClickedListItem(ListBox list, object source) => source is DependencyObject element
        ? ItemsControl.ContainerFromElement(list, element) as ListBoxItem : null;

    private void WindowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ActiveFileList is not { SelectedItems.Count: > 0 } list)
            return;
        if (e.OriginalSource is not DependencyObject source)
        {
            list.UnselectAll();
            return;
        }
        if (GetClickedListItem(list, source) is not null ||
            FindAncestor<ScrollBar>(source) is not null)
            return;
        list.UnselectAll();
    }

    private static object? SelectContextItem(ListBox list, ContextMenuEventArgs e)
    {
        var row = GetClickedListItem(list, e.OriginalSource);
        if (row is null)
            return e.CursorLeft < 0 ? list.SelectedItem : null;

        if (!row.IsSelected)
        {
            list.UnselectAll();
            row.IsSelected = true;
        }
        return row.DataContext;
    }

    private static string? ItemKey(object item) => item switch
    {
        SearchRow { Hit: { } hit } => hit.File.Path,
        DesktopSurfaceItem desktop => desktop.Target,
        _ => null
    };

    private static string? ItemPath(object item) => item is DesktopSurfaceItem desktop ? desktop.Path : ItemKey(item);

    private void SetFileItems(ListBox list, IEnumerable? items)
    {
        var selected = list.SelectedItems.Cast<object>().Select(ItemKey).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        changingFileItems = true;
        try
        {
            list.ItemsSource = items;
            if (selected.Count > 0)
                foreach (var item in list.Items)
                    if (ItemKey(item) is { } key && selected.Contains(key))
                        list.SelectedItems.Add(item);
        }
        finally { changingFileItems = false; }
        RenderFileActions();
    }

    private void ManagedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changingFileItems && ReferenceEquals(sender, e.OriginalSource))
            RenderFileActions();
    }

    private static object[] SelectedFileItems(ListBox? list) =>
        list?.SelectedItems.Cast<object>().Where(item => ItemKey(item) is not null).ToArray() ?? [];

    private string[] ManagedPaths(object[] items)
    {
        var paths = items.Select(ItemPath).OfType<string>().ToArray();
        return paths.Length == items.Length && paths.All(path => GetManagedLocation(path) is not null)
            ? paths : [];
    }

    private static string[] ExistingPaths(object[] items)
    {
        var paths = items.Select(ItemPath).OfType<string>().Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
        return paths.Length == items.Length ? paths : [];
    }

    private void RenderFileActions()
    {
        if (!viewReady)
            return;
        DesktopClassifyButton.IsEnabled = !fileActionInProgress;
    }

    private void AddFileActions(ContextMenu menu, ListBox list)
    {
        var selected = SelectedFileItems(list);
        var copyablePaths = ExistingPaths(selected);
        var paths = ManagedPaths(selected);
        if (copyablePaths.Length == 0 && paths.Length == 0)
            return;
        menu.Items.Add(new Separator());

        var copy = MenuAction(copyablePaths.Length <= 1 ? "复制" : $"复制 {copyablePaths.Length} 项", () => CopySelectedFiles(list, cut: false));
        copy.IsEnabled = !fileActionInProgress && copyablePaths.Length > 0;
        copy.InputGestureText = "Ctrl+C";
        menu.Items.Add(copy);

        if (paths.Length == 0)
            return;

        var cut = MenuAction(paths.Length == 1 ? "剪切" : $"剪切 {paths.Length} 项", () => CopySelectedFiles(list, cut: true));
        cut.IsEnabled = !fileActionInProgress;
        cut.InputGestureText = "Ctrl+X";
        menu.Items.Add(cut);

        var moveMenu = new MenuItem { Header = paths.Length == 1 ? "移动到" : $"移动 {paths.Length} 项到", IsEnabled = !fileActionInProgress };
        var desktopRoot = PersonalDesktopPath();
        if (Directory.Exists(desktopRoot))
            moveMenu.Items.Add(MenuAction("桌面", () => _ = TransferFilesAsync(paths, desktopRoot, move: true)));

        var desktopFolders = (index.DesktopItems ?? [])
            .Where(item => item.IsDirectory && !item.IsShortcut && item.Path is not null && Directory.Exists(item.Path))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        if (desktopFolders.Length > 0)
        {
            moveMenu.Items.Add(new Separator());
            foreach (var folder in desktopFolders)
            {
                var target = folder.Path!;
                moveMenu.Items.Add(MenuAction(folder.Name, () => _ = TransferFilesAsync(paths, target, move: true)));
            }
        }
        moveMenu.Items.Add(new Separator());
        moveMenu.Items.Add(MenuAction("选择其他文件夹…", () => MoveSelectedToCustomFolder(paths)));
        menu.Items.Add(moveMenu);

        menu.Items.Add(new Separator());
        var rename = MenuAction("重命名", () => RenameSelected(list));
        rename.IsEnabled = paths.Length == 1 && !fileActionInProgress;
        rename.InputGestureText = "F2";
        menu.Items.Add(rename);
        var delete = MenuAction(paths.Length == 1 ? "删除…" : $"删除 {paths.Length} 项…", () => _ = DeleteSelectedAsync(list));
        delete.IsEnabled = !fileActionInProgress;
        delete.InputGestureText = "Delete";
        menu.Items.Add(delete);
    }

    private string? CurrentPasteDirectory(ListBox? list)
    {
        if (ReferenceEquals(list, DesktopTiles) || (list is null && page == Page.Home && desktopFolderPath.Count == 0))
            return PersonalDesktopPath();
        if (ReferenceEquals(list, DesktopFolderTiles) || (list is null && page == Page.Home && desktopFolderPath.Count > 0))
            return desktopFolderPath.LastOrDefault()?.Path;
        if (ReferenceEquals(list, DownloadsTiles) || (list is null && page == Page.Downloads))
            return CurrentDownloadsFolder();
        return null;
    }

    private bool TryFillBlankPasteMenu(ContextMenu menu, ListBox list)
    {
        if (fileActionInProgress || CurrentPasteDirectory(list) is not { } targetDir || !Directory.Exists(targetDir))
            return false;
        if (!DesktopFileOperations.TryGetClipboardFiles(out var clipPaths, out var cut))
            return false;
        menu.Items.Clear();
        var paste = MenuAction(cut ? $"粘贴（移动 {clipPaths.Length} 项）" : $"粘贴（{clipPaths.Length} 项）",
            () => _ = PasteClipboardAsync(targetDir));
        paste.InputGestureText = "Ctrl+V";
        menu.Items.Add(paste);
        return true;
    }

    private void AddPasteIntoFolderMenu(ContextMenu menu, string folderPath)
    {
        if (fileActionInProgress || !Directory.Exists(folderPath))
            return;
        if (!DesktopFileOperations.TryGetClipboardFiles(out var clipPaths, out var cut))
            return;
        var paste = MenuAction(cut ? $"粘贴到此文件夹（移动 {clipPaths.Length} 项）" : $"粘贴到此文件夹（{clipPaths.Length} 项）",
            () => _ = PasteClipboardAsync(folderPath));
        menu.Items.Add(paste);
    }

    private void CopySelectedFiles(ListBox? list, bool cut)
    {
        var selected = SelectedFileItems(list);
        var paths = cut ? ManagedPaths(selected) : ExistingPaths(selected);
        if (paths.Length == 0)
            return;
        try
        {
            DesktopFileOperations.SetClipboardFiles(paths, cut);
            Notify(cut ? $"已剪切 {paths.Length} 项，可在桌面或其他文件夹中粘贴。" : $"已复制 {paths.Length} 项，可直接粘贴到微信或文件夹。");
        }
        catch (ExternalException)
        {
            Notify("剪贴板暂时被占用，请重试。");
        }
    }

    private void MoveSelectedToCustomFolder(string[] paths)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择目标文件夹",
            InitialDirectory = PersonalDesktopPath()
        };
        if (dialog.ShowDialog(this) == true && Directory.Exists(dialog.FolderName))
            _ = TransferFilesAsync(paths, dialog.FolderName, move: true);
    }

    private Task PasteClipboardAsync(string destinationFolder)
    {
        if (!DesktopFileOperations.TryGetClipboardFiles(out var sources, out var cut))
            return Task.CompletedTask;
        return TransferFilesAsync(sources, destinationFolder, move: cut, fromClipboard: true);
    }

    private async Task TransferFilesAsync(string[] sources, string destinationFolder, bool move, bool fromClipboard = false)
    {
        if (fileActionInProgress || sources.Length == 0 || !Directory.Exists(destinationFolder))
            return;

        fileActionInProgress = true;
        RenderFileActions();
        var verb = move ? "移动" : "复制";
        Notify($"正在{verb} {sources.Length} 项…");
        try
        {
            var completed = await DesktopFileOperations.TransferAsync(sources, destinationFolder, move,
                new WindowInteropHelper(this).Handle);
            if (completed)
            {
                if (move)
                {
                    var relocated = new List<(string OldPath, string NewPath)>();
                    foreach (var src in sources)
                    {
                        var trimmed = Path.TrimEndingDirectorySeparator(src);
                        var name = Path.GetFileName(trimmed);
                        if (string.IsNullOrEmpty(name))
                            continue;
                        var dst = Path.Combine(destinationFolder, name);
                        if (!File.Exists(trimmed) && !Directory.Exists(trimmed) && (File.Exists(dst) || Directory.Exists(dst)))
                            relocated.Add((trimmed, dst));
                    }
                    if (relocated.Count > 0 && viewReady && ChangeData(() => data.RelocateBatch(relocated, GetManagedLocation)))
                    {
                        RenderSpotlightShortcutSettings();
                        spotlightWindow?.SyncShortcuts();
                    }
                }
                if (move && fromClipboard)
                {
                    try { Clipboard.Clear(); }
                    catch (ExternalException) { }
                }
                Notify($"已{verb}到「{Path.GetFileName(Path.TrimEndingDirectorySeparator(destinationFolder))}」。");
            }
            else
            {
                Notify($"{verb}已取消或项目已在目标文件夹中。");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException)
        {
            Notify(string.IsNullOrWhiteSpace(error.Message) ? $"{verb}失败，请检查文件占用和权限。" : error.Message);
        }
        finally
        {
            fileActionInProgress = false;
            if (viewReady)
            {
                RefreshFileViews();
                RenderFileActions();
            }
        }
    }

    private bool HandleFileActionKey(KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox)
            return false;
        if (!IsSearching && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control &&
            CurrentPasteDirectory(ActiveFileList) is { } pasteDir &&
            DesktopFileOperations.TryGetClipboardFiles(out _, out _))
        {
            _ = PasteClipboardAsync(pasteDir);
            e.Handled = true;
            return true;
        }
        if (ActiveFileList is not { IsKeyboardFocusWithin: true } list)
            return false;
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            list.SelectAll();
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) &&
                 ItemPath(((Keyboard.FocusedElement as ListBoxItem)?.DataContext ?? list.SelectedItem)!) is { } shiftPath)
            CopyPath(shiftPath);
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && list.SelectedItems.Count > 0)
            CopySelectedFiles(list, cut: false);
        else if (e.Key == Key.X && Keyboard.Modifiers == ModifierKeys.Control && list.SelectedItems.Count > 0)
            CopySelectedFiles(list, cut: true);
        else if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None)
            RenameSelected(list);
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            _ = DeleteSelectedAsync(list);
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
                 ((Keyboard.FocusedElement as ListBoxItem)?.DataContext ?? list.SelectedItem) is DesktopSurfaceItem item)
        {
            if (ReferenceEquals(list, DownloadsTiles))
                OpenDownloadsTile(item);
            else
                OpenDesktopTile(item);
        }
        else
            return false;
        e.Handled = true;
        return true;
    }

    private void AddSinglePathFileActions(ContextMenu menu, string path,
        Action<Action>? runModal = null, Func<Func<Task>, Task>? runModalAsync = null, Action? onMutated = null)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return;

        string[] paths = [path];
        menu.Items.Add(new Separator());

        var copy = MenuAction("复制", () => CopyPathsToClipboard(paths, cut: false));
        copy.IsEnabled = !fileActionInProgress;
        menu.Items.Add(copy);

        var manageable = CanManagePath(path);
        var cut = MenuAction("剪切", () => CopyPathsToClipboard(paths, cut: true));
        cut.IsEnabled = !fileActionInProgress && manageable;
        menu.Items.Add(cut);

        if (manageable)
        {
            menu.Items.Add(BuildMoveSubmenu(paths, runModal, onMutated));
            menu.Items.Add(new Separator());
            var rename = MenuAction("重命名", () =>
            {
                if (runModal is not null)
                    runModal(() => RenamePath(path));
                else
                    RenamePath(path);
            });
            rename.IsEnabled = !fileActionInProgress;
            menu.Items.Add(rename);
            var delete = MenuAction("删除…", () =>
            {
                if (runModalAsync is not null)
                    _ = runModalAsync(() => DeletePathsAsync(paths));
                else
                    _ = DeletePathsAsync(paths);
            });
            delete.IsEnabled = !fileActionInProgress;
            menu.Items.Add(delete);
        }
    }

    private MenuItem BuildMoveSubmenu(string[] paths, Action<Action>? runModal = null, Action? onMutated = null)
    {
        var moveMenu = new MenuItem { Header = paths.Length == 1 ? "移动到" : $"移动 {paths.Length} 项到", IsEnabled = !fileActionInProgress };
        var desktopRoot = PersonalDesktopPath();
        if (Directory.Exists(desktopRoot))
            moveMenu.Items.Add(MenuAction("桌面", () => _ = TransferAndNotifyAsync(paths, desktopRoot, onMutated)));

        var desktopFolders = (index.DesktopItems ?? [])
            .Where(item => item.IsDirectory && !item.IsShortcut && item.Path is not null && Directory.Exists(item.Path))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        if (desktopFolders.Length > 0)
        {
            moveMenu.Items.Add(new Separator());
            foreach (var folder in desktopFolders)
            {
                var target = folder.Path!;
                moveMenu.Items.Add(MenuAction(folder.Name, () => _ = TransferAndNotifyAsync(paths, target, onMutated)));
            }
        }
        moveMenu.Items.Add(new Separator());
        moveMenu.Items.Add(MenuAction("选择其他文件夹…", () =>
        {
            if (runModal is not null)
                runModal(() => MoveSelectedToCustomFolder(paths));
            else
                MoveSelectedToCustomFolder(paths);
        }));
        return moveMenu;
    }

    private async Task TransferAndNotifyAsync(string[] paths, string targetDir, Action? onMutated)
    {
        await TransferFilesAsync(paths, targetDir, move: true);
        onMutated?.Invoke();
    }

    private void CopyPathsToClipboard(string[] paths, bool cut)
    {
        if (paths.Length == 0)
            return;
        try
        {
            DesktopFileOperations.SetClipboardFiles(paths, cut);
            Notify(cut ? $"已剪切 {paths.Length} 项，可在桌面或其他文件夹中粘贴。" : $"已复制 {paths.Length} 项，可在桌面或其他文件夹中粘贴。");
        }
        catch (ExternalException)
        {
            Notify("剪贴板暂时被占用，请重试。");
        }
    }

    private void RenameSelected(ListBox? list)
    {
        if (fileActionInProgress || ManagedPaths(SelectedFileItems(list)) is not [var path])
            return;
        RenamePath(path);
    }

    private void RenamePath(string path)
    {
        if (fileActionInProgress)
            return;
        if (!CanManagePath(path))
        {
            Notify("当前无法重命名这个项目。");
            return;
        }
        var directory = Directory.Exists(path);
        var currentName = Path.GetFileName(path);
        var extension = directory ? "" : Path.GetExtension(path);
        if (extension.Length == currentName.Length)
            extension = "";
        var initialName = currentName[..(currentName.Length - extension.Length)];
        var label = directory ? "文件夹名称" : extension.Length == 0 ? "文件名称" : $"文件名称（保留 {extension} 扩展名）";
        var dialog = new FolderNameDialog("重命名", label, initialName, 255 - extension.Length,
            candidate => DesktopFileOperations.ValidateName(path, candidate + extension)) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            if (!CanManagePath(path))
                throw new IOException();
            var destination = DesktopFileOperations.Rename(path, dialog.FolderName + extension, directory);
            if (destination == path)
                return;
            RefreshFileViews();
            if (ChangeData(() => data.Relocate(path, destination, GetManagedLocation)))
                Notify("已重命名为 " + Path.GetFileName(destination));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Notify("重命名失败。请检查同名项目、文件占用和访问权限。");
        }
    }

    private Task DeleteSelectedAsync(ListBox? list) =>
        DeletePathsAsync(ManagedPaths(SelectedFileItems(list)));

    private async Task DeletePathsAsync(string[] paths)
    {
        if (fileActionInProgress || paths.Length == 0)
            return;
        if (paths.Any(path => !CanManagePath(path) || !DesktopFileOperations.CanRecycleVolume(path)))
        {
            Notify("选中的项目中有无法移到回收站的项目。");
            return;
        }

        var preview = paths.Select(path => new DeletePreviewItem(Path.GetFileName(path), GetManagedLocation(path) ?? "桌面",
            Directory.Exists(path) ? "folder" : "file", path)).ToArray();
        var detail = preview.Any(item => item.Glyph == "folder") ? "选中的文件夹及其中内容会一并移入回收站。" : null;
        var dialog = new DeleteConfirmationDialog($"将 {paths.Length} 项移入回收站？",
            "需要时可以从回收站恢复这些项目。", "移入回收站", preview, detail) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        fileActionInProgress = true;
        RenderFileActions();
        var dimmed = DimDeletingContainers(paths);
        var label = paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{paths.Length} 个项目";
        Notify($"正在将 {label} 移入回收站…");

        using var bannerDelay = new CancellationTokenSource();
        var bannerVisible = false;
        double? latestRatio = null;

        void ApplyProgressUi(double? ratio)
        {
            latestRatio = ratio;
            if (!bannerVisible || !viewReady)
                return;
            if (ratio is { } pct)
            {
                FileOperationProgress.IsIndeterminate = false;
                FileOperationProgress.Value = Math.Clamp(pct * 100.0, 0.0, 100.0);
                FileOperationPercentText.Text = $"{pct * 100.0:0}%";
            }
            else
            {
                FileOperationProgress.IsIndeterminate = true;
                FileOperationPercentText.Text = "处理中…";
            }
        }

        // 小文件秒删时不闪烁进度条；超过 160ms 的大文件/大文件夹平滑浮现进度浮条。
        _ = Task.Delay(160, bannerDelay.Token).ContinueWith(_ =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!fileActionInProgress || !viewReady || bannerDelay.IsCancellationRequested)
                    return;
                bannerVisible = true;
                FileOperationTitle.Text = $"正在移入回收站：{label}";
                FileOperationBanner.Visibility = Visibility.Visible;
                ApplyProgressUi(latestRatio);
            });
        }, TaskContinuationOptions.NotOnCanceled);

        try
        {
            var lastUiTick = 0L;
            var completed = await DesktopFileOperations.RecycleAsync(
                paths,
                new WindowInteropHelper(this).Handle,
                CanManagePath,
                (ratio, _) =>
                {
                    var now = Environment.TickCount64;
                    if (ratio is not null and < 1.0 && now - lastUiTick < 40)
                        return;
                    lastUiTick = now;
                    Dispatcher.BeginInvoke(() => ApplyProgressUi(ratio));
                });

            if (completed)
                Notify($"已将 {paths.Length} 项移到回收站。");
            else
                Notify("删除已中止。列表已刷新，请核对剩余项目。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or COMException)
        {
            Notify("删除未全部完成。请检查回收站、文件占用和访问权限。");
        }
        finally
        {
            bannerDelay.Cancel();
            FileOperationBanner.Visibility = Visibility.Collapsed;
            RestoreDimmedContainers(dimmed);
            fileActionInProgress = false;
            if (viewReady)
            {
                RefreshFileViews();
                RenderFileActions();
            }
        }
    }

    private List<ListBoxItem> DimDeletingContainers(string[] paths)
    {
        var dimmed = new List<ListBoxItem>();
        var targetSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        ListBox[] lists = [DownloadsTiles, DesktopTiles, DesktopFolderTiles, RecordingsList, SearchItems];
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (ItemPath(list.Items[i]) is { } p && targetSet.Contains(p) &&
                    list.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
                {
                    container.Opacity = 0.32;
                    container.IsHitTestVisible = false;
                    dimmed.Add(container);
                }
            }
        }
        return dimmed;
    }

    private static void RestoreDimmedContainers(List<ListBoxItem> containers)
    {
        foreach (var container in containers)
        {
            container.Opacity = 1.0;
            container.IsHitTestVisible = true;
        }
    }

    private void RefreshFileViews()
    {
        index.RequestRefresh();
        if (desktopFolderPath.LastOrDefault() is { } folder)
            _ = LoadDesktopFolderAsync(folder);
        if (page == Page.Downloads)
            _ = LoadDownloadsAsync();
        if (page == Page.Recordings)
            RenderRecordings();
    }
}
