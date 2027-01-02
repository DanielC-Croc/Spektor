using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Spektor.Services;

/// <summary>
/// The global accent color. Purple by default; the user can pick another color in Settings.
/// App resources are replaced in place, so DynamicResource lookups and FindResource calls pick up the change.
/// </summary>
public static class ThemeAccent
{
    public const string DefaultHex = "#A77BFF";
    public static readonly Color Default = Color.FromRgb(0xA7, 0x7B, 0xFF);

    public static Color Current { get; private set; } = Default;

    public static string CurrentHex => ToHex(Current);

    public static Color Parse(string? hex)
    {
        if (TryParse(hex, out var color))
        {
            return color;
        }

        return Default;
    }

    public static bool TryParse(string? value, out Color color)
    {
        color = Default;
        var cleaned = (value ?? "").Trim();
        if (cleaned.StartsWith('#'))
        {
            cleaned = cleaned[1..];
        }

        if (cleaned.Length == 8)
        {
            cleaned = cleaned[2..];
        }

        if (cleaned.Length != 6 || !int.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return false;
        }

        color = Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        return true;
    }

    public static string ToHex(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    public static Color Lighten(Color color, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(color.R + (255 - color.R) * amount),
            (byte)Math.Round(color.G + (255 - color.G) * amount),
            (byte)Math.Round(color.B + (255 - color.B) * amount));
    }

    public static Color Darken(Color color, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(color.R * (1 - amount)),
            (byte)Math.Round(color.G * (1 - amount)),
            (byte)Math.Round(color.B * (1 - amount)));
    }

    /// <summary>Dark text color that stays readable on the accent (near black for bright colors, near white for dark ones).</summary>
    public static Color InkFor(Color accent)
    {
        var luminance = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        return luminance > 0.55 ? Color.FromRgb(0x14, 0x0D, 0x06) : Color.FromRgb(0xF4, 0xF1, 0xEA);
    }

    private static SolidColorBrush Brush(Color color, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>Updates the shared theme resources to the chosen accent color.</summary>
    /// <param name="darkTheme">Light themes use a darker accent tint for selected text so it stays readable on pale surfaces.</param>
    public static void Apply(Color accent, bool darkTheme = true)
    {
        Current = Color.FromRgb(accent.R, accent.G, accent.B);
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        var resources = app.Resources;
        var light = darkTheme ? Lighten(Current, 0.22) : Darken(Current, 0.10);
        var deep = darkTheme ? Darken(Current, 0.15) : Darken(Current, 0.28);
        var ink = InkFor(Current);

        resources["SignalColor"] = Current;
        resources["SignalLightColor"] = light;
        resources["SignalDeepColor"] = deep;
        resources["InkColor"] = ink;
        resources["SignalBrush"] = Brush(Current);
        resources["SignalLightBrush"] = Brush(light);
        resources["SignalDeepBrush"] = Brush(deep);
        resources["SignalWashBrush"] = Brush(Current, 0x26);
        resources["SignalEdgeBrush"] = Brush(Current, 0x66);
        resources["SelectionWashBrush"] = Brush(Current, 0x38);
        resources["LaneSelectedBrush"] = Brush(Current, 0x1F);
        resources["InkBrush"] = Brush(ink);
    }

    public static SolidColorBrush BrushWithAlpha(byte alpha) => Brush(Current, alpha);

    public static SolidColorBrush SolidBrush() => Brush(Current);
}
