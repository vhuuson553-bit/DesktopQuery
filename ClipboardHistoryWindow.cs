using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace DesktopSearch;

// 轻量级剪贴板历史浮窗（Alt+V 全局秒弹，支持关键词/拼音搜索、置顶、类型筛选与一键回填粘贴）
internal sealed class ClipboardHistoryWindow : Window
{
    private enum FilterMode { All, Text, Image, Files, Pinned }

    private static readonly Color BgSurface = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color BorderSubtle = Color.FromRgb(0xE2, 0xE6, 0xEE);
    private static readonly Color TextPrimary = Color.FromRgb(0x1F, 0x23, 0x29);
    private static readonly Color TextMuted = Color.FromRgb(0x6B, 0x72, 0x80);
    private static readonly Color AccentGreen = Color.FromRgb(0x07, 0xC1, 0x60);
    private static readonly Color AccentGreenSoft = Color.FromRgb(0xE8, 0xF8, 0xEF);
    private static readonly Color AccentBlue = Color.FromRgb(0x25, 0x63, 0xEB);

    private readonly ClipboardHistoryStore store;
    private readonly Action<string>? notify;
    private readonly TextBox searchBox;
    private readonly ListBox listBox;
    private readonly TextBlock countText;
    private readonly TextBlock emptyHint;
    private readonly Dictionary<FilterMode, Button> filterButtons = new();

    private FilterMode currentFilter = FilterMode.All;
    private List<ClipboardHistoryEntry> visibleEntries = [];
    private IntPtr previousForegroundHwnd;
    private bool pasting;
    private bool allowClose;

    internal ClipboardHistoryWindow(ClipboardHistoryStore store, Action<string>? notify = null)
    {
        this.store = store;
        this.notify = notify;

        Title = "剪贴板历史";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 460;
        Height = 540;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        // 顶部标题与搜索
        var titleBlock = new TextBlock
        {
            Text = "剪贴板历史",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(TextPrimary),
            VerticalAlignment = VerticalAlignment.Center
        };
        var shortcutBadge = new TextBlock
        {
            Text = "Enter 直接粘贴 · Ctrl+C 仅复制",
            FontSize = 11,
            Foreground = new SolidColorBrush(TextMuted),
            VerticalAlignment = VerticalAlignment.Center
        };
        var topRow = new DockPanel { LastChildFill = true, Margin = new Thickness(16, 12, 14, 8) };
        DockPanel.SetDock(shortcutBadge, Dock.Right);
        topRow.Children.Add(shortcutBadge);
        topRow.Children.Add(titleBlock);
        topRow.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };

        searchBox = new TextBox
        {
            Height = 34,
            FontSize = 13,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(14, 0, 14, 8),
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA)),
            BorderBrush = new SolidColorBrush(BorderSubtle),
            BorderThickness = new Thickness(1),
            Foreground = new SolidColorBrush(TextPrimary)
        };
        searchBox.TextChanged += (_, _) => RefreshList();

        var searchPlaceholder = new TextBlock
        {
            Text = "搜索剪贴板历史（支持拼音首字母）…",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            Margin = new Thickness(25, 0, 0, 8),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        searchBox.TextChanged += (_, _) =>
            searchPlaceholder.Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        var searchHost = new Grid();
        searchHost.Children.Add(searchBox);
        searchHost.Children.Add(searchPlaceholder);

        // 筛选标签栏
        var filterRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 0, 14, 8)
        };
        (FilterMode Mode, string Label)[] tabs =
        [
            (FilterMode.All, "全部"),
            (FilterMode.Text, "文本"),
            (FilterMode.Image, "图片"),
            (FilterMode.Files, "文件"),
            (FilterMode.Pinned, "已置顶")
        ];
        foreach (var (mode, label) in tabs)
        {
            var btn = BuildFilterPill(label, () =>
            {
                currentFilter = mode;
                SyncFilterButtons();
                RefreshList();
            });
            filterButtons[mode] = btn;
            filterRow.Children.Add(btn);
        }

        // 列表区
        listBox = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(8, 0, 8, 4),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            SelectionMode = SelectionMode.Single
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        listBox.MouseDoubleClick += (_, _) => CommitSelected(autoPaste: true);

        emptyHint = new TextBlock
        {
            Text = "暂无剪贴板记录\n日常复制文本、图片或文件后会自动出现在这里",
            TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(TextMuted),
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var listHost = new Grid();
        listHost.Children.Add(listBox);
        listHost.Children.Add(emptyHint);

        // 底部状态栏
        countText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = new SolidColorBrush(TextMuted),
            VerticalAlignment = VerticalAlignment.Center
        };
        var clearBtn = BuildFilterPill("清空未置顶", () =>
        {
            store.ClearUnpinned();
            RefreshList();
            notify?.Invoke("已清空未置顶的剪贴板历史。");
        });
        clearBtn.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));

        var footerDock = new DockPanel { LastChildFill = true, Margin = new Thickness(14, 6, 12, 10) };
        DockPanel.SetDock(clearBtn, Dock.Right);
        footerDock.Children.Add(clearBtn);
        footerDock.Children.Add(countText);

        var footerBorder = new Border
        {
            BorderBrush = new SolidColorBrush(BorderSubtle),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerDock
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(topRow, 0);
        Grid.SetRow(searchHost, 1);
        Grid.SetRow(filterRow, 2);
        Grid.SetRow(listHost, 3);
        Grid.SetRow(footerBorder, 4);
        rootGrid.Children.Add(topRow);
        rootGrid.Children.Add(searchHost);
        rootGrid.Children.Add(filterRow);
        rootGrid.Children.Add(listHost);
        rootGrid.Children.Add(footerBorder);

        Content = new Border
        {
            Margin = new Thickness(12),
            Background = new SolidColorBrush(BgSurface),
            BorderBrush = new SolidColorBrush(BorderSubtle),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 5, Opacity = 0.20 },
            Child = rootGrid
        };

        store.Changed += OnStoreChanged;

        Closing += (_, e) =>
        {
            if (!allowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) => store.Changed -= OnStoreChanged;

        Deactivated += (_, _) =>
        {
            if (!pasting && IsVisible)
                Hide();
        };

        PreviewKeyDown += OnWindowKeyDown;
        SyncFilterButtons();
    }

    internal void ForceClose()
    {
        allowClose = true;
        Close();
    }

    private void OnStoreChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            if (IsVisible)
                Dispatcher.BeginInvoke(RefreshList);
        }
        else
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible)
                    RefreshList();
            });
        }
    }

    internal void ToggleNearCursor()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }
        previousForegroundHwnd = ClipboardHistoryStore.GetForegroundWindow();
        searchBox.Clear();
        currentFilter = FilterMode.All;
        SyncFilterButtons();
        RefreshList();
        PositionNearCursor();
        Show();
        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            searchBox.Focus();
            Keyboard.Focus(searchBox);
        });
    }

    private void PositionNearCursor()
    {
        GetCursorPos(out var pt);
        var monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var (scaleX, scaleY) = GetMonitorDpiScale(monitor);

        Rect wa;
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            wa = new Rect(
                info.rcWork.Left / scaleX,
                info.rcWork.Top / scaleY,
                (info.rcWork.Right - info.rcWork.Left) / scaleX,
                (info.rcWork.Bottom - info.rcWork.Top) / scaleY);
        }
        else
        {
            wa = SystemParameters.WorkArea;
        }

        var cx = pt.X / scaleX;
        var cy = pt.Y / scaleY;
        Left = Math.Round(Math.Clamp(cx - Width * 0.35, wa.Left + 6, Math.Max(wa.Left + 6, wa.Right - Width - 6)));
        Top = Math.Round(Math.Clamp(cy - 36, wa.Top + 6, Math.Max(wa.Top + 6, wa.Bottom - Height - 6)));
    }

    private (double ScaleX, double ScaleY) GetMonitorDpiScale(IntPtr monitor)
    {
        try
        {
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch { }

        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX, dpi.DpiScaleY);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down)
        {
            if (listBox.Items.Count > 0)
            {
                listBox.SelectedIndex = Math.Min(listBox.Items.Count - 1, Math.Max(0, listBox.SelectedIndex + 1));
                listBox.ScrollIntoView(listBox.SelectedItem);
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up)
        {
            if (listBox.Items.Count > 0)
            {
                listBox.SelectedIndex = Math.Max(0, listBox.SelectedIndex - 1);
                listBox.ScrollIntoView(listBox.SelectedItem);
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            CommitSelected(autoPaste: true);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && string.IsNullOrEmpty(searchBox.SelectedText))
        {
            CommitSelected(autoPaste: false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && !searchBox.IsFocused && listBox.SelectedIndex >= 0 && listBox.SelectedIndex < visibleEntries.Count)
        {
            store.Remove(visibleEntries[listBox.SelectedIndex].Id);
            e.Handled = true;
        }
    }

    private void CommitSelected(bool autoPaste)
    {
        if (listBox.SelectedIndex < 0 || listBox.SelectedIndex >= visibleEntries.Count)
            return;
        var entry = visibleEntries[listBox.SelectedIndex];
        pasting = true;
        try
        {
            if (!store.CopyEntryToClipboard(entry))
                return;
            Hide();
            if (autoPaste)
                _ = ClipboardHistoryStore.PasteIntoWindowAsync(previousForegroundHwnd);
            else
                notify?.Invoke("已复制到剪贴板。");
        }
        finally
        {
            pasting = false;
        }
    }

    private void RefreshList()
    {
        var query = searchBox.Text;
        var all = store.GetAll();
        visibleEntries = all.Where(e => currentFilter switch
        {
            FilterMode.Text => e.Kind == ClipboardEntryKind.Text,
            FilterMode.Image => e.Kind == ClipboardEntryKind.Image,
            FilterMode.Files => e.Kind == ClipboardEntryKind.Files,
            FilterMode.Pinned => e.Pinned,
            _ => true
        }).Where(e => ClipboardHistoryStore.MatchesQuery(e, query)).ToList();

        listBox.Items.Clear();
        foreach (var entry in visibleEntries)
            listBox.Items.Add(BuildEntryCard(entry));

        if (listBox.Items.Count > 0)
            listBox.SelectedIndex = 0;

        emptyHint.Visibility = visibleEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        countText.Text = $"共 {visibleEntries.Count} 条记录（总计 {all.Count}）";
    }

    private UIElement BuildEntryCard(ClipboardHistoryEntry entry)
    {
        var kindLabel = entry.Kind switch
        {
            ClipboardEntryKind.Image => "图片",
            ClipboardEntryKind.Files => "文件",
            _ => "文本"
        };
        var badgeColor = entry.Kind switch
        {
            ClipboardEntryKind.Image => AccentGreen,
            ClipboardEntryKind.Files => Color.FromRgb(0xD9, 0x77, 0x06),
            _ => AccentBlue
        };

        var kindPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(24, badgeColor.R, badgeColor.G, badgeColor.B)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock
            {
                Text = entry.Pinned ? $"📌 {kindLabel}" : kindLabel,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(badgeColor)
            }
        };

        var timeBlock = new TextBlock
        {
            Text = FormatRelativeTime(entry.CreatedAt),
            FontSize = 10.5,
            Foreground = new SolidColorBrush(TextMuted),
            VerticalAlignment = VerticalAlignment.Center
        };

        var pinBtn = BuildTinyAction(entry.Pinned ? "取消置顶" : "置顶", () => store.TogglePin(entry.Id));
        var delBtn = BuildTinyAction("删除", () => store.Remove(entry.Id), danger: true);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actionRow.Children.Add(pinBtn);
        actionRow.Children.Add(delBtn);

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(actionRow, Dock.Right);
        DockPanel.SetDock(kindPill, Dock.Left);
        header.Children.Add(actionRow);
        header.Children.Add(kindPill);
        header.Children.Add(timeBlock);

        UIElement body;
        if (entry.Kind == ClipboardEntryKind.Image && !string.IsNullOrWhiteSpace(entry.ImagePath))
        {
            var img = new Image
            {
                Source = ClipboardHistoryStore.LoadBitmap(entry.ImagePath, decodePixelWidth: 260),
                MaxHeight = 68,
                HorizontalAlignment = HorizontalAlignment.Left,
                Stretch = Stretch.Uniform
            };
            var imgInfo = new TextBlock
            {
                Text = entry.TextContent,
                FontSize = 11,
                Foreground = new SolidColorBrush(TextMuted),
                Margin = new Thickness(0, 3, 0, 0)
            };
            var sp = new StackPanel();
            sp.Children.Add(img);
            sp.Children.Add(imgInfo);
            body = sp;
        }
        else
        {
            var preview = entry.TextContent.Replace("\r\n", " ↵ ").Replace("\n", " ↵ ").Trim();
            if (preview.Length > 150)
                preview = preview[..150] + "…";
            body = new TextBlock
            {
                Text = preview,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(TextPrimary),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 42,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(body);

        var card = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 2, 0, 2),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(entry.Pinned ? Color.FromRgb(0xF7, 0xFD, 0xFA) : Color.FromRgb(0xFA, 0xFB, 0xFD)),
            BorderBrush = new SolidColorBrush(entry.Pinned ? Color.FromRgb(0xBB, 0xF7, 0xD0) : Color.FromRgb(0xEC, 0xEF, 0xF4)),
            BorderThickness = new Thickness(1),
            Child = stack,
            Cursor = Cursors.Hand
        };
        return card;
    }

    private void SyncFilterButtons()
    {
        foreach (var (mode, btn) in filterButtons)
        {
            var active = mode == currentFilter;
            btn.Background = active ? new SolidColorBrush(AccentGreenSoft) : Brushes.Transparent;
            btn.Foreground = new SolidColorBrush(active ? AccentGreen : TextMuted);
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private static Button BuildFilterPill(string label, Action onClick)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Content = label,
            FontSize = 11.5,
            Height = 24,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(TextMuted),
            BorderThickness = new Thickness(0)
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xF1, 0xF3, 0xF6)), "Bg"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildTinyAction(string text, Action onClick, bool danger = false)
    {
        var btn = BuildFilterPill(text, onClick);
        btn.FontSize = 10.5;
        btn.Height = 20;
        btn.Padding = new Thickness(5, 0, 5, 0);
        btn.Margin = new Thickness(2, 0, 0, 0);
        if (danger)
            btn.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
        return btn;
    }

    private static string FormatRelativeTime(DateTimeOffset dt)
    {
        var diff = DateTimeOffset.Now - dt;
        if (diff.TotalSeconds < 45) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
        return dt.ToString("MM-dd HH:mm");
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
