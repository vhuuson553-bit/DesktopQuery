using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class QuickSearchPanel : Window
{
    private const double MaximumPanelHeight = 520;
    private const int ScrollQuietMilliseconds = 300;
    private readonly SearchSession session;
    private readonly UserDataStore data;
    private readonly Func<DesktopEntry, Task<string?>> open;
    private readonly Action<string> showMain;
    private readonly Action<bool> changeScope;
    private readonly Action<bool> changeDownloadsScope;
    private readonly Action<ContextMenu, DesktopEntry> fillFavoriteMenu;
    private readonly Action toggleRecording;
    private readonly Func<bool> isRecording;
    private CancellationTokenSource? searchRequest;
    private Rect ball;
    private Rect area;
    private bool ballIsLeft;
    private bool ready;
    private EntryKind? kind;
    private bool showingFavorites;
    private Guid? favoriteFolder;
    private QuickRow[] rows = [];
    private bool searchPending;
    private bool searchBuilding;
    private bool resultsLimited;
    private int presentationVersion;
    private readonly DispatcherTimer scrollRefreshTimer;
    private QuickRow[]? deferredRows;
    private long lastMouseWheel;
    private bool allowClose;

    internal QuickSearchPanel(SearchSession session, UserDataStore data, Func<DesktopEntry, Task<string?>> open, Action<string> showMain,
        Action<bool> changeScope, Action<bool> changeDownloadsScope, Action<ContextMenu, DesktopEntry> fillFavoriteMenu,
        Action toggleRecording, Func<bool> isRecording)
    {
        this.session = session;
        this.data = data;
        this.open = open;
        this.showMain = showMain;
        this.changeScope = changeScope;
        this.changeDownloadsScope = changeDownloadsScope;
        this.fillFavoriteMenu = fillFavoriteMenu;
        this.toggleRecording = toggleRecording;
        this.isRecording = isRecording;
        InitializeComponent();
        scrollRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(140) };
        scrollRefreshTimer.Tick += (_, _) => ApplyDeferredRows();
        ready = true;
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
            scrollRefreshTimer.Stop();
        };
    }

    internal void SyncRecordingState(bool recording)
    {
        if (!ready)
            return;
        QuickRecordButton.Tag = recording ? "Recording" : null;
        QuickRecordButton.Content = recording ? "停止" : "录屏";
    }

    private void QuickRecordToggleClick(object sender, RoutedEventArgs e)
    {
        toggleRecording();
        SyncRecordingState(isRecording());
    }

    internal void OpenNextTo(Rect edgeBall, Rect workArea, double screenHeight, bool dockedLeft)
    {
        ball = edgeBall;
        area = workArea;
        ballIsLeft = dockedLeft;
        MaxHeight = Math.Max(1, Math.Min(Math.Min(screenHeight * .6, MaximumPanelHeight), area.Height - 6));
        lastMouseWheel = 0;
        QuickQuery.Clear();
        kind = null;
        favoriteFolder = null;
        ShowFeedback(null);
        SyncScope();
        SyncRecordingState(isRecording());
        SyncQuickFolderTabs();
        SetIdleRows(resetScroll: true);
        Place(ActualHeight);
        Show();
        Place(ActualHeight);
        AnimatePanelEntrance();
        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsVisible)
                QuickQuery.Focus();
        }));
    }

    private void AnimatePanelEntrance()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;
        var duration = TimeSpan.FromMilliseconds(145);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var startX = ballIsLeft ? -10 : 10;
        PanelRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        PanelSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startX, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    internal void Dismiss()
    {
        presentationVersion++;
        searchRequest?.Cancel();
        deferredRows = null;
        scrollRefreshTimer.Stop();
        if (IsVisible)
            Hide();
    }

    internal void ForceClose()
    {
        allowClose = true;
        Close();
    }

    internal void RefreshResults()
    {
        if (IsVisible && searchRequest is null && !string.IsNullOrWhiteSpace(QuickQuery.Text))
            _ = SearchAsync(false);
    }

    internal void RefreshData()
    {
        if (!ready)
            return;
        SyncQuickFolderTabs();
        if (IsVisible && string.IsNullOrWhiteSpace(QuickQuery.Text))
            SetIdleRows();
    }

    private void SyncQuickFolderTabs()
    {
        while (QuickSourceBar.Children.Count > 2)
            QuickSourceBar.Children.RemoveAt(QuickSourceBar.Children.Count - 1);

        var state = data.Current;
        var selectedIds = state.QuickPanelFolderIds;
        var folders = selectedIds is null
            ? state.Folders
            : state.Folders.Where(folder => selectedIds.Contains(folder.Id)).ToArray();

        var buttonStyle = (Style)FindResource("QuietButton");
        foreach (var folder in folders)
        {
            var id = folder.Id;
            var button = new Button
            {
                Content = folder.Name,
                Uid = id.ToString(),
                Style = buttonStyle,
                MinHeight = 28,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 2, 2),
                ToolTip = folder.Name
            };
            button.Click += (_, _) =>
            {
                showingFavorites = true;
                favoriteFolder = id;
                kind = null;
                ShowFeedback(null);
                QuickQuery.Clear();
                SetIdleRows(resetScroll: true);
            };
            QuickSourceBar.Children.Add(button);
        }
    }

    internal void ShowFeedback(string? message, bool isError = false)
    {
        QuickFeedback.Text = message ?? "";
        QuickFeedback.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        if (isError)
            QuickFeedback.Foreground = (Brush)FindResource("QuickErrorBrush");
        else
            QuickFeedback.ClearValue(TextBlock.ForegroundProperty);
    }

    internal void SyncScope()
    {
        QuickFullDiskToggle.IsEnabled = session.FullDiskAvailable;
        QuickFullDiskToggle.IsChecked = session.UseFullDisk;
        QuickDownloadsToggle.IsEnabled = session.DownloadsAvailable;
        QuickDownloadsToggle.IsChecked = session.UseDownloads;
        QuickScopeText.Text = session.ScopeText;
        QuickScopeText.ToolTip = QuickScopeText.Text;
    }

    internal void RestartSearch()
    {
        if (IsVisible && !string.IsNullOrWhiteSpace(QuickQuery.Text))
            UpdateQuery();
    }

    private void FullDiskToggleClick(object sender, RoutedEventArgs e) => changeScope(QuickFullDiskToggle.IsChecked == true);
    private void QuickDownloadsToggleClick(object sender, RoutedEventArgs e) => changeDownloadsScope(QuickDownloadsToggle.IsChecked == true);

    private void PanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged)
            Place(e.NewSize.Height);
    }

    private void Place(double height)
    {
        if (area.IsEmpty || area.Width == 0)
            return;
        var left = ballIsLeft ? ball.Right + 3 : ball.Left - Width - 3;
        Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - Width));
        Top = Math.Clamp(ball.Top + (ball.Height - height) / 2, area.Top + 3, Math.Max(area.Top + 3, area.Bottom - height - 3));
    }

    private void SetIdleRows(bool resetScroll = false)
    {
        var state = data.Current;
        var folder = showingFavorites ? state.Folders.FirstOrDefault(item => item.Id == favoriteFolder) : null;
        QuickFolderLabel.Text = folder?.Name ?? "";
        QuickFolderLabel.ToolTip = folder?.Name;
        if (folder is not null)
        {
            rows = state.Favorites.Where(item => item.FolderId == folder.Id)
                .Select(item => new QuickRow(item.File, item.File.Path)).ToArray();
        }
        else if (showingFavorites)
        {
            favoriteFolder = null;
            rows = state.Folders.Select(item => new QuickRow(null,
                    $"{state.Favorites.Count(favorite => favorite.FolderId == item.Id)} 项", item))
                .Concat(state.Favorites.Where(item => item.Pinned).Select(item => new QuickRow(item.File, item.File.Path)))
                .ToArray();
        }
        else
        {
            rows = state.Recent.Select(item => new QuickRow(item.File, item.File.Path)).ToArray();
        }
        QuickHint.Visibility = QuickQuery.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderList(resetScroll);
    }

    private void QuickSourceClick(object sender, RoutedEventArgs e)
    {
        showingFavorites = ReferenceEquals(sender, QuickFavorites);
        favoriteFolder = null;
        kind = null;
        ShowFeedback(null);
        QuickQuery.Clear();
        SetIdleRows(resetScroll: true);
    }

    private void QuickFavoriteBackClick(object sender, RoutedEventArgs e)
    {
        favoriteFolder = null;
        kind = null;
        ShowFeedback(null);
        SetIdleRows(resetScroll: true);
    }

    private void QuickQueryChanged(object sender, TextChangedEventArgs e) => UpdateQuery();

    private void UpdateQuery()
    {
        if (!ready)
            return;
        ShowFeedback(null);
        QuickHint.Visibility = QuickQuery.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        searchRequest?.Cancel();
        if (string.IsNullOrWhiteSpace(QuickQuery.Text))
        {
            SetIdleRows(resetScroll: true);
            return;
        }
        searchPending = true;
        rows = [];
        RenderList(resetScroll: true);
        _ = SearchAsync(true);
    }

    private async Task SearchAsync(bool debounce)
    {
        var query = QuickQuery.Text.Trim();
        if (query.Length == 0)
            return;
        searchRequest?.Cancel();
        using var request = new CancellationTokenSource();
        searchRequest = request;
        try
        {
            if (debounce)
                await Task.Delay(160, request.Token);
            var fullDisk = session.UseFullDisk;
            var result = await Task.Run(() => session.Find(query, fullDisk, request.Token), request.Token);
            if (!ready || !IsVisible || request.IsCancellationRequested)
                return;
            searchPending = false;
            searchBuilding = result.Building;
            resultsLimited = result.Limited;
            rows = result.Hits.Select(hit => new QuickRow(hit.File, hit.File.Path, Match: hit.Title)).ToArray();
            RenderList();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ReferenceEquals(searchRequest, request)) searchRequest = null; }
    }

    private void QuickFilterClick(object sender, RoutedEventArgs e)
    {
        kind = ReferenceEquals(sender, QuickDocuments) ? EntryKind.Document :
            ReferenceEquals(sender, QuickSoftware) ? EntryKind.Software : null;
        RenderList(resetScroll: true);
    }

    private void UpdateCategoryGooey(bool animate)
    {
        if (QuickCategoryBar.Visibility != Visibility.Visible)
            return;

        var activeBtn = kind == EntryKind.Document ? QuickDocuments :
            kind == EntryKind.Software ? QuickSoftware : QuickAll;

        if (!QuickCategoryGrid.IsLoaded || activeBtn.ActualWidth <= 0)
        {
            Dispatcher.BeginInvoke(() => UpdateCategoryGooey(animate: false), DispatcherPriority.Loaded);
            return;
        }

        try
        {
            var origin = activeBtn.TransformToAncestor(QuickCategoryGrid).Transform(new Point(0, 0));
            QuickCategoryGooey.MoveTo(origin.X, activeBtn.ActualWidth, animate);
        }
        catch (InvalidOperationException) { }
    }

    private void RenderList(bool resetScroll = false)
    {
        var searching = !string.IsNullOrWhiteSpace(QuickQuery.Text);
        var favoriteOverview = !searching && showingFavorites && favoriteFolder is null;
        QuickRecent.Tag = !searching && !showingFavorites ? "Active" : null;
        QuickFavorites.Tag = !searching && showingFavorites && favoriteFolder is null ? "Active" : null;
        var activeFolderUid = favoriteFolder?.ToString();
        var folderHasQuickTab = false;
        for (var i = 2; i < QuickSourceBar.Children.Count; i++)
        {
            if (QuickSourceBar.Children[i] is Button button)
            {
                var active = !searching && showingFavorites && activeFolderUid is not null && button.Uid == activeFolderUid;
                button.Tag = active ? "Active" : null;
                if (active)
                    folderHasQuickTab = true;
            }
        }
        QuickFavoriteBack.Visibility = !searching && showingFavorites && favoriteFolder is not null && !folderHasQuickTab
            ? Visibility.Visible : Visibility.Collapsed;
        QuickFolderLabel.Visibility = QuickFavoriteBack.Visibility;
        QuickCategoryBar.Visibility = favoriteOverview ? Visibility.Collapsed : Visibility.Visible;
        QuickAll.Tag = kind is null ? "Active" : null;
        QuickDocuments.Tag = kind == EntryKind.Document ? "Active" : null;
        QuickSoftware.Tag = kind == EntryKind.Software ? "Active" : null;
        UpdateCategoryGooey(animate: IsVisible && QuickCategoryGrid.IsLoaded);
        var visible = kind is null || favoriteOverview ? rows : rows.Where(row => row.File?.Kind == kind).ToArray();
        if (!resetScroll && IsVisible && ScrollInteractionActive)
        {
            deferredRows = visible;
            scrollRefreshTimer.Start();
            return;
        }
        deferredRows = null;
        scrollRefreshTimer.Stop();
        ApplyRows(visible, resetScroll);
    }

    private bool ScrollInteractionActive => QuickItems.IsMouseCaptureWithin ||
        Environment.TickCount64 - lastMouseWheel < ScrollQuietMilliseconds;

    private void QuickMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = QuickItems.Template.FindName("QuickListScroll", QuickItems) as ScrollViewer;
        if (WindowWheel.Scroll(viewer, e.Delta))
        {
            lastMouseWheel = Environment.TickCount64;
            e.Handled = true;
        }
    }

    private void ApplyDeferredRows()
    {
        if (ScrollInteractionActive)
            return;
        scrollRefreshTimer.Stop();
        if (IsVisible && deferredRows is { } pending)
            ApplyRows(pending, resetScroll: false);
        deferredRows = null;
    }

    private void ApplyRows(QuickRow[] visible, bool resetScroll)
    {
        UpdateResultSummary(visible.Length);
        QuickItems.ApplyTemplate();
        var scroll = QuickItems.Template.FindName("QuickListScroll", QuickItems) as ScrollViewer;
        var offset = resetScroll ? 0 : scroll?.VerticalOffset ?? 0;
        var changed = QuickItems.ItemsSource is not QuickRow[] current || !current.SequenceEqual(visible);
        if (changed)
        {
            var selected = resetScroll ? null : QuickItems.SelectedItem as QuickRow;
            QuickItems.ItemsSource = visible;
            if (selected is not null)
                QuickItems.SelectedItem = visible.FirstOrDefault(row => row == selected);
        }
        if (resetScroll || (changed && QuickItems.SelectedIndex < 0))
            QuickItems.SelectedIndex = visible.Length == 0 ? -1 : 0;
        if (changed || resetScroll)
            scroll?.ScrollToVerticalOffset(offset);
    }

    private void UpdateResultSummary(int visibleCount)
    {
        var hasRows = visibleCount > 0;
        var hasQuery = !string.IsNullOrWhiteSpace(QuickQuery.Text);
        QuickItems.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        QuickEmpty.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        QuickCount.Text = hasRows ? $"{visibleCount} 项" : "";
        QuickCount.ToolTip = hasRows && hasQuery && resultsLimited ? "部分搜索结果已达到显示上限。" : null;
        if (hasRows)
            return;

        var (heading, hint) = (hasQuery, searchPending, rows.Length > 0, showingFavorites) switch
        {
            (true, true, _, _) => ("正在搜索…", ""),
            (true, _, true, _) => ("无匹配结果", "试试切换到「全部」。"),
            (true, _, false, _) => ("无匹配结果", searchBuilding ? "索引正在建立，结果会自动更新。" : "试试更短的关键词，或切换搜索范围。"),
            (false, _, true, _) => ("该分类暂无项目", "试试切换到「全部」。"),
            (false, _, false, true) => ("暂无收藏", "在搜索结果上右键，即可添加收藏。"),
            _ => ("暂无最近打开记录", "输入名称，搜索文件或软件。")
        };
        QuickEmptyTitle.Text = heading;
        QuickEmptyHint.Text = hint;
        QuickEmptyHint.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenQuickRow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(QuickItems, element) is ListBoxItem { DataContext: QuickRow row })
        {
            _ = OpenAsync(row);
            e.Handled = true;
        }
    }

    private async Task OpenAsync(QuickRow row)
    {
        if (row.Folder is { } folder)
        {
            favoriteFolder = folder.Id;
            kind = null;
            SetIdleRows(resetScroll: true);
        }
        else if (row.File is { } file)
        {
            var version = presentationVersion;
            ShowFeedback("正在打开…");
            var message = await open(file);
            if (!ready || !IsVisible || version != presentationVersion)
                return;
            if (message is null)
                Dismiss();
            else
                ShowFeedback(message, isError: true);
        }
    }

    private void QuickContextOpening(object sender, ContextMenuEventArgs e)
    {
        var row = e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(QuickItems, source) is ListBoxItem item
            ? item.DataContext as QuickRow : e.CursorLeft < 0 ? QuickItems.SelectedItem as QuickRow : null;
        if (row?.File is not { } file)
        {
            e.Handled = true;
            return;
        }
        QuickItems.SelectedItem = row;
        fillFavoriteMenu(QuickItems.ContextMenu, file);
    }

    private void PanelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
        }
        else if (!QuickQuery.IsKeyboardFocusWithin && !QuickItems.IsKeyboardFocusWithin)
        {
            return;
        }
        else if (e.Key == Key.C && QuickItems.SelectedItem is QuickRow { File: { } copyFile })
        {
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                try
                {
                    Clipboard.SetText(copyFile.Path);
                    ShowFeedback("已复制完整路径");
                }
                catch (ExternalException)
                {
                    ShowFeedback("剪贴板暂时无法访问", isError: true);
                }
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && QuickQuery.SelectionLength == 0 &&
                     !copyFile.IsSystemLocation && (File.Exists(copyFile.Path) || Directory.Exists(copyFile.Path)))
            {
                try
                {
                    DesktopFileOperations.SetClipboardFiles([copyFile.Path], cut: false);
                    ShowFeedback($"已复制「{copyFile.DisplayName}」，可直接粘贴到微信或文件夹");
                }
                catch (ExternalException)
                {
                    ShowFeedback("剪贴板暂时被占用，请重试", isError: true);
                }
            }
            else
            {
                return;
            }
        }
        else if (QuickQuery.IsKeyboardFocusWithin && e.Key is (Key.Up or Key.Down) &&
                 e.KeyboardDevice.Modifiers == ModifierKeys.None && QuickItems.HasItems)
        {
            var direction = e.Key == Key.Up ? -1 : 1;
            QuickItems.SelectedIndex = Math.Clamp(QuickItems.SelectedIndex + direction, 0, QuickItems.Items.Count - 1);
            QuickItems.ScrollIntoView(QuickItems.SelectedItem);
        }
        else if (e.Key == Key.Enter && QuickItems.SelectedItem is QuickRow result)
        {
            if (!e.IsRepeat)
                _ = OpenAsync(result);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    private void OpenMainClick(object sender, RoutedEventArgs e)
    {
        var query = QuickQuery.Text.Trim();
        Dismiss();
        showMain(query);
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Dismiss();
    private void PanelDeactivated(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (ready && !IsActive && !QuickItems.ContextMenu.IsOpen)
                Dismiss();
        }));
    private sealed record QuickRow(DesktopEntry? File, string Detail, FavoriteFolder? Folder = null, MatchText? Match = null)
    {
        public string Name => File?.DisplayName ?? Folder?.Name ?? "";
        public MatchText Title => Match ?? new MatchText(Name, []);
        public bool IsFolder => Folder is not null;
        public Visibility FolderCountVisibility => IsFolder ? Visibility.Visible : Visibility.Collapsed;
    }
}
