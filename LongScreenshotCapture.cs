using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace DesktopSearch;

// 滚动长截图自动拼接引擎：
// - 在选区外缘显示不挡交互的蓝色边框与轻量控制胶囊
// - 自动发送平滑滚轮事件 -> BitBlt 抓帧 -> 忽略右侧滚动条计算行签名重叠偏移 -> 无缝拼接为高清长图
// - 滚到底部自动停止，或随时点击「完成并复制」/ 按 Esc 结束
internal sealed class LongScreenshotSession
{
    private const int MaxStitchedHeight = 14_000;
    private const int MaxSteps = 45;

    private readonly Int32Rect regionPx;
    private readonly Rect regionDip;
    private readonly Action<BitmapSource> onCompleted;
    private readonly Action<string>? notify;

    private Window? frameWindow;
    private Window? controlWindow;
    private TextBlock? statusLabel;
    private CancellationTokenSource? cts;
    private bool finishRequested;

    internal static void Start(Int32Rect regionPx, Rect regionDip, Action<BitmapSource> onCompleted, Action<string>? notify = null)
    {
        var session = new LongScreenshotSession(regionPx, regionDip, onCompleted, notify);
        session.Begin();
    }

    private LongScreenshotSession(Int32Rect regionPx, Rect regionDip, Action<BitmapSource> onCompleted, Action<string>? notify)
    {
        this.regionPx = regionPx;
        this.regionDip = regionDip;
        this.onCompleted = onCompleted;
        this.notify = notify;
    }

    private void Begin()
    {
        cts = new CancellationTokenSource();
        CreateOverlayWindows();
        _ = RunLoopAsync(cts.Token);
    }

    private void CreateOverlayWindows()
    {
        // 1. 选区外框（WS_EX_TRANSPARENT 鼠标完全穿透，不影响目标窗口滚轮）
        frameWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            IsHitTestVisible = false,
            Left = regionDip.Left - 3,
            Top = regionDip.Top - 3,
            Width = regionDip.Width + 6,
            Height = regionDip.Height + 6,
            Content = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x07, 0xC1, 0x60)),
                BorderThickness = new Thickness(2.5),
                CornerRadius = new CornerRadius(3)
            }
        };
        frameWindow.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(frameWindow).Handle;
            var style = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, style | 0x20 | 0x80); // WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW
        };
        frameWindow.Show();

        // 2. 选区外侧迷你控制胶囊
        statusLabel = new TextBlock
        {
            Text = "正在自动滚动拼接…",
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 10, 0)
        };
        var doneBtn = BuildPillBtn("完成拼接", Color.FromRgb(0x07, 0xC1, 0x60), Brushes.White, () =>
        {
            finishRequested = true;
            cts?.Cancel();
        });
        var cancelBtn = BuildPillBtn("取消", Color.FromRgb(0xF3, 0xF4, 0xF6), new SolidColorBrush(Color.FromRgb(0x37, 0x41, 0x51)), () =>
        {
            finishRequested = false;
            cts?.Cancel();
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(statusLabel);
        row.Children.Add(doneBtn);
        row.Children.Add(cancelBtn);

        var wa = GetTargetMonitorWorkArea();
        var pillW = 360.0;
        var pillH = 54.0;
        var left = Math.Clamp(regionDip.Left + (regionDip.Width - pillW) * 0.5, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - pillW - 8));
        var top = regionDip.Bottom + 10 + pillH <= wa.Bottom
            ? regionDip.Bottom + 10
            : Math.Max(wa.Top + 8, regionDip.Top - pillH - 10);

        controlWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Left = Math.Round(left),
            Top = Math.Round(top),
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            Content = new Border
            {
                Margin = new Thickness(8),
                Padding = new Thickness(12, 7, 10, 7),
                CornerRadius = new CornerRadius(10),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE5, 0xEC)),
                BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.20 },
                Child = row
            }
        };
        controlWindow.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                finishRequested = false;
                cts?.Cancel();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                finishRequested = true;
                cts?.Cancel();
                e.Handled = true;
            }
        };
        controlWindow.Show();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var w = Math.Max(16, regionPx.Width);
        var h = Math.Max(16, regionPx.Height);
        var stride = w * 4;
        var stitchedRows = new List<byte[]>(h * 4);

        try
        {
            await Task.Delay(200, ct);
            var prev = CaptureRegionBgra(regionPx.X, regionPx.Y, w, h);
            if (prev is null)
            {
                CloseOverlays();
                return;
            }

            AppendRows(stitchedRows, prev, 0, h, stride);
            UpdateStatus(1, w, stitchedRows.Count);

            var scrollX = regionPx.X + (int)(w * 0.45);
            var scrollY = regionPx.Y + (int)(h * 0.5);
            var sameCount = 0;

            for (var step = 1; step < MaxSteps && stitchedRows.Count < MaxStitchedHeight; step++)
            {
                if (ct.IsCancellationRequested)
                    break;

                SetCursorPos(scrollX, scrollY);
                mouse_event(0x0800, 0, 0, unchecked((uint)(-360)), UIntPtr.Zero); // MOUSEEVENTF_WHEEL down 3 notches

                try { await Task.Delay(340, ct); }
                catch (OperationCanceledException) { break; }

                var cur = CaptureRegionBgra(regionPx.X, regionPx.Y, w, h);
                if (cur is null)
                    break;

                if (AreFramesNearlyIdentical(prev, cur, w, h))
                {
                    sameCount++;
                    if (sameCount >= 2)
                    {
                        finishRequested = true;
                        break;
                    }
                    continue;
                }

                sameCount = 0;
                var dy = FindVerticalScrollShift(prev, cur, w, h);
                if (dy <= 4)
                {
                    // 滚动幅度太小或页面动画干扰
                    sameCount++;
                    if (sameCount >= 2)
                    {
                        finishRequested = true;
                        break;
                    }
                    continue;
                }

                var appendFrom = Math.Clamp(h - dy, 0, h - 1);
                var rowsToAdd = Math.Min(h - appendFrom, MaxStitchedHeight - stitchedRows.Count);
                if (rowsToAdd > 0)
                    AppendRows(stitchedRows, cur, appendFrom, rowsToAdd, stride);

                prev = cur;
                UpdateStatus(step + 1, w, stitchedRows.Count);
            }

            if (!ct.IsCancellationRequested)
                finishRequested = true;
        }
        finally
        {
            CloseOverlays();
            cts?.Dispose();
            cts = null;
        }

        if (finishRequested && stitchedRows.Count > 0)
        {
            var bmp = BuildBitmap(stitchedRows, w);
            try { Clipboard.SetImage(bmp); } catch (ExternalException) { }
            onCompleted(bmp);
        }
        else
        {
            notify?.Invoke("已取消滚动长截图。");
        }
    }

    private void UpdateStatus(int screens, int width, int totalHeight)
    {
        controlWindow?.Dispatcher.BeginInvoke(() =>
        {
            if (statusLabel is not null)
                statusLabel.Text = $"长截图拼接中 · 第 {screens} 屏 ({width}×{totalHeight})";
        });
    }

    private void CloseOverlays()
    {
        frameWindow?.Dispatcher.Invoke(() =>
        {
            try { frameWindow.Close(); } catch { }
            frameWindow = null;
        });
        controlWindow?.Dispatcher.Invoke(() =>
        {
            try { controlWindow.Close(); } catch { }
            controlWindow = null;
        });
    }

    private static void AppendRows(List<byte[]> dest, byte[] frame, int startRow, int rowCount, int stride)
    {
        for (var r = 0; r < rowCount; r++)
        {
            var row = new byte[stride];
            Buffer.BlockCopy(frame, (startRow + r) * stride, row, 0, stride);
            dest.Add(row);
        }
    }

    private static BitmapSource BuildBitmap(List<byte[]> rows, int width)
    {
        var height = rows.Count;
        var stride = width * 4;
        var flat = new byte[stride * height];
        for (var y = 0; y < height; y++)
            Buffer.BlockCopy(rows[y], 0, flat, y * stride, stride);
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, flat, stride);
        bmp.Freeze();
        return bmp;
    }

    private static bool AreFramesNearlyIdentical(byte[] a, byte[] b, int w, int h)
    {
        var x0 = (int)(w * 0.08);
        var x1 = Math.Max(x0 + 4, (int)(w * 0.85));
        var y0 = (int)(h * 0.08);
        var y1 = Math.Max(y0 + 4, (int)(h * 0.92));
        long diff = 0;
        var samples = 0;
        var stride = w * 4;
        for (var y = y0; y < y1; y += 6)
        {
            for (var x = x0; x < x1; x += 8)
            {
                var idx = y * stride + x * 4;
                diff += Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2]);
                samples += 3;
            }
        }
        return samples > 0 && (diff / (double)samples) < 1.5;
    }

    // 通过匹配 prev 底部特征带在 cur 中的新位置，精准估算垂直滚动像素偏移 dy
    private static int FindVerticalScrollShift(byte[] prev, byte[] cur, int w, int h)
    {
        var x0 = (int)(w * 0.08);
        var x1 = Math.Max(x0 + 8, (int)(w * 0.84)); // 忽略右侧滚动条
        var bandH = Math.Clamp((int)(h * 0.24), 24, 140);
        var bandStartInPrev = Math.Max(8, h - bandH - 12);
        var stride = w * 4;
        var xStep = Math.Max(4, (x1 - x0) / 48);

        var bestShift = 0;
        var bestScore = double.MaxValue;
        var maxShift = Math.Min(h - 24, bandStartInPrev);

        for (var shift = 8; shift <= maxShift; shift += 2)
        {
            var curStart = bandStartInPrev - shift;
            if (curStart < 0)
                break;

            long sad = 0;
            var count = 0;
            for (var r = 0; r < bandH; r += 3)
            {
                var pRow = (bandStartInPrev + r) * stride;
                var cRow = (curStart + r) * stride;
                for (var x = x0; x < x1; x += xStep)
                {
                    var px = x * 4;
                    sad += Math.Abs(prev[pRow + px] - cur[cRow + px])
                         + Math.Abs(prev[pRow + px + 1] - cur[cRow + px + 1])
                         + Math.Abs(prev[pRow + px + 2] - cur[cRow + px + 2]);
                    count += 3;
                }
            }

            var avg = count > 0 ? sad / (double)count : double.MaxValue;
            if (avg < bestScore)
            {
                bestScore = avg;
                bestShift = shift;
            }
        }

        // 在最佳粗步长附近 ±2px 精搜 1px 精度
        var fineBest = bestShift;
        var fineScore = bestScore;
        for (var shift = Math.Max(4, bestShift - 2); shift <= Math.Min(maxShift, bestShift + 2); shift++)
        {
            var curStart = bandStartInPrev - shift;
            if (curStart < 0) continue;
            long sad = 0;
            var count = 0;
            for (var r = 0; r < bandH; r += 2)
            {
                var pRow = (bandStartInPrev + r) * stride;
                var cRow = (curStart + r) * stride;
                for (var x = x0; x < x1; x += xStep)
                {
                    var px = x * 4;
                    sad += Math.Abs(prev[pRow + px] - cur[cRow + px])
                         + Math.Abs(prev[pRow + px + 1] - cur[cRow + px + 1])
                         + Math.Abs(prev[pRow + px + 2] - cur[cRow + px + 2]);
                    count += 3;
                }
            }
            var avg = count > 0 ? sad / (double)count : double.MaxValue;
            if (avg < fineScore)
            {
                fineScore = avg;
                fineBest = shift;
            }
        }

        return fineScore < 28.0 ? fineBest : Math.Max(40, h / 3);
    }

    private static byte[]? CaptureRegionBgra(int x, int y, int w, int h)
    {
        IntPtr hdcScreen = IntPtr.Zero;
        IntPtr hdcMem = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;
        try
        {
            hdcScreen = GetDC(IntPtr.Zero);
            hdcMem = CreateCompatibleDC(hdcScreen);
            hBitmap = CreateCompatibleBitmap(hdcScreen, w, h);
            hOld = SelectObject(hdcMem, hBitmap);
            BitBlt(hdcMem, 0, 0, w, h, hdcScreen, x, y, 0x00CC0020 | 0x40000000);

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            var buf = new byte[w * h * 4];
            GetDIBits(hdcMem, hBitmap, 0, (uint)h, buf, ref bmi, 0);
            return buf;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
            if (hdcScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    private static Button BuildPillBtn(string text, Color bg, Brush fg, Action onClick)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Content = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            Background = new SolidColorBrush(bg),
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(0)
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        btn.Template = tpl;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Rect GetTargetMonitorWorkArea()
    {
        var centerPt = new NativePoint
        {
            X = regionPx.X + regionPx.Width / 2,
            Y = regionPx.Y + regionPx.Height / 2
        };
        var monitor = MonitorFromPoint(centerPt, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            var scaleX = regionDip.Width > 0 ? regionPx.Width / regionDip.Width : 1.0;
            var scaleY = regionDip.Height > 0 ? regionPx.Height / regionDip.Height : 1.0;
            if (scaleX <= 0) scaleX = 1.0;
            if (scaleY <= 0) scaleY = 1.0;
            return new Rect(
                info.rcWork.Left / scaleX,
                info.rcWork.Top / scaleY,
                (info.rcWork.Right - info.rcWork.Left) / scaleX,
                (info.rcWork.Bottom - info.rcWork.Top) / scaleY);
        }
        return SystemParameters.WorkArea;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
