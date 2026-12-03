using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class SpotlightSearchWindow : Window
{
    private const double FolderSearchWidth = 520;
    private const double FolderSearchChromeHeight = 160;
    private const double SingleResultHeight = 48;
    private const int SpotlightResultLimit = 60;
    private const int FolderDebounceMilliseconds = 45;
    private readonly SearchSession session;
    private readonly UserDataStore data;
    private readonly Func<DesktopEntry, Task<string?>> openFile;
    private readonly Func<DesktopEntry, Task<string?>> openFolderEntry;
    private readonly Action<string> revealFile;
    private readonly Action<string> showMain;
    private readonly Action<bool> changeFullDisk;
    private readonly Action<bool> changeDownloads;
    private readonly Action<ContextMenu, DesktopEntry> fillMenu;
    private readonly Action<ContextMenu, DesktopEntry> fillDockMenu;
    private readonly Action toggleRecording;
    private readonly Func<bool> isRecording;
    private readonly Func<DeepSeekConfig>? getDeepSeekConfig;
    private readonly IReadOnlyList<SpotlightSystemCommand> systemCommands;
    private CancellationTokenSource? searchRequest;
    private CancellationTokenSource? translateRequest;
    private int translateVersion;
    private SpotlightSkillMode activeSkill = SpotlightSkillMode.None;
    private string? activeUtilityCopyText;
    private bool ready;
    private int openVersion;
    private bool contextMenuOpen;
    private long lastContextMenuClosedTick;
    private int suppressAutoDismiss;
    private string? folderScope;
    private ExplorerDropHighlight? folderHighlight;
    private FolderSearchCache? folderSearchCache;
    private readonly double defaultWidth;
    private readonly double defaultResultsHeight;
    private bool allowClose;

    internal SpotlightSearchWindow(
        SearchSession session,
        UserDataStore data,
        Func<DesktopEntry, Task<string?>> openFile,
        Func<DesktopEntry, Task<string?>> openFolderEntry,
        Action<string> revealFile,
        Action<string> showMain,
        Action<bool> changeFullDisk,
        Action<bool> changeDownloads,
        Action<ContextMenu, DesktopEntry> fillMenu,
        Action<ContextMenu, DesktopEntry> fillDockMenu,
        Action toggleRecording,
        Func<bool> isRecording,
        Func<DeepSeekConfig>? getDeepSeekConfig = null,
        IReadOnlyList<SpotlightSystemCommand>? systemCommands = null)
    {
        this.session = session;
        this.data = data;
        this.openFile = openFile;
        this.openFolderEntry = openFolderEntry;
        this.revealFile = revealFile;
        this.showMain = showMain;
        this.changeFullDisk = changeFullDisk;
        this.changeDownloads = changeDownloads;
        this.fillMenu = fillMenu;
        this.fillDockMenu = fillDockMenu;
        this.toggleRecording = toggleRecording;
        this.isRecording = isRecording;
        this.getDeepSeekConfig = getDeepSeekConfig;
        this.systemCommands = systemCommands ?? [];
        InitializeComponent();
        defaultWidth = Width;
        defaultResultsHeight = SpotlightItems.MaxHeight;
        SpotlightItems.ContextMenu.Opened += (_, _) => contextMenuOpen = true;
        SpotlightItems.ContextMenu.Closed += (_, _) =>
        {
            contextMenuOpen = false;
            lastContextMenuClosedTick = Environment.TickCount64;
        };
        ready = true;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CloseFolderHighlight();
                ClearFolderSearchCache();
            }
        };
        Closing += (_, e) =>
        {
            if (!allowClose)
            {
                e.Cancel = true;
                Dismiss();
            }
        };
        Closed += (_, _) =>
        {
            ready = false;
            searchRequest?.Cancel();
            CloseFolderHighlight();
            ClearFolderSearchCache();
        };
    }

    internal void RunModalAware(Action action)
    {
        suppressAutoDismiss++;
        Topmost = false;
        try { action(); }
        finally
        {
            suppressAutoDismiss = Math.Max(0, suppressAutoDismiss - 1);
            if (ready && IsVisible)
            {
                Topmost = true;
                Activate();
                RestartSearch();
            }
        }
    }

    internal async Task RunModalAwareAsync(Func<Task> action)
    {
        suppressAutoDismiss++;
        Topmost = false;
        try { await action(); }
        finally
        {
            suppressAutoDismiss = Math.Max(0, suppressAutoDismiss - 1);
            if (ready && IsVisible)
            {
                Topmost = true;
                Activate();
                RestartSearch();
            }
        }
    }

    internal void Toggle()
    {
        if (IsVisible)
            Dismiss();
        else
            Present();
    }

    internal void Present(ExplorerFolder? explorerFolder = null, ExplorerDropHighlight? highlight = null)
    {
        openVersion++;
        searchRequest?.Cancel();
        CloseFolderHighlight();
        folderHighlight = highlight;
        var folder = explorerFolder?.Path;
        folderScope = folder;
        ClearFolderSearchCache();
        if (folder is not null && !session.CoversIndexedFolder(folder))
            folderSearchCache = new FolderSearchCache(folder);
        SpotlightQuery.Clear();
        SetActiveSkill(SpotlightSkillMode.None);
        SpotlightItems.ItemsSource = null;
        SpotlightCommandItems.ItemsSource = null;
        SpotlightCommandItems.Visibility = Visibility.Collapsed;
        SpotlightUtilityCard.Visibility = Visibility.Collapsed;
        activeUtilityCopyText = null;
        CancelPendingTranslate();
        SpotlightResultsHost.Visibility = Visibility.Collapsed;
        SpotlightHint.Text = "";
        SpotlightHint.Visibility = Visibility.Collapsed;
        SpotlightFolderScope.Text = folder is null ? "" : $"搜索范围：{folder}";
        SpotlightFolderScope.ToolTip = folder;
        SpotlightFolderScope.Visibility = folder is null ? Visibility.Collapsed : Visibility.Visible;
        SpotlightOpenMainLabel.Text = folder is null ? "在主窗口查看" : "在主窗口全局搜索";
        SpotlightOpenMainIcon.ToolTip = folder is null ? "双击打开主窗口" : "双击在主窗口全局搜索";
        SyncScope();
        SyncShortcuts();
        Width = defaultWidth;
        SpotlightItems.MaxHeight = defaultResultsHeight;
        if (explorerFolder is not null)
            PlaceOverExplorer(explorerFolder);
        else
            PlaceOnActiveMonitor();
        Show();
        AnimateEntrance();
        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsVisible)
            {
                SpotlightQuery.Focus();
                Keyboard.Focus(SpotlightQuery);
            }
        }));
    }

    internal void Dismiss()
    {
        openVersion++;
        searchRequest?.Cancel();
        CancelPendingTranslate();
        if (IsVisible)
            Hide();
    }

    internal void ForceClose()
    {
        allowClose = true;
        Close();
    }

    private void CloseFolderHighlight()
    {
        var highlight = folderHighlight;
        folderHighlight = null;
        highlight?.Close();
    }

    private void ClearFolderSearchCache()
    {
        var cache = folderSearchCache;
        folderSearchCache = null;
        cache?.Dispose();
    }

    internal void SyncShortcuts()
    {
        if (!ready)
            return;
        SpotlightDockPanel.Children.Clear();
        var shortcuts = data.Current.SpotlightShortcuts;
        if (folderScope is not null || shortcuts is null || shortcuts.Length == 0)
        {
            SpotlightDockHost.Visibility = Visibility.Collapsed;
            return;
        }

        // 单行纯图标，根据数量自适应槽位与图标大小，始终铺在一行内不换行。
        const double maxBarWidth = 588;
        var count = shortcuts.Length;
        var gap = count > 14 ? 2 : 5;
        var slotSize = Math.Clamp((int)Math.Floor((maxBarWidth - gap * Math.Max(0, count - 1)) / count), 26, 44);
        var iconSize = Math.Clamp(slotSize - 10, 18, 32);

        var buttonStyle = (Style)FindResource("QuietButton");
        var enterEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
        var leaveEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var i = 0; i < count; i++)
        {
            var item = shortcuts[i];
            var icon = new EntryIcon
            {
                Entry = item,
                Width = iconSize,
                Height = iconSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CacheMode = new BitmapCache()
            };

            var scale = new ScaleTransform(1, 1);
            var lift = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(lift);

            var menu = new ContextMenu();
            menu.Opened += (_, _) => contextMenuOpen = true;
            menu.Closed += (_, _) =>
            {
                contextMenuOpen = false;
                lastContextMenuClosedTick = Environment.TickCount64;
            };

            var button = new Button
            {
                Content = icon,
                Style = buttonStyle,
                Width = slotSize,
                Height = slotSize,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(i == 0 ? 0 : gap / 2.0, 0, i == count - 1 ? 0 : gap / 2.0, 0),
                ToolTip = item.DisplayName,
                RenderTransformOrigin = new Point(0.5, 0.7),
                RenderTransform = group,
                ContextMenu = menu
            };
            ToolTipService.SetInitialShowDelay(button, 120);
            ToolTipService.SetShowDuration(button, 5000);
            button.ContextMenuOpening += (_, _) => fillDockMenu(menu, item);
            button.MouseEnter += (_, _) =>
            {
                Panel.SetZIndex(button, 10);
                if (!SystemParameters.ClientAreaAnimation)
                    return;
                var dur = TimeSpan.FromMilliseconds(140);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.24, dur) { EasingFunction = enterEase });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.24, dur) { EasingFunction = enterEase });
                lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-3.5, dur) { EasingFunction = enterEase });
            };
            button.MouseLeave += (_, _) =>
            {
                Panel.SetZIndex(button, 0);
                if (!SystemParameters.ClientAreaAnimation)
                    return;
                var dur = TimeSpan.FromMilliseconds(130);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = leaveEase });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = leaveEase });
                lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = leaveEase });
            };
            button.Click += async (_, _) =>
            {
                var version = openVersion;
                var error = await openFile(item);
                if (!ready || !IsVisible || version != openVersion)
                    return;
                if (error is null)
                    Dismiss();
                else
                    ShowStatusMessage(error);
            };
            SpotlightDockPanel.Children.Add(button);
        }
        SpotlightDockHost.Visibility = Visibility.Visible;
    }

    internal void ShowStatusMessage(string message)
    {
        if (!ready || !IsVisible)
            return;
        SpotlightResultsHost.Visibility = Visibility.Visible;
        SpotlightStatus.Text = message;
    }

    internal void SyncScope()
    {
        if (!ready)
            return;
        var scopeVisibility = folderScope is null ? Visibility.Visible : Visibility.Collapsed;
        SpotlightDownloadsToggle.Visibility = scopeVisibility;
        SpotlightFullDiskToggle.Visibility = scopeVisibility;
        SpotlightFullDiskToggle.IsEnabled = session.FullDiskAvailable;
        SpotlightFullDiskToggle.IsChecked = session.UseFullDisk;
        SpotlightDownloadsToggle.IsEnabled = session.DownloadsAvailable;
        SpotlightDownloadsToggle.IsChecked = session.UseDownloads;
        SyncRecordingState(isRecording());
    }

    internal void SyncRecordingState(bool recording)
    {
        if (!ready)
            return;
        SpotlightRecordButton.Tag = recording ? "Recording" : null;
        SpotlightRecordButton.Content = recording ? "停止" : "录屏";
    }

    private void RecordToggleClick(object sender, RoutedEventArgs e)
    {
        toggleRecording();
        SyncRecordingState(isRecording());
    }

    internal void RestartSearch()
    {
        if (ready && IsVisible && !string.IsNullOrWhiteSpace(SpotlightQuery.Text))
            _ = SearchAsync(debounce: false);
    }

    internal void RefreshFolderIndex()
    {
        if (folderScope is { } folder && searchRequest is null && session.CoversIndexedFolder(folder))
            RestartSearch();
    }

    private void AnimateEntrance()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;
        var duration = TimeSpan.FromMilliseconds(155);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        SpotlightRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        SpotlightScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        SpotlightScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        var entranceOffset = folderScope is null ? -10 : 5;
        SpotlightSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(entranceOffset, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void PlaceOverExplorer(ExplorerFolder folder)
    {
        new WindowInteropHelper(this).EnsureHandle();
        var workArea = MonitorWorkArea(MonitorFromWindow(folder.View, 2));
        var explorerBounds = DeviceBounds(WindowsDesktopView.ExplorerBounds(folder.Window)) ?? workArea;
        var paneBounds = DeviceBounds(WindowsDesktopView.ExplorerViewBounds(folder));
        if (paneBounds is null)
        {
            PlaceOnActiveMonitor();
            return;
        }

        var visiblePane = Rect.Intersect(paneBounds.Value, workArea);
        var visibleWindow = Rect.Intersect(explorerBounds, workArea);
        if (visiblePane.IsEmpty)
        {
            PlaceOnActiveMonitor();
            return;
        }

        // Center on Explorer, but keep the search inside the file pane when it has room.
        var horizontalArea = visiblePane.Width >= 240 || visibleWindow.IsEmpty ? visiblePane : visibleWindow;
        Width = Math.Min(FolderSearchWidth, horizontalArea.Width);
        var centeredLeft = explorerBounds.Left + (explorerBounds.Width - Width) / 2;
        Left = Math.Clamp(centeredLeft, horizontalArea.Left, Math.Max(horizontalArea.Left, horizontalArea.Right - Width));

        // Leave enough screen space for the query, footer and at least one result.
        var minimumHeight = Math.Min(workArea.Height, FolderSearchChromeHeight + SingleResultHeight);
        Top = Math.Clamp(visiblePane.Top - 6, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - minimumHeight));
        var bottom = visiblePane.Bottom - Top >= minimumHeight ? visiblePane.Bottom : workArea.Bottom;
        SpotlightItems.MaxHeight = Math.Clamp(bottom - Top - FolderSearchChromeHeight, 0, defaultResultsHeight);
    }

    private void PlaceOnActiveMonitor()
    {
        var workArea = CurrentCursorMonitorWorkArea();
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(24, workArea.Height * 0.20);
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready)
            return;
        var raw = SpotlightQuery.Text;
        var hasText = !string.IsNullOrWhiteSpace(raw);
        SpotlightHint.Visibility = raw.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        searchRequest?.Cancel();
        CancelPendingTranslate();
        activeUtilityCopyText = null;
        SpotlightUtilityCard.Visibility = Visibility.Collapsed;
        SpotlightCommandItems.Visibility = Visibility.Collapsed;
        SpotlightCommandItems.ItemsSource = null;

        if (!hasText)
        {
            SpotlightItems.ItemsSource = null;
            SpotlightResultsHost.Visibility = Visibility.Collapsed;
            return;
        }
        var wasCollapsed = SpotlightResultsHost.Visibility != Visibility.Visible;
        SpotlightResultsHost.Visibility = Visibility.Visible;
        if (wasCollapsed && SystemParameters.ClientAreaAnimation)
        {
            var duration = TimeSpan.FromMilliseconds(130);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            SpotlightResultsHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        }

        // 0. 已激活斜杠技能胶囊（蓝色 /翻译 或 /计算 模式）
        if (folderScope is null && activeSkill != SpotlightSkillMode.None)
        {
            SpotlightItems.ItemsSource = null;
            SpotlightItems.Visibility = Visibility.Collapsed;
            SpotlightEmpty.Visibility = Visibility.Collapsed;
            var body = raw.Trim();
            if (activeSkill == SpotlightSkillMode.Translate)
            {
                SpotlightUtilityCard.Visibility = Visibility.Visible;
                SpotlightUtilityBadge.Text = "极速翻译 · 正在翻译…";
                SpotlightUtilityResult.Text = body;
                SpotlightUtilityAction.Text = "翻译中…";
                SpotlightStatus.Text = "Enter 复制译文  ·  Backspace 退出";
                _ = RunSpotlightTranslateAsync(body);
                return;
            }
            if (activeSkill == SpotlightSkillMode.Calculator)
            {
                if (SpotlightCommandEngine.TryEvaluateMath("=" + body, out var calcExpr, out var calcRes, out var calcCopy))
                {
                    activeUtilityCopyText = calcCopy;
                    SpotlightUtilityCard.Visibility = Visibility.Visible;
                    SpotlightUtilityBadge.Text = $"实时计算 · {calcExpr}";
                    SpotlightUtilityResult.Text = $"= {calcRes}";
                    SpotlightUtilityAction.Text = "Enter 复制";
                    SpotlightStatus.Text = "Enter 复制结果  ·  Backspace 退出";
                }
                else
                {
                    SpotlightUtilityCard.Visibility = Visibility.Visible;
                    SpotlightUtilityBadge.Text = "实时科学计算器";
                    SpotlightUtilityResult.Text = "等待完整算式…";
                    SpotlightUtilityAction.Text = "如 (350+120)*1.06";
                    SpotlightStatus.Text = "支持 + - * / ^ % sqrt() sin() cos() log()";
                }
                return;
            }
        }

        // 1. 斜杠技能与快捷命令面板（/ 前缀，类似 Agent 选技能）
        if (folderScope is null && SpotlightCommandEngine.IsSlashMode(raw, out var cmdFilter))
        {
            var cmds = SpotlightCommandEngine.FilterCommands(systemCommands, cmdFilter);
            SpotlightItems.ItemsSource = null;
            SpotlightItems.Visibility = Visibility.Collapsed;
            SpotlightCommandItems.ItemsSource = cmds;
            SpotlightCommandItems.Visibility = cmds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SpotlightEmpty.Visibility = cmds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SpotlightEmpty.Text = "未找到匹配的斜杠技能或命令";
            if (cmds.Count > 0)
                SpotlightCommandItems.SelectedIndex = 0;
            SpotlightStatus.Text = $"斜杠技能 · 共 {cmds.Count} 项 · Enter / Tab / 点击选中";
            return;
        }

        // 2. 兼容传统快捷翻译前缀（tr / fy / 翻译）
        if (folderScope is null && SpotlightCommandEngine.TryParseTranslateQuery(raw, out var toTranslate))
        {
            SpotlightItems.ItemsSource = null;
            SpotlightItems.Visibility = Visibility.Collapsed;
            SpotlightEmpty.Visibility = Visibility.Collapsed;
            SpotlightUtilityCard.Visibility = Visibility.Visible;
            SpotlightUtilityBadge.Text = "极速翻译 · 正在翻译…";
            SpotlightUtilityResult.Text = toTranslate;
            SpotlightUtilityAction.Text = "翻译中…";
            SpotlightStatus.Text = "快捷翻译 · Enter 复制译文（也支持输入 / 选择翻译技能）";
            _ = RunSpotlightTranslateAsync(toTranslate);
            return;
        }

        // 3. 实时计算器（= 表达式 或直接输入数学算式）
        if (folderScope is null && SpotlightCommandEngine.TryEvaluateMath(raw, out var exprDisplay, out var formattedResult, out var copyVal))
        {
            activeUtilityCopyText = copyVal;
            SpotlightUtilityCard.Visibility = Visibility.Visible;
            SpotlightUtilityBadge.Text = $"实时计算 · {exprDisplay}";
            SpotlightUtilityResult.Text = $"= {formattedResult}";
            SpotlightUtilityAction.Text = "Enter 复制";
            if (raw.TrimStart().StartsWith('='))
            {
                SpotlightItems.ItemsSource = null;
                SpotlightItems.Visibility = Visibility.Collapsed;
                SpotlightEmpty.Visibility = Visibility.Collapsed;
                SpotlightStatus.Text = "实时计算器 · Enter 复制计算结果";
                return;
            }
        }

        SpotlightStatus.Text = "正在搜索…";
        _ = SearchAsync(debounce: true);
    }

    private void CancelPendingTranslate()
    {
        translateVersion++;
        var prev = translateRequest;
        translateRequest = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            try { prev.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RunSpotlightTranslateAsync(string text)
    {
        CancelPendingTranslate();
        var myVersion = translateVersion;
        var cts = new CancellationTokenSource();
        translateRequest = cts;
        var token = cts.Token;

        try
        {
            await Task.Delay(420, token);
            if (myVersion != translateVersion || token.IsCancellationRequested || !IsVisible)
                return;

            var cfg = getDeepSeekConfig?.Invoke();
            // 后台线程池执行非流式极速无思考翻译，避免流式高频改文本触发 AllowsTransparency + SizeToContent 重绘卡死 UI
            var res = await Task.Run(async () =>
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                return await OcrTranslator.TranslateAsync(
                    text,
                    TranslateTargetLanguage.Auto,
                    TranslateChannelMode.Auto,
                    cfg,
                    onStreamUpdate: null,
                    timeoutCts.Token).ConfigureAwait(false);
            }, token);

            if (myVersion != translateVersion || token.IsCancellationRequested || !IsVisible)
                return;

            if (res.Success)
            {
                activeUtilityCopyText = res.TranslatedText;
                SpotlightUtilityBadge.Text = $"极速翻译 · {res.ProviderLabel} ({res.ElapsedMs / 1000.0:F2}s)";
                SpotlightUtilityResult.Text = res.TranslatedText;
                SpotlightUtilityAction.Text = "Enter 复制";
                SpotlightStatus.Text = "翻译完成 · Enter 直接复制译文";
            }
            else
            {
                SpotlightUtilityBadge.Text = "翻译失败";
                SpotlightUtilityResult.Text = res.ErrorMessage ?? "请检查网络连接";
                SpotlightUtilityAction.Text = "重试";
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error)
        {
            if (myVersion == translateVersion && IsVisible)
            {
                SpotlightUtilityBadge.Text = "翻译异常";
                SpotlightUtilityResult.Text = error.Message;
                SpotlightUtilityAction.Text = "重试";
            }
        }
        finally
        {
            if (ReferenceEquals(translateRequest, cts))
                translateRequest = null;
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private void UtilityCardClick(object sender, MouseButtonEventArgs e) => CopyUtilityResult();

    private void CopyUtilityResult()
    {
        if (string.IsNullOrWhiteSpace(activeUtilityCopyText))
            return;
        try
        {
            Clipboard.SetText(activeUtilityCopyText);
            ShowStatusMessage($"已复制：{activeUtilityCopyText}");
            Dismiss();
        }
        catch (ExternalException)
        {
            ShowStatusMessage("剪贴板暂时被占用，请重试");
        }
    }

    private void SetActiveSkill(SpotlightSkillMode skill)
    {
        activeSkill = skill;
        CancelPendingTranslate();
        activeUtilityCopyText = null;
        SpotlightUtilityCard.Visibility = Visibility.Collapsed;
        SpotlightCommandItems.Visibility = Visibility.Collapsed;
        SpotlightCommandItems.ItemsSource = null;

        if (skill == SpotlightSkillMode.None)
        {
            SpotlightSkillPill.Visibility = Visibility.Collapsed;
            SpotlightOpenMainButton.Visibility = Visibility.Visible;
            SyncScope();
        }
        else
        {
            SpotlightSkillPillText.Text = skill == SpotlightSkillMode.Translate ? "翻译" : "计算";
            SpotlightSkillPill.Visibility = Visibility.Visible;
            SpotlightDownloadsToggle.Visibility = Visibility.Collapsed;
            SpotlightFullDiskToggle.Visibility = Visibility.Collapsed;
            SpotlightOpenMainButton.Visibility = Visibility.Collapsed;
        }
        SpotlightHint.Text = "";
        SpotlightHint.Visibility = Visibility.Collapsed;
    }

    private void ClearActiveSkillClick(object sender, MouseButtonEventArgs e)
    {
        SetActiveSkill(SpotlightSkillMode.None);
        SpotlightQuery.Clear();
        SpotlightResultsHost.Visibility = Visibility.Collapsed;
        SpotlightQuery.Focus();
        e.Handled = true;
    }

    private void ActivateSlashCommand(SpotlightSystemCommand cmd)
    {
        if (cmd.InputSkill != SpotlightSkillMode.None)
        {
            SetActiveSkill(cmd.InputSkill);
            SpotlightQuery.Clear();
            SpotlightResultsHost.Visibility = Visibility.Collapsed;
            SpotlightQuery.Focus();
            Keyboard.Focus(SpotlightQuery);
            return;
        }
        Dismiss();
        cmd.Execute();
    }

    private void CommandRowClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SpotlightCommandItems, source) is ListBoxItem { DataContext: SpotlightSystemCommand cmd })
        {
            ActivateSlashCommand(cmd);
            e.Handled = true;
        }
    }

    private async Task SearchAsync(bool debounce)
    {
        var query = SpotlightQuery.Text.Trim();
        var folder = folderScope;
        if (query.Length == 0)
            return;
        searchRequest?.Cancel();
        using var request = new CancellationTokenSource();
        searchRequest = request;
        try
        {
            if (debounce)
                await Task.Delay(folder is null ? 120 : FolderDebounceMilliseconds, request.Token);
            if (folder is not null)
            {
                await SearchFolderAsync(folder, query, request.Token);
                return;
            }
            var fullDisk = session.UseFullDisk;
            var result = await Task.Run(() => session.Find(query, fullDisk, request.Token), request.Token);
            ApplySearchResult(result, query, inFolder: false, keepSelection: false, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (folder is not null && (error is IOException or UnauthorizedAccessException))
        {
            if (!ready || !IsVisible || request.IsCancellationRequested)
                return;
            SpotlightItems.ItemsSource = null;
            SpotlightItems.Visibility = Visibility.Collapsed;
            SpotlightEmpty.Visibility = Visibility.Visible;
            SpotlightEmpty.Text = "无法读取此文件夹";
            SpotlightStatus.Text = "请确认文件夹仍然可用";
        }
        finally
        {
            if (ReferenceEquals(searchRequest, request))
                searchRequest = null;
        }
    }

    private async Task SearchFolderAsync(string folder, string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (session.CoversIndexedFolder(folder))
        {
            var indexed = await Task.Run(() => session.FindIndexedFolder(folder, query, SpotlightResultLimit, token), token);
            token.ThrowIfCancellationRequested();
            if (indexed is not null)
            {
                ApplySearchResult(indexed, query, inFolder: true, keepSelection: true, token, indexedFolder: true);
                return;
            }
        }
        if (folderSearchCache?.Invalidated == true)
            ClearFolderSearchCache();
        var cache = folderSearchCache ??= new FolderSearchCache(folder);
        var shownPartial = false;

        if (!cache.Complete.IsCompleted)
        {
            var initial = await cache.First.WaitAsync(token);
            if (!cache.Complete.IsCompleted)
            {
                var preview = await Task.Run(() => session.FindCachedFolder(initial, query, SpotlightResultLimit,
                    building: true, token), token);
                ApplySearchResult(preview, query, inFolder: true, keepSelection: false, token);
                shownPartial = true;
            }
        }

        var complete = await cache.Complete.WaitAsync(token);
        if (complete.Capped && !shownPartial)
        {
            var preview = await Task.Run(() => session.FindCachedFolder(complete, query, SpotlightResultLimit,
                building: true, token), token);
            ApplySearchResult(preview, query, inFolder: true, keepSelection: false, token);
            shownPartial = true;
        }

        var result = await Task.Run(() => complete.Capped
            ? session.FindInFolder(folder, query, SpotlightResultLimit, token)
            : session.FindCachedFolder(complete, query, SpotlightResultLimit, building: false, token), token);
        ApplySearchResult(result, query, inFolder: true, keepSelection: shownPartial, token);
    }

    private void ApplySearchResult(SearchResults result, string query, bool inFolder, bool keepSelection,
        CancellationToken token, bool indexedFolder = false)
    {
        if (!ready || !IsVisible || token.IsCancellationRequested)
            return;

        var rows = result.Hits.Take(SpotlightResultLimit).ToArray();
        var selectedPath = keepSelection ? (SpotlightItems.SelectedItem as SearchHit)?.File.Path : null;
        SpotlightItems.ItemsSource = rows;
        SpotlightItems.Visibility = rows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SpotlightEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SpotlightEmpty.Text = result.Building
            ? indexedFolder ? "正在更新此目录的索引…" :
                inFolder ? "正在搜索子文件夹…" : "正在建立索引，结果会自动更新…"
            : $"未找到与「{query}」匹配的项目";
        if (rows.Length > 0)
        {
            var index = selectedPath is null ? 0 : Array.FindIndex(rows,
                hit => string.Equals(hit.File.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
            SpotlightItems.SelectedIndex = Math.Max(index, 0);
            SpotlightItems.ScrollIntoView(SpotlightItems.SelectedItem);
        }

        if (inFolder && result.Building)
            SpotlightStatus.Text = indexedFolder ? "索引结果会自动更新" : "正在补齐子文件夹结果…";
        else if (rows.Length == 0)
            SpotlightStatus.Text = inFolder ? "试试用更短的关键词" : "试试开启 Downloads 或全盘搜索";
        else
            SpotlightStatus.Text = inFolder && result.Limited
                ? $"显示前 {SpotlightResultLimit} 项 · Enter 打开 · Ctrl+C 复制文件 · Ctrl+Enter 定位"
                : $"共 {result.Hits.Length} 项 · Enter 打开 · Ctrl+C 复制文件 · Ctrl+Enter 定位";
    }

    private void DownloadsToggleClick(object sender, RoutedEventArgs e)
    {
        changeDownloads(SpotlightDownloadsToggle.IsChecked == true);
        SpotlightQuery.Focus();
    }

    private void FullDiskToggleClick(object sender, RoutedEventArgs e)
    {
        changeFullDisk(SpotlightFullDiskToggle.IsChecked == true);
        SpotlightQuery.Focus();
    }

    private void SearchInputMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
            return;

        e.Handled = true;
        OpenMain();
    }

    private void OpenMainClick(object sender, RoutedEventArgs e) => OpenMain();

    private void OpenMain()
    {
        var query = SpotlightQuery.Text.Trim();
        Dismiss();
        showMain(query);
    }

    private void OpenRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SpotlightItems, source) is ListBoxItem { DataContext: SearchHit hit })
        {
            _ = OpenHitAsync(hit);
            e.Handled = true;
        }
    }

    private async Task OpenHitAsync(SearchHit hit)
    {
        var version = openVersion;
        SpotlightStatus.Text = "正在打开…";
        var error = await (folderScope is null ? openFile(hit.File) : openFolderEntry(hit.File));
        if (!ready || !IsVisible || version != openVersion)
            return;
        if (error is null)
            Dismiss();
        else
            SpotlightStatus.Text = error;
    }

    private void RowContextOpening(object sender, ContextMenuEventArgs e)
    {
        var hit = e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SpotlightItems, source) is ListBoxItem item
            ? item.DataContext as SearchHit
            : SpotlightItems.SelectedItem as SearchHit;
        if (hit is null)
        {
            e.Handled = true;
            return;
        }
        SpotlightItems.SelectedItem = hit;
        if (folderScope is null)
            fillMenu(SpotlightItems.ContextMenu, hit.File);
        else
            FillFolderResultMenu(SpotlightItems.ContextMenu, hit);
    }

    private void FillFolderResultMenu(ContextMenu menu, SearchHit hit)
    {
        menu.Items.Clear();
        var open = new MenuItem { Header = "打开" };
        open.Click += (_, _) => _ = OpenHitAsync(hit);
        menu.Items.Add(open);
        var reveal = new MenuItem { Header = "在资源管理器中显示" };
        reveal.Click += (_, _) =>
        {
            Dismiss();
            revealFile(hit.File.Path);
        };
        menu.Items.Add(reveal);
        menu.Items.Add(new Separator());
        var copyFile = new MenuItem { Header = "复制", InputGestureText = "Ctrl+C" };
        copyFile.Click += (_, _) => CopyHitFile(hit.File);
        menu.Items.Add(copyFile);
        var copyPath = new MenuItem { Header = "复制文件路径", InputGestureText = "Ctrl+Shift+C" };
        copyPath.Click += (_, _) => CopyHitPath(hit.File.Path);
        menu.Items.Add(copyPath);
    }

    private void CopyHitFile(DesktopEntry entry)
    {
        if (entry.IsSystemLocation || (!File.Exists(entry.Path) && !Directory.Exists(entry.Path)))
            return;
        try
        {
            DesktopFileOperations.SetClipboardFiles([entry.Path], cut: false);
            ShowStatusMessage($"已复制「{entry.DisplayName}」，可直接粘贴到微信或文件夹");
        }
        catch (ExternalException)
        {
            ShowStatusMessage("剪贴板暂时被占用，请重试");
        }
    }

    private void CopyHitPath(string path)
    {
        try
        {
            Clipboard.SetText(path);
            ShowStatusMessage("已复制完整路径");
        }
        catch (ExternalException)
        {
            ShowStatusMessage("剪贴板暂时无法访问");
        }
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SpotlightQuery.Text.Length > 0)
            {
                SpotlightQuery.Clear();
                SpotlightQuery.Focus();
            }
            else if (activeSkill != SpotlightSkillMode.None)
            {
                SetActiveSkill(SpotlightSkillMode.None);
                SpotlightResultsHost.Visibility = Visibility.Collapsed;
                SpotlightQuery.Focus();
            }
            else
            {
                Dismiss();
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Back && activeSkill != SpotlightSkillMode.None && SpotlightQuery.Text.Length == 0)
        {
            SetActiveSkill(SpotlightSkillMode.None);
            SpotlightResultsHost.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab && SpotlightCommandItems.Visibility == Visibility.Visible &&
            SpotlightCommandItems.SelectedItem is SpotlightSystemCommand tabCmd)
        {
            ActivateSlashCommand(tabCmd);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Up or Key.Down && SpotlightCommandItems.Visibility == Visibility.Visible && SpotlightCommandItems.HasItems)
        {
            var delta = e.Key == Key.Up ? -1 : 1;
            var next = Math.Clamp(SpotlightCommandItems.SelectedIndex + delta, 0, SpotlightCommandItems.Items.Count - 1);
            SpotlightCommandItems.SelectedIndex = next;
            SpotlightCommandItems.ScrollIntoView(SpotlightCommandItems.SelectedItem);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Up or Key.Down && SpotlightItems.HasItems)
        {
            var delta = e.Key == Key.Up ? -1 : 1;
            var next = Math.Clamp(SpotlightItems.SelectedIndex + delta, 0, SpotlightItems.Items.Count - 1);
            SpotlightItems.SelectedIndex = next;
            SpotlightItems.ScrollIntoView(SpotlightItems.SelectedItem);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Shift && SpotlightItems.SelectedItem is SearchHit previewHit)
        {
            QuickPreviewWindow.ToggleForPath(previewHit.File.Path, revealFile);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && SpotlightItems.SelectedItem is SearchHit selectedHit)
        {
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                CopyHitPath(selectedHit.File.Path);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && SpotlightQuery.SelectionLength == 0 &&
                !selectedHit.File.IsSystemLocation && (File.Exists(selectedHit.File.Path) || Directory.Exists(selectedHit.File.Path)))
            {
                CopyHitFile(selectedHit.File);
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.Enter && !e.IsRepeat)
        {
            if (SpotlightCommandItems.Visibility == Visibility.Visible && SpotlightCommandItems.SelectedItem is SpotlightSystemCommand cmd)
            {
                ActivateSlashCommand(cmd);
                e.Handled = true;
                return;
            }
            if (!string.IsNullOrWhiteSpace(activeUtilityCopyText) && SpotlightItems.Visibility != Visibility.Visible)
            {
                CopyUtilityResult();
                e.Handled = true;
                return;
            }
            if (SpotlightItems.SelectedItem is SearchHit hit)
            {
                if (Keyboard.Modifiers == ModifierKeys.Control)
                {
                    Dismiss();
                    revealFile(hit.File.Path);
                }
                else
                {
                    _ = OpenHitAsync(hit);
                }
                e.Handled = true;
            }
        }
    }

    private void WindowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (SpotlightItems.IsVisible && WindowWheel.Scroll(WindowWheel.InList(SpotlightItems), e.Delta))
            e.Handled = true;
    }

    private void WindowDeactivated(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!ready || IsActive || contextMenuOpen || SpotlightItems.ContextMenu.IsOpen || suppressAutoDismiss > 0)
                return;
            if (Environment.TickCount64 - lastContextMenuClosedTick < 300)
                return;
            Dismiss();
        }));

    private Rect CurrentCursorMonitorWorkArea()
    {
        return GetCursorPos(out var cursor) ? MonitorWorkArea(MonitorFromPoint(cursor, 2)) : SystemParameters.WorkArea;
    }

    private Rect MonitorWorkArea(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return SystemParameters.WorkArea;
        return DeviceBounds((info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom)) ?? SystemParameters.WorkArea;
    }

    private Rect? DeviceBounds((int Left, int Top, int Right, int Bottom)? bounds)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var source = handle == IntPtr.Zero
            ? PresentationSource.FromVisual(Application.Current.MainWindow)
            : HwndSource.FromHwnd(handle);
        if (bounds is not { } rectangle || source?.CompositionTarget is not { } composition)
            return null;

        Matrix transform = composition.TransformFromDevice;
        return new Rect(
            transform.Transform(new Point(rectangle.Left, rectangle.Top)),
            transform.Transform(new Point(rectangle.Right, rectangle.Bottom)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Full, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
