using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DesktopSearch;

public sealed class SpotlightDockBackground : FrameworkElement
{
    private const double CornerRadius = 16;
    private const double GradientWidth = 0.75;
    private const double GradientPeriodSeconds = 28;
    private const int OpacitySteps = 32;
    private static readonly SolidColorBrush[] ParticleBrushes = CreateParticleBrushes();

    private readonly Stopwatch elapsed = new();
    private readonly DispatcherTimer frameTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(33)
    };
    private readonly TranslateTransform gradientShift = new();
    private readonly RectangleGeometry roundedClip = new(Rect.Empty, CornerRadius, CornerRadius);
    private readonly LinearGradientBrush gradient = new()
    {
        StartPoint = new Point(0, 0.5),
        EndPoint = new Point(GradientWidth, 0.5),
        SpreadMethod = GradientSpreadMethod.Reflect,
        GradientStops =
        [
            new GradientStop(Color.FromRgb(37, 99, 235), 0),
            new GradientStop(Color.FromRgb(79, 70, 229), 0.44),
            new GradientStop(Color.FromRgb(165, 180, 252), 0.82),
            new GradientStop(Color.FromRgb(86, 79, 227), 1)
        ]
    };
    private readonly Particle[] particles = CreateParticles();

    public SpotlightDockBackground()
    {
        gradient.RelativeTransform = gradientShift;
        frameTimer.Tick += (_, _) => InvalidateVisual();
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemParametersChanged;
            UpdateAnimation();
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemParametersChanged;
            frameTimer.Stop();
            elapsed.Stop();
        };
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private void SystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        if (IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation)
        {
            elapsed.Start();
            frameTimer.Start();
        }
        else
        {
            frameTimer.Stop();
            elapsed.Stop();
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = RenderSize.Width;
        var height = RenderSize.Height;
        if (width <= 0 || height <= 0)
            return;

        var time = elapsed.Elapsed.TotalSeconds;
        var bounds = new Rect(0, 0, width, height);
        roundedClip.Rect = bounds;
        // A reflected gradient repeats after traveling twice its width.
        gradientShift.X = -0.12 + 2 * GradientWidth * (time % GradientPeriodSeconds) / GradientPeriodSeconds;
        drawingContext.PushClip(roundedClip);
        drawingContext.DrawRectangle(gradient, null, bounds);

        foreach (var particle in particles)
        {
            var x = (particle.X * width + time * particle.Speed) % width;
            var wave = Math.Sin(time * 1.3 + particle.Phase);
            var y = particle.Y * height + 3 * wave;
            var edgeFade = Math.Clamp(Math.Min(x, width - x) / 18, 0, 1);
            var opacity = particle.Opacity * (0.76 + 0.24 * wave) * edgeFade;
            var brush = ParticleBrushes[(int)Math.Round(opacity * OpacitySteps)];
            drawingContext.DrawRectangle(brush, null, new Rect(x, y, particle.Size, particle.Size));
        }

        drawingContext.Pop();
    }

    private static Particle[] CreateParticles()
    {
        var random = new Random(41);
        var particles = new Particle[48];
        for (var i = 0; i < particles.Length; i++)
        {
            var size = 1.4 + 2.8 * random.NextDouble();
            particles[i] = new Particle(random.NextDouble(), 0.12 + 0.72 * random.NextDouble(),
                size, 8 + 5 * size, random.NextDouble() * Math.Tau, 0.26 + 0.42 * random.NextDouble());
        }
        return particles;
    }

    private static SolidColorBrush[] CreateParticleBrushes()
    {
        var brushes = new SolidColorBrush[OpacitySteps + 1];
        for (var i = 0; i < brushes.Length; i++)
        {
            var brush = new SolidColorBrush(Color.FromArgb((byte)(255 * i / OpacitySteps), 255, 255, 255));
            brush.Freeze();
            brushes[i] = brush;
        }
        return brushes;
    }

    private readonly record struct Particle(double X, double Y, double Size, double Speed, double Phase, double Opacity);
}
