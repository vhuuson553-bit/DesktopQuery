using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DesktopSearch;

public partial class MainWindow
{
    private readonly ScreenRecorder screenRecorder = new();
    private RecordingIndicatorWindow? recordingIndicator;
    private RecordingBoundsOverlay? recordingBoundsOverlay;
    private bool recordingSelectorOpen;
    private bool recordingFinalizing;
    private DateTime recordingStartedAtUtc;

    internal bool IsScreenRecording => screenRecorder.IsRecording;

    internal static string RecordingsDirectory
    {
        get
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            var root = string.IsNullOrWhiteSpace(videos)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch")
                : videos;
            return Path.Combine(root, "DesktopQuery");
        }
    }

    private void RecordingsClick(object sender, RoutedEventArgs e) => Navigate(Page.Recordings);

    internal void ToggleRecordingFromAnywhere()
    {
        if (recordingSelectorOpen || recordingFinalizing)
            return;

        if (screenRecorder.IsRecording)
        {
            _ = StopRecordingAsync();
            return;
        }
        spotlightWindow?.Dismiss();
        quickPanel?.Dismiss();
        BeginSelectRecordingRegion();
    }

    private void BeginSelectRecordingRegion()
    {
        recordingSelectorOpen = true;
        try
        {
            var selector = new RecordRegionSelectorWindow();
            if (selector.ShowDialog() != true || selector.SelectedRegion is not { } region)
                return;

            var dir = RecordingsDirectory;
            Directory.CreateDirectory(dir);
            var fileName = $"DesktopQuery_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
            var outputPath = Path.Combine(dir, fileName);

            recordingStartedAtUtc = DateTime.UtcNow;
            screenRecorder.Start(region, outputPath, selector.AudioOptions);
            if (!selector.IsFullScreenSelection && selector.SelectedDipBounds.Width > 0)
            {
                recordingBoundsOverlay = new RecordingBoundsOverlay(selector.SelectedDipBounds);
                recordingBoundsOverlay.Show();
            }
            recordingIndicator = new RecordingIndicatorWindow(
                onStop: () => _ = StopRecordingAsync(),
                onTogglePause: () => screenRecorder.TogglePause(),
                onToggleRipple: enabled => { screenRecorder.ShowClickRipple = enabled; return enabled; });
            recordingIndicator.Show();
            SyncRecordingStateUi();
        }
        catch (Exception error)
        {
            Notify($"无法启动录屏：{error.Message}");
            SyncRecordingStateUi();
        }
        finally
        {
            recordingSelectorOpen = false;
        }
    }

    private async Task StopRecordingAsync()
    {
        if (recordingFinalizing || !screenRecorder.IsRecording)
            return;

        recordingFinalizing = true;
        try
        {
            await FinishRecordingAsync();
        }
        finally
        {
            recordingFinalizing = false;
        }
    }

    private async Task FinishRecordingAsync()
    {
        if (recordingBoundsOverlay is { } bounds)
        {
            recordingBoundsOverlay = null;
            bounds.Close();
        }
        if (recordingIndicator is { } indicator)
        {
            recordingIndicator = null;
            indicator.Close();
        }

        var elapsed = recordingStartedAtUtc == default
            ? TimeSpan.Zero
            : DateTime.UtcNow - recordingStartedAtUtc;
        if (elapsed < TimeSpan.Zero)
            elapsed = TimeSpan.Zero;

        Notify("正在封装录屏视频…");
        var result = await screenRecorder.StopAsync();
        if (!viewReady)
            return;

        SyncRecordingStateUi();
        if (result.FilePath is { } savedPath && File.Exists(savedPath))
        {
            var fileSize = new FileInfo(savedPath).Length;
            var dialog = new RecordingSaveDialog(savedPath, elapsed, fileSize, result.AudioWarning);
            if (IsVisible && WindowState != WindowState.Minimized)
                dialog.Owner = this;

            if (dialog.ShowDialog() == true && dialog.ShouldSave)
            {
                var finalMp4Path = TryRenameRecording(savedPath, dialog.FinalFileNameWithoutExtension);
                if (dialog.ExportFormat == RecordingExportFormat.Mp4)
                {
                    Notify($"录屏已保存：{Path.GetFileName(finalMp4Path)}");
                }
                else
                {
                    var gifPath = Path.ChangeExtension(finalMp4Path, ".gif");
                    var keepMp4 = dialog.ExportFormat == RecordingExportFormat.Both;
                    Notify("正在生成高清 GIF 动图…");
                    var (ok, err) = await GifExporter.ExportMp4ToGifAsync(finalMp4Path, gifPath);
                    if (!viewReady)
                        return;
                    if (ok)
                    {
                        if (!keepMp4)
                        {
                            try { File.Delete(finalMp4Path); }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                        }
                        var msg = keepMp4
                            ? $"已同时保存 MP4 与 GIF：{Path.GetFileName(gifPath)}"
                            : $"GIF 动图已保存：{Path.GetFileName(gifPath)}";
                        ScreenshotToastWindow.ShowToast("高清 GIF 导出完成", Path.GetFileName(gifPath));
                        Notify(msg);
                    }
                    else
                    {
                        Notify($"{err ?? "导出 GIF 失败"}（已为您保留 MP4 视频：{Path.GetFileName(finalMp4Path)}）");
                    }
                }
            }
            else
            {
                try { File.Delete(savedPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Notify("已放弃保存本次录屏。");
            }

            if (page == Page.Recordings)
                RenderRecordings();
        }
        else
        {
            Notify(!string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? $"录屏未能保存：{result.ErrorMessage}"
                : "录屏已结束，但未生成视频文件。");
        }
    }

    private static string TryRenameRecording(string currentPath, string desiredBaseName)
    {
        if (string.IsNullOrWhiteSpace(desiredBaseName))
            return currentPath;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(desiredBaseName.Where(c => Array.IndexOf(invalid, c) < 0).ToArray()).Trim();
        if (cleaned.Length == 0)
            return currentPath;

        var dir = Path.GetDirectoryName(currentPath);
        if (string.IsNullOrEmpty(dir))
            return currentPath;

        var currentBase = Path.GetFileNameWithoutExtension(currentPath);
        if (string.Equals(currentBase, cleaned, StringComparison.OrdinalIgnoreCase))
            return currentPath;

        var targetPath = Path.Combine(dir, cleaned + ".mp4");
        var suffix = 2;
        while (File.Exists(targetPath))
        {
            targetPath = Path.Combine(dir, $"{cleaned}_{suffix}.mp4");
            suffix++;
        }

        try
        {
            File.Move(currentPath, targetPath);
            return targetPath;
        }
        catch (IOException)
        {
            return currentPath;
        }
        catch (UnauthorizedAccessException)
        {
            return currentPath;
        }
    }

    private void SyncRecordingStateUi()
    {
        var recording = screenRecorder.IsRecording;
        RecordingsToggleButton.Content = recording ? "停止录屏" : "开始录屏";
        RecordingsToggleButton.Tag = recording ? "Recording" : null;
        spotlightWindow?.SyncRecordingState(recording);
        quickPanel?.SyncRecordingState(recording);
        floatingBall?.SyncRecordingState(recording);
    }

    private void RecordingsToggleClick(object sender, RoutedEventArgs e) => ToggleRecordingFromAnywhere();

    private void RefreshRecordingsClick(object sender, RoutedEventArgs e) => RenderRecordings();

    private void OpenRecordingsFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = RecordingsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Notify("无法打开录屏文件夹。");
        }
    }

    private void RenderRecordings()
    {
        SyncRecordingStateUi();
        var dir = RecordingsDirectory;
        if (!Directory.Exists(dir))
        {
            RecordingsList.ItemsSource = null;
            RecordingsCount.Text = "0 个视频";
            RecordingsEmpty.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var items = new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                            f.Extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new DesktopSurfaceItem(f.Name, f.FullName, f.FullName, false, false, f.LastWriteTimeUtc, f.Length))
                .ToArray();
            SetFileItems(RecordingsList, items);
            RecordingsCount.Text = $"{items.Length} 个录屏/动图";
            RecordingsEmpty.Visibility = Visible(items.Length == 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RecordingsList.ItemsSource = null;
            RecordingsCount.Text = "无法读取";
            RecordingsEmpty.Visibility = Visibility.Visible;
        }
    }

    private void RecordingDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is ListBox list &&
            GetClickedListItem(list, e.OriginalSource) is { DataContext: DesktopSurfaceItem { Path: { } path } })
        {
            PlayRecording(path);
            e.Handled = true;
        }
    }

    private void RecordingContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBox list || SelectContextItem(list, e) is not DesktopSurfaceItem { Path: { } path } item)
        {
            e.Handled = true;
            return;
        }

        var menu = list.ContextMenu;
        menu.Items.Clear();
        var selectedCount = SelectedFileItems(list).Length;
        if (selectedCount <= 1)
        {
            menu.Items.Add(MenuAction(path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? "查看 GIF 动图" : "播放视频", () => PlayRecording(path)));
            if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                menu.Items.Add(MenuAction("导出为高清 GIF 动图", () => _ = ConvertExistingMp4ToGifAsync(path)));
            menu.Items.Add(MenuAction("在资源管理器中显示", () => RevealInExplorer(path)));
            menu.Items.Add(MenuAction("复制路径", () => CopyPath(path)));
        }
        AddFileActions(menu, list);
        if (menu.Items.Count > 0 && menu.Items[0] is Separator)
            menu.Items.RemoveAt(0);
    }

    private async Task ConvertExistingMp4ToGifAsync(string mp4Path)
    {
        if (!File.Exists(mp4Path))
        {
            Notify("视频文件不存在或已移动。");
            return;
        }
        var gifPath = Path.ChangeExtension(mp4Path, ".gif");
        var suffix = 2;
        var baseName = Path.GetFileNameWithoutExtension(mp4Path);
        var dir = Path.GetDirectoryName(mp4Path) ?? RecordingsDirectory;
        while (File.Exists(gifPath))
        {
            gifPath = Path.Combine(dir, $"{baseName}_{suffix}.gif");
            suffix++;
        }
        Notify("正在导出高清 GIF 动图…");
        var (ok, err) = await GifExporter.ExportMp4ToGifAsync(mp4Path, gifPath);
        if (!viewReady)
            return;
        if (ok)
        {
            ScreenshotToastWindow.ShowToast("高清 GIF 导出完成", Path.GetFileName(gifPath));
            Notify($"已导出 GIF 动图：{Path.GetFileName(gifPath)}");
            if (page == Page.Recordings)
                RenderRecordings();
        }
        else
        {
            Notify(err ?? "导出 GIF 失败。");
        }
    }

    private void PlayRecording(string path)
    {
        if (!File.Exists(path))
        {
            Notify("视频文件不存在或已移动。");
            RenderRecordings();
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Notify("无法打开该视频文件。");
        }
    }

    private async Task DeleteRecordingAsync(string path)
    {
        if (!File.Exists(path))
        {
            RenderRecordings();
            return;
        }
        var preview = new DeletePreviewItem[] { new(Path.GetFileName(path), "录屏", "file", path) };
        var dialog = new DeleteConfirmationDialog("将 1 个录屏移入回收站？",
            "需要时可以从回收站恢复该视频。", "移入回收站", preview) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            await DesktopFileOperations.RecycleAsync([path], new System.Windows.Interop.WindowInteropHelper(this).Handle, _ => true);
            RenderRecordings();
            Notify("已将录屏移入回收站。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Notify("无法删除该视频，请检查是否正在播放。");
        }
    }
}
