using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class FloatingSearchBall : Window
{
    private const double DragThreshold = 4;
    private const int BallTransitionMilliseconds = 120;
    private const int DoubleClickDelayMilliseconds = 240;
    private const int ReturnMilliseconds = 300;
    private readonly KeySpline returnEase = new(.25, .9, .3, 1);
    private readonly QuickSearchPanel panel;
    private readonly Action<string> showMain;
    private readonly Action hide;
    private readonly Action toggleRecording;
    private readonly Action<ExplorerFolder, ExplorerDropHighlight?> searchFolder;
    private readonly Action startScreenshot;
    private readonly Action openScreenshotHistory;
    private readonly Action toggleAllPins;
    private readonly DispatcherTimer singleClickTimer;
    private Point dragStart;
    private bool dragging;
    private int dropVersion;
    private ExplorerDropHighlight? dropHighlight;
    private IntPtr highlightedExplorer;
    private Point returnFrom;
    private Point returnTo;
    private long returnStarted;
    private bool allowClose;

    internal FloatingSearchBall(QuickSearchPanel panel, Action<string> showMain, Action hide, Action toggleRecording,
        Action<ExplorerFolder, ExplorerDropHighlight?> searchFolder, Action startScreenshot,
        Action openScreenshotHistory, Action toggleAllPins)
    {
        this.panel = panel;
        this.showMain = showMain;
        this.hide = hide;
        this.toggleRecording = toggleRecording;
        this.searchFolder = searchFolder;
        this.startScreenshot = startScreenshot;
        this.openScreenshotHistory = openScreenshotHistory;
        this.toggleAllPins = toggleAllPins;
        InitializeComponent();
        singleClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DoubleClickDelayMilliseconds) };
        singleClickTimer.Tick += (_, _) =>
        {
            singleClickTimer.Stop();
            TogglePanel();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                singleClickTimer.Stop();
                CancelDropFeedback();
            }
        };
        Closing += (_, e) =>
        {
            if (!allowClose)
            {
                e.Cancel = true;
                hide();
            }
        };
        Closed += (_, _) =>
        {
            singleClickTimer.Stop();
            CancelDropFeedback();
        };
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 6;
        Top = area.Top + (area.Height - Height) / 2;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(HandleBallMessage);
    }

    private IntPtr HandleBallMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int moving = 0x0216;
        if (message == moving && dragging)
            UpdateDropHighlight(hwnd);
        const int mouseActivate = 0x21, noActivate = 3;
        if (message != mouseActivate)
            return IntPtr.Zero;
        handled = true;
        return new IntPtr(noActivate);
    }

    private void TogglePanelClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        singleClickTimer.Start();
    }

    private void TogglePanel()
    {
        if (panel.IsVisible)
            panel.Dismiss();
        else
            OpenPanel();
    }

    internal void ForceClose()
    {
        allowClose = true;
        Close();
    }

    internal void SyncRecordingState(bool recording)
    {
        BallRecordMenuItem.Header = recording ? "停止录屏" : "开始录屏";
    }

    private void ToggleRecordClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        toggleRecording();
    }

    private void ScreenshotClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        panel.Dismiss();
        startScreenshot();
    }

    private void ScreenshotHistoryClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        panel.Dismiss();
        openScreenshotHistory();
    }

    private void TogglePinsClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        panel.Dismiss();
        toggleAllPins();
    }

    private void QuickSearchClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        OpenPanel();
    }

    private void OpenPanel()
    {
        if (panel.IsVisible)
        {
            panel.Activate();
            return;
        }

        var monitor = CurrentMonitor();
        var openToRight = Left + Width / 2 < monitor.WorkArea.Left + monitor.WorkArea.Width / 2;
        panel.OpenNextTo(new Rect(Left, Top, Width, Height), monitor.WorkArea, monitor.ScreenHeight, openToRight);
    }

    private void MainWindowClick(object sender, RoutedEventArgs e) => OpenMainWindow();

    private void OpenMainWindow()
    {
        singleClickTimer.Stop();
        panel.Dismiss();
        showMain("");
    }

    private void HideBallClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        hide();
    }

    private void ExitClick(object sender, RoutedEventArgs e)
    {
        singleClickTimer.Stop();
        if (Application.Current.MainWindow is not MainWindow main)
            return;

        panel.Dismiss();
        Hide();
        var closed = false;
        void MarkClosed(object? sender, EventArgs args) => closed = true;
        main.Closed += MarkClosed;
        try { main.RequestExit(); }
        finally { main.Closed -= MarkClosed; }
        if (!closed)
            Show();
    }

    private void BeginBallDrag(object sender, MouseButtonEventArgs e)
    {
        CancelDropFeedback();
        if (e.ClickCount >= 2 || singleClickTimer.IsEnabled)
        {
            e.Handled = true;
            OpenMainWindow();
            return;
        }

        dragStart = e.GetPosition(this);
    }

    private async void DragBall(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !BallButton.IsMouseCaptured)
            return;
        var movement = e.GetPosition(this) - dragStart;
        if (movement.LengthSquared < DragThreshold * DragThreshold)
            return;
        singleClickTimer.Stop();
        e.Handled = true;
        if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
        {
            BallButton.ReleaseMouseCapture();
            panel.Dismiss();
            UpdateBallVisual(animate: true);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, startScreenshot);
            return;
        }
        dragging = true;
        ToolTipService.SetIsEnabled(BallButton, false);
        UpdateBallVisual(animate: false);
        BallButton.ReleaseMouseCapture();
        panel.Dismiss();
        var originalPosition = new Point(Left, Top);
        var explorer = IntPtr.Zero;
        try
        {
            DragMove();
            if (originalPosition != new Point(Left, Top) && !Keyboard.IsKeyDown(Key.Escape))
                explorer = UpdateDropHighlight(new WindowInteropHelper(this).Handle);
        }
        catch (InvalidOperationException) { }
        finally
        {
            ClampToMonitor();
            dragging = false;
            ToolTipService.SetIsEnabled(BallButton, true);
            UpdateBallVisual(animate: true);
        }

        if (explorer == IntPtr.Zero)
        {
            CloseDropHighlight();
            return;
        }

        var version = dropVersion;
        ExplorerFolder? folder;
        try
        {
            folder = await WindowsDesktopView.ReadExplorerFolderAsync(explorer);
        }
        catch
        {
            CloseDropHighlight();
            return;
        }
        if (version != dropVersion || !IsVisible)
            return;
        if (folder is null)
        {
            CloseDropHighlight();
            return;
        }

        var frame = dropHighlight;
        dropHighlight = null;
        highlightedExplorer = IntPtr.Zero;
        frame?.Confirm();
        ReturnToPosition(originalPosition);
        searchFolder(folder, frame);
    }

    private IntPtr UpdateDropHighlight(IntPtr ball)
    {
        var explorer = WindowsDesktopView.ExplorerAtCursor(ball, dropHighlight?.Handle ?? IntPtr.Zero);
        if (explorer == highlightedExplorer)
            return explorer;

        highlightedExplorer = explorer;
        if (explorer == IntPtr.Zero || WindowsDesktopView.ExplorerBounds(explorer) is not { } bounds ||
            PresentationSource.FromVisual(this)?.CompositionTarget is not { } composition)
        {
            dropHighlight?.Hide();
            return explorer;
        }

        var transform = composition.TransformFromDevice;
        var rectangle = new Rect(transform.Transform(new Point(bounds.Left, bounds.Top)),
            transform.Transform(new Point(bounds.Right, bounds.Bottom)));
        (dropHighlight ??= new ExplorerDropHighlight()).ShowOver(rectangle);
        return explorer;
    }

    private void CancelDropFeedback()
    {
        dropVersion++;
        StopReturning();
        CloseDropHighlight();
    }

    private void CloseDropHighlight()
    {
        var frame = dropHighlight;
        dropHighlight = null;
        highlightedExplorer = IntPtr.Zero;
        frame?.Close();
    }

    private void ReturnToPosition(Point position)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            Left = position.X;
            Top = position.Y;
            return;
        }

        returnFrom = new Point(Left, Top);
        returnTo = position;
        returnStarted = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += AnimateReturn;
    }

    private void AnimateReturn(object? sender, EventArgs e)
    {
        var progress = Math.Min(Stopwatch.GetElapsedTime(returnStarted).TotalMilliseconds / ReturnMilliseconds, 1);
        var position = returnFrom + (returnTo - returnFrom) * returnEase.GetSplineProgress(progress);
        Left = position.X;
        Top = position.Y;
        if (progress == 1)
            StopReturning();
    }

    private void StopReturning() => CompositionTarget.Rendering -= AnimateReturn;

    private void BallHoverChanged(object sender, MouseEventArgs e)
    {
        if (!dragging)
            UpdateBallVisual(animate: true);
    }

    private void UpdateBallVisual(bool animate)
    {
        var hover = BallButton.IsMouseOver;
        var opacity = dragging ? .75 : hover ? 1 : .92;
        var scale = dragging ? .94 : hover ? 1.06 : 1;
        var duration = animate && SystemParameters.ClientAreaAnimation
            ? TimeSpan.FromMilliseconds(BallTransitionMilliseconds)
            : TimeSpan.Zero;
        BallSurface.BeginAnimation(OpacityProperty, BallTransition(opacity, duration));
        var scaleAnimation = BallTransition(scale, duration);
        BallScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        BallScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
    }

    private static DoubleAnimationUsingKeyFrames BallTransition(double target, TimeSpan duration)
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(target, KeyTime.FromTimeSpan(duration), new KeySpline(.2, .8, .2, 1)));
        return animation;
    }

    private void ClampToMonitor()
    {
        var area = CurrentMonitor().WorkArea;
        Left = Math.Clamp(Left, area.Left + 6, Math.Max(area.Left + 6, area.Right - Width - 6));
        Top = Math.Clamp(Top, area.Top + 6, Math.Max(area.Top + 6, area.Bottom - Height - 6));
    }

    private (Rect WorkArea, double ScreenHeight) CurrentMonitor()
    {
        var monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) ||
            PresentationSource.FromVisual(this)?.CompositionTarget is not { } composition)
            return (SystemParameters.WorkArea, SystemParameters.PrimaryScreenHeight);

        Matrix transform = composition.TransformFromDevice;
        var workArea = new Rect(transform.Transform(new Point(info.Work.Left, info.Work.Top)),
            transform.Transform(new Point(info.Work.Right, info.Work.Bottom)));
        var screenHeight = transform.Transform(new Vector(0, info.Full.Bottom - info.Full.Top)).Y;
        return (workArea, screenHeight);
    }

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
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
