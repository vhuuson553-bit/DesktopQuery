using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace DesktopSearch;

internal enum ScreenshotOutcome
{
    Cancelled,
    Copied,
    Saved,
    Pinned,
    Ocr,
    OcrTranslate,
    LongShot
}

// PicRope 风格智能截图与标注蒙层（v1.33.1 精修版）：
// - 矢量图标紧凑玻璃工具栏 + 上下文感知属性子条（颜色/线宽/字号/马赛克强度）
// - 撤销/重做双栈（Ctrl+Z / Ctrl+Y）、数字键秒切工具（1-8 / V）、Shift 约束正圆/正方形/45°箭头、方向键 1px 微调选区
// - 右键渐进回退（先撤销标注再清空选区，防止误触丢失全部标注）
internal sealed partial class ScreenshotOverlayWindow : Window
{
    private enum HandleKind { None, Move, NW, N, NE, E, SE, S, SW, W }

    private static readonly Color[] PaletteColors =
    [
        Color.FromRgb(0xEF, 0x44, 0x44), // 红
        Color.FromRgb(0xF5, 0x9E, 0x0B), // 橙
        Color.FromRgb(0xFA, 0xCC, 0x15), // 黄
        Color.FromRgb(0x10, 0xB9, 0x81), // 绿
        Color.FromRgb(0x3B, 0x82, 0xF6), // 蓝
        Color.FromRgb(0x8B, 0x5C, 0xF6), // 紫
        Color.FromRgb(0xFF, 0xFF, 0xFF)  // 白
    ];
    private static readonly double[] StrokeWidths = [2.2, 4.2, 7.5];
    private static readonly Color AccentColor = Color.FromRgb(0x4F, 0x8E, 0xF7);
    private static readonly Color WeChatGreen = Color.FromRgb(0x07, 0xC1, 0x60);
    private static readonly Color WeChatGreenSoft = Color.FromRgb(0xE8, 0xF8, 0xEF);
    private static readonly Color WhiteBarIconStroke = Color.FromRgb(0x2C, 0x30, 0x38);
    private static readonly Color WhiteBarBorder = Color.FromRgb(0xE2, 0xE5, 0xEC);

    private sealed record TranslatedBlockOverlay(
        Rect DipBounds,
        string OriginalText,
        string TranslatedText,
        Color BgColor,
        Color FgColor,
        double AvgLineHeightDip,
        int LineCount,
        bool IsCentered,
        bool IsBold,
        double AvailableWidthDip,
        int RowGroupIndex);

    private readonly CapturedScreen screen;
    private readonly SmartRegionDetector detector;
    private readonly Func<OcrEngineMode>? getOcrMode;
    private readonly Func<DeepSeekConfig>? getDeepSeekConfig;
    private readonly System.Windows.Shapes.Path maskPath;
    private readonly RectangleGeometry fullGeometry;
    private readonly Canvas overlayCanvas;
    private readonly AnnotationLayer annotationLayer;
    private readonly Border selectionFrame;
    private readonly Border sizeBadge;
    private readonly TextBlock sizeText;
    private readonly TextBlock modeBadgeText;
    private readonly Border magnifierCard;
    private readonly Image magnifierImage;
    private readonly TextBlock magnifierInfo;
    private readonly Border colorSwatchPreview;
    private readonly Border toolbarCard;
    private readonly TranslateTransform toolbarSlide = new(0, 6);
    private readonly Border styleSubBar;
    private readonly StackPanel widthGroup;
    private readonly Border styleDivider;
    private readonly StackPanel colorGroup;
    private readonly TextBlock styleModeLabel;
    private StackPanel mosaicModeGroup = null!;
    private Button mosaicPixelButton = null!;
    private Button mosaicBlurButton = null!;
    private bool mosaicUseBlur;
    private readonly Border topHintBar;
    private readonly TextBlock topHintText;
    private readonly Border[] resizeHandles = new Border[8];
    private readonly Dictionary<ScreenshotTool, Button> toolButtons = new();
    private readonly List<Button> colorButtons = [];
    private readonly List<Button> widthButtons = [];
    private Button undoButton = null!;
    private Button redoButton = null!;
    private Button translateButton = null!;
    private Border translateSubBar = null!;
    private Button translateToggleBtn = null!;
    private Button translateLangBtn = null!;
    private TextBlock translateStatusText = null!;
    private Border translateBusyPill = null!;
    private TextBlock translateBusyText = null!;

    private readonly List<ScreenshotAnnotation> annotations = [];
    private readonly List<List<ScreenshotAnnotation>> undoStack = [];
    private readonly List<List<ScreenshotAnnotation>> redoStack = [];
    private readonly List<TranslatedBlockOverlay> translatedOverlays = [];
    private bool showTranslatedOverlay;
    private bool inPlaceTranslating;
    private TranslateTargetLanguage inPlaceTargetLang = TranslateTargetLanguage.Auto;
    private string lastInPlaceProvider = "";
    private int lastInPlaceElapsedMs;
    private CancellationTokenSource? inPlaceTranslateCts;
    private ScreenshotAnnotation? activeAnnotation;
    private ScreenshotAnnotation? selectedAnnotation;
    private AnnotationHandle activeAnnotationHandle = AnnotationHandle.None;
    private Point annotationDragLastPos;
    private bool annotationDragModified;
    private TextBox? activeTextEditor;
    private ScreenshotAnnotation? editingTextAnnotation;
    private Point activeTextOrigin;

    private ScreenshotTool currentTool = ScreenshotTool.Select;
    private Color currentColor = PaletteColors[0];
    private double currentThickness = StrokeWidths[1];
    private int stepCounter = 1;

    private bool creatingSelection;
    private bool selectionLocked;
    private HandleKind activeHandle = HandleKind.None;
    private Point dragOrigin;
    private Rect dragStartRect;
    private Rect currentDipRect;
    private SmartRegionHit? hoveredSmartHit;
    private string currentHexColor = "#000000";

    public ScreenshotOutcome Outcome { get; private set; } = ScreenshotOutcome.Cancelled;
    public BitmapSource? ResultBitmap { get; private set; }
    public Rect ResultScreenDipBounds { get; private set; }
    public Int32Rect ResultScreenPixelBounds { get; private set; }
    public List<(BitmapSource Bitmap, Rect ScreenDipBounds)> QueuedPins { get; } = [];
    public string? SavedFilePath { get; private set; }
    public string? InitialOcrText { get; private set; }
    public string? InitialTranslatedText { get; private set; }
    public TranslateTargetLanguage InitialTargetLanguage { get; private set; } = TranslateTargetLanguage.Auto;
    public string? InitialTranslateProvider { get; private set; }
    public int InitialTranslateElapsedMs { get; private set; }

    internal ScreenshotOverlayWindow(
        CapturedScreen screen,
        SmartRegionDetector detector,
        Func<OcrEngineMode>? getOcrMode = null,
        Func<DeepSeekConfig>? getDeepSeekConfig = null)
    {
        this.screen = screen;
        this.detector = detector;
        this.getOcrMode = getOcrMode;
        this.getDeepSeekConfig = getDeepSeekConfig;
        OcrTranslator.PrewarmEndpoint(getDeepSeekConfig?.Invoke());

        Title = "DesktopQuery 智能截图";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Black;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Cursor = Cursors.Cross;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;

        var root = new Grid();

        // 1. 冻结的完整桌面底图
        var bgImage = new Image
        {
            Source = screen.Bitmap,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(bgImage, BitmapScalingMode.NearestNeighbor);
        root.Children.Add(bgImage);

        // 2. 聚光灯暗化遮罩
        fullGeometry = new RectangleGeometry(new Rect(0, 0, Width, Height));
        maskPath = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(124, 10, 12, 20)),
            Data = fullGeometry,
            IsHitTestVisible = false
        };
        root.Children.Add(maskPath);

        // 3. 实时矢量标注层（含微信同款选区内原地翻译层）
        annotationLayer = new AnnotationLayer(
            annotations,
            () => activeAnnotation,
            () => selectedAnnotation,
            () => editingTextAnnotation,
            () => showTranslatedOverlay ? translatedOverlays : null,
            () => currentDipRect,
            screen,
            () => ActualWidth,
            () => ActualHeight)
        {
            IsHitTestVisible = false
        };
        root.Children.Add(annotationLayer);

        // 4. 交互与 HUD 层
        overlayCanvas = new Canvas();

        // 双层高对比选区边框（外层主题蓝 + 内层柔白细线，在深/浅背景都同样锐利）
        selectionFrame = new Border
        {
            BorderBrush = new SolidColorBrush(AccentColor),
            BorderThickness = new Thickness(1.6),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
                BorderThickness = new Thickness(0.8)
            }
        };
        overlayCanvas.Children.Add(selectionFrame);

        for (var i = 0; i < 8; i++)
        {
            var handle = new Border
            {
                Width = 8.5,
                Height = 8.5,
                CornerRadius = new CornerRadius(4.25),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(AccentColor),
                BorderThickness = new Thickness(1.8),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Opacity = 0.35 }
            };
            resizeHandles[i] = handle;
            overlayCanvas.Children.Add(handle);
        }

        sizeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        modeBadgeText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(190, 147, 197, 253)),
            FontSize = 11,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        badgeRow.Children.Add(sizeText);
        badgeRow.Children.Add(modeBadgeText);
        sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 18, 20, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 4, 9, 4),
            Child = badgeRow,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.3 }
        };
        overlayCanvas.Children.Add(sizeBadge);

        // 实时像素放大镜 + 取色卡片
        magnifierImage = new Image
        {
            Width = 116,
            Height = 84,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(magnifierImage, BitmapScalingMode.NearestNeighbor);
        var magGrid = new Grid { Width = 116, Height = 84, ClipToBounds = true };
        magGrid.Children.Add(magnifierImage);
        magGrid.Children.Add(new Line { X1 = 58, Y1 = 0, X2 = 58, Y2 = 84, Stroke = new SolidColorBrush(Color.FromArgb(185, 79, 142, 247)), StrokeThickness = 1 });
        magGrid.Children.Add(new Line { X1 = 0, Y1 = 42, X2 = 116, Y2 = 42, Stroke = new SolidColorBrush(Color.FromArgb(185, 79, 142, 247)), StrokeThickness = 1 });

        colorSwatchPreview = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(2.5),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        magnifierInfo = new TextBlock
        {
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var magFooter = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(7, 4, 7, 5) };
        magFooter.Children.Add(colorSwatchPreview);
        magFooter.Children.Add(magnifierInfo);

        var magStack = new StackPanel();
        magStack.Children.Add(magGrid);
        magStack.Children.Add(magFooter);
        magnifierCard = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(238, 18, 20, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = magStack,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.42 }
        };
        overlayCanvas.Children.Add(magnifierCard);

        // 微信同款纯净白条工具栏 + 属性子条 + 原地翻译子条
        (toolbarCard, styleSubBar, widthGroup, styleDivider, colorGroup, styleModeLabel) = BuildToolbars();
        translateSubBar = BuildTranslateSubBar();
        translateBusyText = new TextBlock
        {
            Text = "正在极速识别并原地翻译…",
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
            FontSize = 12,
            FontWeight = FontWeights.Medium
        };
        translateBusyPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WhiteBarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 6, 14, 6),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.16 },
            Child = translateBusyText
        };
        overlayCanvas.Children.Add(toolbarCard);
        overlayCanvas.Children.Add(styleSubBar);
        overlayCanvas.Children.Add(translateSubBar);
        overlayCanvas.Children.Add(translateBusyPill);
        root.Children.Add(overlayCanvas);

        // 顶部极简提示胶囊（选区未锁定时展示）
        topHintText = new TextBlock
        {
            Text = "悬停智能识别区域（单击锁定 · Shift 选整窗）· 拖拽框选 · C 取色 · Esc 取消",
            Foreground = Brushes.White,
            FontSize = 12.5
        };
        topHintBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 18, 20, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 20, 0, 0),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.34 },
            Child = topHintText
        };
        root.Children.Add(topHintBar);

        Content = root;

        PreviewKeyDown += OnOverlayKeyDown;
        MouseLeftButtonDown += OnOverlayMouseDown;
        MouseMove += OnOverlayMouseMove;
        MouseLeftButtonUp += OnOverlayMouseUp;
        MouseRightButtonUp += OnOverlayRightButtonUp;
        Closed += (_, _) => CancelInPlaceTranslation();

        SyncToolButtonStyles();
        SyncStyleButtons();
        SyncHistoryButtons();
    }

    private (Border MainBar, Border SubBar, StackPanel WidthGroup, Border Divider, StackPanel ColorGroup, TextBlock ModeLabel) BuildToolbars()
    {
        var barPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        void AddTool(ScreenshotTool tool, string iconPath, string tip)
        {
            var btn = BuildIconButton(iconPath, tip);
            btn.Click += (_, _) => SelectTool(tool);
            toolButtons[tool] = btn;
            barPanel.Children.Add(btn);
        }

        // 绘图/标注图标组（统一 4.5..19.5 视觉网格 + 1.5px 细线精绘）
        AddTool(ScreenshotTool.Select,
            "M6,4.5 L6,18.2 L9.8,14.6 L12.8,19.8 L14.8,18.8 L11.8,13.6 L17.2,13.6 Z",
            "选择与移动标注 / 调整选区 (V · 方向键微调 · Del 删除)");
        AddTool(ScreenshotTool.Rectangle,
            "M4.5,6.5 A2,2 0 0 1 6.5,4.5 H17.5 A2,2 0 0 1 19.5,6.5 V17.5 A2,2 0 0 1 17.5,19.5 H6.5 A2,2 0 0 1 4.5,17.5 Z",
            "矩形标注 (1 · 按住 Shift 画正方形)");
        AddTool(ScreenshotTool.Ellipse,
            "M12,4.5 A7.5,7.5 0 1 0 12.01,4.5 Z",
            "椭圆标注 (2 · 按住 Shift 画正圆)");
        AddTool(ScreenshotTool.Arrow,
            "M5.5,18.5 L18.5,5.5 M10.5,5.5 H18.5 V13.5",
            "箭头标注 (3 · 按住 Shift 45°对齐)");
        AddTool(ScreenshotTool.Pen,
            "M16.5,4.5 A2.12,2.12 0 0 1 19.5,7.5 L8.5,18.5 L4.5,19.5 L5.5,15.5 Z",
            "自由画笔 (4)");
        AddTool(ScreenshotTool.Highlighter,
            "M4.5,19.5 H19.5 M8.5,16 L16.5,8 L13.5,5 L5.5,13 V16 Z",
            "荧光高亮笔 (5)");
        AddTool(ScreenshotTool.Mosaic,
            "M5,5 H10 V10 H5 Z M14,5 H19 V10 H14 Z M5,14 H10 V19 H5 Z M14,14 H19 V19 H14 Z",
            "马赛克 / 高斯模糊 (6)");
        AddTool(ScreenshotTool.Step,
            "M12,4.5 A7.5,7.5 0 1 0 12.01,4.5 Z M11,9.6 L12.3,8.4 V15.6 M10.7,15.6 H13.9",
            "递增序号 ①②③ (7 · 点击已有序号可直接拖动)");
        AddTool(ScreenshotTool.Text,
            "M5.5,6 H18.5 M12,6 V18.5 M9.2,18.5 H14.8",
            "文字标注 (8 · 双击已有文字可原地修改)");

        barPanel.Children.Add(BuildToolbarDivider());

        // 历史操作组
        undoButton = BuildIconButton("M8.5,6.5 L4.5,10.5 L8.5,14.5 M5,10.5 H14.5 A4,4 0 0 1 14.5,18.5 H11", "撤销 (Ctrl+Z)");
        undoButton.Click += (_, _) => UndoAnnotation();
        barPanel.Children.Add(undoButton);

        redoButton = BuildIconButton("M15.5,6.5 L19.5,10.5 L15.5,14.5 M19,10.5 H9.5 A4,4 0 0 0 9.5,18.5 H13", "重做 (Ctrl+Y)");
        redoButton.Click += (_, _) => RedoAnnotation();
        barPanel.Children.Add(redoButton);

        var reselectBtn = BuildIconButton("M5,9.5 V5 H9.5 M14.5,5 H19 V9.5 M19,14.5 V19 H14.5 M9.5,19 H5 V14.5", "重新框选");
        reselectBtn.Click += (_, _) => ClearSelection();
        barPanel.Children.Add(reselectBtn);

        barPanel.Children.Add(BuildToolbarDivider());

        // 识别、翻译、贴图、保存组
        translateButton = BuildIconButton("M5.5,8.5 L10.5,13.5 M4.5,13.5 L9.5,8.5 L11.5,5.5 M3.5,5.5 H13 M7.5,3.5 V5.5 M20.5,20 L16.5,12 L12.5,20 M14,17.3 H19",
            "选区内原地翻译 (Ctrl+Shift+O · 微信同款直接替换译文)");
        translateButton.Click += (_, _) => ToggleInPlaceTranslation();
        barPanel.Children.Add(translateButton);

        var ocrBtn = BuildIconButton("M5,8.5 V6 A1,1 0 0 1 6,5 H8.5 M15.5,5 H18 A1,1 0 0 1 19,6 V8.5 M19,15.5 V18 A1,1 0 0 1 18,19 H15.5 M8.5,19 H6 A1,1 0 0 1 5,18 V15.5 M8.5,9 H15.5 M12,9 V15.5",
            "离线提取文字 OCR (Ctrl+O)");
        ocrBtn.Click += (_, _) => CommitOcr();
        barPanel.Children.Add(ocrBtn);

        var longShotBtn = BuildIconButton("M6,5 H18 M12,8.5 V19 M8.5,15.5 L12,19 L15.5,15.5",
            "滚动长截图 (Ctrl+L · 自动滚轮拼接)");
        longShotBtn.Click += (_, _) => CommitLongShot();
        barPanel.Children.Add(longShotBtn);

        var pinBtn = BuildIconButton("M9.5,4.5 H14.5 L13.8,10 L16.8,13 H7.2 L10.2,10 Z M12,13 V19.5", "悬浮贴图到桌面 (Ctrl+T)");
        pinBtn.Click += (_, _) => CommitPin();
        barPanel.Children.Add(pinBtn);

        var saveBtn = BuildIconButton("M12,4.5 V15 M7.5,10.8 L12,15.3 L16.5,10.8 M5,18.5 H19", "另存为图片 (Ctrl+S)");
        saveBtn.Click += (_, _) => CommitSave();
        barPanel.Children.Add(saveBtn);

        barPanel.Children.Add(BuildToolbarDivider());

        // 取消与完成（× 在左，克制翡翠绿「✓ 完成」在最右，符合微信/Snipaste 视觉节奏）
        var cancelBtn = BuildIconButton("M6.5,6.5 L17.5,17.5 M17.5,6.5 L6.5,17.5", "取消截图 (Esc)", isDangerHover: true);
        cancelBtn.Click += (_, _) => { Outcome = ScreenshotOutcome.Cancelled; Close(); };
        barPanel.Children.Add(cancelBtn);

        var copyBtn = BuildPrimaryDoneButton();
        copyBtn.Click += (_, _) => CommitCopy();
        barPanel.Children.Add(copyBtn);

        var mainBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(250, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WhiteBarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 4, 6, 4),
            Cursor = Cursors.Arrow,
            Child = barPanel,
            Visibility = Visibility.Collapsed,
            RenderTransform = toolbarSlide,
            Effect = new DropShadowEffect { BlurRadius = 15, ShadowDepth = 3, Opacity = 0.14 }
        };
        mainBar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        mainBar.MouseRightButtonUp += (_, e) => e.Handled = true;

        // 上下文属性子条（纯净白条风）
        var modeLbl = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 6, 0)
        };

        var wGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < StrokeWidths.Length; i++)
        {
            var widthVal = StrokeWidths[i];
            var dotSize = 5 + i * 3.5;
            var wBtn = new Button
            {
                OverridesDefaultStyle = true,
                Focusable = false,
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = i == 0 ? "细 / 小" : i == 1 ? "中" : "粗 / 大",
                Content = new Ellipse { Width = dotSize, Height = dotSize, Fill = new SolidColorBrush(WhiteBarIconStroke) }
            };
            wBtn.Template = BuildRoundIconButtonTemplate(7);
            wBtn.Click += (_, _) =>
            {
                currentThickness = widthVal;
                if (activeTextEditor is not null)
                    activeTextEditor.FontSize = GetActiveFontSize();
                if (selectedAnnotation is not null)
                {
                    PushUndoSnapshot();
                    selectedAnnotation.Thickness = widthVal;
                    if (selectedAnnotation.Tool == ScreenshotTool.Text)
                        selectedAnnotation.FontSize = GetActiveFontSize();
                    annotationLayer.InvalidateVisual();
                }
                SyncStyleButtons();
            };
            widthButtons.Add(wBtn);
            wGroup.Children.Add(wBtn);
        }

        var div = BuildToolbarDivider();

        var cGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var color in PaletteColors)
        {
            var c = color;
            var cBtn = new Button
            {
                OverridesDefaultStyle = true,
                Focusable = false,
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Content = new Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = new SolidColorBrush(c),
                    Stroke = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                    StrokeThickness = 1
                }
            };
            cBtn.Template = BuildRoundIconButtonTemplate(12);
            cBtn.Click += (_, _) =>
            {
                currentColor = c;
                if (activeTextEditor is not null)
                {
                    activeTextEditor.Foreground = new SolidColorBrush(c);
                    activeTextEditor.CaretBrush = new SolidColorBrush(c);
                }
                if (selectedAnnotation is not null && selectedAnnotation.Tool != ScreenshotTool.Mosaic)
                {
                    PushUndoSnapshot();
                    selectedAnnotation.Color = c;
                    annotationLayer.InvalidateVisual();
                }
                SyncStyleButtons();
            };
            colorButtons.Add(cBtn);
            cGroup.Children.Add(cBtn);
        }

        mosaicPixelButton = BuildSubModePill("像素", () => SetMosaicBlurMode(false));
        mosaicBlurButton = BuildSubModePill("高斯模糊", () => SetMosaicBlurMode(true));
        mosaicModeGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        mosaicModeGroup.Children.Add(BuildToolbarDivider());
        mosaicModeGroup.Children.Add(mosaicPixelButton);
        mosaicModeGroup.Children.Add(mosaicBlurButton);

        var subPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        subPanel.Children.Add(modeLbl);
        subPanel.Children.Add(wGroup);
        subPanel.Children.Add(mosaicModeGroup);
        subPanel.Children.Add(div);
        subPanel.Children.Add(cGroup);

        var subBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(250, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WhiteBarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 3, 6, 3),
            Cursor = Cursors.Arrow,
            Child = subPanel,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.14 }
        };
        subBar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        subBar.MouseRightButtonUp += (_, e) => e.Handled = true;

        return (mainBar, subBar, wGroup, div, cGroup, modeLbl);
    }

    private Border BuildTranslateSubBar()
    {
        translateStatusText = new TextBlock
        {
            Text = "原地译文",
            Foreground = new SolidColorBrush(WeChatGreen),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 6, 0)
        };
        translateToggleBtn = BuildSubModePill("对照原图", () =>
        {
            showTranslatedOverlay = !showTranslatedOverlay;
            SyncTranslateUi();
            annotationLayer.InvalidateVisual();
        });
        translateLangBtn = BuildSubModePill("自动互译 ▾", OpenInPlaceLanguageMenu);
        var copyTransBtn = BuildSubModePill("复制译文", CopyInPlaceTranslatedText);
        var openSplitBtn = BuildSubModePill("分栏详看", CommitOcrTranslate);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(translateStatusText);
        row.Children.Add(BuildToolbarDivider());
        row.Children.Add(translateToggleBtn);
        row.Children.Add(translateLangBtn);
        row.Children.Add(copyTransBtn);
        row.Children.Add(openSplitBtn);

        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(250, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(WhiteBarBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 3, 6, 3),
            Cursor = Cursors.Arrow,
            Child = row,
            Visibility = Visibility.Collapsed,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.14 }
        };
        bar.MouseLeftButtonDown += (_, e) => e.Handled = true;
        bar.MouseRightButtonUp += (_, e) => e.Handled = true;
        return bar;
    }

    private static Border BuildToolbarDivider() => new()
    {
        Width = 1,
        Height = 16,
        Margin = new Thickness(5, 0, 5, 0),
        Background = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEC)),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button BuildIconButton(string pathData, string tooltip, bool isDangerHover = false)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(WhiteBarIconStroke),
            StrokeThickness = 1.55,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 24, Height = 24, ClipToBounds = false };
        canvas.Children.Add(path);

        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(1, 0, 1, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = new Viewbox { Width = 21, Height = 21, Stretch = Stretch.Uniform, Child = canvas }
        };
        ToolTipService.SetInitialShowDelay(btn, 220);

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            isDangerHover ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)) : new SolidColorBrush(Color.FromRgb(0xF2, 0xF3, 0xF5)),
            "Bg"));
        tpl.Triggers.Add(hover);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.30));
        tpl.Triggers.Add(disabled);

        btn.Template = tpl;
        if (isDangerHover)
        {
            btn.MouseEnter += (_, _) => path.Stroke = Brushes.White;
            btn.MouseLeave += (_, _) => path.Stroke = new SolidColorBrush(WhiteBarIconStroke);
        }
        return btn;
    }

    private static Button BuildPrimaryDoneButton()
    {
        var checkCanvas = new Canvas { Width = 24, Height = 24, ClipToBounds = false };
        var checkPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M4.5,12.5 L9.8,17.8 L19.8,6.5"),
            Stroke = new SolidColorBrush(WeChatGreen),
            StrokeThickness = 2.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        checkCanvas.Children.Add(checkPath);

        var text = new TextBlock
        {
            Text = "完成",
            Foreground = new SolidColorBrush(WeChatGreen),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new Viewbox { Width = 17, Height = 17, Stretch = Stretch.Uniform, Child = checkCanvas, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(text);

        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Height = 32,
            Padding = new Thickness(10, 0, 12, 0),
            Margin = new Thickness(2, 0, 1, 0),
            ToolTip = "复制到剪贴板并完成 (Enter / 双击选区 / Ctrl+C)",
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(WeChatGreenSoft),
            Content = content
        };
        ToolTipService.SetInitialShowDelay(btn, 220);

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
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(WeChatGreen), "Bg"));
        tpl.Triggers.Add(hover);

        btn.Template = tpl;
        btn.MouseEnter += (_, _) =>
        {
            checkPath.Stroke = Brushes.White;
            text.Foreground = Brushes.White;
        };
        btn.MouseLeave += (_, _) =>
        {
            checkPath.Stroke = new SolidColorBrush(WeChatGreen);
            text.Foreground = new SolidColorBrush(WeChatGreen);
        };
        return btn;
    }

    private static ControlTemplate BuildRoundIconButtonTemplate(double radius)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        return tpl;
    }

    private static Button BuildSubModePill(string label, Action onClick)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Focusable = false,
            Content = label,
            Foreground = new SolidColorBrush(WhiteBarIconStroke),
            FontSize = 11.5,
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(1.5, 0, 1.5, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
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
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5)), "Bg"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SetMosaicBlurMode(bool useBlur)
    {
        mosaicUseBlur = useBlur;
        if (selectedAnnotation is { Tool: ScreenshotTool.Mosaic } mosaic && mosaic.IsGaussianBlur != useBlur)
        {
            PushUndoSnapshot();
            mosaic.IsGaussianBlur = useBlur;
            annotationLayer.InvalidateVisual();
        }
        SyncStyleButtons();
        PositionToolbars(animate: false);
    }

    private double GetActiveFontSize() => currentThickness switch { <= 3 => 14, <= 5 => 18, _ => 24 };

    private void SelectTool(ScreenshotTool tool)
    {
        CommitActiveTextEditor();
        currentTool = tool;
        if (tool != ScreenshotTool.Select && selectedAnnotation is not null && selectedAnnotation.Tool != tool)
            selectedAnnotation = null;
        if (tool == ScreenshotTool.Highlighter && currentColor == PaletteColors[0])
            currentColor = PaletteColors[2]; // 荧光笔默认切到醒目黄色
        SyncToolButtonStyles();
        SyncStyleButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
        UpdateCursorForPoint(Mouse.GetPosition(this));
    }

    private void SelectAnnotation(ScreenshotAnnotation? item)
    {
        if (ReferenceEquals(selectedAnnotation, item))
            return;
        selectedAnnotation = item;
        SyncStyleButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
    }

    private void UpdateModeBadge()
    {
        var toolLabel = currentTool switch
        {
            ScreenshotTool.Rectangle => "矩形",
            ScreenshotTool.Ellipse => "椭圆",
            ScreenshotTool.Arrow => "箭头",
            ScreenshotTool.Pen => "画笔",
            ScreenshotTool.Highlighter => "荧光笔",
            ScreenshotTool.Mosaic => "马赛克",
            ScreenshotTool.Step => $"序号 #{stepCounter}",
            ScreenshotTool.Text => "文字",
            _ => ""
        };
        var label = selectedAnnotation is not null
            ? (toolLabel.Length > 0 ? $"{toolLabel} · 已选中(可拖拽)" : "已选中标注 · 拖拽移动 / Del 删除")
            : toolLabel;
        modeBadgeText.Text = label;
        modeBadgeText.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncToolButtonStyles()
    {
        var activeBg = new SolidColorBrush(WeChatGreenSoft);
        foreach (var (tool, btn) in toolButtons)
        {
            var isActive = tool == currentTool;
            btn.Background = isActive ? activeBg : Brushes.Transparent;
            SetWhiteBarButtonStroke(btn, isActive ? WeChatGreen : WhiteBarIconStroke);
        }
    }

    private static void SetWhiteBarButtonStroke(Button btn, Color strokeColor)
    {
        if (btn.Content is Viewbox { Child: Canvas canvas } && canvas.Children.Count > 0 && canvas.Children[0] is System.Windows.Shapes.Path p)
            p.Stroke = new SolidColorBrush(strokeColor);
    }

    private void SyncStyleButtons()
    {
        var effectiveTool = selectedAnnotation?.Tool ?? currentTool;
        var effectiveThickness = selectedAnnotation?.Thickness ?? currentThickness;
        var effectiveColor = selectedAnnotation?.Color ?? currentColor;

        var activeBg = new SolidColorBrush(WeChatGreenSoft);
        var activeColorBg = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB));
        for (var i = 0; i < widthButtons.Count; i++)
            widthButtons[i].Background = Math.Abs(StrokeWidths[i] - effectiveThickness) < 0.1 ? activeBg : Brushes.Transparent;
        for (var i = 0; i < colorButtons.Count; i++)
            colorButtons[i].Background = PaletteColors[i] == effectiveColor ? activeColorBg : Brushes.Transparent;

        // 根据当前工具或已选中标注动态显示对应属性控件
        var isMosaic = effectiveTool == ScreenshotTool.Mosaic;
        var effectiveBlur = selectedAnnotation?.Tool == ScreenshotTool.Mosaic
            ? selectedAnnotation.IsGaussianBlur
            : mosaicUseBlur;
        styleModeLabel.Text = effectiveTool switch
        {
            ScreenshotTool.Mosaic => "强度",
            ScreenshotTool.Text => "字号",
            ScreenshotTool.Step => "大小",
            _ => ""
        };
        styleModeLabel.Visibility = styleModeLabel.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        mosaicModeGroup.Visibility = isMosaic ? Visibility.Visible : Visibility.Collapsed;
        mosaicPixelButton.Background = !effectiveBlur ? activeBg : Brushes.Transparent;
        mosaicPixelButton.Foreground = new SolidColorBrush(!effectiveBlur ? WeChatGreen : WhiteBarIconStroke);
        mosaicBlurButton.Background = effectiveBlur ? activeBg : Brushes.Transparent;
        mosaicBlurButton.Foreground = new SolidColorBrush(effectiveBlur ? WeChatGreen : WhiteBarIconStroke);
        styleDivider.Visibility = isMosaic ? Visibility.Collapsed : Visibility.Visible;
        colorGroup.Visibility = isMosaic ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncHistoryButtons()
    {
        undoButton.IsEnabled = undoStack.Count > 0;
        redoButton.IsEnabled = redoStack.Count > 0;
    }

    private void OnOverlayKeyDown(object sender, KeyEventArgs e)
    {
        if (activeTextEditor is not null)
        {
            if (e.Key == Key.Escape)
            {
                RemoveActiveTextEditor();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CommitActiveTextEditor();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            Outcome = ScreenshotOutcome.Cancelled;
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        {
            UndoAnnotation();
            e.Handled = true;
            return;
        }
        if ((e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control) ||
            (e.Key == Key.Z && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            RedoAnnotation();
            e.Handled = true;
            return;
        }

        if (!selectionLocked)
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.None)
            {
                try { Clipboard.SetText(currentHexColor); }
                catch (ExternalException) { }
                e.Handled = true;
            }
            return;
        }

        if (!HasValidSelection)
            return;

        // 锁定选区后：快捷输出与单键切换标注工具
        if (e.Key == Key.Enter || (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control))
        {
            CommitCopy();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitSave();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.T && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            QueuePinAndContinue();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.T && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitPin();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.O && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            ToggleInPlaceTranslation();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitOcr();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitLongShot();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None)
        {
            ScreenshotTool? hotTool = e.Key switch
            {
                Key.V => ScreenshotTool.Select,
                Key.D1 => ScreenshotTool.Rectangle,
                Key.D2 => ScreenshotTool.Ellipse,
                Key.D3 => ScreenshotTool.Arrow,
                Key.D4 => ScreenshotTool.Pen,
                Key.D5 => ScreenshotTool.Highlighter,
                Key.D6 => ScreenshotTool.Mosaic,
                Key.D7 => ScreenshotTool.Step,
                Key.D8 => ScreenshotTool.Text,
                _ => null
            };
            if (hotTool is { } picked)
            {
                SelectTool(picked);
                e.Handled = true;
                return;
            }
        }

        // 选中标注时支持 Delete / Backspace 直接删除
        if (selectedAnnotation is not null && e.Key is Key.Delete or Key.Back)
        {
            DeleteSelectedAnnotation();
            e.Handled = true;
            return;
        }

        // 方向键 1px（按住 Shift 为 10px）微调已选中标注或选区位置
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10.0 : 1.0;
            var dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            var dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
            if (selectedAnnotation is not null)
            {
                PushUndoSnapshot();
                selectedAnnotation.Translate(new Vector(dx, dy), currentDipRect);
                annotationLayer.InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (currentTool == ScreenshotTool.Select)
            {
                ClearInPlaceTranslation();
                var nl = Math.Clamp(currentDipRect.Left + dx, 0, Math.Max(0, ActualWidth - currentDipRect.Width));
                var nt = Math.Clamp(currentDipRect.Top + dy, 0, Math.Max(0, ActualHeight - currentDipRect.Height));
                UpdateSelection(new Rect(nl, nt, currentDipRect.Width, currentDipRect.Height), null);
                PositionToolbars(animate: false);
                e.Handled = true;
            }
        }
    }

    private void OnOverlayRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (activeAnnotation is not null ||
            creatingSelection ||
            activeHandle != HandleKind.None ||
            activeAnnotationHandle != AnnotationHandle.None)
        {
            var wasCreatingSelection = creatingSelection;
            activeAnnotation = null;
            creatingSelection = false;
            activeHandle = HandleKind.None;
            activeAnnotationHandle = AnnotationHandle.None;
            annotationDragModified = false;
            ReleaseMouseCapture();
            if (wasCreatingSelection && !selectionLocked)
                HideSelectionVisuals();
            annotationLayer.InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (activeTextEditor is not null)
        {
            RemoveActiveTextEditor();
            e.Handled = true;
            return;
        }
        // 有标注时右键优先撤销上一步，防止误触把整张图标注清空
        if (annotations.Count > 0 && undoStack.Count > 0)
        {
            UndoAnnotation();
            e.Handled = true;
            return;
        }
        if (selectionLocked)
        {
            ClearSelection();
        }
        else
        {
            Outcome = ScreenshotOutcome.Cancelled;
            Close();
        }
        e.Handled = true;
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(this);
        CommitActiveTextEditor();

        if (selectionLocked && HasValidSelection)
        {
            // 0. 双击已有文字标注：直接原地重新编辑文字（支持改错字/改颜色/改字号）
            if (e.ClickCount == 2 && HitTestAnnotation(pos) is { Annotation.Tool: ScreenshotTool.Text } textHit)
            {
                BeginInlineTextEditor(textHit.Annotation.Start, existing: textHit.Annotation);
                e.Handled = true;
                return;
            }

            // 1. 若当前已有选中的标注，点中其控制柄或本体时在任意工具下都可直接拖拽调整/移动
            if (selectedAnnotation is not null)
            {
                var selHandle = selectedAnnotation.HitTestHandle(pos);
                if (selHandle != AnnotationHandle.None)
                {
                    BeginAnnotationDrag(selectedAnnotation, selHandle, pos);
                    e.Handled = true;
                    return;
                }
                if (selectedAnnotation.HitTestBody(pos))
                {
                    BeginAnnotationDrag(selectedAnnotation, AnnotationHandle.Move, pos);
                    e.Handled = true;
                    return;
                }
            }

            // 2. 选区外框 8 个缩放控制点始终优先于画图
            var handle = HitTestHandle(pos);
            if (handle != HandleKind.None && handle != HandleKind.Move)
            {
                SelectAnnotation(null);
                activeHandle = handle;
                dragOrigin = pos;
                dragStartRect = currentDipRect;
                toolbarCard.Visibility = Visibility.Collapsed;
                styleSubBar.Visibility = Visibility.Collapsed;
                translateSubBar.Visibility = Visibility.Collapsed;
                CaptureMouse();
                e.Handled = true;
                return;
            }

            // 3. 选择模式（V）：优先命中已有标注进行选中并移动；点击空白区域则移动/双击复制选区
            if (currentTool == ScreenshotTool.Select)
            {
                if (HitTestAnnotation(pos) is { } hit)
                {
                    SelectAnnotation(hit.Annotation);
                    BeginAnnotationDrag(hit.Annotation, hit.Handle, pos);
                    e.Handled = true;
                    return;
                }

                SelectAnnotation(null);

                if (e.ClickCount == 2 && currentDipRect.Contains(pos))
                {
                    CommitCopy();
                    e.Handled = true;
                    return;
                }

                if (handle == HandleKind.Move)
                {
                    activeHandle = handle;
                    dragOrigin = pos;
                    dragStartRect = currentDipRect;
                    toolbarCard.Visibility = Visibility.Collapsed;
                    styleSubBar.Visibility = Visibility.Collapsed;
                    translateSubBar.Visibility = Visibility.Collapsed;
                    CaptureMouse();
                    e.Handled = true;
                    return;
                }
            }

            // 4. 绘制模式：在选区内开始新标注
            if (currentTool != ScreenshotTool.Select && currentDipRect.Contains(pos))
            {
                if (currentTool == ScreenshotTool.Step)
                {
                    // 在序号工具下点击任意已有序号：直接选中并拖动，不再叠加盖出新序号
                    if (HitTestAnnotationOfTool(pos, ScreenshotTool.Step) is { } existingStep)
                    {
                        SelectAnnotation(existingStep);
                        BeginAnnotationDrag(existingStep, AnnotationHandle.Move, pos);
                        e.Handled = true;
                        return;
                    }

                    var newStep = new ScreenshotAnnotation
                    {
                        Tool = ScreenshotTool.Step,
                        Color = currentColor,
                        Thickness = currentThickness,
                        Start = pos,
                        StepNumber = stepCounter++
                    };
                    AddAnnotation(newStep, selectNew: true);
                    UpdateModeBadge();
                    // 放下新序号的同时立即支持按住拖动微调位置，松手即定格
                    BeginAnnotationDrag(newStep, AnnotationHandle.Move, pos, alreadySnapshotted: true);
                    e.Handled = true;
                    return;
                }
                if (currentTool == ScreenshotTool.Text)
                {
                    // 在文字工具下单击已有文字：先选中并可拖动（双击则原地进入文字修改）
                    if (HitTestAnnotationOfTool(pos, ScreenshotTool.Text) is { } existingText)
                    {
                        SelectAnnotation(existingText);
                        BeginAnnotationDrag(existingText, AnnotationHandle.Move, pos);
                        e.Handled = true;
                        return;
                    }

                    SelectAnnotation(null);
                    BeginInlineTextEditor(pos);
                    e.Handled = true;
                    return;
                }

                SelectAnnotation(null);
                activeAnnotation = new ScreenshotAnnotation
                {
                    Tool = currentTool,
                    Color = currentColor,
                    Thickness = currentThickness,
                    Start = pos,
                    End = pos,
                    IsGaussianBlur = currentTool == ScreenshotTool.Mosaic && mosaicUseBlur
                };
                if (currentTool is ScreenshotTool.Pen or ScreenshotTool.Highlighter or ScreenshotTool.Mosaic)
                    activeAnnotation.Points.Add(pos);
                CaptureMouse();
                annotationLayer.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (!currentDipRect.Contains(pos))
                ClearSelection();
            else
                return;
        }

        dragOrigin = pos;
        creatingSelection = true;
        topHintBar.Visibility = Visibility.Collapsed;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);

        if (activeAnnotationHandle != AnnotationHandle.None && selectedAnnotation is not null)
        {
            if (!annotationDragModified)
            {
                PushUndoSnapshot();
                annotationDragModified = true;
            }
            if (activeAnnotationHandle == AnnotationHandle.Move)
            {
                selectedAnnotation.Translate(pos - annotationDragLastPos, currentDipRect);
                annotationDragLastPos = pos;
            }
            else
            {
                selectedAnnotation.ApplyHandleDrag(
                    activeAnnotationHandle,
                    pos,
                    currentDipRect,
                    Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            }
            annotationLayer.InvalidateVisual();
            return;
        }

        if (activeAnnotation is not null)
        {
            var clamped = ClampToSelection(pos);
            if (activeAnnotation.Tool is ScreenshotTool.Pen or ScreenshotTool.Highlighter or ScreenshotTool.Mosaic)
            {
                activeAnnotation.Points.Add(clamped);
            }
            else
            {
                activeAnnotation.End = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                    ? ConstrainPoint(activeAnnotation.Start, clamped, activeAnnotation.Tool)
                    : clamped;
            }
            annotationLayer.InvalidateVisual();
            return;
        }

        if (activeHandle != HandleKind.None)
        {
            ApplyHandleResize(pos);
            return;
        }

        if (creatingSelection)
        {
            if (Math.Abs(pos.X - dragOrigin.X) >= 5 || Math.Abs(pos.Y - dragOrigin.Y) >= 5)
            {
                hoveredSmartHit = null;
                ShowSelectionVisuals();
                UpdateSelection(new Rect(
                    Math.Min(dragOrigin.X, pos.X),
                    Math.Min(dragOrigin.Y, pos.Y),
                    Math.Abs(dragOrigin.X - pos.X),
                    Math.Abs(dragOrigin.Y - pos.Y)), null);
            }
            UpdateMagnifier(pos);
            return;
        }

        if (selectionLocked)
        {
            magnifierCard.Visibility = Visibility.Collapsed;
            UpdateCursorForPoint(pos);
            return;
        }

        var screenPx = PointToScreen(pos);
        var hit = detector.HitTest(screenPx, preferWholeWindow: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        if (hit is { } matched)
        {
            hoveredSmartHit = matched;
            var tlDip = PointFromScreen(new Point(matched.PixelBounds.Left, matched.PixelBounds.Top));
            var brDip = PointFromScreen(new Point(matched.PixelBounds.Right, matched.PixelBounds.Bottom));
            var clamped = new Rect(
                Math.Max(0, tlDip.X),
                Math.Max(0, tlDip.Y),
                Math.Max(0, Math.Min(ActualWidth, brDip.X) - Math.Max(0, tlDip.X)),
                Math.Max(0, Math.Min(ActualHeight, brDip.Y) - Math.Max(0, tlDip.Y)));
            if (clamped.Width >= 16 && clamped.Height >= 16)
            {
                ShowSelectionVisuals();
                UpdateSelection(clamped, matched.Label);
                UpdateMagnifier(pos);
                return;
            }
        }

        hoveredSmartHit = null;
        HideSelectionVisuals();
        UpdateMagnifier(pos);
    }

    private static Point ConstrainPoint(Point start, Point end, ScreenshotTool tool)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        if (tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            return new Point(start.X + Math.Sign(dx) * side, start.Y + Math.Sign(dy) * side);
        }
        if (tool == ScreenshotTool.Arrow)
        {
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1)
                return end;
            var angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
            return new Point(start.X + Math.Cos(angle) * len, start.Y + Math.Sin(angle) * len);
        }
        return end;
    }

    private void OnOverlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (activeAnnotationHandle != AnnotationHandle.None)
        {
            activeAnnotationHandle = AnnotationHandle.None;
            annotationDragModified = false;
            ReleaseMouseCapture();
            PositionToolbars(animate: false);
            UpdateCursorForPoint(e.GetPosition(this));
            return;
        }

        if (activeAnnotation is not null)
        {
            ReleaseMouseCapture();
            var finished = activeAnnotation;
            activeAnnotation = null;
            var valid = finished.Tool is ScreenshotTool.Pen or ScreenshotTool.Highlighter or ScreenshotTool.Mosaic
                ? finished.Points.Count >= 2
                : (finished.End - finished.Start).Length >= 3;
            if (valid)
            {
                var selectNew = finished.Tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse or ScreenshotTool.Arrow;
                AddAnnotation(finished, selectNew);
            }
            else
            {
                // 绘图工具下轻点已有标注（未拖出新图形）可直接切换选中它以便移动/调整
                if (finished.Tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse or ScreenshotTool.Arrow
                    && HitTestAnnotation(e.GetPosition(this)) is { } hit)
                {
                    SelectAnnotation(hit.Annotation);
                }
                else
                {
                    annotationLayer.InvalidateVisual();
                }
            }
            UpdateCursorForPoint(e.GetPosition(this));
            return;
        }

        if (activeHandle != HandleKind.None)
        {
            activeHandle = HandleKind.None;
            ReleaseMouseCapture();
            PositionToolbars(animate: false);
            return;
        }

        if (!creatingSelection)
            return;

        creatingSelection = false;
        ReleaseMouseCapture();
        var pos = e.GetPosition(this);
        var moved = Math.Abs(pos.X - dragOrigin.X) >= 5 || Math.Abs(pos.Y - dragOrigin.Y) >= 5;

        if (!moved && hoveredSmartHit is not null && HasValidSelection)
        {
            LockSelection();
            return;
        }

        if (moved)
        {
            UpdateSelection(new Rect(
                Math.Min(dragOrigin.X, pos.X),
                Math.Min(dragOrigin.Y, pos.Y),
                Math.Abs(dragOrigin.X - pos.X),
                Math.Abs(dragOrigin.Y - pos.Y)), null);
        }

        if (!HasValidSelection)
        {
            ClearSelection();
            return;
        }

        LockSelection();
    }

    private bool HasValidSelection => !currentDipRect.IsEmpty && currentDipRect.Width >= 12 && currentDipRect.Height >= 12;

    private void LockSelection()
    {
        selectionLocked = true;
        magnifierCard.Visibility = Visibility.Collapsed;
        topHintBar.Visibility = Visibility.Collapsed;
        foreach (var h in resizeHandles)
            h.Visibility = Visibility.Visible;
        UpdateModeBadge();
        PositionToolbars(animate: true);
        UpdateCursorForPoint(Mouse.GetPosition(this));
    }

    private void ClearSelection()
    {
        CommitActiveTextEditor();
        CancelInPlaceTranslation();
        translatedOverlays.Clear();
        showTranslatedOverlay = false;
        annotations.Clear();
        undoStack.Clear();
        redoStack.Clear();
        activeAnnotation = null;
        selectedAnnotation = null;
        activeAnnotationHandle = AnnotationHandle.None;
        annotationDragModified = false;
        stepCounter = 1;
        selectionLocked = false;
        creatingSelection = false;
        activeHandle = HandleKind.None;
        hoveredSmartHit = null;
        currentTool = ScreenshotTool.Select;
        SyncToolButtonStyles();
        SyncStyleButtons();
        SyncHistoryButtons();
        SyncTranslateUi();
        UpdateModeBadge();
        toolbarCard.Visibility = Visibility.Collapsed;
        styleSubBar.Visibility = Visibility.Collapsed;
        translateSubBar.Visibility = Visibility.Collapsed;
        translateBusyPill.Visibility = Visibility.Collapsed;
        topHintBar.Visibility = Visibility.Visible;
        HideSelectionVisuals();
        annotationLayer.InvalidateVisual();
        Cursor = Cursors.Cross;
    }

    private void ShowSelectionVisuals()
    {
        selectionFrame.Visibility = Visibility.Visible;
        sizeBadge.Visibility = Visibility.Visible;
    }

    private void HideSelectionVisuals()
    {
        currentDipRect = Rect.Empty;
        maskPath.Data = fullGeometry;
        selectionFrame.Visibility = Visibility.Collapsed;
        sizeBadge.Visibility = Visibility.Collapsed;
        foreach (var h in resizeHandles)
            h.Visibility = Visibility.Collapsed;
    }

    private void UpdateSelection(Rect rect, string? smartLabel)
    {
        currentDipRect = rect;
        maskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeometry, new RectangleGeometry(currentDipRect));

        Canvas.SetLeft(selectionFrame, currentDipRect.Left - 1.6);
        Canvas.SetTop(selectionFrame, currentDipRect.Top - 1.6);
        selectionFrame.Width = currentDipRect.Width + 3.2;
        selectionFrame.Height = currentDipRect.Height + 3.2;

        var cx = currentDipRect.Left + currentDipRect.Width * 0.5;
        var cy = currentDipRect.Top + currentDipRect.Height * 0.5;
        Point[] pts =
        [
            new(currentDipRect.Left, currentDipRect.Top),
            new(cx, currentDipRect.Top),
            new(currentDipRect.Right, currentDipRect.Top),
            new(currentDipRect.Right, cy),
            new(currentDipRect.Right, currentDipRect.Bottom),
            new(cx, currentDipRect.Bottom),
            new(currentDipRect.Left, currentDipRect.Bottom),
            new(currentDipRect.Left, cy)
        ];
        for (var i = 0; i < 8; i++)
        {
            Canvas.SetLeft(resizeHandles[i], pts[i].X - 4.25);
            Canvas.SetTop(resizeHandles[i], pts[i].Y - 4.25);
        }

        var (pw, ph) = SelectionPixelSize();
        var title = string.IsNullOrWhiteSpace(smartLabel)
            ? $"{pw} × {ph}"
            : $"{(smartLabel.Length > 20 ? smartLabel[..20] + "…" : smartLabel)} · {pw} × {ph}";
        sizeText.Text = title;
        Canvas.SetLeft(sizeBadge, Math.Clamp(currentDipRect.Left, 8, Math.Max(8, ActualWidth - 260)));
        var badgeTop = currentDipRect.Top - 32 >= 8 ? currentDipRect.Top - 32 : currentDipRect.Top + 8;
        Canvas.SetTop(sizeBadge, badgeTop);
        annotationLayer.InvalidateVisual();
    }

    private void PositionToolbars(bool animate)
    {
        if (!selectionLocked || !HasValidSelection)
            return;

        var wasHidden = toolbarCard.Visibility != Visibility.Visible;
        toolbarCard.Visibility = Visibility.Visible;
        toolbarCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var barW = toolbarCard.DesiredSize.Width;
        var barH = toolbarCard.DesiredSize.Height;

        var showStyleSub = currentTool != ScreenshotTool.Select || selectedAnnotation is not null;
        var showTranslateSub = !showStyleSub && translatedOverlays.Count > 0;
        styleSubBar.Visibility = showStyleSub ? Visibility.Visible : Visibility.Collapsed;
        translateSubBar.Visibility = showTranslateSub ? Visibility.Visible : Visibility.Collapsed;

        var activeSub = showStyleSub ? styleSubBar : showTranslateSub ? translateSubBar : null;
        var subH = 0.0;
        var subW = 0.0;
        if (activeSub is not null)
        {
            activeSub.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            subW = activeSub.DesiredSize.Width;
            subH = activeSub.DesiredSize.Height + 6;
        }

        var barLeft = Math.Clamp(currentDipRect.Right - barW, 10, Math.Max(10, ActualWidth - barW - 10));
        var placeBelow = currentDipRect.Bottom + 10 + barH + subH <= ActualHeight - 8;
        var placeAbove = !placeBelow && currentDipRect.Top - 10 - barH - subH >= 8;
        var barTop = placeBelow
            ? currentDipRect.Bottom + 10
            : placeAbove
                ? currentDipRect.Top - barH - 10
                : Math.Max(10, currentDipRect.Bottom - barH - 12);

        Canvas.SetLeft(toolbarCard, Math.Round(barLeft));
        Canvas.SetTop(toolbarCard, Math.Round(barTop));

        if (activeSub is not null)
        {
            var subLeft = Math.Clamp(barLeft, 10, Math.Max(10, ActualWidth - subW - 10));
            var subTop = placeBelow
                ? barTop + barH + 6
                : Math.Max(10, barTop - subH);
            Canvas.SetLeft(activeSub, Math.Round(subLeft));
            Canvas.SetTop(activeSub, Math.Round(subTop));
        }

        if (animate && wasHidden && SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            toolbarCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
            toolbarSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(placeBelow ? 6 : -6, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        }
    }

    private void UpdateMagnifier(Point dipPos)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;
        var pxX = (int)Math.Round(dipPos.X * screen.PixelWidth / ActualWidth);
        var pxY = (int)Math.Round(dipPos.Y * screen.PixelHeight / ActualHeight);
        const int halfW = 11;
        const int halfH = 8;
        var cropX = Math.Clamp(pxX - halfW, 0, Math.Max(0, screen.PixelWidth - halfW * 2 - 1));
        var cropY = Math.Clamp(pxY - halfH, 0, Math.Max(0, screen.PixelHeight - halfH * 2 - 1));
        var cropW = Math.Min(halfW * 2 + 1, screen.PixelWidth - cropX);
        var cropH = Math.Min(halfH * 2 + 1, screen.PixelHeight - cropY);
        if (cropW > 0 && cropH > 0)
            magnifierImage.Source = new CroppedBitmap(screen.Bitmap, new Int32Rect(cropX, cropY, cropW, cropH));

        var c = screen.GetPixelColor(pxX, pxY);
        currentHexColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        colorSwatchPreview.Background = new SolidColorBrush(c);
        magnifierInfo.Text = $"{currentHexColor}  ({pxX},{pxY})";
        magnifierCard.Visibility = Visibility.Visible;

        var left = dipPos.X + 20 + 124 <= ActualWidth ? dipPos.X + 20 : dipPos.X - 144;
        var top = dipPos.Y + 20 + 114 <= ActualHeight ? dipPos.Y + 20 : dipPos.Y - 130;
        Canvas.SetLeft(magnifierCard, Math.Max(6, left));
        Canvas.SetTop(magnifierCard, Math.Max(6, top));
    }

    private HandleKind HitTestHandle(Point pos)
    {
        const double hitR = 9;
        var r = currentDipRect;
        var cx = r.Left + r.Width * 0.5;
        var cy = r.Top + r.Height * 0.5;
        (HandleKind Kind, Point Pt)[] points =
        [
            (HandleKind.NW, new(r.Left, r.Top)),
            (HandleKind.N, new(cx, r.Top)),
            (HandleKind.NE, new(r.Right, r.Top)),
            (HandleKind.E, new(r.Right, cy)),
            (HandleKind.SE, new(r.Right, r.Bottom)),
            (HandleKind.S, new(cx, r.Bottom)),
            (HandleKind.SW, new(r.Left, r.Bottom)),
            (HandleKind.W, new(r.Left, cy))
        ];
        foreach (var (kind, pt) in points)
            if (Math.Abs(pos.X - pt.X) <= hitR && Math.Abs(pos.Y - pt.Y) <= hitR)
                return kind;
        return r.Contains(pos) ? HandleKind.Move : HandleKind.None;
    }

    private void UpdateCursorForPoint(Point pos)
    {
        if (!selectionLocked)
        {
            Cursor = Cursors.Cross;
            return;
        }

        if (selectedAnnotation is not null)
        {
            var selHandle = selectedAnnotation.HitTestHandle(pos);
            if (selHandle != AnnotationHandle.None)
            {
                Cursor = GetAnnotationHandleCursor(selHandle);
                return;
            }
            if (selectedAnnotation.HitTestBody(pos))
            {
                Cursor = Cursors.SizeAll;
                return;
            }
        }

        var handle = HitTestHandle(pos);
        if (handle != HandleKind.None && handle != HandleKind.Move)
        {
            Cursor = handle switch
            {
                HandleKind.NW or HandleKind.SE => Cursors.SizeNWSE,
                HandleKind.NE or HandleKind.SW => Cursors.SizeNESW,
                HandleKind.N or HandleKind.S => Cursors.SizeNS,
                HandleKind.E or HandleKind.W => Cursors.SizeWE,
                _ => Cursors.Cross
            };
            return;
        }

        if (currentTool == ScreenshotTool.Select && HitTestAnnotation(pos) is { } hit)
        {
            Cursor = hit.Handle != AnnotationHandle.None
                ? GetAnnotationHandleCursor(hit.Handle)
                : Cursors.SizeAll;
            return;
        }

        if (currentTool is ScreenshotTool.Step or ScreenshotTool.Text &&
            HitTestAnnotationOfTool(pos, currentTool) is not null)
        {
            Cursor = Cursors.SizeAll;
            return;
        }

        Cursor = handle switch
        {
            HandleKind.Move => currentTool == ScreenshotTool.Select
                ? Cursors.SizeAll
                : currentTool == ScreenshotTool.Text ? Cursors.IBeam : Cursors.Cross,
            _ => Cursors.Cross
        };
    }

    private static Cursor GetAnnotationHandleCursor(AnnotationHandle handle) => handle switch
    {
        AnnotationHandle.NW or AnnotationHandle.SE => Cursors.SizeNWSE,
        AnnotationHandle.NE or AnnotationHandle.SW => Cursors.SizeNESW,
        AnnotationHandle.Start or AnnotationHandle.End => Cursors.Hand,
        AnnotationHandle.Move => Cursors.SizeAll,
        _ => Cursors.Cross
    };

    private (ScreenshotAnnotation Annotation, AnnotationHandle Handle)? HitTestAnnotation(Point dipPos)
    {
        for (var i = annotations.Count - 1; i >= 0; i--)
        {
            var ann = annotations[i];
            var h = ann.HitTestHandle(dipPos);
            if (h != AnnotationHandle.None)
                return (ann, h);
            if (ann.HitTestBody(dipPos))
                return (ann, AnnotationHandle.Move);
        }
        return null;
    }

    private ScreenshotAnnotation? HitTestAnnotationOfTool(Point dipPos, ScreenshotTool tool)
    {
        for (var i = annotations.Count - 1; i >= 0; i--)
        {
            var ann = annotations[i];
            if (ann.Tool == tool && ann.HitTestBody(dipPos))
                return ann;
        }
        return null;
    }

    private void BeginAnnotationDrag(ScreenshotAnnotation annotation, AnnotationHandle handle, Point pos, bool alreadySnapshotted = false)
    {
        if (handle is AnnotationHandle.NW or AnnotationHandle.NE or AnnotationHandle.SE or AnnotationHandle.SW)
            annotation.PrepareCornerDrag(handle);
        activeAnnotationHandle = handle;
        annotationDragLastPos = pos;
        annotationDragModified = alreadySnapshotted;
        toolbarCard.Visibility = Visibility.Collapsed;
        styleSubBar.Visibility = Visibility.Collapsed;
        translateSubBar.Visibility = Visibility.Collapsed;
        CaptureMouse();
    }

    private void ApplyHandleResize(Point pos)
    {
        var dx = pos.X - dragOrigin.X;
        var dy = pos.Y - dragOrigin.Y;
        var l = dragStartRect.Left;
        var t = dragStartRect.Top;
        var r = dragStartRect.Right;
        var b = dragStartRect.Bottom;

        if (Math.Abs(dx) >= 1 || Math.Abs(dy) >= 1)
            ClearInPlaceTranslation();

        if (activeHandle == HandleKind.Move)
        {
            var w = dragStartRect.Width;
            var h = dragStartRect.Height;
            var nl = Math.Clamp(l + dx, 0, Math.Max(0, ActualWidth - w));
            var nt = Math.Clamp(t + dy, 0, Math.Max(0, ActualHeight - h));
            UpdateSelection(new Rect(nl, nt, w, h), null);
            return;
        }

        if (activeHandle is HandleKind.NW or HandleKind.W or HandleKind.SW)
            l = Math.Clamp(l + dx, 0, Math.Max(0, r - 16));
        if (activeHandle is HandleKind.NE or HandleKind.E or HandleKind.SE)
            r = Math.Clamp(r + dx, Math.Min(ActualWidth, l + 16), ActualWidth);
        if (activeHandle is HandleKind.NW or HandleKind.N or HandleKind.NE)
            t = Math.Clamp(t + dy, 0, Math.Max(0, b - 16));
        if (activeHandle is HandleKind.SW or HandleKind.S or HandleKind.SE)
            b = Math.Clamp(b + dy, Math.Min(ActualHeight, t + 16), ActualHeight);

        UpdateSelection(new Rect(l, t, r - l, b - t), null);
    }

    private Point ClampToSelection(Point p) => new(
        Math.Clamp(p.X, currentDipRect.Left, currentDipRect.Right),
        Math.Clamp(p.Y, currentDipRect.Top, currentDipRect.Bottom));

    private void BeginInlineTextEditor(Point pos, ScreenshotAnnotation? existing = null)
    {
        CommitActiveTextEditor();
        editingTextAnnotation = existing;
        activeTextOrigin = existing?.Start ?? pos;
        if (existing is not null)
        {
            currentColor = existing.Color;
            currentThickness = existing.Thickness;
            selectedAnnotation = null;
            SyncStyleButtons();
        }
        var editorColor = existing?.Color ?? currentColor;
        var editorFontSize = existing?.FontSize ?? GetActiveFontSize();
        var box = new TextBox
        {
            Text = existing?.Text ?? "",
            MinWidth = 96,
            MaxWidth = Math.Max(140, currentDipRect.Right - activeTextOrigin.X - 4),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = editorFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(editorColor),
            CaretBrush = new SolidColorBrush(editorColor),
            Background = new SolidColorBrush(Color.FromArgb(182, 16, 18, 28)),
            BorderBrush = new SolidColorBrush(AccentColor),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(6, 3, 6, 3)
        };
        box.LostKeyboardFocus += (_, _) => CommitActiveTextEditor();
        Canvas.SetLeft(box, activeTextOrigin.X);
        Canvas.SetTop(box, activeTextOrigin.Y);
        overlayCanvas.Children.Add(box);
        activeTextEditor = box;
        annotationLayer.InvalidateVisual();
        box.Focus();
        if (existing is not null)
            box.SelectAll();
    }

    private void CommitActiveTextEditor()
    {
        if (activeTextEditor is not { } box)
            return;
        var text = box.Text.Trim();
        var fontSize = box.FontSize;
        var maxTextWidth = Math.Max(0, box.MaxWidth - box.Padding.Left - box.Padding.Right);
        var editingTarget = editingTextAnnotation;
        RemoveActiveTextEditor();

        if (editingTarget is not null)
        {
            if (text.Length == 0)
            {
                PushUndoSnapshot();
                annotations.Remove(editingTarget);
                selectedAnnotation = null;
            }
            else if (text != editingTarget.Text ||
                     editingTarget.Color != currentColor ||
                     Math.Abs(editingTarget.FontSize - fontSize) > 0.1 ||
                     Math.Abs(editingTarget.Thickness - currentThickness) > 0.1 ||
                     Math.Abs(editingTarget.MaxWidth - maxTextWidth) > 0.1)
            {
                PushUndoSnapshot();
                editingTarget.Text = text;
                editingTarget.Color = currentColor;
                editingTarget.FontSize = fontSize;
                editingTarget.Thickness = currentThickness;
                editingTarget.MaxWidth = maxTextWidth;
                selectedAnnotation = editingTarget;
            }
            else
            {
                selectedAnnotation = editingTarget;
            }
            SyncStyleButtons();
            SyncHistoryButtons();
            UpdateModeBadge();
            PositionToolbars(animate: false);
            annotationLayer.InvalidateVisual();
            return;
        }

        if (text.Length == 0)
            return;
        AddAnnotation(new ScreenshotAnnotation
        {
            Tool = ScreenshotTool.Text,
            Color = currentColor,
            Thickness = currentThickness,
            Start = activeTextOrigin,
            Text = text,
            FontSize = fontSize,
            MaxWidth = maxTextWidth
        }, selectNew: true);
    }

    private void RemoveActiveTextEditor()
    {
        if (activeTextEditor is null)
            return;
        overlayCanvas.Children.Remove(activeTextEditor);
        activeTextEditor = null;
        if (editingTextAnnotation is not null)
        {
            editingTextAnnotation = null;
            annotationLayer.InvalidateVisual();
        }
    }

    private List<ScreenshotAnnotation> CloneAnnotations() => annotations.Select(a => a.Clone()).ToList();

    private void PushUndoSnapshot()
    {
        undoStack.Add(CloneAnnotations());
        if (undoStack.Count > 60)
            undoStack.RemoveAt(0);
        redoStack.Clear();
        SyncHistoryButtons();
    }

    private int ComputeNextStepNumber()
    {
        var maxStep = 0;
        foreach (var item in annotations)
        {
            if (item.Tool == ScreenshotTool.Step && item.StepNumber > maxStep)
                maxStep = item.StepNumber;
        }
        return maxStep + 1;
    }

    private void AddAnnotation(ScreenshotAnnotation item, bool selectNew = false)
    {
        PushUndoSnapshot();
        annotations.Add(item);
        selectedAnnotation = selectNew ? item : null;
        SyncStyleButtons();
        SyncHistoryButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
    }

    private void DeleteSelectedAnnotation()
    {
        if (selectedAnnotation is null)
            return;
        PushUndoSnapshot();
        annotations.Remove(selectedAnnotation);
        selectedAnnotation = null;
        stepCounter = ComputeNextStepNumber();
        SyncStyleButtons();
        SyncHistoryButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
    }

    private void UndoAnnotation()
    {
        if (undoStack.Count == 0)
            return;
        redoStack.Add(CloneAnnotations());
        var prev = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        annotations.Clear();
        annotations.AddRange(prev);
        selectedAnnotation = null;
        stepCounter = ComputeNextStepNumber();
        SyncStyleButtons();
        SyncHistoryButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
    }

    private void RedoAnnotation()
    {
        if (redoStack.Count == 0)
            return;
        undoStack.Add(CloneAnnotations());
        var next = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        annotations.Clear();
        annotations.AddRange(next);
        selectedAnnotation = null;
        stepCounter = ComputeNextStepNumber();
        SyncStyleButtons();
        SyncHistoryButtons();
        UpdateModeBadge();
        PositionToolbars(animate: false);
        annotationLayer.InvalidateVisual();
    }

    private (int Width, int Height) SelectionPixelSize()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || currentDipRect.IsEmpty)
            return (0, 0);
        var scaleX = screen.PixelWidth / ActualWidth;
        var scaleY = screen.PixelHeight / ActualHeight;
        return (Math.Max(1, (int)Math.Round(currentDipRect.Width * scaleX)),
            Math.Max(1, (int)Math.Round(currentDipRect.Height * scaleY)));
    }

    private BitmapSource? RenderSelectionRawBitmap()
    {
        if (!HasValidSelection || ActualWidth <= 0 || ActualHeight <= 0)
            return null;

        var scaleX = screen.PixelWidth / ActualWidth;
        var scaleY = screen.PixelHeight / ActualHeight;
        var pxX = Math.Clamp((int)Math.Round(currentDipRect.Left * scaleX), 0, screen.PixelWidth - 1);
        var pxY = Math.Clamp((int)Math.Round(currentDipRect.Top * scaleY), 0, screen.PixelHeight - 1);
        var pxW = Math.Clamp((int)Math.Round(currentDipRect.Width * scaleX), 1, screen.PixelWidth - pxX);
        var pxH = Math.Clamp((int)Math.Round(currentDipRect.Height * scaleY), 1, screen.PixelHeight - pxY);

        var cropped = new CroppedBitmap(screen.Bitmap, new Int32Rect(pxX, pxY, pxW, pxH));
        cropped.Freeze();
        return cropped;
    }

    private BitmapSource? RenderSelectionBitmap()
    {
        CommitActiveTextEditor();
        if (!HasValidSelection || ActualWidth <= 0 || ActualHeight <= 0)
            return null;

        var scaleX = screen.PixelWidth / ActualWidth;
        var scaleY = screen.PixelHeight / ActualHeight;
        var pxX = Math.Clamp((int)Math.Round(currentDipRect.Left * scaleX), 0, screen.PixelWidth - 1);
        var pxY = Math.Clamp((int)Math.Round(currentDipRect.Top * scaleY), 0, screen.PixelHeight - 1);
        var pxW = Math.Clamp((int)Math.Round(currentDipRect.Width * scaleX), 1, screen.PixelWidth - pxX);
        var pxH = Math.Clamp((int)Math.Round(currentDipRect.Height * scaleY), 1, screen.PixelHeight - pxY);

        var cropped = new CroppedBitmap(screen.Bitmap, new Int32Rect(pxX, pxY, pxW, pxH));
        var hasOverlays = showTranslatedOverlay && translatedOverlays.Count > 0;
        if (annotations.Count == 0 && !hasOverlays)
        {
            cropped.Freeze();
            return cropped;
        }

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(cropped, new Rect(0, 0, pxW, pxH));
            var origin = new Point(currentDipRect.Left, currentDipRect.Top);
            if (hasOverlays)
                RenderTranslatedOverlays(dc, translatedOverlays, origin, scaleX, scaleY);
            foreach (var item in annotations)
                item.Render(dc, origin, scaleX, scaleY, screen, scaleX, scaleY);
        }

        var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private void CommitCopy()
    {
        if (RenderSelectionBitmap() is not { } bmp)
            return;
        try { Clipboard.SetImage(bmp); }
        catch (ExternalException) { }
        ResultBitmap = bmp;
        Outcome = ScreenshotOutcome.Copied;
        Close();
    }

    private void CommitOcr()
    {
        // OCR 始终识别干净原图，避免把原地译文盖层当成原文重复识别
        if (RenderSelectionRawBitmap() is not { } bmp)
            return;
        ResultBitmap = bmp;
        Outcome = ScreenshotOutcome.Ocr;
        Close();
    }

    private void CommitOcrTranslate()
    {
        // 分栏详看始终传入干净原图，并直接复用已完成的原文/译文结果，避免重识译文图导致中翻英倒置
        if (RenderSelectionRawBitmap() is not { } bmp)
            return;
        ResultBitmap = bmp;
        if (translatedOverlays.Count > 0)
        {
            InitialOcrText = JoinOverlaysPreservingRows(translatedOverlays, translated: false);
            InitialTranslatedText = JoinOverlaysPreservingRows(translatedOverlays, translated: true);
            InitialTargetLanguage = inPlaceTargetLang;
            InitialTranslateProvider = lastInPlaceProvider;
            InitialTranslateElapsedMs = lastInPlaceElapsedMs;
        }
        Outcome = ScreenshotOutcome.OcrTranslate;
        Close();
    }

    private void CommitLongShot()
    {
        if (!HasValidSelection || ActualWidth <= 0 || ActualHeight <= 0)
            return;
        var scaleX = screen.PixelWidth / ActualWidth;
        var scaleY = screen.PixelHeight / ActualHeight;
        var pxX = screen.VirtualLeft + (int)Math.Round(currentDipRect.Left * scaleX);
        var pxY = screen.VirtualTop + (int)Math.Round(currentDipRect.Top * scaleY);
        var pxW = Math.Max(16, (int)Math.Round(currentDipRect.Width * scaleX));
        var pxH = Math.Max(16, (int)Math.Round(currentDipRect.Height * scaleY));
        ResultScreenPixelBounds = new Int32Rect(pxX, pxY, pxW, pxH);
        ResultScreenDipBounds = new Rect(Left + currentDipRect.Left, Top + currentDipRect.Top,
            currentDipRect.Width, currentDipRect.Height);
        Outcome = ScreenshotOutcome.LongShot;
        Close();
    }

    private void QueuePinAndContinue()
    {
        if (RenderSelectionBitmap() is not { } bmp)
            return;
        var bounds = new Rect(Left + currentDipRect.Left, Top + currentDipRect.Top,
            currentDipRect.Width, currentDipRect.Height);
        QueuedPins.Add((bmp, bounds));
        ClearSelection();
        topHintText.Text = $"已连钉 {QueuedPins.Count} 张 · 继续框选下一区域（按 Esc 结束并全部钉在桌面）";
    }

    private void CommitPin()
    {
        if (RenderSelectionBitmap() is not { } bmp)
            return;
        ResultBitmap = bmp;
        ResultScreenDipBounds = new Rect(Left + currentDipRect.Left, Top + currentDipRect.Top,
            currentDipRect.Width, currentDipRect.Height);
        Outcome = ScreenshotOutcome.Pinned;
        Close();
    }

    private void CommitSave()
    {
        if (RenderSelectionBitmap() is not { } bmp)
            return;
        Topmost = false;
        var dialog = new SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
            FileName = $"DesktopQuery_截图_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(this) != true)
        {
            Topmost = true;
            return;
        }
        try
        {
            PinnedScreenshotWindow.SaveBitmapToFile(bmp, dialog.FileName);
            ResultBitmap = bmp;
            SavedFilePath = dialog.FileName;
            Outcome = ScreenshotOutcome.Saved;
            Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Topmost = true;
        }
    }

    private sealed class AnnotationLayer(
        List<ScreenshotAnnotation> items,
        Func<ScreenshotAnnotation?> getActive,
        Func<ScreenshotAnnotation?> getSelected,
        Func<ScreenshotAnnotation?> getHidden,
        Func<IReadOnlyList<TranslatedBlockOverlay>?> getTranslatedOverlays,
        Func<Rect> getClipRect,
        CapturedScreen screen,
        Func<double> getWidth,
        Func<double> getHeight) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            var clip = getClipRect();
            if (clip.IsEmpty || clip.Width <= 0 || clip.Height <= 0)
                return;
            var w = getWidth();
            var h = getHeight();
            if (w <= 0 || h <= 0)
                return;
            var dipToPxX = screen.PixelWidth / w;
            var dipToPxY = screen.PixelHeight / h;
            var hidden = getHidden();
            dc.PushClip(new RectangleGeometry(clip));
            if (getTranslatedOverlays() is { Count: > 0 } overlays)
                RenderTranslatedOverlays(dc, overlays, new Point(0, 0), 1.0, 1.0);
            foreach (var item in items)
            {
                if (!ReferenceEquals(item, hidden))
                    item.Render(dc, new Point(0, 0), 1.0, 1.0, screen, dipToPxX, dipToPxY);
            }
            getActive()?.Render(dc, new Point(0, 0), 1.0, 1.0, screen, dipToPxX, dipToPxY);
            dc.Pop();
            var sel = getSelected();
            if (sel is not null && !ReferenceEquals(sel, hidden))
                sel.RenderSelectionAdorner(dc);
        }
    }
}
