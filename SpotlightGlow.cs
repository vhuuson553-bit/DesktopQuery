using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopSearch;

// Inspired by React Bits SpotlightCard: GPU-accelerated radial cursor glow inside cards.
public static class SpotlightGlow
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SpotlightGlow),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty BrushStateProperty = DependencyProperty.RegisterAttached(
        "BrushState", typeof(RadialGradientBrush), typeof(SpotlightGlow));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border overlay)
            return;

        if (e.NewValue is true)
        {
            overlay.Opacity = 0;
            overlay.Loaded += OnOverlayLoaded;
            overlay.Unloaded += OnOverlayUnloaded;
            if (overlay.IsLoaded)
                AttachParent(overlay);
        }
        else
        {
            overlay.Loaded -= OnOverlayLoaded;
            overlay.Unloaded -= OnOverlayUnloaded;
            DetachParent(overlay);
        }
    }

    private static void OnOverlayLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border overlay)
            AttachParent(overlay);
    }

    private static void OnOverlayUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border overlay)
            DetachParent(overlay);
    }

    private static UIElement? FindHost(Border overlay) =>
        VisualTreeHelper.GetParent(overlay) as UIElement;

    private static void AttachParent(Border overlay)
    {
        if (FindHost(overlay) is not { } host)
            return;
        DetachParent(overlay);
        host.MouseEnter += OnHostMouseEnter;
        host.MouseMove += OnHostMouseMove;
        host.MouseLeave += OnHostMouseLeave;
    }

    private static void DetachParent(Border overlay)
    {
        if (FindHost(overlay) is not { } host)
            return;
        host.MouseEnter -= OnHostMouseEnter;
        host.MouseMove -= OnHostMouseMove;
        host.MouseLeave -= OnHostMouseLeave;
    }

    private static Border? FindOverlay(object sender)
    {
        if (sender is not DependencyObject parent)
            return null;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is Border b && GetIsEnabled(b))
                return b;
        }
        return null;
    }

    private static RadialGradientBrush EnsureBrush(Border overlay)
    {
        var accent = Application.Current?.TryFindResource("AccentColor") is Color c
            ? c : CardTheme.DefaultAccent;
        var brush = overlay.GetValue(BrushStateProperty) as RadialGradientBrush;
        if (brush is null)
        {
            brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = 95,
                RadiusY = 95,
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(38, accent.R, accent.G, accent.B), 0),
                    new GradientStop(Color.FromArgb(14, accent.R, accent.G, accent.B), 0.55),
                    new GradientStop(Color.FromArgb(0, accent.R, accent.G, accent.B), 1)
                ]
            };
            overlay.SetValue(BrushStateProperty, brush);
            overlay.Background = brush;
        }
        else if (brush.GradientStops.Count == 3 &&
                 (brush.GradientStops[0].Color.R != accent.R ||
                  brush.GradientStops[0].Color.G != accent.G ||
                  brush.GradientStops[0].Color.B != accent.B))
        {
            brush.GradientStops[0].Color = Color.FromArgb(38, accent.R, accent.G, accent.B);
            brush.GradientStops[1].Color = Color.FromArgb(14, accent.R, accent.G, accent.B);
            brush.GradientStops[2].Color = Color.FromArgb(0, accent.R, accent.G, accent.B);
        }
        return brush;
    }

    private static void OnHostMouseEnter(object sender, MouseEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation || FindOverlay(sender) is not { } overlay)
            return;
        var brush = EnsureBrush(overlay);
        var pos = e.GetPosition(overlay);
        brush.Center = pos;
        brush.GradientOrigin = pos;
        overlay.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private static void OnHostMouseMove(object sender, MouseEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation || FindOverlay(sender) is not { } overlay)
            return;
        var brush = EnsureBrush(overlay);
        var pos = e.GetPosition(overlay);
        brush.Center = pos;
        brush.GradientOrigin = pos;
    }

    private static void OnHostMouseLeave(object sender, MouseEventArgs e)
    {
        if (FindOverlay(sender) is not { } overlay)
            return;
        overlay.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
}
