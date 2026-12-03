using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DesktopSearch;

// 微信同款精致浅色分栏 OCR 识字与看图窗：
// - 支持双引擎即时切换（智能自适应 / PP-OCRv5 高精度 / 极速省内存系统 OCR）与按需在线下载模型
// - 顶部极简细线图标栏 + 左侧原图对照缩放平移 + 右侧纯净宽敞文字区 + 底部居中图标动作栏
internal sealed partial class OcrResultWindow : Window
{
    private static readonly Regex UrlRegex = MyUrlRegex();

    [GeneratedRegex(@"https?://[^\s\u4e00-\u9fff""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex MyUrlRegex();

    private static readonly Color SurfaceTopBar = Color.FromRgb(0xF5, 0xF6, 0xF8);
    private static readonly Color SurfaceLeftStage = Color.FromRgb(0xF7, 0xF8, 0xFA);
    private static readonly Color SurfaceRightStage = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color HairlineColor = Color.FromRgb(0xE8, 0xEA, 0xEE);
    private static readonly Color IconStrokeColor = Color.FromRgb(0x43, 0x48, 0x52);
    private static readonly Color ActiveGreenColor = Color.FromRgb(0x07, 0xC1, 0x60);
    private static readonly Color AccentBlueColor = Color.FromRgb(0x25, 0x63, 0xEB);
    private static readonly Color TextPrimaryColor = Color.FromRgb(0x1F, 0x23, 0x29);
    private static readonly Color TextMutedColor = Color.FromRgb(0x73, 0x7A, 0x87);

    private enum RightTextViewMode { OriginalOnly, Bilingual, TranslationOnly }

    private BitmapSource currentBitmap;
    private readonly Action<string>? notify;
    private readonly Action<BitmapSource>? pinBitmap;
    private readonly Func<OcrEngineMode>? getOcrMode;
    private readonly Action<OcrEngineMode>? setOcrMode;
    private readonly Func<DeepSeekConfig>? getDeepSeekConfig;

    private readonly Border shellBorder;
    private readonly Grid splitGrid;
    private readonly ColumnDefinition leftCol;
    private readonly ColumnDefinition splitterCol;
    private readonly ColumnDefinition rightCol;
    private readonly GridSplitter splitter;
    private readonly Border rightPane;

    private readonly Border imageStage;
    private readonly Image previewImage;
    private readonly ScaleTransform imageScale = new(1, 1);
    private readonly TranslateTransform imageTranslate = new(0, 0);
    private readonly Border zoomHud;
    private readonly TextBlock zoomHudText;
    private readonly DispatcherTimer zoomHudTimer;

    private readonly Border modelBanner;
    private readonly TextBlock modelBannerText;
    private readonly Button modelBannerActionBtn;
    private readonly Border translateBar;
    private readonly Button viewOriginalPill;
    private readonly Button viewBilingualPill;
    private readonly Button viewTranslationPill;
    private readonly Button targetLangBtn;
    private readonly TextBlock targetLangLabel;
    private readonly Button translateChannelBtn;
    private readonly TextBlock translateChannelLabel;
    private readonly Grid textContentGrid;
    private readonly RowDefinition originalRow;
    private readonly RowDefinition textSplitterRow;
    private readonly RowDefinition translationRow;
    private readonly GridSplitter textHorizontalSplitter;
    private readonly Grid translationContainer;
    private readonly TextBlock translationHeaderLabel;
    private readonly TextBox textBox;
    private readonly TextBox translationBox;
    private readonly TextBlock statusDotText;
    private readonly TextBlock charCountText;
    private readonly Button topPinBtn;
    private readonly Button topTranslateBtn;
    private readonly Button topOcrToggleBtn;
    private readonly Button engineModeBtn;
    private readonly TextBlock engineModeLabel;
    private readonly Button maximizeBtn;
    private readonly StackPanel bottomActions;
    private readonly Button copyAllBtn;
    private readonly TextBlock copyAllLabel;
    private readonly System.Windows.Shapes.Path copyAllIcon;
    private readonly Button copyTranslationBtn;
    private readonly TextBlock copyTranslationLabel;
    private readonly System.Windows.Shapes.Path copyTranslationIcon;
    private readonly Button copyBilingualBtn;
    private readonly TextBlock copyBilingualLabel;
    private readonly System.Windows.Shapes.Path copyBilingualIcon;
    private readonly Button mergeLinesBtn;
    private readonly TextBlock mergeLinesLabel;
    private readonly Button openUrlBtn;

    private OcrEngineMode currentMode;
    private RightTextViewMode rightViewMode = RightTextViewMode.OriginalOnly;
    private TranslateTargetLanguage targetLanguage = TranslateTargetLanguage.Auto;
    private TranslateChannelMode translateChannel = TranslateChannelMode.Auto;
    private readonly bool autoTranslateOnOpen;
    private double zoomFactor = 1.0;
    private bool fitToStage = true;
    private bool panning;
    private Point panStartMouse;
    private Point panStartOffset;
    private bool ocrPanelVisible = true;
    private string rawRecognizedText = "";
    private string rawTranslatedText = "";
    private bool linesMerged;
    private string? detectedUrl;
    private bool ocrBusy;
    private CancellationTokenSource? downloadCts;
    private CancellationTokenSource? translateCts;

    internal OcrResultWindow(
        BitmapSource sourceBitmap,
        string? initialRecognizedText = null,
        int initialLineCount = 0,
        Action<string>? notify = null,
        Action<BitmapSource>? pinBitmap = null,
        Func<OcrEngineMode>? getOcrMode = null,
        Action<OcrEngineMode>? setOcrMode = null,
        Func<DeepSeekConfig>? getDeepSeekConfig = null,
        bool autoTranslate = false,
        string? initialTranslatedText = null,
        TranslateTargetLanguage initialTargetLanguage = TranslateTargetLanguage.Auto,
        string? initialTranslateProvider = null,
        int initialTranslateElapsedMs = 0)
    {
        currentBitmap = sourceBitmap;
        this.notify = notify;
        this.pinBitmap = pinBitmap;
        this.getOcrMode = getOcrMode;
        this.setOcrMode = setOcrMode;
        this.getDeepSeekConfig = getDeepSeekConfig;
        autoTranslateOnOpen = autoTranslate;
        targetLanguage = initialTargetLanguage;
        currentMode = getOcrMode?.Invoke() ?? OcrEngineMode.Auto;

        Title = "文字识别 (OCR)";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = true;
        Width = 960;
        Height = 590;
        MinWidth = 680;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        if (Application.Current?.MainWindow?.Icon is { } appIcon)
            Icon = appIcon;

        // 1. 顶部极简细线图标栏
        topPinBtn = BuildToolbarIcon(
            "M12,17 V22 M9,10.76 A2,2 0 0 1 7.89,12.55 L7,13 A2,2 0 0 0 6,14.73 V17 H18 V14.73 A2,2 0 0 0 17,13 L16.11,12.55 A2,2 0 0 1 15,10.76 V7 A1,1 0 0 1 16,6 A2,2 0 0 0 16,2 H8 A2,2 0 0 0 8,6 A1,1 0 0 1 9,7 Z",
            "窗口置顶（已开启）", ToggleTopmost);
        topTranslateBtn = BuildToolbarIcon(
            "M5,8 L11,14 M4,14 L10,8 L12,5 M2,5 H14 M7,2 H8 M22,22 L17,12 L12,22 M14,18 H20",
            "翻译识别文字（中英互译 · DeepSeek 流式 / 免密通道）", ToggleTranslation);
        topOcrToggleBtn = BuildToolbarIcon(
            "M3,7 V5 A2,2 0 0 1 5,3 H7 M17,3 H19 A2,2 0 0 1 21,5 V7 M21,17 V19 A2,2 0 0 1 19,21 H17 M7,21 H5 A2,2 0 0 1 3,19 V17 M7,8 H17 M12,8 V16 M9.5,16 H14.5",
            "显示 / 隐藏识别结果栏", ToggleOcrPanel);

        engineModeLabel = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(TextPrimaryColor),
            VerticalAlignment = VerticalAlignment.Center
        };
        engineModeBtn = new Button
        {
            OverridesDefaultStyle = true,
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(4, 0, 2, 0),
            Cursor = Cursors.Hand,
            Background = new SolidColorBrush(Color.FromRgb(0xEA, 0xEC, 0xF0)),
            BorderThickness = new Thickness(0),
            ToolTip = "切换 OCR 识别引擎或管理离线高精度模型",
            Content = engineModeLabel
        };
        engineModeBtn.Template = BuildLightIconTemplate(hoverColor: Color.FromRgb(0xDF, 0xE3, 0xEA), radius: new CornerRadius(7));
        engineModeBtn.Click += (_, _) => OpenEngineModeMenu();

        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTools.Children.Add(topPinBtn);
        leftTools.Children.Add(BuildToolbarSeparator());
        leftTools.Children.Add(BuildToolbarIcon(
            "M11,3 A8,8 0 1 0 11,19 A8,8 0 1 0 11,3 Z M21,21 L16.65,16.65 M11,8 V14 M8,11 H14",
            "放大 (+ / 滚轮上)", () => AdjustZoom(1.2)));
        leftTools.Children.Add(BuildToolbarIcon(
            "M11,3 A8,8 0 1 0 11,19 A8,8 0 1 0 11,3 Z M21,21 L16.65,16.65 M8,11 H14",
            "缩小 (- / 滚轮下)", () => AdjustZoom(1.0 / 1.2)));
        leftTools.Children.Add(BuildToolbarIcon(
            "M4,5 A2,2 0 0 1 6,3 H18 A2,2 0 0 1 20,5 V19 A2,2 0 0 1 18,21 H6 A2,2 0 0 1 4,19 Z M8,9 V15 M12,10.2 V10.5 M12,13.5 V13.8 M16,9 V15",
            "切换 1:1 原始大小 / 适应窗口", ToggleFitAndOneToOne));
        leftTools.Children.Add(BuildToolbarSeparator());
        leftTools.Children.Add(BuildToolbarIcon(
            "M21,12 A9,9 0 1 1 18.36,5.64 L21,8.3 M21,3 V8.3 H15.7",
            "顺时针旋转 90°", RotateClockwise));
        leftTools.Children.Add(BuildToolbarIcon(
            "M9,9 H19 A2,2 0 0 1 21,11 V19 A2,2 0 0 1 19,21 H11 A2,2 0 0 1 9,19 V9 Z M5,15 H4 A2,2 0 0 1 2,13 V4 A2,2 0 0 1 4,2 H13 A2,2 0 0 1 15,4 V5",
            "复制原图", CopySourceImage));
        leftTools.Children.Add(BuildToolbarSeparator());
        leftTools.Children.Add(topTranslateBtn);
        leftTools.Children.Add(topOcrToggleBtn);
        leftTools.Children.Add(BuildToolbarIcon(
            "M3,12 A9,9 0 0 1 18.6,6.3 L21,8.7 M21,3.5 V8.7 H15.8 M21,12 A9,9 0 0 1 5.4,17.7 L3,15.3 M3,20.5 V15.3 H8.2",
            "重新识别文字", () => _ = RunOcrInternalAsync()));
        leftTools.Children.Add(BuildToolbarIcon(
            "M12,3 V15 M7,10 L12,15 L17,10 M4,17 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V17",
            "另存为图片", SaveSourceImage));
        if (pinBitmap is not null)
        {
            leftTools.Children.Add(BuildToolbarIcon(
                "M3,5 A2,2 0 0 1 5,3 H19 A2,2 0 0 1 21,5 V15 A2,2 0 0 1 19,17 H5 A2,2 0 0 1 3,15 Z M8,21 H16 M12,17 V21",
                "钉到桌面成为悬浮贴图", () =>
                {
                    pinBitmap(currentBitmap);
                    ShowZoomHud("已钉到桌面 ✓");
                }));
        }
        leftTools.Children.Add(BuildToolbarSeparator());
        leftTools.Children.Add(engineModeBtn);

        var minimizeBtn = BuildWindowControlButton("M6,12 H18", "最小化", () => WindowState = WindowState.Minimized, isClose: false, topRightCorner: 0);
        maximizeBtn = BuildWindowControlButton("M6.5,6.5 H17.5 V17.5 H6.5 Z", "最大化 / 还原", ToggleMaximize, isClose: false, topRightCorner: 0);
        var closeBtn = BuildWindowControlButton("M6.5,6.5 L17.5,17.5 M17.5,6.5 L6.5,17.5", "关闭 (Esc)", Close, isClose: true, topRightCorner: 10);

        var windowControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Stretch };
        windowControls.Children.Add(minimizeBtn);
        windowControls.Children.Add(maximizeBtn);
        windowControls.Children.Add(closeBtn);

        var leftWrap = new Border
        {
            Padding = new Thickness(12, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = leftTools
        };

        var topBarGrid = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        DockPanel.SetDock(windowControls, Dock.Right);
        topBarGrid.Children.Add(windowControls);
        topBarGrid.Children.Add(leftWrap);

        var topBar = new Border
        {
            Height = 46,
            Background = new SolidColorBrush(SurfaceTopBar),
            BorderBrush = new SolidColorBrush(HairlineColor),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(10, 10, 0, 0),
            Child = topBarGrid
        };
        topBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                ToggleMaximize();
            else if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };

        // 2. 左侧原图对照预览画布
        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(imageScale);
        transformGroup.Children.Add(imageTranslate);

        previewImage = new Image
        {
            Source = currentBitmap,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = transformGroup,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(previewImage, BitmapScalingMode.HighQuality);

        zoomHudText = new TextBlock
        {
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Consolas, Segoe UI Variable Text, Microsoft YaHei UI"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        zoomHud = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(204, 24, 27, 34)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 18),
            IsHitTestVisible = false,
            Opacity = 0,
            Child = zoomHudText
        };
        zoomHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        zoomHudTimer.Tick += (_, _) =>
        {
            zoomHudTimer.Stop();
            zoomHud.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)));
        };

        var leftGrid = new Grid { ClipToBounds = true };
        leftGrid.Children.Add(previewImage);
        leftGrid.Children.Add(zoomHud);

        imageStage = new Border
        {
            Background = new SolidColorBrush(SurfaceLeftStage),
            Padding = new Thickness(18),
            Cursor = Cursors.Hand,
            ClipToBounds = true,
            CornerRadius = new CornerRadius(0, 0, 0, 10),
            Child = leftGrid
        };
        var stageMenu = new ContextMenu();
        var ctxCopyImg = new MenuItem { Header = "复制原图" };
        ctxCopyImg.Click += (_, _) => CopySourceImage();
        stageMenu.Items.Add(ctxCopyImg);
        var ctxSaveImg = new MenuItem { Header = "另存为图片…" };
        ctxSaveImg.Click += (_, _) => SaveSourceImage();
        stageMenu.Items.Add(ctxSaveImg);
        stageMenu.Items.Add(new Separator());
        var ctxFit = new MenuItem { Header = "适应窗口大小" };
        ctxFit.Click += (_, _) => ResetImageView();
        stageMenu.Items.Add(ctxFit);
        var ctxRotate = new MenuItem { Header = "顺时针旋转 90°" };
        ctxRotate.Click += (_, _) => RotateClockwise();
        stageMenu.Items.Add(ctxRotate);
        imageStage.ContextMenu = stageMenu;

        imageStage.PreviewMouseWheel += (_, e) =>
        {
            AdjustZoom(e.Delta > 0 ? 1.15 : 1.0 / 1.15);
            e.Handled = true;
        };
        imageStage.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                ToggleFitAndOneToOne();
                e.Handled = true;
                return;
            }
            panning = true;
            panStartMouse = e.GetPosition(imageStage);
            panStartOffset = new Point(imageTranslate.X, imageTranslate.Y);
            imageStage.CaptureMouse();
            imageStage.Cursor = Cursors.SizeAll;
            e.Handled = true;
        };
        imageStage.MouseMove += (_, e) =>
        {
            if (!panning) return;
            var cur = e.GetPosition(imageStage);
            imageTranslate.X = panStartOffset.X + (cur.X - panStartMouse.X);
            imageTranslate.Y = panStartOffset.Y + (cur.Y - panStartMouse.Y);
        };
        imageStage.MouseLeftButtonUp += (_, _) =>
        {
            if (!panning) return;
            panning = false;
            imageStage.ReleaseMouseCapture();
            imageStage.Cursor = Cursors.Hand;
        };

        // 3. 右侧纯净浅色文字区
        statusDotText = new TextBlock
        {
            Text = "正在离线识别…",
            Foreground = new SolidColorBrush(TextMutedColor),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        charCountText = new TextBlock
        {
            Text = "",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            FontFamily = new FontFamily("Consolas, Segoe UI Variable Text"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusBar = new DockPanel { LastChildFill = true, Margin = new Thickness(28, 13, 24, 4) };
        DockPanel.SetDock(charCountText, Dock.Right);
        statusBar.Children.Add(charCountText);
        statusBar.Children.Add(statusDotText);

        // 按需下载高精度模型提示条（未安装模型时温和展示，一键下载并自动重识）
        modelBannerText = new TextBlock
        {
            Text = "当前为轻量系统引擎 · 下载 PP-OCRv5 离线模型（约 22 MB，仅下一次）可大幅提升中英代码精度",
            Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x40, 0xAF)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        modelBannerActionBtn = new Button
        {
            OverridesDefaultStyle = true,
            Content = "一键下载",
            Foreground = Brushes.White,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(10, 0, 0, 0),
            Cursor = Cursors.Hand,
            Background = new SolidColorBrush(AccentBlueColor),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        modelBannerActionBtn.Template = BuildLightIconTemplate(hoverColor: Color.FromRgb(0x1D, 0x4E, 0xD8), radius: new CornerRadius(6));
        modelBannerActionBtn.Click += (_, _) => _ = ToggleModelDownloadAsync();

        var bannerDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(modelBannerActionBtn, Dock.Right);
        bannerDock.Children.Add(modelBannerActionBtn);
        bannerDock.Children.Add(modelBannerText);

        modelBanner = new Border
        {
            Margin = new Thickness(26, 6, 24, 4),
            Padding = new Thickness(12, 8, 10, 8),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            Child = bannerDock
        };

        // 翻译控制子条（开启翻译后显示：译文/双语/原文 切换 + 目标语种 + 翻译通道 + 重译）
        viewBilingualPill = BuildSegmentPill("双语对照", () => SetRightViewMode(RightTextViewMode.Bilingual));
        viewTranslationPill = BuildSegmentPill("仅看译文", () => SetRightViewMode(RightTextViewMode.TranslationOnly));
        viewOriginalPill = BuildSegmentPill("仅看原文", () => SetRightViewMode(RightTextViewMode.OriginalOnly));

        var segHost = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xEB, 0xEE, 0xF3)),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center
        };
        var segPanel = new StackPanel { Orientation = Orientation.Horizontal };
        segPanel.Children.Add(viewBilingualPill);
        segPanel.Children.Add(viewTranslationPill);
        segPanel.Children.Add(viewOriginalPill);
        segHost.Child = segPanel;

        targetLangLabel = new TextBlock
        {
            Text = "自动互译 ▾",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(TextPrimaryColor),
            VerticalAlignment = VerticalAlignment.Center
        };
        targetLangBtn = new Button
        {
            OverridesDefaultStyle = true,
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = "选择目标翻译语言",
            Content = targetLangLabel
        };
        targetLangBtn.Template = BuildLightIconTemplate(Color.FromRgb(0xE6, 0xE9, 0xEF), new CornerRadius(6));
        targetLangBtn.Click += (_, _) => OpenTargetLanguageMenu();

        translateChannelLabel = new TextBlock
        {
            Text = "智能通道 ▾",
            FontSize = 11,
            Foreground = new SolidColorBrush(TextMutedColor),
            VerticalAlignment = VerticalAlignment.Center
        };
        translateChannelBtn = new Button
        {
            OverridesDefaultStyle = true,
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = "切换翻译引擎（DeepSeek 流式 / 免密免费翻译）",
            Content = translateChannelLabel
        };
        translateChannelBtn.Template = BuildLightIconTemplate(Color.FromRgb(0xE6, 0xE9, 0xEF), new CornerRadius(6));
        translateChannelBtn.Click += (_, _) => OpenTranslateChannelMenu();

        var retranslateBtn = BuildToolbarIcon(
            "M3,12 A9,9 0 0 1 18.6,6.3 L21,8.7 M21,3.5 V8.7 H15.8 M21,12 A9,9 0 0 1 5.4,17.7 L3,15.3 M3,20.5 V15.3 H8.2",
            "重新翻译", () => _ = RunTranslationAsync());
        retranslateBtn.Width = 26;
        retranslateBtn.Height = 26;

        var transRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transRight.Children.Add(translateChannelBtn);
        transRight.Children.Add(retranslateBtn);

        var transLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transLeft.Children.Add(segHost);
        transLeft.Children.Add(targetLangBtn);

        var transDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(transRight, Dock.Right);
        transDock.Children.Add(transRight);
        transDock.Children.Add(transLeft);

        translateBar = new Border
        {
            Margin = new Thickness(24, 6, 22, 4),
            Padding = new Thickness(8, 5, 6, 5),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(HairlineColor),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            Child = transDock
        };

        textBox = new TextBox
        {
            Text = "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontSize = 14.5,
            Padding = new Thickness(28, 10, 24, 14),
            Foreground = new SolidColorBrush(TextPrimaryColor),
            CaretBrush = new SolidColorBrush(ActiveGreenColor),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionBrush = new SolidColorBrush(Color.FromArgb(72, 7, 193, 96)),
            SelectionOpacity = 0.35
        };
        TextBlock.SetLineHeight(textBox, 26);
        TextBlock.SetLineStackingStrategy(textBox, LineStackingStrategy.BlockLineHeight);
        textBox.TextChanged += (_, _) => UpdateCharCount();

        translationHeaderLabel = new TextBlock
        {
            Text = "译文",
            Foreground = new SolidColorBrush(AccentBlueColor),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(28, 10, 24, 2)
        };
        translationBox = new TextBox
        {
            Text = "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontSize = 14.5,
            Padding = new Thickness(28, 6, 24, 14),
            Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27)),
            CaretBrush = new SolidColorBrush(AccentBlueColor),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionBrush = new SolidColorBrush(Color.FromArgb(64, 37, 99, 235)),
            SelectionOpacity = 0.35
        };
        TextBlock.SetLineHeight(translationBox, 26);
        TextBlock.SetLineStackingStrategy(translationBox, LineStackingStrategy.BlockLineHeight);
        translationBox.TextChanged += (_, _) => UpdateCharCount();

        translationContainer = new Grid
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFC, 0xFF)),
            Visibility = Visibility.Collapsed
        };
        translationContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        translationContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(translationHeaderLabel, 0);
        Grid.SetRow(translationBox, 1);
        translationContainer.Children.Add(translationHeaderLabel);
        translationContainer.Children.Add(translationBox);

        var hSplitterTemplate = new ControlTemplate(typeof(GridSplitter));
        var hSplitterHost = new FrameworkElementFactory(typeof(Grid));
        hSplitterHost.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        var hSplitterLine = new FrameworkElementFactory(typeof(Border));
        hSplitterLine.SetValue(FrameworkElement.HeightProperty, 1.0);
        hSplitterLine.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        hSplitterLine.SetValue(Border.BackgroundProperty, new SolidColorBrush(HairlineColor));
        hSplitterHost.AppendChild(hSplitterLine);
        hSplitterTemplate.VisualTree = hSplitterHost;

        textHorizontalSplitter = new GridSplitter
        {
            Height = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            Template = hSplitterTemplate,
            Cursor = Cursors.SizeNS,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Visibility = Visibility.Collapsed
        };

        originalRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        textSplitterRow = new RowDefinition { Height = new GridLength(0) };
        translationRow = new RowDefinition { Height = new GridLength(0) };

        textContentGrid = new Grid();
        textContentGrid.RowDefinitions.Add(originalRow);
        textContentGrid.RowDefinitions.Add(textSplitterRow);
        textContentGrid.RowDefinitions.Add(translationRow);
        Grid.SetRow(textBox, 0);
        Grid.SetRow(textHorizontalSplitter, 1);
        Grid.SetRow(translationContainer, 2);
        textContentGrid.Children.Add(textBox);
        textContentGrid.Children.Add(textHorizontalSplitter);
        textContentGrid.Children.Add(translationContainer);

        (copyAllBtn, copyAllIcon, copyAllLabel) = BuildBottomAction(
            "M9,9 H19 A2,2 0 0 1 21,11 V19 A2,2 0 0 1 19,21 H11 A2,2 0 0 1 9,19 V9 Z M5,15 H4 A2,2 0 0 1 2,13 V4 A2,2 0 0 1 4,2 H13 A2,2 0 0 1 15,4 V5",
            "复制全文",
            CopyAllText);

        (copyTranslationBtn, copyTranslationIcon, copyTranslationLabel) = BuildBottomAction(
            "M5,8 L11,14 M4,14 L10,8 L12,5 M2,5 H14 M7,2 H8 M22,22 L17,12 L12,22 M14,18 H20",
            "复制译文",
            CopyTranslationText);
        copyTranslationBtn.Visibility = Visibility.Collapsed;

        (copyBilingualBtn, copyBilingualIcon, copyBilingualLabel) = BuildBottomAction(
            "M4,6 H20 M4,10 H14 M4,15 H20 M4,19 H14",
            "复制双语",
            CopyBilingualText);
        copyBilingualBtn.Visibility = Visibility.Collapsed;

        (mergeLinesBtn, _, mergeLinesLabel) = BuildBottomAction(
            "M3,6 H21 M3,12 H15 A3,3 0 0 1 15,18 H11 M13,16 L11,18 L13,20 M3,18 H7",
            "合并换行",
            ToggleMergeLines);

        var (saveTxtBtn, _, _) = BuildBottomAction(
            "M14,2 H6 A2,2 0 0 0 4,4 V20 A2,2 0 0 0 6,22 H18 A2,2 0 0 0 20,20 V8 Z M14,2 V8 H20 M8,13 H16 M8,17 H13",
            "存为文本",
            SaveTextToFile);

        (openUrlBtn, _, _) = BuildBottomAction(
            "M18,13 V19 A2,2 0 0 1 16,21 H5 A2,2 0 0 1 3,19 V8 A2,2 0 0 1 5,6 H11 M15,3 H21 V9 M10,14 L21,3",
            "打开链接",
            OpenDetectedUrl);
        openUrlBtn.Visibility = Visibility.Collapsed;

        bottomActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 6, 16, 18)
        };
        bottomActions.Children.Add(copyTranslationBtn);
        bottomActions.Children.Add(copyBilingualBtn);
        bottomActions.Children.Add(copyAllBtn);
        bottomActions.Children.Add(mergeLinesBtn);
        bottomActions.Children.Add(saveTxtBtn);
        bottomActions.Children.Add(openUrlBtn);

        var rightLayout = new Grid();
        rightLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(statusBar, 0);
        Grid.SetRow(modelBanner, 1);
        Grid.SetRow(translateBar, 2);
        Grid.SetRow(textContentGrid, 3);
        Grid.SetRow(bottomActions, 4);
        rightLayout.Children.Add(statusBar);
        rightLayout.Children.Add(modelBanner);
        rightLayout.Children.Add(translateBar);
        rightLayout.Children.Add(textContentGrid);
        rightLayout.Children.Add(bottomActions);

        rightPane = new Border
        {
            Background = new SolidColorBrush(SurfaceRightStage),
            CornerRadius = new CornerRadius(0, 0, 10, 0),
            Child = rightLayout
        };

        splitter = new GridSplitter
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(HairlineColor),
            Cursor = Cursors.SizeWE,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };

        leftCol = new ColumnDefinition { Width = new GridLength(46, GridUnitType.Star), MinWidth = 220 };
        splitterCol = new ColumnDefinition { Width = new GridLength(1) };
        rightCol = new ColumnDefinition { Width = new GridLength(54, GridUnitType.Star), MinWidth = 280 };

        splitGrid = new Grid();
        splitGrid.ColumnDefinitions.Add(leftCol);
        splitGrid.ColumnDefinitions.Add(splitterCol);
        splitGrid.ColumnDefinitions.Add(rightCol);
        Grid.SetColumn(imageStage, 0);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(rightPane, 2);
        splitGrid.Children.Add(imageStage);
        splitGrid.Children.Add(splitter);
        splitGrid.Children.Add(rightPane);

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(topBar, 0);
        Grid.SetRow(splitGrid, 1);
        rootGrid.Children.Add(topBar);
        rootGrid.Children.Add(splitGrid);

        shellBorder = new Border
        {
            Margin = new Thickness(14),
            Background = new SolidColorBrush(SurfaceRightStage),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xDF, 0xE6)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = false,
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Opacity = 0.22 },
            Child = rootGrid
        };

        Content = shellBorder;
        SyncToolbarHighlights();
        SyncEngineModeUi();
        SyncTranslationChannelLabel();

        Closed += (_, _) =>
        {
            downloadCts?.Cancel();
            downloadCts?.Dispose();
            downloadCts = null;
            translateCts?.Cancel();
            translateCts?.Dispose();
            translateCts = null;
        };

        StateChanged += (_, _) =>
        {
            var isMax = WindowState == WindowState.Maximized;
            shellBorder.Margin = isMax ? new Thickness(0) : new Thickness(14);
            shellBorder.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(10);
            topBar.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(10, 10, 0, 0);
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key is Key.OemPlus or Key.Add && Keyboard.Modifiers == ModifierKeys.Control)
            {
                AdjustZoom(1.2);
                e.Handled = true;
            }
            else if (e.Key is Key.OemMinus or Key.Subtract && Keyboard.Modifiers == ModifierKeys.Control)
            {
                AdjustZoom(1.0 / 1.2);
                e.Handled = true;
            }
            else if (e.Key == Key.D0 && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ResetImageView();
                e.Handled = true;
            }
        };

        targetLangLabel.Text = $"{OcrTranslator.GetTargetDisplayName(targetLanguage)} ▾";

        if (initialRecognizedText is not null)
        {
            var computedLines = initialLineCount > 0
                ? initialLineCount
                : initialRecognizedText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Length;
            ApplyRecognitionResult(
                new OcrRecognitionResult(true, initialRecognizedText, computedLines, null, "离线引擎"),
                autoCopy: !autoTranslateOnOpen && string.IsNullOrWhiteSpace(initialTranslatedText),
                preserveTranslation: !string.IsNullOrWhiteSpace(initialTranslatedText));

            if (!string.IsNullOrWhiteSpace(initialTranslatedText))
            {
                rawTranslatedText = initialTranslatedText;
                translationBox.Text = initialTranslatedText;
                var effTarget = OcrTranslator.ResolveEffectiveTarget(initialRecognizedText, targetLanguage);
                var effName = OcrTranslator.GetTargetDisplayName(effTarget);
                var providerText = string.IsNullOrWhiteSpace(initialTranslateProvider) ? "极速神经翻译" : initialTranslateProvider;
                var sec = initialTranslateElapsedMs > 0 ? $" ({initialTranslateElapsedMs / 1000.0:F2}s)" : "";
                translationHeaderLabel.Text = $"译文（{effName}）· {providerText}{sec}";
                translationHeaderLabel.Foreground = new SolidColorBrush(ActiveGreenColor);
                Loaded += (_, _) => ActivateTranslationView(triggerTranslate: false);
            }
            else if (autoTranslateOnOpen)
            {
                Loaded += (_, _) => ActivateTranslationView(triggerTranslate: true);
            }
        }
        else
        {
            Loaded += (_, _) => _ = RunOcrInternalAsync(triggerTranslateAfter: autoTranslateOnOpen);
        }
    }

    private void SyncEngineModeUi()
    {
        var installed = OcrModelManager.AreModelsInstalled();
        engineModeLabel.Text = currentMode switch
        {
            OcrEngineMode.System => "轻量模式 ▾",
            OcrEngineMode.Neural => installed ? "PP-OCRv5 ▾" : "高精度(待下载) ▾",
            _ => installed ? "智能 · PP-OCRv5 ▾" : "智能 · 轻量 ▾"
        };

        if (downloadCts is null)
        {
            var showDownloadPrompt = !installed && currentMode != OcrEngineMode.System;
            modelBanner.Visibility = showDownloadPrompt ? Visibility.Visible : Visibility.Collapsed;
            if (showDownloadPrompt)
            {
                modelBannerText.Text = "当前使用系统轻量引擎 · 下载 PP-OCRv5 离线模型（约 22 MB，永久复用不随更新重下）可显著提升中英代码精度";
                modelBannerActionBtn.Content = "一键下载";
            }
        }
    }

    private void OpenEngineModeMenu()
    {
        var profile = OcrModelManager.DetectHardwareProfile();
        var installed = OcrModelManager.AreModelsInstalled();
        var menu = new ContextMenu();

        MenuItem MakeModeItem(string header, OcrEngineMode mode)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = currentMode == mode };
            item.Click += (_, _) =>
            {
                currentMode = mode;
                setOcrMode?.Invoke(mode);
                SyncEngineModeUi();
                _ = RunOcrInternalAsync();
            };
            return item;
        }

        menu.Items.Add(MakeModeItem($"智能自适应（{profile.SummaryText}）", OcrEngineMode.Auto));
        menu.Items.Add(MakeModeItem("高精度神经网络（PP-OCRv5）", OcrEngineMode.Neural));
        menu.Items.Add(MakeModeItem("极速省内存（老电脑推荐 · 0 MB 额外内存）", OcrEngineMode.System));
        menu.Items.Add(new Separator());

        if (!installed)
        {
            var dlItem = new MenuItem { Header = "下载 PP-OCRv5 高精度模型（约 22 MB）…" };
            dlItem.Click += (_, _) => _ = ToggleModelDownloadAsync();
            menu.Items.Add(dlItem);
        }
        else
        {
            if (ScreenshotOcr.IsNeuralEngineLoaded)
            {
                var freeItem = new MenuItem { Header = "立即释放模型内存（空闲 3 分钟也会自动释放）" };
                freeItem.Click += (_, _) =>
                {
                    ScreenshotOcr.UnloadCachedEngine();
                    ShowZoomHud("已释放 OCR 模型内存 ✓");
                };
                menu.Items.Add(freeItem);
            }
            var mb = OcrModelManager.GetInstalledModelsSizeBytes() / (1024.0 * 1024.0);
            var delItem = new MenuItem { Header = $"删除本地高精度模型（释放 {mb:F1} MB 磁盘）" };
            delItem.Click += (_, _) =>
            {
                OcrModelManager.DeleteInstalledModels();
                SyncEngineModeUi();
                ShowZoomHud("已删除本地 OCR 模型");
                notify?.Invoke("已删除本地 PP-OCRv5 模型，已自动切换为系统轻量 OCR。");
            };
            menu.Items.Add(delItem);
        }

        menu.PlacementTarget = engineModeBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async Task ToggleModelDownloadAsync()
    {
        if (downloadCts is not null)
        {
            downloadCts.Cancel();
            return;
        }

        downloadCts = new CancellationTokenSource();
        modelBanner.Visibility = Visibility.Visible;
        modelBannerActionBtn.Content = "取消下载";
        modelBannerText.Text = "正在连接国内高速节点准备下载 PP-OCRv5 模型…";

        var progress = new Progress<OcrDownloadProgress>(p =>
        {
            var curMb = p.DownloadedBytes / (1024.0 * 1024.0);
            var totMb = Math.Max(curMb, p.TotalBytes / (1024.0 * 1024.0));
            modelBannerText.Text = $"正在下载 PP-OCRv5 模型 ({p.FileIndex}/{p.FileCount})：{p.Percentage:F0}%（{curMb:F1} / {totMb:F1} MB）";
        });

        try
        {
            var (success, err) = await OcrModelManager.DownloadModelsAsync(progress, downloadCts.Token);
            if (success)
            {
                modelBanner.Visibility = Visibility.Collapsed;
                ShowZoomHud("高精度模型就绪 ✓");
                notify?.Invoke("PP-OCRv5 离线高精度模型下载完成，正在重新识别…");
                SyncEngineModeUi();
                await RunOcrInternalAsync();
            }
            else
            {
                modelBannerText.Text = err ?? "下载未完成，可稍后重试";
                modelBannerActionBtn.Content = "重试下载";
            }
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
            SyncEngineModeUi();
        }
    }

    private async Task RunOcrInternalAsync(bool triggerTranslateAfter = false)
    {
        if (ocrBusy)
            return;
        ocrBusy = true;
        statusDotText.Text = currentMode == OcrEngineMode.System ? "正在极速识别…" : "正在离线识别…";
        statusDotText.Foreground = new SolidColorBrush(TextMutedColor);
        try
        {
            var result = await ScreenshotOcr.RecognizeAsync(currentBitmap, currentMode);
            ApplyRecognitionResult(result, autoCopy: !triggerTranslateAfter && rightViewMode == RightTextViewMode.OriginalOnly);
            SyncEngineModeUi();
            if ((triggerTranslateAfter || rightViewMode != RightTextViewMode.OriginalOnly) &&
                result.Success && !string.IsNullOrWhiteSpace(result.Text))
            {
                ActivateTranslationView(triggerTranslate: true);
            }
        }
        finally
        {
            ocrBusy = false;
        }
    }

    private void ToggleTranslation()
    {
        if (!ocrPanelVisible)
            ToggleOcrPanel();

        if (rightViewMode == RightTextViewMode.OriginalOnly)
        {
            ActivateTranslationView(triggerTranslate: string.IsNullOrWhiteSpace(translationBox.Text));
        }
        else
        {
            SetRightViewMode(RightTextViewMode.OriginalOnly, keepTranslateBar: false);
        }
    }

    private void ActivateTranslationView(bool triggerTranslate)
    {
        if (!ocrPanelVisible)
            ToggleOcrPanel();
        translateBar.Visibility = Visibility.Visible;
        if (rightViewMode == RightTextViewMode.OriginalOnly)
            SetRightViewMode(RightTextViewMode.Bilingual, keepTranslateBar: true);
        if (triggerTranslate)
            _ = RunTranslationAsync();
    }

    private void SetRightViewMode(RightTextViewMode mode, bool keepTranslateBar = true)
    {
        rightViewMode = mode;
        var hasTrans = mode != RightTextViewMode.OriginalOnly;
        translateBar.Visibility = hasTrans || (keepTranslateBar && !string.IsNullOrWhiteSpace(translationBox.Text))
            ? Visibility.Visible
            : Visibility.Collapsed;

        switch (mode)
        {
            case RightTextViewMode.OriginalOnly:
                originalRow.Height = new GridLength(1, GridUnitType.Star);
                textSplitterRow.Height = new GridLength(0);
                translationRow.Height = new GridLength(0);
                textBox.Visibility = Visibility.Visible;
                textHorizontalSplitter.Visibility = Visibility.Collapsed;
                translationContainer.Visibility = Visibility.Collapsed;
                break;
            case RightTextViewMode.Bilingual:
                originalRow.Height = new GridLength(46, GridUnitType.Star);
                textSplitterRow.Height = new GridLength(6);
                translationRow.Height = new GridLength(54, GridUnitType.Star);
                textBox.Visibility = Visibility.Visible;
                textHorizontalSplitter.Visibility = Visibility.Visible;
                translationContainer.Visibility = Visibility.Visible;
                break;
            case RightTextViewMode.TranslationOnly:
                originalRow.Height = new GridLength(0);
                textSplitterRow.Height = new GridLength(0);
                translationRow.Height = new GridLength(1, GridUnitType.Star);
                textBox.Visibility = Visibility.Collapsed;
                textHorizontalSplitter.Visibility = Visibility.Collapsed;
                translationContainer.Visibility = Visibility.Visible;
                break;
        }

        copyTranslationBtn.Visibility = hasTrans ? Visibility.Visible : Visibility.Collapsed;
        copyBilingualBtn.Visibility = mode == RightTextViewMode.Bilingual ? Visibility.Visible : Visibility.Collapsed;
        copyAllLabel.Text = hasTrans ? "复制原文" : "复制全文";

        StyleSegmentPill(viewBilingualPill, mode == RightTextViewMode.Bilingual);
        StyleSegmentPill(viewTranslationPill, mode == RightTextViewMode.TranslationOnly);
        StyleSegmentPill(viewOriginalPill, mode == RightTextViewMode.OriginalOnly);
        UpdateCharCount();
        SyncToolbarHighlights();
    }

    private void OpenTargetLanguageMenu()
    {
        var menu = new ContextMenu();
        (string Label, TranslateTargetLanguage Lang)[] options =
        [
            ("自动中英互译", TranslateTargetLanguage.Auto),
            ("翻译为 简体中文", TranslateTargetLanguage.SimplifiedChinese),
            ("翻译为 English", TranslateTargetLanguage.English),
            ("翻译为 日本語", TranslateTargetLanguage.Japanese),
            ("翻译为 한국어", TranslateTargetLanguage.Korean)
        ];
        foreach (var (label, lang) in options)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = targetLanguage == lang };
            item.Click += (_, _) =>
            {
                targetLanguage = lang;
                targetLangLabel.Text = $"{OcrTranslator.GetTargetDisplayName(lang)} ▾";
                _ = RunTranslationAsync();
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = targetLangBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OpenTranslateChannelMenu()
    {
        var cfg = getDeepSeekConfig?.Invoke();
        var hasDs = cfg is { IsConfigured: true };
        var menu = new ContextMenu();

        MenuItem MakeItem(string header, TranslateChannelMode mode)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = translateChannel == mode };
            item.Click += (_, _) =>
            {
                translateChannel = mode;
                SyncTranslationChannelLabel();
                _ = RunTranslationAsync();
            };
            return item;
        }

        menu.Items.Add(MakeItem(hasDs ? $"智能极速（{cfg!.EffectiveModel} · 已关思考 ~1-2s）" : "智能极速（免密免费通道）", TranslateChannelMode.Auto));
        var dsItem = MakeItem(hasDs ? $"仅 AI 翻译（{cfg!.EffectiveModel} · 已关思考）" : "仅 AI 翻译（尚未配置 API Key）", TranslateChannelMode.DeepSeekOnly);
        dsItem.IsEnabled = hasDs;
        menu.Items.Add(dsItem);
        menu.Items.Add(MakeItem("仅免密免费通道（不消耗 Token）", TranslateChannelMode.FreeOnly));

        menu.PlacementTarget = translateChannelBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SyncTranslationChannelLabel()
    {
        var cfg = getDeepSeekConfig?.Invoke();
        var hasDs = cfg is { IsConfigured: true };
        translateChannelLabel.Text = translateChannel switch
        {
            TranslateChannelMode.DeepSeekOnly => hasDs ? $"AI · {cfg!.EffectiveModel} ▾" : "AI 未配置 ▾",
            TranslateChannelMode.FreeOnly => "免密免费 ▾",
            _ => "极速翻译 ▾"
        };
    }

    private async Task RunTranslationAsync()
    {
        var source = textBox.Text.Trim();
        if (source.Length == 0)
        {
            translationHeaderLabel.Text = "译文 · 暂无可翻译内容";
            return;
        }

        if (rightViewMode == RightTextViewMode.OriginalOnly)
            SetRightViewMode(RightTextViewMode.Bilingual, keepTranslateBar: true);

        translateCts?.Cancel();
        translateCts?.Dispose();
        translateCts = new CancellationTokenSource();
        var ct = translateCts.Token;

        var effTarget = OcrTranslator.ResolveEffectiveTarget(source, targetLanguage);
        var effName = OcrTranslator.GetTargetDisplayName(effTarget);
        translationHeaderLabel.Text = $"正在翻译为 {effName}…";
        translationHeaderLabel.Foreground = new SolidColorBrush(AccentBlueColor);
        rawTranslatedText = "";
        translationBox.Text = "";

        var cfg = getDeepSeekConfig?.Invoke();
        var res = await OcrTranslator.TranslateAsync(
            source,
            targetLanguage,
            translateChannel,
            cfg,
            onStreamUpdate: partial =>
            {
                if (!ct.IsCancellationRequested)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!ct.IsCancellationRequested)
                            translationBox.Text = partial;
                    });
                }
            },
            ct);

        if (ct.IsCancellationRequested)
            return;

        if (!res.Success)
        {
            translationHeaderLabel.Text = $"翻译失败：{res.ErrorMessage}";
            translationHeaderLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            return;
        }

        rawTranslatedText = res.TranslatedText;
        translationBox.Text = linesMerged ? MergeLinesSmart(rawTranslatedText) : rawTranslatedText;
        var sec = res.ElapsedMs > 0 ? $" ({res.ElapsedMs / 1000.0:F2}s)" : "";
        translationHeaderLabel.Text = $"译文（{effName}）· {res.ProviderLabel}{sec}";
        translationHeaderLabel.Foreground = new SolidColorBrush(ActiveGreenColor);
        UpdateCharCount();
    }

    private void CopyTranslationText()
    {
        if (string.IsNullOrWhiteSpace(translationBox.Text))
            return;
        try
        {
            Clipboard.SetText(translationBox.Text);
            FlashBottomActionFeedback(copyTranslationIcon, copyTranslationLabel, "复制译文");
            statusDotText.Text = "已复制译文到剪贴板";
            statusDotText.Foreground = new SolidColorBrush(ActiveGreenColor);
            notify?.Invoke("已复制翻译结果到剪贴板。");
        }
        catch (ExternalException) { }
    }

    private void CopyBilingualText()
    {
        if (string.IsNullOrWhiteSpace(textBox.Text) && string.IsNullOrWhiteSpace(translationBox.Text))
            return;
        var combined = $"【原文】{Environment.NewLine}{textBox.Text.Trim()}{Environment.NewLine}{Environment.NewLine}【译文】{Environment.NewLine}{translationBox.Text.Trim()}";
        try
        {
            Clipboard.SetText(combined);
            FlashBottomActionFeedback(copyBilingualIcon, copyBilingualLabel, "复制双语");
            statusDotText.Text = "已复制原文与译文到剪贴板";
            statusDotText.Foreground = new SolidColorBrush(ActiveGreenColor);
            notify?.Invoke("已复制双语对照文本到剪贴板。");
        }
        catch (ExternalException) { }
    }

    private void FlashBottomActionFeedback(System.Windows.Shapes.Path icon, TextBlock label, string originalLabel)
    {
        label.Text = "已复制";
        label.Foreground = new SolidColorBrush(ActiveGreenColor);
        icon.Stroke = new SolidColorBrush(ActiveGreenColor);
        var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        resetTimer.Tick += (_, _) =>
        {
            resetTimer.Stop();
            label.Text = originalLabel;
            label.Foreground = new SolidColorBrush(TextPrimaryColor);
            icon.Stroke = new SolidColorBrush(IconStrokeColor);
        };
        resetTimer.Start();
    }

    private void ApplyRecognitionResult(OcrRecognitionResult result, bool autoCopy, bool preserveTranslation = false)
    {
        linesMerged = false;
        mergeLinesLabel.Text = "合并换行";
        if (!preserveTranslation)
        {
            rawTranslatedText = "";
            translationBox.Text = "";
        }

        if (!result.Success)
        {
            rawRecognizedText = "";
            textBox.Text = "";
            statusDotText.Text = result.ErrorMessage ?? "离线识别不可用";
            statusDotText.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            openUrlBtn.Visibility = Visibility.Collapsed;
            UpdateCharCount();
            return;
        }

        rawRecognizedText = result.Text;
        textBox.Text = result.Text;

        var urlMatch = UrlRegex.Match(result.Text);
        detectedUrl = urlMatch.Success ? urlMatch.Value.TrimEnd('.', ',', ')', ']', '>', ';') : null;
        openUrlBtn.Visibility = string.IsNullOrWhiteSpace(detectedUrl) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(detectedUrl))
            openUrlBtn.ToolTip = detectedUrl;

        var engineSuffix = string.IsNullOrWhiteSpace(result.EngineLabel)
            ? ""
            : result.ElapsedMs > 0
                ? $" · {result.EngineLabel} ({result.ElapsedMs / 1000.0:F2}s)"
                : $" · {result.EngineLabel}";

        if (string.IsNullOrWhiteSpace(result.Text))
        {
            statusDotText.Text = $"未识别到清晰文字{engineSuffix}";
            statusDotText.Foreground = new SolidColorBrush(TextMutedColor);
        }
        else
        {
            var copied = false;
            if (autoCopy)
            {
                try
                {
                    Clipboard.SetText(result.Text);
                    copied = true;
                }
                catch (ExternalException) { }
            }
            statusDotText.Text = copied
                ? $"已识别 {result.LineCount} 行{engineSuffix} · 已自动复制"
                : $"已识别 {result.LineCount} 行{engineSuffix}";
            statusDotText.Foreground = new SolidColorBrush(ActiveGreenColor);
            if (copied)
                notify?.Invoke($"已离线识别 {result.LineCount} 行文字并自动复制到剪贴板。");
        }
        UpdateCharCount();
    }

    private void UpdateCharCount()
    {
        var origCount = textBox.Text.Replace("\r", "").Replace("\n", "").Length;
        var transCount = translationBox.Text.Replace("\r", "").Replace("\n", "").Length;
        charCountText.Text = rightViewMode switch
        {
            RightTextViewMode.TranslationOnly => transCount > 0 ? $"译文 共 {transCount} 字" : "",
            RightTextViewMode.Bilingual when transCount > 0 => $"原文 {origCount} · 译文 {transCount} 字",
            _ => origCount > 0 ? $"共 {origCount} 字" : ""
        };
    }

    private void CopyAllText()
    {
        if (string.IsNullOrEmpty(textBox.Text))
            return;
        try
        {
            Clipboard.SetText(textBox.Text);
            copyAllLabel.Text = "已复制";
            copyAllLabel.Foreground = new SolidColorBrush(ActiveGreenColor);
            copyAllIcon.Stroke = new SolidColorBrush(ActiveGreenColor);
            statusDotText.Text = "已复制全部文字到剪贴板";
            statusDotText.Foreground = new SolidColorBrush(ActiveGreenColor);
            notify?.Invoke("已复制识别文字到剪贴板。");

            var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            resetTimer.Tick += (_, _) =>
            {
                resetTimer.Stop();
                copyAllLabel.Text = rightViewMode != RightTextViewMode.OriginalOnly ? "复制原文" : "复制全文";
                copyAllLabel.Foreground = new SolidColorBrush(TextPrimaryColor);
                copyAllIcon.Stroke = new SolidColorBrush(IconStrokeColor);
            };
            resetTimer.Start();
        }
        catch (ExternalException) { }
    }

    private void ToggleMergeLines()
    {
        var hasOrig = !string.IsNullOrWhiteSpace(rawRecognizedText);
        var hasTrans = !string.IsNullOrWhiteSpace(rawTranslatedText) || !string.IsNullOrWhiteSpace(translationBox.Text);
        if (!hasOrig && !hasTrans)
            return;

        if (string.IsNullOrWhiteSpace(rawTranslatedText) && !string.IsNullOrWhiteSpace(translationBox.Text))
            rawTranslatedText = translationBox.Text;

        linesMerged = !linesMerged;
        if (linesMerged)
        {
            if (hasOrig)
                textBox.Text = MergeLinesSmart(rawRecognizedText);
            if (!string.IsNullOrWhiteSpace(rawTranslatedText))
                translationBox.Text = MergeLinesSmart(rawTranslatedText);
            mergeLinesLabel.Text = "还原换行";
        }
        else
        {
            if (hasOrig)
                textBox.Text = rawRecognizedText;
            if (!string.IsNullOrWhiteSpace(rawTranslatedText))
                translationBox.Text = rawTranslatedText;
            mergeLinesLabel.Text = "合并换行";
        }
    }

    private static string MergeLinesSmart(string source)
    {
        var rawLines = source.Split(["\r\n", "\n"], StringSplitOptions.None);
        var sb = new StringBuilder();
        var pendingParagraphBreak = false;

        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (sb.Length > 0)
                    pendingParagraphBreak = true;
                continue;
            }

            if (sb.Length > 0)
            {
                var prevEnd = sb[^1];
                var startsList = line.Length >= 2 &&
                    ((char.IsDigit(line[0]) && line[1] is '.' or '、' or ')' or '）') ||
                     line[0] is '•' or '·' or '-' or '*' or '○' or '◦' ||
                     (line[0] is '(' or '（' && char.IsDigit(line[1])));

                if (pendingParagraphBreak)
                {
                    sb.AppendLine();
                    sb.AppendLine();
                    pendingParagraphBreak = false;
                }
                else if (prevEnd is '。' or '！' or '？' or '：' or ';' or '；' || startsList)
                {
                    sb.AppendLine();
                }
                else if (prevEnd == '-' && char.IsLetter(line[0]))
                {
                    sb.Length--;
                }
                else if ((IsAsciiAlphaNum(prevEnd) || prevEnd is ',' or '.' or ':' or ')' or ']' or '"' or '\'') &&
                         (IsAsciiAlphaNum(line[0]) || line[0] is '(' or '[' or '"' or '\''))
                {
                    sb.Append(' ');
                }
            }
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static bool IsAsciiAlphaNum(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private void SaveTextToFile()
    {
        if (string.IsNullOrWhiteSpace(textBox.Text))
            return;
        var prevTop = Topmost;
        Topmost = false;
        var dlg = new SaveFileDialog
        {
            Title = "导出识别文字",
            Filter = "纯文本文件 (*.txt)|*.txt|Markdown 文件 (*.md)|*.md",
            FileName = $"DesktopQuery_OCR_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                var exportText = rightViewMode == RightTextViewMode.Bilingual && !string.IsNullOrWhiteSpace(translationBox.Text)
                    ? $"【原文】{Environment.NewLine}{textBox.Text.Trim()}{Environment.NewLine}{Environment.NewLine}【译文】{Environment.NewLine}{translationBox.Text.Trim()}"
                    : rightViewMode == RightTextViewMode.TranslationOnly && !string.IsNullOrWhiteSpace(translationBox.Text)
                        ? translationBox.Text
                        : textBox.Text;
                File.WriteAllText(dlg.FileName, exportText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                statusDotText.Text = $"已导出到「{System.IO.Path.GetFileName(dlg.FileName)}」";
                statusDotText.Foreground = new SolidColorBrush(ActiveGreenColor);
                notify?.Invoke($"已导出 OCR 文本到「{System.IO.Path.GetFileName(dlg.FileName)}」。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                statusDotText.Text = "导出失败，请检查目录权限";
                statusDotText.Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            }
        }
        Topmost = prevTop;
    }

    private void OpenDetectedUrl()
    {
        if (string.IsNullOrWhiteSpace(detectedUrl))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(detectedUrl) { UseShellExecute = true })?.Dispose();
        }
        catch { }
    }

    private void CopySourceImage()
    {
        try
        {
            Clipboard.SetImage(currentBitmap);
            ShowZoomHud("已复制原图 ✓");
            notify?.Invoke("已复制截图原图到剪贴板。");
        }
        catch (ExternalException)
        {
            ShowZoomHud("剪贴板被占用");
        }
    }

    private void SaveSourceImage()
    {
        var prevTop = Topmost;
        Topmost = false;
        var dlg = new SaveFileDialog
        {
            Title = "另存为图片",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
            FileName = $"DesktopQuery_截图_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                PinnedScreenshotWindow.SaveBitmapToFile(currentBitmap, dlg.FileName);
                ShowZoomHud("图片已保存 ✓");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ShowZoomHud("保存失败");
            }
        }
        Topmost = prevTop;
    }

    private void ToggleTopmost()
    {
        Topmost = !Topmost;
        topPinBtn.ToolTip = Topmost ? "窗口置顶（已开启）" : "点击固定窗口置顶";
        SyncToolbarHighlights();
        ShowZoomHud(Topmost ? "已置顶" : "已取消置顶");
    }

    private void ToggleOcrPanel()
    {
        ocrPanelVisible = !ocrPanelVisible;
        if (ocrPanelVisible)
        {
            splitterCol.Width = new GridLength(1);
            rightCol.Width = new GridLength(54, GridUnitType.Star);
            rightCol.MinWidth = 280;
            splitter.Visibility = Visibility.Visible;
            rightPane.Visibility = Visibility.Visible;
        }
        else
        {
            splitterCol.Width = new GridLength(0);
            rightCol.MinWidth = 0;
            rightCol.Width = new GridLength(0);
            splitter.Visibility = Visibility.Collapsed;
            rightPane.Visibility = Visibility.Collapsed;
        }
        SyncToolbarHighlights();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void AdjustZoom(double factor)
    {
        fitToStage = false;
        zoomFactor = Math.Clamp(zoomFactor * factor, 0.25, 4.5);
        imageScale.ScaleX = zoomFactor;
        imageScale.ScaleY = zoomFactor;
        ShowZoomHud($"{(int)Math.Round(zoomFactor * 100)}%");
    }

    private void ToggleFitAndOneToOne()
    {
        if (fitToStage)
        {
            fitToStage = false;
            previewImage.Stretch = Stretch.None;
            zoomFactor = 1.0;
            imageScale.ScaleX = 1.0;
            imageScale.ScaleY = 1.0;
            imageTranslate.X = 0;
            imageTranslate.Y = 0;
            ShowZoomHud("1:1 原始尺寸");
        }
        else
        {
            ResetImageView();
            ShowZoomHud("适应窗口");
        }
    }

    private void ResetImageView()
    {
        fitToStage = true;
        previewImage.Stretch = Stretch.Uniform;
        zoomFactor = 1.0;
        imageScale.ScaleX = 1.0;
        imageScale.ScaleY = 1.0;
        imageTranslate.X = 0;
        imageTranslate.Y = 0;
    }

    private void RotateClockwise()
    {
        var rotated = new TransformedBitmap(currentBitmap, new RotateTransform(90));
        rotated.Freeze();
        currentBitmap = rotated;
        previewImage.Source = currentBitmap;
        ResetImageView();
        ShowZoomHud("已旋转 90°");
    }

    private void ShowZoomHud(string text)
    {
        zoomHudText.Text = text;
        zoomHud.BeginAnimation(OpacityProperty, null);
        zoomHud.Opacity = 1;
        zoomHudTimer.Stop();
        zoomHudTimer.Start();
    }

    private void SyncToolbarHighlights()
    {
        SetToolbarButtonActive(topPinBtn, Topmost, AccentBlueColor, Color.FromRgb(0xE8, 0xF0, 0xFE));
        SetToolbarButtonActive(topTranslateBtn, rightViewMode != RightTextViewMode.OriginalOnly, AccentBlueColor, Color.FromRgb(0xE8, 0xF0, 0xFE));
        SetToolbarButtonActive(topOcrToggleBtn, ocrPanelVisible, ActiveGreenColor, Color.FromRgb(0xE7, 0xF8, 0xEE));
    }

    private static Button BuildSegmentPill(string text, Action onClick)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Content = text,
            FontSize = 11.5,
            Padding = new Thickness(9, 3, 9, 3),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(TextMutedColor),
            BorderThickness = new Thickness(0)
        };
        btn.Template = BuildLightIconTemplate(Color.FromRgb(0xE2, 0xE6, 0xEE), new CornerRadius(5));
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static void StyleSegmentPill(Button btn, bool active)
    {
        btn.Background = active ? Brushes.White : Brushes.Transparent;
        btn.Foreground = new SolidColorBrush(active ? TextPrimaryColor : TextMutedColor);
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static void SetToolbarButtonActive(Button btn, bool active, Color activeStroke, Color activeBg)
    {
        btn.Background = active ? new SolidColorBrush(activeBg) : Brushes.Transparent;
        if (btn.Content is Viewbox { Child: Canvas canvas } && canvas.Children.Count > 0 && canvas.Children[0] is System.Windows.Shapes.Path p)
            p.Stroke = new SolidColorBrush(active ? activeStroke : IconStrokeColor);
    }

    private static Border BuildToolbarSeparator() => new()
    {
        Width = 1,
        Height = 16,
        Margin = new Thickness(7, 0, 7, 0),
        Background = new SolidColorBrush(Color.FromRgb(0xDC, 0xDF, 0xE6)),
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Button BuildToolbarIcon(string pathData, string tooltip, Action onClick)
    {
        var canvas = new Canvas { Width = 24, Height = 24, ClipToBounds = false };
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(IconStrokeColor),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        });
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Width = 34,
            Height = 32,
            Padding = new Thickness(0),
            Margin = new Thickness(1, 0, 1, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = new Viewbox
            {
                Width = 17,
                Height = 17,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = canvas
            }
        };
        ToolTipService.SetInitialShowDelay(btn, 220);
        btn.Template = BuildLightIconTemplate(hoverColor: Color.FromRgb(0xE6, 0xE9, 0xEF), radius: new CornerRadius(6));
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildWindowControlButton(string pathData, string tooltip, Action onClick, bool isClose, double topRightCorner)
    {
        var canvas = new Canvas { Width = 24, Height = 24, ClipToBounds = false };
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(IconStrokeColor),
            StrokeThickness = 1.45,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        });
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Width = 46,
            Height = 45,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = new Viewbox
            {
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = canvas
            }
        };
        btn.Template = BuildLightIconTemplate(
            hoverColor: isClose ? Color.FromRgb(0xE8, 0x11, 0x23) : Color.FromRgb(0xE5, 0xE7, 0xEB),
            radius: new CornerRadius(0, topRightCorner, 0, 0));
        if (isClose)
        {
            btn.MouseEnter += (_, _) =>
            {
                if (canvas.Children[0] is System.Windows.Shapes.Path p) p.Stroke = Brushes.White;
            };
            btn.MouseLeave += (_, _) =>
            {
                if (canvas.Children[0] is System.Windows.Shapes.Path p) p.Stroke = new SolidColorBrush(IconStrokeColor);
            };
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static (Button Button, System.Windows.Shapes.Path Icon, TextBlock Label) BuildBottomAction(
        string pathData, string title, Action onClick)
    {
        var iconPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = new SolidColorBrush(IconStrokeColor),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var canvas = new Canvas { Width = 24, Height = 24, ClipToBounds = false };
        canvas.Children.Add(iconPath);

        var label = new TextBlock
        {
            Text = title,
            Foreground = new SolidColorBrush(TextPrimaryColor),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new Viewbox { Width = 20, Height = 20, Stretch = Stretch.Uniform, Child = canvas, HorizontalAlignment = HorizontalAlignment.Center });
        stack.Children.Add(label);

        var btn = new Button
        {
            OverridesDefaultStyle = true,
            MinWidth = 72,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(8, 0, 8, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = stack
        };
        btn.Template = BuildLightIconTemplate(hoverColor: Color.FromRgb(0xF3, 0xF4, 0xF6), radius: new CornerRadius(8));
        btn.Click += (_, _) => onClick();
        return (btn, iconPath, label);
    }

    private static ControlTemplate BuildLightIconTemplate(Color hoverColor, CornerRadius radius)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, radius);
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverColor), "Bg"));
        tpl.Triggers.Add(hover);
        return tpl;
    }
}
