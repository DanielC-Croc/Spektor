using System.IO;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static Task Update13ThemeAndPlanChecks()
    {
        // Theme presets: four families, each with a dark and light palette and suggested accents.
        Equal(4, ThemeManager.Presets.Count, "theme preset count");
        Check(ThemeManager.Presets.Select(p => p.Id).SequenceEqual(new[] { "midnight", "ember", "tide", "moss" }), "theme preset ids");
        Equal("midnight", ThemeManager.NormalizePreset(null), "null preset falls back");
        Equal("midnight", ThemeManager.NormalizePreset("unknown"), "unknown preset falls back");
        Equal("ember", ThemeManager.NormalizePreset("  EMBER "), "preset id trims and lowercases");
        Equal("Dark", ThemeManager.NormalizeMode(""), "empty mode falls back to Dark");
        Equal("Dark", ThemeManager.NormalizeMode("bogus"), "bad mode falls back to Dark");
        Equal("Light", ThemeManager.NormalizeMode("light"), "light mode normalizes");
        Equal(ThemeManager.FollowWindowsMode, ThemeManager.NormalizeMode("follow windows"), "follow windows normalizes");
        Equal(ThemeManager.FollowWindowsMode, ThemeManager.NormalizeMode("system"), "system alias normalizes");
        Check(!ThemeManager.ResolveDark("Light"), "light mode resolves not dark");
        Check(ThemeManager.ResolveDark("Dark"), "dark mode resolves dark");
        foreach (var preset in ThemeManager.Presets)
        {
            Check(preset.Dark.Obsidian != preset.Light.Obsidian, preset.Id + " dark and light backgrounds differ");
            Check(preset.Dark.Graphite != preset.Light.Graphite, preset.Id + " graphite differs by mode");
            Check(preset.Dark.Paper != preset.Light.Paper, preset.Id + " text color differs by mode");
            Check(preset.Dark.OverlayHigh != preset.Dark.OverlayMid && preset.Dark.OverlayMid != preset.Dark.OverlayLow, preset.Id + " overlay gradient has distinct stops");
            Check(preset.Dark.AudioHigh != preset.Dark.AudioLow, preset.Id + " audio backdrop has distinct stops");
            Equal(preset.DarkAccent, ThemeManager.SuggestedAccent(preset.Id, "Dark"), preset.Id + " dark suggested accent");
            Equal(preset.LightAccent, ThemeManager.SuggestedAccent(preset.Id, "Light"), preset.Id + " light suggested accent");
            Check(preset.DarkAccent != preset.LightAccent, preset.Id + " suggested accent differs by mode");
        }

        Check(ThemeManager.Presets.Select(p => p.Dark.Obsidian).Distinct().Count() == 4, "each preset has its own dark background");
        Check(ThemeManager.Presets.Select(p => p.Light.Obsidian).Distinct().Count() == 4, "each preset has its own light background");
        Check(ThemeManager.Presets.Select(p => p.DarkAccent).Distinct().Count() == 4, "each preset suggests its own dark accent");
        Check(ThemeManager.Presets.Select(p => p.LightAccent).Distinct().Count() == 4, "each preset suggests its own light accent");
        Check(ThemeManager.Presets.Select(p => p.Dark.Graphite).Distinct().Count() == 4, "presets change panel colors too");

        // Settings defaults and normalization.
        var defaults = new AppSettings();
        Equal("midnight", defaults.ThemePreset, "default theme preset");
        Equal("Dark", defaults.ThemeMode, "default theme mode");
        Check(defaults.AutoPlaylist, "AutoPlaylist defaults on");
        Check(!defaults.AutoNext, "AutoNext defaults off");
        Equal("", defaults.ExportFolder, "default export folder is empty");
        var badTheme = new AppSettings { ThemePreset = "neon", ThemeMode = "sepia", ExportFolder = "  " };
        badTheme.Normalize();
        Equal("midnight", badTheme.ThemePreset, "bad preset normalizes to midnight");
        Equal("Dark", badTheme.ThemeMode, "bad mode normalizes to Dark");
        Equal("", badTheme.ExportFolder, "blank export folder stays empty");
        var goodTheme = new AppSettings { ThemePreset = "TIDE", ThemeMode = "followwindows", ExportFolder = " D:\\Exports " };
        goodTheme.Normalize();
        Equal("tide", goodTheme.ThemePreset, "valid preset normalizes to its id");
        Equal(ThemeManager.FollowWindowsMode, goodTheme.ThemeMode, "valid mode normalizes");
        Equal("D:\\Exports", goodTheme.ExportFolder, "export folder trims");

        // Default export folders: C:\Videos\Spektor with exports and clips subfolders.
        Equal(@"C:\Videos\Spektor", ExportPaths.Root(null), "default export root");
        Equal(@"C:\Videos\Spektor", ExportPaths.Root("   "), "blank root falls back");
        Equal(@"C:\Videos\Spektor\exports", ExportPaths.ExportsDirectory(""), "exports subfolder");
        Equal(@"C:\Videos\Spektor\clips", ExportPaths.ClipsDirectory(""), "clips subfolder");
        using (var dir = new TempDir("exports"))
        {
            var custom = Path.Combine(dir.Path, "MyExports");
            Equal(Path.GetFullPath(custom), ExportPaths.Root(custom), "custom root is used");
            Equal(Path.Combine(Path.GetFullPath(custom), "exports"), ExportPaths.ExportsDirectory(custom), "custom exports subfolder");
            var ensured = ExportPaths.EnsureExports(custom);
            Check(ensured is not null && Directory.Exists(ensured), "EnsureExports creates the exports folder");
            var ensuredClips = ExportPaths.EnsureClips(custom);
            Check(ensuredClips is not null && Directory.Exists(ensuredClips), "EnsureClips creates the clips folder");
        }

        // Animated GIF / animated WebP containers.
        var gif = ConversionContainerOption.For(ConversionContainer.Gif);
        Equal(".gif", gif.Extension, "GIF extension");
        Equal("gif", gif.Muxer, "GIF muxer");
        var webp = ConversionContainerOption.For(ConversionContainer.AnimatedWebP);
        Equal(".webp", webp.Extension, "animated WebP extension");
        Equal("webp", webp.Muxer, "WebP muxer");
        Check(ConversionContainerOption.All.Any(c => c.Container == ConversionContainer.Gif), "GIF is in the file type list");
        Check(ConversionContainerOption.All.Any(c => c.Container == ConversionContainer.AnimatedWebP), "animated WebP is in the file type list");
        Check(VideoConverter.IsAnimatedImage(ConversionContainer.Gif) && VideoConverter.IsAnimatedImage(ConversionContainer.AnimatedWebP), "animated containers detected");
        Check(!VideoConverter.IsAnimatedImage(ConversionContainer.Mp4), "MP4 is not an animated image");
        Check(ExportOptions.AllowedVideoCodecs(ConversionContainer.Gif).SequenceEqual(new[] { VideoCodecChoice.Auto }), "GIF only allows Auto video codec");
        Check(ExportOptions.AllowedAudioCodecs(ConversionContainer.AnimatedWebP).SequenceEqual(new[] { AudioCodecChoice.Auto }), "animated WebP only allows Auto audio codec");
        var normalizedAnim = new ExportOptions(ConversionContainer.Gif, VideoCodecChoice.H265, AudioCodecChoice.Aac, 1080, 50, 10).Normalize();
        Equal(VideoCodecChoice.Auto, normalizedAnim.VideoCodec, "GIF video codec normalizes to Auto");
        Equal(AudioCodecChoice.Auto, normalizedAnim.AudioCodec, "GIF audio codec normalizes to Auto");

        using var planDir = new TempDir("anim-plan");
        var source = Path.Combine(planDir.Path, "beach.mp4");
        File.WriteAllText(source, "x");
        var outDir = Path.Combine(planDir.Path, "out");
        var probe = new MediaProbeInfo(true, "h264", 0, 1080, true, "aac", 1, 65.0, 1920, 30.0, 8_000_000, 192_000, 67_000_000, 8_192_000);
        var original = CropSettings.Default(1920, 1080);

        // GIF export plan: re-encode at 15 fps by default, palette stage, no audio.
        var gifOptions = new ExportOptions(ConversionContainer.Gif, VideoCodecChoice.Auto, AudioCodecChoice.Auto, 480, 50);
        var gifPlan = VideoConverter.CreatePlan(gifOptions, probe, source, outDir);
        Equal(Path.Combine(outDir, "beach_EXP.gif"), gifPlan.OutputPath, "GIF export name");
        Check(!gifPlan.VideoCopied && !gifPlan.AudioCopied && !gifPlan.HasAudio, "GIF plan flags");
        Equal("gif", ArgAfter(gifPlan.Arguments, "-c:v"), "GIF encoder");
        Equal("gif", ArgAfter(gifPlan.Arguments, "-f"), "GIF muxer");
        Equal("0", ArgAfter(gifPlan.Arguments, "-loop"), "GIF loops forever");
        Check(gifPlan.Arguments.Contains("-an"), "GIF drops audio");
        Check(ArgAfter(gifPlan.Arguments, "-c:a") is null, "GIF has no audio encoder");
        Check(ArgAfter(gifPlan.Arguments, "-map") == "0:0", "GIF maps only the video stream");
        var gifVf = ArgAfter(gifPlan.Arguments, "-vf") ?? "";
        Check(gifVf.Contains("scale=w=-2:h='min(ih,480)'", StringComparison.Ordinal), "GIF export scales to the cap: " + gifVf);
        Check(gifVf.Contains("fps=15", StringComparison.Ordinal), "GIF default frame rate is 15: " + gifVf);
        Check(gifVf.Contains("palettegen=max_colors=160", StringComparison.Ordinal), "GIF palette size follows compression: " + gifVf);
        Check(gifVf.Contains("paletteuse", StringComparison.Ordinal) && gifVf.Contains("split[s0][s1]", StringComparison.Ordinal), "GIF uses palettegen and paletteuse: " + gifVf);
        Check(VideoConverter.EstimateSize(gifOptions, probe) is null, "GIF has no size estimate");
        Equal(VideoConverter.AnimationNotice, VideoConverter.ClipNotice(gifOptions, original, probe), "GIF clip notice");
        Check(VideoConverter.DescribeCompression(gifOptions).Contains("GIF palette", StringComparison.Ordinal), "GIF compression hint");

        var gifNoScale = VideoConverter.CreatePlan(gifOptions with { MaxHeight = null, FrameRate = 24 }, probe, source, outDir);
        var gifNoScaleVf = ArgAfter(gifNoScale.Arguments, "-vf") ?? "";
        Check(gifNoScaleVf.StartsWith("fps=24,", StringComparison.Ordinal), "GIF no-scale plan starts with fps: " + gifNoScaleVf);
        Check(!gifNoScaleVf.Contains("fps=15", StringComparison.Ordinal), "chosen frame rate replaces the 15 fps default");
        Check(ArgAfter(gifNoScale.Arguments, "-r") is null, "animation frame rate is in the filter, not -r");

        // Animated WebP plan: libwebp_anim at default 15 fps, quality follows compression.
        var webpOptions = new ExportOptions(ConversionContainer.AnimatedWebP, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 100);
        var webpPlan = VideoConverter.CreatePlan(webpOptions, probe, source, outDir);
        Equal(Path.Combine(outDir, "beach_EXP.webp"), webpPlan.OutputPath, "animated WebP export name");
        Check(!webpPlan.VideoCopied && !webpPlan.HasAudio, "animated WebP plan flags");
        Equal("fps=15", ArgAfter(webpPlan.Arguments, "-vf"), "animated WebP default frame rate");
        Equal("libwebp_anim", ArgAfter(webpPlan.Arguments, "-c:v"), "animated WebP encoder");
        Equal("30", ArgAfter(webpPlan.Arguments, "-q:v"), "animated WebP quality at max compression");
        Equal("0", ArgAfter(webpPlan.Arguments, "-loop"), "animated WebP loops forever");
        Equal("webp", ArgAfter(webpPlan.Arguments, "-f"), "animated WebP muxer");
        Check(webpPlan.Arguments.Contains("-an"), "animated WebP drops audio");
        Check(VideoConverter.EstimateSize(webpOptions, probe) is null, "animated WebP has no size estimate");
        Check(VideoConverter.DescribeCompression(webpOptions).Contains("WebP quality", StringComparison.Ordinal), "WebP compression hint");

        // Audio-only source cannot become an animated image.
        var audioOnly = probe with { HasVideo = false, VideoCodec = "", VideoStreamIndex = null, VideoWidth = null, VideoHeight = null };
        var audioRejected = false;
        try
        {
            VideoConverter.CreatePlan(gifOptions, audioOnly, source, outDir);
        }
        catch (ConversionException)
        {
            audioRejected = true;
        }

        Check(audioRejected, "GIF rejects an audio-only source");

        // GIF clip plan: capped full frame, palette stage after the scale filter.
        var clipDir = Path.Combine(planDir.Path, "clips");
        var clipSource = Path.Combine(planDir.Path, "clip.mp4");
        File.WriteAllText(clipSource, "x");
        var gifClipOptions = new ClipExportOptions(gifOptions, 1, 3, original, 1920, 1080);
        var gifClip = VideoConverter.CreateClipPlan(gifClipOptions, probe, clipSource, clipDir, 1);
        Equal(Path.Combine(clipDir, "clip_CLIP1_EXP.gif"), gifClip.OutputPath, "GIF clip export name");
        Check(gifClip.IsClip && !gifClip.ReplaceOutput && !gifClip.VideoCopied && !gifClip.HasAudio, "GIF clip flags");
        var gifClipVf = ArgAfter(gifClip.Arguments, "-vf") ?? "";
        Check(gifClipVf.Contains("scale=854:480", StringComparison.Ordinal), "GIF clip scales the full frame to the 480p cap: " + gifClipVf);
        Check(gifClipVf.Contains("fps=15", StringComparison.Ordinal) && gifClipVf.Contains("palettegen", StringComparison.Ordinal), "GIF clip adds fps and palette stage: " + gifClipVf);
        Equal("gif", ArgAfter(gifClip.Arguments, "-c:v"), "GIF clip encoder");
        Equal("gif", ArgAfter(gifClip.Arguments, "-f"), "GIF clip muxer");
        Check(gifClip.Arguments.Contains("-an") && ArgAfter(gifClip.Arguments, "-c:a") is null, "GIF clip has no audio");
        Check(ArgAfter(gifClip.Arguments, "-map") == "0:0", "GIF clip maps only video");
        Check(ArgAfter(gifClip.Arguments, "-avoid_negative_ts") is null, "GIF clip has no timestamp copy flag");
        Check(VideoConverter.EstimateClipSize(gifClipOptions, probe) is null, "GIF clip has no size estimate");
        Equal(VideoConverter.AnimationNotice, VideoConverter.ClipNotice(gifOptions, original, probe), "GIF clip plan notice");
        var gifClipText = VideoConverter.DescribeClipPlan(gifClip);
        Check(gifClipText.Contains("GIF re-encoded", StringComparison.Ordinal) && gifClipText.Contains("no sound", StringComparison.Ordinal), "GIF clip plan text: " + gifClipText);

        // GIF clip with blur fill uses filter_complex; the palette stage is appended after its [outv].
        var blur = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlurFill, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        var gifBlur = VideoConverter.CreateClipPlan(new ClipExportOptions(gifOptions with { MaxHeight = null }, 1, 3, blur, 1920, 1080), probe, clipSource, clipDir, 2);
        var blurGraph = ArgAfter(gifBlur.Arguments, "-filter_complex") ?? "";
        Check(blurGraph.Contains("[basev];[basev]fps=15,split[s0][s1]", StringComparison.Ordinal), "GIF blur graph adds fps and palette after the canvas graph: " + blurGraph);
        Check(blurGraph.EndsWith("[outv]", StringComparison.Ordinal), "GIF blur graph still ends in [outv]");
        Check(ArgAfter(gifBlur.Arguments, "-map") == "[outv]", "GIF blur maps [outv]");
        Check(ArgAfter(gifBlur.Arguments, "-vf") is null && ArgAfter(gifBlur.Arguments, "-c:v") == "gif", "GIF blur uses graph output and the gif encoder");

        // Animated WebP clip plan.
        var webpClip = VideoConverter.CreateClipPlan(new ClipExportOptions(webpOptions, 1, 3, original, 1920, 1080), probe, clipSource, clipDir, 1);
        Equal(Path.Combine(clipDir, "clip_CLIP1_EXP.webp"), webpClip.OutputPath, "animated WebP clip export name");
        Equal("fps=15", ArgAfter(webpClip.Arguments, "-vf"), "animated WebP clip frame rate");
        Equal("libwebp_anim", ArgAfter(webpClip.Arguments, "-c:v"), "animated WebP clip encoder");
        Equal("webp", ArgAfter(webpClip.Arguments, "-f"), "animated WebP clip muxer");
        Check(webpClip.Arguments.Contains("-an") && !webpClip.HasAudio, "animated WebP clip has no audio");
        Check(VideoConverter.DescribeClipPlan(webpClip).Contains("animated WebP re-encoded", StringComparison.Ordinal), "animated WebP clip plan text");

        // Replace original: the plan writes a hidden temp file in the source folder, then swaps it in.
        var mp4Options = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var replaceSource = Path.Combine(planDir.Path, "replace-me.mp4");
        File.WriteAllText(replaceSource, "original");
        var replacePlan = VideoConverter.CreateClipPlan(new ClipExportOptions(mp4Options, 1, 3, original, 1920, 1080), probe, replaceSource, outDir, 1, replaceOriginal: true);
        Check(replacePlan.ReplaceOutput, "replace plan is flagged");
        Equal(Path.GetFullPath(replaceSource), replacePlan.OutputPath, "replace plan targets the source path");
        Equal(Path.GetFullPath(replaceSource), replacePlan.ReplaceTargetPath, "replace target is the source");
        Check(!string.Equals(replacePlan.TempOutputPath, replacePlan.OutputPath, StringComparison.OrdinalIgnoreCase), "replace temp is a separate file");
        Equal(Path.GetDirectoryName(Path.GetFullPath(replaceSource)), Path.GetDirectoryName(replacePlan.TempOutputPath), "replace temp is in the source folder");
        Check(Path.GetFileName(replacePlan.TempOutputPath).EndsWith(".part", StringComparison.OrdinalIgnoreCase), "replace temp ends in .part");
        Equal(replacePlan.TempOutputPath, replacePlan.Arguments[^1], "ffmpeg writes the replace temp");
        Equal(1, replacePlan.Arguments.Count(arg => string.Equals(arg, replacePlan.OutputPath, StringComparison.OrdinalIgnoreCase)), "the source path is used only as the ffmpeg input");

        var copyPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(mp4Options, 1, 3, original, 1920, 1080), probe, replaceSource, outDir, 1);
        Check(!copyPlan.ReplaceOutput && copyPlan.ReplaceTargetPath is null, "a normal clip export does not replace");
        Check(!string.Equals(copyPlan.OutputPath, Path.GetFullPath(replaceSource), StringComparison.OrdinalIgnoreCase), "a normal clip export writes a new file");

        var webmOptions = new ExportOptions(ConversionContainer.WebM, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var mismatchRejected = false;
        try
        {
            VideoConverter.CreateClipPlan(new ClipExportOptions(webmOptions, 1, 3, original, 1920, 1080), probe, replaceSource, outDir, 1, replaceOriginal: true);
        }
        catch (ConversionException)
        {
            mismatchRejected = true;
        }

        Check(mismatchRejected, "replace with a different container is rejected");

        var webmSource = Path.Combine(planDir.Path, "replace-me.webm");
        File.WriteAllText(webmSource, "original");
        var webmReplace = VideoConverter.CreateClipPlan(new ClipExportOptions(webmOptions, 1, 3, original, 1920, 1080), probe, webmSource, outDir, 1, replaceOriginal: true);
        Check(webmReplace.ReplaceOutput && webmReplace.OutputPath == Path.GetFullPath(webmSource), "WebM replace works for a WebM source");

        var blocker = Path.Combine(planDir.Path, ".replace-me.mp4.spektor-replace.part");
        File.WriteAllText(blocker, "x");
        var secondReplace = VideoConverter.CreateClipPlan(new ClipExportOptions(mp4Options, 1, 3, original, 1920, 1080), probe, replaceSource, outDir, 1, replaceOriginal: true);
        Check(secondReplace.TempOutputPath != replacePlan.TempOutputPath && !File.Exists(secondReplace.TempOutputPath), "replace temp avoids an existing file");

        return Task.CompletedTask;
    }

    private static async Task ConverterRealAnimationReplaceChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        var ffprobe = Environment.GetEnvironmentVariable("SPEKTOR_FFPROBE") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the E2E check");
        Check(File.Exists(ffprobe), "SPEKTOR_FFPROBE must point to ffprobe.exe for the E2E check");

        using var dir = new TempDir("anim-e2e");
        var source = Path.Combine(dir.Path, "sample.mp4");
        var generate = await RunProcessAsync(
            ffmpeg,
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=640x360:rate=25",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100",
                "-t", "3", "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k", source
            },
            CancellationToken.None).ConfigureAwait(false);
        Check(generate.ExitCode == 0 && File.Exists(source), "could not generate the animation source: " + generate.StdErr);

        var probe = await VideoConverter.ProbeAsync(ffprobe, source, CancellationToken.None).ConfigureAwait(false);
        Check(probe.HasVideo && probe.HasAudio, "animation source probe");
        var width = probe.VideoWidth ?? 640;
        var height = probe.VideoHeight ?? 360;
        var original = CropSettings.Default(width, height);
        var outDir = Path.Combine(dir.Path, "out");

        // 1. GIF clip export: 1.5 s, capped at 360p, no audio.
        var gifOptions = new ExportOptions(ConversionContainer.Gif, VideoCodecChoice.Auto, AudioCodecChoice.Auto, 360, 30);
        var gifPlan = VideoConverter.CreateClipPlan(new ClipExportOptions(gifOptions, 0.5, 2.0, original, width, height), probe, source, outDir, 1);
        await VideoConverter.RunAsync(gifPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(gifPlan.OutputPath) && new FileInfo(gifPlan.OutputPath).Length > 0 && !File.Exists(gifPlan.TempOutputPath), "GIF clip output exists without a .part file");
        var gifProbe = await VideoConverter.ProbeAsync(ffprobe, gifPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("gif", VideoConverter.NormalizeCodec(gifProbe.VideoCodec), "GIF clip codec");
        Check(!gifProbe.HasAudio, "GIF clip has no audio stream");
        Check(gifProbe.VideoHeight is > 0 and <= 360, "GIF clip is capped at 360p: " + gifProbe.VideoHeight);
        Check(gifProbe.DurationSeconds is > 1.0 and < 2.6, "GIF clip duration: " + gifProbe.DurationSeconds);

        // 2. Animated WebP full export: capped at 360p, no audio.
        var webpOptions = new ExportOptions(ConversionContainer.AnimatedWebP, VideoCodecChoice.Auto, AudioCodecChoice.Auto, 360, 50);
        var webpPlan = VideoConverter.CreatePlan(webpOptions, probe, source, outDir);
        await VideoConverter.RunAsync(webpPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(webpPlan.OutputPath) && new FileInfo(webpPlan.OutputPath).Length > 0 && !File.Exists(webpPlan.TempOutputPath), "animated WebP output exists without a .part file");
        var webpProbe = await VideoConverter.ProbeAsync(ffprobe, webpPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Check(webpProbe.HasVideo && !webpProbe.HasAudio, "animated WebP is video only");
        Check(webpProbe.VideoHeight is > 0 and <= 360, "animated WebP is capped at 360p: " + webpProbe.VideoHeight);

        // 3. Replace original: the clip swaps over the source file in its own folder.
        var target = Path.Combine(dir.Path, "replace-target.mp4");
        File.Copy(source, target);
        var before = new FileInfo(target).Length;
        var replaceOptions = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, 480, 50);
        var replacePlan = VideoConverter.CreateClipPlan(new ClipExportOptions(replaceOptions, 0.5, 2.0, original, width, height), probe, target, outDir, 1, replaceOriginal: true);
        Check(replacePlan.ReplaceOutput && replacePlan.OutputPath == Path.GetFullPath(target), "replace plan targets the source file");
        await VideoConverter.RunAsync(replacePlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(target) && !File.Exists(replacePlan.TempOutputPath), "replace leaves the source path and no temp file");
        Check(new FileInfo(target).Length != before && new FileInfo(target).Length > 0, "replace changes the file content");
        var replacedProbe = await VideoConverter.ProbeAsync(ffprobe, target, CancellationToken.None).ConfigureAwait(false);
        Check(replacedProbe.HasVideo && replacedProbe.HasAudio, "replaced file is a valid video");
        Check(replacedProbe.DurationSeconds is > 1.0 and < 2.6, "replaced file has the clipped duration: " + replacedProbe.DurationSeconds);
        Check(replacedProbe.VideoHeight is > 0 and <= 480, "replaced file is capped at 480p: " + replacedProbe.VideoHeight);
        Check(!Directory.EnumerateFiles(dir.Path, "*.part").Any(), "no .part files remain in the source folder");
    }

    private static async Task Update13AutoNextChecks()
    {
        using var dir = new TempDir("auto-next");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");

        // Off (the default): the end of an item holds the last frame with Replay and never switches.
        var offSettings = QuietSettings();
        offSettings.AutoNext = false;
        var engine = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engine, offSettings))
        {
            var ended = new List<PlaybackEndedEventArgs>();
            session.PlaybackEnded += (_, e) => ended.Add(e);
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine.RaiseFileLoaded();
            await Task.Delay(40);
            engine.RaiseProperty("duration", "100");
            var loads = engine.LoadedPrimaries.Count;
            engine.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(0, session.QueueIndex, "AutoNext off keeps the current row");
            Equal(loads, engine.LoadedPrimaries.Count, "AutoNext off does not load the next item");
            Check(session.IsEnded && session.IsReplayAvailable, "AutoNext off holds the last frame with Replay");
            Check(ended.Count == 1 && !ended[0].IsError && ended[0].IsReplayAvailable, "AutoNext off raises one replayable end event");
        }

        // Off also holds when Repeat All or Shuffle is on: Auto next is the master switch for switching items.
        var engineAll = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engineAll, offSettings))
        {
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineAll.RaiseFileLoaded();
            await Task.Delay(40);
            engineAll.RaiseProperty("duration", "100");
            session.ApplyQueueMode(RepeatMode.All, false);
            var loadsAll = engineAll.LoadedPrimaries.Count;
            engineAll.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(0, session.QueueIndex, "AutoNext off stays on the row with Repeat All");
            Equal(loadsAll, engineAll.LoadedPrimaries.Count, "AutoNext off loads nothing with Repeat All");
            Check(session.IsEnded, "AutoNext off holds at the end with Repeat All");
        }

        // On: the next item starts when the current item ends.
        var onSettings = QuietSettings();
        onSettings.AutoNext = true;
        var engineOn = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engineOn, onSettings))
        {
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineOn.RaiseFileLoaded();
            await Task.Delay(40);
            engineOn.RaiseProperty("duration", "100");
            engineOn.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(1, session.QueueIndex, "AutoNext on switches to the next row");
            Equal(b, engineOn.LoadedPrimaries.Last(), "AutoNext on loads the next item");
        }
    }
}
