using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopSearch;

internal sealed class ExplorerDropHighlight : Window
{
    private static readonly TimeSpan SweepDuration = TimeSpan.FromSeconds(2.4);
    private static readonly TimeSpan ConfirmationDuration = TimeSpan.FromMilliseconds(420);
    private readonly Grid outline = new();
    private readonly RotateTransform sweep = new(0, .5, .5);
    private readonly ScaleTransform confirmationScale = new(.98, .98);
    private readonly Border confirmation;

    internal ExplorerDropHighlight()
    {
        Title = "DesktopQuery 文件夹拖放提示";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        IsHitTestVisible = false;
        UseLayoutRounding = true;

        var flow = new LinearGradientBrush
        {
            StartPoint = new Point(0, .25),
            EndPoint = new Point(1, .75),
            RelativeTransform = sweep,
            GradientStops =
            [
                new(Color.FromRgb(0x00, 0x72, 0xB2), 0),
                new(Color.FromRgb(0x56, 0xB4, 0xE9), .24),
                new(Color.FromRgb(0xA5, 0xB4, 0xFC), .40),
                new(Color.FromRgb(0x4F, 0x46, 0xE5), .65),
                new(Color.FromRgb(0x00, 0x72, 0xB2), 1)
            ]
        };

        outline.Children.Add(Edge(flow, thickness: 12, inset: 0, opacity: .18));
        outline.Children.Add(Edge(flow, thickness: 8, inset: 1, opacity: .34));
        outline.Children.Add(Edge(flow, thickness: 4, inset: 2, opacity: 1));
        outline.Children.Add(new MovingBorderOverlay
        {
            CornerRadius = 0,
            Margin = new Thickness(2),
            StrokeBrush = Brushes.White,
            Opacity = .82
        });

        confirmation = Edge(flow, thickness: 2, inset: 8, opacity: 0);
        confirmation.RenderTransformOrigin = new Point(.5, .5);
        confirmation.RenderTransform = confirmationScale;
        outline.Children.Add(confirmation);
        Content = outline;

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && SystemParameters.ClientAreaAnimation)
            {
                sweep.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, SweepDuration)
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
            }
            else
            {
                sweep.BeginAnimation(RotateTransform.AngleProperty, null);
            }
        };
    }

    private static Border Edge(Brush brush, double thickness, double inset, double opacity) => new()
    {
        BorderBrush = brush,
        BorderThickness = new Thickness(thickness),
        Margin = new Thickness(inset),
        Opacity = opacity
    };

    internal IntPtr Handle => new WindowInteropHelper(this).Handle;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int extendedStyle = -20;
        const int transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        SetWindowLong(Handle, extendedStyle, GetWindowLong(Handle, extendedStyle) | transparent | toolWindow | noActivate);
    }

    internal void ShowOver(Rect bounds)
    {
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
        if (!IsVisible)
            Show();
    }

    internal void Confirm()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var peak = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120));
        confirmation.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            [
                new SplineDoubleKeyFrame(.95, peak, new KeySpline(.2, .8, .2, 1)),
                new SplineDoubleKeyFrame(0, KeyTime.FromTimeSpan(ConfirmationDuration),
                    new KeySpline(.2, .8, .2, 1))
            ]
        });
        var scale = new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            [
                new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(ConfirmationDuration),
                    new KeySpline(.2, .8, .2, 1))
            ]
        };
        confirmationScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        confirmationScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);
}
