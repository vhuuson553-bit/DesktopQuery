using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DesktopSearch;

internal static class WindowWheel
{
    public static bool Scroll(ScrollViewer? viewer, int delta)
    {
        if (delta == 0 || viewer is not { IsVisible: true, ScrollableHeight: > 0 })
            return false;

        var lines = SystemParameters.WheelScrollLines;
        if (lines == 0)
            return true;
        const double wheelStep = 120;
        const double lineHeight = 18;
        var step = lines < 0 ? viewer.ViewportHeight : lines * lineHeight;
        var offset = viewer.VerticalOffset - delta / wheelStep * step;
        viewer.ScrollToVerticalOffset(Math.Clamp(offset, 0, viewer.ScrollableHeight));
        return true;
    }

    public static ScrollViewer? InList(ListBox list)
    {
        list.ApplyTemplate();
        return FindViewer(list);
    }

    private static ScrollViewer? FindViewer(DependencyObject visual)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            var child = VisualTreeHelper.GetChild(visual, i);
            if (child is ScrollViewer viewer)
                return viewer;
            if (FindViewer(child) is { } nested)
                return nested;
        }
        return null;
    }
}
