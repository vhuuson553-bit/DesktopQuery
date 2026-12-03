using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DesktopSearch;

// PicRope 风格悬浮贴图窗：
// - 拖拽四条边（上/下/左/右）：自由单独调整宽度或高度
// - 拖拽四个角：默认等比缩放（按住 Shift 也可自由拉宽高）
// - 点击右上角尺寸标签或右键「设置具体宽高…」：直接输入精确宽度和高度像素（可选锁定/解锁比例）
// - 滚轮缩放 / Ctrl+滚轮调透明度 / 双击复制 / Esc 关闭
internal sealed class PinnedScreenshotWindow : Window
{
    private enum ResizeEdge { None, NW, N, NE, E, SE, S, SW, W }

    private const double OuterMargin = 14;
    private const double EdgeHitZone = 10;
    private const double MinDimension = 48;
    private const double MaxScale = 4.0;

    private readonly BitmapSource image;
    private readonly int pinIndex;
    private readonly double baseWidth;
    private readonly double baseHeight;
    private readonly double maxWidth;
    private readonly double maxHeight;
    private readonly Border frame;
    private readonly Image imageView;
    private readonly Border indexBadge;
    private readonly Border hoverBar;
    private readonly Border capsuleBar;
    private readonly TextBlock sizePillLabel;
    private readonly System.Windows.Shapes.Path resizeGrip;
    private readonly Border hudBadge;
    private readonly TextBlock hudText;
    private readonly DispatcherTimer hudTimer;
    private readonly Action<string>? notify;
    private readonly Func<OcrEngineMode>? getOcrMode;
    private readonly Action<OcrEngineMode>? setOcrMode;
    private readonly Func<DeepSeekConfig>? getDeepSeekConfig;

    private double currentWidth;
    private double currentHeight;
    private bool isCollapsedCapsule;
    private double expandedWidth;
    private double expandedHeight;
    private ResizeEdge activeResize = ResizeEdge.None;
    private Point resizeStartScreenDip;
    private Rect resizeStartFrameRect;

    internal int PinIndex => pinIndex;

    internal PinnedScreenshotWindow(BitmapSource image, Rect initialDipBounds, int pinIndex = 1, Action<string>? notify = null,
        Action? startNewScreenshot = null, Func<int>? getPinCount = null, Action? closeAllPins = null,
        Action? toggleAllPinsVisibility = null, Action? openHistory = null,
        Func<OcrEngineMode>? getOcrMode = null, Action<OcrEngineMode>? setOcrMode = null,
        Func<DeepSeekConfig>? getDeepSeekConfig = null)
    {
        this.image = image;
        this.pinIndex = Math.Max(1, pinIndex);
        this.notify = notify;
        this.getOcrMode = getOcrMode;
        this.setOcrMode = setOcrMode;
        this.getDeepSeekConfig = getDeepSeekConfig;
        baseWidth = Math.Max(MinDimension, Math.Round(initialDipBounds.Width));
        baseHeight = Math.Max(MinDimension, Math.Round(initialDipBounds.Height));
        currentWidth = baseWidth;
        currentHeight = baseHeight;
        maxWidth = Math.Max(baseWidth * MaxScale, 3840);
        maxHeight = Math.Max(baseHeight * MaxScale, 2160);

        Title = $"贴图 #{this.pinIndex} ({(int)Math.Round(currentWidth)}×{(int)Math.Round(currentHeight)})";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = true;
        ResizeMode = ResizeMode.CanMinimize;
        if (Application.Current?.MainWindow?.Icon is { } appIcon)
            Icon = appIcon;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

        Left = Math.Round(initialDipBounds.Left - OuterMargin);
        Top = Math.Round(initialDipBounds.Top - OuterMargin);
        Width = currentWidth + OuterMargin * 2;
        Height = currentHeight + OuterMargin * 2;

        imageView = new Image
        {
            Source = image,
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(imageView, BitmapScalingMode.HighQuality);

        // 悬停右上角迷你玻璃操作胶囊：- 宽×高 + | 复制 保存 关闭
        sizePillLabel = new TextBlock
        {
            Text = FormatSizePill(),
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var sizeEditBtn = new Button
        {
            Height = 24,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(1, 0, 1, 0),
            ToolTip = "点击输入具体宽度和高度",
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = sizePillLabel,
            Template = BuildMiniButtonTemplate(isClose: false)
        };
        sizeEditBtn.Click += (_, _) => OpenCustomSizeDialog();

        var hoverStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        hoverStack.Children.Add(BuildMiniAction("M5,12 H19", "缩小 (滚轮下 / -)", () => StepZoom(1.0 / 1.15)));
        hoverStack.Children.Add(sizeEditBtn);
        hoverStack.Children.Add(BuildMiniAction("M12,5 V19 M5,12 H19", "放大 (滚轮上 / +)", () => StepZoom(1.15)));
        hoverStack.Children.Add(new Border
        {
            Width = 1,
            Height = 13,
            Margin = new Thickness(4, 0, 4, 0),
            Background = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center
        });
        hoverStack.Children.Add(BuildMiniAction("M4,7 V4 H7 M17,4 H20 V7 M20,17 V20 H17 M7,20 H4 V17 M8,9 H16 M12,9 V16",
            "离线提取文字 OCR (Ctrl+O)", () => _ = ExtractTextAsync()));
        hoverStack.Children.Add(BuildMiniAction("M8,4 H17 A2,2 0 0 1 19,6 V15 M5,8 H14 A2,2 0 0 1 16,10 V19 A2,2 0 0 1 14,21 H5 A2,2 0 0 1 3,19 V10 A2,2 0 0 1 5,8 Z",
            "复制图片 (双击 / Ctrl+C)", CopyImage));
        hoverStack.Children.Add(BuildMiniAction("M5,4 H16 L20,8 V19 A1,1 0 0 1 19,20 H5 A1,1 0 0 1 4,19 V5 A1,1 0 0 1 5,4 Z M8,4 V9 H15 V4 M8,20 V13 H16 V20",
            "另存为 PNG (Ctrl+S)", SaveImage));
        hoverStack.Children.Add(BuildMiniAction("M5,17 H19",
            "最小化到任务栏 (Ctrl+M)", MinimizeToTaskbar));
        hoverStack.Children.Add(BuildMiniAction("M4,14 H10 V20 M20,10 H14 V4 M14,10 L21,3 M10,14 L3,21",
            "折叠 / 展开迷你胶囊 (Ctrl+Space)", ToggleCollapseToCapsule));
        hoverStack.Children.Add(BuildMiniAction("M6,6 L18,18 M18,6 L6,18",
            "关闭贴图 (Esc)", Close, isClose: true));

        hoverBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(242, 22, 25, 35)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(5, 3, 5, 3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(7),
            Opacity = 0,
            IsHitTestVisible = false,
            Cursor = Cursors.Arrow,
            Child = hoverStack,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35 }
        };
        hoverBar.MouseLeftButtonDown += (_, e) => e.Handled = true;

        // 左上角贴图序号徽章（#1、#2、#3…），多张贴图同时在桌面时一眼区分顺序
        var badgeDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        var badgeNum = new TextBlock
        {
            Text = $"#{this.pinIndex}",
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        badgePanel.Children.Add(badgeDot);
        badgePanel.Children.Add(badgeNum);
        indexBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(218, 22, 25, 35)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(7),
            IsHitTestVisible = false,
            Child = badgePanel
        };

        // 右下角悬停拖拽缩放视觉提示角标
        resizeGrip = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M10,14 L14,10 M6,14 L14,6"),
            Width = 14,
            Height = 14,
            Stroke = new SolidColorBrush(Color.FromRgb(0x4F, 0x8E, 0xF7)),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 4, 4),
            Opacity = 0,
            IsHitTestVisible = false
        };

        // 居中缩放/尺寸/透明度/复制反馈 HUD 徽章
        hudText = new TextBlock
        {
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas, Segoe UI Variable Text, Microsoft YaHei UI"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        hudBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(224, 18, 20, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0,
            Child = hudText
        };

        // 折叠态 112×46 迷你胶囊栏（显示 #N、展开与关闭按钮）
        var capsuleDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        var capsuleLabel = new TextBlock
        {
            Text = $"#{this.pinIndex}",
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var capsuleTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        capsuleTitle.Children.Add(capsuleDot);
        capsuleTitle.Children.Add(capsuleLabel);

        var capsuleExpandBtn = BuildMiniAction(
            "M15,3 H21 V9 M9,21 H3 V15 M21,3 L14,10 M3,21 L10,14",
            "展开原图 (双击 / Ctrl+Space)",
            ToggleCollapseToCapsule);
        capsuleExpandBtn.Width = 24;
        capsuleExpandBtn.Margin = new Thickness(0);

        var capsuleCloseBtn = BuildMiniAction(
            "M6,6 L18,18 M18,6 L6,18",
            "关闭贴图 (Esc)",
            Close,
            isClose: true);
        capsuleCloseBtn.Width = 24;
        capsuleCloseBtn.Margin = new Thickness(2, 0, 0, 0);

        var capsuleGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        capsuleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        capsuleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        capsuleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(capsuleTitle, 0);
        Grid.SetColumn(capsuleExpandBtn, 1);
        Grid.SetColumn(capsuleCloseBtn, 2);
        capsuleGrid.Children.Add(capsuleTitle);
        capsuleGrid.Children.Add(capsuleExpandBtn);
        capsuleGrid.Children.Add(capsuleCloseBtn);

        capsuleBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(242, 22, 25, 35)),
            Padding = new Thickness(8, 0, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            Child = capsuleGrid
        };

        var innerGrid = new Grid
        {
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };
        innerGrid.Children.Add(imageView);
        innerGrid.Children.Add(indexBadge);
        innerGrid.Children.Add(hoverBar);
        innerGrid.Children.Add(resizeGrip);
        innerGrid.Children.Add(capsuleBar);
        innerGrid.Children.Add(hudBadge);

        frame = new Border
        {
            Margin = new Thickness(OuterMargin),
            CornerRadius = new CornerRadius(5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            Child = innerGrid,
            Cursor = Cursors.SizeAll,
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.34 }
        };

        var menu = new ContextMenu();
        var ocrItem = new MenuItem { Header = "提取文字 (离线 OCR)", InputGestureText = "Ctrl+O" };
        ocrItem.Click += (_, _) => _ = ExtractTextAsync(autoTranslate: false);
        menu.Items.Add(ocrItem);

        var translateItem = new MenuItem { Header = "提取文字并翻译", InputGestureText = "Ctrl+Shift+O" };
        translateItem.Click += (_, _) => _ = ExtractTextAsync(autoTranslate: true);
        menu.Items.Add(translateItem);

        var copyItem = new MenuItem { Header = "复制图片", InputGestureText = "Ctrl+C" };
        copyItem.Click += (_, _) => CopyImage();
        menu.Items.Add(copyItem);

        var saveItem = new MenuItem { Header = "另存为 PNG…", InputGestureText = "Ctrl+S" };
        saveItem.Click += (_, _) => SaveImage();
        menu.Items.Add(saveItem);

        menu.Items.Add(new Separator());
        var customSizeItem = new MenuItem { Header = "设置具体宽高…" };
        customSizeItem.Click += (_, _) => OpenCustomSizeDialog();
        menu.Items.Add(customSizeItem);

        var zoomInItem = new MenuItem { Header = "放大 (+15%)", InputGestureText = "+" };
        zoomInItem.Click += (_, _) => StepZoom(1.15);
        menu.Items.Add(zoomInItem);

        var zoomOutItem = new MenuItem { Header = "缩小 (-15%)", InputGestureText = "-" };
        zoomOutItem.Click += (_, _) => StepZoom(1.0 / 1.15);
        menu.Items.Add(zoomOutItem);

        var resetItem = new MenuItem { Header = "还原原始尺寸与透明度", InputGestureText = "0" };
        resetItem.Click += (_, _) => ResetView();
        menu.Items.Add(resetItem);

        menu.Items.Add(new Separator());
        if (startNewScreenshot is not null)
        {
            var newPinItem = new MenuItem { Header = "再截一张贴图" };
            newPinItem.Click += (_, _) => startNewScreenshot();
            menu.Items.Add(newPinItem);
        }
        if (openHistory is not null)
        {
            var historyItem = new MenuItem { Header = "截图历史…" };
            historyItem.Click += (_, _) => openHistory();
            menu.Items.Add(historyItem);
        }
        if (toggleAllPinsVisibility is not null)
        {
            var toggleAllItem = new MenuItem { Header = "隐藏全部贴图" };
            toggleAllItem.Click += (_, _) => toggleAllPinsVisibility();
            menu.Items.Add(toggleAllItem);
        }

        var minimizeItem = new MenuItem { Header = "最小化到任务栏", InputGestureText = "Ctrl+M" };
        minimizeItem.Click += (_, _) => MinimizeToTaskbar();
        menu.Items.Add(minimizeItem);

        var collapseItem = new MenuItem { Header = "折叠 / 展开迷你胶囊", InputGestureText = "Ctrl+Space" };
        collapseItem.Click += (_, _) => ToggleCollapseToCapsule();
        menu.Items.Add(collapseItem);

        var closeItem = new MenuItem { Header = "关闭当前贴图", InputGestureText = "Esc" };
        closeItem.Click += (_, _) => Close();
        menu.Items.Add(closeItem);

        if (closeAllPins is not null)
        {
            var closeAllItem = new MenuItem { Header = "关闭全部贴图" };
            closeAllItem.Click += (_, _) => closeAllPins();
            menu.Opened += (_, _) =>
            {
                var count = getPinCount?.Invoke() ?? 1;
                closeAllItem.Header = $"关闭全部贴图（共 {count} 张）";
                closeAllItem.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            };
            menu.Items.Add(closeAllItem);
        }

        frame.ContextMenu = menu;
        Content = frame;

        hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        hudTimer.Tick += (_, _) =>
        {
            hudTimer.Stop();
            hudBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)));
        };

        MouseEnter += (_, _) => SetHoverChrome(true);
        MouseLeave += (_, _) =>
        {
            if (activeResize == ResizeEdge.None)
                SetHoverChrome(false);
        };

        MouseMove += OnPinMouseMove;
        MouseLeftButtonDown += OnPinMouseLeftButtonDown;
        MouseLeftButtonUp += OnPinMouseLeftButtonUp;

        PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.08 : -0.08), 0.25, 1.0);
                ShowHud($"透明度 {(int)Math.Round(Opacity * 100)}%");
            }
            else
            {
                var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
                StepZoom(factor);
            }
            e.Handled = true;
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal)
            {
                Topmost = true;
                Activate();
            }
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ToggleCollapseToCapsule();
                e.Handled = true;
            }
            else if (e.Key == Key.O && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                _ = ExtractTextAsync(autoTranslate: true);
                e.Handled = true;
            }
            else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _ = ExtractTextAsync(autoTranslate: false);
                e.Handled = true;
            }
            else if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Control)
            {
                MinimizeToTaskbar();
                e.Handled = true;
            }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CopyImage();
                e.Handled = true;
            }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SaveImage();
                e.Handled = true;
            }
            else if (e.Key is Key.OemPlus or Key.Add)
            {
                StepZoom(1.15);
                e.Handled = true;
            }
            else if (e.Key is Key.OemMinus or Key.Subtract)
            {
                StepZoom(1.0 / 1.15);
                e.Handled = true;
            }
            else if (e.Key is Key.D0 or Key.NumPad0)
            {
                ResetView();
                e.Handled = true;
            }
        };
    }

    private ResizeEdge HitTestEdge(Point windowPos)
    {
        var left = OuterMargin;
        var top = OuterMargin;
        var right = ActualWidth - OuterMargin;
        var bottom = ActualHeight - OuterMargin;
        if (right <= left || bottom <= top)
            return ResizeEdge.None;

        var nearL = Math.Abs(windowPos.X - left) <= EdgeHitZone && windowPos.Y >= top - EdgeHitZone && windowPos.Y <= bottom + EdgeHitZone;
        var nearR = Math.Abs(windowPos.X - right) <= EdgeHitZone && windowPos.Y >= top - EdgeHitZone && windowPos.Y <= bottom + EdgeHitZone;
        var nearT = Math.Abs(windowPos.Y - top) <= EdgeHitZone && windowPos.X >= left - EdgeHitZone && windowPos.X <= right + EdgeHitZone;
        var nearB = Math.Abs(windowPos.Y - bottom) <= EdgeHitZone && windowPos.X >= left - EdgeHitZone && windowPos.X <= right + EdgeHitZone;

        if (nearL && nearT) return ResizeEdge.NW;
        if (nearR && nearT) return ResizeEdge.NE;
        if (nearR && nearB) return ResizeEdge.SE;
        if (nearL && nearB) return ResizeEdge.SW;
        if (nearT) return ResizeEdge.N;
        if (nearB) return ResizeEdge.S;
        if (nearL) return ResizeEdge.W;
        if (nearR) return ResizeEdge.E;
        return ResizeEdge.None;
    }

    private void OnPinMouseMove(object sender, MouseEventArgs e)
    {
        if (activeResize != ResizeEdge.None)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndDragResize();
                return;
            }
            ApplyDragResize();
            return;
        }

        if (hoverBar.IsMouseOver)
        {
            frame.Cursor = Cursors.Arrow;
            return;
        }

        if (isCollapsedCapsule)
        {
            frame.Cursor = Cursors.SizeAll;
            return;
        }

        var edge = HitTestEdge(e.GetPosition(this));
        frame.Cursor = edge switch
        {
            ResizeEdge.NW or ResizeEdge.SE => Cursors.SizeNWSE,
            ResizeEdge.NE or ResizeEdge.SW => Cursors.SizeNESW,
            ResizeEdge.N or ResizeEdge.S => Cursors.SizeNS,
            ResizeEdge.E or ResizeEdge.W => Cursors.SizeWE,
            _ => Cursors.SizeAll
        };
    }

    private void OnPinMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (hoverBar.IsMouseOver)
            return;

        if (!isCollapsedCapsule)
        {
            var edge = HitTestEdge(e.GetPosition(this));
            if (edge != ResizeEdge.None)
            {
                activeResize = edge;
                resizeStartScreenDip = CursorScreenDip();
                resizeStartFrameRect = new Rect(Left + OuterMargin, Top + OuterMargin, currentWidth, currentHeight);
                CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        if (e.ClickCount == 2)
        {
            if (isCollapsedCapsule)
                ToggleCollapseToCapsule();
            else
                CopyImage();
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnPinMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (activeResize != ResizeEdge.None)
        {
            EndDragResize();
            e.Handled = true;
        }
    }

    private void EndDragResize()
    {
        activeResize = ResizeEdge.None;
        ReleaseMouseCapture();
        if (!IsMouseOver)
            SetHoverChrome(false);
    }

    private void ApplyDragResize()
    {
        var cur = CursorScreenDip();
        var dx = cur.X - resizeStartScreenDip.X;
        var dy = cur.Y - resizeStartScreenDip.Y;
        var startW = Math.Max(1.0, resizeStartFrameRect.Width);
        var startH = Math.Max(1.0, resizeStartFrameRect.Height);

        var isCorner = activeResize is ResizeEdge.NW or ResizeEdge.NE or ResizeEdge.SE or ResizeEdge.SW;
        var keepAspect = isCorner && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        double newW = startW;
        double newH = startH;

        if (keepAspect)
        {
            var ratioX = activeResize is ResizeEdge.NE or ResizeEdge.SE ? (startW + dx) / startW : (startW - dx) / startW;
            var ratioY = activeResize is ResizeEdge.SE or ResizeEdge.SW ? (startH + dy) / startH : (startH - dy) / startH;
            var scale = Math.Abs(ratioX - 1.0) >= Math.Abs(ratioY - 1.0) ? ratioX : ratioY;
            var minScale = Math.Max(MinDimension / startW, MinDimension / startH);
            var maxScale = Math.Min(maxWidth / startW, maxHeight / startH);
            scale = minScale <= maxScale ? Math.Clamp(scale, minScale, maxScale) : 1.0;
            newW = Math.Round(startW * scale);
            newH = Math.Round(startH * scale);
        }
        else
        {
            // 四条边拖拽（或按住 Shift 拖四角）：自由单独调整宽度与高度
            if (activeResize is ResizeEdge.E or ResizeEdge.NE or ResizeEdge.SE)
                newW = Math.Round(Math.Clamp(startW + dx, MinDimension, maxWidth));
            else if (activeResize is ResizeEdge.W or ResizeEdge.NW or ResizeEdge.SW)
                newW = Math.Round(Math.Clamp(startW - dx, MinDimension, maxWidth));

            if (activeResize is ResizeEdge.S or ResizeEdge.SE or ResizeEdge.SW)
                newH = Math.Round(Math.Clamp(startH + dy, MinDimension, maxHeight));
            else if (activeResize is ResizeEdge.N or ResizeEdge.NW or ResizeEdge.NE)
                newH = Math.Round(Math.Clamp(startH - dy, MinDimension, maxHeight));
        }

        double newFrameLeft = activeResize is ResizeEdge.W or ResizeEdge.NW or ResizeEdge.SW
            ? resizeStartFrameRect.Right - newW
            : resizeStartFrameRect.Left;
        double newFrameTop = activeResize is ResizeEdge.N or ResizeEdge.NW or ResizeEdge.NE
            ? resizeStartFrameRect.Bottom - newH
            : resizeStartFrameRect.Top;

        currentWidth = newW;
        currentHeight = newH;
        Left = Math.Round(newFrameLeft - OuterMargin);
        Top = Math.Round(newFrameTop - OuterMargin);
        Width = currentWidth + OuterMargin * 2;
        Height = currentHeight + OuterMargin * 2;
        UpdateSizeIndicators(showHud: true);
    }

    private Point CursorScreenDip()
    {
        if (!GetCursorPos(out var pt))
            return new Point(Left, Top);
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target)
            return target.TransformFromDevice.Transform(new Point(pt.X, pt.Y));
        return new Point(pt.X, pt.Y);
    }

    private void StepZoom(double factor)
    {
        if (isCollapsedCapsule)
            return;
        var minFactor = Math.Max(MinDimension / currentWidth, MinDimension / currentHeight);
        var maxFactor = Math.Min(maxWidth / currentWidth, maxHeight / currentHeight);
        var clamped = minFactor <= maxFactor ? Math.Clamp(factor, minFactor, maxFactor) : 1.0;
        SetDimensions(Math.Round(currentWidth * clamped), Math.Round(currentHeight * clamped), keepCenter: true);
    }

    private void ResetView()
    {
        Opacity = 1.0;
        SetDimensions(baseWidth, baseHeight, keepCenter: true);
    }

    private void SetDimensions(double width, double height, bool keepCenter)
    {
        var centerX = Left + Width * 0.5;
        var centerY = Top + Height * 0.5;
        currentWidth = Math.Round(Math.Clamp(width, MinDimension, maxWidth));
        currentHeight = Math.Round(Math.Clamp(height, MinDimension, maxHeight));
        Width = currentWidth + OuterMargin * 2;
        Height = currentHeight + OuterMargin * 2;
        if (keepCenter)
        {
            Left = Math.Round(centerX - Width * 0.5);
            Top = Math.Round(centerY - Height * 0.5);
        }
        UpdateSizeIndicators(showHud: true);
    }

    private string FormatSizePill() => $"{(int)Math.Round(currentWidth)}×{(int)Math.Round(currentHeight)}";

    private void MinimizeToTaskbar()
    {
        SetHoverChrome(false);
        WindowState = WindowState.Minimized;
    }

    private void UpdateSizeIndicators(bool showHud)
    {
        sizePillLabel.Text = FormatSizePill();
        Title = $"贴图 #{pinIndex} ({sizePillLabel.Text})";
        if (!showHud)
            return;
        var wRatio = currentWidth / baseWidth;
        var hRatio = currentHeight / baseHeight;
        var hud = Math.Abs(wRatio - hRatio) < 0.02
            ? $"{(int)Math.Round(currentWidth)} × {(int)Math.Round(currentHeight)} ({(int)Math.Round(wRatio * 100)}%)"
            : $"{(int)Math.Round(currentWidth)} × {(int)Math.Round(currentHeight)}";
        ShowHud(hud);
    }

    private void OpenCustomSizeDialog()
    {
        var dialog = new PinSizeDialog(currentWidth, currentHeight, baseWidth, baseHeight, MinDimension, maxWidth, maxHeight)
        {
            Owner = this
        };
        if (dialog.ShowDialog() == true)
            SetDimensions(dialog.SelectedWidth, dialog.SelectedHeight, keepCenter: true);
    }

    private void SetHoverChrome(bool hovered)
    {
        frame.BorderBrush = hovered
            ? new SolidColorBrush(Color.FromRgb(0x4F, 0x8E, 0xF7))
            : new SolidColorBrush(Color.FromArgb(95, 255, 255, 255));
        frame.BorderThickness = new Thickness(hovered ? 1.5 : 1);
        if (isCollapsedCapsule)
        {
            hoverBar.IsHitTestVisible = false;
            return;
        }
        hoverBar.IsHitTestVisible = hovered;
        hoverBar.BeginAnimation(OpacityProperty, new DoubleAnimation(hovered ? 1 : 0, TimeSpan.FromMilliseconds(130)));
        resizeGrip.BeginAnimation(OpacityProperty, new DoubleAnimation(hovered ? 0.9 : 0, TimeSpan.FromMilliseconds(130)));
    }

    private void ShowHud(string text)
    {
        hudText.Text = text;
        hudBadge.BeginAnimation(OpacityProperty, null);
        hudBadge.Opacity = 1;
        hudTimer.Stop();
        hudTimer.Start();
    }

    private static ControlTemplate BuildMiniButtonTemplate(bool isClose)
    {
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
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            isClose ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)) : new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            "Bg"));
        tpl.Triggers.Add(hover);
        return tpl;
    }

    private static Button BuildMiniAction(string pathData, string tooltip, Action onClick, bool isClose = false)
    {
        // 统一放入 24×24 画布并用 Viewbox 等比缩放，避免单横线 "-" 等 0 高度路径被 Stretch 压扁或裁切
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = Brushes.White,
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        });
        var viewbox = new Viewbox
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
        var btn = new Button
        {
            Width = 26,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(1, 0, 1, 0),
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = viewbox,
            Template = BuildMiniButtonTemplate(isClose)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void ToggleCollapseToCapsule()
    {
        if (!isCollapsedCapsule)
        {
            if (activeResize != ResizeEdge.None)
                EndDragResize();
            expandedWidth = currentWidth;
            expandedHeight = currentHeight;
            isCollapsedCapsule = true;
            currentWidth = 112;
            currentHeight = 46;
            Width = currentWidth + OuterMargin * 2;
            Height = currentHeight + OuterMargin * 2;
            frame.CornerRadius = new CornerRadius(14);
            imageView.Visibility = Visibility.Collapsed;
            indexBadge.Visibility = Visibility.Collapsed;
            hoverBar.Visibility = Visibility.Collapsed;
            hoverBar.IsHitTestVisible = false;
            resizeGrip.Visibility = Visibility.Collapsed;
            capsuleBar.Visibility = Visibility.Visible;
            hudTimer.Stop();
            hudBadge.BeginAnimation(OpacityProperty, null);
            hudBadge.Opacity = 0;
        }
        else
        {
            isCollapsedCapsule = false;
            currentWidth = Math.Max(MinDimension, expandedWidth > 0 ? expandedWidth : baseWidth);
            currentHeight = Math.Max(MinDimension, expandedHeight > 0 ? expandedHeight : baseHeight);
            Width = currentWidth + OuterMargin * 2;
            Height = currentHeight + OuterMargin * 2;
            frame.CornerRadius = new CornerRadius(5);
            capsuleBar.Visibility = Visibility.Collapsed;
            imageView.Visibility = Visibility.Visible;
            indexBadge.Visibility = Visibility.Visible;
            hoverBar.Visibility = Visibility.Visible;
            resizeGrip.Visibility = Visibility.Visible;
            SetHoverChrome(IsMouseOver);
            ShowHud("已展开原图");
        }
        sizePillLabel.Text = FormatSizePill();
        Title = $"贴图 #{pinIndex} ({(int)Math.Round(currentWidth)}×{(int)Math.Round(currentHeight)})";
    }

    private void CopyImage()
    {
        try
        {
            Clipboard.SetImage(image);
            ShowHud("已复制 ✓");
            notify?.Invoke("已复制贴图到剪贴板。");
        }
        catch (ExternalException)
        {
            ShowHud("剪贴板被占用");
            notify?.Invoke("剪贴板暂时被占用，请重试。");
        }
    }

    private Task ExtractTextAsync(bool autoTranslate = false)
    {
        var win = new OcrResultWindow(
            sourceBitmap: image,
            notify: notify,
            getOcrMode: getOcrMode,
            setOcrMode: setOcrMode,
            getDeepSeekConfig: getDeepSeekConfig,
            autoTranslate: autoTranslate);
        win.Show();
        win.Activate();
        return Task.CompletedTask;
    }

    private void SaveImage()
    {
        var dialog = new SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
            FileName = $"DesktopQuery_截图_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            SaveBitmapToFile(image, dialog.FileName);
            ShowHud("已保存 ✓");
            notify?.Invoke($"已保存截图到「{System.IO.Path.GetFileName(dialog.FileName)}」。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notify?.Invoke("保存截图失败，请检查目标目录权限。");
        }
    }

    internal static void SaveBitmapToFile(BitmapSource bitmap, string filePath)
    {
        BitmapEncoder encoder = System.IO.Path.GetExtension(filePath).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            ? new JpegBitmapEncoder { QualityLevel = 95 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(filePath);
        encoder.Save(stream);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint pt);

    // 精确宽高调整弹窗（支持锁定/解锁宽高比 + 一键还原原始尺寸）
    private sealed class PinSizeDialog : Window
    {
        private readonly TextBox widthBox;
        private readonly TextBox heightBox;
        private readonly CheckBox lockRatioBox;
        private readonly double aspectRatio;
        private readonly double minDim;
        private readonly double maxW;
        private readonly double maxH;
        private bool syncing;

        public double SelectedWidth { get; private set; }
        public double SelectedHeight { get; private set; }

        public PinSizeDialog(double curW, double curH, double origW, double origH, double minDim, double maxW, double maxH)
        {
            aspectRatio = origW / Math.Max(1.0, origH);
            this.minDim = minDim;
            this.maxW = maxW;
            this.maxH = maxH;
            SelectedWidth = curW;
            SelectedHeight = curH;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

            widthBox = BuildNumberBox(((int)Math.Round(curW)).ToString());
            heightBox = BuildNumberBox(((int)Math.Round(curH)).ToString());
            lockRatioBox = new CheckBox
            {
                Content = "锁定宽高比",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
                FontSize = 12,
                Margin = new Thickness(0, 10, 0, 0)
            };

            widthBox.TextChanged += (_, _) =>
            {
                if (syncing || lockRatioBox.IsChecked != true || !double.TryParse(widthBox.Text.Trim(), out var w) || w <= 0)
                    return;
                syncing = true;
                heightBox.Text = ((int)Math.Round(w / aspectRatio)).ToString();
                syncing = false;
            };
            heightBox.TextChanged += (_, _) =>
            {
                if (syncing || lockRatioBox.IsChecked != true || !double.TryParse(heightBox.Text.Trim(), out var h) || h <= 0)
                    return;
                syncing = true;
                widthBox.Text = ((int)Math.Round(h * aspectRatio)).ToString();
                syncing = false;
            };

            var inputs = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var wStack = new StackPanel();
            wStack.Children.Add(new TextBlock { Text = "宽度 (px)", Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
            wStack.Children.Add(widthBox);
            Grid.SetColumn(wStack, 0);

            var times = new TextBlock
            {
                Text = "×",
                Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(8, 0, 8, 7)
            };
            Grid.SetColumn(times, 1);

            var hStack = new StackPanel();
            hStack.Children.Add(new TextBlock { Text = "高度 (px)", Foreground = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
            hStack.Children.Add(heightBox);
            Grid.SetColumn(hStack, 2);

            inputs.Children.Add(wStack);
            inputs.Children.Add(times);
            inputs.Children.Add(hStack);

            var resetBtn = BuildActionButton("还原原始", primary: false);
            resetBtn.Click += (_, _) =>
            {
                syncing = true;
                widthBox.Text = ((int)Math.Round(origW)).ToString();
                heightBox.Text = ((int)Math.Round(origH)).ToString();
                syncing = false;
            };

            var cancelBtn = BuildActionButton("取消", primary: false);
            cancelBtn.Margin = new Thickness(6, 0, 0, 0);
            cancelBtn.Click += (_, _) => DialogResult = false;

            var okBtn = BuildActionButton("应用", primary: true);
            okBtn.Margin = new Thickness(6, 0, 0, 0);
            okBtn.Click += (_, _) => Commit();

            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0)
            };
            footer.Children.Add(resetBtn);
            footer.Children.Add(cancelBtn);
            footer.Children.Add(okBtn);

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = "调整贴图具体宽高",
                Foreground = Brushes.White,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold
            });
            stack.Children.Add(inputs);
            stack.Children.Add(lockRatioBox);
            stack.Children.Add(footer);

            var card = new Border
            {
                Width = 264,
                Margin = new Thickness(14),
                Padding = new Thickness(16, 14, 16, 14),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(Color.FromArgb(245, 22, 25, 35)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = stack,
                Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.44 }
            };
            Content = card;

            Loaded += (_, _) =>
            {
                widthBox.Focus();
                widthBox.SelectAll();
            };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    DialogResult = false;
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    Commit();
                    e.Handled = true;
                }
            };
        }

        private void Commit()
        {
            if (double.TryParse(widthBox.Text.Trim(), out var w) && double.TryParse(heightBox.Text.Trim(), out var h))
            {
                SelectedWidth = Math.Clamp(Math.Round(w), minDim, maxW);
                SelectedHeight = Math.Clamp(Math.Round(h), minDim, maxH);
                DialogResult = true;
            }
        }

        private static TextBox BuildNumberBox(string text) => new()
        {
            Text = text,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1)
        };

        private static Button BuildActionButton(string label, bool primary)
        {
            var btn = new Button
            {
                Content = label,
                Height = 28,
                Padding = new Thickness(11, 0, 11, 0),
                FontSize = 12,
                FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Brushes.White,
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0),
                Background = primary
                    ? new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6))
                    : new SolidColorBrush(Color.FromArgb(34, 255, 255, 255))
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "Bg";
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty,
                primary ? new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)) : new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)),
                "Bg"));
            tpl.Triggers.Add(hover);
            btn.Template = tpl;
            return btn;
        }
    }
}

// 截完图后的轻量非抢焦浮层提示胶囊（不打断切去微信 Ctrl+V，1.8 秒自动淡出）。
internal sealed class ScreenshotToastWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;

    private ScreenshotToastWindow(string title, string? subtitle)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

        var checkCircle = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        checkCircle.Children.Add(new Ellipse { Width = 18, Height = 18, Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)) });
        checkCircle.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M5,9.5 L8,12.5 L13.5,6.5"),
            Stroke = Brushes.White,
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        });

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                Foreground = new SolidColorBrush(Color.FromArgb(185, 255, 255, 255)),
                FontSize = 11.5,
                Margin = new Thickness(0, 1, 0, 0)
            });
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(checkCircle);
        row.Children.Add(textStack);

        var slide = new TranslateTransform(0, 10);
        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(238, 22, 25, 35)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 9, 16, 9),
            Margin = new Thickness(14),
            Child = row,
            Opacity = 0,
            RenderTransform = slide,
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.36 }
        };
        Content = card;

        Loaded += (_, _) =>
        {
            var area = GetCursorMonitorWorkArea();
            Left = Math.Round(area.Left + (area.Width - ActualWidth) * 0.5);
            Top = Math.Round(area.Bottom - ActualHeight - 28);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1750) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
                fade.Completed += (_, _) => Close();
                card.BeginAnimation(OpacityProperty, fade);
            };
            timer.Start();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate);
    }

    internal static void ShowToast(string title, string? subtitle = null)
    {
        try
        {
            var toast = new ScreenshotToastWindow(title, subtitle);
            toast.Show();
        }
        catch { }
    }

    private Rect GetCursorMonitorWorkArea()
    {
        if (GetCursorPos(out var pt))
        {
            var monitor = MonitorFromPoint(pt, 2); // MONITOR_DEFAULTTONEAREST
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var (scaleX, scaleY) = GetMonitorDpiScale(monitor);
                return new Rect(
                    info.rcWork.Left / scaleX,
                    info.rcWork.Top / scaleY,
                    (info.rcWork.Right - info.rcWork.Left) / scaleX,
                    (info.rcWork.Bottom - info.rcWork.Top) / scaleY);
            }
        }
        return SystemParameters.WorkArea;
    }

    private (double ScaleX, double ScaleY) GetMonitorDpiScale(IntPtr monitor)
    {
        try
        {
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch { }

        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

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

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
