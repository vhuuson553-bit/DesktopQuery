using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DesktopSearch;

// 3D 视差倾斜卡片交互（TiltParallaxCard）：
// 弹簧物理平滑（stiffness=160, damping=20），鼠标移入时产生 3D 透视倾角、
// 背景双色柔光斑（0.3x）、内容层视差（0.6x）与前景高光扫光层（Glare Sweep），移出自动弹性归位并零开销休眠。
public static class TiltParallax
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(TiltParallax),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(TiltState), typeof(TiltParallax));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border card)
            return;

        if (e.NewValue is true)
        {
            card.Loaded += OnCardLoaded;
            card.Unloaded += OnCardUnloaded;
            if (card.IsLoaded)
                Attach(card);
        }
        else
        {
            card.Loaded -= OnCardLoaded;
            card.Unloaded -= OnCardUnloaded;
            Detach(card);
        }
    }

    private static void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card)
            Attach(card);
    }

    private static void OnCardUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card)
            Detach(card);
    }

    private static void Attach(Border card)
    {
        if (card.GetValue(StateProperty) is TiltState)
            return;

        var state = new TiltState(card);
        card.SetValue(StateProperty, state);
        state.Attach();
    }

    private static void Detach(Border card)
    {
        if (card.GetValue(StateProperty) is not TiltState state)
            return;

        state.Detach();
        card.ClearValue(StateProperty);
    }

    private sealed class TiltState
    {
        private const double Stiffness = 160.0;
        private const double Damping = 20.0;

        private readonly Border card;
        private readonly SkewTransform skew = new();
        private readonly ScaleTransform scale = new(1, 1);
        private readonly TranslateTransform cardLift = new();
        private readonly TranslateTransform bgParallax = new();
        private readonly TranslateTransform contentParallax = new();

        private Grid? innerGrid;
        private Grid? bgLayer;
        private Border? glareLayer;
        private RadialGradientBrush? glareBrush;
        private UIElement? contentTarget;

        private bool hovered;
        private bool subscribed;
        private long lastTick;

        private double targetX;
        private double targetY;
        private double x;
        private double y;
        private double vx;
        private double vy;
        private double hoverWeight;
        private double hoverVel;

        public TiltState(Border card)
        {
            this.card = card;
        }

        public void Attach()
        {
            card.RenderTransformOrigin = new Point(0.5, 0.5);
            var group = new TransformGroup();
            group.Children.Add(skew);
            group.Children.Add(scale);
            group.Children.Add(cardLift);
            card.RenderTransform = group;

            if (card.Child is Grid grid)
            {
                innerGrid = grid;
                var radius = new CornerRadius(Math.Max(0, card.CornerRadius.TopLeft - 1));

                // 1) 背景柔光双斑层（indigo-200/60 + rose-200/60，悬停时浮现，0.3x 深度位移）
                bgLayer = new Grid
                {
                    IsHitTestVisible = false,
                    Opacity = 0,
                    ClipToBounds = true,
                    RenderTransform = bgParallax
                };
                var indigoBlob = new Border
                {
                    CornerRadius = radius,
                    IsHitTestVisible = false,
                    Background = CreateSoftBlob(Color.FromRgb(0xC7, 0xD2, 0xFE), new Point(0.22, 0.22))
                };
                var roseBlob = new Border
                {
                    CornerRadius = radius,
                    IsHitTestVisible = false,
                    Background = CreateSoftBlob(Color.FromRgb(0xFE, 0xCD, 0xD3), new Point(0.80, 0.80))
                };
                bgLayer.Children.Add(indigoBlob);
                bgLayer.Children.Add(roseBlob);
                Panel.SetZIndex(bgLayer, -1);
                grid.Children.Insert(0, bgLayer);

                // 2) 中景内容层（0.6x 深度视差）
                foreach (UIElement child in grid.Children)
                {
                    if (child is ContentPresenter presenter)
                    {
                        contentTarget = presenter;
                        presenter.RenderTransform = contentParallax;
                        break;
                    }
                }

                // 3) 前景高光扫光层（Glare Sweep：白光 0.85 -> 55% 透明，跟随弹簧指针）
                glareBrush = new RadialGradientBrush
                {
                    Center = new Point(0.5, 0.5),
                    GradientOrigin = new Point(0.5, 0.5),
                    RadiusX = 0.55,
                    RadiusY = 0.55
                };
                glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(216, 255, 255, 255), 0.0));
                glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(72, 255, 255, 255), 0.42));
                glareBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));

                glareLayer = new Border
                {
                    CornerRadius = radius,
                    Background = glareBrush,
                    Opacity = 0,
                    IsHitTestVisible = false
                };
                Panel.SetZIndex(glareLayer, 20);
                grid.Children.Add(glareLayer);
            }

            card.MouseEnter += OnMouseEnter;
            card.MouseMove += OnMouseMove;
            card.MouseLeave += OnMouseLeave;
        }

        public void Detach()
        {
            card.MouseEnter -= OnMouseEnter;
            card.MouseMove -= OnMouseMove;
            card.MouseLeave -= OnMouseLeave;
            Unsubscribe();

            if (innerGrid is not null)
            {
                if (bgLayer is not null)
                    innerGrid.Children.Remove(bgLayer);
                if (glareLayer is not null)
                    innerGrid.Children.Remove(glareLayer);
            }
            if (contentTarget is not null)
                contentTarget.RenderTransform = Transform.Identity;
            card.RenderTransform = Transform.Identity;
        }

        private static RadialGradientBrush CreateSoftBlob(Color c, Point center)
        {
            var brush = new RadialGradientBrush
            {
                Center = center,
                GradientOrigin = center,
                RadiusX = 0.62,
                RadiusY = 0.62
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(154, c.R, c.G, c.B), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(56, c.R, c.G, c.B), 0.55));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
            brush.Freeze();
            return brush;
        }

        private void OnMouseEnter(object sender, MouseEventArgs e)
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;
            hovered = true;
            UpdateTarget(e.GetPosition(card));
            Subscribe();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;
            hovered = true;
            UpdateTarget(e.GetPosition(card));
            Subscribe();
        }

        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            hovered = false;
            targetX = 0;
            targetY = 0;
            Subscribe();
        }

        private void UpdateTarget(Point p)
        {
            var w = card.ActualWidth;
            var h = card.ActualHeight;
            if (w <= 1 || h <= 1)
                return;
            targetX = Math.Clamp((p.X / w) * 2.0 - 1.0, -1.0, 1.0);
            targetY = Math.Clamp((p.Y / h) * 2.0 - 1.0, -1.0, 1.0);
        }

        private void Subscribe()
        {
            if (subscribed)
                return;
            subscribed = true;
            lastTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRenderFrame;
        }

        private void Unsubscribe()
        {
            if (!subscribed)
                return;
            subscribed = false;
            CompositionTarget.Rendering -= OnRenderFrame;
        }

        private void OnRenderFrame(object? sender, EventArgs e)
        {
            var now = Stopwatch.GetTimestamp();
            var dt = Math.Min((now - lastTick) / (double)Stopwatch.Frequency, 0.032);
            lastTick = now;
            if (dt <= 0)
                return;

            // 弹簧积分器：stiffness = 160, damping = 20
            StepSpring(ref x, ref vx, targetX, dt);
            StepSpring(ref y, ref vy, targetY, dt);
            StepSpring(ref hoverWeight, ref hoverVel, hovered ? 1.0 : 0.0, dt);

            var hw = Math.Clamp(hoverWeight, 0.0, 1.0);

            // 卡片本体 3D 透视倾斜 + 轻抬升
            skew.AngleX = -y * 2.1;
            skew.AngleY = x * 2.1;
            var liftScale = 1.0 + hw * 0.016;
            scale.ScaleX = liftScale - Math.Abs(x) * 0.012;
            scale.ScaleY = liftScale - Math.Abs(y) * 0.012;
            cardLift.X = x * 2.4;
            cardLift.Y = -2.2 * hw + y * 2.4;

            // 背景双色斑（0.3x 视差）
            bgParallax.X = x * 6.0;
            bgParallax.Y = y * 6.0;
            if (bgLayer is not null)
                bgLayer.Opacity = hw * 0.58;

            // 中景内容层（0.6x 视差）
            contentParallax.X = x * 4.5;
            contentParallax.Y = y * 4.5;

            // 前景高光扫光（Glare Sweep）
            if (glareLayer is not null && glareBrush is not null)
            {
                var gp = new Point(0.5 + x * 0.45, 0.5 + y * 0.45);
                glareBrush.Center = gp;
                glareBrush.GradientOrigin = gp;
                glareLayer.Opacity = hw * 0.68;
            }

            // 完全静止后自动退订渲染回调，空闲 0% CPU
            if (!hovered
                && Math.Abs(x) < 0.001 && Math.Abs(vx) < 0.001
                && Math.Abs(y) < 0.001 && Math.Abs(vy) < 0.001
                && hw < 0.001 && Math.Abs(hoverVel) < 0.001)
            {
                x = y = vx = vy = hoverWeight = hoverVel = 0;
                skew.AngleX = skew.AngleY = 0;
                scale.ScaleX = scale.ScaleY = 1;
                cardLift.X = cardLift.Y = 0;
                bgParallax.X = bgParallax.Y = 0;
                contentParallax.X = contentParallax.Y = 0;
                if (bgLayer is not null)
                    bgLayer.Opacity = 0;
                if (glareLayer is not null)
                    glareLayer.Opacity = 0;
                Unsubscribe();
            }
        }

        private static void StepSpring(ref double value, ref double velocity, double target, double dt)
        {
            var force = -Stiffness * (value - target) - Damping * velocity;
            velocity += force * dt;
            value += velocity * dt;
        }
    }
}
