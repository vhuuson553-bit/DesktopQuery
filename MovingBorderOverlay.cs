using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace DesktopSearch;

// 沿圆角矩形外框无限巡航的流光描边覆盖层：
// 主线段（#18181B，2px，圆头，14%/86% 虚实比）+ 底层柔光尾迹（3px，0.5 透明度，4px 高斯模糊），
// 按精确周长 4s 线性无缝循环，不可见时自动暂停以零耗电。
internal sealed class MovingBorderOverlay : Grid
{
    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(MovingBorderOverlay),
            new PropertyMetadata(11.0, (d, _) => ((MovingBorderOverlay)d).Rebuild()));

    public static readonly DependencyProperty StrokeBrushProperty =
        DependencyProperty.Register(nameof(StrokeBrush), typeof(Brush), typeof(MovingBorderOverlay),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1B)),
                (d, _) => ((MovingBorderOverlay)d).UpdateStroke()));

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Brush StrokeBrush
    {
        get => (Brush)GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    private readonly Rectangle glowRect;
    private readonly Rectangle crispRect;

    public MovingBorderOverlay()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;

        glowRect = new Rectangle
        {
            Fill = Brushes.Transparent,
            Stroke = StrokeBrush,
            StrokeThickness = 3,
            StrokeDashCap = PenLineCap.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 0.5,
            Margin = new Thickness(1),
            IsHitTestVisible = false,
            Effect = new BlurEffect { Radius = 4, KernelType = KernelType.Gaussian }
        };

        crispRect = new Rectangle
        {
            Fill = Brushes.Transparent,
            Stroke = StrokeBrush,
            StrokeThickness = 2,
            StrokeDashCap = PenLineCap.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Margin = new Thickness(1),
            IsHitTestVisible = false
        };

        Children.Add(glowRect);
        Children.Add(crispRect);

        SizeChanged += (_, _) => Rebuild();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                Rebuild();
            else
                Stop();
        };
    }

    private void UpdateStroke()
    {
        glowRect.Stroke = StrokeBrush;
        crispRect.Stroke = StrokeBrush;
    }

    private void Rebuild()
    {
        if (!IsVisible || ActualWidth <= 4 || ActualHeight <= 4)
            return;

        var w = ActualWidth - 2.0;
        var h = ActualHeight - 2.0;
        var r = Math.Min(CornerRadius, Math.Min(w, h) * 0.5);

        glowRect.RadiusX = r;
        glowRect.RadiusY = r;
        crispRect.RadiusX = r;
        crispRect.RadiusY = r;

        // 精确圆角矩形周长（DIP）
        var perimeter = 2.0 * (w + h) - (8.0 - 2.0 * Math.PI) * r;
        if (perimeter <= 1)
            return;

        ApplyTrack(crispRect, perimeter, strokeThickness: 2.0);
        ApplyTrack(glowRect, perimeter, strokeThickness: 3.0);
    }

    private static void ApplyTrack(Rectangle rect, double perimeterDip, double strokeThickness)
    {
        var units = perimeterDip / strokeThickness;
        var dash = units * 0.14;
        var gap = Math.Max(0.1, units - dash);
        rect.StrokeDashArray = new DoubleCollection { dash, gap };

        if (!SystemParameters.ClientAreaAnimation)
        {
            rect.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            rect.StrokeDashOffset = 0;
            return;
        }

        var anim = new DoubleAnimation(0, -units, TimeSpan.FromSeconds(4))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        rect.BeginAnimation(Shape.StrokeDashOffsetProperty, anim);
    }

    private void Stop()
    {
        crispRect.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
        glowRect.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
    }
}
