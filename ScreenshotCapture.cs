using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopSearch;

internal sealed class CapturedScreen
{
    public BitmapSource Bitmap { get; }
    public int VirtualLeft { get; }
    public int VirtualTop { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public byte[] BgraPixels { get; }
    public int Stride { get; }

    private CapturedScreen(BitmapSource bitmap, int left, int top, int width, int height, byte[] pixels, int stride)
    {
        Bitmap = bitmap;
        VirtualLeft = left;
        VirtualTop = top;
        PixelWidth = width;
        PixelHeight = height;
        BgraPixels = pixels;
        Stride = stride;
    }

    public Color GetPixelColor(int localX, int localY)
    {
        var x = Math.Clamp(localX, 0, PixelWidth - 1);
        var y = Math.Clamp(localY, 0, PixelHeight - 1);
        var offset = y * Stride + x * 4;
        if (offset + 2 >= BgraPixels.Length)
            return Colors.Black;
        return Color.FromRgb(BgraPixels[offset + 2], BgraPixels[offset + 1], BgraPixels[offset]);
    }

    // 快速 2 遍可分离滑动窗口盒式模糊（平滑近似高斯模糊，O(W×H) 与半径无关）
    public BitmapSource? CreateGaussianBlurredCrop(int pxX, int pxY, int pxW, int pxH, int radiusPx)
    {
        if (PixelWidth <= 0 || PixelHeight <= 0)
            return null;
        var x0 = Math.Clamp(pxX, 0, PixelWidth - 1);
        var y0 = Math.Clamp(pxY, 0, PixelHeight - 1);
        var w = Math.Clamp(pxW, 1, PixelWidth - x0);
        var h = Math.Clamp(pxH, 1, PixelHeight - y0);
        var r = Math.Clamp(radiusPx, 2, 28);

        var bufA = new byte[w * h * 4];
        var bufB = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var srcOff = (y0 + y) * Stride + x0 * 4;
            Buffer.BlockCopy(BgraPixels, srcOff, bufA, y * w * 4, w * 4);
        }

        for (var pass = 0; pass < 2; pass++)
        {
            BoxBlurHorizontal(bufA, bufB, w, h, r);
            BoxBlurVertical(bufB, bufA, w, h, r);
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bufA, w * 4);
        bmp.Freeze();
        return bmp;
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int r)
    {
        var div = r * 2 + 1;
        for (var y = 0; y < h; y++)
        {
            var rowOff = y * w * 4;
            int sumB = 0, sumG = 0, sumR = 0;
            for (var k = -r; k <= r; k++)
            {
                var sx = Math.Clamp(k, 0, w - 1);
                var idx = rowOff + sx * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }
            for (var x = 0; x < w; x++)
            {
                var dstIdx = rowOff + x * 4;
                dst[dstIdx] = (byte)(sumB / div);
                dst[dstIdx + 1] = (byte)(sumG / div);
                dst[dstIdx + 2] = (byte)(sumR / div);
                dst[dstIdx + 3] = 255;

                var oldX = Math.Clamp(x - r, 0, w - 1);
                var newX = Math.Clamp(x + r + 1, 0, w - 1);
                var oldIdx = rowOff + oldX * 4;
                var newIdx = rowOff + newX * 4;
                sumB += src[newIdx] - src[oldIdx];
                sumG += src[newIdx + 1] - src[oldIdx + 1];
                sumR += src[newIdx + 2] - src[oldIdx + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int r)
    {
        var div = r * 2 + 1;
        var stride = w * 4;
        for (var x = 0; x < w; x++)
        {
            var colOff = x * 4;
            int sumB = 0, sumG = 0, sumR = 0;
            for (var k = -r; k <= r; k++)
            {
                var sy = Math.Clamp(k, 0, h - 1);
                var idx = sy * stride + colOff;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
            }
            for (var y = 0; y < h; y++)
            {
                var dstIdx = y * stride + colOff;
                dst[dstIdx] = (byte)(sumB / div);
                dst[dstIdx + 1] = (byte)(sumG / div);
                dst[dstIdx + 2] = (byte)(sumR / div);
                dst[dstIdx + 3] = 255;

                var oldY = Math.Clamp(y - r, 0, h - 1);
                var newY = Math.Clamp(y + r + 1, 0, h - 1);
                var oldIdx = oldY * stride + colOff;
                var newIdx = newY * stride + colOff;
                sumB += src[newIdx] - src[oldIdx];
                sumG += src[newIdx + 1] - src[oldIdx + 1];
                sumR += src[newIdx + 2] - src[oldIdx + 2];
            }
        }
    }

    public static CapturedScreen CaptureVirtualScreen()
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var oldBitmap = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldBitmap = SelectObject(memDc, hBitmap);
            BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SrcCopy | CaptureBlt);

            var bitmap = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var formatted = bitmap.Format == PixelFormats.Bgra32
                ? bitmap
                : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            formatted.Freeze();

            var stride = width * 4;
            var pixels = new byte[stride * height];
            formatted.CopyPixels(pixels, stride, 0);
            return new CapturedScreen(formatted, left, top, width, height, pixels, stride);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
                SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SrcCopy = 0x00CC0020;
    private const int CaptureBlt = 0x40000000;

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);
}

internal readonly record struct SmartRegionHit(string Label, Rect PixelBounds);

internal sealed class SmartRegionDetector
{
    private sealed record WindowEntry(string Title, Rect Bounds, List<Rect> ChildRegions);

    private readonly List<WindowEntry> windows = [];

    private SmartRegionDetector() { }

    public static SmartRegionDetector CaptureSnapshot(params IntPtr[] excludeWindows)
    {
        var excluded = new HashSet<IntPtr>(excludeWindows.Where(h => h != IntPtr.Zero));
        var detector = new SmartRegionDetector();
        var shell = GetShellWindow();

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == shell || excluded.Contains(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;
            var exStyle = GetWindowLong(hwnd, -20);
            if ((exStyle & 0x80) != 0) // WS_EX_TOOLWINDOW
                return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (DwmGetWindowAttribute(hwnd, 9, out NativeRect rect, Marshal.SizeOf<NativeRect>()) != 0 &&
                !GetWindowRect(hwnd, out rect))
                return true;

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w < 40 || h < 30)
                return true;

            var sb = new StringBuilder(128);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (title.Length == 0)
                return true;

            var winRect = new Rect(rect.Left, rect.Top, w, h);
            var children = new List<Rect>();
            EnumChildWindows(hwnd, (child, _) =>
            {
                if (!IsWindowVisible(child) || !GetWindowRect(child, out var cr))
                    return true;
                var childRect = Rect.Intersect(winRect, new Rect(cr.Left, cr.Top, Math.Max(0, cr.Right - cr.Left), Math.Max(0, cr.Bottom - cr.Top)));
                if (childRect.IsEmpty || childRect.Width < 28 || childRect.Height < 24)
                    return true;
                // 跳过几乎等于父窗口本身的子容器，只保留真正有区分度的内部区域/面板
                if (Math.Abs(childRect.Width - winRect.Width) < 12 && Math.Abs(childRect.Height - winRect.Height) < 12)
                    return true;
                children.Add(childRect);
                return children.Count < 80;
            }, IntPtr.Zero);

            // 子区域按面积从小到大排，优先命中鼠标下最精细的面板/控件区域
            children.Sort((a, b) => (a.Width * a.Height).CompareTo(b.Width * b.Height));
            detector.windows.Add(new WindowEntry(title, winRect, children));
            return detector.windows.Count < 48;
        }, IntPtr.Zero);

        return detector;
    }

    public SmartRegionHit? HitTest(Point screenPixelPoint, bool preferWholeWindow = false)
    {
        foreach (var win in windows)
        {
            if (!win.Bounds.Contains(screenPixelPoint))
                continue;
            if (!preferWholeWindow)
            {
                foreach (var child in win.ChildRegions)
                {
                    if (child.Contains(screenPixelPoint))
                        return new SmartRegionHit($"{win.Title} · 区域", child);
                }
            }
            return new SmartRegionHit(win.Title, win.Bounds);
        }
        return null;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);
}

internal enum ScreenshotTool
{
    Select,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Highlighter,
    Mosaic,
    Step,
    Text
}

internal enum AnnotationHandle
{
    None,
    Move,
    Start,
    End,
    NW,
    NE,
    SE,
    SW
}

internal sealed class ScreenshotAnnotation
{
    private static readonly Color SelectionAccent = Color.FromRgb(0x4F, 0x8E, 0xF7);

    public ScreenshotTool Tool { get; init; }
    public Color Color { get; set; }
    public double Thickness { get; set; }
    public Point Start { get; set; }
    public Point End { get; set; }
    public List<Point> Points { get; } = [];
    public int StepNumber { get; init; }
    public string Text { get; set; } = "";
    public double FontSize { get; set; } = 16;
    public double MaxWidth { get; set; }
    public bool IsGaussianBlur { get; set; }

    public ScreenshotAnnotation Clone()
    {
        var copy = new ScreenshotAnnotation
        {
            Tool = Tool,
            Color = Color,
            Thickness = Thickness,
            Start = Start,
            End = End,
            StepNumber = StepNumber,
            Text = Text,
            FontSize = FontSize,
            MaxWidth = MaxWidth,
            IsGaussianBlur = IsGaussianBlur
        };
        if (Points.Count > 0)
            copy.Points.AddRange(Points);
        return copy;
    }

    public Rect GetBounds()
    {
        switch (Tool)
        {
            case ScreenshotTool.Rectangle:
            case ScreenshotTool.Ellipse:
            case ScreenshotTool.Arrow:
                return new Rect(
                    Math.Min(Start.X, End.X),
                    Math.Min(Start.Y, End.Y),
                    Math.Abs(End.X - Start.X),
                    Math.Abs(End.Y - Start.Y));
            case ScreenshotTool.Step:
            {
                var r = Math.Clamp(11 + Thickness * 1.1, 12, 18);
                return new Rect(Start.X - r, Start.Y - r, r * 2, r * 2);
            }
            case ScreenshotTool.Text:
            {
                if (string.IsNullOrWhiteSpace(Text))
                    return new Rect(Start.X, Start.Y, 24, Math.Max(18, FontSize * 1.3));
                var ft = new FormattedText(
                    Text,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
                        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    FontSize,
                    Brushes.White,
                    1.0);
                if (MaxWidth > 0)
                    ft.MaxTextWidth = MaxWidth;
                return new Rect(Start.X, Start.Y, Math.Max(16, ft.Width), Math.Max(16, ft.Height));
            }
            case ScreenshotTool.Pen:
            case ScreenshotTool.Highlighter:
            case ScreenshotTool.Mosaic:
            {
                if (Points.Count == 0)
                    return Rect.Empty;
                double minX = Points[0].X, maxX = Points[0].X, minY = Points[0].Y, maxY = Points[0].Y;
                for (var i = 1; i < Points.Count; i++)
                {
                    var pt = Points[i];
                    if (pt.X < minX) minX = pt.X;
                    if (pt.X > maxX) maxX = pt.X;
                    if (pt.Y < minY) minY = pt.Y;
                    if (pt.Y > maxY) maxY = pt.Y;
                }
                var pad = Tool == ScreenshotTool.Mosaic
                    ? Math.Max(8.0, Thickness * 2.5)
                    : Tool == ScreenshotTool.Highlighter
                        ? Math.Max(5.0, Thickness * 1.6)
                        : Math.Max(2.0, Thickness * 0.5);
                return new Rect(minX - pad, minY - pad, (maxX - minX) + pad * 2, (maxY - minY) + pad * 2);
            }
            default:
                return Rect.Empty;
        }
    }

    public AnnotationHandle HitTestHandle(Point dipPos)
    {
        const double hitR = 10.0;
        static bool Near(Point a, Point b, double r) => Math.Abs(a.X - b.X) <= r && Math.Abs(a.Y - b.Y) <= r;

        if (Tool == ScreenshotTool.Arrow)
        {
            if (Near(dipPos, End, hitR)) return AnnotationHandle.End;
            if (Near(dipPos, Start, hitR)) return AnnotationHandle.Start;
            return AnnotationHandle.None;
        }

        if (Tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse)
        {
            var r = GetBounds();
            if (Near(dipPos, new Point(r.Left, r.Top), hitR)) return AnnotationHandle.NW;
            if (Near(dipPos, new Point(r.Right, r.Top), hitR)) return AnnotationHandle.NE;
            if (Near(dipPos, new Point(r.Right, r.Bottom), hitR)) return AnnotationHandle.SE;
            if (Near(dipPos, new Point(r.Left, r.Bottom), hitR)) return AnnotationHandle.SW;
        }

        return AnnotationHandle.None;
    }

    public bool HitTestBody(Point dipPos)
    {
        switch (Tool)
        {
            case ScreenshotTool.Rectangle:
            {
                var r = GetBounds();
                var tol = Math.Max(9.0, Thickness * 0.5 + 6.0);
                var outer = new Rect(r.Left - tol, r.Top - tol, r.Width + tol * 2, r.Height + tol * 2);
                if (!outer.Contains(dipPos))
                    return false;
                if (r.Width <= 28 || r.Height <= 28)
                    return true;
                var inner = new Rect(r.Left + tol, r.Top + tol, Math.Max(0, r.Width - tol * 2), Math.Max(0, r.Height - tol * 2));
                return !inner.Contains(dipPos);
            }
            case ScreenshotTool.Ellipse:
            {
                var r = GetBounds();
                var tol = Math.Max(9.0, Thickness * 0.5 + 6.0);
                var rx = r.Width * 0.5;
                var ry = r.Height * 0.5;
                var cx = r.Left + rx;
                var cy = r.Top + ry;
                var dx = dipPos.X - cx;
                var dy = dipPos.Y - cy;
                var outerRx = rx + tol;
                var outerRy = ry + tol;
                if (outerRx <= 0 || outerRy <= 0)
                    return false;
                var outerNorm = (dx * dx) / (outerRx * outerRx) + (dy * dy) / (outerRy * outerRy);
                if (outerNorm > 1.0)
                    return false;
                if (rx <= 14 || ry <= 14)
                    return true;
                var innerRx = Math.Max(1.0, rx - tol);
                var innerRy = Math.Max(1.0, ry - tol);
                var innerNorm = (dx * dx) / (innerRx * innerRx) + (dy * dy) / (innerRy * innerRy);
                return innerNorm >= 1.0;
            }
            case ScreenshotTool.Arrow:
            {
                var tol = Math.Max(10.0, Thickness * 0.5 + 7.0);
                return DistanceToSegment(dipPos, Start, End) <= tol;
            }
            case ScreenshotTool.Step:
            {
                var radius = Math.Clamp(11 + Thickness * 1.1, 12, 18);
                return (dipPos - Start).Length <= radius + 6.0;
            }
            case ScreenshotTool.Text:
            {
                var r = GetBounds();
                var outer = new Rect(r.Left - 6, r.Top - 6, r.Width + 12, r.Height + 12);
                return outer.Contains(dipPos);
            }
            case ScreenshotTool.Pen:
            case ScreenshotTool.Highlighter:
            case ScreenshotTool.Mosaic:
            {
                if (Points.Count == 0)
                    return false;
                var tol = Tool == ScreenshotTool.Mosaic
                    ? Math.Max(12.0, Thickness * 3.0)
                    : Tool == ScreenshotTool.Highlighter
                        ? Math.Max(10.0, Thickness * 1.8)
                        : Math.Max(9.0, Thickness * 0.5 + 6.0);
                if (Points.Count == 1)
                    return (dipPos - Points[0]).Length <= tol;
                for (var i = 1; i < Points.Count; i++)
                {
                    if (DistanceToSegment(dipPos, Points[i - 1], Points[i]) <= tol)
                        return true;
                }
                return false;
            }
            default:
                return false;
        }
    }

    public void Translate(Vector delta, Rect clipRect)
    {
        var bounds = GetBounds();
        if (bounds.IsEmpty)
            return;

        double dx = delta.X;
        double dy = delta.Y;
        if (!clipRect.IsEmpty && clipRect.Width > 0 && clipRect.Height > 0)
        {
            var minDx = clipRect.Left - bounds.Left;
            var maxDx = clipRect.Right - bounds.Right;
            dx = minDx <= maxDx
                ? Math.Clamp(delta.X, minDx, maxDx)
                : Math.Clamp(delta.X, maxDx, minDx);

            var minDy = clipRect.Top - bounds.Top;
            var maxDy = clipRect.Bottom - bounds.Bottom;
            dy = minDy <= maxDy
                ? Math.Clamp(delta.Y, minDy, maxDy)
                : Math.Clamp(delta.Y, maxDy, minDy);
        }

        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001)
            return;

        Start = new Point(Start.X + dx, Start.Y + dy);
        End = new Point(End.X + dx, End.Y + dy);
        for (var i = 0; i < Points.Count; i++)
            Points[i] = new Point(Points[i].X + dx, Points[i].Y + dy);
    }

    public void PrepareCornerDrag(AnnotationHandle handle)
    {
        if (Tool is not (ScreenshotTool.Rectangle or ScreenshotTool.Ellipse))
            return;
        var r = GetBounds();
        (Start, End) = handle switch
        {
            AnnotationHandle.NW => (new Point(r.Right, r.Bottom), new Point(r.Left, r.Top)),
            AnnotationHandle.NE => (new Point(r.Left, r.Bottom), new Point(r.Right, r.Top)),
            AnnotationHandle.SE => (new Point(r.Left, r.Top), new Point(r.Right, r.Bottom)),
            AnnotationHandle.SW => (new Point(r.Right, r.Top), new Point(r.Left, r.Bottom)),
            _ => (Start, End)
        };
    }

    public void ApplyHandleDrag(AnnotationHandle handle, Point dipPos, Rect clipRect, bool shiftHeld)
    {
        var clamped = (!clipRect.IsEmpty && clipRect.Width > 0 && clipRect.Height > 0)
            ? new Point(
                Math.Clamp(dipPos.X, clipRect.Left, clipRect.Right),
                Math.Clamp(dipPos.Y, clipRect.Top, clipRect.Bottom))
            : dipPos;

        if (Tool == ScreenshotTool.Arrow)
        {
            if (handle == AnnotationHandle.Start)
            {
                Start = shiftHeld ? SnapAngle45(End, clamped) : clamped;
            }
            else if (handle == AnnotationHandle.End)
            {
                End = shiftHeld ? SnapAngle45(Start, clamped) : clamped;
            }
            return;
        }

        if (Tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse &&
            handle is AnnotationHandle.NW or AnnotationHandle.NE or AnnotationHandle.SE or AnnotationHandle.SW)
        {
            if (shiftHeld)
            {
                var dx = clamped.X - Start.X;
                var dy = clamped.Y - Start.Y;
                var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                var nx = Start.X + (dx >= 0 ? side : -side);
                var ny = Start.Y + (dy >= 0 ? side : -side);
                End = (!clipRect.IsEmpty && clipRect.Width > 0 && clipRect.Height > 0)
                    ? new Point(
                        Math.Clamp(nx, clipRect.Left, clipRect.Right),
                        Math.Clamp(ny, clipRect.Top, clipRect.Bottom))
                    : new Point(nx, ny);
            }
            else
            {
                End = clamped;
            }
        }
    }

    // 仅在屏幕预览层绘制选中态虚线框与圆点控制柄，不会出现在最终导出/钉图/保存的位图中。
    public void RenderSelectionAdorner(DrawingContext dc)
    {
        var accentBrush = new SolidColorBrush(SelectionAccent);
        accentBrush.Freeze();
        var dashPen = new Pen(accentBrush, 1.25)
        {
            DashStyle = new DashStyle([4, 3], 0)
        };
        dashPen.Freeze();
        var handlePen = new Pen(accentBrush, 1.8);
        handlePen.Freeze();

        void DrawHandle(Point pt)
        {
            dc.DrawEllipse(Brushes.White, handlePen, pt, 4.8, 4.8);
        }

        if (Tool == ScreenshotTool.Arrow)
        {
            DrawHandle(Start);
            DrawHandle(End);
            return;
        }

        var bounds = GetBounds();
        if (bounds.IsEmpty)
            return;

        if (Tool is ScreenshotTool.Rectangle or ScreenshotTool.Ellipse)
        {
            var padRect = new Rect(bounds.Left - 3, bounds.Top - 3, bounds.Width + 6, bounds.Height + 6);
            dc.DrawRectangle(null, dashPen, padRect);
            DrawHandle(new Point(bounds.Left, bounds.Top));
            DrawHandle(new Point(bounds.Right, bounds.Top));
            DrawHandle(new Point(bounds.Right, bounds.Bottom));
            DrawHandle(new Point(bounds.Left, bounds.Bottom));
            return;
        }

        var box = new Rect(bounds.Left - 4, bounds.Top - 4, bounds.Width + 8, bounds.Height + 8);
        dc.DrawRoundedRectangle(null, dashPen, box, 4, 4);
    }

    private static Point SnapAngle45(Point anchor, Point target)
    {
        var dx = target.X - anchor.X;
        var dy = target.Y - anchor.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1)
            return target;
        var angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
        return new Point(anchor.X + Math.Cos(angle) * len, anchor.Y + Math.Sin(angle) * len);
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        var lenSq = ab.X * ab.X + ab.Y * ab.Y;
        if (lenSq < 0.0001)
            return (p - a).Length;
        var t = Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / lenSq, 0.0, 1.0);
        var proj = new Point(a.X + ab.X * t, a.Y + ab.Y * t);
        return (p - proj).Length;
    }

    // 所有坐标均为相对于全屏蒙层的 WPF DIP 坐标；导出时减去 originDip 并按 (scaleX, scaleY) 映射到物理像素。
    public void Render(DrawingContext dc, Point originDip, double scaleX, double scaleY, CapturedScreen? screen,
        double dipToPxX, double dipToPxY)
    {
        Point Map(Point dip) => new((dip.X - originDip.X) * scaleX, (dip.Y - originDip.Y) * scaleY);
        var scale = (scaleX + scaleY) * 0.5;
        var brush = new SolidColorBrush(Color);
        brush.Freeze();
        var pen = new Pen(brush, Math.Max(1, Thickness * scale))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        switch (Tool)
        {
            case ScreenshotTool.Rectangle:
            {
                var p1 = Map(Start);
                var p2 = Map(End);
                var rect = new Rect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y),
                    Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y));
                if (rect.Width >= 1 && rect.Height >= 1)
                    dc.DrawRoundedRectangle(null, pen, rect, 3 * scale, 3 * scale);
                break;
            }
            case ScreenshotTool.Ellipse:
            {
                var p1 = Map(Start);
                var p2 = Map(End);
                var center = new Point((p1.X + p2.X) * 0.5, (p1.Y + p2.Y) * 0.5);
                var rx = Math.Abs(p2.X - p1.X) * 0.5;
                var ry = Math.Abs(p2.Y - p1.Y) * 0.5;
                if (rx >= 1 && ry >= 1)
                    dc.DrawEllipse(null, pen, center, rx, ry);
                break;
            }
            case ScreenshotTool.Arrow:
            {
                var p1 = Map(Start);
                var p2 = Map(End);
                var vec = p2 - p1;
                var len = vec.Length;
                if (len < 2)
                    break;
                var unit = vec / len;
                var perp = new Vector(-unit.Y, unit.X);
                var headLen = Math.Min(Math.Max(Thickness * 4.2 * scale, 10 * scale), Math.Min(len * 0.75, 28 * scale));
                var headHalfW = headLen * 0.45;
                var shaftEnd = p2 - unit * (headLen * 0.65);
                dc.DrawLine(pen, p1, shaftEnd);

                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(p2, isFilled: true, isClosed: true);
                    ctx.LineTo(p2 - unit * headLen + perp * headHalfW, true, false);
                    ctx.LineTo(p2 - unit * headLen - perp * headHalfW, true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(brush, null, geo);
                break;
            }
            case ScreenshotTool.Pen:
            case ScreenshotTool.Highlighter:
            {
                if (Points.Count < 2)
                    break;
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(Map(Points[0]), isFilled: false, isClosed: false);
                    for (var i = 1; i < Points.Count; i++)
                        ctx.LineTo(Map(Points[i]), true, true);
                }
                geo.Freeze();
                if (Tool == ScreenshotTool.Highlighter)
                {
                    var hlBrush = new SolidColorBrush(Color.FromArgb(105, Color.R, Color.G, Color.B));
                    hlBrush.Freeze();
                    var hlPen = new Pen(hlBrush, Math.Max(8, Thickness * 3.4 * scale))
                    {
                        StartLineCap = PenLineCap.Flat,
                        EndLineCap = PenLineCap.Flat,
                        LineJoin = PenLineJoin.Round
                    };
                    hlPen.Freeze();
                    dc.DrawGeometry(null, hlPen, geo);
                }
                else
                {
                    dc.DrawGeometry(null, pen, geo);
                }
                break;
            }
            case ScreenshotTool.Mosaic:
            {
                if (Points.Count == 0 || screen is null)
                    break;
                var radiusDip = Math.Max(8.0, Thickness * 3.0);

                if (IsGaussianBlur)
                {
                    var boundsDip = GetBounds();
                    if (boundsDip.IsEmpty)
                        break;
                    var padDip = radiusDip + 6.0;
                    var cropDip = new Rect(
                        Math.Max(0, boundsDip.Left - padDip),
                        Math.Max(0, boundsDip.Top - padDip),
                        boundsDip.Width + padDip * 2,
                        boundsDip.Height + padDip * 2);
                    var pxX = (int)Math.Floor(cropDip.Left * dipToPxX);
                    var pxY = (int)Math.Floor(cropDip.Top * dipToPxY);
                    var pxW = Math.Max(1, (int)Math.Ceiling(cropDip.Width * dipToPxX));
                    var pxH = Math.Max(1, (int)Math.Ceiling(cropDip.Height * dipToPxY));
                    var blurRadiusPx = (int)Math.Round(Math.Max(6.0, Thickness * 2.4 * ((dipToPxX + dipToPxY) * 0.5)));

                    var blurred = screen.CreateGaussianBlurredCrop(pxX, pxY, pxW, pxH, blurRadiusPx);
                    if (blurred is null)
                        break;

                    Geometry clipGeo;
                    if (Points.Count == 1)
                    {
                        clipGeo = new EllipseGeometry(Map(Points[0]), radiusDip * scaleX, radiusDip * scaleY);
                    }
                    else
                    {
                        var strokePath = new StreamGeometry();
                        using (var ctx = strokePath.Open())
                        {
                            ctx.BeginFigure(Map(Points[0]), isFilled: false, isClosed: false);
                            for (var i = 1; i < Points.Count; i++)
                                ctx.LineTo(Map(Points[i]), true, true);
                        }
                        strokePath.Freeze();
                        var widenPen = new Pen(Brushes.Black, Math.Max(12, radiusDip * 2 * scale))
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round
                        };
                        widenPen.Freeze();
                        clipGeo = strokePath.GetWidenedPathGeometry(widenPen);
                    }
                    clipGeo.Freeze();

                    var clampedPxX = Math.Clamp(pxX, 0, screen.PixelWidth - 1);
                    var clampedPxY = Math.Clamp(pxY, 0, screen.PixelHeight - 1);
                    var actualCropDipLeft = clampedPxX / dipToPxX;
                    var actualCropDipTop = clampedPxY / dipToPxY;
                    var actualCropDipW = blurred.PixelWidth / dipToPxX;
                    var actualCropDipH = blurred.PixelHeight / dipToPxY;
                    var dstTl = Map(new Point(actualCropDipLeft, actualCropDipTop));
                    var dstBr = Map(new Point(actualCropDipLeft + actualCropDipW, actualCropDipTop + actualCropDipH));

                    dc.PushClip(clipGeo);
                    dc.DrawImage(blurred, new Rect(dstTl, dstBr));
                    dc.Pop();
                    break;
                }

                var blockDip = Math.Max(8.0, Thickness * 2.6);
                var drawnCells = new HashSet<(int Cx, int Cy)>();

                void Stamp(Point dipPt)
                {
                    var minCx = (int)Math.Floor((dipPt.X - radiusDip) / blockDip);
                    var maxCx = (int)Math.Floor((dipPt.X + radiusDip) / blockDip);
                    var minCy = (int)Math.Floor((dipPt.Y - radiusDip) / blockDip);
                    var maxCy = (int)Math.Floor((dipPt.Y + radiusDip) / blockDip);
                    for (var cy = minCy; cy <= maxCy; cy++)
                    {
                        for (var cx = minCx; cx <= maxCx; cx++)
                        {
                            if (!drawnCells.Add((cx, cy)))
                                continue;
                            var cellDipX = cx * blockDip;
                            var cellDipY = cy * blockDip;
                            var samplePx = (int)Math.Round((cellDipX + blockDip * 0.5) * dipToPxX);
                            var samplePy = (int)Math.Round((cellDipY + blockDip * 0.5) * dipToPxY);
                            var color = screen.GetPixelColor(samplePx, samplePy);
                            var cellBrush = new SolidColorBrush(color);
                            cellBrush.Freeze();
                            var tl = Map(new Point(cellDipX, cellDipY));
                            dc.DrawRectangle(cellBrush, null, new Rect(tl.X, tl.Y, blockDip * scaleX + 0.5, blockDip * scaleY + 0.5));
                        }
                    }
                }

                Stamp(Points[0]);
                for (var i = 1; i < Points.Count; i++)
                {
                    var a = Points[i - 1];
                    var b = Points[i];
                    var dist = (b - a).Length;
                    var steps = Math.Max(1, (int)Math.Ceiling(dist / (blockDip * 0.6)));
                    for (var s = 1; s <= steps; s++)
                    {
                        var t = s / (double)steps;
                        Stamp(new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                    }
                }
                break;
            }
            case ScreenshotTool.Step:
            {
                var center = Map(Start);
                var radius = Math.Clamp(11 + Thickness * 1.1, 12, 18) * scale;
                var borderPen = new Pen(Brushes.White, 1.8 * scale);
                borderPen.Freeze();
                dc.DrawEllipse(brush, borderPen, center, radius, radius);

                var label = new FormattedText(
                    StepNumber.ToString(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
                        FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                    radius * 1.15,
                    Brushes.White,
                    1.0);
                dc.DrawText(label, new Point(center.X - label.Width * 0.5, center.Y - label.Height * 0.5));
                break;
            }
            case ScreenshotTool.Text:
            {
                if (string.IsNullOrWhiteSpace(Text))
                    break;
                var pos = Map(Start);
                var formatted = new FormattedText(
                    Text,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
                        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    FontSize * scale,
                    brush,
                    1.0);
                // 柔和描边阴影提升任意背景下的可读性
                var shadow = new FormattedText(
                    Text,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
                        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    FontSize * scale,
                    new SolidColorBrush(Color.FromArgb(145, 0, 0, 0)),
                    1.0);
                if (MaxWidth > 0)
                {
                    formatted.MaxTextWidth = MaxWidth * scale;
                    shadow.MaxTextWidth = MaxWidth * scale;
                }
                dc.DrawText(shadow, new Point(pos.X + 1 * scale, pos.Y + 1 * scale));
                dc.DrawText(formatted, pos);
                break;
            }
        }
    }
}
