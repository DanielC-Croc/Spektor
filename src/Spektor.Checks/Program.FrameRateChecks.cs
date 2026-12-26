using System.IO;
using System.Text;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static Task FrameRateNewFeatureChecks()
    {
        // Playback badge formatting: speed:fps with source fallback and overrides.
        Equal("2:60", PlaybackFormatting.FormatBadge(2.0, null, 60.0), "badge 2:60");
        Equal("1.5:30", PlaybackFormatting.FormatBadge(1.5, 30, 23.976), "badge override 1.5:30");
        Equal("1.25:24", PlaybackFormatting.FormatBadge(1.25, null, 23.976), "badge rounds NTSC source rate");
        Equal("1:60", PlaybackFormatting.FormatBadge(1.0, null, 0), "badge assumes 60 fps when rate is unknown");
        Equal("0.5:60", PlaybackFormatting.FormatBadge(0.5, 60, 0), "badge override when source is unknown");
        Equal("4:240", PlaybackFormatting.FormatBadge(9.0, 999, 30), "badge clamps speed and frame rate");

        // Per-title preference stores the frame rate override.
        var titles = TitleStateService.CreateInMemory();
        var titlePath = Path.Combine(Path.GetTempPath(), "badge-sample.mp4");
        titles.SavePrefs(titlePath, true, null, null, null, null, null, null, false, 1.5, 80, 30);
        var savedEntry = titles.Find(titlePath, true);
        Check(savedEntry is not null, "title prefs entry exists");
        Equal(30, savedEntry!.FrameRate, "title prefs stores frame rate");
        Equal(1.5, savedEntry.Speed, "title prefs still stores speed");
        titles.SavePrefs(titlePath, true, null, null, null, null, null, null, false, 1.5, 80, null);
        Equal(null, titles.Find(titlePath, true)!.FrameRate, "title prefs clears frame rate");

        using var dir = new TempDir("frame-rate");
        var source = Path.Combine(dir.Path, "clip.mov");
        File.WriteAllText(source, "x");
        var outDir = Path.Combine(dir.Path, "out");
        var probe = new MediaProbeInfo(true, "h264", 0, 1080, true, "aac", 1, 65.0, 1920, 30.0, 8_000_000, 192_000, 67_000_000, 8_192_000);
        var options = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);

        // Option normalization clamps the frame rate.
        Equal(1, new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50, 0).Normalize().FrameRate, "frame rate clamps low");
        Equal(240, new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50, 999).Normalize().FrameRate, "frame rate clamps high");
        Equal(null, options.Normalize().FrameRate, "keep source frame rate stays null");
        Check(FrameRateOption.All.Any(f => f.Value is null) && FrameRateOption.All.Any(f => f.Value == 60), "frame rate choices include Keep source and 60 fps");

        // Export without a frame rate still copies; a chosen rate always re-encodes with fps filter and -r.
        var basePlan = VideoConverter.CreatePlan(options, probe, source, outDir);
        Check(basePlan.VideoCopied, "baseline auto export still copies");
        Check(ArgAfter(basePlan.Arguments, "-r") is null, "baseline export has no -r");

        var fpsPlan = VideoConverter.CreatePlan(options with { FrameRate = 30 }, probe, source, outDir);
        Check(!fpsPlan.VideoCopied, "chosen frame rate re-encodes even when the rate matches the source");
        Equal("fps=30", ArgAfter(fpsPlan.Arguments, "-vf"), "fps filter");
        Equal("30", ArgAfter(fpsPlan.Arguments, "-r"), "output frame rate");
        Equal("libx264", ArgAfter(fpsPlan.Arguments, "-c:v"), "fps export uses the default encoder");

        var scaledFps = VideoConverter.CreatePlan(options with { MaxHeight = 720, FrameRate = 60 }, probe, source, outDir);
        Equal("scale=w=-2:h='min(ih,720)',fps=60", ArgAfter(scaledFps.Arguments, "-vf"), "scale and fps filters compose");
        Equal("60", ArgAfter(scaledFps.Arguments, "-r"), "scaled fps output rate");

        var copyFps = VideoConverter.CreatePlan(options with { VideoCodec = VideoCodecChoice.Copy, FrameRate = 24 }, probe, source, outDir);
        Check(!copyFps.VideoCopied, "Copy falls back to encode when a frame rate is chosen");
        Equal("libx264", ArgAfter(copyFps.Arguments, "-c:v"), "Copy plus fps encoder");
        Equal("24", ArgAfter(copyFps.Arguments, "-r"), "Copy plus fps rate");

        // Clip export: frame rate works with Auto and makes Copy fall back with a notice.
        var original = CropSettings.Default(1920, 1080);
        var autoClip = new ClipExportOptions(options with { FrameRate = 30 }, 1, 5, original, 1920, 1080);
        var autoClipPlan = VideoConverter.CreateClipPlan(autoClip, probe, source, outDir, 1);
        Equal("30", ArgAfter(autoClipPlan.Arguments, "-r"), "clip frame rate output");
        Check(!autoClipPlan.CopyFallback && !autoClipPlan.VideoCopied, "Auto clip encodes at the chosen rate");

        var copyClip = new ClipExportOptions(options with { VideoCodec = VideoCodecChoice.Copy, FrameRate = 60 }, 1, 5, original, 1920, 1080);
        var copyClipPlan = VideoConverter.CreateClipPlan(copyClip, probe, source, outDir, 2);
        Check(!copyClipPlan.VideoCopied && copyClipPlan.CopyFallback, "Copy clip falls back when a frame rate is chosen");
        Equal("60", ArgAfter(copyClipPlan.Arguments, "-r"), "Copy clip frame rate output");
        Equal(VideoConverter.FrameRateCopyFallbackNotice, VideoConverter.ClipNotice(copyClip.Base, original, probe), "clip notice names frame rate fallback");

        // Metadata helpers.
        Check(MediaMetadataService.IsImagePath("cover.PNG") && MediaMetadataService.IsImagePath("photo.jpeg"), "metadata image path rule");
        Check(!MediaMetadataService.IsImagePath("clip.mp4"), "metadata video is not an image");
        Equal("29.97", MediaMetadataService.FormatFrameRate("30000/1001"), "NTSC frame rate fraction");
        Equal("60", MediaMetadataService.FormatFrameRate("60/1"), "whole frame rate fraction");
        Equal("", MediaMetadataService.FormatFrameRate("0/0"), "invalid frame rate fraction");
        Equal("29.97 fps (30000/1001)", MediaMetadataService.FormatFrameRateWithFraction("30000/1001"), "NTSC frame rate detail keeps the exact ratio");
        Equal("60 fps", MediaMetadataService.FormatFrameRateWithFraction("60/1"), "whole frame rate detail");
        Equal("", MediaMetadataService.FormatFrameRateWithFraction("0/0"), "invalid frame rate detail is empty");

        var editable = new MediaMetadataSnapshot { WriterKind = "png", CanEditTags = true, CanAddTags = true };
        var rows = new List<MetadataTag>
        {
            new() { Key = " title ", Value = "  Night walk  " },
            new() { Key = "", Value = "" },
            new() { Key = "comment", Value = "" }
        };
        var normalizedRows = MediaMetadataService.NormalizeRows(rows, editable, out var rowError);
        Equal(null, rowError, "metadata rows validate");
        Check(normalizedRows is { Count: 1 }, "empty rows are dropped from metadata");
        Equal("title", normalizedRows![0].Key, "metadata key is trimmed");
        Equal("Night walk", normalizedRows[0].Value, "metadata value is trimmed");
        var duplicate = MediaMetadataService.NormalizeRows(
            new[] { new MetadataTag { Key = "title", Value = "a" }, new MetadataTag { Key = "TITLE", Value = "b" } },
            editable,
            out var duplicateError);
        Check(duplicate is null && duplicateError is not null, "duplicate metadata keys are rejected");
        var readOnly = new MediaMetadataSnapshot { WriterKind = "none", CanEditTags = false, WriteHint = "Read only" };
        Check(MediaMetadataService.NormalizeRows(rows, readOnly, out var readOnlyError) is null && readOnlyError == "Read only", "read-only metadata rejects edits");

        // Image editor pure helpers.
        Equal("JPEG", ImageEditFormats.FromExtension("photo.JPG"), "image format from extension");
        Equal("WEBP", ImageEditFormats.FromExtension(".webp"), "image format from dot extension");
        Equal("", ImageEditFormats.FromExtension("anim.gif"), "animated GIF is not an editor format");
        Equal(".webp", ImageEditFormats.Extension("webp"), "image format extension mapping");
        Equal("Vivid", ImageEditPresets.Find("vivid").Name, "image preset lookup ignores case");
        var edit = new ImageEditState();
        Check(!edit.HasVisualEdits, "fresh image edit has no visual edits");
        ImageEditPresets.Apply(edit, ImageEditPresets.Vivid);
        Check(edit.HasVisualEdits, "applying a preset marks the edit active");
        var editCopy = edit.Clone();
        Check(!ReferenceEquals(edit, editCopy) && !ReferenceEquals(edit.Watermark, editCopy.Watermark), "image edit clone is deep");
        Equal((400, 300), ImageEditMath.OutputSize(400, 300, new ImageEditState()), "unmodified output size");

        return Task.CompletedTask;
    }

    private static async Task ConverterRealFrameRateChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        var ffprobe = Environment.GetEnvironmentVariable("SPEKTOR_FFPROBE") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the E2E check");
        Check(File.Exists(ffprobe), "SPEKTOR_FFPROBE must point to ffprobe.exe for the E2E check");

        using var dir = new TempDir("frame-rate-e2e");
        var source = Path.Combine(dir.Path, "sample10.mkv");
        var generate = await RunProcessAsync(
            ffmpeg,
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=640x480:rate=10",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100",
                "-t", "1", "-c:v", "mpeg4", "-c:a", "pcm_s16le", source
            },
            CancellationToken.None).ConfigureAwait(false);
        Check(generate.ExitCode == 0 && File.Exists(source), "could not generate test source: " + generate.StdErr);

        // Details metadata reads in-depth technical rows from real ffprobe output.
        var detailSettings = new AppSettings { FfmpegPath = ffmpeg, FfprobePath = ffprobe };
        var details = MediaMetadataService.Read(source, detailSettings);
        string DetailValue(string key) => details.Info.FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Check(string.IsNullOrEmpty(details.Error) && details.Info.Count > 10, "details read technical metadata for the source");
        Equal("10 fps", DetailValue("Frame rate"), "details show the source frame rate");
        Equal("640 x 480", DetailValue("Resolution"), "details show the video resolution");
        Equal("4:3", DetailValue("Aspect ratio"), "details show the computed aspect ratio");
        Check(DetailValue("Video codec").StartsWith("MPEG4", StringComparison.OrdinalIgnoreCase), "details show the video codec, got " + DetailValue("Video codec"));
        Equal("Simple Profile", DetailValue("Video profile"), "details show the video profile");
        Equal("yuv420p", DetailValue("Pixel format"), "details show the pixel format");
        Equal("8-bit", DetailValue("Bit depth"), "details show the video bit depth");
        Equal("Progressive", DetailValue("Scan"), "details show the scan type");
        Equal("Limited (TV)", DetailValue("Color range"), "details show the color range");
        Check(DetailValue("Audio codec").StartsWith("PCM", StringComparison.OrdinalIgnoreCase), "details show the audio codec, got " + DetailValue("Audio codec"));
        Equal("Mono (1 channel)", DetailValue("Channels"), "details show the channel layout");
        Equal("44,100 Hz", DetailValue("Sample rate"), "details show the sample rate");
        Equal("16-bit", DetailValue("Audio bit depth"), "details show the audio bit depth");
        Equal("0:01", DetailValue("Duration"), "details show the duration");
        Check(DetailValue("Bit rate").Length > 0 && DetailValue("Audio bit rate").Length > 0, "details show overall and audio bit rates");
        Check(DetailValue("Subtitles") == "None", "details show that there are no subtitles");
        Check(details.Info.GroupBy(tag => tag.Key, StringComparer.OrdinalIgnoreCase).All(group => group.Count() == 1), "details row names are unique");

        // Still images must not show ffprobe's nominal 25 fps, while animated GIFs still show frames and rate.
        var stillGif = Path.Combine(dir.Path, "still.gif");
        var makeStill = await RunProcessAsync(
            ffmpeg,
            new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=10", "-frames:v", "1", stillGif },
            CancellationToken.None).ConfigureAwait(false);
        Check(makeStill.ExitCode == 0 && File.Exists(stillGif), "could not generate still GIF: " + makeStill.StdErr);
        var stillDetails = MediaMetadataService.Read(stillGif, detailSettings);
        string StillValue(string key) => stillDetails.Info.FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Check(StillValue("Frame rate").Length == 0, "single-frame GIF details do not show a fake frame rate, got " + StillValue("Frame rate"));
        Check(StillValue("Duration").Length == 0, "single-frame GIF details do not show a duration");

        var animatedGif = Path.Combine(dir.Path, "animated.gif");
        var makeAnimated = await RunProcessAsync(
            ffmpeg,
            new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=10", "-t", "1", animatedGif },
            CancellationToken.None).ConfigureAwait(false);
        Check(makeAnimated.ExitCode == 0 && File.Exists(animatedGif), "could not generate animated GIF: " + makeAnimated.StdErr);
        var animatedDetails = MediaMetadataService.Read(animatedGif, detailSettings);
        string AnimatedValue(string key) => animatedDetails.Info.FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Check(AnimatedValue("Frame rate") == "10 fps", "animated GIF details show the frame rate, got " + AnimatedValue("Frame rate"));
        Check(AnimatedValue("Frames") == "10", "animated GIF details show the frame count, got " + AnimatedValue("Frames"));
        Check(AnimatedValue("Duration") == "0:01", "animated GIF details show the duration, got " + AnimatedValue("Duration"));

        // GIF format details list the screen, frames and loop data from the file structure.
        string StillSectionValue(string key) => stillDetails.Sections.SelectMany(section => section.Rows).FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Equal("89a", StillSectionValue("GIF version"), "still GIF version in format details");
        Equal("64 x 64", StillSectionValue("Canvas"), "still GIF canvas in format details");
        Equal("1", StillSectionValue("Frame count"), "still GIF frame count in format details");
        string AnimatedSectionValue(string key) => animatedDetails.Sections.SelectMany(section => section.Rows).FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Equal("10", AnimatedSectionValue("Frame count"), "animated GIF frame count in format details");

        // PNG format details list the chunk structure.
        var png = Path.Combine(dir.Path, "still.png");
        var makePng = await RunProcessAsync(
            ffmpeg,
            new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=10", "-frames:v", "1", png },
            CancellationToken.None).ConfigureAwait(false);
        Check(makePng.ExitCode == 0 && File.Exists(png), "could not generate test PNG: " + makePng.StdErr);
        var pngDetails = MediaMetadataService.Read(png, detailSettings);
        string PngValue(string key) => pngDetails.Sections.SelectMany(section => section.Rows).FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        Check(PngValue("PNG chunks").Contains("IHDR", StringComparison.Ordinal) && PngValue("PNG chunks").Contains("IEND", StringComparison.Ordinal), "PNG details list the chunks, got " + PngValue("PNG chunks"));
        Equal("None (non-interlaced)", PngValue("Interlacing"), "PNG interlacing in format details");
        Check(PngValue("Chunk count").Length > 0 && PngValue("Image data chunks").Length > 0, "PNG chunk counters in format details");

        // Photos show shooting details from their EXIF block (camera, lens, exposure and so on).
        var jpeg = Path.Combine(dir.Path, "photo.jpg");
        var makeJpeg = await RunProcessAsync(
            ffmpeg,
            new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=10", "-frames:v", "1", "-q:v", "5", jpeg },
            CancellationToken.None).ConfigureAwait(false);
        Check(makeJpeg.ExitCode == 0 && File.Exists(jpeg), "could not generate test JPEG: " + makeJpeg.StdErr);
        InsertExifSegment(jpeg, BuildExifTiff());
        InsertAppSegment(jpeg, 0xE1, ConcatBytes(Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), BuildTestXmp()));
        InsertAppSegment(jpeg, 0xED, ConcatBytes(Encoding.ASCII.GetBytes("Photoshop 3.0\0"), BuildTestPhotoshopIptc()));
        InsertAppSegment(jpeg, 0xE2, ConcatBytes(Encoding.ASCII.GetBytes("ICC_PROFILE\0"), new byte[] { 1, 1 }, BuildTestIcc()));
        var photoDetails = MediaMetadataService.Read(jpeg, detailSettings);
        string PhotoValue(string key) =>
            photoDetails.Info.FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value
            ?? photoDetails.Sections.SelectMany(section => section.Rows).FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value
            ?? "";
        string SectionValue(string sectionTitle, string key) =>
            photoDetails.Sections.FirstOrDefault(section => section.Title.Equals(sectionTitle, StringComparison.OrdinalIgnoreCase))
                ?.Rows.FirstOrDefault(tag => tag.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        MetadataSection? FindSection(string title) =>
            photoDetails.Sections.FirstOrDefault(section => section.Title.Equals(title, StringComparison.OrdinalIgnoreCase));
        Check(string.IsNullOrEmpty(photoDetails.Error), "photo details read without error, got " + photoDetails.Error);
        Equal("Spektor Cam X1", PhotoValue("Camera"), "photo details show the camera");
        Equal("Spektor 50mm", PhotoValue("Lens"), "photo details show the lens");
        Equal("2024-05-02 14:30", PhotoValue("Date taken"), "photo details show the date taken");
        Equal("1/125 s", PhotoValue("Exposure time"), "photo details show the exposure time");
        Equal("f/2.8", PhotoValue("Aperture"), "photo details show the aperture");
        Equal("ISO 400", PhotoValue("ISO"), "photo details show the ISO");
        Equal("50 mm", PhotoValue("Focal length"), "photo details show the focal length");
        Equal("75 mm", PhotoValue("Focal length (35 mm)"), "photo details show the 35 mm equivalent focal length");
        Equal("Fired", PhotoValue("Flash"), "photo details show the flash state");
        Equal("Auto", PhotoValue("White balance"), "photo details show the white balance");
        Equal("Normal", PhotoValue("Orientation"), "photo details show the orientation");
        Equal("sRGB", PhotoValue("Color space"), "photo details show the color space");
        Check(photoDetails.Info.GroupBy(tag => tag.Key, StringComparer.OrdinalIgnoreCase).All(group => group.Count() == 1), "photo detail row names are unique");
        Check(photoDetails.Sections.OrderBy(section => section.Order).Select(section => section.Title).SequenceEqual(new[] { "Location", "Camera and shooting", "XMP", "IPTC", "Color profile", "EXIF tags", "Format details" }), "photo details build every metadata section in order, got " + string.Join(", ", photoDetails.Sections.OrderBy(section => section.Order).Select(section => section.Title)));
        var locationSection = FindSection("Location");
        Check(locationSection is not null, "photo details include a Location section");
        Equal("40.7128, -74.006", PhotoValue("Coordinates"), "photo location coordinates");
        Equal("40.7128° N", PhotoValue("Latitude"), "photo location latitude");
        Equal("74.006° W", PhotoValue("Longitude"), "photo location longitude");
        Equal("40° 42′ 46.08″ N, 74° 0′ 21.6″ W", PhotoValue("DMS"), "photo location DMS");
        Equal("10 m (32.8 ft) above sea level", PhotoValue("Altitude"), "photo location altitude");
        Equal("2024-05-02 14:30:00 UTC", PhotoValue("GPS timestamp"), "photo location timestamp");
        Equal("WGS-84", PhotoValue("Datum"), "photo location datum");
        Equal("Hoboken, New Jersey, United States", PhotoValue("Place"), "photo place from XMP");
        Equal("Hoboken", PhotoValue("City"), "photo city from XMP");
        Equal("New Jersey", PhotoValue("State / Province"), "photo state from XMP");
        Equal("United States", PhotoValue("Country"), "photo country from XMP");
        Equal("Show on map", locationSection?.ActionLabel ?? "", "location has a map action");
        Equal("https://www.openstreetmap.org/?mlat=40.7128&mlon=-74.006#map=15/40.7128/-74.006", locationSection?.ActionUrl ?? "", "location map URL");
        Equal("50 mm, f/1.8", PhotoValue("Lens specification"), "photo lens specification");
        Equal("Multi-segment", PhotoValue("Metering mode"), "photo metering mode");
        Equal("Spektor Test", SectionValue("XMP", "xmp:CreatorTool"), "XMP creator tool");
        Equal("Night walk", SectionValue("XMP", "dc:title"), "XMP title");
        Equal("city; night", SectionValue("XMP", "dc:subject"), "XMP subject list");
        Equal("Hoboken", SectionValue("XMP", "photoshop:City"), "XMP city");
        Equal("City at night", SectionValue("IPTC", "Object name (title)"), "IPTC object name");
        Equal("city, night", SectionValue("IPTC", "Keywords"), "IPTC keywords");
        Equal("© 2024 Test", SectionValue("IPTC", "Copyright notice"), "IPTC copyright text");
        Equal("Spektor Test RGB", SectionValue("Color profile", "Profile description"), "ICC description");
        Equal("4.3.0", SectionValue("Color profile", "ICC version"), "ICC version");
        Equal("Display device", SectionValue("Color profile", "Profile class"), "ICC device class");
        Equal("RGB", SectionValue("Color profile", "Profile color space"), "ICC color space");
        Equal("Microsoft Windows", SectionValue("Color profile", "Platform"), "ICC platform");
        Equal("Relative colorimetric", SectionValue("Color profile", "Rendering intent"), "ICC rendering intent");
        Check(PhotoValue("Encoding").Contains("SOF", StringComparison.Ordinal), "photo details show the JPEG encoding, got " + PhotoValue("Encoding"));
        Check(PhotoValue("JPEG markers").Contains("APP1 (EXIF)", StringComparison.Ordinal) && PhotoValue("JPEG markers").Contains("APP1 (XMP)", StringComparison.Ordinal) && PhotoValue("JPEG markers").Contains("APP13 (Photoshop)", StringComparison.Ordinal) && PhotoValue("JPEG markers").Contains("APP2 (ICC)", StringComparison.Ordinal), "JPEG marker list names the metadata segments, got " + PhotoValue("JPEG markers"));
        Check(SectionValue("EXIF tags", "Exposure time") == "1/125 s" && SectionValue("EXIF tags", "F number") == "f/2.8" && SectionValue("EXIF tags", "Lens specification") == "50 mm, f/1.8", "EXIF tag list shows readable values");
        Equal("40° 42′ 46.08″", SectionValue("EXIF tags", "GPS latitude"), "EXIF tag list shows the GPS latitude");
        Equal("North", SectionValue("EXIF tags", "GPS latitude ref"), "EXIF tag list shows the GPS latitude reference");
        Equal("10 m", SectionValue("EXIF tags", "GPS altitude"), "EXIF tag list shows the GPS altitude");
        Check(FindSection("EXIF tags") is { Rows.Count: > 20 }, "EXIF tag list includes every tag");
        Check(photoDetails.Sections.All(section => section.Rows.GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase).All(group => group.Count() == 1)), "section row names are unique");

        var probe = await VideoConverter.ProbeAsync(ffprobe, source, CancellationToken.None).ConfigureAwait(false);
        Check(probe.Fps is > 0 && Math.Abs(probe.Fps.Value - 10) < 0.5, "source frame rate is 10 fps");

        // Export without a frame rate keeps the source rate.
        var outDir = Path.Combine(dir.Path, "out");
        var baseOptions = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var basePlan = VideoConverter.CreatePlan(baseOptions, probe, source, outDir);
        await VideoConverter.RunAsync(basePlan, ffmpeg, new Progress<ConversionProgress>(_ => { }), CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(basePlan.OutputPath), "baseline export file exists");
        var baseProbe = await VideoConverter.ProbeAsync(ffprobe, basePlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Check(baseProbe.Fps is > 0 && Math.Abs(baseProbe.Fps.Value - 10) < 0.5, "baseline export keeps ~10 fps, got " + baseProbe.Fps);

        // Frame rate 30 plus a 240p cap: re-encoded with fps filter and -r.
        var fpsPlan = VideoConverter.CreatePlan(baseOptions with { MaxHeight = 240, FrameRate = 30 }, probe, source, outDir);
        await VideoConverter.RunAsync(fpsPlan, ffmpeg, new Progress<ConversionProgress>(_ => { }), CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(fpsPlan.OutputPath), "frame rate export file exists");
        var fpsProbe = await VideoConverter.ProbeAsync(ffprobe, fpsPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Check(fpsProbe.Fps is > 0 && Math.Abs(fpsProbe.Fps.Value - 30) < 1.0, "frame rate export is ~30 fps, got " + fpsProbe.Fps);
        Check(fpsProbe.VideoHeight == 240, "frame rate export keeps the 240p cap, got " + fpsProbe.VideoHeight);
        Check(fpsProbe.HasAudio, "frame rate export keeps audio");

        // Clip export at 20 fps with Video codec Copy: Copy falls back and the clip comes out at ~20 fps.
        var clipOptions = new ClipExportOptions(
            baseOptions with { VideoCodec = VideoCodecChoice.Copy, FrameRate = 20 },
            0,
            0.8,
            CropSettings.Default(640, 480),
            640,
            480);
        var clipPlan = VideoConverter.CreateClipPlan(clipOptions, probe, source, outDir, 1);
        Check(clipPlan.CopyFallback && !clipPlan.VideoCopied, "clip Copy falls back to encoding for a frame rate");
        await VideoConverter.RunAsync(clipPlan, ffmpeg, new Progress<ConversionProgress>(_ => { }), CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(clipPlan.OutputPath), "frame rate clip file exists");
        var clipProbe = await VideoConverter.ProbeAsync(ffprobe, clipPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Check(clipProbe.Fps is > 0 && Math.Abs(clipProbe.Fps.Value - 20) < 1.0, "clip export is ~20 fps, got " + clipProbe.Fps);
    }

    private static void WriteExifEntry(BinaryWriter writer, ushort tag, ushort type, uint count, uint value)
    {
        writer.Write(tag);
        writer.Write(type);
        writer.Write(count);
        writer.Write(value);
    }

    // Builds a little-endian TIFF block with camera, lens, date, exposure, aperture, ISO, flash,
    // white balance, orientation and color space tags. It is then wrapped in a JPEG APP1 segment.
    private static byte[] BuildExifTiff()
    {
        var make = Encoding.ASCII.GetBytes("Spektor Cam\0");
        var model = Encoding.ASCII.GetBytes("X1\0");
        var date = Encoding.ASCII.GetBytes("2024:05:02 14:30:00\0");
        var lens = Encoding.ASCII.GetBytes("Spektor 50mm\0");
        var gpsDate = Encoding.ASCII.GetBytes("2024:05:02\0");
        var gpsDatum = Encoding.ASCII.GetBytes("WGS-84\0\0");

        const int ifd0 = 8;
        const int ifd0Count = 5;
        var makeOffset = ifd0 + 2 + ifd0Count * 12 + 4;
        var exifIfd = makeOffset + make.Length;
        if (exifIfd % 2 != 0)
        {
            exifIfd++;
        }

        const int exifCount = 12;
        var data = exifIfd + 2 + exifCount * 12 + 4;
        var exposureOffset = data;
        data += 8;
        var fNumberOffset = data;
        data += 8;
        var dateOffset = data;
        data += date.Length;
        var focalOffset = data;
        data += 8;
        var lensSpecOffset = data;
        data += 32;
        var lensOffset = data;
        data += lens.Length;
        var gpsIfd = (data + 1) & ~1;
        const int gpsCount = 9;
        data = gpsIfd + 2 + gpsCount * 12 + 4;
        var gpsLatOffset = data;
        data += 24;
        var gpsLonOffset = data;
        data += 24;
        var gpsAltOffset = data;
        data += 8;
        var gpsTimeOffset = data;
        data += 24;
        var gpsDateOffset = data;
        data += gpsDate.Length;
        var gpsDatumOffset = data;
        data += gpsDatum.Length;

        var tiff = new byte[data];
        using var stream = new MemoryStream(tiff);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'I');
        writer.Write((byte)'I');
        writer.Write((ushort)42);
        writer.Write((uint)ifd0);

        writer.Write((ushort)ifd0Count);
        WriteExifEntry(writer, 0x010F, 2, (uint)make.Length, (uint)makeOffset);
        WriteExifEntry(writer, 0x0110, 2, (uint)model.Length, (uint)('X' | ('1' << 8)));
        WriteExifEntry(writer, 0x0112, 3, 1, 1);
        WriteExifEntry(writer, 0x8769, 4, 1, (uint)exifIfd);
        WriteExifEntry(writer, 0x8825, 4, 1, (uint)gpsIfd);
        writer.Write((uint)0);

        stream.Position = makeOffset;
        writer.Write(make);

        stream.Position = exifIfd;
        writer.Write((ushort)exifCount);
        WriteExifEntry(writer, 0x829A, 5, 1, (uint)exposureOffset);
        WriteExifEntry(writer, 0x829D, 5, 1, (uint)fNumberOffset);
        WriteExifEntry(writer, 0x8827, 3, 1, 400);
        WriteExifEntry(writer, 0x9003, 2, (uint)date.Length, (uint)dateOffset);
        WriteExifEntry(writer, 0x9207, 3, 1, 5);
        WriteExifEntry(writer, 0x9209, 3, 1, 1);
        WriteExifEntry(writer, 0x920A, 5, 1, (uint)focalOffset);
        WriteExifEntry(writer, 0xA001, 3, 1, 1);
        WriteExifEntry(writer, 0xA403, 3, 1, 0);
        WriteExifEntry(writer, 0xA405, 3, 1, 75);
        WriteExifEntry(writer, 0xA432, 5, 4, (uint)lensSpecOffset);
        WriteExifEntry(writer, 0xA434, 2, (uint)lens.Length, (uint)lensOffset);
        writer.Write((uint)0);

        stream.Position = exposureOffset;
        writer.Write((uint)1);
        writer.Write((uint)125);
        stream.Position = fNumberOffset;
        writer.Write((uint)28);
        writer.Write((uint)10);
        stream.Position = dateOffset;
        writer.Write(date);
        stream.Position = focalOffset;
        writer.Write((uint)50);
        writer.Write((uint)1);
        stream.Position = lensSpecOffset;
        writer.Write((uint)50);
        writer.Write((uint)1);
        writer.Write((uint)50);
        writer.Write((uint)1);
        writer.Write((uint)18);
        writer.Write((uint)10);
        writer.Write((uint)18);
        writer.Write((uint)10);
        stream.Position = lensOffset;
        writer.Write(lens);

        stream.Position = gpsIfd;
        writer.Write((ushort)gpsCount);
        WriteExifEntry(writer, 0x0001, 2, 2, (uint)'N');
        WriteExifEntry(writer, 0x0002, 5, 3, (uint)gpsLatOffset);
        WriteExifEntry(writer, 0x0003, 2, 2, (uint)'W');
        WriteExifEntry(writer, 0x0004, 5, 3, (uint)gpsLonOffset);
        WriteExifEntry(writer, 0x0005, 1, 1, 0);
        WriteExifEntry(writer, 0x0006, 5, 1, (uint)gpsAltOffset);
        WriteExifEntry(writer, 0x0007, 5, 3, (uint)gpsTimeOffset);
        WriteExifEntry(writer, 0x0012, 2, (uint)gpsDatum.Length, (uint)gpsDatumOffset);
        WriteExifEntry(writer, 0x001D, 2, (uint)gpsDate.Length, (uint)gpsDateOffset);
        writer.Write((uint)0);

        stream.Position = gpsLatOffset;
        writer.Write((uint)40);
        writer.Write((uint)1);
        writer.Write((uint)42);
        writer.Write((uint)1);
        writer.Write((uint)4608);
        writer.Write((uint)100);
        stream.Position = gpsLonOffset;
        writer.Write((uint)74);
        writer.Write((uint)1);
        writer.Write((uint)0);
        writer.Write((uint)1);
        writer.Write((uint)216);
        writer.Write((uint)10);
        stream.Position = gpsAltOffset;
        writer.Write((uint)100);
        writer.Write((uint)10);
        stream.Position = gpsTimeOffset;
        writer.Write((uint)14);
        writer.Write((uint)1);
        writer.Write((uint)30);
        writer.Write((uint)1);
        writer.Write((uint)0);
        writer.Write((uint)1);
        stream.Position = gpsDateOffset;
        writer.Write(gpsDate);
        stream.Position = gpsDatumOffset;
        writer.Write(gpsDatum);
        writer.Flush();
        return tiff;
    }

    private static byte[] ConcatBytes(params byte[][] parts)
    {
        var result = new byte[parts.Sum(part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static void InsertAppSegment(string path, byte marker, byte[] payload)
    {
        var jpeg = File.ReadAllBytes(path);
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new InvalidOperationException("Test JPEG has no SOI marker.");
        }

        var length = 2 + payload.Length;
        if (length > 0xFFFF)
        {
            throw new InvalidOperationException("Test APP segment is too large.");
        }

        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = marker;
        segment[2] = (byte)(length >> 8);
        segment[3] = (byte)(length & 0xFF);
        payload.CopyTo(segment, 4);

        var result = new byte[jpeg.Length + segment.Length];
        jpeg.AsSpan(0, 2).CopyTo(result);
        segment.CopyTo(result, 2);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(2 + segment.Length));
        File.WriteAllBytes(path, result);
    }

    private static byte[] BuildTestXmp() => Encoding.UTF8.GetBytes("""
        <?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
         <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
          <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:exif="http://ns.adobe.com/exif/1.0/" xmp:CreatorTool="Spektor Test" photoshop:City="Hoboken" photoshop:State="New Jersey" photoshop:Country="United States" exif:GPSAltitude="25/1" exif:GPSAltitudeRef="0">
           <dc:title><rdf:Alt><rdf:li xml:lang="x-default">Night walk</rdf:li></rdf:Alt></dc:title>
           <dc:subject><rdf:Bag><rdf:li>city</rdf:li><rdf:li>night</rdf:li></rdf:Bag></dc:subject>
          </rdf:Description>
         </rdf:RDF>
        </x:xmpmeta>
        <?xpacket end="w"?>
        """);

    private static byte[] BuildTestPhotoshopIptc()
    {
        using var iptc = new MemoryStream();
        void Dataset(byte record, byte dataset, params byte[] data)
        {
            iptc.WriteByte(0x1C);
            iptc.WriteByte(record);
            iptc.WriteByte(dataset);
            iptc.WriteByte((byte)(data.Length >> 8));
            iptc.WriteByte((byte)(data.Length & 0xFF));
            iptc.Write(data, 0, data.Length);
        }

        Dataset(1, 90, 0x1B, 0x25, 0x47);
        Dataset(2, 5, Encoding.UTF8.GetBytes("City at night"));
        Dataset(2, 25, Encoding.UTF8.GetBytes("city"));
        Dataset(2, 25, Encoding.UTF8.GetBytes("night"));
        Dataset(2, 90, Encoding.UTF8.GetBytes("Hoboken"));
        Dataset(2, 101, Encoding.UTF8.GetBytes("United States"));
        Dataset(2, 116, Encoding.UTF8.GetBytes("© 2024 Test"));
        var iptcBytes = iptc.ToArray();
        var irb = new byte[12 + iptcBytes.Length + (iptcBytes.Length & 1)];
        Encoding.ASCII.GetBytes("8BIM").CopyTo(irb, 0);
        irb[4] = 0x04;
        irb[5] = 0x04;
        irb[8] = (byte)(iptcBytes.Length >> 24);
        irb[9] = (byte)(iptcBytes.Length >> 16);
        irb[10] = (byte)(iptcBytes.Length >> 8);
        irb[11] = (byte)iptcBytes.Length;
        iptcBytes.CopyTo(irb, 12);
        return irb;
    }

    private static byte[] BuildTestIcc()
    {
        var description = Encoding.ASCII.GetBytes("Spektor Test RGB\0");
        const int tagTableOffset = 128;
        const int descOffset = 144;
        var descLength = 12 + description.Length;
        var total = (descOffset + descLength + 3) & ~3;
        var profile = new byte[total];

        void WriteBe32(int offset, uint value)
        {
            profile[offset] = (byte)(value >> 24);
            profile[offset + 1] = (byte)(value >> 16);
            profile[offset + 2] = (byte)(value >> 8);
            profile[offset + 3] = (byte)value;
        }

        void WriteBe16(int offset, ushort value)
        {
            profile[offset] = (byte)(value >> 8);
            profile[offset + 1] = (byte)value;
        }

        WriteBe32(0, (uint)total);
        Encoding.ASCII.GetBytes("test").CopyTo(profile, 4);
        profile[8] = 4;
        profile[9] = 0x30;
        Encoding.ASCII.GetBytes("mntr").CopyTo(profile, 12);
        Encoding.ASCII.GetBytes("RGB ").CopyTo(profile, 16);
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(profile, 20);
        WriteBe16(24, 2024);
        WriteBe16(26, 5);
        WriteBe16(28, 2);
        WriteBe16(30, 14);
        WriteBe16(32, 30);
        WriteBe16(34, 0);
        Encoding.ASCII.GetBytes("acsp").CopyTo(profile, 36);
        Encoding.ASCII.GetBytes("MSFT").CopyTo(profile, 40);
        Encoding.ASCII.GetBytes("ADBE").CopyTo(profile, 48);
        WriteBe32(64, 1);
        WriteBe32(68, 63190);
        WriteBe32(72, 65536);
        WriteBe32(76, 54061);
        WriteBe32(tagTableOffset, 1);
        Encoding.ASCII.GetBytes("desc").CopyTo(profile, tagTableOffset + 4);
        WriteBe32(tagTableOffset + 8, descOffset);
        WriteBe32(tagTableOffset + 12, (uint)descLength);
        Encoding.ASCII.GetBytes("desc").CopyTo(profile, descOffset);
        WriteBe32(descOffset + 8, (uint)description.Length);
        description.CopyTo(profile, descOffset + 12);
        return profile;
    }

    private static void InsertExifSegment(string path, byte[] tiff)
    {
        var jpeg = File.ReadAllBytes(path);
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new InvalidOperationException("Test JPEG has no SOI marker.");
        }

        var length = 2 + 6 + tiff.Length;
        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        segment[2] = (byte)(length >> 8);
        segment[3] = (byte)(length & 0xFF);
        Encoding.ASCII.GetBytes("Exif\0\0", 0, 6, segment, 4);
        tiff.CopyTo(segment, 10);

        var result = new byte[jpeg.Length + segment.Length];
        jpeg.AsSpan(0, 2).CopyTo(result);
        segment.CopyTo(result, 2);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(2 + segment.Length));
        File.WriteAllBytes(path, result);
    }
}
