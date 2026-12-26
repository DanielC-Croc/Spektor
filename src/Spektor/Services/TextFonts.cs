using System.IO;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Font choices for text layers and the font files used by ffmpeg drawtext on this PC.</summary>
public static class TextFonts
{
    public const string DefaultFamily = "Segoe UI";

    public static readonly IReadOnlyList<string> Families = new[]
    {
        "Segoe UI",
        "Segoe UI Variable Display",
        "Arial",
        "Bahnschrift",
        "Calibri",
        "Cambria",
        "Comic Sans MS",
        "Consolas",
        "Courier New",
        "Georgia",
        "Impact",
        "Tahoma",
        "Times New Roman",
        "Trebuchet MS",
        "Verdana"
    };

    // Regular / bold font files in %WINDIR%\Fonts for the common Windows families.
    private static readonly (string Family, string Regular, string Bold)[] Known =
    {
        ("Segoe UI", "segoeui.ttf", "segoeuib.ttf"),
        ("Segoe UI Variable Display", "SegUIVar.ttf", "SegUIVar.ttf"),
        ("Arial", "arial.ttf", "arialbd.ttf"),
        ("Bahnschrift", "bahnschrift.ttf", "bahnschrift.ttf"),
        ("Calibri", "calibri.ttf", "calibrib.ttf"),
        ("Cambria", "cambria.ttc", "cambriab.ttf"),
        ("Comic Sans MS", "comic.ttf", "comicbd.ttf"),
        ("Consolas", "consola.ttf", "consolab.ttf"),
        ("Courier New", "cour.ttf", "courbd.ttf"),
        ("Georgia", "georgia.ttf", "georgiab.ttf"),
        ("Impact", "impact.ttf", "impact.ttf"),
        ("Tahoma", "tahoma.ttf", "tahomabd.ttf"),
        ("Times New Roman", "times.ttf", "timesbd.ttf"),
        ("Trebuchet MS", "trebuc.ttf", "trebucbd.ttf"),
        ("Verdana", "verdana.ttf", "verdanab.ttf")
    };

    public static string Normalize(string? family)
    {
        var cleaned = (family ?? "").Trim();
        return cleaned.Length == 0 ? DefaultFamily : cleaned;
    }

    /// <summary>Full path of a font file on this PC for the family and weight, or null when none is found.</summary>
    public static string? ResolveFile(string? family, bool bold)
    {
        var fontsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        var wanted = Normalize(family);
        var match = Known.FirstOrDefault(k => string.Equals(k.Family, wanted, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(match.Family))
        {
            var preferred = bold ? match.Bold : match.Regular;
            var fallbackWeight = bold ? match.Regular : match.Bold;
            foreach (var name in new[] { preferred, fallbackWeight })
            {
                var full = Path.Combine(fontsDirectory, name);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        // Unknown family: try "<family>.ttf" and "<family>b.ttf" with spaces removed, then the safe fallbacks.
        var compact = new string(wanted.Where(char.IsLetterOrDigit).ToArray());
        foreach (var name in new[] { compact + (bold ? "bd.ttf" : ".ttf"), compact + (bold ? "b.ttf" : "bd.ttf") })
        {
            if (name.Length > 4)
            {
                var full = Path.Combine(fontsDirectory, name);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        foreach (var name in bold
                     ? new[] { "segoeuib.ttf", "segoeui.ttf", "arialbd.ttf", "arial.ttf" }
                     : new[] { "segoeui.ttf", "arial.ttf" })
        {
            var full = Path.Combine(fontsDirectory, name);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return null;
    }

    public static int PixelSize(EditorLayer layer, int sourceHeight)
    {
        if (layer.TextPixelSize > 0)
        {
            return layer.TextPixelSize;
        }

        return VideoConverter.TextFontPixels(layer.TextSize, sourceHeight);
    }
}
