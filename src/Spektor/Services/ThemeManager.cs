using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace Spektor.Services;

/// <summary>Every color a theme preset controls. Derived brushes and the accent are added on top.</summary>
public sealed record ThemePalette(
    Color Obsidian,
    Color Carbon,
    Color Graphite,
    Color Slate,
    Color SlateBright,
    Color Ash,
    Color Fog,
    Color Paper,
    Color Inset,
    Color PanelInset,
    Color PanelDeep,
    Color PanelHover,
    Color StatusBar,
    Color Toast,
    Color OverlayHigh,
    Color OverlayMid,
    Color OverlayLow,
    Color AudioHigh,
    Color AudioMid,
    Color AudioLow,
    Color Error);

/// <summary>One named theme family. Each family has a dark and a light palette and a suggested accent for each.</summary>
public sealed record ThemePreset(
    string Id,
    string Name,
    string Summary,
    Color DarkAccent,
    Color LightAccent,
    ThemePalette Dark,
    ThemePalette Light);

/// <summary>
/// Applies a whole theme preset (base colors and accent) to the application resources.
/// All controls use DynamicResource for palette brushes, so an open window updates at once.
/// </summary>
public static class ThemeManager
{
    public const string FollowWindowsMode = "FollowWindows";

    private static Color Hex(string value) => (Color)ColorConverter.ConvertFromString(value)!;

    private static ThemePalette P(
        string obsidian, string carbon, string graphite, string slate, string slateBright,
        string ash, string fog, string paper,
        string inset, string panelInset, string panelDeep, string panelHover,
        string statusBar, string toast,
        string overlayHigh, string overlayMid, string overlayLow,
        string audioHigh, string audioMid, string audioLow,
        string error) => new(
        Hex(obsidian), Hex(carbon), Hex(graphite), Hex(slate), Hex(slateBright),
        Hex(ash), Hex(fog), Hex(paper),
        Hex(inset), Hex(panelInset), Hex(panelDeep), Hex(panelHover),
        Hex(statusBar), Hex(toast),
        Hex(overlayHigh), Hex(overlayMid), Hex(overlayLow),
        Hex(audioHigh), Hex(audioMid), Hex(audioLow),
        Hex(error));

    public static IReadOnlyList<ThemePreset> Presets { get; } = new[]
    {
        new ThemePreset(
            "midnight", "Midnight", "Deep charcoal and violet", Hex("#A77BFF"), Hex("#7B4FE0"),
            P("#08090B", "#111317", "#171A20", "#252A33", "#343B47",
              "#8D96A3", "#B9C0CB", "#F4F1EA",
              "#0D0F12", "#0E1116", "#0B0E12", "#151920",
              "#0C0E11", "#1B2028",
              "#14181E", "#0A0C0F", "#07080A",
              "#171C24", "#0C0F14", "#07080A",
              "#FF6B5E"),
            P("#EEF1F6", "#F8FAFC", "#E7EBF2", "#CBD3DF", "#AFBACB",
              "#637086", "#3F4A5C", "#141925",
              "#E6EAF1", "#FFFFFF", "#F3F5F9", "#DFE5EE",
              "#F4F6FA", "#FFFFFF",
              "#FFFFFF", "#F2F5F9", "#E9EDF4",
              "#F7F9FC", "#EEF2F7", "#E5EAF1",
              "#C93A30")),
        new ThemePreset(
            "ember", "Ember", "Warm brown and amber", Hex("#FF8A3D"), Hex("#C2570F"),
            P("#0D0907", "#17110D", "#211913", "#382C23", "#4E3D30",
              "#A08E7E", "#D2C2B1", "#FFF3E6",
              "#120D0A", "#19130F", "#130E0B", "#261C16",
              "#110C09", "#241A14",
              "#201812", "#130E0A", "#0B0806",
              "#251B14", "#16100C", "#0D0907",
              "#FF6B5E"),
            P("#F7EFE5", "#FFF9F2", "#F0E4D5", "#DAC8B5", "#C0AA92",
              "#7C6A59", "#524335", "#22170E",
              "#EFE3D4", "#FFFCF7", "#F8F0E6", "#E9DBC9",
              "#FBF4EB", "#FFFCF7",
              "#FFFDF9", "#F8EFE4", "#EEE1D1",
              "#FBF2E7", "#F3E6D6", "#E9D9C5",
              "#C33A2E")),
        new ThemePreset(
            "tide", "Tide", "Cool navy and ocean blue", Hex("#4FB3FF"), Hex("#1670C2"),
            P("#060A11", "#0C131E", "#121B29", "#203047", "#2F4460",
              "#7C91AB", "#B1C2D7", "#ECF3FB",
              "#080D15", "#0D1521", "#090F19", "#162232",
              "#080E16", "#15202F",
              "#111C2B", "#0A121D", "#060A11",
              "#132033", "#0B1420", "#060A11",
              "#FF6B61"),
            P("#EBF2FA", "#F6FAFE", "#E3EDF7", "#C4D6E9", "#A4BED8",
              "#566E87", "#31485F", "#0D1C2C",
              "#E2ECF6", "#FBFDFF", "#F1F6FC", "#D9E6F3",
              "#F2F7FD", "#FFFFFF",
              "#FFFFFF", "#F0F6FC", "#E4EEF8",
              "#F5FAFF", "#EAF3FB", "#DFECF7",
              "#B93B31")),
        new ThemePreset(
            "moss", "Moss", "Forest green and leaves", Hex("#6FD08A"), Hex("#1F8546"),
            P("#060B08", "#0C140E", "#121B15", "#1F3227", "#2D4737",
              "#7F9989", "#B3CBBC", "#EEF6F0",
              "#080F0A", "#0D1610", "#09110B", "#17251C",
              "#080E0A", "#152119",
              "#111D15", "#0A130D", "#060B08",
              "#142219", "#0B140E", "#060B08",
              "#FF6B5E"),
            P("#EEF5EF", "#F8FCF8", "#E5F0E7", "#C9DECF", "#A9C8B3",
              "#587463", "#37513F", "#0E1E14",
              "#E4EFE6", "#FCFEFC", "#F2F8F3", "#DBEBDE",
              "#F4FAF5", "#FFFFFF",
              "#FFFFFF", "#F1F8F2", "#E5F0E7",
              "#F6FCF7", "#ECF5EE", "#E1EEE4",
              "#B93E33"))
    };

    public static ThemePreset CurrentPreset { get; private set; } = Presets[0];
    public static ThemePalette Palette { get; private set; } = Presets[0].Dark;
    public static bool IsDark { get; private set; } = true;
    public static string CurrentMode { get; private set; } = "Dark";

    /// <summary>Raised after a new palette is applied. Custom-drawn controls refresh their brushes.</summary>
    public static event Action? Changed;

    public static string NormalizePreset(string? id)
    {
        var cleaned = (id ?? "").Trim().ToLowerInvariant();
        return Presets.Any(p => p.Id == cleaned) ? cleaned : "midnight";
    }

    public static string NormalizeMode(string? mode)
    {
        var cleaned = (mode ?? "").Trim().ToLowerInvariant();
        return cleaned switch
        {
            "light" => "Light",
            "followwindows" or "follow windows" or "system" or "auto" => FollowWindowsMode,
            _ => "Dark"
        };
    }

    public static ThemePreset Find(string? id)
    {
        var normalized = NormalizePreset(id);
        return Presets.First(p => p.Id == normalized);
    }

    /// <summary>True when Windows is set to the light app mode. Defaults to false (dark) when unreadable.</summary>
    public static bool IsWindowsLightMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static bool ResolveDark(string? mode)
    {
        var normalized = NormalizeMode(mode);
        return normalized switch
        {
            "Light" => false,
            FollowWindowsMode => !IsWindowsLightMode(),
            _ => true
        };
    }

    /// <summary>The accent a preset suggests for the chosen mode.</summary>
    public static Color SuggestedAccent(string? presetId, string? mode)
    {
        var preset = Find(presetId);
        return ResolveDark(mode) ? preset.DarkAccent : preset.LightAccent;
    }

    /// <summary>Applies a preset, mode (Dark, Light, FollowWindows) and accent color to the whole app.</summary>
    public static void Apply(string? presetId, string? mode, string? accentHex)
    {
        var preset = Find(presetId);
        var normalizedMode = NormalizeMode(mode);
        var dark = normalizedMode switch
        {
            "Light" => false,
            FollowWindowsMode => !IsWindowsLightMode(),
            _ => true
        };

        var palette = dark ? preset.Dark : preset.Light;
        CurrentPreset = preset;
        CurrentMode = normalizedMode;
        IsDark = dark;
        Palette = palette;

        var accent = ThemeAccent.Parse(accentHex);
        ThemeAccent.Apply(accent, dark);

        var app = Application.Current;
        if (app is not null)
        {
            var resources = app.Resources;
            resources["ObsidianColor"] = palette.Obsidian;
            resources["CarbonColor"] = palette.Carbon;
            resources["GraphiteColor"] = palette.Graphite;
            resources["SlateColor"] = palette.Slate;
            resources["SlateBrightColor"] = palette.SlateBright;
            resources["AshColor"] = palette.Ash;
            resources["FogColor"] = palette.Fog;
            resources["PaperColor"] = palette.Paper;
            resources["ErrorColor"] = palette.Error;

            resources["ObsidianBrush"] = Brush(palette.Obsidian);
            resources["CarbonBrush"] = Brush(palette.Carbon);
            resources["GraphiteBrush"] = Brush(palette.Graphite);
            resources["SlateBrush"] = Brush(palette.Slate);
            resources["SlateBrightBrush"] = Brush(palette.SlateBright);
            resources["AshBrush"] = Brush(palette.Ash);
            resources["FogBrush"] = Brush(palette.Fog);
            resources["PaperBrush"] = Brush(palette.Paper);
            resources["ErrorBrush"] = Brush(palette.Error);
            resources["ErrorWashBrush"] = Brush(palette.Error, 0x22);
            resources["ErrorEdgeBrush"] = Brush(palette.Error, 0x66);
            resources["GlassBrush"] = Brush(palette.Carbon, 0xE6);
            resources["GlassEdgeBrush"] = dark
                ? Brush(Color.FromRgb(0xFF, 0xFF, 0xFF), 0x55)
                : Brush(palette.Paper, 0x44);
            resources["InsetBrush"] = Brush(palette.Inset);
            resources["PanelInsetBrush"] = Brush(palette.PanelInset);
            resources["PanelDeepBrush"] = Brush(palette.PanelDeep);
            resources["PanelHoverBrush"] = Brush(palette.PanelHover);
            resources["StatusBarBrush"] = Brush(palette.StatusBar);
            resources["ToastBrush"] = Brush(palette.Toast);
            resources["OverlayBackdropBrush"] = OverlayBrush(palette);
            resources["AudioBackdropBrush"] = AudioBrush(palette);
        }

        Changed?.Invoke();
    }

    public static void ApplyFromSettings(Models.AppSettings settings)
    {
        Apply(settings.ThemePreset, settings.ThemeMode, settings.AccentColor);
    }

    private static SolidColorBrush Brush(Color color, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush OverlayBrush(ThemePalette p)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.44),
            GradientOrigin = new Point(0.5, 0.44),
            RadiusX = 0.72,
            RadiusY = 0.8
        };
        brush.GradientStops.Add(new GradientStop(p.OverlayHigh, 0));
        brush.GradientStops.Add(new GradientStop(p.OverlayMid, 0.62));
        brush.GradientStops.Add(new GradientStop(p.OverlayLow, 1));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush AudioBrush(ThemePalette p)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.42),
            GradientOrigin = new Point(0.5, 0.42),
            RadiusX = 0.75,
            RadiusY = 0.85
        };
        brush.GradientStops.Add(new GradientStop(p.AudioHigh, 0));
        brush.GradientStops.Add(new GradientStop(p.AudioMid, 0.65));
        brush.GradientStops.Add(new GradientStop(p.AudioLow, 1));
        brush.Freeze();
        return brush;
    }
}
