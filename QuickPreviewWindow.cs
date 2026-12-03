using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace DesktopSearch;

// 空格一键快速预览窗（macOS QuickLook 体验）：
// - 支持图片高清缩放预览、代码/Markdown/JSON/日志等文本极速只读查看、PDF/Office/文件夹缩略图与元信息预览
// - 再按 Space 或 Esc 秒关，不等待重型外部软件冷启动
internal sealed class QuickPreviewWindow : Window
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff" };

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf",
        ".cs", ".csproj", ".sln", ".xaml", ".py", ".js", ".ts", ".tsx", ".jsx", ".html", ".htm", ".css",
        ".scss", ".sql", ".sh", ".bat", ".cmd", ".ps1", ".log", ".csv", ".tsv", ".c", ".cpp", ".h",
        ".hpp", ".rs", ".go", ".java", ".kt", ".swift", ".rb", ".php", ".vue", ".gitignore", ".env"
    };

    private static QuickPreviewWindow? activeInstance;

    private readonly string targetPath;
    private readonly ScaleTransform imageScale = new(1, 1);
    private double zoom = 1.0;

    internal static void ToggleForPath(string path, Action<string>? revealInExplorer = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (activeInstance is { IsVisible: true } existing)
        {
            var same = existing.targetPath.Equals(path, StringComparison.OrdinalIgnoreCase);
            existing.Close();
            if (same)
                return;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
            return;

        var win = new QuickPreviewWindow(path, revealInExplorer);
        activeInstance = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(activeInstance, win))
                activeInstance = null;
        };
        win.Show();
        win.Activate();
    }

    private QuickPreviewWindow(string path, Action<string>? revealInExplorer)
    {
        targetPath = path;
        var isDir = Directory.Exists(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
            name = path;
        var ext = isDir ? "" : Path.GetExtension(path);

        Title = $"快速预览 - {name}";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        Width = 780;
        Height = 560;
        MinWidth = 480;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var titleText = new TextBlock
        {
            Text = name,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var metaText = new TextBlock
        {
            Text = BuildMetaSummary(path, isDir),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var openBtn = BuildHeaderBtn("用默认程序打开", () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                Close();
            }
            catch { }
        });
        var revealBtn = BuildHeaderBtn("定位文件", () =>
        {
            Close();
            revealInExplorer?.Invoke(path);
        });
        var closeBtn = BuildHeaderBtn("✕", Close, danger: true);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightBtns.Children.Add(openBtn);
        if (revealInExplorer is not null)
            rightBtns.Children.Add(revealBtn);
        rightBtns.Children.Add(closeBtn);

        var headerDock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(rightBtns, Dock.Right);
        DockPanel.SetDock(metaText, Dock.Right);
        headerDock.Children.Add(rightBtns);
        headerDock.Children.Add(metaText);
        headerDock.Children.Add(titleText);

        var headerBar = new Border
        {
            Height = 44,
            Padding = new Thickness(16, 0, 10, 0),
            Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF7, 0xFA)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(12, 12, 0, 0),
            Child = headerDock
        };
        headerBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };

        var contentHost = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            ClipToBounds = true,
            Child = BuildBodyContent(path, isDir, ext)
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(headerBar, 0);
        Grid.SetRow(contentHost, 1);
        root.Children.Add(headerBar);
        root.Children.Add(contentHost);

        Content = new Border
        {
            Margin = new Thickness(14),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xDF, 0xE6)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Opacity = 0.24 },
            Child = root
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.Space)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                    Close();
                }
                catch { }
                e.Handled = true;
            }
        };
    }

    private UIElement BuildBodyContent(string path, bool isDir, string ext)
    {
        if (!isDir && ImageExts.Contains(ext))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();

                var img = new Image
                {
                    Source = bmp,
                    Stretch = Stretch.Uniform,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = imageScale,
                    Margin = new Thickness(16)
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

                var stage = new Grid
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB)),
                    ClipToBounds = true
                };
                stage.Children.Add(img);
                stage.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(180, 20, 24, 32)),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 14, 12),
                    Child = new TextBlock
                    {
                        Text = $"{bmp.PixelWidth} × {bmp.PixelHeight} px · 滚轮缩放 · Space 关闭",
                        Foreground = Brushes.White,
                        FontSize = 11,
                        FontFamily = new FontFamily("Consolas, Segoe UI")
                    }
                });
                stage.PreviewMouseWheel += (_, e) =>
                {
                    zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.15 : 1.0 / 1.15), 0.3, 4.0);
                    imageScale.ScaleX = zoom;
                    imageScale.ScaleY = zoom;
                    e.Handled = true;
                };
                return stage;
            }
            catch { }
        }

        if (!isDir && (TextExts.Contains(ext) || IsLikelySmallTextFile(path)))
        {
            try
            {
                var text = ReadPreviewText(path, maxBytes: 180_000, out var truncated);
                var box = new TextBox
                {
                    Text = truncated ? text + "\n\n……（文件较大，仅快速预览前 180 KB）" : text,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                    FontSize = 13,
                    Padding = new Thickness(18, 14, 18, 14),
                    Background = Brushes.White,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
                    BorderThickness = new Thickness(0)
                };
                TextBlock.SetLineHeight(box, 22);
                return box;
            }
            catch { }
        }

        // PDF / Office / 文件夹 / 其他文件：尝试获取 Windows Shell 高清缩略图 + 元信息卡片
        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(28)
        };
        if (TryGetShellThumbnail(path, 320) is { } thumb)
        {
            panel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xFB, 0xFD)),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 14),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image { Source = thumb, MaxWidth = 340, MaxHeight = 280, Stretch = Stretch.Uniform }
            });
        }
        panel.Children.Add(new TextBlock
        {
            Text = path,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 580
        });
        panel.Children.Add(new TextBlock
        {
            Text = "按 Enter 用默认程序打开 · 按 Space / Esc 关闭预览",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0)
        });
        return panel;
    }

    private static bool IsLikelySmallTextFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > 256_000)
                return false;
            var buf = new byte[Math.Min(512, (int)fi.Length)];
            using var fs = File.OpenRead(path);
            var n = fs.Read(buf, 0, buf.Length);
            for (var i = 0; i < n; i++)
                if (buf[i] == 0) return false;
            return true;
        }
        catch { return false; }
    }

    private static string ReadPreviewText(string path, int maxBytes, out bool truncated)
    {
        truncated = false;
        using var fs = File.OpenRead(path);
        var toRead = (int)Math.Min(fs.Length, maxBytes);
        truncated = fs.Length > maxBytes;
        var buf = new byte[toRead];
        var read = fs.Read(buf, 0, toRead);
        return Encoding.UTF8.GetString(buf, 0, read);
    }

    private static string BuildMetaSummary(string path, bool isDir)
    {
        try
        {
            if (isDir)
            {
                var di = new DirectoryInfo(path);
                return $"文件夹 · {di.LastWriteTime:yyyy-MM-dd HH:mm}";
            }
            var fi = new FileInfo(path);
            var size = fi.Length switch
            {
                < 1024 => $"{fi.Length} B",
                < 1024 * 1024 => $"{fi.Length / 1024.0:F1} KB",
                _ => $"{fi.Length / (1024.0 * 1024.0):F2} MB"
            };
            return $"{size} · {fi.LastWriteTime:yyyy-MM-dd HH:mm}";
        }
        catch
        {
            return "";
        }
    }

    private static Button BuildHeaderBtn(string text, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            OverridesDefaultStyle = true,
            Content = text,
            FontSize = 11.5,
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(danger ? Color.FromRgb(0x6B, 0x72, 0x80) : Color.FromRgb(0x37, 0x41, 0x51)),
            BorderThickness = new Thickness(0)
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(danger ? Color.FromRgb(0xEF, 0x44, 0x44) : Color.FromRgb(0xE8, 0xEC, 0xF2)), "Bg"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        if (danger)
        {
            btn.MouseEnter += (_, _) => btn.Foreground = Brushes.White;
            btn.MouseLeave += (_, _) => btn.Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static BitmapSource? TryGetShellThumbnail(string path, int size)
    {
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var guid = new Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"); // IShellItemImageFactory
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref guid, out var factory) != 0 || factory is null)
                return null;
            try
            {
                factory.GetImage(new NativeSize { cx = size, cy = size }, 0x00000000, out hBitmap);
                if (hBitmap == IntPtr.Zero)
                    return null;
                var src = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int cx; public int cy; }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    private interface IShellItemImageFactory
    {
        void GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
