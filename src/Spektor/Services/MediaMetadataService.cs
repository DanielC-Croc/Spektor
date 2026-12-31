using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>One editable metadata row: a tag name and its value.</summary>
public sealed class MetadataTag
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>Everything the Details window shows for one file: editable tags, read-only tags and file info.</summary>
public sealed class MediaMetadataSnapshot
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FormatLabel { get; set; } = "";
    public bool IsImage { get; set; }
    public string WriterKind { get; set; } = "none";
    public bool CanEditTags { get; set; }
    public bool CanAddTags { get; set; }
    public bool KeyEditable { get; set; } = true;
    public string WriteHint { get; set; } = "";
    public string? Error { get; set; }
    public List<MetadataTag> Tags { get; set; } = new();
    public List<MetadataTag> ExtraTags { get; set; } = new();
    public List<MetadataTag> Info { get; set; } = new();
    public List<MetadataSection> Sections { get; set; } = new();
}

/// <summary>One read-only section of image metadata in the Details window, for example Location or EXIF tags.</summary>
public sealed class MetadataSection
{
    public string Title { get; set; } = "";
    public string Hint { get; set; } = "";
    public int Order { get; set; }
    public List<MetadataTag> Rows { get; set; } = new();
    public string ActionLabel { get; set; } = "";
    public string ActionUrl { get; set; } = "";
}

/// <summary>An expected metadata read/write failure with a user-readable message.</summary>
public sealed class MetadataWriteException : Exception
{
    public MetadataWriteException(string message) : base(message)
    {
    }
}

/// <summary>
/// Reads and writes file metadata without extra packages: ffprobe/ffmpeg for media containers,
/// .NET imaging metadata for JPEG and TIFF, and PNG text chunks for PNG. Every write goes to a
/// temporary file in the same folder and replaces the target only after it is complete.
/// </summary>
public static class MediaMetadataService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".tif", ".tiff", ".bmp", ".gif", ".ico", ".webp", ".svg"
    };

    private static readonly string[] ImageFieldOrder =
    {
        "title", "author", "comment", "subject", "keywords", "copyright", "software", "date", "make", "model"
    };

    private static readonly Dictionary<string, ushort[]> ImageFieldQueries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["title"] = new ushort[] { 40091 },
        ["author"] = new ushort[] { 315 },
        ["comment"] = new ushort[] { 270, 40092 },
        ["subject"] = new ushort[] { 40095 },
        ["keywords"] = new ushort[] { 40094 },
        ["copyright"] = new ushort[] { 33432 },
        ["software"] = new ushort[] { 305 },
        ["date"] = new ushort[] { 306 },
        ["make"] = new ushort[] { 271 },
        ["model"] = new ushort[] { 272 }
    };

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly string[] MovExtensions = { ".mp4", ".m4v", ".m4a", ".mov", ".3gp", ".3g2" };

    internal const int LocationSectionOrder = 10;
    internal const int CameraSectionOrder = 20;
    internal const int XmpSectionOrder = 30;
    internal const int IptcSectionOrder = 40;
    internal const int IccSectionOrder = 50;
    internal const int ExifTagsSectionOrder = 60;
    internal const int FormatSectionOrder = 70;
    internal const string LocationSectionTitle = "Location";

    public static bool IsImagePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && ImageExtensions.Contains(Path.GetExtension(path));

    // =====================================================================
    // Read-only detail sections shared by the EXIF and container readers
    // =====================================================================

    internal static MetadataSection GetOrAddSection(MediaMetadataSnapshot snapshot, string title, int order, string hint = "")
    {
        foreach (var section in snapshot.Sections)
        {
            if (section.Title.Equals(title, StringComparison.OrdinalIgnoreCase))
            {
                return section;
            }
        }

        var created = new MetadataSection { Title = title, Hint = hint, Order = order };
        snapshot.Sections.Add(created);
        return created;
    }

    internal static void AddSectionRow(MetadataSection section, string key, string value)
    {
        var cleanKey = (key ?? "").Trim();
        var text = (value ?? "").Trim();
        if (cleanKey.Length == 0 || text.Length == 0)
        {
            return;
        }

        if (section.Rows.Any(row => row.Key.Equals(cleanKey, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        section.Rows.Add(new MetadataTag { Key = cleanKey, Value = text });
    }

    internal static void AddLocationRow(MediaMetadataSnapshot snapshot, string key, string value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            return;
        }

        var section = GetOrAddSection(snapshot, LocationSectionTitle, LocationSectionOrder, "Where the photo was taken, from the location data stored in the file.");
        AddSectionRow(section, key, text);
    }

    internal static void SetLocationMap(MediaMetadataSnapshot snapshot, double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            return;
        }

        var section = GetOrAddSection(snapshot, LocationSectionTitle, LocationSectionOrder, "Where the photo was taken, from the location data stored in the file.");
        if (section.ActionUrl.Length > 0)
        {
            return;
        }

        section.ActionLabel = "Show on map";
        section.ActionUrl = string.Create(
            CultureInfo.InvariantCulture,
            $"https://www.openstreetmap.org/?mlat={latitude:0.######}&mlon={longitude:0.######}#map=15/{latitude:0.######}/{longitude:0.######}");
    }

    // =====================================================================
    // Reading
    // =====================================================================

    public static MediaMetadataSnapshot Read(string filePath, AppSettings settings)
    {
        settings ??= new AppSettings();
        var path = (filePath ?? "").Trim();
        var snapshot = new MediaMetadataSnapshot
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            FormatLabel = "File"
        };

        if (path.Length == 0 || !File.Exists(path))
        {
            snapshot.Error = "The file is no longer at this location.";
            snapshot.WriteHint = "Close the window and open the file again.";
            return snapshot;
        }

        snapshot.Info.Add(new MetadataTag { Key = "File name", Value = snapshot.FileName });
        snapshot.Info.Add(new MetadataTag { Key = "Folder", Value = Path.GetDirectoryName(path) ?? "" });
        snapshot.Info.Add(new MetadataTag { Key = "File size", Value = DescribeSize(SafeLength(path)) });
        snapshot.Info.Add(new MetadataTag { Key = "Modified", Value = DescribeModified(path) });
        snapshot.Info.Add(new MetadataTag { Key = "Created", Value = DescribeCreated(path) });
        snapshot.Info.Add(new MetadataTag { Key = "File type", Value = Path.GetExtension(path).TrimStart('.').ToUpperInvariant() });

        if (IsImagePath(path))
        {
            ReadImage(path, settings, snapshot);
            return snapshot;
        }

        ReadMedia(path, settings, snapshot);
        return snapshot;
    }

    private static void ReadImage(string path, AppSettings settings, MediaMetadataSnapshot snapshot)
    {
        snapshot.IsImage = true;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var binaries = BinaryLocator.Resolve(settings);

        switch (extension)
        {
            case ".png":
                snapshot.FormatLabel = "PNG image";
                ReadPng(path, snapshot);
                return;

            case ".jpg":
            case ".jpeg":
            case ".jpe":
            case ".jfif":
                snapshot.FormatLabel = "JPEG image";
                ReadWpfImage(path, "jpeg", snapshot);
                ExifDetails.AddPhotoDetails(path, snapshot);
                ImageMetadataExtras.AddDetails(path, snapshot);
                return;

            case ".tif":
            case ".tiff":
                snapshot.FormatLabel = "TIFF image";
                ReadWpfImage(path, "tiff", snapshot);
                ExifDetails.AddPhotoDetails(path, snapshot);
                ImageMetadataExtras.AddDetails(path, snapshot);
                return;

            case ".bmp":
                snapshot.FormatLabel = "Bitmap image";
                break;

            case ".gif":
                snapshot.FormatLabel = "GIF image";
                break;

            case ".ico":
                snapshot.FormatLabel = "Icon image";
                break;

            case ".webp":
                snapshot.FormatLabel = "WebP image";
                break;

            case ".svg":
                snapshot.FormatLabel = "SVG vector image";
                snapshot.WriteHint = "SVG files are read-only here. Spektor does not change SVG files.";
                ReadSvgInfo(path, snapshot);
                return;

            default:
                snapshot.FormatLabel = "Image";
                break;
        }

        snapshot.WriteHint = "This image format is read-only here. Convert it to PNG or JPEG in the image editor to edit metadata.";
        ReadBasicImageInfo(path, snapshot);
        if (binaries.HasFfprobe)
        {
            TryReadFfprobeImageDetails(path, binaries.FfprobePath!, snapshot);
        }

        ExifDetails.AddPhotoDetails(path, snapshot);
        ImageMetadataExtras.AddDetails(path, snapshot);
    }

    private static void ReadPng(string path, MediaMetadataSnapshot snapshot)
    {
        snapshot.WriterKind = "png";
        snapshot.CanEditTags = true;
        snapshot.CanAddTags = true;
        snapshot.KeyEditable = true;
        snapshot.WriteHint = "PNG tags are stored as text chunks. Pixels are not changed when you save.";

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (IsIoError(ex))
        {
            snapshot.Error = "The PNG file could not be read: " + ex.Message;
            snapshot.WriteHint = "Nothing can be saved right now.";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

        if (!TryReadPngHeaderAndTags(bytes, out var width, out var height, out var bitDepth, out var colorType, out var tags))
        {
            snapshot.Error = "This file is not a valid PNG image.";
            snapshot.WriteHint = "Nothing can be saved right now.";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

                    snapshot.Tags = tags;
        snapshot.Info.Add(new MetadataTag { Key = "Dimensions", Value = $"{width} x {height}" });
        snapshot.Info.Add(new MetadataTag { Key = "Aspect ratio", Value = ComputeAspectRatio(width, height) });
        snapshot.Info.Add(new MetadataTag { Key = "Bit depth", Value = $"{bitDepth} bit" });
        snapshot.Info.Add(new MetadataTag { Key = "Color type", Value = DescribePngColorType(colorType) });

        ExifDetails.AddPhotoDetails(path, snapshot, bytes);
        ImageMetadataExtras.AddDetails(path, snapshot, bytes);
    }

    private static void ReadWpfImage(string path, string writerKind, MediaMetadataSnapshot snapshot)
    {
        snapshot.WriterKind = writerKind;
        snapshot.CanEditTags = true;
        snapshot.CanAddTags = false;
        snapshot.KeyEditable = false;
        snapshot.WriteHint = writerKind == "jpeg"
            ? "Saving re-encodes a JPEG at quality 95 with these fields. Other embedded metadata is kept where the image codec supports it."
            : "Saving re-encodes a TIFF with these fields. Other embedded metadata is kept where the image codec supports it.";

        BitmapMetadata? metadata = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            metadata = frame.Metadata as BitmapMetadata;
            snapshot.Info.Add(new MetadataTag { Key = "Dimensions", Value = $"{frame.PixelWidth} x {frame.PixelHeight}" });
            AddInfoRow(snapshot.Info, "Aspect ratio", ComputeAspectRatio(frame.PixelWidth, frame.PixelHeight));
            if (frame.DpiX > 0 && frame.DpiY > 0)
            {
                snapshot.Info.Add(new MetadataTag { Key = "Resolution", Value = $"{frame.DpiX:0.#} x {frame.DpiY:0.#} DPI" });
            }

            snapshot.Info.Add(new MetadataTag { Key = "Pixel format", Value = frame.Format.ToString() });
        }
        catch (Exception ex) when (IsImageError(ex))
        {
            snapshot.Error = "This image could not be read: " + ex.Message;
            snapshot.WriteHint = "Saving is disabled because the image could not be decoded.";
            snapshot.CanEditTags = false;
            return;
        }

        var prefix = writerKind == "jpeg" ? "/app1/ifd/" : "/ifd/";
        foreach (var key in ImageFieldOrder)
        {
            var value = "";
            if (metadata is not null && ImageFieldQueries.TryGetValue(key, out var ids))
            {
                foreach (var id in ids)
                {
                    value = ReadImageQuery(metadata, $"{prefix}{{ushort={id}}}");
                    if (value.Length > 0)
                    {
                        break;
                    }
                }
            }

            snapshot.Tags.Add(new MetadataTag { Key = key, Value = value });
        }
    }

    private static string ReadImageQuery(BitmapMetadata metadata, string query)
    {
        try
        {
            var value = metadata.GetQuery(query);
            return value switch
            {
                null => "",
                string text => text.TrimEnd('\0').Trim(),
                string[] items => string.Join(", ", items.Where(item => !string.IsNullOrWhiteSpace(item))),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? ""
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException or IOException or FormatException)
        {
            return "";
        }
    }

    private static void ReadSvgInfo(string path, MediaMetadataSnapshot snapshot)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = 64L * 1024 * 1024
            };
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader, LoadOptions.None);
            var root = document.Root;
            if (root is null || root.Name.LocalName != "svg")
            {
                snapshot.Info.Add(new MetadataTag { Key = "SVG", Value = "The file has no SVG root element." });
                return;
            }

            var width = root.Attribute("width")?.Value?.Trim();
            var height = root.Attribute("height")?.Value?.Trim();
            var viewBox = root.Attribute("viewBox")?.Value?.Trim();
            if (!string.IsNullOrEmpty(width) || !string.IsNullOrEmpty(height))
            {
                var widthText = string.IsNullOrEmpty(width) ? "auto" : width;
                var heightText = string.IsNullOrEmpty(height) ? "auto" : height;
                snapshot.Info.Add(new MetadataTag { Key = "Dimensions", Value = $"{widthText} x {heightText}" });
            }
            else if (!string.IsNullOrEmpty(viewBox))
            {
                var parts = viewBox.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var boxWidth) &&
                    double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var boxHeight))
                {
                    snapshot.Info.Add(new MetadataTag
                    {
                        Key = "Dimensions",
                        Value = string.Create(CultureInfo.InvariantCulture, $"{boxWidth:0.##} x {boxHeight:0.##} (from viewBox)")
                    });
                }
            }

            if (!string.IsNullOrEmpty(viewBox))
            {
                snapshot.Info.Add(new MetadataTag { Key = "ViewBox", Value = viewBox });
            }

            var elementCount = document.Descendants().Count();
            snapshot.Info.Add(new MetadataTag { Key = "Elements", Value = elementCount.ToString(CultureInfo.InvariantCulture) });

            var title = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "title")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(title))
            {
                snapshot.ExtraTags.Add(new MetadataTag { Key = "Title", Value = title });
            }

            var description = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "desc")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(description))
            {
                snapshot.ExtraTags.Add(new MetadataTag { Key = "Description", Value = description });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException or ArgumentException)
        {
            snapshot.Info.Add(new MetadataTag { Key = "SVG", Value = "The SVG file could not be read: " + ex.Message });
        }
    }

    private static void ReadBasicImageInfo(string path, MediaMetadataSnapshot snapshot)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            snapshot.Info.Add(new MetadataTag { Key = "Dimensions", Value = $"{frame.PixelWidth} x {frame.PixelHeight}" });
            AddInfoRow(snapshot.Info, "Aspect ratio", ComputeAspectRatio(frame.PixelWidth, frame.PixelHeight));
            AddInfoRow(snapshot.Info, "Pixel format", frame.Format.ToString());
            if (frame.DpiX > 0 && frame.DpiY > 0)
            {
                snapshot.Info.Add(new MetadataTag { Key = "Resolution", Value = $"{frame.DpiX:0.#} x {frame.DpiY:0.#} DPI" });
            }

            if (frame.Metadata is BitmapMetadata metadata && !string.IsNullOrWhiteSpace(metadata.Format))
            {
                snapshot.Info.Add(new MetadataTag { Key = "Codec", Value = metadata.Format });
            }
        }
        catch (Exception ex) when (IsImageError(ex))
        {
            snapshot.Info.Add(new MetadataTag { Key = "Preview", Value = "This image codec is not installed on this PC." });
        }
    }

    private static void TryReadFfprobeImageDetails(string path, string ffprobePath, MediaMetadataSnapshot snapshot)
    {
        try
        {
            var result = RunTool(ffprobePath, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, 15000, "ffprobe");
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            {
                return;
            }

            using var document = JsonDocument.Parse(result.StdOut);
            var root = document.RootElement;
            if (root.TryGetProperty("format", out var format))
            {
                foreach (var tag in ReadTagObject(format, "tags"))
                {
                    snapshot.ExtraTags.Add(tag);
                }
            }

            AddStreamExtraTags(root, snapshot);
            AddImageProbeInfo(root, snapshot);
        }
        catch (Exception ex) when (ex is MetadataWriteException or JsonException or IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ReadMedia(string path, AppSettings settings, MediaMetadataSnapshot snapshot)
    {
        var binaries = BinaryLocator.Resolve(settings);
        var isRiffAudio = Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".aiff" or ".aif" or ".aifc";
        snapshot.KeyEditable = true;

        if (!binaries.HasFfprobe)
        {
            snapshot.FormatLabel = "Media file";
            snapshot.Error = "ffprobe.exe was not found. Set its path in Settings to read and edit metadata.";
            snapshot.WriteHint = "Reading and writing metadata needs ffprobe.exe.";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

        ProcessResult probe;
        try
        {
            probe = RunTool(
                binaries.FfprobePath!,
                new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path },
                20000,
                "ffprobe");
        }
        catch (MetadataWriteException ex)
        {
            snapshot.FormatLabel = "Media file";
            snapshot.Error = ex.Message;
            snapshot.WriteHint = "Reading and writing metadata needs ffprobe.exe.";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

        if (probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.StdOut))
        {
            snapshot.FormatLabel = "Media file";
            snapshot.Error = "ffprobe could not read this file." + ShortenError(probe.StdErr);
            snapshot.WriteHint = "The file may use a format ffprobe does not understand.";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(probe.StdOut);
        }
        catch (JsonException ex)
        {
            snapshot.FormatLabel = "Media file";
            snapshot.Error = "ffprobe returned unreadable information: " + ex.Message;
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            var format = root.TryGetProperty("format", out var formatElement) && formatElement.ValueKind == JsonValueKind.Object
                ? formatElement
                : default;
            var formatName = JsonText(format, "format_name");
            var longName = JsonText(format, "long_name");
            snapshot.FormatLabel = DescribeContainer(formatName, longName);
            snapshot.Tags = ReadTagObject(format, "tags");

            AddStreamExtraTags(root, snapshot);

            var duration = ParseDouble(JsonText(format, "duration"));
            snapshot.Info.Add(new MetadataTag { Key = "Container", Value = string.IsNullOrWhiteSpace(longName) ? formatName : $"{longName} ({formatName})" });

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                snapshot.Info.Add(new MetadataTag { Key = "Streams", Value = streams.GetArrayLength().ToString(CultureInfo.InvariantCulture) });
                JsonElement? video = null;
                JsonElement? audio = null;
                var subtitleCount = 0;
                var subtitleLanguages = new List<string>();
                foreach (var stream in streams.EnumerateArray())
                {
                    var codecType = JsonText(stream, "codec_type");
                    var attachedPic = false;
                    if (stream.TryGetProperty("disposition", out var disposition) && disposition.ValueKind == JsonValueKind.Object && disposition.TryGetProperty("attached_pic", out var pic))
                    {
                        attachedPic = pic.ValueKind == JsonValueKind.Number && pic.GetInt32() != 0;
                    }

                    if (codecType == "video" && !attachedPic && video is null)
                    {
                        video = stream;
                    }
                    else if (codecType == "audio" && audio is null)
                    {
                        audio = stream;
                    }
                    else if (codecType == "subtitle")
                    {
                        subtitleCount++;
                        var language = StreamTag(stream, "language");
                        if (language.Length > 0 && !language.Equals("und", StringComparison.OrdinalIgnoreCase) && !subtitleLanguages.Contains(language, StringComparer.OrdinalIgnoreCase))
                        {
                            subtitleLanguages.Add(language);
                        }
                    }
                }

                if (video is { } videoStream)
                {
                    snapshot.Info.Add(new MetadataTag { Key = "Video", Value = DescribeVideoStream(videoStream) });
                    AddVideoDetailRows(videoStream, snapshot.Info);
                }

                if (audio is { } audioStream)
                {
                    snapshot.Info.Add(new MetadataTag { Key = "Audio", Value = DescribeAudioStream(audioStream) });
                    AddAudioDetailRows(audioStream, snapshot.Info);
                }

                snapshot.Info.Add(new MetadataTag
                {
                    Key = "Subtitles",
                    Value = subtitleCount == 0
                        ? "None"
                        : subtitleLanguages.Count > 0
                            ? $"{subtitleCount} ({string.Join(", ", subtitleLanguages)})"
                            : subtitleCount.ToString(CultureInfo.InvariantCulture)
                });
            }

            if (duration is > 0)
            {
                snapshot.Info.Add(new MetadataTag { Key = "Duration", Value = DescribeDuration(duration.Value) });
            }

            var bitRate = ParseDouble(JsonText(format, "bit_rate"));
            if (bitRate is > 0)
            {
                snapshot.Info.Add(new MetadataTag { Key = "Bit rate", Value = DescribeBitRate(bitRate.Value) });
            }

            AddInfoRow(snapshot.Info, "Start time", DescribeStartTime(format));
            AddInfoRow(snapshot.Info, "Creation time", TagValue(snapshot.Tags, "creation_time"));
            AddInfoRow(snapshot.Info, "Encoder", FirstNonEmpty(TagValue(snapshot.Tags, "encoder"), TagValue(snapshot.Tags, "writing_application")));
            AddInfoRow(snapshot.Info, "Major brand", TagValue(snapshot.Tags, "major_brand"));
            AddInfoRow(snapshot.Info, "Compatible brands", TagValue(snapshot.Tags, "compatible_brands"));
        }

        if (binaries.HasFfmpeg)
        {
            snapshot.WriterKind = "ffmpeg";
            snapshot.CanEditTags = true;
            snapshot.CanAddTags = true;
            snapshot.WriteHint = isRiffAudio
                ? "Tags are written into the audio container with ffmpeg. These formats keep standard tags such as title, artist, album, genre and comment; other tag names may be dropped. The audio is not re-encoded."
                : "Tags are written into the container with ffmpeg. Streams are copied, not re-encoded.";
        }
        else
        {
            snapshot.WriterKind = "none";
            snapshot.CanEditTags = false;
            snapshot.CanAddTags = false;
            snapshot.WriteHint = "ffmpeg.exe was not found, so tags cannot be saved. Set its path in Settings. Reading works with ffprobe.";
        }
    }

    private static List<MetadataTag> ReadTagObject(JsonElement parent, string propertyName)
    {
        var tags = new List<MetadataTag>();
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(propertyName, out var tagElement) || tagElement.ValueKind != JsonValueKind.Object)
        {
            return tags;
        }

        foreach (var property in tagElement.EnumerateObject())
        {
            var value = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString() ?? ""
                : property.Value.ToString();
            tags.Add(new MetadataTag { Key = property.Name, Value = value });
        }

        return tags;
    }

    private static void AddStreamExtraTags(JsonElement root, MediaMetadataSnapshot snapshot)
    {
        if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var stream in streams.EnumerateArray())
        {
            var index = JsonText(stream, "index");
            var type = JsonText(stream, "codec_type");
            foreach (var tag in ReadTagObject(stream, "tags"))
            {
                snapshot.ExtraTags.Add(new MetadataTag
                {
                    Key = $"Stream {index} ({type}) {tag.Key}",
                    Value = tag.Value
                });
            }
        }
    }

    private static string DescribeVideoStream(JsonElement stream)
    {
        var codec = JsonText(stream, "codec_name");
        var width = JsonText(stream, "width");
        var height = JsonText(stream, "height");
        var fps = FormatFrameRate(JsonText(stream, "avg_frame_rate"));
        if (fps.Length == 0)
        {
            fps = FormatFrameRate(JsonText(stream, "r_frame_rate"));
        }

        var parts = new List<string>();
        if (codec.Length > 0)
        {
            parts.Add(codec.ToUpperInvariant());
        }

        if (width.Length > 0 && height.Length > 0)
        {
            parts.Add($"{width} x {height}");
        }

        if (fps.Length > 0)
        {
            parts.Add(fps + " fps");
        }

        return string.Join(" · ", parts);
    }

    private static string DescribeAudioStream(JsonElement stream)
    {
        var codec = JsonText(stream, "codec_name");
        var channels = JsonText(stream, "channels");
        var sampleRate = JsonText(stream, "sample_rate");
        var parts = new List<string>();
        if (codec.Length > 0)
        {
            parts.Add(codec.ToUpperInvariant());
        }

        if (channels.Length > 0)
        {
            parts.Add(channels == "1" ? "mono" : channels == "2" ? "stereo" : channels + " channels");
        }

        if (sampleRate.Length > 0)
        {
            parts.Add(sampleRate + " Hz");
        }

        return string.Join(" · ", parts);
    }

    private static void AddVideoDetailRows(JsonElement stream, List<MetadataTag> info)
    {
        var codec = JsonText(stream, "codec_name");
        var longCodec = JsonText(stream, "codec_long_name");
        if (codec.Length > 0)
        {
            AddInfoRow(info, "Video codec", longCodec.Length > 0 && !longCodec.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                ? $"{codec.ToUpperInvariant()} ({longCodec})"
                : codec.ToUpperInvariant());
        }

        AddInfoRow(info, "Codec tag", DescribeCodecTag(stream));
        var profile = JsonText(stream, "profile");
        if (!profile.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            AddInfoRow(info, "Video profile", profile);
        }

        var width = ParsePositiveInt(JsonText(stream, "width"));
        var height = ParsePositiveInt(JsonText(stream, "height"));
        if (width > 0 && height > 0)
        {
            AddInfoRow(info, "Resolution", $"{width} x {height}");
            var displayAspect = JsonText(stream, "display_aspect_ratio");
            AddInfoRow(info, "Aspect ratio", IsValidRatio(displayAspect) ? displayAspect : ComputeAspectRatio(width, height));
        }

        var sampleAspect = JsonText(stream, "sample_aspect_ratio");
        if (IsValidRatio(sampleAspect))
        {
            AddInfoRow(info, "Pixel aspect ratio", sampleAspect == "1:1" ? "1:1 (square pixels)" : sampleAspect);
        }

        var averageRaw = JsonText(stream, "avg_frame_rate");
        var baseRaw = JsonText(stream, "r_frame_rate");
        var average = FormatFrameRate(averageRaw);
        var baseRate = FormatFrameRate(baseRaw);
        var frameRateRaw = average.Length > 0 ? averageRaw : baseRaw;
        AddInfoRow(info, "Frame rate", FormatFrameRateWithFraction(frameRateRaw));
        if (average.Length > 0 && baseRate.Length > 0 && !baseRate.Equals(average, StringComparison.Ordinal))
        {
            AddInfoRow(info, "Base frame rate", FormatFrameRateWithFraction(baseRaw));
        }

        var frameCount = ParsePositiveInt(JsonText(stream, "nb_frames"));
        if (frameCount > 0)
        {
            AddInfoRow(info, "Frame count", frameCount.ToString("N0", CultureInfo.InvariantCulture));
        }

        var videoBitRate = ParseDouble(JsonText(stream, "bit_rate"));
        if (videoBitRate is not > 0)
        {
            videoBitRate = ParseDouble(FirstNonEmpty(StreamTag(stream, "BPS"), StreamTag(stream, "BPS-eng")));
        }

        if (videoBitRate is > 0)
        {
            AddInfoRow(info, "Video bit rate", DescribeBitRate(videoBitRate.Value));
        }

        var pixelFormat = JsonText(stream, "pix_fmt");
        AddInfoRow(info, "Pixel format", pixelFormat);
        AddInfoRow(info, "Bit depth", DescribeVideoBitDepth(stream, pixelFormat));

        var transfer = JsonText(stream, "color_transfer");
        AddInfoRow(info, "Color space", DescribeColorName(JsonText(stream, "color_space")));
        AddInfoRow(info, "Color primaries", DescribeColorName(JsonText(stream, "color_primaries")));
        AddInfoRow(info, "Color transfer", DescribeColorName(transfer));
        AddInfoRow(info, "Color range", DescribeColorRange(JsonText(stream, "color_range")));
        AddInfoRow(info, "Scan", DescribeScan(JsonText(stream, "field_order")));
        AddInfoRow(info, "HDR", DescribeHdr(stream, transfer));
        AddInfoRow(info, "Rotation", DescribeRotation(stream));
    }

    private static void AddAudioDetailRows(JsonElement stream, List<MetadataTag> info)
    {
        var codec = JsonText(stream, "codec_name");
        var longCodec = JsonText(stream, "codec_long_name");
        if (codec.Length > 0)
        {
            AddInfoRow(info, "Audio codec", longCodec.Length > 0 && !longCodec.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                ? $"{codec.ToUpperInvariant()} ({longCodec})"
                : codec.ToUpperInvariant());
        }

        AddInfoRow(info, "Audio tag", DescribeCodecTag(stream));
        var profile = JsonText(stream, "profile");
        if (!profile.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            AddInfoRow(info, "Audio profile", profile);
        }

        var layout = JsonText(stream, "channel_layout");
        var channels = ParsePositiveInt(JsonText(stream, "channels"));
        if (channels > 0)
        {
            var channelText = channels == 1 ? "1 channel" : $"{channels} channels";
            if (layout.Length == 0 || layout.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                // Some containers (for example Matroska) omit channel_layout; name the common layouts.
                layout = channels switch
                {
                    1 => "mono",
                    2 => "stereo",
                    6 => "5.1",
                    8 => "7.1",
                    _ => ""
                };
            }

            var hasLayout = layout.Length > 0 && !layout.Equals("unknown", StringComparison.OrdinalIgnoreCase);
            AddInfoRow(info, "Channels", hasLayout ? $"{char.ToUpperInvariant(layout[0])}{layout[1..]} ({channelText})" : channelText);
        }
        else
        {
            AddInfoRow(info, "Channels", layout);
        }

        var sampleRate = ParsePositiveInt(JsonText(stream, "sample_rate"));
        if (sampleRate > 0)
        {
            AddInfoRow(info, "Sample rate", sampleRate.ToString("N0", CultureInfo.InvariantCulture) + " Hz");
        }

        var sampleFormat = JsonText(stream, "sample_fmt");
        AddInfoRow(info, "Sample format", sampleFormat);
        AddInfoRow(info, "Audio bit depth", DescribeAudioBitDepth(stream, sampleFormat));

        var audioBitRate = ParseDouble(JsonText(stream, "bit_rate"));
        if (audioBitRate is not > 0)
        {
            audioBitRate = ParseDouble(FirstNonEmpty(StreamTag(stream, "BPS"), StreamTag(stream, "BPS-eng")));
        }

        if (audioBitRate is > 0)
        {
            AddInfoRow(info, "Audio bit rate", DescribeBitRate(audioBitRate.Value));
        }

        var language = StreamTag(stream, "language");
        if (!language.Equals("und", StringComparison.OrdinalIgnoreCase))
        {
            AddInfoRow(info, "Language", language);
        }

        AddInfoRow(info, "Audio title", StreamTag(stream, "title"));
        AddInfoRow(info, "Audio encoder", StreamTag(stream, "encoder"));
    }

    private static void AddImageProbeInfo(JsonElement root, MediaMetadataSnapshot snapshot)
    {
        if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var format = root.TryGetProperty("format", out var formatElement) && formatElement.ValueKind == JsonValueKind.Object
            ? formatElement
            : default;
        var formatDuration = ParseDouble(JsonText(format, "duration"));
        var formatName = JsonText(format, "format_name");
        foreach (var stream in streams.EnumerateArray())
        {
            if (!JsonText(stream, "codec_type").Equals("video", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var codec = JsonText(stream, "codec_name");
            AddInfoRow(snapshot.Info, "Codec", codec.ToUpperInvariant(), onlyIfMissing: true);
            var width = ParsePositiveInt(JsonText(stream, "width"));
            var height = ParsePositiveInt(JsonText(stream, "height"));
            if (width > 0 && height > 0)
            {
                AddInfoRow(snapshot.Info, "Dimensions", $"{width} x {height}", onlyIfMissing: true);
                AddInfoRow(snapshot.Info, "Aspect ratio", ComputeAspectRatio(width, height), onlyIfMissing: true);
            }

            var pixelFormat = JsonText(stream, "pix_fmt");
            AddInfoRow(snapshot.Info, "Pixel format", pixelFormat, onlyIfMissing: true);
            AddInfoRow(snapshot.Info, "Bit depth", DescribeVideoBitDepth(stream, pixelFormat), onlyIfMissing: true);
            AddInfoRow(snapshot.Info, "Color space", DescribeColorName(JsonText(stream, "color_space")), onlyIfMissing: true);
            AddInfoRow(snapshot.Info, "Color range", DescribeColorRange(JsonText(stream, "color_range")), onlyIfMissing: true);

            // Frame rate, frame count and duration only make sense for an animated image. ffprobe reports
            // a nominal rate (for example 25 fps) even for one-frame GIF, WebP and BMP files.
            var frames = ParsePositiveInt(JsonText(stream, "nb_frames"));
            var animated = frames > 1 ||
                           codec.Contains("_anim", StringComparison.OrdinalIgnoreCase) ||
                           formatName.Contains("webp_anim", StringComparison.OrdinalIgnoreCase);
            if (animated)
            {
                if (frames > 1)
                {
                    AddInfoRow(snapshot.Info, "Frames", frames.ToString("N0", CultureInfo.InvariantCulture), onlyIfMissing: true);
                }

                if (formatDuration is > 0.05)
                {
                    AddInfoRow(snapshot.Info, "Duration", DescribeDuration(formatDuration.Value), onlyIfMissing: true);
                }

                var frameRateRaw = JsonText(stream, "avg_frame_rate");
                if (FormatFrameRate(frameRateRaw).Length == 0)
                {
                    frameRateRaw = JsonText(stream, "r_frame_rate");
                }

                AddInfoRow(snapshot.Info, "Frame rate", FormatFrameRateWithFraction(frameRateRaw), onlyIfMissing: true);
            }

            break;
        }
    }

    private static string DescribeCodecTag(JsonElement stream)
    {
        var tag = JsonText(stream, "codec_tag_string").Trim();
        // Containers such as Matroska have no four-character codec tag and ffprobe reports "[0][0][0][0]".
        return tag.Length == 0 || tag.All(character => character is '[' or ']' or '0' or ' ') ? "" : tag;
    }

    private static string DescribeStartTime(JsonElement format)
    {
        var start = ParseDouble(JsonText(format, "start_time"));
        return start is { } seconds && Math.Abs(seconds) >= 0.0005
            ? seconds.ToString("0.###", CultureInfo.InvariantCulture) + " s"
            : "";
    }

    private static string DescribeColorName(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            return "";
        }

        return text.ToLowerInvariant() switch
        {
            "unknown" or "unspecified" or "reserved" => "",
            "bt709" => "BT.709",
            "bt2020nc" or "bt2020c" or "bt2020-10" or "bt2020-12" => "BT.2020",
            "smpte170m" => "BT.601 (SMPTE 170M)",
            "bt470bg" => "BT.601 (PAL)",
            "smpte240m" => "BT.240M",
            "smpte2084" => "PQ (HDR10)",
            "arib-std-b67" => "HLG",
            "iec61966-2-1" => "sRGB",
            _ => text
        };
    }

    private static string DescribeColorRange(string raw) =>
        (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "tv" or "mpeg" or "limited" => "Limited (TV)",
            "pc" or "jpeg" or "full" => "Full (PC)",
            _ => ""
        };

    private static string DescribeScan(string raw) =>
        (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "progressive" => "Progressive",
            "tt" or "bb" or "tb" or "bt" => "Interlaced",
            _ => ""
        };

    private static string DescribeHdr(JsonElement stream, string transfer)
    {
        var transferName = (transfer ?? "").Trim().ToLowerInvariant();
        if (transferName == "smpte2084")
        {
            return "HDR10 / PQ";
        }

        if (transferName == "arib-std-b67")
        {
            return "HLG";
        }

        if (stream.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
        {
            foreach (var side in sideData.EnumerateArray())
            {
                var type = JsonText(side, "side_data_type");
                if (type.Contains("mastering display", StringComparison.OrdinalIgnoreCase) || type.Contains("content light level", StringComparison.OrdinalIgnoreCase))
                {
                    return "Mastering display / light metadata";
                }
            }
        }

        return "";
    }

    private static string DescribeRotation(JsonElement stream)
    {
        if (!stream.TryGetProperty("side_data_list", out var sideData) || sideData.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        foreach (var side in sideData.EnumerateArray())
        {
            var rotation = ParseDouble(JsonText(side, "rotation"));
            if (rotation is { } degrees && Math.Abs(degrees) > 0.001)
            {
                return degrees.ToString("0.#", CultureInfo.InvariantCulture) + "°";
            }
        }

        return "";
    }

    private static string DescribeVideoBitDepth(JsonElement stream, string pixelFormat)
    {
        foreach (var field in new[] { "bits_per_raw_sample", "bits_per_sample" })
        {
            var bits = ParsePositiveInt(JsonText(stream, field));
            if (bits > 0)
            {
                return $"{bits}-bit";
            }
        }

        var format = (pixelFormat ?? "").Trim().ToLowerInvariant();
        if (format.Length == 0)
        {
            return "";
        }

        if (format.Contains("f32", StringComparison.Ordinal))
        {
            return "32-bit float";
        }

        if (format.Contains("f64", StringComparison.Ordinal))
        {
            return "64-bit float";
        }

        foreach (var depth in new[] { 16, 14, 12, 10, 9 })
        {
            var tag = depth.ToString(CultureInfo.InvariantCulture);
            if (format.Contains("p" + tag, StringComparison.Ordinal) || format.Contains(tag + "le", StringComparison.Ordinal) || format.Contains(tag + "be", StringComparison.Ordinal))
            {
                return $"{depth}-bit";
            }
        }

        return format.StartsWith("gray", StringComparison.Ordinal) || format.StartsWith("yuv", StringComparison.Ordinal) ||
               format.StartsWith("yuva", StringComparison.Ordinal) || format.StartsWith("rgb", StringComparison.Ordinal) ||
               format.StartsWith("bgr", StringComparison.Ordinal) || format.StartsWith("gbr", StringComparison.Ordinal) ||
               format.StartsWith("nv", StringComparison.Ordinal) || format.StartsWith("pal", StringComparison.Ordinal) ||
               format.StartsWith("ya", StringComparison.Ordinal)
            ? "8-bit"
            : "";
    }

    private static string DescribeAudioBitDepth(JsonElement stream, string sampleFormat)
    {
        foreach (var field in new[] { "bits_per_sample", "bits_per_raw_sample" })
        {
            var bits = ParsePositiveInt(JsonText(stream, field));
            if (bits > 0)
            {
                return $"{bits}-bit";
            }
        }

        var format = (sampleFormat ?? "").Trim().ToLowerInvariant();
        if (format.StartsWith("flt", StringComparison.Ordinal))
        {
            return "32-bit float";
        }

        if (format.StartsWith("dbl", StringComparison.Ordinal))
        {
            return "64-bit float";
        }

        if (format.StartsWith("u8", StringComparison.Ordinal) || format.StartsWith("s8", StringComparison.Ordinal))
        {
            return "8-bit";
        }

        if (format.StartsWith("s16", StringComparison.Ordinal))
        {
            return "16-bit";
        }

        if (format.StartsWith("s32", StringComparison.Ordinal) || format.StartsWith("s24", StringComparison.Ordinal))
        {
            return format.StartsWith("s24", StringComparison.Ordinal) ? "24-bit" : "32-bit";
        }

        return format.StartsWith("s64", StringComparison.Ordinal) ? "64-bit" : "";
    }

    private static bool IsValidRatio(string ratio)
    {
        var text = (ratio ?? "").Trim();
        if (text.Length == 0 || text.Contains("N/A", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = text.Split(':');
        return parts.Length == 2 && ParsePositiveInt(parts[0]) > 0 && ParsePositiveInt(parts[1]) > 0;
    }

    private static string ComputeAspectRatio(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return "";
        }

        var a = width;
        var b = height;
        while (b != 0)
        {
            var remainder = a % b;
            a = b;
            b = remainder;
        }

        var divisor = Math.Max(1, a);
        var ratioWidth = width / divisor;
        var ratioHeight = height / divisor;
        return ratioWidth <= 32 && ratioHeight <= 32
            ? $"{ratioWidth}:{ratioHeight}"
            : (width / (double)height).ToString("0.00", CultureInfo.InvariantCulture) + ":1";
    }

    private static int ParsePositiveInt(string? text) =>
        int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 0;

    private static void AddInfoRow(List<MetadataTag> info, string key, string value, bool onlyIfMissing = false)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (onlyIfMissing && info.Any(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        info.Add(new MetadataTag { Key = key, Value = text });
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static string TagValue(IEnumerable<MetadataTag> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return (tag.Value ?? "").Trim();
            }
        }

        return "";
    }

    private static string StreamTag(JsonElement stream, string name)
    {
        if (!stream.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var property in tags.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.ToString();
            }
        }

        return "";
    }

    private static string DescribeContainer(string formatName, string longName)
    {
        if (formatName.Contains("mp4", StringComparison.OrdinalIgnoreCase) || formatName.Contains("mov", StringComparison.OrdinalIgnoreCase))
        {
            return "MP4 / QuickTime video";
        }

        if (formatName.Contains("matroska", StringComparison.OrdinalIgnoreCase) || formatName.Contains("webm", StringComparison.OrdinalIgnoreCase))
        {
            return "Matroska / WebM video";
        }

        if (formatName.Contains("mp3", StringComparison.OrdinalIgnoreCase))
        {
            return "MP3 audio";
        }

        if (formatName.Contains("flac", StringComparison.OrdinalIgnoreCase))
        {
            return "FLAC audio";
        }

        if (formatName.Contains("wav", StringComparison.OrdinalIgnoreCase))
        {
            return "WAV audio";
        }

        if (formatName.Contains("ogg", StringComparison.OrdinalIgnoreCase))
        {
            return "Ogg audio";
        }

        if (formatName.Contains("avi", StringComparison.OrdinalIgnoreCase))
        {
            return "AVI video";
        }

        return string.IsNullOrWhiteSpace(longName) ? "Media file" : longName;
    }

    // =====================================================================
    // Validation and saving
    // =====================================================================

    /// <summary>Trims and checks tag rows. Returns the rows to write, or null with an error message.</summary>
    public static List<MetadataTag>? NormalizeRows(IEnumerable<MetadataTag>? rows, MediaMetadataSnapshot snapshot, out string? error)
    {
        error = null;
        if (snapshot is null)
        {
            error = "Metadata is not ready yet.";
            return null;
        }

        if (!snapshot.CanEditTags)
        {
            error = snapshot.WriteHint.Length > 0 ? snapshot.WriteHint : "This format is read-only here.";
            return null;
        }

        var cleaned = new List<MetadataTag>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows ?? Enumerable.Empty<MetadataTag>())
        {
            var key = (row?.Key ?? "").Trim();
            var value = (row?.Value ?? "").Trim();
            if (key.Length == 0)
            {
                if (value.Length > 0)
                {
                    error = "Add a tag name for each value.";
                    return null;
                }

                continue;
            }

            if (key.Any(char.IsControl))
            {
                error = $"The tag name '{key}' contains an invalid character.";
                return null;
            }

            if (snapshot.WriterKind is "jpeg" or "tiff" && !ImageFieldQueries.ContainsKey(key))
            {
                error = $"'{key}' is not a supported field for this image format. Editable fields: {string.Join(", ", ImageFieldOrder)}.";
                return null;
            }

            if (snapshot.WriterKind == "png" && !IsValidPngKeyword(key))
            {
                error = $"The PNG tag name '{key}' is not valid. Use 1 to 79 printable Latin-1 characters, with no leading or trailing spaces.";
                return null;
            }

            if (snapshot.WriterKind == "ffmpeg" && key.Contains('='))
            {
                error = $"The tag name '{key}' cannot contain '='.";
                return null;
            }

            if (!seen.Add(key))
            {
                error = $"The tag '{key}' appears more than once.";
                return null;
            }

            if (string.Equals(key, "encoder", StringComparison.OrdinalIgnoreCase) && value.Length == 0)
            {
                error = "The encoder tag cannot be empty. Remove that row instead.";
                return null;
            }

            if (value.Length == 0)
            {
                // An empty value removes the tag from the saved file.
                continue;
            }

            cleaned.Add(new MetadataTag { Key = key, Value = value });
        }

        return cleaned;
    }

    public static void Save(string filePath, MediaMetadataSnapshot snapshot, IEnumerable<MetadataTag> rows, AppSettings settings)
    {
        settings ??= new AppSettings();
        var path = (filePath ?? "").Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            throw new MetadataWriteException("The file is no longer at this location.");
        }

        if (snapshot is null)
        {
            throw new MetadataWriteException("Metadata is not ready yet.");
        }

        var tags = NormalizeRows(rows, snapshot, out var error);
        if (tags is null)
        {
            throw new MetadataWriteException(error ?? "Check the tag rows.");
        }

        switch (snapshot.WriterKind)
        {
            case "png":
                SavePng(path, tags);
                break;

            case "jpeg":
            case "tiff":
                SaveWpfImage(path, snapshot.WriterKind, tags);
                break;

            case "ffmpeg":
                SaveWithFfmpeg(path, tags, settings);
                break;

            default:
                throw new MetadataWriteException(snapshot.WriteHint.Length > 0 ? snapshot.WriteHint : "This format is read-only here.");
        }
    }

    private static void SavePng(string path, List<MetadataTag> tags)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (IsIoError(ex))
        {
            throw new MetadataWriteException("The PNG file could not be read: " + ex.Message);
        }

        var output = WritePngTextTags(bytes, tags);
        if (output is null)
        {
            throw new MetadataWriteException("This file is not a valid PNG image.");
        }

        var temp = TempPathFor(path);
        try
        {
            File.WriteAllBytes(temp, output);
            ReplaceFile(temp, path);
        }
        catch (Exception ex) when (IsIoError(ex) || ex is NotSupportedException)
        {
            TryDelete(temp);
            throw new MetadataWriteException(DescribeReplaceError(path, ex));
        }
    }

    private static void SaveWpfImage(string path, string writerKind, List<MetadataTag> tags)
    {
        BitmapSource source;
        BitmapMetadata metadata;
        try
        {
            using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(read, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            source = frame;
            var format = writerKind == "jpeg" ? "jpg" : "tiff";
            metadata = CloneWritableMetadata(frame.Metadata as BitmapMetadata, format);
            var prefix = writerKind == "jpeg" ? "/app1/ifd/" : "/ifd/";
            var present = new HashSet<string>(tags.Select(tag => tag.Key), StringComparer.OrdinalIgnoreCase);

            foreach (var tag in tags)
            {
                if (!ImageFieldQueries.TryGetValue(tag.Key, out var ids))
                {
                    continue;
                }

                var written = 0;
                Exception? lastError = null;
                foreach (var id in ids)
                {
                    try
                    {
                        metadata.SetQuery($"{prefix}{{ushort={id}}}", tag.Value);
                        written++;
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException or FormatException)
                    {
                        lastError = ex;
                    }
                }

                if (written == 0)
                {
                    throw new MetadataWriteException($"The field '{tag.Key}' cannot be written for {writerKind.ToUpperInvariant()} images." + (lastError is null ? "" : " " + lastError.Message));
                }
            }

            // Fields the user cleared are removed from the cloned metadata as well.
            foreach (var pair in ImageFieldQueries)
            {
                if (present.Contains(pair.Key))
                {
                    continue;
                }

                foreach (var id in pair.Value)
                {
                    try
                    {
                        metadata.RemoveQuery($"{prefix}{{ushort={id}}}");
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException or FormatException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (IsImageError(ex) || IsIoError(ex))
        {
            throw new MetadataWriteException("The image could not be read for saving: " + ex.Message);
        }

        var temp = TempPathFor(path);
        try
        {
            using (var write = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                BitmapEncoder encoder = writerKind == "jpeg"
                    ? new JpegBitmapEncoder { QualityLevel = 95 }
                    : new TiffBitmapEncoder();
                BitmapFrame outputFrame;
                try
                {
                    outputFrame = BitmapFrame.Create(source, null, metadata, source is BitmapFrame { ColorContexts: { Count: > 0 } contexts } ? contexts : null);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    outputFrame = BitmapFrame.Create(source, null, metadata, null);
                }

                encoder.Frames.Add(outputFrame);
                encoder.Save(write);
            }

            ReplaceFile(temp, path);
        }
        catch (Exception ex) when (IsIoError(ex) || IsImageError(ex) || ex is NotSupportedException)
        {
            TryDelete(temp);
            throw new MetadataWriteException(DescribeReplaceError(path, ex));
        }
    }

    /// <summary>
    /// Returns a writable copy of the decoded metadata so unknown EXIF/XMP fields survive a save.
    /// Falls back to a fresh metadata object when the source has none or the codec cannot clone it.
    /// </summary>
    private static BitmapMetadata CloneWritableMetadata(BitmapMetadata? source, string format)
    {
        if (source is not null)
        {
            try
            {
                if (source.Clone() is BitmapMetadata cloned)
                {
                    return cloned;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException or InvalidCastException)
            {
            }
        }

        return new BitmapMetadata(format);
    }

    /// <summary>Builds the ffmpeg command line that remuxes the source with only the given container tags.</summary>
    public static List<string> BuildFfmpegMetadataArguments(string inputPath, string outputPath, IEnumerable<MetadataTag> tags)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-y",
            "-i", inputPath,
            "-map", "0",
            "-c", "copy",
            "-map_metadata", "-1"
        };

        var extension = Path.GetExtension(inputPath);
        if (MovExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            args.Add("-movflags");
            args.Add("use_metadata_tags+faststart");
        }

        foreach (var tag in tags ?? Enumerable.Empty<MetadataTag>())
        {
            var key = (tag?.Key ?? "").Trim();
            if (key.Length == 0)
            {
                continue;
            }

            args.Add("-metadata");
            args.Add(key + "=" + (tag?.Value ?? "").Trim());
        }

        args.Add(outputPath);
        return args;
    }

    private static void SaveWithFfmpeg(string path, List<MetadataTag> tags, AppSettings settings)
    {
        var binaries = BinaryLocator.Resolve(settings);
        if (!binaries.HasFfmpeg)
        {
            throw new MetadataWriteException("ffmpeg.exe was not found. Set its path in Settings to save tags.");
        }

        var temp = TempPathFor(path);
        try
        {
            var args = BuildFfmpegMetadataArguments(path, temp, tags);
            var result = RunTool(binaries.FfmpegPath!, args, 180000, "ffmpeg");
            if (result.ExitCode != 0)
            {
                throw new MetadataWriteException("ffmpeg could not write the new metadata." + ShortenError(result.StdErr));
            }

            if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                throw new MetadataWriteException("ffmpeg did not produce a new file. The original file was not changed.");
            }

            ReplaceFile(temp, path);
        }
        catch (MetadataWriteException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex) when (IsIoError(ex) || ex is NotSupportedException)
        {
            TryDelete(temp);
            throw new MetadataWriteException(DescribeReplaceError(path, ex));
        }
    }

    private static string DescribeReplaceError(string path, Exception ex)
    {
        var message = ex.Message;
        if (ex is IOException && (message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
                                  message.Contains("used by another process", StringComparison.OrdinalIgnoreCase)))
        {
            return "The file is in use by another program or playback. Stop playback or close the file, then try again. The original file was not changed.";
        }

        if (ex is UnauthorizedAccessException)
        {
            return "Windows denied access to the file or its folder. The original file was not changed.";
        }

        return $"The new metadata could not be written: {message} The original file was not changed.";
    }

    private static string TempPathFor(string targetPath)
    {
        var full = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(full) ?? ".";
        var extension = Path.GetExtension(full);
        return Path.Combine(directory, ".spektor-meta-" + Guid.NewGuid().ToString("N")[..10] + extension);
    }

    private static void ReplaceFile(string tempPath, string targetPath)
    {
        try
        {
            File.Replace(tempPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch (PlatformNotSupportedException)
        {
            File.Move(tempPath, targetPath, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (IsIoError(ex))
        {
        }
    }

    // =====================================================================
    // PNG text chunks
    // =====================================================================

    /// <summary>Reads the IHDR details and the tEXt, zTXt and iTXt tags from a PNG byte array.</summary>
    public static bool TryReadPngHeaderAndTags(byte[]? bytes, out int width, out int height, out int bitDepth, out int colorType, out List<MetadataTag> tags)
    {
        width = 0;
        height = 0;
        bitDepth = 0;
        colorType = 0;
        tags = new List<MetadataTag>();
        if (bytes is null || bytes.Length < 8 || !bytes.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return false;
        }

        var sawHeader = false;
        var sawEnd = false;
        long position = 8;
        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (position + 12 <= bytes.Length)
        {
            var length = ReadBigEndianInt32(bytes, (int)position);
            if (length < 0 || position + 12L + length > bytes.Length)
            {
                break;
            }

            var type = Encoding.ASCII.GetString(bytes, (int)position + 4, 4);
            var dataStart = (int)position + 8;
            switch (type)
            {
                case "IHDR":
                    if (length >= 13)
                    {
                        width = ReadBigEndianInt32(bytes, dataStart);
                        height = ReadBigEndianInt32(bytes, dataStart + 4);
                        bitDepth = bytes[dataStart + 8];
                        colorType = bytes[dataStart + 9];
                        sawHeader = width > 0 && height > 0;
                    }

                    break;

                case "tEXt":
                {
                    var data = bytes.AsSpan(dataStart, length);
                    var separator = data.IndexOf((byte)0);
                    if (separator > 0)
                    {
                        var key = Encoding.Latin1.GetString(data[..separator]);
                        var value = Encoding.Latin1.GetString(data[(separator + 1)..]);
                        AddPngTag(tags, lookup, key, value);
                    }

                    break;
                }

                case "zTXt":
                {
                    var data = bytes.AsSpan(dataStart, length);
                    var separator = data.IndexOf((byte)0);
                    if (separator > 0 && separator + 2 <= data.Length && data[separator + 1] == 0)
                    {
                        var key = Encoding.Latin1.GetString(data[..separator]);
                        var text = InflateText(data[(separator + 2)..], Encoding.Latin1);
                        if (text is not null)
                        {
                            AddPngTag(tags, lookup, key, text);
                        }
                    }

                    break;
                }

                case "iTXt":
                {
                    var data = bytes.AsSpan(dataStart, length);
                    var separator = data.IndexOf((byte)0);
                    if (separator > 0 && separator + 3 <= data.Length)
                    {
                        var key = Encoding.Latin1.GetString(data[..separator]);
                        var compressed = data[separator + 1] != 0;
                        var method = data[separator + 2];
                        var cursor = separator + 3;
                        var languageEnd = data[cursor..].IndexOf((byte)0);
                        if (languageEnd < 0)
                        {
                            break;
                        }

                        cursor += languageEnd + 1;
                        var translatedEnd = data[cursor..].IndexOf((byte)0);
                        if (translatedEnd < 0)
                        {
                            break;
                        }

                        cursor += translatedEnd + 1;
                        var textBytes = data[cursor..];
                        string? text;
                        if (compressed)
                        {
                            text = method == 0 ? InflateText(textBytes, Encoding.UTF8) : null;
                        }
                        else
                        {
                            text = Encoding.UTF8.GetString(textBytes);
                        }

                        if (text is not null)
                        {
                            AddPngTag(tags, lookup, key, text);
                        }
                    }

                    break;
                }

                case "IEND":
                    sawEnd = true;
                    break;
            }

            position += 12L + length;
            if (sawEnd)
            {
                break;
            }
        }

        return sawHeader && sawEnd;
    }

    /// <summary>Convenience wrapper that only returns PNG text tags.</summary>
    public static bool TryReadPngTextTags(byte[]? bytes, out List<MetadataTag> tags) =>
        TryReadPngHeaderAndTags(bytes, out _, out _, out _, out _, out tags);

    private static void AddPngTag(List<MetadataTag> tags, Dictionary<string, int> lookup, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key, "XML:com.adobe.xmp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (lookup.TryGetValue(key, out var existing))
        {
            tags[existing].Value = value;
            return;
        }

        lookup[key] = tags.Count;
        tags.Add(new MetadataTag { Key = key, Value = value });
    }

    /// <summary>
    /// Returns a new PNG byte array with all text chunks replaced by the given tags. Pixel data and
    /// other chunks (color profile, density, EXIF) stay byte for byte the same. Returns null for
    /// invalid PNG input.
    /// </summary>
    public static byte[]? WritePngTextTags(byte[]? pngBytes, IEnumerable<MetadataTag>? tags)
    {
        if (pngBytes is null || pngBytes.Length < 8 || !pngBytes.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return null;
        }

        var ranges = new List<(int Start, int Total, string Type)>();
        long position = 8;
        var sawHeader = false;
        var sawEnd = false;
        while (position + 12 <= pngBytes.Length)
        {
            var length = ReadBigEndianInt32(pngBytes, (int)position);
            if (length < 0 || position + 12L + length > pngBytes.Length)
            {
                return null;
            }

            var type = Encoding.ASCII.GetString(pngBytes, (int)position + 4, 4);
            ranges.Add(((int)position, 12 + length, type));
            if (type == "IHDR")
            {
                sawHeader = true;
            }
            else if (type == "IEND")
            {
                sawEnd = true;
                break;
            }

            position += 12L + length;
        }

        if (!sawHeader || !sawEnd || ranges.Count == 0 || ranges[^1].Type != "IEND")
        {
            return null;
        }

        using var output = new MemoryStream(pngBytes.Length + 256);
        output.Write(PngSignature, 0, PngSignature.Length);
        foreach (var range in ranges)
        {
            if (range.Type is "tEXt" or "iTXt" or "zTXt" or "IEND")
            {
                continue;
            }

            output.Write(pngBytes, range.Start, range.Total);
        }

        foreach (var tag in tags ?? Enumerable.Empty<MetadataTag>())
        {
            var key = (tag?.Key ?? "").Trim();
            if (key.Length == 0)
            {
                continue;
            }

            if (!IsValidPngKeyword(key))
            {
                throw new MetadataWriteException($"The PNG tag name '{key}' is not valid.");
            }

            var value = tag?.Value ?? "";
            var latin1 = IsLatin1(value);
            var type = latin1 ? "tEXt" : "iTXt";
            byte[] payload;
            if (latin1)
            {
                var keyBytes = Encoding.Latin1.GetBytes(key);
                var valueBytes = Encoding.Latin1.GetBytes(value);
                payload = new byte[keyBytes.Length + 1 + valueBytes.Length];
                keyBytes.CopyTo(payload, 0);
                payload[keyBytes.Length] = 0;
                valueBytes.CopyTo(payload, keyBytes.Length + 1);
            }
            else
            {
                var keyBytes = Encoding.Latin1.GetBytes(key);
                var valueBytes = Encoding.UTF8.GetBytes(value);
                payload = new byte[keyBytes.Length + 5 + valueBytes.Length];
                keyBytes.CopyTo(payload, 0);
                // keyword NUL, compression flag 0, compression method 0, empty language tag NUL, empty translated keyword NUL
                payload[keyBytes.Length + 1] = 0;
                payload[keyBytes.Length + 2] = 0;
                payload[keyBytes.Length + 3] = 0;
                payload[keyBytes.Length + 4] = 0;
                valueBytes.CopyTo(payload, keyBytes.Length + 5);
            }

            WritePngChunk(output, type, payload);
        }

        var iend = ranges[^1];
        output.Write(pngBytes, iend.Start, iend.Total);
        return output.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] payload)
    {
        Span<byte> length = stackalloc byte[4];
        length[0] = (byte)(payload.Length >> 24);
        length[1] = (byte)(payload.Length >> 16);
        length[2] = (byte)(payload.Length >> 8);
        length[3] = (byte)payload.Length;
        output.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(payload);

        var crc = Crc32(typeBytes, payload);
        Span<byte> crcBytes = stackalloc byte[4];
        crcBytes[0] = (byte)(crc >> 24);
        crcBytes[1] = (byte)(crc >> 16);
        crcBytes[2] = (byte)(crc >> 8);
        crcBytes[3] = (byte)crc;
        output.Write(crcBytes);
    }

    private static uint Crc32(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> payload)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in typeBytes)
        {
            crc = CrcStep(crc, value);
        }

        foreach (var value in payload)
        {
            crc = CrcStep(crc, value);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint CrcStep(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return crc;
    }

    private static bool IsValidPngKeyword(string? key)
    {
        var text = key ?? "";
        if (text.Length is 0 or > 79 || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F || c > 0xFF)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLatin1(string text)
    {
        foreach (var c in text)
        {
            if (c > 0xFF)
            {
                return false;
            }
        }

        return true;
    }

    private static string? InflateText(ReadOnlySpan<byte> compressed, Encoding encoding)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(zlib, encoding);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static int ReadBigEndianInt32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    private static string DescribePngColorType(int colorType) => colorType switch
    {
        0 => "Grayscale",
        2 => "RGB",
        3 => "Indexed color",
        4 => "Grayscale with alpha",
        6 => "RGBA",
        _ => "Unknown"
    };

    // =====================================================================
    // Process and formatting helpers
    // =====================================================================

    private readonly record struct ProcessResult(int ExitCode, string StdOut, string StdErr);

    private static ProcessResult RunTool(string executable, IEnumerable<string> arguments, int timeoutMs, string toolName)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                throw new MetadataWriteException($"{toolName} could not be started.");
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }

                throw new MetadataWriteException($"{toolName} took too long and was stopped.");
            }

            process.WaitForExit();
            return new ProcessResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        }
        catch (MetadataWriteException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new MetadataWriteException($"{toolName} could not be started: {ex.Message}");
        }
    }

    private static string ShortenError(string? stderr)
    {
        var text = (stderr ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (text.Length == 0)
        {
            return "";
        }

        return " " + (text.Length <= 220 ? text : text[..219] + "…");
    }

    private static string JsonText(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var element))
        {
            return "";
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.Number => element.GetRawText(),
            _ => ""
        };
    }

    private static double? ParseDouble(string? text) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    /// <summary>Formats an ffprobe frame-rate fraction such as "30000/1001" or "60/1".</summary>
    public static string FormatFrameRate(string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0)
        {
            return "";
        }

        double value;
        var slash = raw.IndexOf('/');
        if (slash > 0 &&
            double.TryParse(raw[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(raw[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
            denominator > 0)
        {
            value = numerator / denominator;
        }
        else if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return "";
        }

        if (!double.IsFinite(value) || value <= 0 || value > 1000)
        {
            return "";
        }

        var rounded = Math.Round(value, 3);
        return Math.Abs(rounded - Math.Round(rounded)) < 0.002
            ? Math.Round(rounded).ToString("0", CultureInfo.InvariantCulture)
            : rounded.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>Formats a frame-rate fraction with the exact ratio when it is not a whole number, such as "29.97 fps (30000/1001)".</summary>
    public static string FormatFrameRateWithFraction(string? text)
    {
        var formatted = FormatFrameRate(text);
        if (formatted.Length == 0)
        {
            return "";
        }

        var raw = (text ?? "").Trim();
        var slash = raw.IndexOf('/');
        if (slash > 0 &&
            int.TryParse(raw[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var numerator) &&
            int.TryParse(raw[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var denominator) &&
            numerator > 0 && denominator > 1)
        {
            return $"{formatted} fps ({numerator}/{denominator})";
        }

        return formatted + " fps";
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (IsIoError(ex))
        {
            return 0;
        }
    }

    private static string DescribeModified(string path)
    {
        try
        {
            return File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (IsIoError(ex))
        {
            return "";
        }
    }

    private static string DescribeCreated(string path)
    {
        try
        {
            return File.GetCreationTime(path).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (IsIoError(ex))
        {
            return "";
        }
    }

    public static string DescribeSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "Unknown";
        }

        if (bytes >= 1024L * 1024 * 1024)
        {
            return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        if (bytes >= 1024)
        {
            return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        }

        return bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
    }

    private static string DescribeDuration(double seconds)
    {
        var total = Math.Max(0, seconds);
        var span = TimeSpan.FromSeconds(total);
        return span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Minutes}:{span.Seconds:00}");
    }

    private static string DescribeBitRate(double bitsPerSecond)
    {
        if (bitsPerSecond >= 1_000_000)
        {
            return (bitsPerSecond / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture) + " Mb/s";
        }

        return Math.Round(bitsPerSecond / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " kb/s";
    }

    private static bool IsIoError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    private static bool IsImageError(Exception ex) =>
        ex is NotSupportedException or FileFormatException or FormatException or ArgumentException or InvalidOperationException or IOException or OutOfMemoryException;
}
