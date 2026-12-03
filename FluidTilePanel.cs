using System.Windows;
using System.Windows.Controls;

namespace DesktopSearch;

public sealed class FluidTilePanel : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(
        nameof(MinItemWidth), typeof(double), typeof(FluidTilePanel),
        new FrameworkPropertyMetadata(150d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(FluidTilePanel),
        new FrameworkPropertyMetadata(120d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(FluidTilePanel),
        new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Max(MinItemWidth, 600)
            : availableSize.Width;
        var (columns, itemWidth) = LayoutColumns(width);
        var slot = new Size(itemWidth, ItemHeight);
        foreach (UIElement child in InternalChildren)
            child.Measure(slot);

        var count = InternalChildren.Count;
        var rows = count == 0 ? 0 : (count + columns - 1) / columns;
        var height = rows == 0 ? 0 : rows * ItemHeight + (rows - 1) * Spacing;
        return new Size(double.IsInfinity(availableSize.Width) ? columns * itemWidth + (columns - 1) * Spacing : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columns, itemWidth) = LayoutColumns(finalSize.Width);
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var col = i % columns;
            var row = i / columns;
            var x = col * (itemWidth + Spacing);
            var y = row * (ItemHeight + Spacing);
            InternalChildren[i].Arrange(new Rect(x, y, itemWidth, ItemHeight));
        }
        return finalSize;
    }

    private (int Columns, double ItemWidth) LayoutColumns(double totalWidth)
    {
        var min = Math.Max(40, MinItemWidth);
        var gap = Math.Max(0, Spacing);
        var columns = Math.Max(1, (int)Math.Floor((totalWidth + gap) / (min + gap)));
        var itemWidth = Math.Max(min, (totalWidth - gap * (columns - 1)) / columns);
        return (columns, itemWidth);
    }
}
