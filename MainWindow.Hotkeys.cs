using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class MainWindow
{
    private const int SpotlightHotkeyId = 1;
    private const int MainWindowHotkeyId = 2;
    private const int ScreenshotHotkeyId = 3;
    private const int TogglePinsHotkeyId = 4;
    private const int ClipboardHotkeyId = 5;
    private const string DefaultSpotlightHotkey = "Alt+Space";
    private const string DefaultMainWindowHotkey = "Alt+Q";
    private const string DefaultScreenshotHotkey = "Alt+A";
    private const string DefaultTogglePinsHotkey = "Shift+F3";
    private const string DefaultClipboardHotkey = "Alt+V";

    private GlobalHotkeys? globalHotkeys;
    private SpotlightSearchWindow? spotlightWindow;
    private ClipboardHistoryStore? clipboardHistoryStore;
    private ClipboardHistoryWindow? clipboardHistoryWindow;
    private DispatcherTimer? backgroundTrimTimer;
    private int? recordingHotkeyId;
    private bool forceExit;

    private void InitializeBackgroundMemoryTrim()
    {
        backgroundTrimTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        backgroundTrimTimer.Tick += (_, _) =>
        {
            backgroundTrimTimer.Stop();
            var inactive = !IsVisible || WindowState == WindowState.Minimized;
            if (!viewReady || !inactive || quickPanel?.IsVisible == true || spotlightWindow?.IsVisible == true)
                return;
            _ = Task.Run(TrimBackgroundMemory);
        };
        IsVisibleChanged += (_, _) => ScheduleBackgroundTrimCheck();
        StateChanged += (_, _) => ScheduleBackgroundTrimCheck();
    }

    private void ScheduleBackgroundTrimCheck()
    {
        if (!viewReady || backgroundTrimTimer is null)
            return;
        if (!IsVisible)
        {
            backgroundTrimTimer.Interval = TimeSpan.FromSeconds(3);
            backgroundTrimTimer.Stop();
            backgroundTrimTimer.Start();
        }
        else if (WindowState == WindowState.Minimized)
        {
            backgroundTrimTimer.Interval = TimeSpan.FromSeconds(6);
            backgroundTrimTimer.Stop();
            backgroundTrimTimer.Start();
        }
        else
        {
            backgroundTrimTimer.Stop();
        }
    }

    private void TrimBackgroundMemory()
    {
        try
        {
            index.TrimMemory();
            diskIndex?.TrimMemory();
            downloadsIndex?.TrimMemory();
            EntryIcon.TrimCache();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);

    private bool HasActiveGlobalHotkey => globalHotkeys?.HasAny == true;

    internal void RequestExit()
    {
        forceExit = true;
        try { Close(); }
        finally { forceExit = false; }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            globalHotkeys = new GlobalHotkeys(source);
            globalHotkeys.Pressed += OnGlobalHotkeyPressed;
            ApplyConfiguredHotkeys(notifyConflicts: false);

            clipboardHistoryStore ??= new ClipboardHistoryStore();
            clipboardHistoryStore.Attach(source);
            Closed += (_, _) =>
            {
                clipboardHistoryStore?.Dispose();
                clipboardHistoryWindow?.ForceClose();
            };
        }
        RenderHotkeySettings();
        if (UpdateFeedUrlInput is not null)
            UpdateFeedUrlInput.Text = data.Current.UpdateFeedUrl ?? "";
    }

    private void OnGlobalHotkeyPressed(int id)
    {
        if (!viewReady || recordingHotkeyId is not null)
            return;
        if (id == SpotlightHotkeyId)
            ToggleSpotlightSearch();
        else if (id == MainWindowHotkeyId)
            ToggleMainWindowFromHotkey();
        else if (id == ScreenshotHotkeyId)
            StartScreenshotFromAnywhere();
        else if (id == TogglePinsHotkeyId)
            ToggleAllPinnedScreenshotsVisibility();
        else if (id == ClipboardHotkeyId)
            ToggleClipboardHistoryFromAnywhere();
    }

    internal void ToggleClipboardHistoryFromAnywhere()
    {
        clipboardHistoryStore ??= new ClipboardHistoryStore();
        clipboardHistoryWindow ??= new ClipboardHistoryWindow(clipboardHistoryStore, Notify);
        clipboardHistoryWindow.ToggleNearCursor();
    }

    private void ToggleSpotlightSearch()
    {
        quickPanel?.Dismiss();
        GetSpotlightWindow().Toggle();
    }

    private void OpenFolderSpotlight(ExplorerFolder folder, ExplorerDropHighlight? highlight)
    {
        quickPanel?.Dismiss();
        GetSpotlightWindow().Present(folder, highlight);
    }

    private SpotlightSearchWindow GetSpotlightWindow() =>
        spotlightWindow ??= new SpotlightSearchWindow(
            searchSession,
            data,
            OpenSpotlightEntryAsync,
            OpenFolderSearchEntryAsync,
            RevealInExplorer,
            OpenMainFromBall,
            SetSearchScope,
            SetDownloadsSearch,
            FillSpotlightFileMenu,
            FillSpotlightDockMenu,
            ToggleRecordingFromAnywhere,
            () => IsScreenRecording,
            GetConfiguredDeepSeek,
            SpotlightCommandEngine.BuildSystemCommands(
                StartScreenshotFromAnywhere,
                ToggleRecordingFromAnywhere,
                ToggleClipboardHistoryFromAnywhere,
                OpenScreenshotHistoryWindow,
                () => _ = CheckForUpdatesInteractiveAsync()));
    private async Task<string?> OpenFolderSearchEntryAsync(DesktopEntry entry)
    {
        var isFolder = entry.FileType == "文件夹";
        var exists = await Task.Run(() => isFolder ? Directory.Exists(entry.Path) : File.Exists(entry.Path));
        if (!viewReady)
            return null;
        return exists ? await OpenAvailableFileAsync(entry, record: !isFolder) : "项目已移走，或当前无法访问。";
    }

    private Task<string?> OpenSpotlightEntryAsync(DesktopEntry entry)
    {
        if (!entry.IsSystemLocation)
            return OpenFileAsync(entry);

        try
        {
            WindowsDesktopView.OpenNamespaceItem(entry.Path);
            return Task.FromResult<string?>(null);
        }
        catch (Exception error) when (error is Win32Exception or COMException)
        {
            return Task.FromResult<string?>($"无法在资源管理器中打开「{entry.DisplayName}」。");
        }
    }

    private void FillSpotlightDockMenu(ContextMenu menu, DesktopEntry entry)
    {
        menu.Items.Clear();
        menu.Items.Add(MenuAction(entry.IsSystemLocation ? "在资源管理器中打开" : "打开", async () =>
        {
            var error = await OpenSpotlightEntryAsync(entry);
            if (error is null)
                spotlightWindow?.Dismiss();
            else
                spotlightWindow?.ShowStatusMessage(error);
        }));
        if (!entry.IsSystemLocation)
        {
            menu.Items.Add(MenuAction("结束运行", () => _ = EndAppForSpotlightShortcutAsync(entry)));
            menu.Items.Add(MenuAction("打开所在文件夹", () =>
            {
                spotlightWindow?.Dismiss();
                RevealInExplorer(entry.Path);
            }));
            if (entry.Kind == EntryKind.Software)
                menu.Items.Add(MenuAction("更新快捷方式路径…", () =>
                {
                    spotlightWindow?.Dismiss();
                    RelocateSoftwareShortcutManually(entry);
                }));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuAction("从快捷条移除", () => RemoveSpotlightShortcut(entry.Path)));
    }

    private async Task EndAppForSpotlightShortcutAsync(DesktopEntry entry)
    {
        var target = await Task.Run(() => FindRunningAppForPath(entry.Path));
        if (target is null)
        {
            var msg = $"「{entry.DisplayName}」当前未在运行。";
            Notify(msg);
            spotlightWindow?.ShowStatusMessage(msg);
            return;
        }
        var result = await Task.Run(() => RunningApps.EndAsync(target));
        var feedbackMsg = result switch
        {
            EndRunningAppResult.Exited => $"已结束 {target.Name}",
            EndRunningAppResult.AccessDenied => "权限不足，无法结束该软件",
            EndRunningAppResult.Unavailable => "进程已变化，请重试",
            _ => $"无法结束 {target.Name}"
        };
        Notify(feedbackMsg);
        spotlightWindow?.ShowStatusMessage(feedbackMsg);
        if (CanRefreshRunningApps)
            await RefreshRunningAppsAsync();
    }

    private static RunningApp? FindRunningAppForPath(string shortcutOrExePath)
    {
        var running = RunningApps.Enumerate();

        // 0. 优先通过 WindowsAppActivation 精确解析（支持 UWP/MSIX AUMID、Squirrel 启动器及真实窗口 PID）
        var probeEntry = new DesktopEntry(
            shortcutOrExePath,
            System.IO.Path.GetFileName(shortcutOrExePath),
            System.IO.Path.GetDirectoryName(shortcutOrExePath) ?? "",
            DesktopSurface.IsShellLink(shortcutOrExePath) ? "快捷方式" : "可执行程序",
            EntryKind.Software);
        if (WindowsAppActivation.CanIdentify(probeEntry))
        {
            var activated = WindowsAppActivation.Find(probeEntry);
            if (activated.Detected && activated.ProcessId > 0)
            {
                var byPid = running.FirstOrDefault(app => app.Pid == (int)activated.ProcessId);
                if (byPid is not null)
                    return byPid;
            }
        }

        var resolvedPath = DesktopSurface.IsShellLink(shortcutOrExePath)
            ? ResolveShortcutTargetPath(shortcutOrExePath) ?? shortcutOrExePath
            : shortcutOrExePath;
        var targetFileName = System.IO.Path.GetFileNameWithoutExtension(resolvedPath);
        var linkName = System.IO.Path.GetFileNameWithoutExtension(shortcutOrExePath);

        // 若目标是指向 explorer.exe 或 C:\Windows 系统目录的通用宿主/UWP 包装快捷方式，禁止误匹配资源管理器或系统进程
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var resolvedDir = System.IO.Path.GetDirectoryName(resolvedPath);
        var isGenericWindowsHost = targetFileName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(resolvedDir) && !string.IsNullOrEmpty(windowsDir) &&
                resolvedDir.Equals(windowsDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        if (!isGenericWindowsHost)
        {
            // 1. 精确路径匹配
            var exact = running.FirstOrDefault(app =>
                !string.IsNullOrEmpty(app.Path) &&
                app.Path.Equals(resolvedPath, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;

            // 2. 同目录或进程名匹配（适配 Electron/微信/更新器启动壳）
            var byExeName = running.FirstOrDefault(app =>
                !string.IsNullOrEmpty(app.Path) &&
                System.IO.Path.GetFileNameWithoutExtension(app.Path).Equals(targetFileName, StringComparison.OrdinalIgnoreCase));
            if (byExeName is not null)
                return byExeName;
        }

        return running.FirstOrDefault(app =>
            app.Name.Equals(linkName, StringComparison.OrdinalIgnoreCase) ||
            (!isGenericWindowsHost && !string.IsNullOrEmpty(resolvedDir) && !string.IsNullOrEmpty(app.Path) &&
             app.Path.StartsWith(resolvedDir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ResolveShortcutTargetPath(string lnkPath)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return null;
            shell = Activator.CreateInstance(shellType);
            shortcut = ((dynamic)shell!).CreateShortcut(lnkPath);
            string target = ((dynamic)shortcut!).TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
                Marshal.ReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.ReleaseComObject(shell);
        }
    }

    private void FillSpotlightFileMenu(ContextMenu menu, DesktopEntry file)
    {
        var favorite = data.Current.Favorites.FirstOrDefault(entry => UserDataStore.SamePath(entry.File.Path, file.Path));
        FillFileMenu(menu, file, favorite, () =>
        {
            spotlightWindow?.Dismiss();
            RevealInExplorer(file.Path);
        });

        // Wrap "打开" so Spotlight dismisses cleanly when opening via context menu.
        if (menu.Items.Count > 0 && menu.Items[0] is MenuItem openItem)
        {
            menu.Items.RemoveAt(0);
            menu.Items.Insert(0, MenuAction("打开", () =>
            {
                spotlightWindow?.Dismiss();
                _ = ReportOpenAsync(OpenSpotlightEntryAsync(file));
            }));
        }

        AddSinglePathFileActions(
            menu,
            file.Path,
            runModal: action =>
            {
                if (spotlightWindow is { IsVisible: true } spot)
                    spot.RunModalAware(action);
                else
                    action();
            },
            runModalAsync: action =>
            {
                if (spotlightWindow is { IsVisible: true } spot)
                    return spot.RunModalAwareAsync(action);
                return action();
            },
            onMutated: () => spotlightWindow?.RestartSearch());
    }

    private void ToggleMainWindowFromHotkey()
    {
        spotlightWindow?.Dismiss();
        if (IsVisible && WindowState != WindowState.Minimized && IsActive)
            Hide();
        else
            BringForward();
    }

    private string EffectiveSpotlightHotkeyRaw => data.Current.SpotlightHotkey ?? DefaultSpotlightHotkey;
    private string EffectiveMainWindowHotkeyRaw => data.Current.MainWindowHotkey ?? DefaultMainWindowHotkey;
    private string EffectiveScreenshotHotkeyRaw => data.Current.ScreenshotHotkey ?? DefaultScreenshotHotkey;
    private string EffectiveTogglePinsHotkeyRaw => data.Current.TogglePinsHotkey ?? DefaultTogglePinsHotkey;
    private string EffectiveClipboardHotkeyRaw => data.Current.ClipboardHotkey ?? DefaultClipboardHotkey;

    private string GetEffectiveHotkeyRaw(int id) => id switch
    {
        SpotlightHotkeyId => EffectiveSpotlightHotkeyRaw,
        MainWindowHotkeyId => EffectiveMainWindowHotkeyRaw,
        ScreenshotHotkeyId => EffectiveScreenshotHotkeyRaw,
        TogglePinsHotkeyId => EffectiveTogglePinsHotkeyRaw,
        ClipboardHotkeyId => EffectiveClipboardHotkeyRaw,
        _ => ""
    };

    private void ApplyConfiguredHotkeys(bool notifyConflicts)
    {
        if (globalHotkeys is null)
            return;
        globalHotkeys.UnregisterAll();

        var conflicts = new List<string>();
        if (HotkeyBinding.TryParse(EffectiveSpotlightHotkeyRaw, out var spot) &&
            !globalHotkeys.Register(SpotlightHotkeyId, spot))
            conflicts.Add($"极速搜索框（{spot.ToDisplayString()}）");

        if (HotkeyBinding.TryParse(EffectiveMainWindowHotkeyRaw, out var main) &&
            !globalHotkeys.Register(MainWindowHotkeyId, main))
            conflicts.Add($"主窗口（{main.ToDisplayString()}）");

        if (HotkeyBinding.TryParse(EffectiveScreenshotHotkeyRaw, out var shot) &&
            !globalHotkeys.Register(ScreenshotHotkeyId, shot))
            conflicts.Add($"智能截图（{shot.ToDisplayString()}）");

        if (HotkeyBinding.TryParse(EffectiveTogglePinsHotkeyRaw, out var togglePins) &&
            !globalHotkeys.Register(TogglePinsHotkeyId, togglePins))
            conflicts.Add($"隐藏/恢复贴图（{togglePins.ToDisplayString()}）");

        if (HotkeyBinding.TryParse(EffectiveClipboardHotkeyRaw, out var clipKey) &&
            !globalHotkeys.Register(ClipboardHotkeyId, clipKey))
            conflicts.Add($"剪贴板历史（{clipKey.ToDisplayString()}）");

        if (HotkeyConflictText is not null)
        {
            HotkeyConflictText.Text = conflicts.Count == 0
                ? ""
                : $"以下快捷键已被其他程序占用：{string.Join("、", conflicts)}，请点击重新录制。";
            HotkeyConflictText.Visibility = Visible(conflicts.Count > 0);
        }

        if (notifyConflicts && conflicts.Count > 0)
            Notify($"快捷键冲突：{string.Join("、", conflicts)}");
    }

    private void RenderHotkeySettings()
    {
        UpdateHotkeyButton(SpotlightHotkeyButton, SpotlightHotkeyId, EffectiveSpotlightHotkeyRaw);
        UpdateHotkeyButton(MainWindowHotkeyButton, MainWindowHotkeyId, EffectiveMainWindowHotkeyRaw);
        UpdateHotkeyButton(ScreenshotHotkeyButton, ScreenshotHotkeyId, EffectiveScreenshotHotkeyRaw);
        UpdateHotkeyButton(TogglePinsHotkeyButton, TogglePinsHotkeyId, EffectiveTogglePinsHotkeyRaw);
        UpdateHotkeyButton(ClipboardHotkeyButton, ClipboardHotkeyId, EffectiveClipboardHotkeyRaw);
        ClearSpotlightHotkeyButton.IsEnabled = !string.IsNullOrWhiteSpace(EffectiveSpotlightHotkeyRaw);
        ClearMainWindowHotkeyButton.IsEnabled = !string.IsNullOrWhiteSpace(EffectiveMainWindowHotkeyRaw);
        ClearScreenshotHotkeyButton.IsEnabled = !string.IsNullOrWhiteSpace(EffectiveScreenshotHotkeyRaw);
        ClearTogglePinsHotkeyButton.IsEnabled = !string.IsNullOrWhiteSpace(EffectiveTogglePinsHotkeyRaw);
        ClearClipboardHotkeyButton.IsEnabled = !string.IsNullOrWhiteSpace(EffectiveClipboardHotkeyRaw);
    }

    private void UpdateHotkeyButton(Button button, int id, string raw)
    {
        if (recordingHotkeyId == id)
        {
            button.Content = "请按下组合键…";
            button.Tag = "Active";
            return;
        }
        button.Tag = null;
        button.Content = HotkeyBinding.TryParse(raw, out var binding) ? binding.ToDisplayString() : "未设置";
    }

    private void BeginRecordSpotlightHotkey(object sender, RoutedEventArgs e) => BeginRecordHotkey(SpotlightHotkeyId, SpotlightHotkeyButton);
    private void BeginRecordMainWindowHotkey(object sender, RoutedEventArgs e) => BeginRecordHotkey(MainWindowHotkeyId, MainWindowHotkeyButton);
    private void BeginRecordScreenshotHotkey(object sender, RoutedEventArgs e) => BeginRecordHotkey(ScreenshotHotkeyId, ScreenshotHotkeyButton);
    private void BeginRecordTogglePinsHotkey(object sender, RoutedEventArgs e) => BeginRecordHotkey(TogglePinsHotkeyId, TogglePinsHotkeyButton);
    private void BeginRecordClipboardHotkey(object sender, RoutedEventArgs e) => BeginRecordHotkey(ClipboardHotkeyId, ClipboardHotkeyButton);

    private void BeginRecordHotkey(int id, Button button)
    {
        if (recordingHotkeyId == id)
        {
            CancelRecordHotkey();
            return;
        }
        recordingHotkeyId = id;
        globalHotkeys?.UnregisterAll();
        RenderHotkeySettings();
        button.Focus();
    }

    private void CancelRecordHotkey()
    {
        if (recordingHotkeyId is null)
            return;
        recordingHotkeyId = null;
        ApplyConfiguredHotkeys(notifyConflicts: false);
        RenderHotkeySettings();
        if (UpdateFeedUrlInput is not null)
            UpdateFeedUrlInput.Text = data.Current.UpdateFeedUrl ?? "";
    }

    private bool HandleHotkeyRecordingKey(KeyEventArgs e)
    {
        if (recordingHotkeyId is not { } id)
            return false;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            CancelRecordHotkey();
            e.Handled = true;
            return true;
        }
        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            SaveHotkey(id, "");
            e.Handled = true;
            return true;
        }

        var modifiers = Keyboard.Modifiers;
        if (!HotkeyBinding.IsValid(modifiers, key))
        {
            e.Handled = true;
            return true;
        }

        var binding = new HotkeyBinding(modifiers, key);
        int[] allIds = [SpotlightHotkeyId, MainWindowHotkeyId, ScreenshotHotkeyId, TogglePinsHotkeyId, ClipboardHotkeyId];
        foreach (var otherId in allIds)
        {
            if (otherId == id)
                continue;
            if (HotkeyBinding.TryParse(GetEffectiveHotkeyRaw(otherId), out var other) && other == binding)
            {
                Notify("该快捷键已被另一项功能使用，请换一个组合。");
                e.Handled = true;
                return true;
            }
        }

        if (globalHotkeys is not null && !globalHotkeys.Register(id, binding))
        {
            Notify($"快捷键 {binding.ToDisplayString()} 已被其他程序占用，请换一个组合。");
            CancelRecordHotkey();
            e.Handled = true;
            return true;
        }

        SaveHotkey(id, binding.ToStorageString());
        Notify($"已设置快捷键：{binding.ToDisplayString()}");
        e.Handled = true;
        return true;
    }

    private void SaveHotkey(int id, string storageValue)
    {
        recordingHotkeyId = null;
        UpdateState(current => id switch
        {
            SpotlightHotkeyId => current with { SpotlightHotkey = storageValue },
            MainWindowHotkeyId => current with { MainWindowHotkey = storageValue },
            ScreenshotHotkeyId => current with { ScreenshotHotkey = storageValue },
            TogglePinsHotkeyId => current with { TogglePinsHotkey = storageValue },
            ClipboardHotkeyId => current with { ClipboardHotkey = storageValue },
            _ => current
        }, refreshFileViews: false);
        ApplyConfiguredHotkeys(notifyConflicts: true);
        RenderHotkeySettings();
        if (UpdateFeedUrlInput is not null)
            UpdateFeedUrlInput.Text = data.Current.UpdateFeedUrl ?? "";
    }

    private void ClearSpotlightHotkeyClick(object sender, RoutedEventArgs e)
    {
        SaveHotkey(SpotlightHotkeyId, "");
        Notify("已清除极速搜索框快捷键。");
    }

    private void ClearMainWindowHotkeyClick(object sender, RoutedEventArgs e)
    {
        SaveHotkey(MainWindowHotkeyId, "");
        Notify("已清除主窗口快捷键。");
    }

    private void ClearScreenshotHotkeyClick(object sender, RoutedEventArgs e)
    {
        SaveHotkey(ScreenshotHotkeyId, "");
        Notify("已清除智能截图快捷键。");
    }

    private void ClearTogglePinsHotkeyClick(object sender, RoutedEventArgs e)
    {
        SaveHotkey(TogglePinsHotkeyId, "");
        Notify("已清除隐藏/恢复贴图快捷键。");
    }

    private void ClearClipboardHotkeyClick(object sender, RoutedEventArgs e)
    {
        SaveHotkey(ClipboardHotkeyId, "");
        Notify("已清除剪贴板历史快捷键。");
    }

    private void OpenClipboardHistoryClick(object sender, RoutedEventArgs e) => ToggleClipboardHistoryFromAnywhere();

    private bool storageOptimizing;

    private static string FormatStorageSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        var mb = bytes / (1024.0 * 1024.0);
        if (mb < 1024.0)
            return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }

    private static long MeasureIndexStorageBytes(string appData)
    {
        if (!Directory.Exists(appData))
            return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(appData))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".db-journal", StringComparison.OrdinalIgnoreCase))
                {
                    try { total += new FileInfo(file).Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return total;
    }

    private void RenderStorageOptimizeSummary()
    {
        if (StorageOptimizeStatusText is null || storageOptimizing)
            return;
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch");
        var diskBytes = MeasureIndexStorageBytes(appData);
        var memBytes = Process.GetCurrentProcess().WorkingSet64;
        StorageOptimizeStatusText.Text =
            $"当前索引占用：{FormatStorageSize(diskBytes)} · 程序内存：{FormatStorageSize(memBytes)}（清理旧索引残留、压缩数据库并释放缓存，收藏夹与配置安全保留）";
    }

    private async void OptimizeStorageClick(object sender, RoutedEventArgs e)
    {
        if (storageOptimizing)
            return;
        storageOptimizing = true;
        if (OptimizeStorageButton is not null)
            OptimizeStorageButton.IsEnabled = false;
        if (StorageOptimizeStatusText is not null)
            StorageOptimizeStatusText.Text = "正在清理旧版索引、压缩数据库与释放内存…";

        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch");
        var beforeDisk = MeasureIndexStorageBytes(appData);
        var beforeMem = Process.GetCurrentProcess().WorkingSet64;

        try
        {
            await Task.Run(async () =>
            {
                App.CleanLegacyStorage(appData);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await Task.WhenAll(
                    index.OptimizeStorageAsync(timeout.Token),
                    diskIndex?.OptimizeStorageAsync(timeout.Token) ?? Task.CompletedTask,
                    downloadsIndex?.OptimizeStorageAsync(timeout.Token) ?? Task.CompletedTask
                ).ConfigureAwait(false);

                ScreenshotOcr.UnloadCachedEngine();
                EntryIcon.TrimCache(forceClear: true);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
            });

            if (!viewReady)
                return;

            var afterDisk = MeasureIndexStorageBytes(appData);
            var afterMem = Process.GetCurrentProcess().WorkingSet64;
            var freedDisk = Math.Max(0L, beforeDisk - afterDisk);
            var freedMem = Math.Max(0L, beforeMem - afterMem);

            var summary = freedDisk > 0
                ? $"优化完成：已释放 {FormatStorageSize(freedDisk)} 磁盘空间，当前索引 {FormatStorageSize(afterDisk)} · 内存 {FormatStorageSize(afterMem)}。"
                : freedMem > 1024 * 1024
                    ? $"优化完成：索引已保持精简（{FormatStorageSize(afterDisk)}），内存已释放 {FormatStorageSize(freedMem)}（当前 {FormatStorageSize(afterMem)}）。"
                    : $"优化完成：当前索引 {FormatStorageSize(afterDisk)} · 内存 {FormatStorageSize(afterMem)}，已处于精简状态。";

            if (StorageOptimizeStatusText is not null)
                StorageOptimizeStatusText.Text = summary;
            Notify(summary);
        }
        catch (Exception error)
        {
            if (StorageOptimizeStatusText is not null)
                StorageOptimizeStatusText.Text = $"优化未全部完成：{error.Message}";
            Notify("优化过程遇到异常，请稍后重试。");
        }
        finally
        {
            storageOptimizing = false;
            if (OptimizeStorageButton is not null)
                OptimizeStorageButton.IsEnabled = true;
        }
    }

    private void SaveUpdateFeedClick(object sender, RoutedEventArgs e)
    {
        var url = UpdateFeedUrlInput.Text.Trim();
        UpdateState(current => current with { UpdateFeedUrl = url }, refreshFileViews: false);
        UpdateStatusText.Text = string.IsNullOrWhiteSpace(url) ? "已清空更新清单地址。" : "已保存更新清单地址。";
        Notify("已保存更新源地址。");
    }

    private void CheckUpdateClick(object sender, RoutedEventArgs e) => _ = CheckForUpdatesInteractiveAsync();

    internal async Task CheckForUpdatesInteractiveAsync()
    {
        var feedUrl = !string.IsNullOrWhiteSpace(UpdateFeedUrlInput?.Text)
            ? UpdateFeedUrlInput.Text.Trim()
            : data.Current.UpdateFeedUrl;
        if (UpdateStatusText is not null)
            UpdateStatusText.Text = "正在检查更新…";
        if (CheckUpdateButton is not null)
            CheckUpdateButton.IsEnabled = false;
        try
        {
            var (ok, update, msg) = await UpdateChecker.CheckAsync(feedUrl);
            if (UpdateStatusText is not null)
                UpdateStatusText.Text = msg;
            if (!ok || update is null)
            {
                Notify(msg);
                return;
            }

            var notes = string.IsNullOrWhiteSpace(update.ReleaseNotes)
                ? ""
                : $"\n\n更新内容：\n{(update.ReleaseNotes.Length > 360 ? update.ReleaseNotes[..360] + "…" : update.ReleaseNotes)}";
            var answer = MessageBox.Show(
                $"发现新版本 DesktopQuery v{update.VersionText}（当前 v{UpdateChecker.CurrentVersionText}）{notes}\n\n是否立即下载并静默覆盖升级？（所有收藏与设置自动保留）",
                "发现新版本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes)
                return;

            if (UpdateStatusText is not null)
                UpdateStatusText.Text = $"正在下载 v{update.VersionText} 安装包…";
            var (dlOk, dlMsg) = await UpdateChecker.DownloadAndLaunchSilentInstallerAsync(update);
            if (UpdateStatusText is not null)
                UpdateStatusText.Text = dlMsg;
            Notify(dlMsg);
            if (dlOk)
                RequestExit();
        }
        finally
        {
            if (CheckUpdateButton is not null)
                CheckUpdateButton.IsEnabled = true;
        }
    }

    private void OpenScreenshotHistoryClick(object sender, RoutedEventArgs e) => OpenScreenshotHistoryWindow();

    private void TrySpotlightClick(object sender, RoutedEventArgs e) => ToggleSpotlightSearch();

    private void ExitAppClick(object sender, RoutedEventArgs e) => RequestExit();

    private void RenderSpotlightShortcutSettings()
    {
        SpotlightSelectedShortcuts.Children.Clear();
        SpotlightFavoriteChoices.Children.Clear();

        var shortcuts = data.Current.SpotlightShortcuts ?? [];
        SpotlightShortcutsEmpty.Visibility = Visible(shortcuts.Length == 0);

        var outlineStyle = (Style)FindResource("OutlineButton");
        foreach (var entry in shortcuts)
        {
            var path = entry.Path;
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(new EntryIcon
            {
                Entry = entry,
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Margin = new Thickness(6, -1, 0, 0),
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center
            });

            var chip = new Button
            {
                Content = content,
                Style = outlineStyle,
                Tag = "Active",
                MinHeight = 32,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 8, 8),
                ToolTip = $"点击移除「{entry.DisplayName}」"
            };
            chip.Click += (_, _) => RemoveSpotlightShortcut(path);
            SpotlightSelectedShortcuts.Children.Add(chip);
        }

        var favorites = data.Current.Favorites
            .Select(item => item.File)
            .DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hasFavorites = favorites.Length > 0;
        SpotlightFavDivider.Visibility = Visible(hasFavorites);
        SpotlightFavHeading.Visibility = Visible(hasFavorites);
        SpotlightFavoriteChoices.Visibility = Visible(hasFavorites);

        foreach (var file in favorites)
        {
            var entry = file;
            var selected = shortcuts.Any(item => UserDataStore.SamePath(item.Path, entry.Path));
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(new EntryIcon
            {
                Entry = entry,
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            });

            var pill = new Button
            {
                Content = content,
                Style = outlineStyle,
                Tag = selected ? "Active" : null,
                MinHeight = 30,
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(0, 0, 8, 8),
                ToolTip = selected ? "点击从极速搜索框移除" : "点击添加到极速搜索框顶部"
            };
            pill.Click += (_, _) => ToggleSpotlightShortcut(entry);
            SpotlightFavoriteChoices.Children.Add(pill);
        }
    }

    private void AddSpotlightShortcutClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要添加到极速搜索框的软件或文件",
            Filter = "快捷方式与程序 (*.lnk;*.exe;*.url;*.bat;*.cmd)|*.lnk;*.exe;*.url;*.bat;*.cmd|所有文件 (*.*)|*.*",
            InitialDirectory = PersonalDesktopPath(),
            DereferenceLinks = false,
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
            return;

        var current = (data.Current.SpotlightShortcuts ?? []).ToList();
        var added = 0;
        foreach (var filePath in dialog.FileNames)
        {
            if (current.Any(item => UserDataStore.SamePath(item.Path, filePath)))
                continue;
            var isShortcut = DesktopSurface.IsShortcut(filePath);
            var kind = isShortcut ? EntryKind.Software : DesktopFileTypes.Identify(filePath)?.Kind ?? EntryKind.Document;
            var type = isShortcut ? "快捷方式" : DesktopFileTypes.Identify(filePath)?.Type ?? "文件";
            var location = GetManagedLocation(filePath) ?? System.IO.Path.GetDirectoryName(filePath) ?? "";
            current.Add(new DesktopEntry(filePath, System.IO.Path.GetFileName(filePath), location, type, kind));
            added++;
        }
        if (added == 0)
        {
            Notify("选中的项目已在快捷方式列表中。");
            return;
        }
        SaveSpotlightShortcuts(current.ToArray());
        Notify($"已添加 {added} 个快捷方式到极速搜索框。");
    }

    private void ToggleSpotlightShortcut(DesktopEntry entry)
    {
        var current = (data.Current.SpotlightShortcuts ?? []).ToList();
        var existing = current.FindIndex(item => UserDataStore.SamePath(item.Path, entry.Path));
        if (existing >= 0)
            current.RemoveAt(existing);
        else
            current.Add(entry);
        SaveSpotlightShortcuts(current.ToArray());
    }

    private void RemoveSpotlightShortcut(string path)
    {
        var next = (data.Current.SpotlightShortcuts ?? [])
            .Where(item => !UserDataStore.SamePath(item.Path, path))
            .ToArray();
        SaveSpotlightShortcuts(next);
    }

    private void SaveSpotlightShortcuts(DesktopEntry[] next)
    {
        if (UpdateState(current => current with { SpotlightShortcuts = next }, refreshFileViews: false))
        {
            RenderSpotlightShortcutSettings();
            spotlightWindow?.SyncShortcuts();
        }
    }
}
