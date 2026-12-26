using System.IO;
using System.Text.Json.Serialization;

namespace Spektor.Services;

/// <summary>Kind of simple vector annotation drawn over an edited image.</summary>
public enum ImageAnnotationKind
{
    Arrow,
    Box,
    Text
}

/// <summary>Where the optional text watermark sits inside the exported frame.</summary>
public enum WatermarkCorner
{
    BottomRight,
    BottomLeft,
    TopRight,
    TopLeft,
    Center
}

/// <summary>Active pointer tool in the image editor preview.</summary>
public enum ImageEditTool
{
    Crop,
    Arrow,
    Box,
    Text,
    PickColor
}

public static class ImageEditColors
{
    public const string DefaultAnnotation = "#FF9B4F";
    public const string DefaultWatermark = "#F4F1EA";
    public const string DefaultText = "#F4F1EA";

    /// <summary>Returns #RRGGBB for a valid hex color, or the fallback for anything else.</summary>
    public static string NormalizeHex(string? value, string fallback = DefaultAnnotation)
    {
        var cleaned = (value ?? "").Trim();
        if (cleaned.StartsWith('#'))
        {
            cleaned = cleaned[1..];
        }

        if (cleaned.Length == 8 && cleaned.All(Uri.IsHexDigit))
        {
            cleaned = cleaned[2..];
        }

        if (cleaned.Length == 3 && cleaned.All(Uri.IsHexDigit))
        {
            cleaned = new string(new[] { cleaned[0], cleaned[0], cleaned[1], cleaned[1], cleaned[2], cleaned[2] });
        }

        if (cleaned.Length == 6 && cleaned.All(Uri.IsHexDigit))
        {
            return "#" + cleaned.ToUpperInvariant();
        }

        return NormalizeHex(fallback, DefaultAnnotation == fallback ? "#FFFFFF" : DefaultAnnotation);
    }

    public static bool TryParse(string? value, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        var hex = NormalizeHex(value, "#FF9B4F");
        if (hex.Length != 7)
        {
            return false;
        }

        r = Convert.ToByte(hex.Substring(1, 2), 16);
        g = Convert.ToByte(hex.Substring(3, 2), 16);
        b = Convert.ToByte(hex.Substring(5, 2), 16);
        return true;
    }
}

/// <summary>
/// One annotation in final-output normalized coordinates (0..1 across the edited frame):
/// Arrow uses X,Y as the tail and X2,Y2 as the tip; Box uses X,Y,Width,Height; Text places its top-left at X,Y.
/// </summary>
public sealed class ImageAnnotation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ImageAnnotationKind Kind { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string Color { get; set; } = ImageEditColors.DefaultAnnotation;
    public double ThicknessPercent { get; set; } = 0.7;
    public string Text { get; set; } = "Text";
    public double TextSizePercent { get; set; } = 5;

    public ImageAnnotation Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        X = X,
        Y = Y,
        X2 = X2,
        Y2 = Y2,
        Width = Width,
        Height = Height,
        Color = Color,
        ThicknessPercent = ThicknessPercent,
        Text = Text,
        TextSizePercent = TextSizePercent
    };
}

/// <summary>Optional text watermark burned into the preview and export only when Enabled is true.</summary>
public sealed class ImageWatermark
{
    public bool Enabled { get; set; }
    public string Text { get; set; } = "Spektor";
    public WatermarkCorner Corner { get; set; } = WatermarkCorner.BottomRight;
    public double Opacity { get; set; } = 60;
    public double SizePercent { get; set; } = 4;
    public string Color { get; set; } = ImageEditColors.DefaultWatermark;

    public ImageWatermark Clone() => new()
    {
        Enabled = Enabled,
        Text = Text,
        Corner = Corner,
        Opacity = Opacity,
        SizePercent = SizePercent,
        Color = Color
    };
}

/// <summary>
/// Complete non-destructive edit state for one image. Everything here is JSON-serializable so it can be
/// saved as an app project and cloned as an undo snapshot. The source file is never touched by the state.
/// </summary>
public sealed class ImageEditState
{
    /// <summary>Crop rectangle in normalized source pixels (0..1). Default is the whole image.</summary>
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double CropWidth { get; set; } = 1;
    public double CropHeight { get; set; } = 1;

    /// <summary>Clockwise quarter turns: 0, 1 (90° right), 2, 3 (90° left).</summary>
    public int RotationQuarterTurns { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }

    /// <summary>Explicit output size in pixels. Null means the natural size after crop, rotation and flip.</summary>
    public int? ResizeWidth { get; set; }
    public int? ResizeHeight { get; set; }
    public bool LockAspect { get; set; } = true;

    public double Brightness { get; set; }
    public double Contrast { get; set; }
    public double Saturation { get; set; }
    public double Temperature { get; set; }
    public string Preset { get; set; } = ImageEditPresets.None;

    public bool RemoveBackground { get; set; }
    public double BackgroundTolerance { get; set; } = 20;

    public List<ImageAnnotation> Annotations { get; set; } = new();
    public ImageWatermark Watermark { get; set; } = new();

    /// <summary>"PNG", "JPEG" or "WEBP".</summary>
    public string ExportFormat { get; set; } = ImageEditFormats.Png;

    public ImageEditState Clone()
    {
        var copy = (ImageEditState)MemberwiseClone();
        copy.Annotations = Annotations.Select(a => a.Clone()).ToList();
        copy.Watermark = Watermark.Clone();
        return copy;
    }

    /// <summary>True when no visual edit is active (export format does not count).</summary>
    [JsonIgnore]
    public bool HasVisualEdits =>
        Math.Abs(CropX) > 0.0001 || Math.Abs(CropY) > 0.0001 ||
        Math.Abs(CropWidth - 1) > 0.0001 || Math.Abs(CropHeight - 1) > 0.0001 ||
        RotationQuarterTurns != 0 || FlipHorizontal || FlipVertical ||
        ResizeWidth is > 0 || ResizeHeight is > 0 ||
        Math.Abs(Brightness) > 0.0001 || Math.Abs(Contrast) > 0.0001 ||
        Math.Abs(Saturation) > 0.0001 || Math.Abs(Temperature) > 0.0001 ||
        (Preset != ImageEditPresets.None && Preset != ImageEditPresets.Custom) ||
        RemoveBackground || Annotations.Count > 0 || Watermark.Enabled;
}

public static class ImageEditFormats
{
    public const string Png = "PNG";
    public const string Jpeg = "JPEG";
    public const string WebP = "WEBP";

    public static readonly IReadOnlyList<string> All = new[] { Png, Jpeg, WebP };

    /// <summary>Maps a file extension to an export format name.</summary>
    public static string FromExtension(string? pathOrExtension)
    {
        var ext = pathOrExtension ?? "";
        if (ext.StartsWith('.'))
        {
            ext = Path.GetExtension("x" + ext);
        }
        else if (ext.Contains('.') || ext.Contains('/') || ext.Contains('\\'))
        {
            ext = Path.GetExtension(ext);
        }

        return ext.Trim().ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or "jpg" or "jpeg" => Jpeg,
            ".webp" or "webp" => WebP,
            ".png" or "png" => Png,
            _ => ""
        };
    }

    /// <summary>Normalizes any accepted format text to PNG, JPEG or WEBP (default PNG).</summary>
    public static string Normalize(string? format) => (format ?? "").Trim().ToUpperInvariant() switch
    {
        "JPG" or "JPEG" => Jpeg,
        "WEBP" => WebP,
        _ => Png
    };

    public static string Extension(string? format) => Normalize(format) switch
    {
        Jpeg => ".jpg",
        WebP => ".webp",
        _ => ".png"
    };

    public static string DisplayName(string? format) => Normalize(format) switch
    {
        Jpeg => "JPEG (.jpg)",
        WebP => "WebP (.webp)",
        _ => "PNG (.png)"
    };
}

/// <summary>One color preset: selecting it sets the four adjustment sliders.</summary>
public sealed record ImageEditPreset(string Name, double Brightness, double Contrast, double Saturation, double Temperature);

public static class ImageEditPresets
{
    public const string None = "None";
    public const string Custom = "Custom";
    public const string Vivid = "Vivid";
    public const string Mono = "Mono";
    public const string Warm = "Warm";
    public const string Cool = "Cool";
    public const string Fade = "Fade";

    public static readonly IReadOnlyList<ImageEditPreset> All = new[]
    {
        new ImageEditPreset(None, 0, 0, 0, 0),
        new ImageEditPreset(Vivid, 6, 14, 24, 0),
        new ImageEditPreset(Mono, 0, 8, -100, 0),
        new ImageEditPreset(Warm, 4, 6, 10, 32),
        new ImageEditPreset(Cool, 4, 8, 4, -32),
        new ImageEditPreset(Fade, 10, -16, -18, 6)
    };

    public static bool IsKnown(string? name) => All.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static ImageEditPreset Find(string? name) =>
        All.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    /// <summary>Copies the preset's slider values into the state.</summary>
    public static void Apply(ImageEditState state, string name)
    {
        var preset = Find(name);
        state.Preset = preset.Name;
        state.Brightness = preset.Brightness;
        state.Contrast = preset.Contrast;
        state.Saturation = preset.Saturation;
        state.Temperature = preset.Temperature;
    }
}

/// <summary>Pure geometry, clamping and normalization helpers for the image editor.</summary>
public static class ImageEditMath
{
    public const int MaxOutputDimension = 16384;

    /// <summary>Clamps every state value to its valid range and fills missing resize dimensions.</summary>
    public static void Normalize(ImageEditState state, int sourceWidth, int sourceHeight)
    {
        ArgumentNullException.ThrowIfNull(state);

        state.CropWidth = Math.Clamp(double.IsFinite(state.CropWidth) ? state.CropWidth : 1, 0.005, 1);
        state.CropHeight = Math.Clamp(double.IsFinite(state.CropHeight) ? state.CropHeight : 1, 0.005, 1);
        state.CropX = Math.Clamp(double.IsFinite(state.CropX) ? state.CropX : 0, 0, 1 - state.CropWidth);
        state.CropY = Math.Clamp(double.IsFinite(state.CropY) ? state.CropY : 0, 0, 1 - state.CropHeight);

        state.RotationQuarterTurns = ((state.RotationQuarterTurns % 4) + 4) % 4;

        state.Brightness = Math.Clamp(Finite(state.Brightness), -100, 100);
        state.Contrast = Math.Clamp(Finite(state.Contrast), -100, 100);
        state.Saturation = Math.Clamp(Finite(state.Saturation), -100, 100);
        state.Temperature = Math.Clamp(Finite(state.Temperature), -100, 100);

        if (!ImageEditPresets.IsKnown(state.Preset) && !string.Equals(state.Preset, ImageEditPresets.Custom, StringComparison.OrdinalIgnoreCase))
        {
            state.Preset = ImageEditPresets.None;
        }
        else if (string.Equals(state.Preset, ImageEditPresets.Custom, StringComparison.OrdinalIgnoreCase))
        {
            state.Preset = ImageEditPresets.Custom;
        }
        else
        {
            state.Preset = ImageEditPresets.Find(state.Preset).Name;
        }

        state.BackgroundTolerance = Math.Clamp(Finite(state.BackgroundTolerance), 0, 100);

        var natural = NaturalSize(sourceWidth, sourceHeight, state);
        if (state.ResizeWidth is > 0 || state.ResizeHeight is > 0)
        {
            var width = state.ResizeWidth is > 0 ? state.ResizeWidth.Value : 0;
            var height = state.ResizeHeight is > 0 ? state.ResizeHeight.Value : 0;
            if (width <= 0 && height > 0)
            {
                width = (int)Math.Round(height * natural.Width / (double)Math.Max(1, natural.Height));
            }
            else if (height <= 0 && width > 0)
            {
                height = (int)Math.Round(width * natural.Height / (double)Math.Max(1, natural.Width));
            }

            state.ResizeWidth = Math.Clamp(width, 1, MaxOutputDimension);
            state.ResizeHeight = Math.Clamp(height, 1, MaxOutputDimension);
        }
        else
        {
            state.ResizeWidth = null;
            state.ResizeHeight = null;
        }

        state.ExportFormat = ImageEditFormats.Normalize(state.ExportFormat);

        state.Annotations ??= new List<ImageAnnotation>();
        state.Annotations = state.Annotations.Where(a => a is not null).ToList();
        foreach (var annotation in state.Annotations)
        {
            annotation.Id = string.IsNullOrWhiteSpace(annotation.Id) ? Guid.NewGuid().ToString("N") : annotation.Id;
            annotation.X = Math.Clamp(Finite(annotation.X), 0, 1);
            annotation.Y = Math.Clamp(Finite(annotation.Y), 0, 1);
            annotation.X2 = Math.Clamp(Finite(annotation.X2), 0, 1);
            annotation.Y2 = Math.Clamp(Finite(annotation.Y2), 0, 1);
            annotation.Width = Math.Clamp(Finite(annotation.Width), 0, 1 - annotation.X);
            annotation.Height = Math.Clamp(Finite(annotation.Height), 0, 1 - annotation.Y);
            annotation.Color = ImageEditColors.NormalizeHex(annotation.Color, ImageEditColors.DefaultAnnotation);
            annotation.ThicknessPercent = Math.Clamp(Finite(annotation.ThicknessPercent, 0.7), 0.1, 5);
            annotation.TextSizePercent = Math.Clamp(Finite(annotation.TextSizePercent, 5), 1, 30);
            annotation.Text = (annotation.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            if (annotation.Text.Length > 500)
            {
                annotation.Text = annotation.Text[..500];
            }

            if (annotation.Kind == ImageAnnotationKind.Text && annotation.Text.Length == 0)
            {
                annotation.Text = "Text";
            }
        }

        state.Watermark ??= new ImageWatermark();
        state.Watermark.Text ??= "";
        state.Watermark.Opacity = Math.Clamp(Finite(state.Watermark.Opacity, 60), 0, 100);
        state.Watermark.SizePercent = Math.Clamp(Finite(state.Watermark.SizePercent, 4), 1, 30);
        state.Watermark.Color = ImageEditColors.NormalizeHex(state.Watermark.Color, ImageEditColors.DefaultWatermark);
        if (!Enum.IsDefined(state.Watermark.Corner))
        {
            state.Watermark.Corner = WatermarkCorner.BottomRight;
        }
    }

    private static double Finite(double value, double fallback = 0) => double.IsFinite(value) ? value : fallback;

    /// <summary>Pixel size after crop and rotation (before any explicit resize).</summary>
    public static (int Width, int Height) NaturalSize(int sourceWidth, int sourceHeight, ImageEditState state)
    {
        var sw = Math.Max(1, sourceWidth);
        var sh = Math.Max(1, sourceHeight);
        var cw = Math.Max(1, (int)Math.Round(sw * Math.Clamp(state.CropWidth, 0.005, 1)));
        var ch = Math.Max(1, (int)Math.Round(sh * Math.Clamp(state.CropHeight, 0.005, 1)));
        return state.RotationQuarterTurns % 2 != 0 ? (ch, cw) : (cw, ch);
    }

    /// <summary>Final output pixel size: explicit resize when set, otherwise the natural size.</summary>
    public static (int Width, int Height) OutputSize(int sourceWidth, int sourceHeight, ImageEditState state)
    {
        var natural = NaturalSize(sourceWidth, sourceHeight, state);
        var width = state.ResizeWidth is > 0 ? state.ResizeWidth.Value : natural.Width;
        var height = state.ResizeHeight is > 0 ? state.ResizeHeight.Value : natural.Height;
        return (Math.Clamp(width, 1, MaxOutputDimension), Math.Clamp(height, 1, MaxOutputDimension));
    }

    /// <summary>Crop rectangle in source pixels, always at least 1x1 and inside the source.</summary>
    public static (int X, int Y, int Width, int Height) CropPixels(int sourceWidth, int sourceHeight, ImageEditState state)
    {
        var sw = Math.Max(1, sourceWidth);
        var sh = Math.Max(1, sourceHeight);
        var x = Math.Clamp((int)Math.Floor(state.CropX * sw), 0, sw - 1);
        var y = Math.Clamp((int)Math.Floor(state.CropY * sh), 0, sh - 1);
        var w = Math.Clamp((int)Math.Round(state.CropWidth * sw), 1, sw - x);
        var h = Math.Clamp((int)Math.Round(state.CropHeight * sh), 1, sh - y);
        return (x, y, w, h);
    }

    /// <summary>
    /// Maps a point in current output normalized coordinates back to source normalized coordinates,
    /// undoing flips, rotation and the current crop. Used by the crop tool when the image is rotated or flipped.
    /// </summary>
    public static (double X, double Y) MapOutputToSourceNormalized(ImageEditState state, double nx, double ny)
    {
        nx = Math.Clamp(nx, 0, 1);
        ny = Math.Clamp(ny, 0, 1);

        if (state.FlipHorizontal)
        {
            nx = 1 - nx;
        }

        if (state.FlipVertical)
        {
            ny = 1 - ny;
        }

        double u;
        double v;
        switch (state.RotationQuarterTurns % 4)
        {
            case 1:
                u = ny;
                v = 1 - nx;
                break;
            case 2:
                u = 1 - nx;
                v = 1 - ny;
                break;
            case 3:
                u = 1 - ny;
                v = nx;
                break;
            default:
                u = nx;
                v = ny;
                break;
        }

        return (state.CropX + u * state.CropWidth, state.CropY + v * state.CropHeight);
    }

    /// <summary>Maps a source normalized point forward through crop, rotation and flips into output normalized coordinates.</summary>
    public static (double X, double Y) MapSourceToOutputNormalized(ImageEditState state, double sx, double sy)
    {
        var u = Math.Clamp((sx - state.CropX) / Math.Max(0.0001, state.CropWidth), 0, 1);
        var v = Math.Clamp((sy - state.CropY) / Math.Max(0.0001, state.CropHeight), 0, 1);

        double nx;
        double ny;
        switch (state.RotationQuarterTurns % 4)
        {
            case 1:
                nx = 1 - v;
                ny = u;
                break;
            case 2:
                nx = 1 - u;
                ny = 1 - v;
                break;
            case 3:
                nx = v;
                ny = 1 - u;
                break;
            default:
                nx = u;
                ny = v;
                break;
        }

        if (state.FlipHorizontal)
        {
            nx = 1 - nx;
        }

        if (state.FlipVertical)
        {
            ny = 1 - ny;
        }

        return (nx, ny);
    }

    /// <summary>Sets a new crop from two points in source normalized coordinates. The result is clamped to the source.</summary>
    public static void SetCropFromSourcePoints(ImageEditState state, double ax, double ay, double bx, double by)
    {
        var x1 = Math.Clamp(Math.Min(ax, bx), 0, 1);
        var y1 = Math.Clamp(Math.Min(ay, by), 0, 1);
        var x2 = Math.Clamp(Math.Max(ax, bx), 0, 1);
        var y2 = Math.Clamp(Math.Max(ay, by), 0, 1);
        state.CropX = x1;
        state.CropY = y1;
        state.CropWidth = Math.Max(0.005, x2 - x1);
        state.CropHeight = Math.Max(0.005, y2 - y1);
        if (state.CropX + state.CropWidth > 1)
        {
            state.CropX = Math.Max(0, 1 - state.CropWidth);
        }

        if (state.CropY + state.CropHeight > 1)
        {
            state.CropY = Math.Max(0, 1 - state.CropHeight);
        }
    }

    /// <summary>Resets the crop to the full image.</summary>
    public static void ResetCrop(ImageEditState state)
    {
        state.CropX = 0;
        state.CropY = 0;
        state.CropWidth = 1;
        state.CropHeight = 1;
    }

    /// <summary>
    /// Applies a resize edit from one dimension. With LockAspect the other dimension follows the natural
    /// aspect ratio of the cropped, rotated image.
    /// </summary>
    public static void ApplyResizeEdit(ImageEditState state, int sourceWidth, int sourceHeight, bool editWidth, int value)
    {
        var natural = NaturalSize(sourceWidth, sourceHeight, state);
        var current = OutputSize(sourceWidth, sourceHeight, state);
        var clamped = Math.Clamp(value, 1, MaxOutputDimension);
        if (editWidth)
        {
            var width = clamped;
            var height = state.LockAspect
                ? Math.Clamp((int)Math.Round(width * natural.Height / (double)Math.Max(1, natural.Width)), 1, MaxOutputDimension)
                : current.Height;
            state.ResizeWidth = width;
            state.ResizeHeight = height;
        }
        else
        {
            var height = clamped;
            var width = state.LockAspect
                ? Math.Clamp((int)Math.Round(height * natural.Width / (double)Math.Max(1, natural.Height)), 1, MaxOutputDimension)
                : current.Width;
            state.ResizeWidth = width;
            state.ResizeHeight = height;
        }
    }

    /// <summary>True when the explicit resize equals the natural size; clears the resize.</summary>
    public static bool ResizeIsNatural(ImageEditState state, int sourceWidth, int sourceHeight)
    {
        if (state.ResizeWidth is not > 0 && state.ResizeHeight is not > 0)
        {
            return true;
        }

        var natural = NaturalSize(sourceWidth, sourceHeight, state);
        var output = OutputSize(sourceWidth, sourceHeight, state);
        return natural.Width == output.Width && natural.Height == output.Height;
    }

    /// <summary>
    /// Creates an annotation from two points in output normalized coordinates. Arrow keeps both points;
    /// Box becomes the bounding rectangle; Text sits at the first point.
    /// </summary>
    public static ImageAnnotation CreateAnnotation(ImageAnnotationKind kind, double ax, double ay, double bx, double by, string? color = null)
    {
        var x1 = Math.Clamp(ax, 0, 1);
        var y1 = Math.Clamp(ay, 0, 1);
        var x2 = Math.Clamp(bx, 0, 1);
        var y2 = Math.Clamp(by, 0, 1);
        var annotation = new ImageAnnotation
        {
            Kind = kind,
            Color = ImageEditColors.NormalizeHex(color, kind == ImageAnnotationKind.Text ? ImageEditColors.DefaultText : ImageEditColors.DefaultAnnotation)
        };

        if (kind == ImageAnnotationKind.Arrow)
        {
            annotation.X = x1;
            annotation.Y = y1;
            annotation.X2 = x2;
            annotation.Y2 = y2;
        }
        else if (kind == ImageAnnotationKind.Box)
        {
            annotation.X = Math.Min(x1, x2);
            annotation.Y = Math.Min(y1, y2);
            annotation.Width = Math.Abs(x2 - x1);
            annotation.Height = Math.Abs(y2 - y1);
        }
        else
        {
            annotation.X = x1;
            annotation.Y = y1;
            annotation.Text = "Text";
        }

        return annotation;
    }

    /// <summary>Smallest drag distance (in normalized output units) that counts as a real arrow or box.</summary>
    public const double MinimumDragDistance = 0.012;

    public static bool IsUsableAnnotation(ImageAnnotation? annotation)
    {
        if (annotation is null)
        {
            return false;
        }

        return annotation.Kind switch
        {
            ImageAnnotationKind.Arrow => Distance(annotation.X, annotation.Y, annotation.X2, annotation.Y2) >= MinimumDragDistance,
            ImageAnnotationKind.Box => annotation.Width >= MinimumDragDistance && annotation.Height >= MinimumDragDistance,
            _ => true
        };
    }

    public static double Distance(double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
