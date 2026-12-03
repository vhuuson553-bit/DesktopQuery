using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class MainWindow
{
    private readonly FileNameIndex? downloadsIndex;
    private readonly string? downloadsPath;
    private readonly List<BrowseLocation> downloadsFolderPath = [];
    private int downloadsRevision;

    private void DownloadsClick(object sender, RoutedEventArgs e) => Navigate(Page.Downloads);

    private void DownloadsSearchToggleClick(object sender, RoutedEventArgs e) =>
        SetDownloadsSearch(DownloadsSearchToggle.IsChecked == true);

    private void SetDownloadsSearch(bool enabled)
    {
        if (!searchSession.DownloadsAvailable || searchSession.UseDownloads == enabled)
            return;
        searchSession.UseDownloads = enabled;
        try { data.Commit(data.Current with { SearchDownloads = enabled }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify("暂时无法保存搜索范围设置。");
        }
        search?.Cancel();
        SetSearchProgress(false);
        hits = [];
        limitedResults = false;
        searching = Query.Length > 0;
        RenderSearchScope();
        quickPanel?.RestartSearch();
        spotlightWindow?.RestartSearch();
        if (IsSearching)
            RenderSearch();
        if (searching && IsVisible)
            _ = PerformSearchAsync(false);
    }

    private void DownloadsIndexChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (!viewReady)
            return;
        RenderSearchScope();
        if (page == Page.Downloads && !IsSearching)
            _ = LoadDownloadsAsync();
        if (IsSearching && !searchSession.UseFullDisk && searchSession.UseDownloads && search is null && Query.Length > 0)
            _ = PerformSearchAsync(false);
        quickPanel?.RefreshResults();
    });

    private void DownloadsIndexRenamed(string oldPath, string newPath) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (viewReady)
            ChangeData(() => data.Relocate(oldPath, newPath, GetManagedLocation));
    });

    private string DownloadsViewMode => data.Current.DownloadsViewMode == "List" ? "List" : "Icons";
    private string DownloadsSortBy => data.Current.DownloadsSortBy is "Name" or "Type" or "Size" or "Date"
        ? data.Current.DownloadsSortBy : "Date";
    private bool DownloadsSortDescending => data.Current.DownloadsSortDescending ?? true;

    private void ApplyDownloadsViewMode()
    {
        var isList = DownloadsViewMode == "List";
        DownloadsTiles.ItemsPanel = (ItemsPanelTemplate)FindResource(isList ? "TileStackPanel" : "TileWrapPanel");
        DownloadsTiles.ItemTemplate = (DataTemplate)FindResource(isList ? "DesktopListTemplate" : "DesktopTileTemplate");
        DownloadsTiles.ItemContainerStyle = (Style)FindResource(isList ? "DesktopListItem" : "DesktopTileItem");
    }

    private void SetDownloadsViewMode(string mode)
    {
        if (DownloadsViewMode == mode)
            return;
        if (UpdateState(current => current with { DownloadsViewMode = mode }, refreshFileViews: false))
            ApplyDownloadsViewMode();
    }

    private void SetDownloadsSort(string sortBy, bool? descending = null)
    {
        var nextDesc = descending ?? (sortBy == DownloadsSortBy ? DownloadsSortDescending : sortBy is "Date" or "Size");
        if (DownloadsSortBy == sortBy && DownloadsSortDescending == nextDesc)
            return;
        if (UpdateState(current => current with { DownloadsSortBy = sortBy, DownloadsSortDescending = nextDesc }, refreshFileViews: false))
        {
            if (DownloadsTiles.ItemsSource is DesktopSurfaceItem[] current)
                SetFileItems(DownloadsTiles, DownloadsFolder.Sort(current, sortBy, nextDesc));
            else
                _ = LoadDownloadsAsync();
        }
    }

    private void DownloadsPaneContextOpening(object sender, ContextMenuEventArgs e)
    {
        // 当右键发生在 DownloadsTiles 内部时，事件会冒泡到父级 ScrollViewer；
        // 不能设置 e.Handled = true，否则 WPF 会直接取消 DownloadsTiles 自身右键菜单的弹出。
        if (!ReferenceEquals(e.Source, DownloadsPane))
            return;
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
        {
            e.Handled = true;
            return;
        }
        FillDownloadsBlankMenu(DownloadsPane.ContextMenu);
    }

    private void FillDownloadsBlankMenu(ContextMenu menu)
    {
        menu.Items.Clear();

        var viewMenu = new MenuItem { Header = "查看方式" };
        viewMenu.Items.Add(CheckableMenuAction("图标", DownloadsViewMode == "Icons", () => SetDownloadsViewMode("Icons")));
        viewMenu.Items.Add(CheckableMenuAction("列表", DownloadsViewMode == "List", () => SetDownloadsViewMode("List")));
        menu.Items.Add(viewMenu);

        var sortMenu = new MenuItem { Header = "排序方式" };
        sortMenu.Items.Add(CheckableMenuAction("修改时间", DownloadsSortBy == "Date", () => SetDownloadsSort("Date")));
        sortMenu.Items.Add(CheckableMenuAction("名称", DownloadsSortBy == "Name", () => SetDownloadsSort("Name")));
        sortMenu.Items.Add(CheckableMenuAction("类型", DownloadsSortBy == "Type", () => SetDownloadsSort("Type")));
        sortMenu.Items.Add(CheckableMenuAction("大小", DownloadsSortBy == "Size", () => SetDownloadsSort("Size")));
        sortMenu.Items.Add(new Separator());
        sortMenu.Items.Add(CheckableMenuAction("升序", !DownloadsSortDescending, () => SetDownloadsSort(DownloadsSortBy, descending: false)));
        sortMenu.Items.Add(CheckableMenuAction("降序", DownloadsSortDescending, () => SetDownloadsSort(DownloadsSortBy, descending: true)));
        menu.Items.Add(sortMenu);

        if (!fileActionInProgress && CurrentDownloadsFolder() is { } targetDir && Directory.Exists(targetDir) &&
            DesktopFileOperations.TryGetClipboardFiles(out var clipPaths, out var cut))
        {
            menu.Items.Add(new Separator());
            var paste = MenuAction(cut ? $"粘贴（移动 {clipPaths.Length} 项）" : $"粘贴（{clipPaths.Length} 项）",
                () => _ = PasteClipboardAsync(targetDir));
            paste.InputGestureText = "Ctrl+V";
            menu.Items.Add(paste);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MenuAction("刷新", () => _ = LoadDownloadsAsync()));
    }

    private MenuItem CheckableMenuAction(string header, bool isChecked, Action action)
    {
        var mark = new TextBlock
        {
            Text = isChecked ? "✓" : "",
            Width = 14,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isChecked)
            mark.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var item = new MenuItem { Header = header, Icon = mark };
        item.Click += (_, _) => action();
        return item;
    }

    private void RenderDownloads()
    {
        downloadsFolderPath.Clear();
        ApplyDownloadsViewMode();
        _ = LoadDownloadsAsync();
    }

    private void RefreshDownloadsClick(object sender, RoutedEventArgs e) => _ = LoadDownloadsAsync();

    private void BackDownloadsFolderClick(object sender, RoutedEventArgs e) => BackDownloadsFolder();

    private void BackDownloadsFolder()
    {
        if (downloadsFolderPath.Count == 0)
            return;
        downloadsFolderPath.RemoveAt(downloadsFolderPath.Count - 1);
        _ = LoadDownloadsAsync();
    }

    private void OpenDownloadsInExplorerClick(object sender, RoutedEventArgs e)
    {
        var target = CurrentDownloadsFolder();
        if (target is null || !Directory.Exists(target))
        {
            Notify("未找到 Downloads 文件夹。");
            return;
        }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Notify("无法打开 Downloads 文件夹。");
        }
    }

    private string? CurrentDownloadsFolder() => downloadsFolderPath.LastOrDefault()?.Path ?? downloadsPath;

    private async Task LoadDownloadsAsync()
    {
        var revision = ++downloadsRevision;
        var currentPath = CurrentDownloadsFolder();
        var inSubfolder = downloadsFolderPath.Count > 0;
        DownloadsBack.Visibility = Visible(inSubfolder);
        DownloadsCrumb.Visibility = Visible(inSubfolder);
        DownloadsCrumb.Text = inSubfolder ? " › " + string.Join(" › ", downloadsFolderPath.Select(folder => folder.Name)) : "";
        DownloadsCrumb.ToolTip = currentPath;

        if (currentPath is null || !Directory.Exists(currentPath))
        {
            SetFileItems(DownloadsTiles, null);
            DownloadsCount.Text = "";
            DownloadsEmpty.Visibility = Visibility.Visible;
            DownloadsEmptyTitle.Text = "未找到 Downloads 文件夹";
            DownloadsEmptyDetail.Text = "请确认系统下载目录是否存在。";
            return;
        }

        DownloadsCount.Text = "正在读取…";
        DownloadsEmpty.Visibility = Visibility.Collapsed;
        try
        {
            var sortBy = DownloadsSortBy;
            var descending = DownloadsSortDescending;
            var items = await Task.Run(() => DownloadsFolder.ReadFolder(currentPath, sortBy, descending));
            if (!viewReady || revision != downloadsRevision)
                return;
            SetFileItems(DownloadsTiles, items);
            DownloadsCount.Text = items.Length == 0 ? "空文件夹" : $"{items.Length} 项";
            DownloadsEmpty.Visibility = Visible(items.Length == 0);
            if (items.Length == 0)
            {
                DownloadsEmptyTitle.Text = inSubfolder ? "此文件夹为空" : "Downloads 里暂无文件";
                DownloadsEmptyDetail.Text = "下载的新文件会自动显示在这里，可右键或按 Delete 删除。";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
        {
            if (!viewReady || revision != downloadsRevision)
                return;
            SetFileItems(DownloadsTiles, null);
            DownloadsCount.Text = "无法读取";
            DownloadsEmpty.Visibility = Visibility.Visible;
            DownloadsEmptyTitle.Text = "无法读取 Downloads 文件夹";
            DownloadsEmptyDetail.Text = "请检查文件夹权限或重试。";
        }
    }

    private void DownloadsTileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is ListBox list &&
            GetClickedListItem(list, e.OriginalSource) is { DataContext: DesktopSurfaceItem item })
        {
            OpenDownloadsTile(item);
            e.Handled = true;
        }
    }

    private void DownloadsTileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBox list)
        {
            e.Handled = true;
            return;
        }
        var menu = list.ContextMenu;
        if (SelectContextItem(list, e) is not DesktopSurfaceItem item)
        {
            FillDownloadsBlankMenu(menu);
            return;
        }
        var file = GetDownloadsFile(item);
        if (file is not null)
        {
            var favorite = data.Current.Favorites.FirstOrDefault(entry => UserDataStore.SamePath(entry.File.Path, file.Path));
            FillFileMenu(menu, file, favorite, () => RevealInExplorer(file.Path));
            AddFileActions(menu, list);
            return;
        }
        menu.Items.Clear();
        menu.Items.Add(MenuAction("打开", () => OpenDownloadsTile(item)));
        if (item.Path is { } path)
        {
            if (item.IsDirectory)
                AddPasteIntoFolderMenu(menu, path);
            menu.Items.Add(MenuAction("在资源管理器中显示", () => RevealInExplorer(path)));
            menu.Items.Add(MenuAction("复制路径", () => CopyPath(path)));
        }
        AddFileActions(menu, list);
    }

    private DesktopEntry? GetDownloadsFile(DesktopSurfaceItem item)
    {
        if (item.IsDirectory || item.Path is not { } path || !File.Exists(path))
            return null;
        var kind = item.IsShortcut ? EntryKind.Software : DesktopFileTypes.Identify(path)?.Kind ?? EntryKind.Document;
        var location = DownloadsFolder.GetLocation(downloadsPath, path) ?? "Downloads";
        return new DesktopEntry(path, Path.GetFileName(path), location, item.Type, kind);
    }

    private void OpenDownloadsTile(DesktopSurfaceItem item)
    {
        if (!DownloadsTiles.Items.Contains(item))
        {
            Notify("项目已移走，或当前无法访问。");
            return;
        }
        _ = ReportOpenAsync(OpenDownloadsItemAsync(item));
    }

    private async Task<string?> OpenDownloadsItemAsync(DesktopSurfaceItem item)
    {
        var revision = ++openRevision;
        try
        {
            var folder = item.Path is { } link && DesktopSurface.IsShellLink(link)
                ? await Task.Run(() => DesktopSurface.ResolveFolder(item))
                : DesktopSurface.ResolveFolder(item);
            if (!viewReady)
                return null;
            if (folder is not null && folder.Path is not null)
            {
                if (revision == openRevision)
                {
                    downloadsFolderPath.Add(folder);
                    _ = LoadDownloadsAsync();
                }
                return null;
            }
            if (GetDownloadsFile(item) is { } file)
                return await LaunchFileAsync(file);
            return "无法打开这个项目。";
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or COMException)
        {
            return "无法打开这个项目。";
        }
    }

    private void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Notify("无法打开所在位置。");
        }
    }
}
