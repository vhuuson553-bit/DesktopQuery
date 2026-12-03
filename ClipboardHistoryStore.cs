using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace DesktopSearch;

internal enum ClipboardEntryKind
{
    Text,
    Image,
    Files
}

internal sealed record ClipboardHistoryEntry(
    string Id,
    ClipboardEntryKind Kind,
    string TextContent,
    string? ImagePath,
    string[]? FilePaths,
    int ImageWidth,
    int ImageHeight,
    DateTimeOffset CreatedAt,
    bool Pinned,
    string ContentHash);

// 轻量级本地剪贴板历史引擎（基于 Win32 AddClipboardFormatListener 零轮询监听）：
// - 自动记录文本、截图/复制图片与文件路径，支持去重、置顶常驻、关键词+拼音检索与一键回填粘贴
internal sealed class ClipboardHistoryStore : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const int MaxUnpinnedEntries = 100;
    private const int MaxTextLength = 60_000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string rootDir;
    private readonly string imagesDir;
    private readonly string metadataPath;
    private readonly List<ClipboardHistoryEntry> entries = [];
    private HwndSource? hwndSource;
    private bool listenerAttached;
    private long suppressCaptureUntilTick;
    private long lastCapturedTick;

    public event Action? Changed;

    public ClipboardHistoryStore()
    {
        rootDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopSearch", "clipboard-history");
        imagesDir = Path.Combine(rootDir, "images");
        metadataPath = Path.Combine(rootDir, "history.json");
        Load();
    }

    public IReadOnlyList<ClipboardHistoryEntry> GetAll() =>
        entries
            .OrderByDescending(e => e.Pinned)
            .ThenByDescending(e => e.CreatedAt)
            .ToArray();

    public void Attach(HwndSource source)
    {
        if (listenerAttached)
            return;
        hwndSource = source;
        hwndSource.AddHook(WndProc);
        if (AddClipboardFormatListener(source.Handle))
            listenerAttached = true;
    }

    public void Dispose()
    {
        if (hwndSource is not null)
        {
            if (listenerAttached)
            {
                try { RemoveClipboardFormatListener(hwndSource.Handle); } catch { }
                listenerAttached = false;
            }
            hwndSource.RemoveHook(WndProc);
            hwndSource = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && !(Environment.TickCount64 < Volatile.Read(ref suppressCaptureUntilTick)))
        {
            var now = Environment.TickCount64;
            if (now - lastCapturedTick >= 120)
            {
                lastCapturedTick = now;
                CaptureCurrentClipboardSafe();
            }
        }
        return IntPtr.Zero;
    }

    private void CaptureCurrentClipboardSafe()
    {
        try
        {
            // 1. 文件列表优先（复制文件时剪贴板有时也附带文本）
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files is { Count: > 0 })
                {
                    var list = new List<string>(files.Count);
                    foreach (string? f in files)
                    {
                        if (!string.IsNullOrWhiteSpace(f))
                            list.Add(f);
                    }
                    if (list.Count > 0)
                    {
                        var summary = list.Count == 1
                            ? Path.GetFileName(list[0])
                            : $"{Path.GetFileName(list[0])} 等 {list.Count} 个项目";
                        var hash = ComputeHash("F|" + string.Join("|", list));
                        UpsertEntry(new ClipboardHistoryEntry(
                            Guid.NewGuid().ToString("N")[..12],
                            ClipboardEntryKind.Files,
                            summary,
                            null,
                            list.ToArray(),
                            0,
                            0,
                            DateTimeOffset.Now,
                            false,
                            hash));
                        return;
                    }
                }
            }

            // 2. 文本内容
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (text.Length > MaxTextLength)
                        text = text[..MaxTextLength];
                    var hash = ComputeHash("T|" + text);
                    UpsertEntry(new ClipboardHistoryEntry(
                        Guid.NewGuid().ToString("N")[..12],
                        ClipboardEntryKind.Text,
                        text,
                        null,
                        null,
                        0,
                        0,
                        DateTimeOffset.Now,
                        false,
                        hash));
                    return;
                }
            }

            // 3. 图片内容
            if (Clipboard.ContainsImage())
            {
                var bmp = Clipboard.GetImage();
                if (bmp is not null && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
                {
                    Directory.CreateDirectory(imagesDir);
                    using var ms = new MemoryStream();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    encoder.Save(ms);
                    var bytes = ms.ToArray();
                    var hash = ComputeHashBytes(bytes);

                    var existing = entries.FirstOrDefault(e => e.ContentHash == hash);
                    if (existing is not null && !string.IsNullOrWhiteSpace(existing.ImagePath) && File.Exists(existing.ImagePath))
                    {
                        UpsertEntry(existing with { CreatedAt = DateTimeOffset.Now });
                        return;
                    }

                    var id = Guid.NewGuid().ToString("N")[..12];
                    var imgPath = Path.Combine(imagesDir, $"clip_{DateTime.Now:yyyyMMdd_HHmmss}_{id}.png");
                    File.WriteAllBytes(imgPath, bytes);
                    UpsertEntry(new ClipboardHistoryEntry(
                        id,
                        ClipboardEntryKind.Image,
                        $"图片 {bmp.PixelWidth} × {bmp.PixelHeight} px",
                        imgPath,
                        null,
                        bmp.PixelWidth,
                        bmp.PixelHeight,
                        DateTimeOffset.Now,
                        false,
                        hash));
                }
            }
        }
        catch (ExternalException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void UpsertEntry(ClipboardHistoryEntry entry)
    {
        var existingIdx = entries.FindIndex(e => e.ContentHash == entry.ContentHash);
        if (existingIdx >= 0)
        {
            var prev = entries[existingIdx];
            entries.RemoveAt(existingIdx);
            entries.Insert(0, prev with { CreatedAt = DateTimeOffset.Now });
        }
        else
        {
            entries.Insert(0, entry);
        }

        PruneOverflow();
        Save();
        Changed?.Invoke();
    }

    private void PruneOverflow()
    {
        var unpinned = entries.Where(e => !e.Pinned).OrderByDescending(e => e.CreatedAt).ToList();
        if (unpinned.Count <= MaxUnpinnedEntries)
            return;
        foreach (var drop in unpinned.Skip(MaxUnpinnedEntries))
        {
            entries.Remove(drop);
            DeleteImageFileQuietly(drop.ImagePath);
        }
    }

    public void TogglePin(string id)
    {
        var idx = entries.FindIndex(e => e.Id == id);
        if (idx < 0)
            return;
        entries[idx] = entries[idx] with { Pinned = !entries[idx].Pinned };
        Save();
        Changed?.Invoke();
    }

    public void Remove(string id)
    {
        var idx = entries.FindIndex(e => e.Id == id);
        if (idx < 0)
            return;
        var item = entries[idx];
        entries.RemoveAt(idx);
        DeleteImageFileQuietly(item.ImagePath);
        Save();
        Changed?.Invoke();
    }

    public void ClearUnpinned()
    {
        var toRemove = entries.Where(e => !e.Pinned).ToList();
        if (toRemove.Count == 0)
            return;
        foreach (var item in toRemove)
        {
            entries.Remove(item);
            DeleteImageFileQuietly(item.ImagePath);
        }
        Save();
        Changed?.Invoke();
    }

    public bool CopyEntryToClipboard(ClipboardHistoryEntry entry)
    {
        Interlocked.Exchange(ref suppressCaptureUntilTick, Environment.TickCount64 + 60_000);
        try
        {
            switch (entry.Kind)
            {
                case ClipboardEntryKind.Text:
                    Clipboard.SetText(entry.TextContent);
                    break;
                case ClipboardEntryKind.Image:
                    if (string.IsNullOrWhiteSpace(entry.ImagePath) || !File.Exists(entry.ImagePath))
                        return false;
                    var bmp = LoadBitmap(entry.ImagePath);
                    if (bmp is null)
                        return false;
                    Clipboard.SetImage(bmp);
                    break;
                case ClipboardEntryKind.Files:
                    if (entry.FilePaths is not { Length: > 0 })
                        return false;
                    var list = new StringCollection();
                    foreach (var p in entry.FilePaths)
                        list.Add(p);
                    Clipboard.SetFileDropList(list);
                    break;
            }
            // 将该条顶到最前但不触发重复捕获
            var idx = entries.FindIndex(e => e.Id == entry.Id);
            if (idx >= 0)
            {
                var updated = entries[idx] with { CreatedAt = DateTimeOffset.Now };
                entries.RemoveAt(idx);
                entries.Insert(0, updated);
                Save();
                Changed?.Invoke();
            }
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
        finally
        {
            // 延后一小会儿恢复监听，避免本机刚写入触发的异步 WM_CLIPBOARDUPDATE
            Interlocked.Exchange(ref suppressCaptureUntilTick, Environment.TickCount64 + 260);
        }
    }

    public static async Task PasteIntoWindowAsync(IntPtr targetHwnd)
    {
        if (targetHwnd != IntPtr.Zero)
        {
            SetForegroundWindow(targetHwnd);
            await Task.Delay(75);
        }
        SendCtrlV();
    }

    public static BitmapSource? LoadBitmap(string path, int decodePixelWidth = 0)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
                bmp.DecodePixelWidth = decodePixelWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static bool MatchesQuery(ClipboardHistoryEntry entry, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var q = query.Trim();
        var haystack = entry.Kind == ClipboardEntryKind.Files && entry.FilePaths is not null
            ? entry.TextContent + " " + string.Join(" ", entry.FilePaths)
            : entry.TextContent;
        if (haystack.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;
        return ChinesePinyin.TryMatch(haystack, q, out _, out _);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(metadataPath))
                return;
            var loaded = JsonSerializer.Deserialize<ClipboardHistoryEntry[]>(File.ReadAllText(metadataPath, Encoding.UTF8), JsonOptions);
            if (loaded is null)
                return;
            entries.Clear();
            foreach (var item in loaded)
            {
                if (item.Kind == ClipboardEntryKind.Image && (string.IsNullOrWhiteSpace(item.ImagePath) || !File.Exists(item.ImagePath)))
                    continue;
                entries.Add(item);
            }
        }
        catch { }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(rootDir);
            var tmp = Path.Combine(rootDir, $".clip_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, JsonOptions), Encoding.UTF8);
            File.Move(tmp, metadataPath, overwrite: true);
        }
        catch { }
    }

    private static void DeleteImageFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static string ComputeHash(string text) => ComputeHashBytes(Encoding.UTF8.GetBytes(text));

    private static string ComputeHashBytes(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data))[..24];

    private static void SendCtrlV()
    {
        const ushort vkControl = 0x11;
        const ushort vkV = 0x56;
        const uint keyEventFKeyUp = 0x0002;
        var inputs = new INPUT[4];
        inputs[0] = MakeKeyInput(vkControl, 0);
        inputs[1] = MakeKeyInput(vkV, 0);
        inputs[2] = MakeKeyInput(vkV, keyEventFKeyUp);
        inputs[3] = MakeKeyInput(vkControl, keyEventFKeyUp);
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT MakeKeyInput(ushort vk, uint flags) => new()
    {
        type = 1,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } }
    };

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }
}
