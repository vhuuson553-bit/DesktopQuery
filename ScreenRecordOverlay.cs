using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DesktopSearch;

// 专业录屏框选蒙层：支持智能窗口识别悬停自动框选（单击即锁定）+ 自由拖拽框选 + 一键全屏录制。
internal sealed class RecordRegionSelectorWindow : Window
{
    private readonly record struct SmartWindowTarget(string Title, Rect PixelBounds);

    private readonly List<SmartWindowTarget> smartTargets;
    private readonly Path maskPath;
    private readonly RectangleGeometry fullGeometry;
    private readonly Canvas overlayCanvas;
    private readonly Border selectionFrame;
    private readonly Border sizeBadge;
    private readonly TextBlock sizeText;
    private readonly Border actionBar;
    private readonly Border topHintBar;
    private readonly CheckBox microphoneOption;
    private readonly CheckBox systemSoundOption;
    private readonly Ellipse[] cornerHandles = new Ellipse[4];

    private Point dragOrigin;
    private bool dragging;
    private bool selectionLocked;
    private Rect currentDipRect;
    private SmartWindowTarget? hoveredSmartTarget;

    public ScreenCaptureRegion? SelectedRegion { get; private set; }
    public bool IsFullScreenSelection { get; private set; }
    public Rect SelectedDipBounds { get; private set; }
    public RecordingAudioOptions AudioOptions => new(microphoneOption.IsChecked == true, systemSoundOption.IsChecked == true);

    public RecordRegionSelectorWindow()
    {
        smartTargets = CaptureVisibleWindowTargets();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Cursor = Cursors.Cross;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

        var root = new Grid { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };

        // 镂空暗化遮罩：默认全屏柔和暗化，框选后中间完全透明高亮
        fullGeometry = new RectangleGeometry(new Rect(0, 0, Width, Height));
        maskPath = new Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(118, 12, 14, 22)),
            Data = fullGeometry,
            IsHitTestVisible = false
        };
        root.Children.Add(maskPath);

        overlayCanvas = new Canvas();

        selectionFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(2),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        overlayCanvas.Children.Add(selectionFrame);

        for (var i = 0; i < 4; i++)
        {
            var handle = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
                StrokeThickness = 2,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            cornerHandles[i] = handle;
            overlayCanvas.Children.Add(handle);
        }

        sizeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 20, 22, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 4, 9, 4),
            Child = sizeText,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        overlayCanvas.Children.Add(sizeBadge);

        // 框选完成后的悬浮确认条
        var startBtn = BuildDarkAccentButton("开始录制", isPrimaryRed: true);
        startBtn.Click += (_, _) => ConfirmSelection();

        var reselectBtn = BuildDarkAccentButton("重选", isPrimaryRed: false);
        reselectBtn.Click += (_, _) => ClearSelection();

        var fullFromActionBtn = BuildDarkAccentButton("全屏", isPrimaryRed: false);
        fullFromActionBtn.Click += (_, _) => ConfirmFullScreen();

        var cancelFromActionBtn = BuildDarkAccentButton("取消", isPrimaryRed: false);
        cancelFromActionBtn.Click += (_, _) => DialogResult = false;

        var actionPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actionPanel.Children.Add(startBtn);
        actionPanel.Children.Add(reselectBtn);
        actionPanel.Children.Add(fullFromActionBtn);
        actionPanel.Children.Add(cancelFromActionBtn);

        actionBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(238, 22, 24, 33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6, 5, 6, 5),
            Cursor = Cursors.Arrow,
            Child = actionPanel,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.35 }
        };
        actionBar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        overlayCanvas.Children.Add(actionBar);

        root.Children.Add(overlayCanvas);

        // 顶部专业深色提示胶囊条
        var recBadge = new Grid { Width = 14, Height = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        recBadge.Children.Add(new Ellipse { Width = 14, Height = 14, Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), StrokeThickness = 1.4 });
        recBadge.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)) });

        var topFullBtn = BuildDarkAccentButton("全屏录制", isPrimaryRed: true);
        topFullBtn.Margin = new Thickness(12, 0, 4, 0);
        topFullBtn.Click += (_, _) => ConfirmFullScreen();

        var topCancelBtn = BuildDarkAccentButton("取消", isPrimaryRed: false);
        topCancelBtn.Click += (_, _) => DialogResult = false;

        var topPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var selectionHint = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        selectionHint.Children.Add(recBadge);
        selectionHint.Children.Add(new TextBlock
        {
            Text = "移动鼠标智能选窗（单击锁定）或拖拽自定义区域",
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });
        topPanel.Children.Add(selectionHint);

        var audioOptions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        systemSoundOption = BuildAudioOption("电脑声音", isChecked: true);
        microphoneOption = BuildAudioOption("麦克风", isChecked: false);
        audioOptions.Children.Add(systemSoundOption);
        audioOptions.Children.Add(microphoneOption);
        topPanel.Children.Add(audioOptions);

        var topActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topActions.Children.Add(topFullBtn);
        topActions.Children.Add(topCancelBtn);
        topPanel.Children.Add(topActions);

        topHintBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(236, 22, 24, 33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 8, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 22, 0, 0),
            Cursor = Cursors.Arrow,
            Child = topPanel,
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.35 }
        };
        topHintBar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        root.Children.Add(topHintBar);

        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                DialogResult = false;
            else if (e.Key == Key.Enter && currentDipRect.Width >= 32 && currentDipRect.Height >= 32)
                ConfirmSelection();
        };
        MouseLeftButtonDown += OnOverlayMouseDown;
        MouseMove += OnOverlayMouseMove;
        MouseLeftButtonUp += OnOverlayMouseUp;
    }

    private static CheckBox BuildAudioOption(string text, bool isChecked) => new()
    {
        Content = text,
        IsChecked = isChecked,
        Foreground = Brushes.White,
        FontSize = 12.5,
        Margin = new Thickness(12, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button BuildDarkAccentButton(string text, bool isPrimaryRed)
    {
        var btn = new Button
        {
            Content = text,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(3, 0, 3, 0),
            FontSize = 12.5,
            FontWeight = isPrimaryRed ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = Brushes.White,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = isPrimaryRed
                ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
                : new SolidColorBrush(Color.FromArgb(32, 255, 255, 255))
        };

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Surface";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var inner = new FrameworkElementFactory(typeof(StackPanel));
        inner.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        inner.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        inner.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        if (isPrimaryRed)
        {
            var dot = new FrameworkElementFactory(typeof(Ellipse));
            dot.SetValue(FrameworkElement.WidthProperty, 7.0);
            dot.SetValue(FrameworkElement.HeightProperty, 7.0);
            dot.SetValue(Shape.FillProperty, Brushes.White);
            dot.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
            dot.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            inner.AppendChild(dot);
        }

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        inner.AppendChild(cp);
        bd.AppendChild(inner);
        tpl.VisualTree = bd;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            isPrimaryRed ? new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)) : new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)),
            "Surface"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        return btn;
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        dragOrigin = e.GetPosition(this);
        dragging = true;
        selectionLocked = false;
        actionBar.Visibility = Visibility.Collapsed;
        CaptureMouse();
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (dragging)
        {
            if (Math.Abs(pos.X - dragOrigin.X) >= 6 || Math.Abs(pos.Y - dragOrigin.Y) >= 6)
            {
                hoveredSmartTarget = null;
                ShowSelectionVisuals();
                UpdateSelection(new Rect(
                    Math.Min(dragOrigin.X, pos.X),
                    Math.Min(dragOrigin.Y, pos.Y),
                    Math.Abs(dragOrigin.X - pos.X),
                    Math.Abs(dragOrigin.Y - pos.Y)), null);
            }
            return;
        }

        if (selectionLocked)
            return;

        // 智能窗口框选：根据鼠标屏幕坐标匹配最上层可见窗口
        var px = PointToScreen(pos);
        SmartWindowTarget? hit = null;
        foreach (var target in smartTargets)
        {
            if (target.PixelBounds.Contains(px))
            {
                hit = target;
                break;
            }
        }

        if (hit is { } matched)
        {
            hoveredSmartTarget = matched;
            var tlDip = PointFromScreen(new Point(matched.PixelBounds.Left, matched.PixelBounds.Top));
            var brDip = PointFromScreen(new Point(matched.PixelBounds.Right, matched.PixelBounds.Bottom));
            var clamped = new Rect(
                Math.Max(0, tlDip.X),
                Math.Max(0, tlDip.Y),
                Math.Max(0, Math.Min(ActualWidth, brDip.X) - Math.Max(0, tlDip.X)),
                Math.Max(0, Math.Min(ActualHeight, brDip.Y) - Math.Max(0, tlDip.Y)));
            if (clamped.Width >= 32 && clamped.Height >= 32)
            {
                ShowSelectionVisuals();
                UpdateSelection(clamped, matched.Title);
                return;
            }
        }

        hoveredSmartTarget = null;
        HideSelectionVisuals();
    }

    private void OnOverlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!dragging)
            return;
        dragging = false;
        ReleaseMouseCapture();
        var current = e.GetPosition(this);
        var moved = Math.Abs(current.X - dragOrigin.X) >= 6 || Math.Abs(current.Y - dragOrigin.Y) >= 6;

        if (!moved && hoveredSmartTarget is { } smart && currentDipRect.Width >= 32 && currentDipRect.Height >= 32)
        {
            // 单击锁定智能识别的窗口区域
            selectionLocked = true;
            ShowActionBar();
            return;
        }

        if (moved)
        {
            UpdateSelection(new Rect(
                Math.Min(dragOrigin.X, current.X),
                Math.Min(dragOrigin.Y, current.Y),
                Math.Abs(dragOrigin.X - current.X),
                Math.Abs(dragOrigin.Y - current.Y)), null);
        }

        if (currentDipRect.Width < 32 || currentDipRect.Height < 32)
        {
            ClearSelection();
            return;
        }

        selectionLocked = true;
        ShowActionBar();
    }

    private void ShowSelectionVisuals()
    {
        selectionFrame.Visibility = Visibility.Visible;
        sizeBadge.Visibility = Visibility.Visible;
        foreach (var h in cornerHandles)
            h.Visibility = Visibility.Visible;
    }

    private void HideSelectionVisuals()
    {
        currentDipRect = Rect.Empty;
        maskPath.Data = fullGeometry;
        selectionFrame.Visibility = Visibility.Collapsed;
        sizeBadge.Visibility = Visibility.Collapsed;
        foreach (var h in cornerHandles)
            h.Visibility = Visibility.Collapsed;
    }

    private void ShowActionBar()
    {
        actionBar.Visibility = Visibility.Visible;
        actionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var barW = actionBar.DesiredSize.Width;
        var barH = actionBar.DesiredSize.Height;
        var barLeft = Math.Clamp(currentDipRect.Right - barW, 12, Math.Max(12, ActualWidth - barW - 12));
        var barTop = currentDipRect.Bottom + 10 + barH <= ActualHeight
            ? currentDipRect.Bottom + 10
            : Math.Max(12, currentDipRect.Top - barH - 10);
        Canvas.SetLeft(actionBar, barLeft);
        Canvas.SetTop(actionBar, barTop);
    }

    private void UpdateSelection(Rect rect, string? smartWindowTitle)
    {
        currentDipRect = rect;

        // 真·聚光灯镂空：选区内部 100% 原画面透出
        maskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeometry, new RectangleGeometry(currentDipRect));

        Canvas.SetLeft(selectionFrame, currentDipRect.Left - 2);
        Canvas.SetTop(selectionFrame, currentDipRect.Top - 2);
        selectionFrame.Width = currentDipRect.Width + 4;
        selectionFrame.Height = currentDipRect.Height + 4;

        var pts = new Point[]
        {
            new(currentDipRect.Left, currentDipRect.Top),
            new(currentDipRect.Right, currentDipRect.Top),
            new(currentDipRect.Left, currentDipRect.Bottom),
            new(currentDipRect.Right, currentDipRect.Bottom)
        };
        for (var i = 0; i < 4; i++)
        {
            Canvas.SetLeft(cornerHandles[i], pts[i].X - 5);
            Canvas.SetTop(cornerHandles[i], pts[i].Y - 5);
        }

        var topLeftPx = PointToScreen(new Point(currentDipRect.Left, currentDipRect.Top));
        var botRightPx = PointToScreen(new Point(currentDipRect.Right, currentDipRect.Bottom));
        var pw = Math.Max(0, (int)Math.Round(botRightPx.X - topLeftPx.X));
        var ph = Math.Max(0, (int)Math.Round(botRightPx.Y - topLeftPx.Y));
        var label = string.IsNullOrWhiteSpace(smartWindowTitle)
            ? $"{pw} × {ph} px"
            : $"{(smartWindowTitle.Length > 24 ? smartWindowTitle[..24] + "…" : smartWindowTitle)} · {pw} × {ph}";
        sizeText.Text = label;
        Canvas.SetLeft(sizeBadge, Math.Max(8, currentDipRect.Left));
        Canvas.SetTop(sizeBadge, Math.Max(10, currentDipRect.Top - 32));
    }

    private void ClearSelection()
    {
        selectionLocked = false;
        hoveredSmartTarget = null;
        actionBar.Visibility = Visibility.Collapsed;
        HideSelectionVisuals();
    }

    private static List<SmartWindowTarget> CaptureVisibleWindowTargets()
    {
        var list = new List<SmartWindowTarget>();
        var shell = GetShellWindow();
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == shell || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;
            if ((GetWindowLong(hwnd, -20) & 0x80) != 0) // WS_EX_TOOLWINDOW
                return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (DwmGetWindowAttribute(hwnd, 9, out NativeRect rect, Marshal.SizeOf<NativeRect>()) != 0 &&
                !GetWindowRect(hwnd, out rect))
                return true;

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w < 80 || h < 60)
                return true;

            var sb = new StringBuilder(128);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0)
                return true;

            list.Add(new SmartWindowTarget(title, new Rect(rect.Left, rect.Top, w, h)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);

    private void ConfirmSelection()
    {
        if (currentDipRect.Width < 32 || currentDipRect.Height < 32)
            return;
        var topLeftPx = PointToScreen(new Point(currentDipRect.Left, currentDipRect.Top));
        var botRightPx = PointToScreen(new Point(currentDipRect.Right, currentDipRect.Bottom));
        SelectedRegion = new ScreenCaptureRegion(
            (int)Math.Round(topLeftPx.X),
            (int)Math.Round(topLeftPx.Y),
            (int)Math.Round(botRightPx.X - topLeftPx.X),
            (int)Math.Round(botRightPx.Y - topLeftPx.Y));
        SelectedDipBounds = new Rect(Left + currentDipRect.Left, Top + currentDipRect.Top, currentDipRect.Width, currentDipRect.Height);
        IsFullScreenSelection = false;
        DialogResult = true;
    }

    private void ConfirmFullScreen()
    {
        var tl = PointToScreen(new Point(0 - Left, 0 - Top));
        var br = PointToScreen(new Point(SystemParameters.PrimaryScreenWidth - Left, SystemParameters.PrimaryScreenHeight - Top));
        SelectedRegion = new ScreenCaptureRegion(
            (int)Math.Round(tl.X),
            (int)Math.Round(tl.Y),
            (int)Math.Round(br.X - tl.X),
            (int)Math.Round(br.Y - tl.Y));
        IsFullScreenSelection = true;
        DialogResult = true;
    }
}

// 区域录制时的鼠标穿透红虚线边界提示（WDA_EXCLUDEFROMCAPTURE，不会被录进画面）。
internal sealed class RecordingBoundsOverlay : Window
{
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;

    public RecordingBoundsOverlay(Rect dipBounds)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;

        Left = dipBounds.Left - 3;
        Top = dipBounds.Top - 3;
        Width = dipBounds.Width + 6;
        Height = dipBounds.Height + 6;

        Content = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            StrokeThickness = 2,
            StrokeDashArray = [5, 3],
            RadiusX = 3,
            RadiusY = 3,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        var ex = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, ex | WsExTransparent | WsExToolWindow);
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}

// 录制中深色磨砂悬浮胶囊控制条（类似灵动岛，呼吸红点 + REC + 计时 + 红色停止按钮，WDA_EXCLUDEFROMCAPTURE 永不被录进视频）。
internal sealed class RecordingIndicatorWindow : Window
{
    private const uint WdaExcludeFromCapture = 0x00000011;
    private readonly TextBlock timerText;
    private readonly DispatcherTimer clock;
    private TimeSpan accumulatedElapsed = TimeSpan.Zero;
    private DateTime segmentStartedUtc = DateTime.UtcNow;
    private bool isPaused;

    public RecordingIndicatorWindow(Action onStop, Func<bool>? onTogglePause = null, Func<bool, bool>? onToggleRipple = null)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

        var pulseDot = new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        var pulseAnim = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        pulseDot.BeginAnimation(OpacityProperty, pulseAnim);

        var recLabel = new TextBlock
        {
            Text = "REC",
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };

        timerText = new TextBlock
        {
            Text = "00:00",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(pulseDot);
        panel.Children.Add(recLabel);
        panel.Children.Add(timerText);

        if (onTogglePause is not null)
        {
            var pauseBtn = BuildHudToggleButton("暂停", Color.FromArgb(42, 255, 255, 255));
            pauseBtn.Click += (_, _) =>
            {
                isPaused = onTogglePause();
                if (isPaused)
                {
                    accumulatedElapsed += DateTime.UtcNow - segmentStartedUtc;
                    pauseBtn.Content = "继续";
                    pauseBtn.Background = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    recLabel.Text = "暂停";
                    recLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                    pulseDot.BeginAnimation(OpacityProperty, null);
                    pulseDot.Fill = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                    pulseDot.Opacity = 1;
                }
                else
                {
                    segmentStartedUtc = DateTime.UtcNow;
                    pauseBtn.Content = "暂停";
                    pauseBtn.Background = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255));
                    recLabel.Text = "REC";
                    recLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                    pulseDot.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    pulseDot.BeginAnimation(OpacityProperty, pulseAnim);
                }
            };
            panel.Children.Add(pauseBtn);
        }

        if (onToggleRipple is not null)
        {
            var rippleOn = true;
            var rippleBtn = BuildHudToggleButton("点击特效", Color.FromArgb(72, 59, 130, 246));
            rippleBtn.ToolTip = "录制鼠标左/右键点击涟漪";
            rippleBtn.Click += (_, _) =>
            {
                rippleOn = onToggleRipple(!rippleOn);
                rippleBtn.Background = new SolidColorBrush(rippleOn ? Color.FromArgb(72, 59, 130, 246) : Color.FromArgb(30, 255, 255, 255));
                rippleBtn.Opacity = rippleOn ? 1.0 : 0.65;
            };
            panel.Children.Add(rippleBtn);
        }

        var stopBtn = BuildStopButton();
        stopBtn.Click += (_, _) => onStop();
        panel.Children.Add(stopBtn);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(240, 20, 22, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(19),
            Padding = new Thickness(15, 6, 7, 6),
            Margin = new Thickness(10, 6, 10, 14),
            Child = panel,
            Cursor = Cursors.SizeAll,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.34 }
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };
        Content = card;

        clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        clock.Tick += (_, _) =>
        {
            var elapsed = isPaused ? accumulatedElapsed : accumulatedElapsed + (DateTime.UtcNow - segmentStartedUtc);
            timerText.Text = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        };
        clock.Start();

        Loaded += (_, _) =>
        {
            var work = SystemParameters.WorkArea;
            Left = work.Left + (work.Width - ActualWidth) / 2;
            Top = work.Top + 10;
        };
        Closed += (_, _) => clock.Stop();
    }

    private static Button BuildHudToggleButton(string text, Color bg)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Content = text,
            Foreground = Brushes.White,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(bg)
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        btn.Template = tpl;
        return btn;
    }

    private static Button BuildStopButton()
    {
        var btn = new Button
        {
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(10, 0, 11, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
        };

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var sp = new FrameworkElementFactory(typeof(StackPanel));
        sp.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        sp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var sq = new FrameworkElementFactory(typeof(Rectangle));
        sq.SetValue(FrameworkElement.WidthProperty, 8.0);
        sq.SetValue(FrameworkElement.HeightProperty, 8.0);
        sq.SetValue(Rectangle.RadiusXProperty, 1.8);
        sq.SetValue(Rectangle.RadiusYProperty, 1.8);
        sq.SetValue(Shape.FillProperty, Brushes.White);
        sq.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 5, 0));
        sp.AppendChild(sq);

        var tb = new FrameworkElementFactory(typeof(TextBlock));
        tb.SetValue(TextBlock.TextProperty, "停止");
        tb.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        tb.SetValue(TextBlock.FontSizeProperty, 12.0);
        tb.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        tb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        sp.AppendChild(tb);

        bd.AppendChild(sp);
        tpl.VisualTree = bd;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)), "Bg"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        return btn;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}

// 录屏完成后的自绘保存确认弹窗（无原生 MessageBox，支持直接改名保存或放弃删除）
internal sealed class RecordingSaveDialog : Window
{
    private readonly TextBox nameInput;

    public bool ShouldSave { get; private set; }
    public string FinalFileNameWithoutExtension => nameInput.Text.Trim();
    public RecordingExportFormat ExportFormat { get; private set; } = RecordingExportFormat.Mp4;

    public RecordingSaveDialog(string filePath, TimeSpan duration, long fileSizeBytes, string? audioWarning)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

        var app = Application.Current;
        var paper = app?.TryFindResource("Paper") as Brush ?? Brushes.White;
        var inset = app?.TryFindResource("Inset") as Brush ?? new SolidColorBrush(Color.FromRgb(0xF6, 0xF7, 0xF9));
        var borderBrush = app?.TryFindResource("Border") as Brush ?? new SolidColorBrush(Color.FromRgb(0xE2, 0xE5, 0xEC));
        var ink = app?.TryFindResource("Ink") as Brush ?? new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x1F));
        var secondary = app?.TryFindResource("Secondary") as Brush ?? new SolidColorBrush(Color.FromRgb(0x64, 0x6A, 0x76));

        var card = new Border
        {
            Width = 396,
            Margin = new Thickness(18),
            Padding = new Thickness(22, 20, 22, 18),
            CornerRadius = new CornerRadius(16),
            Background = paper,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = new DropShadowEffect
            {
                BlurRadius = 26,
                ShadowDepth = 8,
                Opacity = 0.22,
                Color = Colors.Black
            }
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not TextBox)
                DragMove();
        };

        var root = new StackPanel();

        // 标题行
        var header = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(26, 239, 68, 68)),
            Margin = new Thickness(0, 0, 11, 0),
            Child = new SvgIcon
            {
                Glyph = "video",
                Width = 16,
                Height = 16,
                Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            }
        };
        header.Children.Add(badge);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "录屏已完成，是否保存？",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ink
        });
        var durText = duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
        titleStack.Children.Add(new TextBlock
        {
            Text = $"时长 {durText}  ·  {FormatSize(fileSizeBytes)}",
            FontSize = 12,
            Foreground = secondary,
            Margin = new Thickness(0, 2, 0, 0)
        });
        header.Children.Add(titleStack);
        root.Children.Add(header);

        if (audioWarning is not null)
        {
            root.Children.Add(new TextBlock
            {
                Text = audioWarning,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ink,
                FontSize = 12,
                Margin = new Thickness(0, 12, 0, 0)
            });
        }

        // 文件名输入区
        var nameCard = new Border
        {
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            Background = inset,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1)
        };
        var nameStack = new StackPanel();
        nameStack.Children.Add(new TextBlock
        {
            Text = "视频文件名",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = secondary,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        nameInput = new TextBox
        {
            Text = System.IO.Path.GetFileNameWithoutExtension(filePath),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = 32,
            Padding = new Thickness(8, 0, 8, 0)
        };
        Grid.SetColumn(nameInput, 0);
        inputGrid.Children.Add(nameInput);

        var extLabel = new TextBlock
        {
            Text = ".mp4",
            FontSize = 12.5,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 2, 0)
        };
        Grid.SetColumn(extLabel, 1);
        inputGrid.Children.Add(extLabel);
        nameStack.Children.Add(inputGrid);

        nameCard.Child = nameStack;
        root.Children.Add(nameCard);

        // 导出格式选择（MP4 视频 / GIF 动图 / MP4 + GIF 同时导出）
        var formatCard = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            Background = inset,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1)
        };
        var fmtStack = new StackPanel();
        fmtStack.Children.Add(new TextBlock
        {
            Text = "导出格式",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = secondary,
            Margin = new Thickness(0, 0, 0, 7)
        });
        var fmtRow = new UniformGrid { Columns = 3 };
        Button? mp4Pill = null, gifPill = null, bothPill = null;

        void SelectFormat(RecordingExportFormat fmt)
        {
            ExportFormat = fmt;
            extLabel.Text = fmt switch
            {
                RecordingExportFormat.Gif => ".gif",
                RecordingExportFormat.Both => ".mp4 + .gif",
                _ => ".mp4"
            };
            if (mp4Pill is not null) mp4Pill.Tag = fmt == RecordingExportFormat.Mp4 ? "Active" : null;
            if (gifPill is not null) gifPill.Tag = fmt == RecordingExportFormat.Gif ? "Active" : null;
            if (bothPill is not null) bothPill.Tag = fmt == RecordingExportFormat.Both ? "Active" : null;
        }

        Button BuildFormatPill(string label, RecordingExportFormat fmt)
        {
            var b = new Button
            {
                Content = label,
                Height = 30,
                Margin = new Thickness(2, 0, 2, 0),
                FontSize = 12,
                Cursor = Cursors.Hand
            };
            if (app?.TryFindResource("OutlineButton") is Style oStyle)
                b.Style = oStyle;
            b.Click += (_, _) => SelectFormat(fmt);
            return b;
        }

        mp4Pill = BuildFormatPill("MP4 视频", RecordingExportFormat.Mp4);
        gifPill = BuildFormatPill("GIF 动图", RecordingExportFormat.Gif);
        bothPill = BuildFormatPill("MP4 + GIF", RecordingExportFormat.Both);
        fmtRow.Children.Add(mp4Pill);
        fmtRow.Children.Add(gifPill);
        fmtRow.Children.Add(bothPill);
        fmtStack.Children.Add(fmtRow);
        formatCard.Child = fmtStack;
        root.Children.Add(formatCard);
        SelectFormat(RecordingExportFormat.Mp4);

        // 底部操作按钮
        var actions = new DockPanel { Margin = new Thickness(0, 18, 0, 0), LastChildFill = false };
        var discardBtn = new Button
        {
            Content = "不保存",
            MinWidth = 86,
            Height = 34,
            Cursor = Cursors.Hand
        };
        if (app?.TryFindResource("OutlineButton") is Style secStyle)
            discardBtn.Style = secStyle;
        discardBtn.Click += (_, _) =>
        {
            ShouldSave = false;
            DialogResult = false;
        };
        DockPanel.SetDock(discardBtn, Dock.Left);
        actions.Children.Add(discardBtn);

        var saveBtn = new Button
        {
            Content = "保存录屏",
            MinWidth = 104,
            Height = 34,
            IsDefault = true,
            Cursor = Cursors.Hand
        };
        if (app?.TryFindResource("PrimaryActionButton") is Style priStyle)
            saveBtn.Style = priStyle;
        saveBtn.Click += (_, _) =>
        {
            ShouldSave = true;
            DialogResult = true;
        };
        DockPanel.SetDock(saveBtn, Dock.Right);
        actions.Children.Add(saveBtn);

        root.Children.Add(actions);
        card.Child = root;
        Content = card;

        Loaded += (_, _) =>
        {
            var scale = new ScaleTransform(0.95, 0.95);
            card.RenderTransform = scale;
            card.Opacity = 0;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(150);
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1, dur) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1, dur) { EasingFunction = ease });
            Activate();
            nameInput.Focus();
            nameInput.SelectAll();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                ShouldSave = false;
                DialogResult = false;
                e.Handled = true;
            }
        };
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }
}
