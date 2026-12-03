using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class MainWindow
{
    private enum RunningState { Active, Minimized, Tray, Background }

    private readonly DispatcherTimer runningTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer usageTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
    private readonly HashSet<int> endingApps = [];
    private UsageTracker? usageTracker;
    private HeatmapMetric heatmapMetric = HeatmapMetric.Duration;
    private CancellationTokenSource? runningRefresh;
    private RunningFingerprint[]? runningFingerprint;
    private RunningCard[] runningCards = [];
    private RunningState? runningFilter;
    private RunningApp? pendingRunningEnd;
    private Button? runningEndOrigin;

    private bool CanRefreshRunningApps => viewReady && RunningPane.IsVisible && WindowState != WindowState.Minimized;

    private void InitializeRunningPage()
    {
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch");
        usageTracker = new UsageTracker(Path.Combine(appData, "usage-history-v1.json"));
        usageTimer.Tick += (_, _) =>
        {
            if (viewReady)
                _ = RecordUsageSampleAsync(incrementMinutes: 1);
        };
        usageTimer.Start();
        Closed += (_, _) => usageTimer.Stop();

        RunningPane.IsVisibleChanged += (_, _) =>
        {
            if (!RunningPane.IsVisible)
                ClearRunningEndRequest();
            else
                RenderRunningHeatmap();
            UpdateRunningTimer();
        };
        StateChanged += (_, _) => UpdateRunningTimer();
        runningTimer.Tick += (_, _) => _ = RefreshRunningAppsAsync();
        RenderRunningHeatmap();
        RenderRunningList();
    }

    private HeatmapRange CurrentHeatmapRange => data.Current.HeatmapRange switch
    {
        "Week" => HeatmapRange.Week,
        "Year" => HeatmapRange.Year,
        _ => HeatmapRange.Month
    };

    private void HeatmapRangeClick(object sender, RoutedEventArgs e)
    {
        var next = ReferenceEquals(sender, HeatmapWeekButton) ? "Week"
            : ReferenceEquals(sender, HeatmapYearButton) ? "Year" : "Month";
        SetHeatmapRange(next);
    }

    private void SettingsHeatmapRangeClick(object sender, RoutedEventArgs e)
    {
        var next = ReferenceEquals(sender, SettingsHeatmapWeekButton) ? "Week"
            : ReferenceEquals(sender, SettingsHeatmapYearButton) ? "Year" : "Month";
        SetHeatmapRange(next);
    }

    private void SetHeatmapRange(string rangeKey)
    {
        if (UpdateState(current => current with { HeatmapRange = rangeKey }, refreshFileViews: false))
            RenderRunningHeatmap();
    }

    private void HeatmapMetricClick(object sender, RoutedEventArgs e)
    {
        var next = ReferenceEquals(sender, HeatmapAppsButton) ? HeatmapMetric.Apps : HeatmapMetric.Duration;
        if (next == heatmapMetric)
            return;
        heatmapMetric = next;
        RenderRunningHeatmap();
    }

    private void RenderRunningHeatmap()
    {
        if (usageTracker is null)
            return;
        var range = CurrentHeatmapRange;
        var records = usageTracker.Snapshot();
        RunningHeatmap.Render(records, heatmapMetric, range);

        HeatmapWeekButton.Tag = range == HeatmapRange.Week ? "Active" : null;
        HeatmapMonthButton.Tag = range == HeatmapRange.Month ? "Active" : null;
        HeatmapYearButton.Tag = range == HeatmapRange.Year ? "Active" : null;
        SettingsHeatmapWeekButton.Tag = HeatmapWeekButton.Tag;
        SettingsHeatmapMonthButton.Tag = HeatmapMonthButton.Tag;
        SettingsHeatmapYearButton.Tag = HeatmapYearButton.Tag;

        HeatmapDurationButton.Tag = heatmapMetric == HeatmapMetric.Duration ? "Active" : null;
        HeatmapAppsButton.Tag = heatmapMetric == HeatmapMetric.Apps ? "Active" : null;
        var now = DateTime.Now;
        var rangeLabel = range switch
        {
            HeatmapRange.Week => "最近 7 天（按小时）",
            HeatmapRange.Month => $"{now.Year}年{now.Month}月（按时段）",
            _ => $"{now.Year}年全年"
        };
        HeatmapSubtitle.Text = heatmapMetric == HeatmapMetric.Duration
            ? $"{rangeLabel}的活跃运行时长"
            : $"{rangeLabel}的峰值运行软件数";

        var todayKey = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd");
        records.TryGetValue(todayKey, out var today);
        var mins = today?.ActiveMinutes ?? 0;
        var hours = mins / 60;
        var rem = mins % 60;
        var timeText = hours > 0 ? $"{hours} 小时 {rem} 分钟" : $"{rem} 分钟";
        HeatmapSummary.Text = $"今日已活跃 {timeText} · 峰值 {today?.PeakApps ?? runningCards.Length} 个软件";
    }

    private async Task RecordUsageSampleAsync(int incrementMinutes)
    {
        if (usageTracker is null)
            return;
        var count = runningCards.Length;
        DateTime? earliestStart = null;
        foreach (var card in runningCards)
        {
            if (card.App.StartedAt is { } started)
            {
                var local = started.Kind == DateTimeKind.Utc ? started.ToLocalTime() : started;
                if (earliestStart is null || local < earliestStart.Value)
                    earliestStart = local;
            }
        }
        await Task.Run(() => usageTracker.RecordSample(count, earliestStart, incrementMinutes));
        if (viewReady && RunningPane.IsVisible)
            RenderRunningHeatmap();
    }

    private void RunningClick(object sender, RoutedEventArgs e) => Navigate(Page.Running);

    private void UpdateRunningTimer()
    {
        if (!CanRefreshRunningApps)
        {
            StopRunningTimer();
            return;
        }
        if (runningTimer.IsEnabled)
            return;
        runningTimer.Start();
        _ = RefreshRunningAppsAsync();
    }

    private void StopRunningTimer()
    {
        runningTimer.Stop();
        CancelRunningRefresh();
    }

    private void CancelRunningRefresh()
    {
        var refresh = runningRefresh;
        runningRefresh = null;
        refresh?.Cancel();
    }

    private async void RefreshRunningClick(object sender, RoutedEventArgs e) => await RefreshRunningAppsAsync();

    private async Task RefreshRunningAppsAsync()
    {
        if (!CanRefreshRunningApps || runningRefresh is not null)
            return;

        using var refresh = new CancellationTokenSource();
        runningRefresh = refresh;
        try
        {
            var (apps, metrics) = await Task.Run(() =>
            {
                var list = RunningApps.Enumerate(refresh.Token);
                var sys = SystemMetrics.Sample();
                return (list, sys);
            }, refresh.Token);
            if (refresh.IsCancellationRequested || !CanRefreshRunningApps)
                return;

            RenderSystemMetrics(metrics, apps.Length);

            var now = DateTime.UtcNow;
            var sorted = apps
                .OrderBy(app => app.StartedAt ?? DateTime.MaxValue)
                .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            var maxSeconds = sorted
                .Where(app => app.StartedAt is not null)
                .Select(app => Math.Max(60.0, (now - app.StartedAt!.Value.ToUniversalTime()).TotalSeconds))
                .DefaultIfEmpty(60.0)
                .Max();

            var fingerprint = sorted.Select(app => new RunningFingerprint(app.Pid, app.StartedAt)).ToArray();
            if (runningFingerprint is not null && runningFingerprint.SequenceEqual(fingerprint))
            {
                var filterChanged = false;
                for (var i = 0; i < runningCards.Length; i++)
                {
                    if (runningCards[i].UpdateLive(sorted[i], now, maxSeconds))
                        filterChanged = true;
                }
                if (filterChanged)
                    RenderRunningList();
                return;
            }

            runningFingerprint = fingerprint;
            runningCards = sorted.Select(app => new RunningCard(app, now, maxSeconds)).ToArray();
            if (pendingRunningEnd is { } pending && !sorted.Any(app => app.Pid == pending.Pid && app.StartedAt == pending.StartedAt))
                CancelRunningEnd();
            RenderRunningList();
            _ = RecordUsageSampleAsync(incrementMinutes: 0);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            if (!refresh.IsCancellationRequested && CanRefreshRunningApps)
                Notify("暂时无法读取运行中的软件");
        }
        finally
        {
            if (ReferenceEquals(runningRefresh, refresh))
                runningRefresh = null;
        }
    }

    private void RunningFilterClick(object sender, RoutedEventArgs e)
    {
        var filter = sender == RunningActiveFilter ? RunningState.Active :
            sender == RunningMinimizedFilter ? RunningState.Minimized :
            sender == RunningTrayFilter ? RunningState.Tray : (RunningState?)null;
        if (filter == runningFilter)
            return;
        runningFilter = filter;
        ClearRunningEndRequest();
        RenderRunningList();
    }

    private void RenderRunningList()
    {
        var cards = runningFilter is { } state ? runningCards.Where(card => card.State == state).ToArray() : runningCards;
        RunningList.ItemsSource = cards;
        UpdateRunningChip(RunningAllFilter, "全部", null);
        UpdateRunningChip(RunningActiveFilter, "运行中", RunningState.Active);
        UpdateRunningChip(RunningMinimizedFilter, "最小化", RunningState.Minimized);
        UpdateRunningChip(RunningTrayFilter, "托盘", RunningState.Tray);
        RunningEmpty.Visibility = Visible(runningFingerprint is not null && cards.Length == 0);
        RunningEmptyTitle.Text = runningCards.Length == 0 ? "当前没有检测到运行中的程序" : "当前状态下没有程序";
        RunningEmptyDetail.Text = runningCards.Length == 0 ? "可以刷新以重新检测。" : "试试切换到「全部」或刷新列表。";
    }

    private void UpdateRunningChip(Button button, string label, RunningState? state)
    {
        var count = state is null ? runningCards.Length : runningCards.Count(card => card.State == state);
        button.Content = runningFingerprint is null ? label : $"{label} {count}";
        button.Tag = runningFilter == state ? "Active" : null;
    }

    private void RunningCardMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RunningCard card, ContextMenu: { } menu })
            return;

        var app = card.App;
        var restore = MenuAction(app.HasWindow ? "切换到前台" : "打开窗口", async () => await RestoreRunningAppAsync(app));
        restore.IsEnabled = card.CanActivate;
        var end = MenuAction("结束任务", () => RequestRunningEnd(app));
        end.IsEnabled = !endingApps.Contains(app.Pid);
        var reveal = MenuAction("打开文件所在位置", () => RevealPath(app.Path));
        var copy = MenuAction("复制进程路径", () => CopyPath(app.Path, "已复制进程路径"));
        reveal.IsEnabled = copy.IsEnabled = app.Path.Length > 0;
        menu.Items.Clear();
        menu.Items.Add(restore);
        menu.Items.Add(end);
        menu.Items.Add(reveal);
        menu.Items.Add(copy);
    }

    private async void RunningCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: RunningCard { CanActivate: true } card } ||
            FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;
        e.Handled = true;
        await RestoreRunningAppAsync(card.App);
    }

    private async void RunningCardKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not GroupBox { IsKeyboardFocused: true, DataContext: RunningCard { CanActivate: true } card })
            return;
        e.Handled = true;
        await RestoreRunningAppAsync(card.App);
    }

    private void RunningRevealClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RunningCard { CanReveal: true } card })
            RevealPath(card.App.Path);
    }

    private void RunningEndClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RunningCard card } button)
            RequestRunningEnd(card.App, button);
    }

    private void RequestRunningEnd(RunningApp app, Button? origin = null)
    {
        if (endingApps.Contains(app.Pid))
            return;
        pendingRunningEnd = app;
        runningEndOrigin = origin;
        RunningEndMessage.Text = $"结束「{app.Name}」？";
        RunningEndConfirmation.Visibility = Visibility.Visible;
        CancelRunningEndButton.Focus();
    }

    private void CancelRunningEndClick(object sender, RoutedEventArgs e) => CancelRunningEnd();

    private void CancelRunningEnd()
    {
        var origin = runningEndOrigin;
        ClearRunningEndRequest();
        if (origin is { IsVisible: true })
            origin.Focus();
        else
            RunningAllFilter.Focus();
    }

    private async void ConfirmRunningEndClick(object sender, RoutedEventArgs e)
    {
        if (pendingRunningEnd is not { } app)
            return;
        CancelRunningEnd();
        await EndRunningAppAsync(app);
    }

    private void ClearRunningEndRequest()
    {
        pendingRunningEnd = null;
        runningEndOrigin = null;
        RunningEndConfirmation.Visibility = Visibility.Collapsed;
    }

    private async Task RestoreRunningAppAsync(RunningApp app)
    {
        if (!await RunningApps.RestoreAsync(app) && viewReady)
            Notify($"无法将 {app.Name} 切换到前台");
    }

    private async Task EndRunningAppAsync(RunningApp app)
    {
        if (!endingApps.Add(app.Pid))
            return;

        try
        {
            var result = await Task.Run(() => RunningApps.EndAsync(app));
            if (!viewReady)
                return;
            Notify(result switch
            {
                EndRunningAppResult.Exited => $"已结束 {app.Name}",
                EndRunningAppResult.AccessDenied => "权限不足，无法结束该软件",
                EndRunningAppResult.Unavailable => "进程已变化，请刷新后重试",
                _ => $"无法结束 {app.Name}"
            });
            if (CanRefreshRunningApps)
            {
                CancelRunningRefresh();
                await RefreshRunningAppsAsync();
            }
        }
        finally { endingApps.Remove(app.Pid); }
    }

    private void RenderSystemMetrics(SystemMetricsSnapshot metrics, int appCount)
    {
        const double gb = 1024.0 * 1024.0 * 1024.0;
        var cpuPct = Math.Clamp(metrics.CpuPercent, 0.0, 100.0);
        var memPct = Math.Clamp(metrics.MemoryLoadPercent, 0, 100);
        var usedGb = metrics.UsedMemoryBytes / gb;
        var totalGb = metrics.TotalMemoryBytes / gb;
        var availGb = metrics.AvailableMemoryBytes / gb;

        SystemCpuPercentText.Text = $"{cpuPct:0.0}%";
        SystemCpuDetailText.Text = $"{metrics.LogicalProcessors} 核逻辑处理器 · 监测 {appCount} 个应用";
        SystemMemPercentText.Text = $"{memPct}%";
        SystemMemDetailText.Text = totalGb > 0
            ? $"{usedGb:0.0} / {totalGb:0.0} GB · 可用 {availGb:0.0} GB"
            : "无法读取内存容量";

        UpdateMetricBar(SystemCpuBarFill, SystemCpuBarScale, cpuPct / 100.0, cpuPct);
        UpdateMetricBar(SystemMemBarFill, SystemMemBarScale, memPct / 100.0, memPct);
    }

    private void UpdateMetricBar(Border fill, ScaleTransform scale, double ratio, double percent)
    {
        var clamped = Math.Clamp(ratio, 0.015, 1.0);
        if (percent >= 85)
            fill.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
        else if (percent >= 65)
            fill.Background = (Brush)FindResource("RunningAmber");
        else
            fill.SetResourceReference(Border.BackgroundProperty, "Accent");

        if (SystemParameters.ClientAreaAnimation)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(clamped, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
        else
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.ScaleX = clamped;
        }
    }

    private readonly record struct RunningFingerprint(int Pid, DateTime? StartedAt);

    private sealed class RunningCard(RunningApp app, DateTime now, double maxSeconds) : INotifyPropertyChanged
    {
        private RunningApp currentApp = app;
        private string? elapsed = Elapsed(app.StartedAt, now);
        private double runtimeRatio = ComputeRatio(app.StartedAt, now, maxSeconds);
        private long workingSet = app.WorkingSet;
        private double cpuPercent = app.CpuPercent;

        public event PropertyChangedEventHandler? PropertyChanged;
        public RunningApp App => currentApp;
        public double RuntimeRatio => runtimeRatio;
        public string Initial => StringInfo.GetNextTextElement(App.Name);
        public bool CanActivate => App.HasWindow || App.HasTray || App.Path.Length > 0;
        public bool CanReveal => App.Path.Length > 0;
        public string ProcessId => $"PID {App.Pid}";
        public string WindowTitle => App.HasWindow ? App.Title : !App.HasTray ? "后台运行" :
            App.TrayTooltip.Length > 0 ? App.TrayTooltip : "托盘运行";
        public RunningState State => App.HasWindow ? App.Minimized ? RunningState.Minimized : RunningState.Active :
            App.HasTray ? RunningState.Tray : RunningState.Background;
        public string Status => State switch
        {
            RunningState.Active => "运行中",
            RunningState.Minimized => "最小化",
            RunningState.Tray => "托盘",
            _ => "后台"
        };
        public string CpuText => $"{cpuPercent:0.0}%";
        public double CpuBarRatio => Math.Clamp(cpuPercent / 100.0, 0.02, 1.0);
        public double MemoryPercent => SystemMetrics.TotalMemoryBytes > 0
            ? Math.Clamp(workingSet * 100.0 / SystemMetrics.TotalMemoryBytes, 0.0, 100.0)
            : 0.0;
        public double MemoryBarRatio => Math.Clamp(MemoryPercent / 100.0, 0.02, 1.0);
        public string MemoryDetailText => SystemMetrics.TotalMemoryBytes > 0
            ? $"{workingSet / (1024d * 1024):0} MB ({MemoryPercent:0.0}%)"
            : $"{workingSet / (1024d * 1024):0} MB";
        public string Metadata => $"{workingSet / (1024d * 1024):0} MB · CPU {cpuPercent:0.0}%" + (elapsed is null ? "" : $" · {elapsed}");
        public string CardFooter => elapsed is null ? ProcessId : $"{ProcessId} · {elapsed}";
        public string RuntimeSummary => App.StartedAt is { } startedAt
            ? $"启动于 {startedAt:yyyy-MM-dd HH:mm}" + (elapsed is null ? "" : $" · 已运行 {elapsed}")
            : elapsed is null ? Status : $"{Status} · 已运行 {elapsed}";
        public string AccessibleName => $"{App.Name}，{Status}，{WindowTitle}，{ProcessId}，{Metadata}";
        public string ToolTip => $"{App.Name}\n{WindowTitle}\nCPU {CpuText} · 内存 {MemoryDetailText}\n{RuntimeSummary}";

        public bool UpdateLive(RunningApp nextApp, DateTime now, double maxSecs)
        {
            var prevState = State;
            var prevTitle = WindowTitle;
            currentApp = nextApp;
            var stateChanged = State != prevState;
            var titleChanged = WindowTitle != prevTitle;

            var nextElapsed = Elapsed(App.StartedAt, now);
            var nextRatio = ComputeRatio(App.StartedAt, now, maxSecs);
            var ratioChanged = Math.Abs(nextRatio - runtimeRatio) > 0.01;
            var memChanged = Math.Abs(nextApp.WorkingSet - workingSet) >= 1024 * 512;
            var cpuChanged = Math.Abs(nextApp.CpuPercent - cpuPercent) >= 0.05;
            var elapsedChanged = elapsed != nextElapsed;

            if (stateChanged)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
            if (titleChanged)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WindowTitle)));
            if (ratioChanged)
            {
                runtimeRatio = nextRatio;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RuntimeRatio)));
            }
            if (memChanged)
            {
                workingSet = nextApp.WorkingSet;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MemoryPercent)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MemoryBarRatio)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MemoryDetailText)));
            }
            if (cpuChanged)
            {
                cpuPercent = nextApp.CpuPercent;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CpuText)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CpuBarRatio)));
            }
            if (elapsedChanged)
            {
                elapsed = nextElapsed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardFooter)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RuntimeSummary)));
            }
            if (stateChanged || titleChanged || memChanged || cpuChanged || elapsedChanged)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Metadata)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTip)));
            }
            return stateChanged;
        }

        private static double ComputeRatio(DateTime? startedAt, DateTime now, double maxSecs)
        {
            if (startedAt is null || maxSecs <= 0)
                return 0.08;
            var secs = Math.Max(0, (now - startedAt.Value.ToUniversalTime()).TotalSeconds);
            return Math.Clamp(secs / maxSecs, 0.08, 1.0);
        }

        private static string? Elapsed(DateTime? startedAt, DateTime now)
        {
            if (startedAt is null)
                return null;
            var duration = now - startedAt.Value.ToUniversalTime();
            if (duration.TotalMinutes < 1)
                return "不足 1 分钟";
            if (duration.Days > 0)
                return $"{duration.Days} 天 {duration.Hours} 小时";
            return duration.Hours > 0 ? $"{duration.Hours} 小时 {duration.Minutes} 分钟" : $"{duration.Minutes} 分钟";
        }
    }
}
