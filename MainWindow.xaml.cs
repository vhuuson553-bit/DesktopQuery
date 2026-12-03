using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class MainWindow : Window
{
    private enum Page { Home, Running, Favorites, Recent, Downloads, Recordings, Settings }

    private readonly DesktopIndex index;
    private readonly UserDataStore data;
    private readonly FileNameIndex? diskIndex;
    private readonly SearchSession searchSession;
    private readonly DispatcherTimer feedbackTimer;
    private Page page;
    private Guid? selectedFolder;
    private Guid? collectInto;
    private EntryKind? recentFilter;
    private SearchFilter filter;
    private CancellationTokenSource? search;
    private SearchHit[] hits = [];
    private bool searching;
    private bool limitedResults;
    private bool viewReady;
    private bool suppressQuery;
    private FrameworkElement? activePane;
    private Button? activeNavButton;
    private Button? activeTopNavButton;
    private double lastNavY = double.NaN;
    private int navDirection = 1;
    private bool sidebarCollapsed;
    private bool topNavPositioned;
    private int sidebarAnimVersion;
    private int navRevision;
    private readonly HashSet<Page> renderedPages = [];
    private Guid? lastRenderedFavoritesFolder;
    private readonly List<(Guid Id, string Name, Button Button)> folderNavItems = [];
    private readonly List<(Guid Id, string Name, Button Button)> topFolderNavItems = [];
    private string? feedback;
    private readonly List<BrowseLocation> desktopFolderPath = [];
    private int openRevision;
    private int folderRevision;
    private FloatingSearchBall? floatingBall;
    private QuickSearchPanel? quickPanel;
    private readonly List<PinnedScreenshotWindow> pinnedScreenshots = [];
    private readonly List<OcrResultWindow> openOcrWindows = [];
    private readonly ScreenshotHistoryStore screenshotHistory = new();
    private ScreenshotHistoryWindow? screenshotHistoryWindow;
    private bool screenshotOpen;
    private readonly HashSet<string> openingFiles = new(StringComparer.OrdinalIgnoreCase);

    internal MainWindow(DesktopIndex index, UserDataStore data) : this(index, data, null, null, null)
    {
    }

    internal MainWindow(DesktopIndex index, UserDataStore data, FileNameIndex? diskIndex,
        FileNameIndex? downloadsIndex = null, string? downloadsPath = null)
    {
        this.index = index;
        this.data = data;
        this.diskIndex = diskIndex;
        this.downloadsIndex = downloadsIndex;
        this.downloadsPath = downloadsPath;
        searchSession = new SearchSession(index, diskIndex, downloadsIndex, downloadsPath, () => data.Current)
        {
            UseFullDisk = diskIndex is not null && data.Current.FullDiskSearch,
            UseDownloads = downloadsIndex is not null && data.Current.SearchDownloads,
            MatchAnyTerm = data.Current.SearchMatchAnyTerm
        };
        InitializeComponent();
        SidebarHost.SizeChanged += (_, _) => UpdateNavIndicator(animate: false);
        TopNavGrid.SizeChanged += (_, _) => UpdateTopNavIndicator(animate: false);
        var ver = typeof(MainWindow).Assembly.GetName().Version;
        AppVersionText.Text = ver is null ? "" : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
        InitializeAppearanceSettings();
        sidebarCollapsed = data.Current.SidebarCollapsed;
        ApplySidebarState(sidebarCollapsed, animate: false);
        feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        feedbackTimer.Tick += (_, _) =>
        {
            feedbackTimer.Stop();
            feedback = null;
            RenderStatus();
        };
        viewReady = true;
        InitializeBackgroundMemoryTrim();
        InitializeRunningPage();
        if (diskIndex is not null)
            diskIndex.Changed += DiskIndexChanged;
        if (downloadsIndex is not null)
        {
            downloadsIndex.Changed += DownloadsIndexChanged;
            downloadsIndex.Renamed += DownloadsIndexRenamed;
        }
        index.Changed += IndexChanged;
        index.DesktopItemsChanged += DesktopItemsChanged;
        index.Renamed += IndexRenamed;
        Closing += (_, args) =>
        {
            if (fileActionInProgress)
            {
                args.Cancel = true;
                Notify("正在处理选中的文件，请稍候。");
            }
            else if (!forceExit && (floatingBall?.IsVisible == true || HasActiveGlobalHotkey))
            {
                args.Cancel = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Hide));
            }
        };
        Closed += (_, _) =>
        {
            viewReady = false;
            StopRunningTimer();
            search?.Cancel();
            feedbackTimer.Stop();
            globalHotkeys?.Dispose();
            index.Changed -= IndexChanged;
            index.DesktopItemsChanged -= DesktopItemsChanged;
            index.Renamed -= IndexRenamed;
            index.Dispose();
            if (diskIndex is not null)
            {
                diskIndex.Changed -= DiskIndexChanged;
                diskIndex.Dispose();
            }
            if (downloadsIndex is not null)
            {
                downloadsIndex.Changed -= DownloadsIndexChanged;
                downloadsIndex.Renamed -= DownloadsIndexRenamed;
                downloadsIndex.Dispose();
            }
            spotlightWindow?.ForceClose();
            quickPanel?.ForceClose();
            floatingBall?.ForceClose();
            screenshotHistoryWindow?.Close();
            screenshotHistoryWindow = null;
            foreach (var ocrWin in openOcrWindows.ToArray())
                ocrWin.Close();
            openOcrWindows.Clear();
            foreach (var pin in pinnedScreenshots.ToArray())
                pin.Close();
            pinnedScreenshots.Clear();
            recordingBoundsOverlay?.Close();
            recordingIndicator?.Close();
            screenRecorder.Dispose();
        };
        RenderNavigation();
        RenderQuickPanelFolderSettings();
        RenderSearchScope();
        RenderSearchModeSettings();
        RenderDesktop();
        RenderHome();
        renderedPages.Add(Page.Home);
        RenderVisiblePane();
        if (data.LoadMessage is { } loadMessage)
            Notify(loadMessage);
        _ = ReconcileSavedShortcutsAsync();
    }

    // 启动后静默巡检快捷搜索栏与收藏夹中的软件快捷方式：若有更新版本或原目标失效，自动迁移到最新官方快捷方式。
    private async Task ReconcileSavedShortcutsAsync()
    {
        try
        {
            await Task.Delay(1200);
            if (!viewReady)
                return;
            var snapshot = data.Current;
            var result = await Task.Run(() =>
            {
                var changed = AppShortcutResolver.TryReconcileUserData(snapshot, GetManagedLocation, out var updated, out var names);
                return (changed, updated, names);
            });
            if (!viewReady || !result.changed)
                return;

            // 若期间用户改过其它配置，只合并仍匹配的变更，避免覆盖最新配置
            if (ReferenceEquals(data.Current, snapshot))
            {
                if (ChangeData(() => data.Commit(result.updated)))
                {
                    EntryIcon.TrimCache();
                    RenderSpotlightShortcutSettings();
                    spotlightWindow?.SyncShortcuts();
                    if (result.names.Count > 0)
                        Notify($"已自动更新 {string.Join("、", result.names.Take(3))} 至最新安装路径。");
                }
            }
        }
        catch { }
    }

    private void RelocateSoftwareShortcutManually(DesktopEntry entry)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"为「{entry.DisplayName}」选择新版快捷方式或程序",
            Filter = "快捷方式与程序 (*.lnk;*.exe)|*.lnk;*.exe|所有文件 (*.*)|*.*",
            InitialDirectory = PersonalDesktopPath(),
            DereferenceLinks = false
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        var filePath = dialog.FileName;
        var isShortcut = DesktopSurface.IsShortcut(filePath);
        var type = isShortcut ? "快捷方式" : DesktopFileTypes.Identify(filePath)?.Type ?? "可执行程序";
        var location = GetManagedLocation(filePath) ?? Path.GetDirectoryName(filePath) ?? "";
        var replacement = new DesktopEntry(filePath, Path.GetFileName(filePath), location, type, EntryKind.Software);
        if (ChangeData(() => data.ReplaceSoftwareShortcut(entry.Path, replacement)))
        {
            EntryIcon.TrimCache();
            RenderSpotlightShortcutSettings();
            spotlightWindow?.SyncShortcuts();
            Notify($"已将「{entry.DisplayName}」更新为新路径。");
        }
    }

    private string Query => SearchBox.Text.Trim();
    private bool IsSearching => collectInto is not null || Query.Length > 0;

    private void MinimizeWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindowClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void WindowStateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        RootLayout.Margin = maximized ? new Thickness(7) : new Thickness(0);
        MaximizeGlyph.Data = Geometry.Parse(maximized
            ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z"
            : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
    }

    internal void BringForward()
    {
        var wasHidden = !IsVisible;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (wasHidden && Query.Length > 0 && search is null)
            _ = PerformSearchAsync(false);
    }

    internal void ShowFloatingSearch()
    {
        if (floatingBall is null)
        {
            quickPanel = new QuickSearchPanel(searchSession, data, OpenFileAsync, OpenMainFromBall,
                SetSearchScope, SetDownloadsSearch, FillQuickFavoriteMenu, ToggleRecordingFromAnywhere, () => IsScreenRecording);
            floatingBall = new FloatingSearchBall(quickPanel, OpenMainFromBall, HideFloatingSearch,
                ToggleRecordingFromAnywhere, OpenFolderSpotlight, StartScreenshotFromAnywhere,
                OpenScreenshotHistoryWindow, ToggleAllPinnedScreenshotsVisibility);
        }
        floatingBall.Show();
        FloatingToggle.Tag = "Active";
        FloatingToggle.ToolTip = "隐藏悬浮球";
    }

    internal void StartScreenshotFromAnywhere()
    {
        if (screenshotOpen || recordingSelectorOpen)
            return;
        screenshotOpen = true;
        var restoreBall = floatingBall?.IsVisible == true;
        var existingPins = pinnedScreenshots.Where(p => p.IsVisible && p.WindowState != WindowState.Minimized).ToArray();
        spotlightWindow?.Dismiss();
        quickPanel?.Dismiss();
        if (restoreBall)
            floatingBall?.Hide();
        // 截新图时先暂时隐藏已有贴图，避免遮挡新截区域或被截进底图，截完自动全部复原
        foreach (var existing in existingPins)
            existing.Hide();

        try
        {
            // 先让悬浮球与已有贴图隐藏帧刷新，避免被截进画面
            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            Thread.Sleep(40);

            var exclude = new List<IntPtr>();
            if (floatingBall is not null)
                exclude.Add(new System.Windows.Interop.WindowInteropHelper(floatingBall).Handle);
            if (quickPanel is not null)
                exclude.Add(new System.Windows.Interop.WindowInteropHelper(quickPanel).Handle);
            if (spotlightWindow is not null)
                exclude.Add(new System.Windows.Interop.WindowInteropHelper(spotlightWindow).Handle);
            foreach (var existing in existingPins)
                exclude.Add(new System.Windows.Interop.WindowInteropHelper(existing).Handle);

            var captured = CapturedScreen.CaptureVirtualScreen();
            var detector = SmartRegionDetector.CaptureSnapshot(exclude.ToArray());
            var overlay = new ScreenshotOverlayWindow(captured, detector, GetConfiguredOcrMode, GetConfiguredDeepSeek);
            overlay.ShowDialog();

            var newPins = new List<(System.Windows.Media.Imaging.BitmapSource Bitmap, Rect Bounds)>(overlay.QueuedPins);
            if (overlay.Outcome == ScreenshotOutcome.Pinned && overlay.ResultBitmap is { } pinBitmap)
                newPins.Add((pinBitmap, overlay.ResultScreenDipBounds));

            foreach (var (bmp, bounds) in newPins)
            {
                screenshotHistory.Record(bmp, "贴图");
                SpawnPinnedScreenshot(bmp, bounds);
            }

            switch (overlay.Outcome)
            {
                case ScreenshotOutcome.Copied:
                {
                    if (overlay.ResultBitmap is { } copiedBmp)
                        screenshotHistory.Record(copiedBmp, "复制");
                    var dims = overlay.ResultBitmap is { } b ? $"{b.PixelWidth} × {b.PixelHeight} px · 可直接 Ctrl+V 粘贴发送" : "可直接 Ctrl+V 粘贴发送";
                    ScreenshotToastWindow.ShowToast("已复制截图到剪贴板", dims);
                    Notify("已复制截图到剪贴板，可直接粘贴发送。");
                    break;
                }
                case ScreenshotOutcome.Saved when overlay.SavedFilePath is { } savedPath:
                    if (overlay.ResultBitmap is { } savedBmp)
                        screenshotHistory.Record(savedBmp, "保存");
                    ScreenshotToastWindow.ShowToast("已保存截图", Path.GetFileName(savedPath));
                    Notify($"已保存截图到「{Path.GetFileName(savedPath)}」。");
                    break;
                case ScreenshotOutcome.Ocr when overlay.ResultBitmap is { } ocrBmp:
                    screenshotHistory.Record(ocrBmp, "OCR 识字");
                    OpenOcrResultWindow(ocrBmp, autoTranslate: false);
                    break;
                case ScreenshotOutcome.OcrTranslate when overlay.ResultBitmap is { } transBmp:
                    screenshotHistory.Record(transBmp, "识字翻译");
                    OpenOcrResultWindow(
                        transBmp,
                        autoTranslate: true,
                        initialRecognizedText: overlay.InitialOcrText,
                        initialTranslatedText: overlay.InitialTranslatedText,
                        initialTargetLanguage: overlay.InitialTargetLanguage,
                        initialTranslateProvider: overlay.InitialTranslateProvider,
                        initialTranslateElapsedMs: overlay.InitialTranslateElapsedMs);
                    break;
                case ScreenshotOutcome.LongShot when overlay.ResultScreenPixelBounds.Width >= 16:
                {
                    var pxRect = overlay.ResultScreenPixelBounds;
                    var dipRect = overlay.ResultScreenDipBounds;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        LongScreenshotSession.Start(pxRect, dipRect, longBmp =>
                        {
                            screenshotHistory.Record(longBmp, "长截图");
                            ScreenshotToastWindow.ShowToast("长截图已拼接并复制", $"{longBmp.PixelWidth} × {longBmp.PixelHeight} px · 可直接 Ctrl+V 粘贴");
                            Notify($"滚动长截图完成（{longBmp.PixelWidth} × {longBmp.PixelHeight} px），已复制到剪贴板。");
                            if (screenshotHistoryWindow is { IsVisible: true })
                                screenshotHistoryWindow.RefreshCards();
                        }, Notify));
                    break;
                }
                default:
                    if (newPins.Count > 0)
                    {
                        var total = pinnedScreenshots.Count;
                        var title = newPins.Count > 1 ? $"已连续钉住 {newPins.Count} 张贴图" : "已贴图到桌面";
                        var sub = total > 1
                            ? $"当前桌面共 {total} 张贴图 · 拖边调宽高 · 右键可继续截新图"
                            : "拖边自由调宽高 · 拖角等比缩放 · Esc 关闭";
                        ScreenshotToastWindow.ShowToast(title, sub);
                        Notify($"{title}（当前共 {total} 张）。");
                    }
                    break;
            }
            if (screenshotHistoryWindow is { IsVisible: true })
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => screenshotHistoryWindow?.RefreshCards());
        }
        catch (Exception error)
        {
            Notify($"无法启动截图：{error.Message}");
        }
        finally
        {
            screenshotOpen = false;
            if (viewReady)
            {
                foreach (var existing in existingPins)
                {
                    if (pinnedScreenshots.Contains(existing))
                        existing.Show();
                }
                if (restoreBall)
                    floatingBall?.Show();
            }
        }
    }

    private OcrEngineMode GetConfiguredOcrMode() => OcrModelManager.ParseMode(data.Current.OcrEngineMode);

    private void SetConfiguredOcrMode(OcrEngineMode mode)
    {
        UpdateState(current => current with { OcrEngineMode = OcrModelManager.ToStorageString(mode) }, refreshFileViews: false);
    }

    private DeepSeekConfig GetConfiguredDeepSeek() => new(
        data.Current.DeepSeekApiKey ?? "",
        data.Current.DeepSeekBaseUrl ?? DeepSeekConfig.DefaultBaseUrl,
        data.Current.DeepSeekModel ?? DeepSeekConfig.DefaultModel);

    private void OpenOcrResultWindow(
        System.Windows.Media.Imaging.BitmapSource bitmap,
        bool autoTranslate = false,
        string? initialRecognizedText = null,
        string? initialTranslatedText = null,
        TranslateTargetLanguage initialTargetLanguage = TranslateTargetLanguage.Auto,
        string? initialTranslateProvider = null,
        int initialTranslateElapsedMs = 0)
    {
        var win = new OcrResultWindow(
            sourceBitmap: bitmap,
            initialRecognizedText: initialRecognizedText,
            notify: Notify,
            pinBitmap: SpawnPinnedScreenshotAtCenter,
            getOcrMode: GetConfiguredOcrMode,
            setOcrMode: SetConfiguredOcrMode,
            getDeepSeekConfig: GetConfiguredDeepSeek,
            autoTranslate: autoTranslate,
            initialTranslatedText: initialTranslatedText,
            initialTargetLanguage: initialTargetLanguage,
            initialTranslateProvider: initialTranslateProvider,
            initialTranslateElapsedMs: initialTranslateElapsedMs);
        openOcrWindows.Add(win);
        win.Closed += (_, _) => openOcrWindows.Remove(win);
        win.Show();
        win.Activate();
    }

    internal void OpenScreenshotHistoryWindow()
    {
        if (screenshotHistoryWindow is { IsLoaded: true } existing)
        {
            existing.RefreshCards();
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Show();
            existing.Activate();
            return;
        }

        var win = new ScreenshotHistoryWindow(
            screenshotHistory,
            pinBitmap: SpawnPinnedScreenshotAtCenter,
            startNewScreenshot: () => Dispatcher.BeginInvoke(DispatcherPriority.Input, StartScreenshotFromAnywhere),
            notify: Notify,
            getOcrMode: GetConfiguredOcrMode,
            setOcrMode: SetConfiguredOcrMode,
            getDeepSeekConfig: GetConfiguredDeepSeek);
        screenshotHistoryWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(screenshotHistoryWindow, win))
                screenshotHistoryWindow = null;
        };
        win.Show();
    }

    internal void ToggleAllPinnedScreenshotsVisibility()
    {
        if (pinnedScreenshots.Count == 0)
        {
            ScreenshotToastWindow.ShowToast("当前没有打开的贴图", "按截图快捷键或 Ctrl + 拖拽悬浮球即可新建贴图");
            return;
        }

        var visiblePins = pinnedScreenshots.Where(p => p.IsVisible && p.WindowState != WindowState.Minimized).ToArray();
        if (visiblePins.Length > 0)
        {
            foreach (var pin in visiblePins)
                pin.Hide();
            ScreenshotToastWindow.ShowToast($"已隐藏全部贴图（共 {visiblePins.Length} 张）", "再次按快捷键即可原位全部恢复");
            Notify($"已临时隐藏 {visiblePins.Length} 张贴图。");
        }
        else
        {
            foreach (var pin in pinnedScreenshots.ToArray())
            {
                pin.Show();
                if (pin.WindowState == WindowState.Minimized)
                    pin.WindowState = WindowState.Normal;
                pin.Topmost = true;
            }
            ScreenshotToastWindow.ShowToast($"已恢复全部贴图（共 {pinnedScreenshots.Count} 张）", "支持拖边改宽高、离线 OCR 识字或最小化");
            Notify($"已恢复显示全部 {pinnedScreenshots.Count} 张贴图。");
        }
    }

    private void SpawnPinnedScreenshotAtCenter(System.Windows.Media.Imaging.BitmapSource bitmap)
    {
        var (work, scaleX, scaleY) = GetCursorMonitorWorkAreaAndScale();
        var dipW = Math.Max(48, bitmap.PixelWidth * scaleX);
        var dipH = Math.Max(48, bitmap.PixelHeight * scaleY);
        var maxW = work.Width * 0.72;
        var maxH = work.Height * 0.72;
        if (dipW > maxW || dipH > maxH)
        {
            var ratio = Math.Min(maxW / dipW, maxH / dipH);
            dipW *= ratio;
            dipH *= ratio;
        }
        var offset = (pinnedScreenshots.Count % 6) * 22;
        var left = work.Left + (work.Width - dipW) * 0.5 + offset;
        var top = work.Top + (work.Height - dipH) * 0.5 + offset;
        SpawnPinnedScreenshot(bitmap, new Rect(Math.Round(left), Math.Round(top), Math.Round(dipW), Math.Round(dipH)));
    }

    private (Rect WorkAreaDip, double ScaleFromDeviceX, double ScaleFromDeviceY) GetCursorMonitorWorkAreaAndScale()
    {
        var scaleX = 1.0;
        var scaleY = 1.0;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            scaleX = target.TransformFromDevice.M11;
            scaleY = target.TransformFromDevice.M22;
        }
        if (GetCursorPosPin(out var pt))
        {
            var monitor = MonitorFromPointPin(pt, 2);
            if (monitor != IntPtr.Zero)
            {
                var info = new MonitorInfoPin { Size = Marshal.SizeOf<MonitorInfoPin>() };
                if (GetMonitorInfoPin(monitor, ref info))
                {
                    if (GetDpiForMonitorPin(monitor, 0, out var dpiX, out var dpiY) == 0 && dpiX > 0 && dpiY > 0)
                    {
                        scaleX = 96.0 / dpiX;
                        scaleY = 96.0 / dpiY;
                    }
                    var wa = new Rect(
                        info.Work.Left * scaleX,
                        info.Work.Top * scaleY,
                        (info.Work.Right - info.Work.Left) * scaleX,
                        (info.Work.Bottom - info.Work.Top) * scaleY);
                    return (wa, scaleX, scaleY);
                }
            }
        }
        return (SystemParameters.WorkArea, scaleX, scaleY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointPin { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectPin { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoPin { public int Size; public RectPin Monitor, Work; public uint Flags; }

    [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPosPin(out PointPin pt);

    [DllImport("user32.dll", EntryPoint = "MonitorFromPoint")]
    private static extern IntPtr MonitorFromPointPin(PointPin pt, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoPin(IntPtr monitor, ref MonitorInfoPin info);

    [DllImport("shcore.dll", EntryPoint = "GetDpiForMonitor")]
    private static extern int GetDpiForMonitorPin(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private void SpawnPinnedScreenshot(System.Windows.Media.Imaging.BitmapSource bitmap, Rect screenDipBounds)
    {
        var used = pinnedScreenshots.Select(p => p.PinIndex).ToHashSet();
        var nextIndex = 1;
        while (used.Contains(nextIndex))
            nextIndex++;

        var pin = new PinnedScreenshotWindow(
            bitmap,
            screenDipBounds,
            pinIndex: nextIndex,
            notify: Notify,
            startNewScreenshot: () => Dispatcher.BeginInvoke(DispatcherPriority.Input, StartScreenshotFromAnywhere),
            getPinCount: () => pinnedScreenshots.Count,
            closeAllPins: CloseAllPinnedScreenshots,
            toggleAllPinsVisibility: ToggleAllPinnedScreenshotsVisibility,
            openHistory: OpenScreenshotHistoryWindow,
            getOcrMode: GetConfiguredOcrMode,
            setOcrMode: SetConfiguredOcrMode,
            getDeepSeekConfig: GetConfiguredDeepSeek);
        pinnedScreenshots.Add(pin);
        pin.Closed += (_, _) => pinnedScreenshots.Remove(pin);
        pin.Show();
    }

    private void CloseAllPinnedScreenshots()
    {
        foreach (var pin in pinnedScreenshots.ToArray())
            pin.Close();
        pinnedScreenshots.Clear();
    }

    private void HideFloatingSearch()
    {
        quickPanel?.Dismiss();
        floatingBall?.Hide();
        FloatingToggle.Tag = null;
        FloatingToggle.ToolTip = "显示悬浮球";
        if (!IsVisible)
            Close();
    }

    private void FloatingToggleClick(object sender, RoutedEventArgs e)
    {
        if (floatingBall?.IsVisible == true)
            HideFloatingSearch();
        else
            ShowFloatingSearch();
    }

    private void OpenMainFromBall(string query)
    {
        BringForward();
        if (query.Length > 0)
        {
            SearchBox.Text = query;
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }
        SearchBox.Focus();
    }

    private void FullDiskToggleClick(object sender, RoutedEventArgs e) => SetSearchScope(FullDiskToggle.IsChecked == true);

    private void SearchFullDiskClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SetSearchScope(true);
    }

    private void SetSearchScope(bool fullDisk)
    {
        if (!searchSession.FullDiskAvailable || searchSession.UseFullDisk == fullDisk)
            return;
        searchSession.UseFullDisk = fullDisk;
        try { data.Commit(data.Current with { FullDiskSearch = fullDisk }); }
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

    private void RenderSearchScope()
    {
        FullDiskToggle.IsEnabled = searchSession.FullDiskAvailable;
        FullDiskToggle.IsChecked = searchSession.UseFullDisk;
        DownloadsSearchToggle.IsEnabled = searchSession.DownloadsAvailable;
        DownloadsSearchToggle.IsChecked = searchSession.UseDownloads;
        SearchScopeText.Text = searchSession.ScopeText;
        SearchScopeText.ToolTip = SearchScopeText.Text;
        quickPanel?.SyncScope();
        spotlightWindow?.SyncScope();
    }

    private void RenderSearchModeSettings()
    {
        var anyTerm = searchSession.MatchAnyTerm;
        SettingsSearchAndButton.Tag = !anyTerm ? "Active" : null;
        SettingsSearchOrButton.Tag = anyTerm ? "Active" : null;
    }

    private void SettingsSearchModeClick(object sender, RoutedEventArgs e)
    {
        var anyTerm = ReferenceEquals(sender, SettingsSearchOrButton);
        if (searchSession.MatchAnyTerm == anyTerm)
            return;

        searchSession.MatchAnyTerm = anyTerm;
        UpdateState(current => current with { SearchMatchAnyTerm = anyTerm }, refreshFileViews: false);
        RenderSearchModeSettings();
        quickPanel?.RestartSearch();
        spotlightWindow?.RestartSearch();
        if (Query.Length > 0)
            _ = PerformSearchAsync(false);
        Notify(anyTerm ? "已切换为 OR（匹配任意关键词）搜索模式。" : "已切换为 AND（同时匹配全部关键词）搜索模式。");
    }

    private void DiskIndexChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (!viewReady)
            return;
        RenderSearchScope();
        spotlightWindow?.RefreshFolderIndex();
        if (!searchSession.UseFullDisk)
            return;
        if (IsVisible && Query.Length > 0 && search is null)
            _ = PerformSearchAsync(false);
        quickPanel?.RefreshResults();
    });

    private void IndexChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (!viewReady)
            return;
        if (IsVisible && Query.Length > 0 && (!searchSession.UseFullDisk || search is null))
            _ = PerformSearchAsync(false);
        else if (page == Page.Recent)
            RenderRecent();
        quickPanel?.RefreshResults();
        RenderStatus();
    });

    private void IndexRenamed(string oldPath, string newPath) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (viewReady)
            ChangeData(() => data.Relocate(oldPath, newPath, index.GetLocation));
    });

    private void DesktopItemsChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (viewReady)
            RenderDesktop();
    });

    private void HomeClick(object sender, RoutedEventArgs e) => Navigate(Page.Home);
    private void FavoritesClick(object sender, RoutedEventArgs e) => Navigate(Page.Favorites);
    private void RecentClick(object sender, RoutedEventArgs e) => Navigate(Page.Recent);
    private void SettingsClick(object sender, RoutedEventArgs e) => Navigate(Page.Settings);

    private void Navigate(Page next, Guid? folder = null)
    {
        if (!IsSearching && page == next && selectedFolder == folder && desktopFolderPath.Count == 0)
            return;

        var rev = ++navRevision;
        page = next;
        desktopFolderPath.Clear();
        openRevision++;
        folderRevision++;
        selectedFolder = folder;
        collectInto = null;
        filter = SearchFilter.All;
        feedback = null;
        feedbackTimer.Stop();
        search?.Cancel();
        SetSearchProgress(false);
        hits = [];
        limitedResults = false;
        searching = false;
        if (SearchBox.Text.Length > 0)
        {
            suppressQuery = true;
            SearchBox.Clear();
            suppressQuery = false;
        }

        // 先触发导航滑块 + 面板入场动画（纯 GPU），避免重数据重建阻塞第 0 帧
        RenderNavigation();
        RenderVisiblePane();

        var needImmediate = !renderedPages.Contains(page)
            || (page == Page.Favorites && lastRenderedFavoritesFolder != selectedFolder);
        var targetPage = page;
        var targetFolder = selectedFolder;

        if (needImmediate)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!viewReady || rev != navRevision || page != targetPage || selectedFolder != targetFolder)
                    return;
                RefreshPageContent(targetPage);
            });
        }
        else if (targetPage is Page.Recordings or Page.Downloads or Page.Recent)
        {
            // 已渲染页面先零阻塞完成 120fps 切页动效，动画结束后再静默刷新最新数据
            var deferTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            deferTimer.Tick += (_, _) =>
            {
                deferTimer.Stop();
                if (!viewReady || rev != navRevision || page != targetPage || selectedFolder != targetFolder)
                    return;
                RefreshPageContent(targetPage);
            };
            deferTimer.Start();
        }
    }

    private void RefreshPageContent(Page targetPage)
    {
        renderedPages.Add(targetPage);
        if (targetPage == Page.Home)
            RenderHome();
        else if (targetPage == Page.Favorites)
        {
            lastRenderedFavoritesFolder = selectedFolder;
            RenderFavorites();
        }
        else if (targetPage == Page.Recent)
            RenderRecent();
        else if (targetPage == Page.Downloads)
            RenderDownloads();
        else if (targetPage == Page.Recordings)
            RenderRecordings();
        else if (targetPage == Page.Settings)
        {
            DesktopIconCountInput.Text = data.Current.DesktopCollapsedItemCount.ToString(CultureInfo.InvariantCulture);
            RenderClassificationSettings();
            RenderSearchModeSettings();
            RenderHotkeySettings();
            RenderSpotlightShortcutSettings();
            RenderStorageOptimizeSummary();
        }
    }

    private void RenderVisiblePane()
    {
        var isSearching = IsSearching;
        FrameworkElement nextPane = isSearching ? SearchPane : page switch
        {
            Page.Running => RunningPane,
            Page.Favorites => FavoritesPane,
            Page.Recent => RecentPane,
            Page.Downloads => DownloadsPane,
            Page.Recordings => RecordingsPane,
            Page.Settings => SettingsPane,
            _ => desktopFolderPath.Count == 0 ? HomePane : DesktopFolderPane
        };
        ShowPane(nextPane);
        SearchHint.Visibility = Visible(SearchBox.Text.Length == 0);
        ClearQuery.Visibility = Visible(SearchBox.Text.Length > 0);
        if (isSearching)
            RenderSearch();
        else
            RenderStatus();
        RenderFileActions();
    }

    private void ShowPane(FrameworkElement nextPane)
    {
        var previous = activePane ?? HomePane;
        activePane = nextPane;
        if (ReferenceEquals(previous, nextPane))
            return;

        previous.BeginAnimation(OpacityProperty, null);
        previous.Visibility = Visibility.Collapsed;
        nextPane.Visibility = Visibility.Visible;
        AnimatePaneIn(nextPane, staggerCards: true);
    }

    private void AnimatePaneIn(FrameworkElement pane, bool staggerCards)
    {
        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
            return;

        // 切页入场期间启用临时 GPU 纹理缓存，避免每帧重绘内部卡片与文字，完成后立即释放保持锐利
        pane.CacheMode = new BitmapCache();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(150);
        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            pane.BeginAnimation(OpacityProperty, null);
            pane.CacheMode = null;
        };
        pane.BeginAnimation(OpacityProperty, fade);

        var startY = navDirection * 6.0;
        var slide = new TranslateTransform(0, startY);
        pane.RenderTransform = slide;
        var slideAnim = new DoubleAnimation(startY, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        slideAnim.Completed += (_, _) => pane.RenderTransform = Transform.Identity;
        slide.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    private void NavigationScrollChanged(object sender, ScrollChangedEventArgs e) =>
        UpdateNavIndicator(animate: false);

    private void ToggleSidebarClick(object sender, RoutedEventArgs e)
    {
        sidebarCollapsed = !sidebarCollapsed;
        ApplySidebarState(sidebarCollapsed, animate: true);
        UpdateState(current => current with { SidebarCollapsed = sidebarCollapsed }, refreshFileViews: false);
    }

    private IEnumerable<(Button Side, Button Top, string Label)> GetNavMorphPairs()
    {
        yield return (HomeNav, TopHomeNav, "首页");
        yield return (RunningNav, TopRunningNav, "运行中");
        yield return (FavoritesNav, TopFavoritesNav, "收藏夹");
        yield return (RecentNav, TopRecentNav, "最近打开");
        yield return (DownloadsNav, TopDownloadsNav, "Downloads");
        yield return (RecordingsNav, TopRecordingsNav, "录屏");
        var count = Math.Min(folderNavItems.Count, topFolderNavItems.Count);
        for (var i = 0; i < count; i++)
            yield return (folderNavItems[i].Button, topFolderNavItems[i].Button, folderNavItems[i].Name);
    }

    private Rect? TryGetBoundsInRoot(FrameworkElement element)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return null;
        try
        {
            var topLeft = element.TransformToAncestor(RootLayout).Transform(new Point(0, 0));
            return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void ClearNavMorphLayer()
    {
        NavMorphLayer.BeginAnimation(OpacityProperty, null);
        NavMorphLayer.Opacity = 1;
        NavMorphLayer.Children.Clear();
        NavMorphLayer.Visibility = Visibility.Collapsed;
        MainContentHost.CacheMode = null;
        SidebarBorder.CacheMode = null;
    }

    private void ApplySidebarState(bool collapsed, bool animate)
    {
        var animVersion = ++sidebarAnimVersion;
        ClearNavMorphLayer();

        var dur = TimeSpan.FromMilliseconds(260);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };

        if (!animate || !IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            SidebarSlide.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarBorder.BeginAnimation(OpacityProperty, null);
            MainContentSlide.BeginAnimation(TranslateTransform.XProperty, null);
            TopCompactNavHost.BeginAnimation(OpacityProperty, null);
            TopBarSlide.BeginAnimation(TranslateTransform.XProperty, null);
            TopBarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            TopBarScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            TopSettingsNav.BeginAnimation(OpacityProperty, null);
            HeaderBreadcrumb.BeginAnimation(OpacityProperty, null);
            HeaderBreadcrumbSlide.BeginAnimation(TranslateTransform.XProperty, null);

            NavigationScroll.Opacity = 1;
            SettingsNav.Opacity = 1;
            SidebarColumn.Width = new GridLength(collapsed ? 0 : 212);
            SidebarSlide.X = collapsed ? -212 : 0;
            SidebarBorder.Opacity = collapsed ? 0 : 1;
            SidebarBorder.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            MainContentSlide.X = 0;

            TopCompactNavHost.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
            TopCompactNavHost.Opacity = collapsed ? 1 : 0;
            TopBarSlide.X = 0;
            TopBarScale.ScaleX = 1;
            TopBarScale.ScaleY = 1;

            TopSettingsNav.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
            TopSettingsNav.Opacity = collapsed ? 1 : 0;

            HeaderBreadcrumb.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            HeaderBreadcrumb.Opacity = collapsed ? 0 : 1;
            HeaderBreadcrumbSlide.X = collapsed ? 14 : 0;

            if (collapsed)
                Dispatcher.BeginInvoke(() => UpdateTopNavIndicator(animate: false), DispatcherPriority.Loaded);
            else
                Dispatcher.BeginInvoke(() => UpdateNavIndicator(animate: false), DispatcherPriority.Loaded);
            return;
        }

        // 确保顶栏容器自身无缩放/偏移残留（飞行由 NavMorphLayer 精准接管）
        TopBarSlide.BeginAnimation(TranslateTransform.XProperty, null);
        TopBarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        TopBarScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        TopBarSlide.X = 0;
        TopBarScale.ScaleX = 1;
        TopBarScale.ScaleY = 1;

        var pairs = GetNavMorphPairs().ToList();
        var inkBrush = (Brush)FindResource("Ink");
        var secondaryBrush = (Brush)FindResource("Secondary");
        var paperBrush = (Brush)FindResource("Paper");
        var borderBrush = (Brush)FindResource("Border");

        if (collapsed)
        {
            // 1) FIRST：切换布局前，记录侧边栏所有导航项、激活胶囊、设置按钮在窗口坐标系中的起始位置
            NavigationScroll.Opacity = 1;
            SettingsNav.Opacity = 1;
            var startRects = new List<(Button Side, Button Top, string Label, Rect Start, bool IsActive)>();
            foreach (var pair in pairs)
            {
                if (TryGetBoundsInRoot(pair.Side) is { } r)
                    startRects.Add((pair.Side, pair.Top, pair.Label, r, ReferenceEquals(pair.Side, activeNavButton)));
            }
            var startSettings = TryGetBoundsInRoot(SettingsNav);

            // 2) LAST：一次性切换目标布局，单次 UpdateLayout 拿到顶部横向导航的精确终点坐标
            SidebarColumn.Width = new GridLength(0);
            SidebarBorder.Visibility = Visibility.Visible;
            TopCompactNavHost.Visibility = Visibility.Visible;
            TopCompactNavHost.BeginAnimation(OpacityProperty, null);
            TopCompactNavHost.Opacity = 0;
            TopSettingsNav.Visibility = Visibility.Visible;
            TopSettingsNav.BeginAnimation(OpacityProperty, null);
            TopSettingsNav.Opacity = 0;
            RootLayout.UpdateLayout();

            // 3) INVERT & PLAY：隐藏源侧栏文字，仅保留侧栏底板左滑淡出；飞行幽灵在 NavMorphLayer 上跨区斜向飞入顶栏
            NavigationScroll.Opacity = 0;
            SettingsNav.Opacity = 0;
            NavActiveIndicator.BeginAnimation(OpacityProperty, null);
            NavActiveIndicator.Opacity = 0;

            // 动画期间对主内容区与侧栏底板启用临时 GPU 纹理缓存，整块平移 0 重绘
            MainContentHost.CacheMode = new BitmapCache();
            SidebarBorder.CacheMode = new BitmapCache();

            var sideOut = new DoubleAnimation(SidebarSlide.X, -212, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
            SidebarSlide.BeginAnimation(TranslateTransform.XProperty, sideOut);
            SidebarBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });

            // 主内容区精准补偿 212px 左移，彻底消除跳变
            var contentSlide = new DoubleAnimation(212, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            contentSlide.Completed += (_, _) => MainContentSlide.X = 0;
            MainContentSlide.BeginAnimation(TranslateTransform.XProperty, contentSlide);

            var crumbFade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease };
            crumbFade.Completed += (_, _) =>
            {
                if (sidebarCollapsed)
                    HeaderBreadcrumb.Visibility = Visibility.Collapsed;
            };
            HeaderBreadcrumb.BeginAnimation(OpacityProperty, crumbFade);
            HeaderBreadcrumbSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(12, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });

            NavMorphLayer.Visibility = Visibility.Visible;
            var maxDelayMs = 0;

            // 3a) 白色激活胶囊纯 GPU 形变飞行（Translate + Scale + BitmapCache，0 布局重算）
            var activeEntry = startRects.FirstOrDefault(x => x.IsActive);
            if (activeEntry.Top is not null && TryGetBoundsInRoot(activeEntry.Top) is { } endPill)
            {
                var startPill = activeEntry.Start;
                var pillScale = new ScaleTransform(startPill.Width / Math.Max(1, endPill.Width), startPill.Height / Math.Max(1, endPill.Height));
                var pillTranslate = new TranslateTransform(startPill.X, startPill.Y);
                var pillGroup = new TransformGroup();
                pillGroup.Children.Add(pillScale);
                pillGroup.Children.Add(pillTranslate);
                var pillGhost = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = paperBrush,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    Width = endPill.Width,
                    Height = endPill.Height,
                    RenderTransformOrigin = new Point(0, 0),
                    RenderTransform = pillGroup,
                    CacheMode = new BitmapCache()
                };
                NavMorphLayer.Children.Add(pillGhost);

                pillTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startPill.X, endPill.X, dur) { EasingFunction = ease });
                pillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startPill.Y, endPill.Y, dur) { EasingFunction = ease });
                pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(pillScale.ScaleX, 1, dur) { EasingFunction = ease });
                pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(pillScale.ScaleY, 1, dur) { EasingFunction = ease });
            }

            // 3b) 每个导航项文字斜向上飞入顶部居中栏（纯 GPU BitmapCache 精灵 + 轻微阶梯错峰）
            for (var i = 0; i < startRects.Count; i++)
            {
                var entry = startRects[i];
                if (TryGetBoundsInRoot(entry.Top) is not { } endRect)
                    continue;

                var labelGhost = new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 13.5,
                    FontWeight = entry.IsActive ? FontWeights.SemiBold : FontWeights.Medium,
                    Foreground = entry.IsActive ? inkBrush : secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var ghostBox = new Border
                {
                    Width = endRect.Width,
                    Height = endRect.Height,
                    Child = labelGhost,
                    CacheMode = new BitmapCache()
                };

                var startX = entry.Start.X + 34 - (endRect.Width - 24) * 0.15;
                var startY = entry.Start.Y + (entry.Start.Height - endRect.Height) / 2.0;
                var transform = new TranslateTransform(startX, startY);
                ghostBox.RenderTransform = transform;
                NavMorphLayer.Children.Add(ghostBox);

                var delayMs = Math.Min(i * 5, 30);
                maxDelayMs = Math.Max(maxDelayMs, delayMs);
                var delay = TimeSpan.FromMilliseconds(delayMs);
                var itemDur = TimeSpan.FromMilliseconds(240);

                transform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(startX, endRect.X, itemDur) { BeginTime = delay, EasingFunction = ease });
                transform.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(startY, endRect.Y, itemDur) { BeginTime = delay, EasingFunction = ease });
            }

            // 3c) 设置图标从左下角飞往右上角工具栏
            if (startSettings is { } ss && TryGetBoundsInRoot(TopSettingsNav) is { } es)
            {
                var iconGhost = new SvgIcon
                {
                    Glyph = "settings",
                    Width = 16,
                    Height = 16,
                    Foreground = ReferenceEquals(SettingsNav, activeNavButton) ? inkBrush : secondaryBrush,
                    CacheMode = new BitmapCache()
                };
                var sx = ss.X + 12;
                var sy = ss.Y + (ss.Height - 16) / 2.0;
                var ex = es.X + (es.Width - 16) / 2.0;
                var ey = es.Y + (es.Height - 16) / 2.0;
                var iconTx = new TranslateTransform(sx, sy);
                iconGhost.RenderTransform = iconTx;
                NavMorphLayer.Children.Add(iconGhost);
                iconTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(sx, ex, dur) { EasingFunction = ease });
                iconTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(sy, ey, dur) { EasingFunction = ease });
            }

            // 4) 使用合成帧同步的 Completed 回调无缝交接给真实顶栏控件（无 DispatcherTimer 抖动）
            var handoffAnim = new DoubleAnimation(1, 1, TimeSpan.FromMilliseconds(245 + maxDelayMs));
            handoffAnim.Completed += (_, _) =>
            {
                if (animVersion != sidebarAnimVersion)
                    return;
                MainContentHost.CacheMode = null;
                SidebarBorder.CacheMode = null;
                TopCompactNavHost.Opacity = 1;
                TopSettingsNav.Opacity = 1;
                UpdateTopNavIndicator(animate: false);
                ClearNavMorphLayer();
                SidebarBorder.Visibility = Visibility.Collapsed;
                NavigationScroll.Opacity = 1;
                SettingsNav.Opacity = 1;
            };
            NavMorphLayer.BeginAnimation(OpacityProperty, handoffAnim);
        }
        else
        {
            // 1) FIRST：记录顶部横向导航所有按钮和设置图标的起始坐标
            var startRects = new List<(Button Side, Button Top, string Label, Rect Start, bool IsActive)>();
            foreach (var pair in pairs)
            {
                if (TryGetBoundsInRoot(pair.Top) is { } r)
                    startRects.Add((pair.Side, pair.Top, pair.Label, r, ReferenceEquals(pair.Top, activeTopNavButton)));
            }
            var startSettings = TryGetBoundsInRoot(TopSettingsNav);

            // 2) LAST：切换为展开布局，单次 UpdateLayout 获取侧栏各按钮精确目标位置
            TopCompactNavHost.BeginAnimation(OpacityProperty, null);
            TopCompactNavHost.Opacity = 0;
            TopCompactNavHost.Visibility = Visibility.Collapsed;
            TopSettingsNav.BeginAnimation(OpacityProperty, null);
            TopSettingsNav.Opacity = 0;
            TopSettingsNav.Visibility = Visibility.Collapsed;

            SidebarColumn.Width = new GridLength(212);
            SidebarBorder.Visibility = Visibility.Visible;
            SidebarSlide.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarSlide.X = 0;
            NavigationScroll.Opacity = 0;
            SettingsNav.Opacity = 0;
            NavActiveIndicator.BeginAnimation(OpacityProperty, null);
            NavActiveIndicator.Opacity = 0;
            HeaderBreadcrumb.Visibility = Visibility.Visible;
            HeaderBreadcrumb.Opacity = 0;
            RootLayout.UpdateLayout();

            // 3) 读取最终坐标后再把 SidebarSlide 复位到 -212 开始滑入
            var endRects = new List<(Button Side, string Label, Rect Start, Rect End, bool IsActive)>();
            foreach (var entry in startRects)
            {
                if (TryGetBoundsInRoot(entry.Side) is { } endR)
                    endRects.Add((entry.Side, entry.Label, entry.Start, endR, entry.IsActive));
            }
            var endSettings = TryGetBoundsInRoot(SettingsNav);

            MainContentHost.CacheMode = new BitmapCache();
            SidebarBorder.CacheMode = new BitmapCache();

            SidebarSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-212, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            SidebarBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });

            var contentSlide = new DoubleAnimation(-212, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            contentSlide.Completed += (_, _) => MainContentSlide.X = 0;
            MainContentSlide.BeginAnimation(TranslateTransform.XProperty, contentSlide);

            HeaderBreadcrumb.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
            HeaderBreadcrumbSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });

            NavMorphLayer.Visibility = Visibility.Visible;
            var maxDelayMs = 0;

            // 3a) 白色激活胶囊反向纯 GPU 形变回侧栏
            var activeEntry = endRects.FirstOrDefault(x => x.IsActive);
            if (activeEntry.Side is not null)
            {
                var startPill = activeEntry.Start;
                var endPill = activeEntry.End;
                var pillScale = new ScaleTransform(startPill.Width / Math.Max(1, endPill.Width), startPill.Height / Math.Max(1, endPill.Height));
                var pillTx = new TranslateTransform(startPill.X, startPill.Y);
                var pillGroup = new TransformGroup();
                pillGroup.Children.Add(pillScale);
                pillGroup.Children.Add(pillTx);
                var pillGhost = new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Background = paperBrush,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    Width = endPill.Width,
                    Height = endPill.Height,
                    RenderTransformOrigin = new Point(0, 0),
                    RenderTransform = pillGroup,
                    CacheMode = new BitmapCache()
                };
                NavMorphLayer.Children.Add(pillGhost);

                pillTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startPill.X, endPill.X, dur) { EasingFunction = ease });
                pillTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startPill.Y, endPill.Y, dur) { EasingFunction = ease });
                pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(pillScale.ScaleX, 1, dur) { EasingFunction = ease });
                pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(pillScale.ScaleY, 1, dur) { EasingFunction = ease });
            }

            // 3b) 顶部横向导航文字逐个斜向下飞回侧栏对应位置
            for (var i = 0; i < endRects.Count; i++)
            {
                var entry = endRects[i];
                var labelGhost = new TextBlock
                {
                    Text = entry.Label,
                    FontSize = 13.5,
                    FontWeight = entry.IsActive ? FontWeights.SemiBold : FontWeights.Medium,
                    Foreground = entry.IsActive ? inkBrush : secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var ghostBox = new Border
                {
                    Width = entry.Start.Width,
                    Height = entry.Start.Height,
                    Child = labelGhost,
                    CacheMode = new BitmapCache()
                };

                var endX = entry.End.X + 34 - (entry.Start.Width - 24) * 0.15;
                var endY = entry.End.Y + (entry.End.Height - entry.Start.Height) / 2.0;
                var tx = new TranslateTransform(entry.Start.X, entry.Start.Y);
                ghostBox.RenderTransform = tx;
                NavMorphLayer.Children.Add(ghostBox);

                var delayMs = Math.Min(i * 5, 30);
                maxDelayMs = Math.Max(maxDelayMs, delayMs);
                var delay = TimeSpan.FromMilliseconds(delayMs);
                var itemDur = TimeSpan.FromMilliseconds(240);

                tx.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(entry.Start.X, endX, itemDur) { BeginTime = delay, EasingFunction = ease });
                tx.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(entry.Start.Y, endY, itemDur) { BeginTime = delay, EasingFunction = ease });
            }

            // 3c) 设置图标反向飞回左下角
            if (startSettings is { } ss && endSettings is { } es)
            {
                var iconGhost = new SvgIcon
                {
                    Glyph = "settings",
                    Width = 16,
                    Height = 16,
                    Foreground = ReferenceEquals(SettingsNav, activeNavButton) ? inkBrush : secondaryBrush,
                    CacheMode = new BitmapCache()
                };
                var sx = ss.X + (ss.Width - 16) / 2.0;
                var sy = ss.Y + (ss.Height - 16) / 2.0;
                var ex = es.X + 12;
                var ey = es.Y + (es.Height - 16) / 2.0;
                var iconTx = new TranslateTransform(sx, sy);
                iconGhost.RenderTransform = iconTx;
                NavMorphLayer.Children.Add(iconGhost);
                iconTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(sx, ex, dur) { EasingFunction = ease });
                iconTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(sy, ey, dur) { EasingFunction = ease });
            }

            // 4) 合成帧同步交接，恢复真实侧栏并释放临时缓存
            var handoffAnim = new DoubleAnimation(1, 1, TimeSpan.FromMilliseconds(245 + maxDelayMs));
            handoffAnim.Completed += (_, _) =>
            {
                if (animVersion != sidebarAnimVersion)
                    return;
                MainContentHost.CacheMode = null;
                SidebarBorder.CacheMode = null;
                NavigationScroll.Opacity = 1;
                SettingsNav.Opacity = 1;
                UpdateNavIndicator(animate: false);
                ClearNavMorphLayer();
            };
            NavMorphLayer.BeginAnimation(OpacityProperty, handoffAnim);
        }
    }

    private void RenderNavigation()
    {
        HomeNav.Tag = !IsSearching && page == Page.Home ? "Active" : null;
        RunningNav.Tag = !IsSearching && page == Page.Running ? "Active" : null;
        FavoritesNav.Tag = !IsSearching && page == Page.Favorites && selectedFolder is null ? "Active" : null;
        RecentNav.Tag = !IsSearching && page == Page.Recent ? "Active" : null;
        DownloadsNav.Tag = !IsSearching && page == Page.Downloads ? "Active" : null;
        RecordingsNav.Tag = !IsSearching && page == Page.Recordings ? "Active" : null;
        SettingsNav.Tag = !IsSearching && page == Page.Settings ? "Active" : null;

        TopHomeNav.Tag = HomeNav.Tag;
        TopRunningNav.Tag = RunningNav.Tag;
        TopFavoritesNav.Tag = FavoritesNav.Tag;
        TopRecentNav.Tag = RecentNav.Tag;
        TopDownloadsNav.Tag = DownloadsNav.Tag;
        TopRecordingsNav.Tag = RecordingsNav.Tag;
        TopSettingsNav.Tag = SettingsNav.Tag;

        var folders = data.Current.Folders;
        var needRebuild = folderNavItems.Count != folders.Length;
        if (!needRebuild)
        {
            for (var i = 0; i < folders.Length; i++)
            {
                if (folderNavItems[i].Id != folders[i].Id || folderNavItems[i].Name != folders[i].Name)
                {
                    needRebuild = true;
                    break;
                }
            }
        }

        if (needRebuild)
        {
            FolderNav.Children.Clear();
            folderNavItems.Clear();

            foreach (var item in topFolderNavItems)
                TopNavPanel.Children.Remove(item.Button);
            topFolderNavItems.Clear();

            var topNavStyle = (Style)FindResource("TopGooeyNavButton");
            foreach (var folder in folders)
            {
                var label = new TextBlock { Text = folder.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center };
                var content = new DockPanel { LastChildFill = true };
                var icon = new SvgIcon { Glyph = "folder", Style = (Style)FindResource("NavIcon") };
                DockPanel.SetDock(icon, Dock.Left);
                content.Children.Add(icon);
                content.Children.Add(label);
                var button = new Button
                {
                    Content = content,
                    Style = (Style)FindResource("NavButton"),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    ToolTip = folder.Name,
                    ContextMenu = new ContextMenu()
                };
                AutomationProperties.SetName(button, folder.Name);
                button.Click += (_, _) => Navigate(Page.Favorites, folder.Id);
                button.ContextMenuOpening += (_, _) => FillFolderMenu(button.ContextMenu, folder);
                FolderNav.Children.Add(button);
                folderNavItems.Add((folder.Id, folder.Name, button));

                var topBtn = new Button
                {
                    Content = folder.Name,
                    Style = topNavStyle,
                    ToolTip = folder.Name,
                    ContextMenu = new ContextMenu()
                };
                AutomationProperties.SetName(topBtn, folder.Name);
                topBtn.Click += (_, _) => Navigate(Page.Favorites, folder.Id);
                topBtn.ContextMenuOpening += (_, _) => FillFolderMenu(topBtn.ContextMenu, folder);
                TopNavPanel.Children.Add(topBtn);
                topFolderNavItems.Add((folder.Id, folder.Name, topBtn));
            }
        }

        Button? nextActive = null;
        Button? nextTopActive = null;
        if (!IsSearching)
        {
            nextActive = page switch
            {
                Page.Home => HomeNav,
                Page.Running => RunningNav,
                Page.Favorites when selectedFolder is null => FavoritesNav,
                Page.Recent => RecentNav,
                Page.Downloads => DownloadsNav,
                Page.Recordings => RecordingsNav,
                Page.Settings => SettingsNav,
                _ => null
            };
            nextTopActive = page switch
            {
                Page.Home => TopHomeNav,
                Page.Running => TopRunningNav,
                Page.Favorites when selectedFolder is null => TopFavoritesNav,
                Page.Recent => TopRecentNav,
                Page.Downloads => TopDownloadsNav,
                Page.Recordings => TopRecordingsNav,
                _ => null
            };
        }

        for (var i = 0; i < folderNavItems.Count; i++)
        {
            var active = !IsSearching && page == Page.Favorites && selectedFolder == folderNavItems[i].Id;
            folderNavItems[i].Button.Tag = active ? "Active" : null;
            topFolderNavItems[i].Button.Tag = active ? "Active" : null;
            if (active)
            {
                nextActive = folderNavItems[i].Button;
                nextTopActive = topFolderNavItems[i].Button;
            }
        }

        var previousActive = activeNavButton;
        activeNavButton = nextActive;
        activeTopNavButton = nextTopActive;
        if (SidebarHost.IsLoaded && nextActive is not null && nextActive.IsVisible && nextActive.ActualHeight > 0)
        {
            try
            {
                var nextY = nextActive.TransformToVisual(SidebarHost).Transform(new Point(0, 0)).Y;
                if (!double.IsNaN(lastNavY) && Math.Abs(nextY - lastNavY) > 1)
                    navDirection = nextY > lastNavY ? 1 : -1;
            }
            catch (InvalidOperationException) { }
        }
        if (ReferenceEquals(activePane, FavoritesPane) && page == Page.Favorites && !ReferenceEquals(previousActive, nextActive))
            AnimatePaneIn(FavoritesPane, staggerCards: true);

        HeaderBreadcrumb.Text = IsSearching
            ? "搜索"
            : page switch
            {
                Page.Home => "首页",
                Page.Running => "运行中",
                Page.Favorites when selectedFolder is { } fid =>
                    "收藏夹  /  " + (data.Current.Folders.FirstOrDefault(f => f.Id == fid)?.Name ?? "收藏夹"),
                Page.Favorites => "收藏夹",
                Page.Recent => "最近打开",
                Page.Downloads => "Downloads",
                Page.Recordings => "录屏",
                Page.Settings => "设置",
                _ => "首页"
            };

        // 立即同步启动滑块动画（按钮已布局完成），避免等待右侧页面重绘完成后才补播导致丢帧卡顿
        if (SidebarHost.IsLoaded && !needRebuild)
            UpdateNavIndicator(animate: true);
        else
            Dispatcher.BeginInvoke(() => UpdateNavIndicator(animate: true), DispatcherPriority.Loaded);

        if (TopCompactNavHost.IsVisible && TopNavGrid.IsLoaded && !needRebuild)
            UpdateTopNavIndicator(animate: true);
        else
            Dispatcher.BeginInvoke(() => UpdateTopNavIndicator(animate: true), DispatcherPriority.Loaded);

        if (needRebuild)
            RenderQuickPanelFolderSettings();
    }

    private void UpdateTopNavIndicator(bool animate)
    {
        if (!TopCompactNavHost.IsVisible || !TopNavGrid.IsLoaded)
            return;

        if (activeTopNavButton is null || !activeTopNavButton.IsVisible || activeTopNavButton.ActualWidth <= 0)
        {
            TopGooeyTrack.HideIndicator();
            return;
        }

        Point origin;
        try
        {
            origin = activeTopNavButton.TransformToAncestor(TopNavGrid).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        TopGooeyTrack.MoveTo(origin.X, activeTopNavButton.ActualWidth, animate && topNavPositioned);
        topNavPositioned = true;
    }

    private void UpdateNavIndicator(bool animate)
    {
        if (!SidebarHost.IsLoaded)
            return;

        if (activeNavButton is null || !activeNavButton.IsVisible || activeNavButton.ActualHeight <= 0)
        {
            NavActiveIndicator.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(110)));
            return;
        }

        Point origin;
        try
        {
            origin = activeNavButton.TransformToVisual(SidebarHost).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var targetX = origin.X;
        var targetY = origin.Y;
        var targetW = activeNavButton.ActualWidth;
        var targetH = activeNavButton.ActualHeight;

        if (!double.IsNaN(lastNavY) && Math.Abs(targetY - lastNavY) > 1)
            navDirection = targetY > lastNavY ? 1 : -1;

        var firstTime = double.IsNaN(lastNavY);
        lastNavY = targetY;

        if (firstTime || !animate || !SystemParameters.ClientAreaAnimation)
        {
            NavIndicatorTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            NavIndicatorTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            NavIndicatorTranslate.X = targetX;
            NavIndicatorTranslate.Y = targetY;
            NavActiveIndicator.Width = targetW;
            NavActiveIndicator.Height = targetH;
            NavActiveIndicator.BeginAnimation(OpacityProperty, null);
            NavActiveIndicator.Opacity = 1;
            return;
        }

        // 仅动画纯 GPU Transform，绝不每帧修改 Width/Height 触发布局重算
        if (Math.Abs(NavActiveIndicator.Width - targetW) > 0.5)
            NavActiveIndicator.Width = targetW;
        if (Math.Abs(NavActiveIndicator.Height - targetH) > 0.5)
            NavActiveIndicator.Height = targetH;

        NavActiveIndicator.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(100)));

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(190);
        NavIndicatorTranslate.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetX, duration) { EasingFunction = ease });
        NavIndicatorTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(targetY, duration) { EasingFunction = ease });
    }

    private void SaveDesktopIconCountClick(object sender, RoutedEventArgs e) => SaveDesktopIconCount();

    private void DesktopIconCountKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        SaveDesktopIconCount();
    }

    private void SaveDesktopIconCount()
    {
        if (!int.TryParse(DesktopIconCountInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count < 1)
        {
            Notify("请输入有效的正整数，例如 5 或 20。");
            DesktopIconCountInput.Focus();
            DesktopIconCountInput.SelectAll();
            return;
        }

        if ((count != data.Current.DesktopCollapsedItemCount || !data.Current.DesktopSectionCollapsed) &&
            !UpdateState(current => current with { DesktopCollapsedItemCount = count, DesktopSectionCollapsed = true }))
            return;

        DesktopIconCountInput.Text = count.ToString(CultureInfo.InvariantCulture);
        RenderDesktop();
        HomePane.ScrollToTop();
        Notify("已保存桌面图标数量。");
    }

    private void RenderDesktop()
    {
        var settings = data.Current;
        var limit = settings.DesktopCollapsedItemCount;
        var tiles = index.DesktopItems;
        var canFold = tiles is not null && tiles.Length > limit;
        var collapsed = canFold && settings.DesktopSectionCollapsed;
        SetFileItems(DesktopTiles, collapsed ? tiles![..limit] : tiles);
        DesktopCount.Text = tiles is null ? "" : collapsed
            ? $"显示 {limit} / {tiles.Length} 项"
            : $"{tiles.Length} 项";
        DesktopEmpty.Visibility = Visible(tiles is null || tiles.Length == 0);
        DesktopEmptyTitle.Text = tiles is null ? "正在读取桌面…" : "桌面上没有项目";
        DesktopEmptyDetail.Text = tiles is null ? "读取完成后会显示桌面项目。" : "添加到桌面的文件、文件夹和软件会显示在这里。";
        var label = collapsed ? "展开全部桌面项目" : $"仅显示前 {limit} 项";
        DesktopFoldButton.Visibility = Visible(canFold);
        var targetAngle = collapsed ? -90.0 : 0.0;
        if (IsVisible && SystemParameters.ClientAreaAnimation)
        {
            DesktopFoldRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
        else
        {
            DesktopFoldRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            DesktopFoldRotate.Angle = targetAngle;
        }
        DesktopFoldButton.ToolTip = label;
        AutomationProperties.SetName(DesktopFoldButton, label);
    }

    private void DesktopFoldClick(object sender, RoutedEventArgs e)
    {
        var collapsed = !data.Current.DesktopSectionCollapsed;
        if (!UpdateState(current => current with { DesktopSectionCollapsed = collapsed }))
            return;
        RenderDesktop();
        if (collapsed)
            HomePane.ScrollToTop();
    }

    private void WindowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (NavigationScroll.IsMouseOver && WindowWheel.Scroll(NavigationScroll, e.Delta))
        {
            e.Handled = true;
            return;
        }

        var viewer = IsSearching ? WindowWheel.InList(SearchItems) : page switch
        {
            Page.Home => desktopFolderPath.Count == 0 ? HomePane : DesktopFolderPane,
            Page.Running => RunningScroll,
            Page.Favorites => FavoritesPane,
            Page.Recent => RecentScroll,
            Page.Downloads => DownloadsPane,
            Page.Recordings => RecordingsPane,
            Page.Settings => SettingsScroll,
            _ => null
        };
        e.Handled = WindowWheel.Scroll(viewer, e.Delta);
    }

    private int activeSettingsTab;

    private void SettingsTabClick(object sender, RoutedEventArgs e)
    {
        var nextIndex = ReferenceEquals(sender, SettingsTabDesktop) ? 1
            : ReferenceEquals(sender, SettingsTabAppearance) ? 2
            : ReferenceEquals(sender, SettingsTabSystem) ? 3
            : 0;
        if (nextIndex == activeSettingsTab)
            return;

        var dir = nextIndex > activeSettingsTab ? 1 : -1;
        activeSettingsTab = nextIndex;

        SettingsTabQuick.Tag = nextIndex == 0 ? "Active" : null;
        SettingsTabDesktop.Tag = nextIndex == 1 ? "Active" : null;
        SettingsTabAppearance.Tag = nextIndex == 2 ? "Active" : null;
        SettingsTabSystem.Tag = nextIndex == 3 ? "Active" : null;

        FrameworkElement[] sections = [SettingsQuickSection, SettingsDesktopSection, SettingsAppearanceSection, SettingsSystemSection];
        for (var i = 0; i < sections.Length; i++)
            sections[i].Visibility = i == nextIndex ? Visibility.Visible : Visibility.Collapsed;

        SettingsScroll.ScrollToTop();
        if (nextIndex == 3)
            RenderStorageOptimizeSummary();
        var active = sections[nextIndex];
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(180);
        var fade = new DoubleAnimation(0, 1, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) => active.BeginAnimation(OpacityProperty, null);
        active.BeginAnimation(OpacityProperty, fade);

        var startX = dir * 16.0;
        var slide = new TranslateTransform(startX, 0);
        active.RenderTransform = slide;
        var slideAnim = new DoubleAnimation(startX, 0, dur) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        slideAnim.Completed += (_, _) => active.RenderTransform = Transform.Identity;
        slide.BeginAnimation(TranslateTransform.XProperty, slideAnim);
    }

    private void OpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch");
        try
        {
            Directory.CreateDirectory(appData);
            Process.Start(new ProcessStartInfo(appData) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Notify("无法打开数据目录。");
        }
    }

    private void DesktopTileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is ListBox list &&
            GetClickedListItem(list, e.OriginalSource) is { DataContext: DesktopSurfaceItem item })
        {
            OpenDesktopTile(item);
            e.Handled = true;
        }
    }

    private void DesktopTileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBox list)
        {
            e.Handled = true;
            return;
        }
        var menu = list.ContextMenu;
        if (SelectContextItem(list, e) is not DesktopSurfaceItem item)
        {
            if (!TryFillBlankPasteMenu(menu, list))
                e.Handled = true;
            return;
        }

        var file = item.Path is null && WindowsDesktopView.IsFavoriteLocation(item.Target)
            ? new DesktopEntry(item.Target, item.Name, "桌面", item.Type, EntryKind.Document)
            : GetDesktopFile(item);
        if (file is not null)
        {
            var favorite = data.Current.Favorites.FirstOrDefault(entry => UserDataStore.SamePath(entry.File.Path, file.Path));
            FillFileMenu(menu, file, favorite, () => OpenContainingFolder(file.Path));
            if (!file.IsSystemLocation)
                AddFileActions(menu, list);
            return;
        }
        menu.Items.Clear();
        menu.Items.Add(MenuAction("打开", () => OpenDesktopTile(item)));
        if (item.Path is { } path)
        {
            if (item.IsDirectory)
                AddPasteIntoFolderMenu(menu, path);
            menu.Items.Add(MenuAction("打开所在文件夹", () => OpenContainingFolder(path)));
            menu.Items.Add(MenuAction("复制路径", () => CopyPath(path)));
        }
        AddFileActions(menu, list);
    }

    private DesktopEntry? GetDesktopFile(DesktopSurfaceItem item)
    {
        if (item.IsDirectory || item.Path is not { } path || !index.IsAvailable(path))
            return null;
        var kind = item.IsShortcut
            ? index.LookupKinds([path]).GetValueOrDefault(path, EntryKind.Software)
            : DesktopFileTypes.Identify(path)?.Kind ?? EntryKind.Document;
        return new DesktopEntry(path, Path.GetFileName(path), index.GetLocation(path) ?? "桌面", item.Type, kind);
    }

    private void OpenDesktopTile(DesktopSurfaceItem item)
    {
        var visibleItems = desktopFolderPath.Count == 0 ? DesktopTiles.Items : DesktopFolderTiles.Items;
        if (!visibleItems.Contains(item))
        {
            Notify("项目已移走，或当前无法访问。");
            return;
        }
        _ = ReportOpenAsync(OpenDesktopItemAsync(item, GetDesktopFile(item)));
    }

    private async Task<string?> OpenDesktopItemAsync(DesktopSurfaceItem item, DesktopEntry? file)
    {
        var revision = ++openRevision;
        try
        {
            var folder = item.Path is { } link && DesktopSurface.IsShellLink(link)
                ? await Task.Run(() => DesktopSurface.ResolveFolder(item))
                : DesktopSurface.ResolveFolder(item);
            if (!viewReady)
                return null;
            if (folder is not null)
            {
                if (revision == openRevision)
                    BrowseDesktopFolder(folder);
                return null;
            }
            if (file is not null)
                return await LaunchFileAsync(file);
            if (item.Path is { } path)
            {
                var kind = item.IsShortcut ? EntryKind.Software : DesktopFileTypes.Identify(path)?.Kind ?? EntryKind.Document;
                return await LaunchFileAsync(new DesktopEntry(path, Path.GetFileName(path),
                    Path.GetDirectoryName(path) ?? path, item.Type, kind), record: false);
            }
            else
                WindowsDesktopView.OpenNamespaceItem(item.Target);
            return null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or COMException)
        {
            return "无法打开这个桌面项目。";
        }
    }

    private void OpenContainingFolder(string path)
    {
        var location = index.GetLocation(path);
        if (location == "桌面")
        {
            Navigate(Page.Home);
            return;
        }
        if (location is null || !location.StartsWith("桌面", StringComparison.Ordinal))
        {
            RevealPath(path);
            return;
        }
        if (Path.GetDirectoryName(path) is not { } directory || desktopFolderPath.LastOrDefault()?.Path == directory)
            return;
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        BrowseDesktopFolder(new BrowseLocation(string.IsNullOrEmpty(title) ? directory : title, directory, directory));
    }

    private void BrowseDesktopFolder(BrowseLocation location)
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
            BringForward();
        if (page != Page.Home || IsSearching)
            Navigate(Page.Home);
        desktopFolderPath.Add(location);
        RenderVisiblePane();
        _ = LoadDesktopFolderAsync(location);
    }

    private async Task LoadDesktopFolderAsync(BrowseLocation location)
    {
        var revision = ++folderRevision;
        DesktopFolderCrumb.Text = " › " + string.Join(" › ", desktopFolderPath.Select(folder => folder.Name));
        DesktopFolderCrumb.ToolTip = location.Path ?? DesktopFolderCrumb.Text;
        DesktopFolderTitle.Text = location.Name;
        DesktopFolderStatus.Text = "正在打开文件夹…";
        SetFileItems(DesktopFolderTiles, null);
        DesktopFolderPane.ScrollToTop();
        try
        {
            var children = await Task.Run(() => DesktopSurface.ReadFolder(location));
            if (!viewReady || revision != folderRevision)
                return;
            SetFileItems(DesktopFolderTiles, children);
            DesktopFolderStatus.Text = children.Length == 0 ? "文件夹是空的。" : $"{children.Length} 项";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
        {
            if (viewReady && revision == folderRevision)
                DesktopFolderStatus.Text = "无法读取此文件夹。请检查它是否仍可访问。";
        }
    }

    private void BackDesktopFolderClick(object sender, RoutedEventArgs e) => BackDesktopFolder();

    private void BackDesktopFolder()
    {
        if (desktopFolderPath.Count <= 1)
        {
            Navigate(Page.Home);
            return;
        }
        openRevision++;
        desktopFolderPath.RemoveAt(desktopFolderPath.Count - 1);
        _ = LoadDesktopFolderAsync(desktopFolderPath[^1]);
    }

    private void RefreshDesktopFolderClick(object sender, RoutedEventArgs e)
    {
        if (desktopFolderPath.LastOrDefault() is { } location)
            _ = LoadDesktopFolderAsync(location);
    }

    private void RenderHome()
    {
        var pinned = data.Current.Favorites.Where(item => item.Pinned).Select(Tile.ForFile)
            .Concat(data.Current.Folders.Where(folder => folder.Pinned).Select(FolderTile)).ToArray();
        PinnedTiles.ItemsSource = pinned;
        HomePinnedCount.Text = $"{pinned.Length} 项";
        PinnedEmpty.Visibility = Visible(pinned.Length == 0);
        var recent = data.Current.Recent.Take(8).ToArray();
        var today = DateTime.Today;
        var yesterday = today.AddDays(-1);
        RecentList.ItemsSource = recent.GroupBy(item => item.OpenedAt.LocalDateTime.Date switch
            {
                var date when date >= today => 0,
                var date when date == yesterday => 1,
                _ => 2
            })
            .OrderBy(group => group.Key)
            .Select(group => new RecentGroup(group.Key == 0 ? "今天" : group.Key == 1 ? "昨天" : "更早",
                group.Select(item => new RecentView(item.File, item.OpenedAt.LocalDateTime.ToString(
                    group.Key == 2 ? "yyyy-MM-dd" : "HH:mm", CultureInfo.InvariantCulture))).ToArray()))
            .ToArray();
        HomeRecentCount.Text = $"{recent.Length} 项";
        RecentEmpty.Visibility = Visible(recent.Length == 0);
    }

    private void RecentFilterClick(object sender, RoutedEventArgs e)
    {
        recentFilter = ReferenceEquals(sender, RecentSoftware) ? EntryKind.Software : EntryKind.Document;
        RecentScroll.ScrollToTop();
        RenderRecent();
    }

    private void RenderRecent()
    {
        var source = data.Current.Recent;
        // Old versions recorded every shortcut opened from Home as software.
        var shortcutPaths = source.Where(item => item.File.Kind == EntryKind.Software && DesktopSurface.IsShellLink(item.File.Path))
            .Select(item => item.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indexedKinds = index.LookupKinds(shortcutPaths);
        var rows = source.Select(item => new RecentView(
            indexedKinds.GetValueOrDefault(item.File.Path, item.File.Kind) == EntryKind.Document &&
                item.File.Kind == EntryKind.Software ? item.File with { Kind = EntryKind.Document } : item.File,
            TimeLabel(item.OpenedAt))).ToArray();
        var active = recentFilter ?? rows.FirstOrDefault()?.File.Kind ?? EntryKind.Software;
        var visibleRows = rows.Where(row => row.File.Kind == active).ToArray();
        var softwareCount = rows.Count(row => row.File.Kind == EntryKind.Software);
        RecentSoftware.Content = $"软件 {softwareCount}";
        RecentDocuments.Content = $"文档 {rows.Length - softwareCount}";
        RecentSoftware.Tag = active == EntryKind.Software ? "Active" : null;
        RecentDocuments.Tag = active == EntryKind.Document ? "Active" : null;
        if (RecentPageList.ItemsSource is not RecentView[] current || !current.SequenceEqual(visibleRows))
            RecentPageList.ItemsSource = visibleRows;
        RecentPageEmpty.Text = active == EntryKind.Software ? "暂无最近打开的软件" : "暂无最近打开的文档";
        RecentPageEmpty.Visibility = Visible(visibleRows.Length == 0);
    }

    private Tile FolderTile(FavoriteFolder folder) =>
        Tile.ForFolder(folder, data.Current.Favorites.Count(item => item.FolderId == folder.Id));

    private void RenderFavorites()
    {
        var folder = data.Current.Folders.FirstOrDefault(item => item.Id == selectedFolder);
        var tiles = folder is null ? data.Current.Folders.Select(FolderTile).ToArray() :
            data.Current.Favorites.Where(item => item.FolderId == folder.Id).Select(Tile.ForFile).ToArray();
        FavoritesTitle.Text = folder?.Name ?? "收藏夹";
        FavoritesCount.Text = folder is null ? $"{tiles.Length} 个收藏夹" : $"{tiles.Length} 个收藏";
        CrumbTitle.Text = folder?.Name;
        Breadcrumb.Visibility = Visible(folder is not null);
        FavoriteTiles.ItemsSource = tiles;
        FavoriteEmpty.Visibility = Visible(tiles.Length == 0);
        FavoriteEmpty.Text = folder is null ? "新建一个收藏夹，整理常用文档和软件。" :
            "此收藏夹还没有内容。可在搜索结果中选择「收藏到…」。";
        FavoritesAction.Content = folder is null ? "＋ 新建收藏夹" : "＋ 添加收藏";
    }

    private void FavoritesActionClick(object sender, RoutedEventArgs e)
    {
        if (selectedFolder is not { } id)
        {
            EditFolder();
            return;
        }
        collectInto = id;
        RenderNavigation();
        RenderVisiblePane();
        SearchBox.Focus();
    }

    private void CancelCollect(object sender, RoutedEventArgs e) => Navigate(Page.Favorites, selectedFolder);

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!viewReady || suppressQuery)
            return;
        openRevision++;
        if (!IsSearching)
            filter = SearchFilter.All;
        search?.Cancel();
        SetSearchProgress(false);
        hits = [];
        limitedResults = false;
        searching = Query.Length > 0;
        feedback = null;
        feedbackTimer.Stop();
        RenderNavigation();
        RenderVisiblePane();
        if (searching)
            _ = PerformSearchAsync(true);
    }

    private async Task PerformSearchAsync(bool debounce)
    {
        var query = Query;
        if (query.Length == 0)
            return;
        search?.Cancel();
        using var request = new CancellationTokenSource();
        search = request;
        try
        {
            if (debounce)
                await Task.Delay(170, request.Token);
            request.Token.ThrowIfCancellationRequested();
            SetSearchProgress(true);
            var includeDisk = searchSession.UseFullDisk;
            var results = await Task.Run(() => searchSession.Find(query, includeDisk, request.Token), request.Token);
            if (!viewReady || request.IsCancellationRequested)
                return;
            hits = results.Hits;
            limitedResults = results.Limited;
            searching = false;
            RenderSearch();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(search, request))
            {
                search = null;
                SetSearchProgress(false);
            }
        }
    }

    private void SetSearchProgress(bool active)
    {
        SearchProgress.IsIndeterminate = active && SystemParameters.ClientAreaAnimation;
        SearchProgress.Visibility = Visible(active);
    }

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        filter = Enum.Parse<SearchFilter>(((Button)sender).Uid);
        RenderSearch();
    }

    private void RenderSearch()
    {
        var document = hits.Count(item => item.File.Kind == EntryKind.Document);
        var software = hits.Length - document;
        SearchResultStats.Text = Query.Length == 0 || searching ? "" : $"共 {hits.Length:N0} 项 · 文档 {document:N0} · 软件 {software:N0}";
        AllFilter.Tag = filter == SearchFilter.All ? "Active" : null;
        DocumentFilter.Tag = filter == SearchFilter.Document ? "Active" : null;
        SoftwareFilter.Tag = filter == SearchFilter.Software ? "Active" : null;
        var favoritePaths = data.Current.Favorites.Select(item => item.File.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<SearchRow>();
        if (filter == SearchFilter.All && DesktopSearchQuery.GetTerms(Query).Length > 1)
        {
            rows.AddRange(hits.Select(item => new SearchRow(null, item, favoritePaths.Contains(item.File.Path))));
        }
        else foreach (var kind in Enum.GetValues<EntryKind>())
        {
            if ((filter == SearchFilter.Document && kind != EntryKind.Document) ||
                (filter == SearchFilter.Software && kind != EntryKind.Software))
                continue;
            var group = hits.Where(item => item.File.Kind == kind).ToArray();
            if (group.Length == 0)
                continue;
            if (filter == SearchFilter.All)
                rows.Add(new SearchRow(kind == EntryKind.Document ? "文档" : "软件", null));
            rows.AddRange(group.Select(item => new SearchRow(null, item, favoritePaths.Contains(item.File.Path))));
        }

        if (SearchItems.ItemsSource is not List<SearchRow> oldRows || !oldRows.SequenceEqual(rows))
            SetFileItems(SearchItems, rows);
        var destination = data.Current.Folders.FirstOrDefault(item => item.Id == collectInto);
        CollectBanner.Visibility = Visible(destination is not null);
        CollectMessage.Text = destination is null ? "" : $"选择要加入「{destination.Name}」的项目";
        EmptyResults.Visibility = Visible(rows.Count == 0 && !searching);
        if (EmptyResults.Visibility == Visibility.Visible)
        {
            var query = Query;
            EmptyResultsTitle.Text = query.Length == 0 ? "搜索要收藏的项目" : $"没有找到「{query}」";
            EmptyResultsDetail.Text = query.Length == 0 ? "输入文档或软件名称，双击搜索结果即可收藏。" :
                hits.Length > 0 ? "当前分类没有匹配项，可以切换到「全部」。" :
                searchSession.Building ? "文件名索引正在更新，可以稍后重试。" : "试试缩短关键词或调整搜索范围。";
            SearchFullDiskButton.Visibility = Visible(query.Length > 0 && searchSession.FullDiskAvailable && !searchSession.UseFullDisk);
        }
        RenderStatus();
    }

    private void RenderStatus()
    {
        ClassificationProgress.Visibility = Visible(classificationAnalysisStatus is not null);
        StatusText.Visibility = Visible(!classificationReasoningActive);
        ClassificationReasoningPreview.Visibility = Visible(classificationReasoningActive);
        ClassificationReasoningHistory.Visibility = Visible(hasClassificationReasoningSession && !classificationReasoningActive);
        if (classificationReasoningActive)
        {
            var snippet = string.Join(" ", classificationReasoningTail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            ClassificationReasoningPreviewText.Text = snippet.Length > 0 ? $"DeepSeek · {snippet}" : classificationReasoningState;
        }
        StatusText.Text = classificationAnalysisStatus ?? feedback ?? (IsSearching && limitedResults && !searching
            ? "结果已达显示上限，可增加关键词缩小范围"
            : !searchSession.UseFullDisk && index.Status.Building ? "正在建立桌面文件名索引…" : "");
    }

    private void SearchFrameClick(object sender, MouseButtonEventArgs e) => SearchBox.Focus();

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleHotkeyRecordingKey(e))
            return;
        if (e.Key is Key.F or Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
                SearchBox.Focus();
            }
            else if (collectInto is not null)
            {
                Navigate(Page.Favorites, selectedFolder);
                SearchBox.Focus();
            }
            else if (ActiveFileList is { SelectedItems.Count: > 0 } list)
                list.UnselectAll();
            else if (pendingRunningEnd is not null)
                CancelRunningEnd();
            else if (page == Page.Home && desktopFolderPath.Count > 0)
                BackDesktopFolder();
            else if (page == Page.Downloads && downloadsFolderPath.Count > 0)
                BackDownloadsFolder();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            var previewPath = ActiveFileList?.SelectedItem switch
            {
                DesktopEntry de when !de.IsSystemLocation => de.Path,
                SearchHit sh when !sh.File.IsSystemLocation => sh.File.Path,
                FavoriteItem fi when !fi.File.IsSystemLocation => fi.File.Path,
                RecentItem ri when !ri.File.IsSystemLocation => ri.File.Path,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(previewPath))
            {
                QuickPreviewWindow.ToggleForPath(previewPath, RevealInExplorer);
                e.Handled = true;
                return;
            }
        }
        if (HandleFileActionKey(e))
            return;
        if (!IsSearching)
        {
            if (page == Page.Home && desktopFolderPath.Count > 0 && e.SystemKey == Key.Left &&
                Keyboard.Modifiers == ModifierKeys.Alt)
            {
                BackDesktopFolder();
                e.Handled = true;
            }
            else if (page == Page.Downloads && downloadsFolderPath.Count > 0 && e.SystemKey == Key.Left &&
                Keyboard.Modifiers == ModifierKeys.Alt)
            {
                BackDownloadsFolder();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.C && IsSearching)
        {
            var focusedHit = ((Keyboard.FocusedElement as ListBoxItem)?.DataContext as SearchRow)?.Hit
                ?? SelectedHit()
                ?? SearchItems.Items.OfType<SearchRow>().FirstOrDefault(row => !row.IsHeader)?.Hit;
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && focusedHit is not null)
            {
                CopyPath(focusedHit.File.Path);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && SearchBox.IsKeyboardFocused && SearchBox.SelectionLength == 0 &&
                focusedHit is { File: { IsSystemLocation: false } copyTarget } &&
                (File.Exists(copyTarget.Path) || Directory.Exists(copyTarget.Path)))
            {
                CopyPathsToClipboard([copyTarget.Path], cut: false);
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Down && SearchBox.IsKeyboardFocused)
        {
            var row = SearchItems.Items.OfType<SearchRow>().FirstOrDefault(item => !item.IsHeader);
            if (row is not null)
            {
                SearchItems.SelectedItem = row;
                SearchItems.ScrollIntoView(row);
                SearchItems.UpdateLayout();
                (SearchItems.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Enter && (SearchBox.IsKeyboardFocused || Keyboard.FocusedElement is ListBoxItem))
        {
            var focused = (Keyboard.FocusedElement as ListBoxItem)?.DataContext as SearchRow;
            var hit = focused?.Hit ?? SelectedHit() ?? SearchItems.Items.OfType<SearchRow>().FirstOrDefault(row => !row.IsHeader)?.Hit;
            if (hit is not null)
            {
                ActivateSearchHit(hit);
                e.Handled = true;
            }
        }
    }

    private SearchHit? SelectedHit() => (SearchItems.SelectedItem as SearchRow)?.Hit;

    private void OpenSearchHit(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source)
            return;
        if (FindAncestor<Button>(source) is not null)
            return;
        if (ItemsControl.ContainerFromElement(SearchItems, source) is ListBoxItem { DataContext: SearchRow { Hit: { } hit } })
        {
            ActivateSearchHit(hit);
            e.Handled = true;
        }
    }

    private void ActivateSearchHit(SearchHit hit)
    {
        if (collectInto is { } folder)
            AddFavorite(hit.File, folder);
        else
            OpenFile(hit.File);
    }

    private void SearchContextOpening(object sender, ContextMenuEventArgs e)
    {
        var hit = (SelectContextItem(SearchItems, e) as SearchRow)?.Hit;
        if (hit is null)
        {
            e.Handled = true;
            return;
        }
        var menu = SearchItems.ContextMenu;
        FillFileMenu(menu, hit.File);
        if (collectInto is { } folder)
            menu.Items.Insert(0, MenuAction("添加到此收藏夹", () => AddFavorite(hit.File, folder)));
        else
            AddFileActions(menu, SearchItems);
    }

    private void FavoriteSearchHit(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.DataContext is not SearchRow { Hit: { } hit })
            return;
        if (collectInto is { } folder)
        {
            AddFavorite(hit.File, folder);
            return;
        }
        var menu = new ContextMenu();
        AddFolderChoices(menu.Items, hit.File);
        OpenMenu(button, menu);
    }

    private void RevealSearchHit(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SearchRow { Hit: { } hit } })
            Reveal(hit.File);
    }

    private void OpenTile(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is Button button)
            e.Handled = OpenItem(button);
    }

    private void TileContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button { DataContext: Tile tile, ContextMenu: { } menu })
            FillTileMenu(menu, tile);
    }

    private void TileMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Tile tile } button)
            return;
        var menu = new ContextMenu();
        FillTileMenu(menu, tile);
        OpenMenu(button, menu);
    }

    private void FillTileMenu(ContextMenu menu, Tile tile)
    {
        if (tile.Folder is { } folder)
            FillFolderMenu(menu, folder);
        else if (tile.File is { } file)
            FillFileMenu(menu, file, tile.Favorite, page == Page.Home ? () => OpenContainingFolder(file.Path) : null);
    }

    private void FillFolderMenu(ContextMenu menu, FavoriteFolder folder)
    {
        menu.Items.Clear();
        menu.Items.Add(MenuAction("打开", () => Navigate(Page.Favorites, folder.Id)));
        menu.Items.Add(MenuAction(folder.Pinned ? "取消固定" : "固定到首页", () =>
            UpdateState(current => current with
            {
                Folders = current.Folders.Select(item => item.Id == folder.Id ? item with { Pinned = !item.Pinned } : item).ToArray()
            })));
        menu.Items.Add(MenuAction("重命名", () => EditFolder(folder)));
        var canRemove = !data.Current.Favorites.Any(item => item.FolderId == folder.Id);
        var remove = MenuAction("删除空收藏夹", () => RemoveEmptyFolder(folder));
        remove.IsEnabled = canRemove;
        menu.Items.Add(remove);
    }

    private void RemoveEmptyFolder(FavoriteFolder folder)
    {
        if (data.Current.Favorites.Any(item => item.FolderId == folder.Id))
            return;
        var dialog = new DeleteConfirmationDialog("删除空收藏夹？", "将从侧栏和收藏夹页面移除此收藏夹。",
            "删除收藏夹", [new(folder.Name, "收藏夹", "folder", folder.Name)]) { Owner = this };
        if (dialog.ShowDialog() != true || data.Current.Favorites.Any(item => item.FolderId == folder.Id))
            return;
        if (UpdateState(current => current with { Folders = current.Folders.Where(item => item.Id != folder.Id).ToArray() })
            && selectedFolder == folder.Id)
            Navigate(Page.Favorites);
    }

    private void FillFileMenu(ContextMenu menu, DesktopEntry file, FavoriteItem? favorite = null, Action? reveal = null)
    {
        menu.Items.Clear();
        menu.Items.Add(MenuAction("打开", () => OpenFile(file)));
        if (!file.IsSystemLocation)
        {
            var previewItem = MenuAction("快速预览", () => QuickPreviewWindow.ToggleForPath(file.Path, RevealInExplorer));
            previewItem.InputGestureText = "Space";
            menu.Items.Add(previewItem);
        }
        if (favorite is not null)
        {
            menu.Items.Add(MenuAction(favorite.Pinned ? "取消固定" : "固定到首页", () =>
                UpdateState(current => current with
                {
                    Favorites = current.Favorites.Select(item => UserDataStore.SamePath(item.File.Path, file.Path)
                        ? item with { Pinned = !item.Pinned } : item).ToArray()
                })));
            var move = new MenuItem { Header = "移动到…" };
            AddFolderChoices(move.Items, file, favorite.FolderId);
            menu.Items.Add(move);
            menu.Items.Add(MenuAction("取消收藏", () => RemoveFavorite(file)));
            if (!file.IsSystemLocation)
                menu.Items.Add(new Separator());
        }
        if (!file.IsSystemLocation)
        {
            menu.Items.Add(MenuAction("打开所在文件夹", reveal ?? (() => Reveal(file))));
            var copyPathItem = MenuAction("复制文件路径", () => CopyPath(file.Path));
            copyPathItem.InputGestureText = "Ctrl+Shift+C";
            menu.Items.Add(copyPathItem);
            if (favorite is not null && file.Kind == EntryKind.Software)
                menu.Items.Add(MenuAction("更新快捷方式路径…", () => RelocateSoftwareShortcutManually(file)));
        }
        if (favorite is null)
        {
            var choose = new MenuItem { Header = "收藏到…" };
            AddFolderChoices(choose.Items, file);
            menu.Items.Add(choose);
        }
    }

    private void FillQuickFavoriteMenu(ContextMenu menu, DesktopEntry file)
    {
        menu.Items.Clear();
        menu.Items.Add(MenuAction("打开", () =>
        {
            quickPanel?.Dismiss();
            OpenFile(file);
        }));
        if (!file.IsSystemLocation)
        {
            menu.Items.Add(MenuAction("打开所在文件夹", () =>
            {
                quickPanel?.Dismiss();
                Reveal(file);
            }));
            if (File.Exists(file.Path) || Directory.Exists(file.Path))
            {
                var copyItem = MenuAction("复制", () => CopyPathsToClipboard([file.Path], cut: false));
                copyItem.InputGestureText = "Ctrl+C";
                menu.Items.Add(copyItem);
            }
            var copyPathItem = MenuAction("复制文件路径", () => CopyPath(file.Path));
            copyPathItem.InputGestureText = "Ctrl+Shift+C";
            menu.Items.Add(copyPathItem);
            menu.Items.Add(new Separator());
        }
        var current = data.Current.Favorites.FirstOrDefault(item => UserDataStore.SamePath(item.File.Path, file.Path));
        var choose = new MenuItem { Header = current is null ? "收藏到…" : "移动到…" };
        AddFolderChoices(choose.Items, file, current?.FolderId, includeNewFolder: false);
        choose.IsEnabled = choose.Items.Count > 0;
        menu.Items.Add(choose);
        if (current is not null)
            menu.Items.Add(MenuAction("取消收藏", () =>
            {
                if (RemoveFavorite(file))
                    Notify("已取消收藏。");
            }));
    }

    private bool RemoveFavorite(DesktopEntry file) =>
        UpdateState(current => current with
        {
            Favorites = current.Favorites.Where(item => !UserDataStore.SamePath(item.File.Path, file.Path)).ToArray()
        });

    private void AddFolderChoices(ItemCollection menu, DesktopEntry file, Guid? skip = null, bool includeNewFolder = true)
    {
        var currentFolder = data.Current.Favorites.FirstOrDefault(item => UserDataStore.SamePath(item.File.Path, file.Path))?.FolderId;
        foreach (var folder in data.Current.Folders.Where(area => area.Id != skip))
        {
            var inFolder = folder.Id == currentFolder;
            var label = inFolder ? $"{folder.Name}（已收藏）" : currentFolder is not null && skip is null
                ? $"移到 {folder.Name}" : folder.Name;
            var action = MenuAction(label, () => AddFavorite(file, folder.Id));
            action.IsEnabled = !inFolder;
            menu.Add(action);
        }
        if (!includeNewFolder)
            return;
        if (menu.Count > 0)
            menu.Add(new Separator());
        menu.Add(MenuAction("新建收藏夹…", () => EditFolder(file: file)));
    }

    private void AddFavorite(DesktopEntry file, Guid folder, FavoriteFolder? createFolder = null)
    {
        var destination = createFolder ?? data.Current.Folders.FirstOrDefault(item => item.Id == folder);
        if (destination is null)
            return;
        var existed = data.Current.Favorites.Any(item => UserDataStore.SamePath(item.File.Path, file.Path));
        var saved = false;
        if (ChangeData(() => saved = data.AddToFolder(file, folder, createFolder)))
        {
            if (collectInto == folder)
                Navigate(Page.Favorites, folder);
            Notify(!saved ? $"已在「{destination.Name}」中" : existed
                ? $"已移到「{destination.Name}」" : $"已收藏到「{destination.Name}」");
        }
    }

    private void EditFolder(FavoriteFolder? folder = null, DesktopEntry? file = null)
    {
        var dialog = new FolderNameDialog(folder is null ? "新建收藏夹" : "重命名收藏夹",
            folder?.Name ?? "", candidate => data.Current.Folders.Any(item => item.Id != folder?.Id &&
                item.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
            return;

        var result = new FavoriteFolder(folder?.Id ?? Guid.NewGuid(), dialog.FolderName, folder?.Pinned ?? false);
        if (file is not null)
        {
            AddFavorite(file, result.Id, result);
            return;
        }
        if (UpdateState(current => current with
        {
            Folders = folder is null ? [.. current.Folders, result] :
                current.Folders.Select(item => item.Id == folder.Id ? result : item).ToArray()
        }))
            Navigate(Page.Favorites, result.Id);
    }

    private void OpenRecent(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is Button button)
            e.Handled = OpenItem(button);
    }

    private void OpenItemKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is Button button)
            e.Handled = OpenItem(button);
    }

    private bool OpenItem(Button button)
    {
        switch (button.DataContext)
        {
            case Tile { Folder: { } folder }: Navigate(Page.Favorites, folder.Id); return true;
            case Tile { File: { } file }: OpenFile(file); return true;
            case RecentView recent: OpenFile(recent.File); return true;
            default: return false;
        }
    }

    private void RecentContextOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button { DataContext: RecentView recent, ContextMenu: { } menu })
            return;

        FillFileMenu(menu, recent.File, reveal: () => OpenContainingFolder(recent.File.Path));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuAction("从最近打开中移除", () =>
        {
            if (ChangeData(() => data.RemoveRecent(recent.File.Path)))
                Notify("已从最近打开中移除。");
        }));
        if (CanManagePath(recent.File.Path) && (File.Exists(recent.File.Path) || Directory.Exists(recent.File.Path)))
        {
            var deleteFile = MenuAction("删除文件…", () => _ = DeleteRecentFileAsync(recent.File.Path));
            deleteFile.IsEnabled = !fileActionInProgress;
            menu.Items.Add(deleteFile);
        }
    }

    private async Task DeleteRecentFileAsync(string path)
    {
        await DeletePathsAsync([path]);
        if (!File.Exists(path) && !Directory.Exists(path) && viewReady)
            ChangeData(() => data.RemoveRecent(path));
    }

    private void OpenFile(DesktopEntry file) => _ = ReportOpenAsync(OpenFileAsync(file));

    private async Task ReportOpenAsync(Task<string?> operation)
    {
        if (await operation is { } message && viewReady)
            Notify(message);
    }

    private async Task<string?> OpenFileAsync(DesktopEntry file)
    {
        if (file.IsSystemLocation)
            return await OpenDesktopItemAsync(new DesktopSurfaceItem(file.DisplayName, file.Path, null, true, false), file: null);

        // 若原路径不存在，优先在桌面本体及所有桌面子文件夹中自动寻回（移动进子文件夹后仍可直接打开）
        if (!File.Exists(file.Path) && !Directory.Exists(file.Path))
        {
            var relocated = await Task.Run(() => AppShortcutResolver.TryRelocateOnDesktop(file, GetManagedLocation));
            if (relocated is not null && viewReady)
            {
                var oldPath = file.Path;
                file = relocated;
                if (ChangeData(() => data.ReplaceSoftwareShortcut(oldPath, relocated)))
                {
                    RenderSpotlightShortcutSettings();
                    spotlightWindow?.SyncShortcuts();
                }
            }
        }

        // 打开软件前自动检测是否已有新版/有效官方快捷方式，避免软件更新后仍启动旧版或报错
        if (file.Kind == EntryKind.Software)
        {
            var upgraded = await Task.Run(() => AppShortcutResolver.TryResolveUpgradedEntry(file, GetManagedLocation));
            if (upgraded is not null && viewReady)
            {
                var oldPath = file.Path;
                file = upgraded;
                if (ChangeData(() => data.ReplaceSoftwareShortcut(oldPath, upgraded)))
                {
                    RenderSpotlightShortcutSettings();
                    spotlightWindow?.SyncShortcuts();
                    Notify($"已自动切换「{upgraded.DisplayName}」至最新版本。");
                }
            }
        }

        if (!index.IsAvailable(file.Path) && !searchSession.CanOpenOutsideDesktop(file.Path))
            return "项目已移走，或当前无法访问。";
        return await OpenAvailableFileAsync(file);
    }

    private Task<string?> OpenAvailableFileAsync(DesktopEntry file, bool record = true)
    {
        if (DesktopSurface.IsShellLink(file.Path))
            return OpenDesktopItemAsync(new DesktopSurfaceItem(file.DisplayName, file.Path, file.Path, false, true), file);
        return LaunchFileAsync(file, record);
    }

    private async Task<string?> LaunchFileAsync(DesktopEntry file, bool record = true)
    {
        if (!openingFiles.Add(file.Path))
            return "正在处理上一次打开操作…";
        try
        {
            var running = WindowsAppActivation.CanIdentify(file)
                ? await Task.Run(() => WindowsAppActivation.Find(file)) : default;
            if (!viewReady)
                return null;
            var restored = running.Detected && running.Window != IntPtr.Zero && await WindowsAppActivation.RestoreAsync(running);
            if (!restored && viewReady)
            {
                var isDir = Directory.Exists(file.Path);
                Process.Start(new ProcessStartInfo(file.Path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = DesktopSurface.IsShellLink(file.Path)
                        ? string.Empty
                        : isDir ? file.Path : Path.GetDirectoryName(file.Path)
                })?.Dispose();
            }
            if (record && viewReady)
                ChangeData(() => data.RecordOpen(file));
            return null;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or COMException)
        {
            if (DesktopSurface.IsShellLink(file.Path) &&
                error is Win32Exception { NativeErrorCode: 2 or 3 } or FileNotFoundException or DirectoryNotFoundException)
                return "快捷方式指向的目标已失效（原程序可能已更新或卸载）。";
            return "打开失败。请确认文件关联和访问权限。";
        }
        finally { openingFiles.Remove(file.Path); }
    }

    private void Reveal(DesktopEntry file)
    {
        if (!index.IsAvailable(file.Path) && !searchSession.CanOpenOutsideDesktop(file.Path))
        {
            if (AppShortcutResolver.TryRelocateOnDesktop(file, GetManagedLocation) is { } relocated)
            {
                var oldPath = file.Path;
                file = relocated;
                if (ChangeData(() => data.ReplaceSoftwareShortcut(oldPath, relocated)))
                {
                    RenderSpotlightShortcutSettings();
                    spotlightWindow?.SyncShortcuts();
                }
            }
            if (!index.IsAvailable(file.Path) && !searchSession.CanOpenOutsideDesktop(file.Path))
            {
                Notify("项目已移走，或当前无法访问。");
                return;
            }
        }
        RevealPath(file.Path);
    }

    private void RevealPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            Notify("项目已移走，或当前无法访问。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            Notify("无法打开所在文件夹。");
        }
    }

    private void CopyPath(string path, string confirmation = "已复制文件路径")
    {
        try
        {
            Clipboard.SetText(path);
            Notify(confirmation);
        }
        catch (ExternalException) { Notify("剪贴板暂时无法访问。"); }
    }

    private bool UpdateState(Func<UserData, UserData> change, bool refreshFileViews = true) =>
        ChangeData(() => data.Commit(change(data.Current)), refreshFileViews);

    private bool ChangeData(Action save, bool refreshFileViews = true)
    {
        var previous = data.Current;
        try { save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify("无法保存更改，请检查本机存储权限。");
            return false;
        }
        if (refreshFileViews && !ReferenceEquals(previous, data.Current))
        {
            // 只重绘真正变了的部分：RecordOpen 只改 Recent，没必要把侧栏、收藏夹整块重建一遍。
            var foldersChanged = !ReferenceEquals(previous.Folders, data.Current.Folders);
            var favoritesChanged = !ReferenceEquals(previous.Favorites, data.Current.Favorites);
            var recentChanged = !ReferenceEquals(previous.Recent, data.Current.Recent);
            var shortcutsChanged = !ReferenceEquals(previous.SpotlightShortcuts, data.Current.SpotlightShortcuts);
            if (foldersChanged)
                RenderNavigation();
            if (foldersChanged || favoritesChanged)
            {
                RenderHome();
                RenderFavorites();
            }
            if (recentChanged)
            {
                RenderHome();
                if (page == Page.Recent)
                    RenderRecent();
            }
            if (shortcutsChanged)
            {
                RenderSpotlightShortcutSettings();
                spotlightWindow?.SyncShortcuts();
            }
            if (IsSearching)
                RenderSearch();
            quickPanel?.RefreshData();
        }
        return true;
    }

    private void Notify(string message)
    {
        feedback = message;
        quickPanel?.ShowFeedback(message);
        feedbackTimer.Stop();
        feedbackTimer.Start();
        RenderStatus();
    }

    private static MenuItem MenuAction(string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        return item;
    }

    private static void OpenMenu(Button button, ContextMenu menu)
    {
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
                return match;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static string TimeLabel(DateTimeOffset time)
    {
        var date = time.LocalDateTime.Date;
        return date == DateTime.Today ? "今天" : date == DateTime.Today.AddDays(-1) ? "昨天" : date.ToString("yyyy-MM-dd");
    }

    private sealed record SearchRow(string? Group, SearchHit? Hit, bool IsFavorite = false)
    {
        public bool IsHeader => Group is not null;
        public Visibility GroupVisibility => Visible(IsHeader);
        public Visibility HitVisibility => Visible(Hit is not null);
        public MatchText? Title => Hit?.Title;
        public string? AccessibleName => Group ?? (Hit is { } hit
            ? hit.File.DisplayName + (IsFavorite ? "，已收藏" : "")
            : null);
        public string FavoriteHint => IsFavorite ? "已收藏，点击查看收藏位置" : "收藏到…";
    }

    private sealed record Tile(string Title, string Detail, FavoriteFolder? Folder, FavoriteItem? Favorite)
    {
        public DesktopEntry? File => Favorite?.File;
        public bool IsFolder => Folder is not null;
        public string ToolTip => File is { IsSystemLocation: false } file ? file.Path : Title;
        public static Tile ForFile(FavoriteItem item) => new(
            Path.GetFileNameWithoutExtension(item.File.Name), item.File.FileType, null, item);
        public static Tile ForFolder(FavoriteFolder folder, int count) =>
            new(folder.Name, $"{count} 个收藏", folder, null);
    }

    private sealed record RecentView(DesktopEntry File, string When);
    private sealed record RecentGroup(string Label, RecentView[] Items);
}
