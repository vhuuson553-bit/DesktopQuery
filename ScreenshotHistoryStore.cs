using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace DesktopSearch;

internal sealed record ScreenshotHistoryItem(
    string Id,
    string FileName,
    DateTimeOffset CreatedAt,
    int PixelWidth,
    int PixelHeight,
    string SourceAction);

// 本地截图历史存储：自动缓存最近 15 张截图 PNG，便于误关贴图或再次复用时一键回溯。
internal sealed class ScreenshotHistoryStore
{
    private const int MaxItems = 15;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string directory;
    private readonly string indexPath;
    private readonly object sync = new();

    public ScreenshotHistoryStore()
    {
        directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopSearch",
            "screenshot-history");
        indexPath = Path.Combine(directory, "history.json");
    }

    public string GetImagePath(ScreenshotHistoryItem item) => Path.Combine(directory, item.FileName);

    public IReadOnlyList<ScreenshotHistoryItem> LoadItems()
    {
        lock (sync)
        {
            return LoadItemsUnsafe()
                .Where(item => File.Exists(GetImagePath(item)))
                .ToArray();
        }
    }

    public void Record(BitmapSource bitmap, string sourceAction)
    {
        // 先将冻结的位图编码为 PNG 字节，再在后台落盘，避免阻塞截图完成交互
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var pngBytes = ms.ToArray();
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;

        _ = Task.Run(() =>
        {
            lock (sync)
            {
                try
                {
                    Directory.CreateDirectory(directory);
                    var id = Guid.NewGuid().ToString("N")[..12];
                    var fileName = $"shot_{DateTime.Now:yyyyMMdd_HHmmss}_{id}.png";
                    File.WriteAllBytes(Path.Combine(directory, fileName), pngBytes);

                    var list = LoadItemsUnsafe().Where(x => File.Exists(GetImagePath(x))).ToList();
                    list.Insert(0, new ScreenshotHistoryItem(id, fileName, DateTimeOffset.Now, width, height, sourceAction));

                    while (list.Count > MaxItems)
                    {
                        var removed = list[^1];
                        list.RemoveAt(list.Count - 1);
                        TryDeleteFile(GetImagePath(removed));
                    }

                    SaveItemsUnsafe(list);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    public void Delete(string id)
    {
        lock (sync)
        {
            var list = LoadItemsUnsafe().ToList();
            var idx = list.FindIndex(x => x.Id == id);
            if (idx < 0)
                return;
            var removed = list[idx];
            list.RemoveAt(idx);
            TryDeleteFile(GetImagePath(removed));
            SaveItemsUnsafe(list);
        }
    }

    public void ClearAll()
    {
        lock (sync)
        {
            foreach (var item in LoadItemsUnsafe())
                TryDeleteFile(GetImagePath(item));
            SaveItemsUnsafe([]);
        }
    }

    public static BitmapImage? LoadBitmap(string filePath)
    {
        if (!File.Exists(filePath))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private List<ScreenshotHistoryItem> LoadItemsUnsafe()
    {
        try
        {
            if (!File.Exists(indexPath))
                return [];
            using var stream = File.OpenRead(indexPath);
            return JsonSerializer.Deserialize<List<ScreenshotHistoryItem>>(stream, JsonOptions) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void SaveItemsUnsafe(List<ScreenshotHistoryItem> items)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(items, JsonOptions));
            File.Move(temp, indexPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

// 深色玻璃截图历史回溯抽屉：展示最近 15 张截图，支持一键重新贴图、复制、OCR 识字、删除
internal sealed class ScreenshotHistoryWindow : Window
{
    private readonly ScreenshotHistoryStore store;
    private readonly Action<BitmapSource> pinBitmap;
    private readonly Action startNewScreenshot;
    private readonly Action<string>? notify;
    private readonly Func<OcrEngineMode>? getOcrMode;
    private readonly Action<OcrEngineMode>? setOcrMode;
    private readonly Func<DeepSeekConfig>? getDeepSeekConfig;
    private readonly WrapPanel cardsPanel;
    private readonly TextBlock countText;
    private readonly TextBlock emptyText;

    internal ScreenshotHistoryWindow(
        ScreenshotHistoryStore store,
        Action<BitmapSource> pinBitmap,
        Action startNewScreenshot,
        Action<string>? notify = null,
        Func<OcrEngineMode>? getOcrMode = null,
        Action<OcrEngineMode>? setOcrMode = null,
        Func<DeepSeekConfig>? getDeepSeekConfig = null)
    {
        this.store = store;
        this.pinBitmap = pinBitmap;
        this.startNewScreenshot = startNewScreenshot;
        this.notify = notify;
        this.getOcrMode = getOcrMode;
        this.setOcrMode = setOcrMode;
        this.getDeepSeekConfig = getDeepSeekConfig;

        Title = "截图历史";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = true;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Width = 760;
        Height = 540;
        MinWidth = 540;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        if (Application.Current?.MainWindow?.Icon is { } appIcon)
            Icon = appIcon;

        var titleText = new TextBlock
        {
            Text = "截图历史",
            Foreground = Brushes.White,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        countText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)),
            FontSize = 12,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(titleText);
        leftTitle.Children.Add(countText);

        var newShotBtn = BuildActionButton("新建截图", primary: true);
        newShotBtn.Margin = new Thickness(0, 0, 8, 0);
        newShotBtn.Click += (_, _) =>
        {
            Close();
            startNewScreenshot();
        };

        var clearBtn = BuildActionButton("清空全部", primary: false);
        clearBtn.Margin = new Thickness(0, 0, 8, 0);
        clearBtn.Click += (_, _) =>
        {
            store.ClearAll();
            RefreshCards();
            notify?.Invoke("已清空截图历史。");
        };

        var closeBtn = BuildActionButton("关闭", primary: false, danger: true);
        closeBtn.Click += (_, _) => Close();

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightBtns.Children.Add(newShotBtn);
        rightBtns.Children.Add(clearBtn);
        rightBtns.Children.Add(closeBtn);

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);
        header.Children.Add(leftTitle);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };

        cardsPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        emptyText = new TextBlock
        {
            Text = "暂无截图历史。\n按快捷键或 Ctrl + 拖拽悬浮球截图后，最近 15 张截图会自动保存在这里。",
            Foreground = new SolidColorBrush(Color.FromArgb(155, 255, 255, 255)),
            FontSize = 13,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = cardsPanel
        };
        var bodyHost = new Grid();
        bodyHost.Children.Add(scroll);
        bodyHost.Children.Add(emptyText);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(bodyHost, 1);
        layout.Children.Add(header);
        layout.Children.Add(bodyHost);

        Content = new Border
        {
            Margin = new Thickness(14),
            Background = new SolidColorBrush(Color.FromArgb(245, 20, 23, 33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(18, 15, 18, 16),
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Opacity = 0.48 },
            Child = layout
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        RefreshCards();
    }

    internal void RefreshCards()
    {
        cardsPanel.Children.Clear();
        var items = store.LoadItems();
        countText.Text = $"最近 {items.Count} / 15 张";
        emptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in items)
            cardsPanel.Children.Add(BuildCard(item));
    }

    private Border BuildCard(ScreenshotHistoryItem item)
    {
        var path = store.GetImagePath(item);
        var thumb = LoadThumbnail(path);

        var img = new Image
        {
            Source = thumb,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var imgBox = new Border
        {
            Height = 112,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(210, 12, 14, 20)),
            ClipToBounds = true,
            Child = img,
            Cursor = Cursors.Hand,
            ToolTip = "双击直接重新钉到桌面"
        };
        imgBox.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && ScreenshotHistoryStore.LoadBitmap(path) is { } full)
            {
                pinBitmap(full);
                ScreenshotToastWindow.ShowToast("已重新贴图到桌面", $"{full.PixelWidth} × {full.PixelHeight} px");
            }
        };

        var timeLabel = item.CreatedAt.LocalDateTime.Date == DateTime.Today
            ? $"今天 {item.CreatedAt.LocalDateTime:HH:mm}"
            : item.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm");
        var meta = new TextBlock
        {
            Text = $"{timeLabel} · {item.PixelWidth}×{item.PixelHeight}",
            Foreground = new SolidColorBrush(Color.FromArgb(185, 255, 255, 255)),
            FontFamily = new FontFamily("Consolas, Segoe UI Variable Text"),
            FontSize = 11,
            Margin = new Thickness(2, 7, 2, 6),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var pinBtn = BuildCardChip("贴图", accent: true);
        pinBtn.Click += (_, _) =>
        {
            if (ScreenshotHistoryStore.LoadBitmap(path) is { } full)
            {
                pinBitmap(full);
                ScreenshotToastWindow.ShowToast("已重新贴图到桌面", $"{full.PixelWidth} × {full.PixelHeight} px");
            }
        };

        var copyBtn = BuildCardChip("复制");
        copyBtn.Click += (_, _) =>
        {
            if (ScreenshotHistoryStore.LoadBitmap(path) is { } full)
            {
                try
                {
                    Clipboard.SetImage(full);
                    ScreenshotToastWindow.ShowToast("已复制到剪贴板", $"{full.PixelWidth} × {full.PixelHeight} px");
                }
                catch (ExternalException) { }
            }
        };

        var ocrBtn = BuildCardChip("识字");
        ocrBtn.Click += (_, _) =>
        {
            if (ScreenshotHistoryStore.LoadBitmap(path) is not { } full)
                return;
            var win = new OcrResultWindow(
                sourceBitmap: full,
                notify: notify,
                pinBitmap: pinBitmap,
                getOcrMode: getOcrMode,
                setOcrMode: setOcrMode,
                getDeepSeekConfig: getDeepSeekConfig);
            win.Show();
            win.Activate();
        };

        var delBtn = BuildCardChip("×", danger: true);
        delBtn.ToolTip = "删除此条历史";
        delBtn.Click += (_, _) =>
        {
            store.Delete(item.Id);
            RefreshCards();
        };

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
        btnRow.Children.Add(pinBtn);
        btnRow.Children.Add(copyBtn);
        btnRow.Children.Add(ocrBtn);
        btnRow.Children.Add(delBtn);

        var cardStack = new StackPanel();
        cardStack.Children.Add(imgBox);
        cardStack.Children.Add(meta);
        cardStack.Children.Add(btnRow);

        return new Border
        {
            Width = 216,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromArgb(200, 30, 34, 48)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = cardStack
        };
    }

    private static BitmapImage? LoadThumbnail(string filePath)
    {
        if (!File.Exists(filePath))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 320;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static Button BuildActionButton(string label, bool primary, bool danger = false)
    {
        var bg = primary
            ? new SolidColorBrush(Color.FromRgb(0x4F, 0x8E, 0xF7))
            : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        var hover = primary
            ? new SolidColorBrush(Color.FromRgb(0x3B, 0x7A, 0xE8))
            : danger
                ? new SolidColorBrush(Color.FromArgb(200, 239, 68, 68))
                : new SolidColorBrush(Color.FromArgb(54, 255, 255, 255));

        var btn = new Button
        {
            Content = label,
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(12, 5, 12, 5),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = bg
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        var trigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        trigger.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Bg"));
        tpl.Triggers.Add(trigger);
        btn.Template = tpl;
        return btn;
    }

    private static Button BuildCardChip(string label, bool accent = false, bool danger = false)
    {
        var bg = accent
            ? new SolidColorBrush(Color.FromArgb(215, 79, 142, 247))
            : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        var hover = accent
            ? new SolidColorBrush(Color.FromRgb(0x3B, 0x7A, 0xE8))
            : danger
                ? new SolidColorBrush(Color.FromArgb(210, 239, 68, 68))
                : new SolidColorBrush(Color.FromArgb(62, 255, 255, 255));

        var btn = new Button
        {
            Content = label,
            Foreground = Brushes.White,
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 5, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = bg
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
        var trigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        trigger.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Bg"));
        tpl.Triggers.Add(trigger);
        btn.Template = tpl;
        return btn;
    }
}
