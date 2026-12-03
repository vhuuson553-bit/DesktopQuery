using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DesktopSearch;

public partial class EntryIcon : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(object), typeof(EntryIcon), new PropertyMetadata(null));
    public static readonly DependencyProperty IsFolderProperty = DependencyProperty.Register(
        nameof(IsFolder), typeof(bool), typeof(EntryIcon), new PropertyMetadata(false));
    public static readonly DependencyProperty DesktopItemProperty = DependencyProperty.Register(
        nameof(DesktopItem), typeof(object), typeof(EntryIcon), new PropertyMetadata(null));

    private static readonly ConcurrentDictionary<string, ImageSource?> ProgramIcons = new(StringComparer.OrdinalIgnoreCase);

    internal static void TrimCache(bool forceClear = false)
    {
        if (forceClear || ProgramIcons.Count > 64)
            ProgramIcons.Clear();
    }
    private static readonly BlockingCollection<Action> IconQueue = new();
    private static readonly Thread IconWorker = StartIconWorker();
    private static readonly Brush Green = ColorBrush(0x18, 0x9a, 0x58);
    private static readonly Brush Red = ColorBrush(0xd6, 0x45, 0x45);
    private static readonly Brush Amber = ColorBrush(0xb4, 0x53, 0x09);
    private static readonly Brush GreenSoft = ColorBrush(0xe4, 0xf6, 0xec);
    private static readonly Brush RedSoft = ColorBrush(0xfb, 0xe9, 0xe9);
    private static readonly Brush AmberSoft = ColorBrush(0xfb, 0xf0, 0xdf);
    private const uint ShellIcon = 0x100;
    private const uint ShellUseFileAttributes = 0x10;
    private const uint ShellPidl = 0x8;
    private const uint ShellSystemIconIndex = 0x4000;
    private const uint ImageListTransparent = 0x1;
    private int refreshGeneration;

    private static Thread StartIconWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in IconQueue.GetConsumingEnumerable())
            {
                try { work(); }
                catch { }
            }
        })
        {
            IsBackground = true,
            Name = "DesktopQuery.IconLoader"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    public object? Entry { get => GetValue(EntryProperty); set => SetValue(EntryProperty, value); }
    public bool IsFolder { get => (bool)GetValue(IsFolderProperty); set => SetValue(IsFolderProperty, value); }
    public object? DesktopItem { get => GetValue(DesktopItemProperty); set => SetValue(DesktopItemProperty, value); }

    public EntryIcon()
    {
        InitializeComponent();
        Refresh();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property == EntryProperty || e.Property == IsFolderProperty || e.Property == DesktopItemProperty) &&
            FileShape is not null)
            Refresh();
    }

    private void Refresh()
    {
        var generation = ++refreshGeneration;
        var desktopItem = DesktopItem as DesktopSurfaceItem;
        var file = Entry as DesktopEntry;
        if (desktopItem is null && file is { IsSystemLocation: true })
            desktopItem = new DesktopSurfaceItem(file.DisplayName, file.Path, null, true, false);
        var folder = IsFolder || file?.FileType == "文件夹" || desktopItem is { IsDirectory: true, IsShortcut: false };
        var cacheKey = desktopItem is not null ? "desktop:" + desktopItem.Target
            : file?.Kind == EntryKind.Software ? file.Path : null;

        ImageSource? icon = null;
        var needsAsyncLoad = false;
        if (cacheKey is not null)
        {
            if (ProgramIcons.TryGetValue(cacheKey, out var cached))
                icon = cached;
            else
                needsAsyncLoad = true;
        }

        ApplyVisual(folder, file, desktopItem, icon);

        if (needsAsyncLoad)
        {
            IconQueue.Add(() =>
            {
                var loaded = desktopItem is not null ? GetDesktopIcon(desktopItem) : GetProgramIcon(file!.Path);
                if (loaded is null)
                    return;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (generation == refreshGeneration)
                        ApplyVisual(folder, file, desktopItem, loaded);
                }));
            });
        }
    }

    private void ApplyVisual(bool folder, DesktopEntry? file, DesktopSurfaceItem? desktopItem, ImageSource? icon)
    {
        FolderShape.Visibility = folder && icon is null ? Visibility.Visible : Visibility.Collapsed;
        NativeIcon.Source = icon;
        NativeIcon.Visibility = icon is null ? Visibility.Collapsed : Visibility.Visible;
        var showFile = !folder && icon is null ? Visibility.Visible : Visibility.Collapsed;
        FileShape.Visibility = showFile;
        Badge.Visibility = showFile;

        var (label, fill, soft) = (file?.FileType ?? desktopItem?.Type) switch
        {
            "Word" or "WPS 文档" => ("W", (Brush?)null, (Brush?)null),
            "Excel" or "WPS 表格" or "CSV" => ("X", Green, GreenSoft),
            "PDF" => ("PDF", Red, RedSoft),
            "PowerPoint" => ("P", Amber, AmberSoft),
            "快捷方式" or "可执行程序" => ("APP", (Brush?)null, (Brush?)null),
            _ => ("文", (Brush?)null, (Brush?)null)
        };
        if (fill is null)
        {
            FileShape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
            FileShape.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentSoft");
            Badge.SetResourceReference(Border.BackgroundProperty, "Accent");
        }
        else
        {
            FileShape.Stroke = fill;
            FileShape.Fill = soft;
            Badge.Background = fill;
        }
        Caption.Text = label;
    }

    private static Brush ColorBrush(byte red, byte green, byte blue)
    {
        var result = new SolidColorBrush(Color.FromRgb(red, green, blue));
        result.Freeze();
        return result;
    }

    private static ImageSource? GetProgramIcon(string path)
    {
        if (ProgramIcons.TryGetValue(path, out var cached))
            return cached;

        var extension = Path.GetExtension(path);
        if (DesktopSurface.IsShortcut(path))
            return GetShortcutIcon(path, path);

        var useActualFile = extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && IsLocalFile(path);
        var item = useActualFile ? path : extension;
        var flags = ShellIcon | (useActualFile ? 0u : ShellUseFileAttributes);
        var result = SHGetFileInfo(item, 0x80, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags);
        return CacheIcon(path, result, info);
    }

    private static ImageSource? GetDesktopIcon(DesktopSurfaceItem item)
    {
        var key = "desktop:" + item.Target;
        if (ProgramIcons.TryGetValue(key, out var cached))
            return cached;

        var size = (uint)Marshal.SizeOf<ShellFileInfo>();
        if (item.Path is { } path)
        {
            if (DesktopSurface.IsShortcut(path))
                return GetShortcutIcon(path, key);

            var actualFile = !item.IsDirectory && IsLocalFile(path);
            var lookup = actualFile ? path : item.IsDirectory ? "folder" : Path.GetExtension(path);
            var flags = ShellIcon | (actualFile ? 0u : ShellUseFileAttributes);
            var result = SHGetFileInfo(lookup, item.IsDirectory ? 0x10u : 0x80u, out var info, size, flags);
            return CacheIcon(key, result, info);
        }

        if (WindowsDesktopView.Parse(item.Target, out var identifier) < 0 || identifier == IntPtr.Zero)
            return StoreIcon(key, null);
        try
        {
            var flags = ShellPidl | (item.IsShortcut ? ShellSystemIconIndex : ShellIcon);
            var result = SHGetFileInfoPidl(identifier, 0, out var info, size, flags);
            return item.IsShortcut ? CacheBaseIcon(key, result, info.IconIndex) : CacheIcon(key, result, info);
        }
        finally { Marshal.FreeCoTaskMem(identifier); }
    }

    private static ImageSource? GetShortcutIcon(string path, string key)
    {
        if (!IsLocalFile(path))
            return StoreIcon(key, null);

        // The Shell resolves custom and packaged app icons into the base image list.
        // Asking for an HICON directly can apply the shortcut overlay.
        var list = SHGetFileInfo(path, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), ShellSystemIconIndex);
        return CacheBaseIcon(key, list, info.IconIndex);
    }

    private static ImageSource? CacheBaseIcon(string key, IntPtr list, int iconIndex)
    {
        if (list == IntPtr.Zero)
            return StoreIcon(key, null);

        var icon = ImageList_GetIcon(list, iconIndex, ImageListTransparent);
        return StoreIcon(key, icon == IntPtr.Zero ? null : FromHIcon(icon));
    }

    private static ImageSource FromHIcon(IntPtr hIcon)
    {
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(hIcon); }
    }

    private static ImageSource? StoreIcon(string key, ImageSource? image)
    {
        if (ProgramIcons.Count >= 256)
            ProgramIcons.Clear();
        ProgramIcons[key] = image;
        return image;
    }

    private static ImageSource? CacheIcon(string key, IntPtr result, ShellFileInfo info)
        => StoreIcon(key, result == IntPtr.Zero || info.Icon == IntPtr.Zero ? null : FromHIcon(info.Icon));

    private static bool IsLocalFile(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(path))
            return false;
        try
        {
            const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
            var attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Offline | RecallOnDataAccess)) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoPidl(IntPtr path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr ImageList_GetIcon(IntPtr imageList, int imageIndex, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
