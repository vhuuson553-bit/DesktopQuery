using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace DesktopSearch;

// Inspired by React Bits PillNav: smooth sliding active pill behind segmented FilterButtons.
public static class SegmentedSlider
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SegmentedSlider),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty UseSliderProperty = DependencyProperty.RegisterAttached(
        "UseSlider", typeof(bool), typeof(SegmentedSlider),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);
    public static bool GetUseSlider(DependencyObject obj) => (bool)obj.GetValue(UseSliderProperty);
    public static void SetUseSlider(DependencyObject obj, bool value) => obj.SetValue(UseSliderProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border container || e.NewValue is not true)
            return;

        SetUseSlider(container, true);
        container.Loaded += OnContainerLoaded;
        if (container.IsLoaded)
            InitializeSlider(container);
    }

    private static void OnContainerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border container)
            InitializeSlider(container);
    }

    private static readonly DependencyProperty InitializedProperty = DependencyProperty.RegisterAttached(
        "Initialized", typeof(bool), typeof(SegmentedSlider));

    private static void InitializeSlider(Border container)
    {
        if ((bool)container.GetValue(InitializedProperty))
            return;
        if (container.Child is not Panel panel)
            return;

        container.SetValue(InitializedProperty, true);
        container.Child = null;

        var pillSlide = new TranslateTransform(0, 0);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = container.TryFindResource("Paper") as Brush ?? Brushes.White,
            BorderBrush = container.TryFindResource("Border") as Brush ?? Brushes.LightGray,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Width = 0,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = pillSlide,
            Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Opacity = 0.06, Color = Colors.Black },
            CacheMode = new BitmapCache()
        };

        var host = new Grid();
        host.Children.Add(pill);
        host.Children.Add(panel);
        container.Child = host;

        var hasPositioned = false;
        var tagDescriptor = DependencyPropertyDescriptor.FromProperty(FrameworkElement.TagProperty, typeof(Button));
        var tagHandlers = new List<(Button Btn, EventHandler Handler)>();
        var handlersAttached = false;

        void UpdatePill(bool animate)
        {
            if (!host.IsLoaded || host.ActualWidth <= 0)
                return;

            Button? active = null;
            foreach (var child in panel.Children)
            {
                if (child is Button btn && Equals(btn.Tag, "Active") && btn.Visibility == Visibility.Visible)
                {
                    active = btn;
                    break;
                }
            }

            if (active is null || active.ActualWidth <= 0)
            {
                pill.Opacity = 0;
                return;
            }

            var origin = active.TransformToAncestor(host).Transform(new Point(0, 0));
            var targetX = origin.X;
            var targetW = active.ActualWidth;

            if (!hasPositioned || !animate || !SystemParameters.ClientAreaAnimation)
            {
                pillSlide.BeginAnimation(TranslateTransform.XProperty, null);
                pill.BeginAnimation(FrameworkElement.WidthProperty, null);
                pillSlide.X = targetX;
                pill.Width = targetW;
                pill.Opacity = 1;
                hasPositioned = true;
                return;
            }

            pill.Opacity = 1;
            var duration = TimeSpan.FromMilliseconds(190);
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            pillSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, duration) { EasingFunction = ease });
            pill.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(targetW, duration) { EasingFunction = ease });
        }

        foreach (var child in panel.Children)
        {
            if (child is Button btn)
            {
                EventHandler handler = (_, _) =>
                    host.Dispatcher.BeginInvoke(() => UpdatePill(animate: true), System.Windows.Threading.DispatcherPriority.Loaded);
                tagHandlers.Add((btn, handler));
                btn.SizeChanged += (_, _) => UpdatePill(animate: false);
            }
        }

        void AttachTagHandlers()
        {
            if (handlersAttached || tagDescriptor is null)
                return;
            handlersAttached = true;
            foreach (var (btn, handler) in tagHandlers)
                tagDescriptor.AddValueChanged(btn, handler);
        }

        void DetachTagHandlers()
        {
            if (!handlersAttached || tagDescriptor is null)
                return;
            handlersAttached = false;
            foreach (var (btn, handler) in tagHandlers)
                tagDescriptor.RemoveValueChanged(btn, handler);
        }

        AttachTagHandlers();
        host.Loaded += (_, _) => AttachTagHandlers();
        host.Unloaded += (_, _) => DetachTagHandlers();

        host.SizeChanged += (_, _) => UpdatePill(animate: false);
        host.IsVisibleChanged += (_, _) =>
        {
            if (host.IsVisible)
                host.Dispatcher.BeginInvoke(() => UpdatePill(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
        };
        host.Dispatcher.BeginInvoke(() => UpdatePill(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
    }
}

// Inspired by React Bits AnimatedContent: subtle staggered entrance for visible cards.
public static class CardStagger
{
    public static void AnimateItemsControl(ItemsControl control, int maxItems = 15)
    {
        if (!SystemParameters.ClientAreaAnimation || control.Items.Count == 0)
            return;

        control.Dispatcher.BeginInvoke(() =>
        {
            if (!control.IsVisible)
                return;

            var count = Math.Min(control.Items.Count, maxItems);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(190);

            for (var i = 0; i < count; i++)
            {
                if (control.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                    continue;

                var delay = TimeSpan.FromMilliseconds(i * 15);
                var slide = new TranslateTransform(0, 10);
                var prevTransform = container.RenderTransform;
                container.RenderTransform = slide;
                container.Opacity = 0;

                var fade = new DoubleAnimation(0, 1, duration)
                {
                    BeginTime = delay,
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop
                };
                fade.Completed += (_, _) =>
                {
                    container.BeginAnimation(UIElement.OpacityProperty, null);
                    container.Opacity = 1;
                };

                var move = new DoubleAnimation(10, 0, duration)
                {
                    BeginTime = delay,
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop
                };
                move.Completed += (_, _) =>
                {
                    if (ReferenceEquals(container.RenderTransform, slide))
                        container.RenderTransform = prevTransform ?? Transform.Identity;
                };

                container.BeginAnimation(UIElement.OpacityProperty, fade);
                slide.BeginAnimation(TranslateTransform.YProperty, move);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
