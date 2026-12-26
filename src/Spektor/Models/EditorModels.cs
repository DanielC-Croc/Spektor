namespace Spektor.Models;

/// <summary>Aspect choice for the editor crop tool.</summary>
public enum CropAspect
{
    Original,
    Widescreen16x9,
    Vertical9x16,
    Square1x1,
    Free
}

/// <summary>How the crop box becomes the clip frame.</summary>
public enum CropFraming
{
    Crop,
    BlurFill,
    BlackBars
}

/// <summary>Hit targets of the crop box overlay.</summary>
public enum CropHandle
{
    None,
    Move,
    TopLeft,
    Top,
    TopRight,
    Right,
    BottomRight,
    Bottom,
    BottomLeft,
    Left
}

/// <summary>A rectangle in source pixels. Always even values inside the source frame.</summary>
public readonly record struct CropBox(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>The crop tool state for one clip (or the working selection).</summary>
public sealed record CropSettings(CropAspect Aspect, CropFraming Framing, CropBox Box)
{
    /// <summary>Full even frame: Original aspect, Crop framing, box covers the whole picture.</summary>
    public static CropSettings Default(int sourceWidth, int sourceHeight) =>
        new(CropAspect.Original, CropFraming.Crop, FullBoxOf(sourceWidth, sourceHeight));

    public static CropBox FullBoxOf(int sourceWidth, int sourceHeight) =>
        new(0, 0, Math.Max(2, sourceWidth & ~1), Math.Max(2, sourceHeight & ~1));

    public bool IsDefaultFor(int sourceWidth, int sourceHeight) =>
        Aspect == CropAspect.Original && Framing == CropFraming.Crop && Box == FullBoxOf(sourceWidth, sourceHeight);
}

/// <summary>One saved clip on the main track.</summary>
public sealed class EditorClip
{
    public int Id { get; init; }
    public int Number { get; init; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public CropSettings Crop { get; set; } = new(CropAspect.Original, CropFraming.Crop, default);

    public double Duration => Math.Max(0, EndSeconds - StartSeconds);

    public EditorClip Clone() => new()
    {
        Id = Id,
        Number = Number,
        StartSeconds = StartSeconds,
        EndSeconds = EndSeconds,
        Crop = Crop
    };
}

/// <summary>
/// One piece of the main video on the main track. StartSeconds/EndSeconds are its place on the edited
/// timeline; SourceStartSeconds is the first source second it plays. Moving a part changes only its timeline
/// place, and trimming an edge cuts the source range. The matching source end is SourceStartSeconds + Duration.
/// </summary>
public sealed class EditorMainSegment
{
    public int Id { get; init; }
    public int Number { get; set; } = 1;
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public double SourceStartSeconds { get; set; }
    public double Duration => Math.Max(0, EndSeconds - StartSeconds);
    public double SourceEndSeconds => SourceStartSeconds + Duration;

    public EditorMainSegment Clone() => new()
    {
        Id = Id,
        Number = Number,
        StartSeconds = StartSeconds,
        EndSeconds = EndSeconds,
        SourceStartSeconds = SourceStartSeconds
    };
}

/// <summary>What Copy puts on the editor clipboard: the clip length and its crop.</summary>
public sealed record ClipboardClip(double Duration, CropSettings Crop);

/// <summary>What a layer adds to the timeline.</summary>
public enum LayerKind
{
    Video,
    Audio,
    Text
}

/// <summary>Where a picture-in-picture video layer sits on the frame.</summary>
public enum PipCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    Center
}

/// <summary>Legacy text size presets, kept so old projects still read the same way.</summary>
public enum TextSizeOption
{
    Small,
    Medium,
    Large
}

/// <summary>Legacy text placement presets, kept so old projects still read the same way.</summary>
public enum TextPlacement
{
    Top,
    Center,
    Bottom
}

/// <summary>Basic sound effects for a layer, built from ffmpeg / mpv filters.</summary>
public enum LayerAudioFilter
{
    Off,
    BassBoost,
    Voice,
    TrebleBoost,
    LowPass,
    HighPass,
    Normalize
}

/// <summary>
/// One layer item on the editor timeline. Video and audio layers play a local file; text layers draw a title.
/// All times are on the source timeline. SourceInSeconds is the first used second of the layer file.
/// A video or audio layer may have an empty SourcePath until media is added to it.
/// </summary>
public sealed class EditorLayer
{
    public int Id { get; set; }
    public LayerKind Kind { get; init; }
    public string Name { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string SourceFileName { get; set; } = "";
    public double SourceDurationSeconds { get; set; }
    public bool SourceHasVideo { get; set; }
    public bool SourceHasAudio { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public double SourceInSeconds { get; set; }
    public double Volume { get; set; } = 100;
    public bool Muted { get; set; }
    public bool Hidden { get; set; }
    public PipCorner PipCorner { get; set; } = PipCorner.BottomRight;
    public int PipWidthPercent { get; set; } = 30;

    // Text object. Pixel fields are in source-video pixels. TextX / TextY below zero mean the legacy auto placement.
    public string Text { get; set; } = "Title";
    public TextSizeOption TextSize { get; set; } = TextSizeOption.Medium;
    public TextPlacement TextPlacement { get; set; } = TextPlacement.Bottom;
    public string TextColor { get; set; } = "Paper";
    public int TextPixelSize { get; set; }
    public double TextX { get; set; } = -1;
    public double TextY { get; set; } = -1;
    public string TextFont { get; set; } = "Segoe UI";
    public bool TextBold { get; set; } = true;
    public string TextBackgroundColor { get; set; } = "#000000";
    public double TextBackgroundOpacity { get; set; } = 35;

    // Sound effects for this layer's audio (video layer sound included).
    public double AudioSpeed { get; set; } = 1.0;
    public double AudioPitchSemitones { get; set; }
    public LayerAudioFilter AudioFilter { get; set; } = LayerAudioFilter.Off;

    public double TimelineDuration => Math.Max(0, EndSeconds - StartSeconds);

    /// <summary>True for a video or audio layer that has no media file yet.</summary>
    public bool IsEmptyMedia => Kind != LayerKind.Text && string.IsNullOrWhiteSpace(SourcePath);

    /// <summary>Last source second this item can use. Text layers are limited only by the timeline.</summary>
    public double SourceOutSeconds => SourceDurationSeconds > 0
        ? Math.Min(SourceDurationSeconds, SourceInSeconds + TimelineDuration * Math.Max(0.1, AudioSpeed))
        : SourceInSeconds + TimelineDuration;

    public EditorLayer Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        Name = Name,
        SourcePath = SourcePath,
        SourceFileName = SourceFileName,
        SourceDurationSeconds = SourceDurationSeconds,
        SourceHasVideo = SourceHasVideo,
        SourceHasAudio = SourceHasAudio,
        SourceWidth = SourceWidth,
        SourceHeight = SourceHeight,
        StartSeconds = StartSeconds,
        EndSeconds = EndSeconds,
        SourceInSeconds = SourceInSeconds,
        Volume = Volume,
        Muted = Muted,
        Hidden = Hidden,
        PipCorner = PipCorner,
        PipWidthPercent = PipWidthPercent,
        Text = Text,
        TextSize = TextSize,
        TextPlacement = TextPlacement,
        TextColor = TextColor,
        TextPixelSize = TextPixelSize,
        TextX = TextX,
        TextY = TextY,
        TextFont = TextFont,
        TextBold = TextBold,
        TextBackgroundColor = TextBackgroundColor,
        TextBackgroundOpacity = TextBackgroundOpacity,
        AudioSpeed = AudioSpeed,
        AudioPitchSemitones = AudioPitchSemitones,
        AudioFilter = AudioFilter
    };
}

/// <summary>One clip sent to the clip export dialog. Start and end are source seconds; TimelineStartSeconds is the matching edited-timeline start for layers (null uses StartSeconds).</summary>
public sealed record ClipExportRequestItem(int ClipNumber, double StartSeconds, double EndSeconds, CropSettings Crop, double? TimelineStartSeconds = null);

/// <summary>A clip export run: the source file, one or more clips and the timeline layers.</summary>
public sealed record ClipExportRequest(
    string SourcePath,
    IReadOnlyList<ClipExportRequestItem> Clips,
    IReadOnlyList<EditorLayer>? Layers = null);

/// <summary>Layer and text color names shared by the properties panel, the preview and the export.</summary>
public static class LayerTextColors
{
    public const string Paper = "Paper";
    public const string Signal = "Signal";
    public const string Ink = "Ink";
    public const string DefaultBackground = "#000000";

    public static string Label(string? color) => color switch
    {
        Signal => "Orange",
        Ink => "Ink",
        _ => "Paper"
    };

    /// <summary>Six hex digits for ffmpeg (no #). Plain hex colors pass through; names map to their palette value.</summary>
    public static string Hex(string? color)
    {
        var cleaned = (color ?? "").Trim();
        if (cleaned.StartsWith('#'))
        {
            cleaned = cleaned[1..];
        }

        if (cleaned.Length == 8 && cleaned.All(Uri.IsHexDigit))
        {
            cleaned = cleaned[2..];
        }

        if (cleaned.Length == 6 && cleaned.All(Uri.IsHexDigit))
        {
            return cleaned.ToUpperInvariant();
        }

        return color?.Trim() switch
        {
            Signal => "FF9B4F",
            Ink => "101216",
            _ => "F4F1EA"
        };
    }

    /// <summary>Normalizes any accepted color (name or hex) to "#RRGGBB". Bad values return the fallback.</summary>
    public static string NormalizeHex(string? color, string fallback = Paper)
    {
        var painted = (color ?? "").Trim();
        if (painted.StartsWith('#'))
        {
            painted = painted[1..];
        }

        if (painted.Length == 8 && painted.All(Uri.IsHexDigit))
        {
            painted = painted[2..];
        }

        if (painted.Length == 6 && painted.All(Uri.IsHexDigit))
        {
            return "#" + painted.ToUpperInvariant();
        }

        var fallbackHex = (fallback ?? "").Trim();
        if (fallbackHex.StartsWith('#'))
        {
            fallbackHex = fallbackHex[1..];
        }

        if (fallbackHex.Length == 8 && fallbackHex.All(Uri.IsHexDigit))
        {
            fallbackHex = fallbackHex[2..];
        }

        if (fallbackHex.Length == 6 && fallbackHex.All(Uri.IsHexDigit))
        {
            return "#" + fallbackHex.ToUpperInvariant();
        }

        return fallback switch
        {
            Signal => "#FF9B4F",
            Ink => "#101216",
            _ => "#F4F1EA"
        };
    }
}
