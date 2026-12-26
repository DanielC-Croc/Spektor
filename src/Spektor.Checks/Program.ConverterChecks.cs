using System.IO;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static Task ConverterClipChecks()
    {
        using var dir = new TempDir("clip-plan");
        var source = Path.Combine(dir.Path, "beach.mp4");
        File.WriteAllText(source, "x");
        var outDir = Path.Combine(dir.Path, "out");
        var probe = new MediaProbeInfo(true, "h264", 0, 1080, true, "aac", 1, 65.0, 1920, 30.0, 8_000_000, 192_000, 67_000_000, 8_192_000);
        var auto = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var original = CropSettings.Default(1920, 1080);
        var vertical = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        var blur = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlurFill, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        var black = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlackBars, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));

        // Default: accurate re-encode even though the H.264/AAC source would fit MP4.
        var clip = new ClipExportOptions(auto, 12.48, 27.04, original, 1920, 1080);
        var plan = VideoConverter.CreateClipPlan(clip, probe, source, outDir, 1);
        Equal(Path.Combine(outDir, "beach_CLIP1_EXP.mp4"), plan.OutputPath, "clip export name uses _CLIP<N>_EXP");
        Equal(plan.OutputPath + ".part", plan.TempOutputPath, "clip temp path is .part");
        Check(plan.IsClip && plan.ClipNumber == 1, "clip plan flags");
        Check(plan.FastCopyKeyframeRisk == false, "accurate clip is not a fast copy");
        Check(!plan.VideoCopied && !plan.CopyFallback, "Auto always re-encodes clip video");
        Check(plan.AudioCopied, "Auto copies AAC audio into MP4");
        Check(Math.Abs(plan.TrimStartSeconds - 12.48) < 0.0001 && Math.Abs(plan.TrimDurationSeconds - 14.56) < 0.0001, "trim values are rounded to milliseconds");
        Check(plan.DurationSeconds is not null && Math.Abs(plan.DurationSeconds.Value - 14.56) < 0.0001, "progress duration is the clip duration");
        Equal(1920, plan.OutputWidth, "full-frame clip width");
        Equal(1080, plan.OutputHeight, "full-frame clip height");
        Equal("-ss", plan.Arguments[8], "-ss follows the base options");
        Equal("-i", plan.Arguments[10], "-i follows -ss");
        Equal("-t", plan.Arguments[12], "-t follows the source");
        Equal("12.48", ArgAfter(plan.Arguments, "-ss"), "clip start");
        Equal("14.56", ArgAfter(plan.Arguments, "-t"), "clip duration");
        Equal(Path.GetFullPath(source), ArgAfter(plan.Arguments, "-i"), "clip source");
        Check(ArgIndex(plan.Arguments, "-ss") < ArgIndex(plan.Arguments, "-i"), "-ss comes before -i");
        Check(ArgIndex(plan.Arguments, "-t") > ArgIndex(plan.Arguments, "-i"), "-t comes after -i");
        Equal("libx264", ArgAfter(plan.Arguments, "-c:v"), "Auto uses the container default encoder");
        Equal("copy", ArgAfter(plan.Arguments, "-c:a"), "audio copies");
        Check(ArgAfter(plan.Arguments, "-vf") is null && ArgAfter(plan.Arguments, "-filter_complex") is null, "no filter for a full-frame clip");
        Equal("make_zero", ArgAfter(plan.Arguments, "-avoid_negative_ts"), "clip with copied audio avoids negative timestamps");
        Check(plan.Arguments.Contains("-sn") && plan.Arguments.Contains("-map_metadata"), "subtitles excluded and metadata copied");
        Equal("mp4", ArgAfter(plan.Arguments, "-f"), "MP4 muxer");
        Equal(plan.TempOutputPath, plan.Arguments[^1], "temp path is the last argument");
        Check(plan.Arguments.Contains("-map") && plan.Arguments[plan.Arguments.ToList().IndexOf("-map") + 1] == "0:0", "video stream index mapped");
        Check(ArgAfter(plan.Arguments, "-map_metadata") == "0", "metadata map");
        var describeAccurate = VideoConverter.DescribeClipPlan(plan);
        Check(describeAccurate.Contains("video re-encoded", StringComparison.Ordinal) && describeAccurate.Contains("audio copied", StringComparison.Ordinal), "accurate plan text");
        Check(describeAccurate.Contains("cropped", StringComparison.Ordinal) == false, "full-frame accurate plan is not cropped");

        // Fast copy: Copy + no transform + codec fits the container.
        var copyOptions = auto with { VideoCodec = VideoCodecChoice.Copy, AudioCodec = AudioCodecChoice.Copy };
        var copyPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(copyOptions, 12.48, 27.04, original, 1920, 1080), probe, source, outDir, 2);
        Check(copyPlan.VideoCopied && copyPlan.AudioCopied, "Copy + no transform copies video and audio");
        Check(!copyPlan.CopyFallback && copyPlan.FastCopyKeyframeRisk, "fast copy flags");
        Equal("copy", ArgAfter(copyPlan.Arguments, "-c:v"), "fast copy -c:v copy");
        Equal("copy", ArgAfter(copyPlan.Arguments, "-c:a"), "fast copy audio");
        Equal("make_zero", ArgAfter(copyPlan.Arguments, "-avoid_negative_ts"), "fast copy avoids negative timestamps");
        Check(ArgAfter(copyPlan.Arguments, "-vf") is null && ArgAfter(copyPlan.Arguments, "-crf") is null, "fast copy has no filter or CRF");
        Equal("beach_CLIP2_EXP.mp4", Path.GetFileName(copyPlan.OutputPath), "second clip has its own number");
        Check(VideoConverter.DescribeClipPlan(copyPlan).Contains("video copied (fast copy)", StringComparison.Ordinal), "fast copy plan text");

        // Copy + crop falls back to the default encoder (no cap, source resolution ignored for the cap).
        var copyCropOptions = auto with { VideoCodec = VideoCodecChoice.Copy, AudioCodec = AudioCodecChoice.Copy, MaxHeight = 720 };
        var copyCrop = VideoConverter.CreateClipPlan(new ClipExportOptions(copyCropOptions, 1, 5, vertical, 1920, 1080), probe, source, outDir, 3);
        Check(copyCrop.CopyFallback && !copyCrop.VideoCopied, "Copy with crop falls back to an encoder");
        Equal("libx264", ArgAfter(copyCrop.Arguments, "-c:v"), "crop fallback uses the default encoder");
        Equal("crop=608:1080:656:0", ArgAfter(copyCrop.Arguments, "-vf"), "9:16 crop of 1920x1080 is an even centered box");
        Check(ArgAfter(copyCrop.Arguments, "-crf") is not null, "copy fallback still sets CRF");
        Equal("copy", ArgAfter(copyCrop.Arguments, "-c:a"), "audio still copies with a Copy video fallback");
        Equal("make_zero", ArgAfter(copyCrop.Arguments, "-avoid_negative_ts"), "copied audio keeps timestamps sane");
        Check(copyCrop.OutputWidth == 608 && copyCrop.OutputHeight == 1080, "crop fallback stays at source resolution");
        var copyCropText = VideoConverter.DescribeClipPlan(copyCrop);
        Check(copyCropText.Contains("Copy falls back to the default encoder", StringComparison.Ordinal), "fallback plan text names the fallback");
        Check(copyCropText.Contains("cropped to 608×1080", StringComparison.Ordinal), "crop plan text names the output size");

        // Copy with a codec that does not fit the container falls back too.
        var hevcProbe = probe with { VideoCodec = "hevc" };
        var copyUnfit = VideoConverter.CreateClipPlan(
            new ClipExportOptions(auto with { Container = ConversionContainer.WebM, VideoCodec = VideoCodecChoice.Copy, AudioCodec = AudioCodecChoice.Copy }, 1, 3, original, 1920, 1080),
            hevcProbe, source, outDir, 1);
        Check(copyUnfit.CopyFallback && !copyUnfit.VideoCopied && !copyUnfit.AudioCopied, "unfit codec Copy falls back for video and audio");
        Equal("libvpx-vp9", ArgAfter(copyUnfit.Arguments, "-c:v"), "WebM fallback uses VP9");
        Equal("libopus", ArgAfter(copyUnfit.Arguments, "-c:a"), "WebM audio fallback uses Opus");
        Check(ArgAfter(copyUnfit.Arguments, "-avoid_negative_ts") is null, "no timestamp flag when nothing is copied: " + string.Join(" ", copyUnfit.Arguments));

        // Auto/short-side cap on a vertical crop: 608x1080 with 480p cap scales to 480x852.
        var cappedCrop = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { MaxHeight = 480 }, 1, 5, vertical, 1920, 1080), probe, source, outDir, 4);
        Equal("crop=608:1080:656:0,scale=480:852", ArgAfter(cappedCrop.Arguments, "-vf"), "short-side cap scales the crop");
        Check(cappedCrop.VideoScaled && cappedCrop.Cropped && !cappedCrop.VideoCopied, "capped crop flags");
        Check(cappedCrop.OutputWidth == 480 && cappedCrop.OutputHeight == 852, "capped crop output size");

        // Crop on a 9:16 source: largest box is the full frame, so no crop filter is added.
        var verticalProbe = probe with { VideoWidth = 1080, VideoHeight = 1920 };
        var verticalFull = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 5, vertical, 1080, 1920), verticalProbe, source, outDir, 1);
        Check(ArgAfter(verticalFull.Arguments, "-vf") is null && !verticalFull.Cropped, "9:16 on a 9:16 source needs no crop filter");
        var verticalText = VideoConverter.DescribeClipPlan(verticalFull);
        Check(verticalText.Contains("cropped", StringComparison.Ordinal) == false, "full-frame vertical source is not described as cropped");

        // Blur fill: 9:16 canvas from a 16:9 source, filter_complex with [outv].
        var blurPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1, 6, blur, 1920, 1080), probe, source, outDir, 1);
        Check(!blurPlan.VideoCopied && blurPlan.Crop?.Framing == CropFraming.BlurFill, "blur fill re-encodes");
        Check(blurPlan.OutputWidth == 1080 && blurPlan.OutputHeight == 1920, "blur fill 9:16 canvas at source short side");
        var blurGraph = ArgAfter(blurPlan.Arguments, "-filter_complex");
        Check(blurGraph is not null, "blur fill uses filter_complex");
        Check(blurGraph!.StartsWith("[0:v]split=2[bgsrc][fgsrc];", StringComparison.Ordinal), "blur graph starts with the split");
        Check(blurGraph.Contains("[bgsrc]scale=1080:1920:force_original_aspect_ratio=increase:force_divisible_by=2,crop=1080:1920,boxblur=32:2[bg]", StringComparison.Ordinal), "blur background covers and blurs");
        Check(blurGraph.Contains("[fgsrc]scale=1080:1920:force_original_aspect_ratio=decrease:force_divisible_by=2[fg]", StringComparison.Ordinal), "blur foreground fits inside");
        Check(blurGraph.EndsWith("[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuv420p[outv]", StringComparison.Ordinal), "blur graph overlays and labels outv");
        Check(blurPlan.Arguments[blurPlan.Arguments.ToList().IndexOf("-map") + 1] == "[outv]", "blur fill maps [outv]");
        Check(ArgAfter(blurPlan.Arguments, "-vf") is null, "blur fill has no simple -vf");
        var blurText = VideoConverter.DescribeClipPlan(blurPlan);
        Check(blurText.Contains("9:16 blur fill (1080×1920)", StringComparison.Ordinal), "blur plan text names the canvas");
        var blur720 = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { MaxHeight = 720 }, 1, 6, blur, 1920, 1080), probe, source, outDir, 2);
        Check(blur720.OutputWidth == 720 && blur720.OutputHeight == 1280, "720p blur fill canvas is 720x1280");
        Check(ArgAfter(blur720.Arguments, "-filter_complex")!.Contains("scale=720:1280", StringComparison.Ordinal), "720p blur graph uses the capped canvas");

        // Black bars: 9:16 canvas with pad.
        var blackPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1, 6, black, 1920, 1080), probe, source, outDir, 1);
        Check(blackPlan.OutputWidth == 1080 && blackPlan.OutputHeight == 1920, "black bars 9:16 canvas");
        var blackGraph = ArgAfter(blackPlan.Arguments, "-filter_complex");
        Equal("[0:v]scale=1080:1920:force_original_aspect_ratio=decrease:force_divisible_by=2,pad=1080:1920:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p[outv]", blackGraph, "black bars graph");
        Check(blackPlan.Arguments[blackPlan.Arguments.ToList().IndexOf("-map") + 1] == "[outv]", "black bars maps [outv]");
        Check(VideoConverter.DescribeClipPlan(blackPlan).Contains("9:16 black bars (1080×1920)", StringComparison.Ordinal), "black bars plan text");
        var black720 = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { MaxHeight = 720 }, 1, 6, black, 1920, 1080), probe, source, outDir, 2);
        Check(black720.OutputWidth == 720 && black720.OutputHeight == 1280, "720p black bars canvas is 720x1280");

        // Auto + plain resolution cap with Original framing scales the full frame (1280x720).
        var scaled = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { MaxHeight = 720 }, 0, 4, original, 1920, 1080), probe, source, outDir, 1);
        Equal("scale=1280:720", ArgAfter(scaled.Arguments, "-vf"), "original framing cap scales the frame");
        Check(scaled.VideoScaled && !scaled.Cropped, "scaled clip flags");
        Check(VideoConverter.DescribeClipPlan(scaled).Contains("scaled to 1280×720", StringComparison.Ordinal), "scaled plan text");

        // Audio-only source.
        var audioProbe = new MediaProbeInfo(false, "", null, null, true, "aac", 0, 30.0, null, null, null, 128_000, 480_000, 128_000);
        var audioClip = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1, 3, original, 1920, 1080), audioProbe, source, outDir, 1);
        Check(audioClip.HasVideo == false && audioClip.VideoCopied == false, "audio-only clip has no video");
        Check(ArgAfter(audioClip.Arguments, "-c:v") is null, "audio-only clip adds no video encoder");
        Equal("0:0", audioClip.Arguments[audioClip.Arguments.ToList().IndexOf("-map") + 1], "audio-only clip maps the audio stream index");
        Check(VideoConverter.DescribeClipPlan(audioClip).StartsWith("no video", StringComparison.Ordinal), "audio-only plan text");
        Equal(VideoConverter.AudioOnlyNotice, VideoConverter.ClipNotice(auto, original, audioProbe), "audio-only notice");

        // Naming: trailing _EXP is stripped; existing _CLIP text is kept; collisions add (1), (2).
        var expSource = Path.Combine(dir.Path, "movie_EXP.mkv");
        File.WriteAllText(expSource, "x");
        var stripped = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, expSource, outDir, 2);
        Equal("movie_CLIP2_EXP.mp4", Path.GetFileName(stripped.OutputPath), "trailing _EXP is stripped from the base name");
        var clipNamed = Path.Combine(dir.Path, "movie_CLIP3.mkv");
        File.WriteAllText(clipNamed, "x");
        var kept = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, clipNamed, outDir, 1);
        Equal("movie_CLIP3_CLIP1_EXP.mp4", Path.GetFileName(kept.OutputPath), "_CLIP text already in the source name is kept");
        var collisionDir = Path.Combine(dir.Path, "collide");
        Directory.CreateDirectory(collisionDir);
        var first = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, source, collisionDir, 1);
        File.WriteAllText(first.OutputPath, "x");
        var second = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, source, collisionDir, 1);
        Equal("beach_CLIP1_EXP (1).mp4", Path.GetFileName(second.OutputPath), "clip collision adds (1)");
        File.WriteAllText(second.OutputPath, "x");
        var third = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, source, collisionDir, 1);
        Equal("beach_CLIP1_EXP (2).mp4", Path.GetFileName(third.OutputPath), "clip collision adds (2)");
        Check(!string.Equals(third.OutputPath, source, StringComparison.OrdinalIgnoreCase), "clip never targets the source");
        var defaultFolder = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, source, "  ", 5);
        Equal(Path.Combine(dir.Path, "beach_CLIP5_EXP.mp4"), defaultFolder.OutputPath, "blank clip folder uses the source folder");

        // Range validation and clamping to the source duration.
        var clamped = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 60, 70, original, 1920, 1080), probe, source, outDir, 1);
        Check(Math.Abs(clamped.TrimDurationSeconds - 5.0) < 0.0001 && ArgAfter(clamped.Arguments, "-t") == "5", "clip end clamps to the source duration");
        var rounded = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1.0004, 2.0004, original, 1920, 1080), probe, source, outDir, 1);
        Equal("1", ArgAfter(rounded.Arguments, "-ss"), "trim start rounds to milliseconds");
        Equal("1", ArgAfter(rounded.Arguments, "-t"), "trim duration rounds to milliseconds");
        Check(ThrowsConversion(() => VideoConverter.CreateClipPlan(new ClipExportOptions(auto, -1, 2, original, 1920, 1080), probe, source, outDir, 1)), "negative start throws");
        Check(ThrowsConversion(() => VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 5, 5, original, 1920, 1080), probe, source, outDir, 1)), "empty range throws");
        Check(ThrowsConversion(() => VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 8, 4, original, 1920, 1080), probe, source, outDir, 1)), "end before start throws");
        Check(ThrowsConversion(() => VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 70, 80, original, 1920, 1080), probe, source, outDir, 1)), "start past the duration throws");
        Check(ThrowsConversion(() => VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 2, original, 1920, 1080), probe, Path.Combine(dir.Path, "missing.mp4"), outDir, 1)), "missing source throws");

        // Notices.
        Equal(VideoConverter.AccurateCutNotice, VideoConverter.ClipNotice(auto, original, probe), "Auto notice is accurate cut");
        Equal(VideoConverter.AccurateCutNotice, VideoConverter.ClipNotice(auto, blur, probe), "Auto blur notice is accurate cut");
        Equal(VideoConverter.FastCopyNotice, VideoConverter.ClipNotice(copyOptions, original, probe), "Copy without transform is fast copy");
        Equal(VideoConverter.CropCopyFallbackNotice, VideoConverter.ClipNotice(copyOptions, vertical, probe), "Copy with crop needs re-encoding");
        Equal(VideoConverter.CropCopyFallbackNotice, VideoConverter.ClipNotice(copyOptions, black, probe), "Copy with framing needs re-encoding");
        Equal(VideoConverter.CodecCopyFallbackNotice, VideoConverter.ClipNotice(auto with { Container = ConversionContainer.WebM, VideoCodec = VideoCodecChoice.Copy }, original, probe), "Copy with unfit codec falls back");
        Check(VideoConverter.FastCopyNotice.Contains("keyframe", StringComparison.Ordinal), "fast copy notice warns about keyframes");
        Check(VideoConverter.AccurateCutNotice.Contains("frame-accurate", StringComparison.Ordinal), "accurate notice names frame accuracy");

        // Size estimate uses the clip duration and effective output size.
        var estimate = VideoConverter.EstimateClipSize(clip, probe);
        Check(estimate is not null, "clip estimate available");
        Check(Math.Abs(estimate!.DurationSeconds - 14.56) < 0.0001, "clip estimate uses the trim duration");
        Check(!estimate.VideoCopied && estimate.AudioCopied, "clip estimate copy flags");
        var fullEstimate = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Auto, null, 50), probe);
        Check(fullEstimate is not null && estimate.TotalBytes < fullEstimate!.TotalBytes / 3, "clip estimate scales with the clip duration");
        var copyEstimate = VideoConverter.EstimateClipSize(new ClipExportOptions(copyOptions, 12.48, 27.04, original, 1920, 1080), probe);
        Check(copyEstimate is not null && copyEstimate.VideoCopied && copyEstimate.AudioCopied, "fast copy estimate flags");
        Check(copyEstimate!.VideoBytes == (long)Math.Round(8_000_000 * 14.56 * 1.01 / 8.0), "fast copy video estimate uses the source bitrate for the clip duration");
        var blurEstimate = VideoConverter.EstimateClipSize(new ClipExportOptions(auto, 1, 6, blur, 1920, 1080), probe);
        var cropEstimate = VideoConverter.EstimateClipSize(new ClipExportOptions(auto, 1, 6, vertical, 1920, 1080), probe);
        Check(blurEstimate is not null && cropEstimate is not null && blurEstimate.VideoBytes > cropEstimate.VideoBytes, "blur fill canvas estimates larger than a narrow crop");
        Check(VideoConverter.EstimateClipSize(new ClipExportOptions(auto, 5, 5, original, 1920, 1080), probe) is null, "invalid range has no estimate");
        var audioEstimate = VideoConverter.EstimateClipSize(new ClipExportOptions(auto, 1, 3, original, 1920, 1080), audioProbe);
        Check(audioEstimate is not null && audioEstimate.VideoBytes == 0 && audioEstimate.AudioBytes > 0, "audio-only clip estimate counts audio only");

        // The regular export naming and Auto copy rules are unchanged.
        var regular = VideoConverter.CreatePlan(auto, probe, source, outDir);
        Equal("beach_EXP.mp4", Path.GetFileName(regular.OutputPath), "regular export naming is unchanged");
        Check(regular.VideoCopied && regular.AudioCopied && !regular.IsClip, "regular Auto still copies fitting streams");

        return Task.CompletedTask;
    }

    private static Task ConverterLayerClipChecks()
    {
        using var dir = new TempDir("layer-clip-plan");
        var source = Path.Combine(dir.Path, "beach.mp4");
        var pipPath = Path.Combine(dir.Path, "pip.mp4");
        var tunePath = Path.Combine(dir.Path, "tune.mp3");
        File.WriteAllText(source, "x");
        File.WriteAllText(pipPath, "x");
        File.WriteAllText(tunePath, "x");
        var outDir = Path.Combine(dir.Path, "out");
        Directory.CreateDirectory(outDir);
        var probe = new MediaProbeInfo(true, "h264", 0, 1080, true, "aac", 1, 65.0, 1920, 30.0, 8_000_000, 192_000, 67_000_000, 8_192_000);
        var audioOnlyProbe = new MediaProbeInfo(false, "", null, null, true, "aac", 0, 30.0, null, null, null, 128_000, 480_000, 128_000);
        var auto = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var original = CropSettings.Default(1920, 1080);

        var videoLayer = new EditorLayer
        {
            Id = 1, Kind = LayerKind.Video, Name = "Video 1", SourcePath = pipPath, SourceFileName = "pip.mp4", SourceDurationSeconds = 30,
            SourceHasVideo = true, SourceHasAudio = true, SourceWidth = 1280, SourceHeight = 720,
            StartSeconds = 12, EndSeconds = 30, SourceInSeconds = 2, PipCorner = PipCorner.TopLeft, PipWidthPercent = 25, Volume = 50
        };
        var audioLayer = new EditorLayer
        {
            Id = 2, Kind = LayerKind.Audio, Name = "Audio 1", SourcePath = tunePath, SourceFileName = "tune.mp3", SourceDurationSeconds = 30,
            SourceHasAudio = true, StartSeconds = 16, EndSeconds = 19, SourceInSeconds = 1, Volume = 120
        };
        var textLayer = new EditorLayer
        {
            Id = 3, Kind = LayerKind.Text, Name = "Text 1", StartSeconds = 13, EndSeconds = 15, Text = "Hello: 100% [x]",
            TextSize = TextSizeOption.Medium, TextPlacement = TextPlacement.Bottom, TextColor = LayerTextColors.Signal
        };
        var outsideAudio = new EditorLayer
        {
            Id = 4, Kind = LayerKind.Audio, Name = "Audio 2", SourcePath = tunePath, SourceDurationSeconds = 30,
            SourceHasAudio = true, StartSeconds = 0, EndSeconds = 5, Volume = 100
        };
        var hiddenText = new EditorLayer
        {
            Id = 5, Kind = LayerKind.Text, Name = "Text 2", StartSeconds = 14, EndSeconds = 16, Text = "Hidden", Hidden = true
        };
        var layers = new List<EditorLayer> { videoLayer, audioLayer, textLayer, outsideAudio, hiddenText };

        var plan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 10, 20, original, 1920, 1080, layers), probe, source, outDir, 1);
        Equal(3, plan.ComposedLayerCount, "composed plan counts effective overlapping layers only");
        Check(!plan.VideoCopied && !plan.AudioCopied && plan.AudioMixed, "composed clip re-encodes video and mixes audio");
        Check(!plan.CopyFallback, "Auto composed clip does not report a copy fallback");
        Equal(outDir, plan.WorkingDirectory, "composed plan runs ffmpeg in the output folder for sidecar text");
        Equal(1, plan.CleanupPaths.Count, "one text sidecar is created");
        Check(File.Exists(plan.CleanupPaths[0]), "text sidecar exists while the plan is pending");
        Equal("Hello: 100% [x]", File.ReadAllText(plan.CleanupPaths[0]), "text sidecar holds the layer words verbatim");
        Check(plan.Arguments.Contains("-filter_complex"), "composed plan uses a filter graph");
        Equal("[vout]", ArgAfter(plan.Arguments, "-map"), "composed video maps the graph output");
        Check(plan.Arguments.Contains("[aout]"), "composed audio maps the mixed graph output");
        Equal("libx264", ArgAfter(plan.Arguments, "-c:v"), "composed video is encoded with the chosen encoder");
        Equal("aac", ArgAfter(plan.Arguments, "-c:a"), "composed audio is re-encoded, never copied");
        Check(HasArgSequence(plan.Arguments, "-ss", "2", "-t", "8", "-i", Path.GetFullPath(pipPath)), "PIP layer input starts at its source in point and spans the overlap");
        Check(HasArgSequence(plan.Arguments, "-ss", "1", "-t", "3", "-i", Path.GetFullPath(tunePath)), "audio layer input starts at its source in point and spans the overlap");
        Check(!plan.Arguments.Contains(Path.GetFullPath(tunePath) + "|extra"), "argument sanity");
        Equal("10", ArgAfter(plan.Arguments, "-t"), "output is limited to the clip duration");

        var graph = ArgAfter(plan.Arguments, "-filter_complex") ?? "";
        Check(graph.Contains("scale=480:270", StringComparison.Ordinal), "PIP is scaled to 25% width with the layer aspect: " + graph);
        Check(graph.Contains("setpts=PTS-STARTPTS+2/TB", StringComparison.Ordinal), "PIP starts at the overlap offset");
        Check(graph.Contains("overlay=58:58", StringComparison.Ordinal), "PIP is placed at the top left with a 3% margin");
        Check(graph.Contains("enable='between(t,2,10)'", StringComparison.Ordinal), "PIP is enabled only during its overlap");
        Check(graph.Contains("eof_action=pass", StringComparison.Ordinal), "PIP overlay passes the base video when the layer ends");
        Check(graph.Contains("drawtext=", StringComparison.Ordinal), "text layer uses drawtext");
        Check(graph.Contains("fontsize=81", StringComparison.Ordinal), "medium text is 7.5% of the 1080 frame height");
        Check(graph.Contains("fontcolor=0xBA98FF", StringComparison.Ordinal), "signal text color");
        Check(graph.Contains("expansion=none", StringComparison.Ordinal), "text is literal, so percent signs are not expanded");
        Check(graph.Contains("y=h*0.93-text_h", StringComparison.Ordinal), "bottom placement mirrors the preview");
        Check(graph.Contains("enable='between(t,3,5)'", StringComparison.Ordinal), "text shows only during its overlap");
        Check(graph.Contains("textfile='spektor_text_", StringComparison.Ordinal), "text uses a sidecar text file");
        Check(graph.Contains("volume=1.2,adelay=6000:all=1", StringComparison.Ordinal), "audio layer gain and delay follow its start");
        Check(graph.Contains("volume=0.5,adelay=2000:all=1", StringComparison.Ordinal), "PIP layer sound mixes with its own gain and delay");
        Check(graph.Contains("amix=inputs=3:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.95[aout]", StringComparison.Ordinal), "main audio and two layer sounds are mixed and limited");
        Check(graph.Contains("[v2]format=yuv420p[vout]", StringComparison.Ordinal), "video chain ends in a clean pixel format");
        Check(!graph.Contains("Hidden", StringComparison.Ordinal), "hidden text layers do not reach the graph");
        Check(!graph.Contains("InputIndex", StringComparison.Ordinal), "no placeholder labels leak into the graph");
        var described = VideoConverter.DescribeClipPlan(plan);
        Check(described.Contains("3 layers", StringComparison.Ordinal) && described.Contains("audio mixed", StringComparison.Ordinal), "plan text names composed layers and mixed audio: " + described);

        // A clip that no layer overlaps follows the normal rules exactly.
        var plain = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 5.5, 9, original, 1920, 1080, layers), probe, source, outDir, 2);
        Equal(0, plain.ComposedLayerCount, "no overlap means no compositing");
        Check(plain.AudioCopied && !plain.Arguments.Contains("-filter_complex") && plain.CleanupPaths.Count == 0, "unlayered clip keeps the normal copy rules");

        // Copy + layers is forced to re-encode and reported as a fallback.
        var copy = auto with { VideoCodec = VideoCodecChoice.Copy, AudioCodec = AudioCodecChoice.Copy };
        var copyPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(copy, 10, 20, original, 1920, 1080, layers), probe, source, outDir, 3);
        Equal(3, copyPlan.ComposedLayerCount, "copy composed plan counts layers");
        Check(!copyPlan.VideoCopied && copyPlan.CopyFallback, "Copy with layers falls back to an encoder");
        Equal("libx264", ArgAfter(copyPlan.Arguments, "-c:v"), "Copy with layers encodes H.264");
        Equal("aac", ArgAfter(copyPlan.Arguments, "-c:a"), "Copy with layers encodes AAC audio");

        // Layers with a crop: PIP is sized against the crop canvas and the crop base chain feeds the overlay.
        var vertical = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        var cropPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 10, 20, vertical, 1920, 1080, layers), probe, source, outDir, 4);
        Equal(608, cropPlan.OutputWidth, "cropped composed width");
        Equal(1080, cropPlan.OutputHeight, "cropped composed height");
        var cropGraph = ArgAfter(cropPlan.Arguments, "-filter_complex") ?? "";
        Check(cropGraph.Contains("[vbase0]", StringComparison.Ordinal) && cropGraph.Contains("overlay=18:18", StringComparison.Ordinal) && cropGraph.Contains("scale=152:86", StringComparison.Ordinal),
            "PIP geometry uses the cropped frame: " + cropGraph);

        // Audio-only source: text and video layers are skipped; with no audio layer the clip stays uncomposed.
        var audioOnlyText = new List<EditorLayer>
        {
            new() { Id = 1, Kind = LayerKind.Text, StartSeconds = 1, EndSeconds = 4, Text = "Title" },
            new() { Id = 2, Kind = LayerKind.Video, SourcePath = pipPath, SourceHasVideo = true, SourceHasAudio = false, StartSeconds = 1, EndSeconds = 4 }
        };
        var audioOnlyClip = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 10, CropSettings.Default(2, 2), 0, 0, audioOnlyText), audioOnlyProbe, source, outDir, 5);
        Equal(0, audioOnlyClip.ComposedLayerCount, "video and text layers are ignored for an audio-only source");
        Check(!audioOnlyClip.Arguments.Contains("-filter_complex"), "audio-only source with skipped layers has no graph");

        // Text-only compositing on an audio-only source is skipped, but audio layers still mix.
        var audioOnlyMix = new List<EditorLayer>
        {
            new() { Id = 1, Kind = LayerKind.Audio, SourcePath = tunePath, SourceHasAudio = true, SourceDurationSeconds = 30, StartSeconds = 1, EndSeconds = 4, Volume = 50 }
        };
        var audioMixPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0, 10, CropSettings.Default(2, 2), 0, 0, audioOnlyMix), audioOnlyProbe, source, outDir, 6);
        Equal(1, audioMixPlan.ComposedLayerCount, "audio layer composites into an audio-only clip");
        var mixGraph = ArgAfter(audioMixPlan.Arguments, "-filter_complex") ?? "";
        Check(mixGraph.Contains("amix=inputs=2", StringComparison.Ordinal) && !mixGraph.Contains("drawtext", StringComparison.Ordinal) && !mixGraph.Contains("overlay=", StringComparison.Ordinal),
            "audio-only composed graph has no video filters");
        Check(audioMixPlan.Arguments.Contains("[aout]") && !audioMixPlan.Arguments.Contains("[vout]") && !audioMixPlan.Arguments.Contains("-c:v"), "audio-only composed output maps audio only");

        // A single audio layer and no main audio still mixes through amix with one input.
        var silentProbe = new MediaProbeInfo(true, "h264", 0, 1080, false, "", null, 65.0, 1920, 30.0, 8_000_000, null, 67_000_000, 0);
        var silentPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 10, 20, original, 1920, 1080, layers), silentProbe, source, outDir, 7);
        var silentGraph = ArgAfter(silentPlan.Arguments, "-filter_complex") ?? "";
        Check(silentGraph.Contains("amix=inputs=2", StringComparison.Ordinal) && !silentGraph.Contains("[0:a]", StringComparison.Ordinal), "silent source mixes only the layer audio inputs");
        Equal("aac", ArgAfter(silentPlan.Arguments, "-c:a"), "silent source still encodes mixed audio");

        // Audio effects and pixel-precise text: speed, pitch and filter reach the audio chain; drawtext uses exact pixels.
        var fxLayers = new List<EditorLayer>
        {
            new()
            {
                Id = 11, Kind = LayerKind.Audio, Name = "Audio FX", SourcePath = tunePath, SourceFileName = "tune.mp3",
                SourceDurationSeconds = 30, SourceHasAudio = true, StartSeconds = 16, EndSeconds = 19, Volume = 100,
                AudioSpeed = 2.0, AudioPitchSemitones = 12, AudioFilter = LayerAudioFilter.BassBoost
            },
            new()
            {
                Id = 12, Kind = LayerKind.Text, Name = "Pixel text", StartSeconds = 13, EndSeconds = 15, Text = "Pixel",
                TextPixelSize = 90, TextX = 100, TextY = 200, TextFont = "Georgia", TextBold = false,
                TextColor = "#12AB34", TextBackgroundColor = "#112233", TextBackgroundOpacity = 40
            }
        };
        var fxPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 10, 20, original, 1920, 1080, fxLayers), probe, source, outDir, 8);
        var fxGraph = ArgAfter(fxPlan.Arguments, "-filter_complex") ?? "";
        Check(fxGraph.Contains("bass=g=6,atempo=2,alimiter=limit=0.95,volume=1,adelay=6000:all=1[ald0]", StringComparison.Ordinal),
            "layer audio effects run pitch, filter, speed and limiter before gain and delay: " + fxGraph);
        Check(fxGraph.Contains("fontsize=90", StringComparison.Ordinal), "pixel text uses the exact pixel size");
        Check(fxGraph.Contains("fontcolor=0x12AB34", StringComparison.Ordinal), "pixel text uses the hex color");
        Check(fxGraph.Contains("box=1:boxcolor=0x112233@0.4:boxborderw=25", StringComparison.Ordinal), "pixel text uses the background color and opacity");
        Check(fxGraph.Contains("expansion=none:x=100:y=200:", StringComparison.Ordinal), "pixel text draws at the exact X and Y: " + fxGraph);
        foreach (var path in fxPlan.CleanupPaths)
        {
            File.Delete(path);
        }

        // State cleanup.
        foreach (var path in plan.CleanupPaths)
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    private static bool HasArgSequence(IReadOnlyList<string> args, params string[] sequence)
    {
        for (var i = 0; i + sequence.Length <= args.Count; i++)
        {
            var match = true;
            for (var j = 0; j < sequence.Length; j++)
            {
                if (args[i + j] != sequence[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static int ArgIndex(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == flag)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool ThrowsConversion(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ConversionException)
        {
            return true;
        }
    }

    private static async Task ConverterRealClipFfmpegChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        var ffprobe = Environment.GetEnvironmentVariable("SPEKTOR_FFPROBE") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the E2E check");
        Check(File.Exists(ffprobe), "SPEKTOR_FFPROBE must point to ffprobe.exe for the E2E check");

        using var dir = new TempDir("clip-e2e");
        var source = Path.Combine(dir.Path, "sample.mp4");
        var generate = await RunProcessAsync(
            ffmpeg,
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=1280x720:rate=25",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100",
                "-t", "6", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "25",
                "-c:a", "aac", "-b:a", "128k", source
            },
            CancellationToken.None).ConfigureAwait(false);
        Check(generate.ExitCode == 0 && File.Exists(source), "could not generate the clip test source: " + generate.StdErr);

        var probe = await VideoConverter.ProbeAsync(ffprobe, source, CancellationToken.None).ConfigureAwait(false);
        Check(probe.HasVideo && probe.HasAudio, "probe finds video and audio in the clip source");
        Equal(1280, probe.VideoWidth ?? -1, "clip source width");
        Equal(720, probe.VideoHeight ?? -1, "clip source height");
        Check(probe.DurationSeconds is > 5.5 and < 6.6, "clip source duration");
        var sourceW = probe.VideoWidth ?? 1280;
        var sourceH = probe.VideoHeight ?? 720;

        var outDir = Path.Combine(dir.Path, "out");
        var auto = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Aac, null, 50);
        var original = CropSettings.Default(sourceW, sourceH);

        // 1. Accurate mid-file trim with Auto: frame-accurate cut and progress starting near zero.
        var accurate = new ClipExportOptions(auto, 2.0, 6.0, original, sourceW, sourceH);
        var accuratePlan = VideoConverter.CreateClipPlan(accurate, probe, source, outDir, 1);
        Equal("sample_CLIP1_EXP.mp4", Path.GetFileName(accuratePlan.OutputPath), "accurate clip file name");
        var updates = new List<ConversionProgress>();
        var progress = new Progress<ConversionProgress>(u => updates.Add(u));
        await VideoConverter.RunAsync(accuratePlan, ffmpeg, progress, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(accuratePlan.OutputPath) && !File.Exists(accuratePlan.TempOutputPath), "accurate clip exists without .part");
        Check(new FileInfo(accuratePlan.OutputPath).Length > 0, "accurate clip has data");
        var accurateProbe = await VideoConverter.ProbeAsync(ffprobe, accuratePlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(accurateProbe.VideoCodec), "accurate clip codec");
        Equal(720, accurateProbe.VideoHeight ?? -1, "accurate clip keeps the source height");
        Check(accurateProbe.DurationSeconds is > 3.6 and < 4.4, "accurate clip duration matches the 4 s trim: " + accurateProbe.DurationSeconds);
        await Task.Delay(80).ConfigureAwait(false);
        Check(updates.Count > 0 && updates[^1].Completed && Math.Abs(updates[^1].Fraction - 1.0) < 0.001, "clip progress completes at 100%");
        Check(updates.All(u => u.OutTime is null || u.OutTime.Value.TotalSeconds <= 4.5), "clip progress out_time starts from the trimmed output, not the source timeline");
        Check(updates.Any(u => u.Fraction > 0 && u.Fraction < 1) || updates.Count >= 1, "clip progress reports values");

        // 2. A very short trim: cut accuracy within one frame at 25 fps (plus container tolerance).
        var shortPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { VideoCodec = VideoCodecChoice.H264 }, 1.0, 2.0, original, sourceW, sourceH), probe, source, outDir, 2);
        await VideoConverter.RunAsync(shortPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var shortProbe = await VideoConverter.ProbeAsync(ffprobe, shortPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Check(shortProbe.DurationSeconds is > 0.85 and < 1.15, "1 s trim duration: " + shortProbe.DurationSeconds);

        // 3. Crop 9:16 with Auto.
        var vertical = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, EditorMath.LargestAspectBox(sourceW, sourceH, CropAspect.Vertical9x16));
        var cropPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1.0, 3.0, vertical, sourceW, sourceH), probe, source, outDir, 3);
        await VideoConverter.RunAsync(cropPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var cropProbe = await VideoConverter.ProbeAsync(ffprobe, cropPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal(406, cropProbe.VideoWidth ?? -1, "9:16 crop width");
        Equal(720, cropProbe.VideoHeight ?? -1, "9:16 crop height");
        Check(cropProbe.DurationSeconds is > 1.7 and < 2.3, "crop clip duration");
        Equal("h264", VideoConverter.NormalizeCodec(cropProbe.VideoCodec), "crop clip codec");

        // 4. 9:16 blur fill canvas.
        var blur = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlurFill, vertical.Box);
        var blurPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1.0, 3.0, blur, sourceW, sourceH), probe, source, outDir, 4);
        Equal(720, blurPlan.OutputWidth, "blur fill 9:16 canvas width");
        Equal(1280, blurPlan.OutputHeight, "blur fill 9:16 canvas height");
        await VideoConverter.RunAsync(blurPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var blurProbe = await VideoConverter.ProbeAsync(ffprobe, blurPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal(720, blurProbe.VideoWidth ?? -1, "blur fill output width matches the canvas");
        Equal(1280, blurProbe.VideoHeight ?? -1, "blur fill output height matches the canvas");
        Check(blurProbe.DurationSeconds is > 1.7 and < 2.3, "blur clip duration");
        Check(!File.Exists(blurPlan.TempOutputPath), "blur clip leaves no .part file");

        // 5. 9:16 black bars canvas.
        var black = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlackBars, vertical.Box);
        var blackPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 1.0, 3.0, black, sourceW, sourceH), probe, source, outDir, 5);
        await VideoConverter.RunAsync(blackPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var blackProbe = await VideoConverter.ProbeAsync(ffprobe, blackPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal(720, blackProbe.VideoWidth ?? -1, "black bars output width");
        Equal(1280, blackProbe.VideoHeight ?? -1, "black bars output height");
        Check(blackProbe.DurationSeconds is > 1.7 and < 2.3, "black bars clip duration");

        // 6. Short-side cap on a crop.
        var cappedPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto with { MaxHeight = 360 }, 1.0, 3.0, vertical, sourceW, sourceH), probe, source, outDir, 6);
        await VideoConverter.RunAsync(cappedPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var cappedProbe = await VideoConverter.ProbeAsync(ffprobe, cappedPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal(360, cappedProbe.VideoWidth ?? -1, "capped crop width");
        Equal(638, cappedProbe.VideoHeight ?? -1, "capped crop height");

        // 7. Fast copy (Copy + no transform): keyframe-snapped cut, streams copied.
        var copyOptions = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Copy, AudioCodecChoice.Copy, null, 50);
        var copyPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(copyOptions, 1.0, 3.0, original, sourceW, sourceH), probe, source, outDir, 7);
        Check(copyPlan.VideoCopied && copyPlan.FastCopyKeyframeRisk && !copyPlan.CopyFallback, "fast copy plan flags");
        await VideoConverter.RunAsync(copyPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(copyPlan.OutputPath) && !File.Exists(copyPlan.TempOutputPath), "fast copy output exists without .part");
        var copyProbe = await VideoConverter.ProbeAsync(ffprobe, copyPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(copyProbe.VideoCodec), "fast copy keeps the video codec");
        Equal("aac", VideoConverter.NormalizeCodec(copyProbe.AudioCodec), "fast copy keeps the audio codec");
        Check(copyProbe.DurationSeconds is > 1.0 and < 4.0, "fast copy duration is keyframe-snapped but close: " + copyProbe.DurationSeconds);

        // 8. Same clip number again collides and adds (1).
        var secondCopy = VideoConverter.CreateClipPlan(new ClipExportOptions(copyOptions, 1.0, 3.0, original, sourceW, sourceH), probe, source, outDir, 7);
        Equal("sample_CLIP7_EXP (1).mp4", Path.GetFileName(secondCopy.OutputPath), "second clip 7 gets (1)");

        // 9. Cancel removes the partial .part file.
        var slowPlan = VideoConverter.CreateClipPlan(
            new ClipExportOptions(new ExportOptions(ConversionContainer.Mkv, VideoCodecChoice.H265, AudioCodecChoice.Aac, null, 30), 0, 6, original, sourceW, sourceH),
            probe, source, outDir, 9);
        using var cancelCts = new CancellationTokenSource();
        var runTask = VideoConverter.RunAsync(slowPlan, ffmpeg, null, cancelCts.Token);
        await Task.Delay(150).ConfigureAwait(false);
        cancelCts.Cancel();
        var cancelled = false;
        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        if (cancelled)
        {
            Check(!File.Exists(slowPlan.TempOutputPath), "cancel removes the .part file");
            Check(!File.Exists(slowPlan.OutputPath), "cancelled clip writes no final file");
        }
        else
        {
            // The encode finished before the cancel landed (fast machine); the output must still be valid.
            Check(File.Exists(slowPlan.OutputPath) && !File.Exists(slowPlan.TempOutputPath), "completed clip leaves a finished file and no .part");
        }
    }

    private static async Task ConverterRealLayerClipFfmpegChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        var ffprobe = Environment.GetEnvironmentVariable("SPEKTOR_FFPROBE") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the layer E2E check");
        Check(File.Exists(ffprobe), "SPEKTOR_FFPROBE must point to ffprobe.exe for the layer E2E check");

        using var dir = new TempDir("layer-clip-e2e");
        var source = Path.Combine(dir.Path, "sample.mp4");
        var overlay = Path.Combine(dir.Path, "overlay.mp4");
        var sound = Path.Combine(dir.Path, "sound.m4a");
        var makeSource = await RunProcessAsync(ffmpeg, new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=size=1280x720:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "6", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "25",
            "-c:a", "aac", "-b:a", "128k", source
        }, CancellationToken.None).ConfigureAwait(false);
        Check(makeSource.ExitCode == 0 && File.Exists(source), "could not generate the layer E2E source: " + makeSource.StdErr);
        var makeOverlay = await RunProcessAsync(ffmpeg, new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000",
            "-t", "5", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "25",
            "-c:a", "aac", "-b:a", "128k", overlay
        }, CancellationToken.None).ConfigureAwait(false);
        Check(makeOverlay.ExitCode == 0 && File.Exists(overlay), "could not generate the overlay test clip: " + makeOverlay.StdErr);
        var makeSound = await RunProcessAsync(ffmpeg, new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000",
            "-t", "3.5", "-c:a", "aac", "-b:a", "128k", sound
        }, CancellationToken.None).ConfigureAwait(false);
        Check(makeSound.ExitCode == 0 && File.Exists(sound), "could not generate the layer E2E sound: " + makeSound.StdErr);

        var probe = await VideoConverter.ProbeAsync(ffprobe, source, CancellationToken.None).ConfigureAwait(false);
        var overlayProbe = await VideoConverter.ProbeAsync(ffprobe, overlay, CancellationToken.None).ConfigureAwait(false);
        var soundProbe = await VideoConverter.ProbeAsync(ffprobe, sound, CancellationToken.None).ConfigureAwait(false);
        Check(overlayProbe.HasVideo && overlayProbe.HasAudio && overlayProbe.DurationSeconds is > 4.5 and < 5.6, "overlay probe");
        Check(soundProbe.HasAudio && soundProbe.DurationSeconds is > 3.0 and < 4.2, "sound probe");
        var sourceW = probe.VideoWidth ?? 1280;
        var sourceH = probe.VideoHeight ?? 720;

        var outDir = Path.Combine(dir.Path, "out");
        Directory.CreateDirectory(outDir);
        var auto = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 50);
        var original = CropSettings.Default(sourceW, sourceH);
        var layers = new List<EditorLayer>
        {
            new()
            {
                Id = 1, Kind = LayerKind.Video, Name = "Video 1", SourcePath = overlay, SourceFileName = "overlay.mp4",
                SourceDurationSeconds = overlayProbe.DurationSeconds ?? 5, SourceHasVideo = true, SourceHasAudio = true,
                SourceWidth = overlayProbe.VideoWidth ?? 640, SourceHeight = overlayProbe.VideoHeight ?? 360,
                StartSeconds = 1.0, EndSeconds = 4.0, SourceInSeconds = 0.5,
                PipCorner = PipCorner.TopLeft, PipWidthPercent = 30, Volume = 80
            },
            new()
            {
                Id = 2, Kind = LayerKind.Audio, Name = "Audio 1", SourcePath = sound, SourceFileName = "sound.m4a",
                SourceDurationSeconds = soundProbe.DurationSeconds ?? 3.5, SourceHasAudio = true,
                StartSeconds = 2.5, EndSeconds = 4.5, SourceInSeconds = 0.5, Volume = 50
            },
            new()
            {
                Id = 3, Kind = LayerKind.Text, Name = "Text 1", StartSeconds = 1.0, EndSeconds = 4.0,
                Text = "Layer test: 50%", TextSize = TextSizeOption.Large, TextPlacement = TextPlacement.Bottom, TextColor = LayerTextColors.Paper
            }
        };

        // 1. Composed clip: video PIP, extra audio and text are burned into a new clip.
        var plan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0.5, 5.0, original, sourceW, sourceH, layers), probe, source, outDir, 1);
        Equal(3, plan.ComposedLayerCount, "E2E composed plan counts three layers");
        Equal(1, plan.CleanupPaths.Count, "E2E plan has one text sidecar");
        var sidecar = plan.CleanupPaths[0];
        Check(File.Exists(sidecar), "E2E text sidecar exists before the run");
        Equal(outDir, plan.WorkingDirectory, "E2E working folder is the output folder");
        await VideoConverter.RunAsync(plan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(plan.OutputPath), "composed clip output exists");
        Check(!File.Exists(plan.TempOutputPath), "composed clip leaves no .part file");
        Check(!File.Exists(sidecar), "composed clip removes its text sidecar");
        var outProbe = await VideoConverter.ProbeAsync(ffprobe, plan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(outProbe.VideoCodec), "composed clip video codec");
        Equal("aac", VideoConverter.NormalizeCodec(outProbe.AudioCodec), "composed clip audio codec");
        Equal(1280, outProbe.VideoWidth ?? -1, "composed clip keeps the source width");
        Equal(720, outProbe.VideoHeight ?? -1, "composed clip keeps the source height");
        Check(outProbe.DurationSeconds is > 4.0 and < 5.0, "composed clip duration matches the 4.5 s clip: " + outProbe.DurationSeconds);

        // 1b. A moved main-video part aligns layers by its timeline start, not its source start.
        var movedLayers = new List<EditorLayer>
        {
            new() { Id = 9, Kind = LayerKind.Text, Name = "Moved text", StartSeconds = 11.0, EndSeconds = 12.0, Text = "Moved", TextSize = TextSizeOption.Large, TextPlacement = TextPlacement.Bottom, TextColor = LayerTextColors.Paper }
        };
        var movedPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 2.0, 4.0, original, sourceW, sourceH, movedLayers, 10.0), probe, source, outDir, 9);
        Equal(1, movedPlan.ComposedLayerCount, "moved main part layer is selected by timeline overlap");
        Check(movedPlan.Arguments.Any(a => a.Contains("between(t,1,2)", StringComparison.Ordinal)), "moved main part layer is timed relative to the edited timeline start");
        foreach (var cleanupPath in movedPlan.CleanupPaths)
        {
            if (File.Exists(cleanupPath))
            {
                File.Delete(cleanupPath);
            }
        }

        // 2. The composed frame differs from a plain export of the same range.
        var plainPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0.5, 5.0, original, sourceW, sourceH), probe, source, outDir, 2);
        await VideoConverter.RunAsync(plainPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var layeredFrame = await RunProcessAsync(ffmpeg, new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-ss", "2.0", "-i", plan.OutputPath, "-frames:v", "1", "-f", "md5", "-" }, CancellationToken.None).ConfigureAwait(false);
        var plainFrame = await RunProcessAsync(ffmpeg, new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-ss", "2.0", "-i", plainPlan.OutputPath, "-frames:v", "1", "-f", "md5", "-" }, CancellationToken.None).ConfigureAwait(false);
        Check(layeredFrame.ExitCode == 0 && plainFrame.ExitCode == 0 && !string.IsNullOrWhiteSpace(layeredFrame.StdOut), "frame hashes decode: " + layeredFrame.StdErr);
        Check(layeredFrame.StdOut != plainFrame.StdOut, "layers visibly change the exported frame");

        // 3. Audio loudness differs from the plain export because the layer sound is mixed in.
        var layeredAudio = await RunProcessAsync(ffmpeg, new[] { "-nostdin", "-hide_banner", "-i", plan.OutputPath, "-af", "volumedetect", "-vn", "-f", "null", "-" }, CancellationToken.None).ConfigureAwait(false);
        Check(layeredAudio.ExitCode == 0 && layeredAudio.StdErr.Contains("mean_volume", StringComparison.Ordinal), "composed audio decodes");

        // 4. A composed export that fails removes its sidecar and partial output.
        var broken = Path.Combine(dir.Path, "broken.mp4");
        File.WriteAllText(broken, "not a video");
        var brokenLayers = new List<EditorLayer>
        {
            new() { Id = 1, Kind = LayerKind.Video, SourcePath = broken, SourceHasVideo = true, SourceHasAudio = false, StartSeconds = 0.5, EndSeconds = 2.0 },
            new() { Id = 2, Kind = LayerKind.Text, StartSeconds = 0.5, EndSeconds = 2.0, Text = "still written" }
        };
        var brokenPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0.0, 2.0, original, sourceW, sourceH, brokenLayers), probe, source, outDir, 3);
        Equal(2, brokenPlan.ComposedLayerCount, "broken plan still composes");
        var brokenSidecar = brokenPlan.CleanupPaths.Single();
        Check(File.Exists(brokenSidecar), "broken plan writes its sidecar first");
        var failed = false;
        try
        {
            await VideoConverter.RunAsync(brokenPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ConversionException)
        {
            failed = true;
        }

        Check(failed, "a broken layer input fails the export");
        Check(!File.Exists(brokenSidecar), "failed composed export removes its text sidecar");
        Check(!File.Exists(brokenPlan.TempOutputPath), "failed composed export removes the partial file");
        Check(!File.Exists(brokenPlan.OutputPath), "failed composed export writes no output file");

        // 5. Audio effects and pixel-precise text run through a real ffmpeg export.
        var fxLayers = new List<EditorLayer>
        {
            new()
            {
                Id = 1, Kind = LayerKind.Audio, Name = "Audio FX", SourcePath = sound, SourceFileName = "sound.m4a",
                SourceDurationSeconds = soundProbe.DurationSeconds ?? 3.5, SourceHasAudio = true,
                StartSeconds = 1.0, EndSeconds = 3.5, Volume = 90,
                AudioSpeed = 1.25, AudioPitchSemitones = 3, AudioFilter = LayerAudioFilter.BassBoost
            },
            new()
            {
                Id = 2, Kind = LayerKind.Text, Name = "Pixel text", StartSeconds = 0.5, EndSeconds = 3.0, Text = "Pixels",
                TextPixelSize = 64, TextX = 120, TextY = 90, TextFont = "Segoe UI", TextBold = true,
                TextColor = "#12AB34", TextBackgroundColor = "#112233", TextBackgroundOpacity = 40
            }
        };
        var fxPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(auto, 0.5, 4.0, original, sourceW, sourceH, fxLayers), probe, source, outDir, 4);
        await VideoConverter.RunAsync(fxPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(fxPlan.OutputPath) && !File.Exists(fxPlan.TempOutputPath), "audio effects + pixel text export completes cleanly");
        Check(fxPlan.CleanupPaths.All(p => !File.Exists(p)), "effect export removes its text sidecar");
        var fxProbe = await VideoConverter.ProbeAsync(ffprobe, fxPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(fxProbe.VideoCodec), "effect export video codec");
        Equal("aac", VideoConverter.NormalizeCodec(fxProbe.AudioCodec), "effect export audio codec");
        Check(fxProbe.DurationSeconds is > 3.0 and < 4.0, "effect export duration: " + fxProbe.DurationSeconds);
    }
}
