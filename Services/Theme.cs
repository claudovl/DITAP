using System;
using System.Globalization;
using System.Windows.Media;

namespace DITAP.Services;

/// <summary>Цвета оформления: стекло, акцент и автоматический цвет текста.</summary>
public static class Theme
{
    public static readonly Color DefaultGlass = Color.FromRgb(0x0E, 0x0E, 0x12);
    public static readonly Color DefaultAccent = Color.FromRgb(0x3D, 0x8B, 0xFD);

    public static Color Glass => Parse(App.Settings.GlassColor, DefaultGlass);
    public static Color Accent => Parse(App.Settings.AccentColor, DefaultAccent);

    /// <summary>Цвет стекла с прозрачностью.</summary>
    public static Color GlassWithAlpha(Color glass, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(opacity * 255, 30, 255), glass.R, glass.G, glass.B);

    /// <summary>Светлое стекло — тёмный текст, тёмное — белый.</summary>
    public static Color TextFor(Color glass, double opacity)
    {
        // при сильной прозрачности фон почти не виден — оставляем белый текст
        if (opacity < 0.45) return Colors.White;
        return Luminance(glass) > 0.55 ? Color.FromRgb(0x16, 0x16, 0x1A) : Colors.White;
    }

    public static bool IsLight(Color c) => Luminance(c) > 0.55;

    public static double Luminance(Color c)
    {
        static double Ch(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    public static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string h = hex.Trim().TrimStart('#');
        if (h.Length == 3) h = string.Concat(h[0], h[0], h[1], h[1], h[2], h[2]);
        if (h.Length != 6 || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)) return false;
        color = Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    public static Color Parse(string? hex, Color fallback) => TryParse(hex, out var c) ? c : fallback;

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static SolidColorBrush Brush(Color c, byte alpha = 255)
    {
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }
}
