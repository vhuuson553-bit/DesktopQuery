using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DesktopSearch;

internal readonly record struct HotkeyBinding(ModifierKeys Modifiers, Key Key)
{
    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(FormatKey(Key));
        return string.Join(" + ", parts);
    }

    public string ToStorageString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(Key.ToString());
        return string.Join("+", parts);
    }

    public static bool IsValid(ModifierKeys modifiers, Key key)
    {
        if (modifiers == ModifierKeys.None)
            return false;
        return key is not (Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.DeadCharProcessed);
    }

    public static bool TryParse(string? raw, out HotkeyBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var modifiers = ModifierKeys.None;
        var key = Key.None;
        foreach (var part in raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL": modifiers |= ModifierKeys.Control; break;
                case "ALT": modifiers |= ModifierKeys.Alt; break;
                case "SHIFT": modifiers |= ModifierKeys.Shift; break;
                case "WIN" or "WINDOWS": modifiers |= ModifierKeys.Windows; break;
                default:
                    if (!Enum.TryParse<Key>(part, ignoreCase: true, out key))
                        return false;
                    break;
            }
        }
        if (!IsValid(modifiers, key))
            return false;
        binding = new HotkeyBinding(modifiers, key);
        return true;
    }

    private static string FormatKey(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        Key.Oem3 => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.Oem6 => "]",
        Key.Oem5 => "\\",
        Key.Oem1 => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        _ => key.ToString()
    };
}

internal sealed class GlobalHotkeys : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource source;
    private readonly HashSet<int> registered = [];
    private bool disposed;

    public event Action<int>? Pressed;
    public bool HasAny => registered.Count > 0;

    public GlobalHotkeys(HwndSource source)
    {
        this.source = source;
        source.AddHook(WndProc);
    }

    public bool Register(int id, HotkeyBinding binding)
    {
        if (disposed)
            return false;
        Unregister(id);
        uint modifiers = ModNoRepeat;
        if (binding.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= ModAlt;
        if (binding.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= ModControl;
        if (binding.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= ModShift;
        if (binding.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= ModWin;
        var vk = (uint)KeyInterop.VirtualKeyFromKey(binding.Key);
        if (vk == 0 || !RegisterHotKey(source.Handle, id, modifiers, vk))
            return false;
        registered.Add(id);
        return true;
    }

    public void Unregister(int id)
    {
        if (registered.Remove(id))
            UnregisterHotKey(source.Handle, id);
    }

    public void UnregisterAll()
    {
        foreach (var id in registered.ToArray())
            UnregisterHotKey(source.Handle, id);
        registered.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            var id = wParam.ToInt32();
            if (registered.Contains(id))
            {
                Pressed?.Invoke(id);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        UnregisterAll();
        source.RemoveHook(WndProc);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
