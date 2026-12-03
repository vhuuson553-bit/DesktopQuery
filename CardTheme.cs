using System.Buffers;
using System.Windows;
using System.Windows.Media;

namespace DesktopSearch;

public static class CardTheme
{
    public static readonly Color DefaultAccent = Color.FromRgb(0x56, 0x4F, 0xE3);

    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        var digits = hex.AsSpan();
        if (digits.StartsWith("#", StringComparison.Ordinal))
            digits = digits[1..];
        Span<byte> rgb = stackalloc byte[3];
        if (digits.Length != 6 ||
            Convert.FromHexString(digits, rgb, out _, out _) != OperationStatus.Done)
            return false;

        color = Color.FromRgb(rgb[0], rgb[1], rgb[2]);
        return true;
    }

    public static Color AccentSoft(Color accent) => Mix(accent, Colors.White, 0.89);

    public static Color AccentInk(Color accent) => Mix(accent, Colors.Black, 0.18);

    public static Color CardFromAccent(Color accent) => Mix(accent, Color.FromRgb(0xEE, 0xF0, 0xF4), 0.90);

    public static Color Hover(Color card) =>
        Color.FromRgb(Darken(card.R), Darken(card.G), Darken(card.B));

    public static Color Ink(Color card) =>
        IsDark(card) ? Colors.White : Color.FromRgb(0x1B, 0x1C, 0x22);

    public static Color Muted(Color card) =>
        IsDark(card) ? Color.FromRgb(0xE6, 0xE8, 0xEE) : Color.FromRgb(0x63, 0x65, 0x6F);

    public static void ApplyAccent(Color accent, Color? customCard = null)
    {
        var resources = Application.Current.Resources;
        resources["AccentColor"] = accent;
        resources["Accent"] = CreateBrush(accent);
        resources["AccentSoft"] = CreateBrush(AccentSoft(accent));
        resources["AccentInk"] = CreateBrush(AccentInk(accent));
        resources["Heatmap1"] = CreateBrush(Mix(accent, Colors.White, 0.76));
        resources["Heatmap2"] = CreateBrush(Mix(accent, Colors.White, 0.52));
        resources["Heatmap3"] = CreateBrush(Mix(accent, Colors.White, 0.26));
        resources["Heatmap4"] = CreateBrush(accent);
        Apply(customCard ?? CardFromAccent(accent));
    }

    public static void Apply(Color card)
    {
        var resources = Application.Current.Resources;
        resources["Card"] = CreateBrush(card);
        resources["CardHover"] = CreateBrush(Hover(card));
        resources["CardInk"] = CreateBrush(Ink(card));
        resources["CardMuted"] = CreateBrush(Muted(card));
    }

    public static void ToHsv(Color color, out double hue, out double saturation, out double value)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        value = max;
        saturation = max <= 0 ? 0 : delta / max;

        if (delta <= 0)
            hue = 0;
        else if (max == r)
            hue = 60 * (((g - b) / delta) % 6);
        else if (max == g)
            hue = 60 * (((b - r) / delta) + 2);
        else
            hue = 60 * (((r - g) / delta) + 4);

        if (hue < 0)
            hue += 360;
    }

    public static Color FromHsv(double hue, double saturation, double value)
    {
        hue = ((hue % 360) + 360) % 360;
        saturation = Math.Clamp(saturation, 0, 1);
        value = Math.Clamp(value, 0, 1);

        var c = value * saturation;
        var x = c * (1 - Math.Abs((hue / 60) % 2 - 1));
        var m = value - c;

        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }

    internal static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color Mix(Color source, Color target, double targetWeight)
    {
        var sourceWeight = 1 - targetWeight;
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(source.R * sourceWeight + target.R * targetWeight), 0, 255),
            (byte)Math.Clamp(Math.Round(source.G * sourceWeight + target.G * targetWeight), 0, 255),
            (byte)Math.Clamp(Math.Round(source.B * sourceWeight + target.B * targetWeight), 0, 255));
    }

    private static byte Darken(byte channel) => (byte)Math.Clamp(Math.Round(channel * 0.94), 0, 255);

    // WPF's ScRGB channels are linear, as required by the relative luminance formula.
    private static bool IsDark(Color color) =>
        0.2126 * color.ScR + 0.7152 * color.ScG + 0.0722 * color.ScB < 0.55;
}
