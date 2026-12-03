using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;

namespace DesktopSearch;

public sealed class SvgIcon : FrameworkElement
{
    private static readonly Lazy<IReadOnlyDictionary<string, Geometry[]>> Icons = new(LoadIcons);

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SvgIcon),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(SvgIcon), new FrameworkPropertyMetadata(Brushes.Black,
            FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(
        nameof(Filled), typeof(bool), typeof(SvgIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public bool Filled
    {
        get => (bool)GetValue(FilledProperty);
        set => SetValue(FilledProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (!Icons.Value.TryGetValue(Glyph, out var paths))
            return;

        const double viewBox = 24;
        var scale = Math.Min(ActualWidth, ActualHeight) / viewBox;
        if (scale <= 0)
            return;

        var placement = new Matrix(scale, 0, 0, scale,
            (ActualWidth - viewBox * scale) / 2, (ActualHeight - viewBox * scale) / 2);
        drawingContext.PushTransform(new MatrixTransform(placement));
        var pen = new Pen(Foreground, 1.7)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        foreach (var path in paths)
            drawingContext.DrawGeometry(Filled ? Foreground : null, pen, path);
        drawingContext.Pop();
    }

    private static IReadOnlyDictionary<string, Geometry[]> LoadIcons()
    {
        var assembly = typeof(SvgIcon).Assembly.GetName().Name;
        var uri = new Uri($"/{assembly};component/Assets/NavigationIcons.svg", UriKind.Relative);
        using var svg = Application.GetResourceStream(uri)!.Stream;
        XNamespace ns = "http://www.w3.org/2000/svg";
        return XElement.Load(svg).Elements(ns + "symbol").ToDictionary(
            symbol => (string)symbol.Attribute("id")!,
            symbol => symbol.Elements(ns + "path").Select(element =>
            {
                var path = Geometry.Parse((string)element.Attribute("d")!);
                path.Freeze();
                return path;
            }).ToArray());
    }
}
