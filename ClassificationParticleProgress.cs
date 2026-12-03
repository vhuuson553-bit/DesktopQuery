using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopSearch;

public sealed class ClassificationParticleProgress : FrameworkElement
{
    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor), typeof(Color), typeof(ClassificationParticleProgress),
        new FrameworkPropertyMetadata(CardTheme.DefaultAccent, FrameworkPropertyMetadataOptions.AffectsRender,
            (element, _) => ((ClassificationParticleProgress)element).UpdatePalette()));

    public static readonly DependencyProperty EffortLevelProperty = DependencyProperty.Register(
        nameof(EffortLevel), typeof(double), typeof(ClassificationParticleProgress),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender,
            (element, _) => ((ClassificationParticleProgress)element).UpdateAnimation()));

    private const double SweepSeconds = 2.9;
    private const double ThumbRadius = 11;
    private const int EffortIntervals = 4;
    private const int OpacitySteps = 16;
    private static readonly Particle[] Particles = CreateParticles();
    private static readonly SolidColorBrush[] SparkBrushes = Enumerable.Range(0, OpacitySteps + 1)
        .Select(step => CardTheme.CreateBrush(WithAlpha(Colors.White, (byte)(255 * step / OpacitySteps)))).ToArray();
    private readonly Stopwatch elapsed = new();
    private readonly DispatcherTimer frameTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(33)
    };
    private Window? host;
    private SolidColorBrush track = null!;
    private SolidColorBrush tick = null!;
    private SolidColorBrush selectedTick = null!;
    private SolidColorBrush glow = null!;
    private Pen outline = null!;
    private LinearGradientBrush energy = null!;
    private LinearGradientBrush sweep = null!;
    private LinearGradientBrush railSheen = null!;
    private SolidColorBrush[] accentSpecks = [];
    private readonly RectangleGeometry channel = new();
    private readonly RectangleGeometry effortFill = new();

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    // A negative level is a running classification. Values 0–4 follow the settings slider.
    public double EffortLevel
    {
        get => (double)GetValue(EffortLevelProperty);
        set => SetValue(EffortLevelProperty, value);
    }

    public ClassificationParticleProgress()
    {
        UpdatePalette();
        frameTimer.Tick += (_, _) => InvalidateVisual();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        host = Window.GetWindow(this);
        if (host is not null)
            host.StateChanged += OnHostStateChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        UpdateAnimation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (host is not null)
            host.StateChanged -= OnHostStateChanged;
        host = null;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        frameTimer.Stop();
        elapsed.Reset();
    }

    private void OnHostStateChanged(object? sender, EventArgs e) => UpdateAnimation();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        if (IsLoaded && IsVisible && EffortLevel != 0 && host?.WindowState != WindowState.Minimized &&
            SystemParameters.ClientAreaAnimation)
        {
            elapsed.Start();
            frameTimer.Start();
        }
        else
        {
            frameTimer.Stop();
            elapsed.Stop();
            if (!IsVisible)
                elapsed.Reset();
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext) =>
        DrawFrame(drawingContext, frameTimer.IsEnabled ? elapsed.Elapsed.TotalSeconds : null);

    private void DrawFrame(DrawingContext drawingContext, double? time)
    {
        var width = RenderSize.Width;
        var height = RenderSize.Height;
        if (width <= 0 || height <= 0)
            return;

        if (EffortLevel >= 0)
            DrawEffort(drawingContext, width, height, time.GetValueOrDefault());
        else
            DrawProgress(drawingContext, width, height, time);
    }

    private void DrawEffort(DrawingContext drawingContext, double width, double height, double time)
    {
        var center = height / 2;
        var length = Math.Max(0, width - 2 * ThumbRadius);
        var fillEnd = ThumbRadius + length * Math.Clamp(EffortLevel / EffortIntervals, 0, 1);
        var bounds = new Rect(0.5, center - 8, Math.Max(0, width - 1), 16);
        DrawChannel(drawingContext, bounds, 8);
        if (EffortLevel > 0)
        {
            drawingContext.PushClip(channel);
            var fill = new Rect(bounds.X, bounds.Y, Math.Max(0, fillEnd - bounds.X), bounds.Height);
            if (effortFill.Rect != fill)
                effortFill.Rect = fill;
            drawingContext.PushClip(effortFill);
            drawingContext.DrawRectangle(energy, null, fill);
            drawingContext.DrawRectangle(railSheen, null, fill);
            DrawSparks(drawingContext, fill.X, fill.Width, center, time, 5, light: true);
            drawingContext.Pop();
            drawingContext.Pop();
        }
        for (var stop = 0; stop <= EffortIntervals; stop++)
        {
            var x = ThumbRadius + length * stop / EffortIntervals;
            drawingContext.DrawEllipse(stop < EffortLevel ? selectedTick : tick, null, new Point(x, center), 1.8, 1.8);
        }
    }

    private void DrawProgress(DrawingContext drawingContext, double width, double height, double? time)
    {
        var center = height / 2;
        var bounds = new Rect(0.5, center - 4, Math.Max(0, width - 1), 8);
        DrawChannel(drawingContext, bounds, 4);
        var segment = Math.Min(138, width * 0.48);
        var lead = time is { } seconds ? (seconds % SweepSeconds) / SweepSeconds * width : width * 0.63;
        DrawSparks(drawingContext, 0, width, center, time.GetValueOrDefault(), 6, light: false);
        PaintSweep(lead);
        if (lead < segment)
            PaintSweep(lead + width);

        void PaintSweep(double x)
        {
            var start = x - segment;
            drawingContext.DrawRoundedRectangle(glow, null, new Rect(x - 17, center - 6, 30, 12), 6, 6);
            drawingContext.PushClip(channel);
            drawingContext.DrawRectangle(sweep, null, new Rect(start, bounds.Top, segment, bounds.Height));
            drawingContext.DrawRectangle(railSheen, null, new Rect(x - segment * 0.65, bounds.Top, segment * 0.65, bounds.Height));
            DrawSparks(drawingContext, start + segment * 0.30, segment * 0.68, center, time.GetValueOrDefault(), 3, light: true);
            drawingContext.Pop();
        }
    }

    private void DrawChannel(DrawingContext drawingContext, Rect bounds, double radius)
    {
        if (channel.Rect != bounds || channel.RadiusX != radius)
        {
            channel.Rect = bounds;
            channel.RadiusX = channel.RadiusY = radius;
        }
        drawingContext.DrawGeometry(track, outline, channel);
    }

    private void DrawSparks(DrawingContext drawingContext, double start, double length, double center, double time,
        double range, bool light)
    {
        if (length < 4)
            return;
        var count = Math.Clamp((int)(length / 5), 3, Particles.Length);
        var brushes = light ? SparkBrushes : accentSpecks;
        for (var index = 0; index < count; index++)
        {
            var spark = Particles[index];
            var phase = (spark.Position + time * spark.Speed / length) % 1;
            var x = start + phase * length;
            var wave = Math.Sin(time * 3.9 + spark.Phase);
            var y = center + range * (spark.Height + wave * 0.15);
            var edge = Math.Min(1, Math.Min(phase, 1 - phase) * 12);
            var opacity = (light ? 0.77 + 0.21 * wave : 0.48 + 0.25 * wave) * edge;
            var brush = brushes[(int)Math.Round(opacity * OpacitySteps)];
            var radius = spark.Radius * (light ? 1.0 : 0.80);
            if (spark.Dash)
                drawingContext.DrawRoundedRectangle(brush, null, new Rect(x - radius * 2, y, radius * 4, 1.15), 0.6, 0.6);
            else
                drawingContext.DrawEllipse(brush, null, new Point(x, y), radius, radius);
        }
    }

    private void UpdatePalette()
    {
        var accent = AccentColor;
        var ink = CardTheme.AccentInk(accent);
        track = CardTheme.CreateBrush(CardTheme.AccentSoft(accent));
        tick = CardTheme.CreateBrush(WithAlpha(ink, 112));
        selectedTick = CardTheme.CreateBrush(WithAlpha(Colors.White, 188));
        glow = CardTheme.CreateBrush(WithAlpha(accent, 33));
        outline = new Pen(CardTheme.CreateBrush(WithAlpha(accent, 54)), 1);
        outline.Freeze();
        energy = Gradient(new Point(1, .5), new(ink, 0), new(accent, .66), new(accent, 1));
        sweep = Gradient(new Point(1, .5), new(WithAlpha(accent, 0), 0),
            new(WithAlpha(accent, 112), .34), new(ink, .77), new(accent, 1));
        railSheen = Gradient(new Point(.5, 1), new(WithAlpha(Colors.White, 64), 0),
            new(WithAlpha(Colors.White, 9), .58), new(WithAlpha(Colors.White, 0), 1));
        accentSpecks = Enumerable.Range(0, OpacitySteps + 1)
            .Select(step => CardTheme.CreateBrush(WithAlpha(accent, (byte)(255 * step / OpacitySteps)))).ToArray();
    }

    private static LinearGradientBrush Gradient(Point end, params GradientStop[] stops)
    {
        var brush = new LinearGradientBrush(new GradientStopCollection(stops), new Point(
            end.X == 1 ? 0 : .5, end.Y == 1 ? 0 : .5), end);
        brush.Freeze();
        return brush;
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Particle[] CreateParticles()
    {
        var random = new Random(41);
        var particles = new Particle[54];
        for (var index = 0; index < particles.Length; index++)
        {
            particles[index] = new Particle(random.NextDouble(), random.NextDouble() * 2 - 1,
                0.8 + random.NextDouble() * 0.75, random.NextDouble() * Math.Tau,
                12 + random.NextDouble() * 24, index % 4 == 0);
        }
        return particles;
    }

    private readonly record struct Particle(double Position, double Height, double Radius, double Phase, double Speed, bool Dash);
}
