using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static int _failures;
    private static int _passed;

    [STAThread]
    private static async Task<int> Main()
    {
        var checks = new List<(string Name, Func<Task> Run)>
        {
            ("MediaIntake: files, folders, natural sort, errors", MediaIntakeChecks),
            ("ImageFiles: extensions, queue split, image folders, natural order", ImageFilesChecks),
            ("ImageZoomMath: fit, minimum zoom, zoom around the pointer", ImageZoomChecks),
            ("SVG: path data, viewBox, transforms, styles, gradients, clip paths, text, render, details", SvgChecks),
            ("BinaryLocator: explicit, bin and PATH paths", BinaryLocatorChecks),
            ("PlaybackSession: local queue, state, commands", SessionQueueAndCommandsChecks),
            ("PlaybackSession: queue advance, stop, errors, reset", SessionErrorsAndResetChecks),
            ("PlaybackSession: audio-only surface state", SessionAudioOnlyChecks),
            ("PlaybackSession: subtitle auto-pick, off, speech guard", SessionSubtitleChecks),
            ("PlaybackSession: invalid input and failed load", SessionFailureChecks),
            ("PlaybackSession: buffer range, frame step, local scale, replay, library queue", SessionLocalPlaybackChecks),
            ("PlaybackSession: direct link replay, removed row replay, pipe fallback reset", SessionReplayAnyMediaChecks),
            ("PlaybackSession: link load watchdog stops a stuck link", SessionLinkTimeoutChecks),
            ("PlaybackSession: skip to end, timeline seek after the end", SessionEndSeekChecks),
            ("EditorTimeline: edge auto-scroll helpers", TimelineEdgeScrollChecks),
            ("VideoConverter: plan, copy rules, naming, args", ConverterPlanChecks),
            ("VideoConverter: progress parser", ConverterProgressChecks),
            ("ShellIntegration: Explorer verbs in memory store", ShellIntegrationChecks),
            ("LocalFileTrash: stage, undo, discard, restore rename, stale purge", LocalFileTrashChecks),
            ("SingleInstance: wire format and names", SingleInstanceChecks),
            ("AppUpdater: version tags, release list, changelog text, apply script, pending notes", AppUpdaterChecks),
            ("Pure services: settings, editor math/document, cues, audio, m3u, titles, presets, preview", PureServicesChecks),
            ("Editor extensions: new clip window, empty layers, clipboard, pixel text, audio effects, accent, project cache", EditorExtensionChecks),
            ("Playback: editor hold, loops, chapters, resume, per-title, repeat/shuffle, audio filters, screenshots", PlaybackExtraChecks),
            ("Converter: clip plans, estimates, plan text, presets", ConverterClipChecks),
            ("Converter: layered clip plans (video PIP, audio mix, text)", ConverterLayerClipChecks),
            ("Frame rate: badge, session, per-title prefs, export and clip plans, metadata and image edit helpers", FrameRateNewFeatureChecks),
            ("Update 1.3: theme presets, light mode, export folders, GIF/WebP plans, replace original plans", Update13ThemeAndPlanChecks),
            ("Update 1.3: auto next toggle holds the end by default", Update13AutoNextChecks)
        };

        if (string.Equals(Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG_E2E"), "1", StringComparison.Ordinal))
        {
            checks.Add(("VideoConverter: real ffmpeg E2E", ConverterRealFfmpegChecks));
            checks.Add(("VideoConverter: real ffmpeg clip E2E", ConverterRealClipFfmpegChecks));
            checks.Add(("VideoConverter: real ffmpeg layered clip E2E", ConverterRealLayerClipFfmpegChecks));
            checks.Add(("VideoConverter: real ffmpeg frame rate E2E", ConverterRealFrameRateChecks));
            checks.Add(("VideoConverter: real ffmpeg GIF, animated WebP and replace-original E2E", ConverterRealAnimationReplaceChecks));
            checks.Add(("Playback: real mpv keep-open seek to end, seek back", RealMpvSeekToEndChecks));
            checks.Add(("FramePreview: real ffmpeg hover frame extraction", RealFramePreviewChecks));
        }

        foreach (var (name, run) in checks)
        {
            try
            {
                await run().ConfigureAwait(false);
                _passed++;
                Console.WriteLine("PASS  " + name);
            }
            catch (Exception ex)
            {
                _failures++;
                Console.WriteLine("FAIL  " + name);
                Console.WriteLine("      " + ex.Message.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\n      ", StringComparison.Ordinal));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failures} failed.");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
        }
    }

    // =====================================================================
    // MediaIntake
    // =====================================================================

    private static Task MediaIntakeChecks()
    {
        using var dir = new TempDir("intake");
        File.WriteAllText(Path.Combine(dir.Path, "ep10.mp4"), "x");
        File.WriteAllText(Path.Combine(dir.Path, "ep2.MKV"), "x");
        File.WriteAllText(Path.Combine(dir.Path, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(dir.Path, "odd.custom"), "x");
        Directory.CreateDirectory(Path.Combine(dir.Path, "nested"));
        File.WriteAllText(Path.Combine(dir.Path, "nested", "inside.mp4"), "x");

        var folder = MediaIntake.Resolve(new[] { dir.Path });
        Check(folder.IsValid, "folder should resolve");
        Equal(2, folder.Queue.Count, "folder media count (known media extensions only)");
        Equal("ep2.MKV", Path.GetFileName(folder.Queue[0].Location), "natural sort first");
        Equal("ep10.mp4", Path.GetFileName(folder.Queue[1].Location), "natural sort second");
        Check(folder.Queue.All(item => item.Location != Path.Combine(dir.Path, "odd.custom") && item.Location != Path.Combine(dir.Path, "notes.txt")), "folder expansion skips unknown extensions");
        Check(folder.Queue.All(item => item.IsLocal), "folder entries are local");

        var direct = MediaIntake.Resolve(new[] { Path.Combine(dir.Path, "odd.custom"), Path.Combine(dir.Path, "ep10.mp4") });
        Check(direct.IsValid, "direct files with any extension should resolve");
        Equal(2, direct.Queue.Count, "direct file count");
        Equal("odd", direct.Queue[0].Title, "title uses file name without extension");

        var fileUri = MediaIntake.Resolve(new[] { new Uri(Path.Combine(dir.Path, "ep2.MKV")).AbsoluteUri });
        Check(fileUri.IsValid && fileUri.Queue.Count == 1, "file:// URI should resolve");

        var mixed = MediaIntake.Resolve(new[] { Path.Combine(dir.Path, "ep2.MKV"), "https://www.youtube.com/watch?v=abc123" });
        Check(!mixed.IsValid && mixed.Error is not null, "mixed local and remote inputs must be rejected");

        var missing = MediaIntake.Resolve(new[] { Path.Combine(dir.Path, "missing.mp4") });
        Check(!missing.IsValid, "missing local path must fail");
        Check(missing.Error?.Contains("does not exist", StringComparison.OrdinalIgnoreCase) == true, "missing path message");

        var emptyFolder = Path.Combine(dir.Path, "nested", "empty");
        Directory.CreateDirectory(emptyFolder);
        var empty = MediaIntake.Resolve(new[] { emptyFolder });
        Check(!empty.IsValid && empty.Error?.Contains("no media files", StringComparison.OrdinalIgnoreCase) == true, "empty folder message");

        var remote = MediaIntake.Resolve(new[] { "https://www.youtube.com/watch?v=abc123" });
        Check(remote.IsValid && remote.Remote is not null && remote.Queue.Count == 0, "single link becomes a remote input");

        var noInput = MediaIntake.Resolve(Array.Empty<string>());
        Check(!noInput.IsValid && noInput.Error == "Enter or paste a link first.", "empty input must fail");

        return Task.CompletedTask;
    }

    private static Task ImageFilesChecks()
    {
        using var dir = new TempDir("images");

        Check(ImageFiles.IsSupportedImage(Path.Combine(dir.Path, "photo.PNG")), "PNG is an image");
        Check(ImageFiles.IsSupportedImage("C:/pics/holiday.jpeg"), "JPEG is an image");
        Check(ImageFiles.IsSupportedImage("C:/pics/scan.webp"), "WebP is routed to the image viewer");
        Check(ImageFiles.IsSupportedImage("C:/pics/anim.gif") && ImageFiles.IsSupportedImage("C:/pics/icon.ico"), "GIF and ICO are images");
        Check(ImageFiles.IsSupportedImage("C:/pics/logo.svg") && ImageFiles.IsSupportedImage("C:/pics/LOGO.SVG"), "SVG is an image");
        Check(!ImageFiles.IsSupportedImage("C:/videos/movie.mp4"), "MP4 is not an image");
        Check(!ImageFiles.IsSupportedImage("C:/pics/notes.txt"), "text is not an image");
        Check(!ImageFiles.IsSupportedImage(null) && !ImageFiles.IsSupportedImage(""), "empty path is not an image");

        var photo = Path.Combine(dir.Path, "photo.png");
        File.WriteAllText(photo, "png");
        var movie = Path.Combine(dir.Path, "movie.mp4");
        File.WriteAllText(movie, "mp4");
        var text = Path.Combine(dir.Path, "notes.txt");
        File.WriteAllText(text, "txt");

        var gallery = Path.Combine(dir.Path, "gallery");
        Directory.CreateDirectory(gallery);
        File.WriteAllText(Path.Combine(gallery, "img10.png"), "x");
        File.WriteAllText(Path.Combine(gallery, "img2.JPG"), "x");
        File.WriteAllText(Path.Combine(gallery, "readme.txt"), "x");

        var mixedFolder = Path.Combine(dir.Path, "mixed");
        Directory.CreateDirectory(mixedFolder);
        File.WriteAllText(Path.Combine(mixedFolder, "pic.png"), "x");
        File.WriteAllText(Path.Combine(mixedFolder, "clip.mp4"), "x");

        var mediaFolder = Path.Combine(dir.Path, "media");
        Directory.CreateDirectory(mediaFolder);
        File.WriteAllText(Path.Combine(mediaFolder, "clip.mp4"), "x");

        var emptyFolder = Path.Combine(dir.Path, "empty");
        Directory.CreateDirectory(emptyFolder);

        var single = ImageFiles.SplitInputs(new[] { photo });
        Check(single.ImageFiles.Count == 1 && single.OtherInputs.Count == 0, "a single image file goes to the image viewer");
        Equal(Path.GetFullPath(photo), single.ImageFiles[0], "image path is made absolute");

        var quoted = ImageFiles.SplitInputs(new[] { "\"" + photo + "\"" });
        Check(quoted.ImageFiles.Count == 1 && quoted.OtherInputs.Count == 0, "a quoted image path is accepted");

        var duplicate = ImageFiles.SplitInputs(new[] { photo, photo.ToUpperInvariant() });
        Equal(1, duplicate.ImageFiles.Count, "the same image path is only queued once");

        var folder = ImageFiles.SplitInputs(new[] { gallery });
        Equal(2, folder.ImageFiles.Count, "an image-only folder expands to its images");
        Equal("img2.JPG", Path.GetFileName(folder.ImageFiles[0]), "folder images use natural order (first)");
        Equal("img10.png", Path.GetFileName(folder.ImageFiles[1]), "folder images use natural order (second)");
        Equal(0, folder.OtherInputs.Count, "an image-only folder leaves nothing for the player");

        var split = ImageFiles.SplitInputs(new[]
        {
            photo, movie, text, gallery, mixedFolder, mediaFolder, emptyFolder,
            "https://example.com/wallpaper.png", Path.Combine(dir.Path, "missing.png")
        });
        Equal(3, split.ImageFiles.Count, "only direct image files and image-only folders go to the viewer");
        Check(split.ImageFiles.Contains(Path.GetFullPath(photo)), "direct image is kept");
        Check(split.ImageFiles.Contains(Path.Combine(gallery, "img2.JPG")) && split.ImageFiles.Contains(Path.Combine(gallery, "img10.png")), "gallery images are kept");
        Equal(7, split.OtherInputs.Count, "video, text, mixed folder, media folder, empty folder, link and missing path stay with the player");
        Check(split.OtherInputs.Contains(movie) && split.OtherInputs.Contains(mixedFolder) && split.OtherInputs.Contains(mediaFolder), "other inputs keep their original form");
        Check(split.OtherInputs.Contains("https://example.com/wallpaper.png"), "image links are not opened by the file-only image viewer");

        var videosOnly = ImageFiles.SplitInputs(new[] { movie, mediaFolder });
        Check(videosOnly.ImageFiles.Count == 0 && videosOnly.OtherInputs.Count == 2, "video-only inputs never reach the image viewer");

        return Task.CompletedTask;
    }

    private static Task ImageZoomChecks()
    {
        var fit = ImageZoomMath.FitZoom(1178, 686, 1600, 900, 24);
        Check(Math.Abs(fit - 1154.0 / 1600.0) < 0.0005, "fit zooms a large image to the viewport with a margin: " + fit);
        Equal(1.0, ImageZoomMath.FitZoom(1178, 686, 400, 300, 24), "fit does not upscale a small raster image");
        Equal(26.0, ImageZoomMath.FitZoom(1024, 648, 24, 24, 24, allowUpscale: true), "vector fit upscales a small SVG to the window height");
        Equal(1.0, ImageZoomMath.FitZoom(0, 0, 1600, 900, 24), "fit falls back to 100% before layout");
        Check(Math.Abs(ImageZoomMath.FitZoom(686, 1178, 1200, 1600, 24) - 662.0 / 1200.0) < 0.0001, "fit uses the tighter axis for portrait images");
        Equal(0.25, ImageZoomMath.MinZoom(1.0), "min zoom is a quarter of a 100% fit");
        Check(Math.Abs(ImageZoomMath.MinZoom(0.5) - 0.125) < 1e-9, "min zoom follows a small fit zoom");

        // Anchored zoom: the image pixel under the pointer must stay at the same viewport point.
        var result = ImageZoomMath.ZoomAround(1000, 800, 1600, 1200, 0.5, 0, 0, 400, 300, 1.15, 0.1, 16);
        Check(Math.Abs(result.Zoom - 0.575) < 1e-9, "zoom around multiplies the zoom by the factor");
        Check(Math.Abs(result.PanX - 15.0) < 1e-9 && Math.Abs(result.PanY - 15.0) < 1e-9, "zoom around adjusts the pan to keep the point under the pointer");
        var translateX = (1000 - 1600 * result.Zoom) / 2 + result.PanX;
        var translateY = (800 - 1200 * result.Zoom) / 2 + result.PanY;
        Check(Math.Abs(600 * result.Zoom + translateX - 400) < 1e-9 && Math.Abs(400 * result.Zoom + translateY - 300) < 1e-9, "anchored image point maps back to the pointer");
        Equal((16.0, 0.0, 0.0), ImageZoomMath.ZoomAround(1000, 800, 1600, 1200, 16, 0, 0, 400, 300, 1.15, 0.1, 16), "zoom around stops at the maximum zoom");
        Equal((0.5, 10.0, 20.0), ImageZoomMath.ZoomAround(0, 0, 1600, 1200, 0.5, 10, 20, 400, 300, 1.15, 0.1, 16), "zoom around does nothing without a viewport");

        // Scrollbar mapping: value 0 is the top/left edge of the image, 2 * maxPan is the bottom/right edge.
        Equal(0.0, ImageZoomMath.ScrollFromPan(50, 50), "scroll from pan at the start edge");
        Equal(50.0, ImageZoomMath.ScrollFromPan(50, 0), "scroll from pan at the center");
        Equal(100.0, ImageZoomMath.ScrollFromPan(50, -50), "scroll from pan at the end edge");
        Equal(0.0, ImageZoomMath.ScrollFromPan(0, 0), "no scroll range when the image fits");
        Equal(50.0, ImageZoomMath.PanFromScroll(50, 0), "pan from scroll at the start edge");
        Equal(-50.0, ImageZoomMath.PanFromScroll(50, 100), "pan from scroll at the end edge");
        Equal(-17.5, ImageZoomMath.PanFromScroll(50, ImageZoomMath.ScrollFromPan(50, -17.5)), "scroll and pan round trip");
        Equal(0.0, ImageZoomMath.PanFromScroll(0, 99), "out-of-range scroll is clamped when the image fits");
        return Task.CompletedTask;
    }

    private static Task BinaryLocatorChecks()
    {
        using var dir = new TempDir("binaries");
        var ffmpeg = Path.Combine(dir.Path, "ffmpeg.exe");
        var ffprobe = Path.Combine(dir.Path, "ffprobe.exe");
        File.WriteAllText(ffmpeg, "x");
        File.WriteAllText(ffprobe, "x");

        var settings = new AppSettings { FfmpegPath = "  " + ffmpeg + "  ", FfprobePath = " " + ffprobe + " " };
        settings.Normalize();
        Equal(ffmpeg, settings.FfmpegPath, "FfmpegPath trim");
        Equal(ffprobe, settings.FfprobePath, "FfprobePath trim");

        var resolved = BinaryLocator.Resolve(settings);
        Check(resolved.HasFfmpeg && resolved.HasFfprobe && resolved.ConverterReady, "converter binaries resolve from settings");
        Equal(ffmpeg, resolved.FfmpegPath, "ffmpeg resolution");
        Equal(ffprobe, resolved.FfprobePath, "ffprobe resolution");

        var missing = BinaryLocator.ResolveOne(Path.Combine(dir.Path, "missing-ffmpeg.exe"), "spektor-missing-tool.exe", searchPath: true);
        Check(missing is null, "missing explicit tool is not reported as present");

        var pathDir = Path.Combine(dir.Path, "pathbin");
        Directory.CreateDirectory(pathDir);
        var pathToolName = "spektor-path-tool-test.exe";
        var pathTool = Path.Combine(pathDir, pathToolName);
        File.WriteAllText(pathTool, "x");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", pathDir + Path.PathSeparator + (originalPath ?? ""));
            var fromPath = BinaryLocator.ResolveOne(null, pathToolName, searchPath: true);
            Check(fromPath is not null && string.Equals(Path.GetFullPath(fromPath), Path.GetFullPath(pathTool), StringComparison.OrdinalIgnoreCase), "tool lookup falls back to PATH when enabled");
            var binOnly = BinaryLocator.ResolveOne(null, pathToolName);
            Check(binOnly is null, "bin-only tool lookup ignores PATH");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }

        var layout = new AppSettings { LibraryView = "list", QueueSidebarSide = "left", QueueSidebarWidth = 9999 };
        layout.Normalize();
        Check(layout.LibraryView == "List" && layout.QueueSidebarSide == "Left", "Library view and sidebar side normalize");
        Equal(640d, layout.QueueSidebarWidth, "queue sidebar width clamps to the maximum");
        var badLayout = new AppSettings { LibraryView = "tiles", QueueSidebarSide = "top", QueueSidebarWidth = double.NaN };
        badLayout.Normalize();
        Check(badLayout.LibraryView == "Grid" && badLayout.QueueSidebarSide == "Right", "bad layout values fall back to defaults");
        Equal(316d, badLayout.QueueSidebarWidth, "NaN queue sidebar width falls back to the default");

        return Task.CompletedTask;
    }

    // =====================================================================
    // PlaybackSession with fake engine
    // =====================================================================

    private static async Task<PlaybackSession> NewSessionAsync(FakePlaybackEngine engine, AppSettings settings)
    {
        var settingsService = new SettingsService();
        var session = new PlaybackSession(
            engine,
            settingsService,
            new YtDlpService(),
            new BuiltInSubtitleService(),
            new OpenSubtitlesService(settingsService),
            new LocalSpeechService());
        await session.ApplySettingsAsync(settings, new BinaryResolution(null, null, Path.Combine(Path.GetTempPath(), "spektor-checks-bin")));
        return session;
    }

    private static AppSettings QuietSettings() => new()
    {
        AutoLoadBuiltInSubtitles = false,
        SpeechFallbackEnabled = false,
        PreferredMaxResolution = "Best",
        // Existing queue checks assume automatic advance; the shipped default is off.
        AutoNext = true
    };

    private static async Task SessionQueueAndCommandsChecks()
    {
        using var dir = new TempDir("session-queue");
        var first = Path.Combine(dir.Path, "ep2.mkv");
        var second = Path.Combine(dir.Path, "ep10.mkv");
        File.WriteAllText(first, "x");
        File.WriteAllText(second, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());

        var loadingEvents = 0;
        var stateEvents = 0;
        session.LoadingStarted += (_, _) => loadingEvents++;
        session.StateChanged += (_, _) => stateEvents++;

        await session.LoadAsync(new[] { first, second }, PlaybackHeaders.Empty, playlistWanted: false, VideoQuality.Best);
        Equal(0, session.QueueIndex, "queue starts at first item");
        Equal(2, session.QueueCount, "queue count");
        Check(session.HasQueue, "queue flag");
        Check(session.IsLoadingMedia, "loading flag while engine loads");
        Equal(first, engine.LoadedPrimaries.Last(), "first file loaded");
        Equal(1, loadingEvents, "loading event raised once");
        Check(stateEvents > 0, "state events raised");
        Equal("ep2", session.CurrentTitle, "first title");

        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Check(session.HasMedia, "media is active after file-loaded");
        Check(!session.IsLoadingMedia, "loading flag clears on file-loaded");
        Equal(first, session.LastAttemptInput, "last attempt input is set");

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"codec\":\"h264\",\"selected\":true},{\"id\":2,\"type\":\"audio\",\"codec\":\"aac\",\"lang\":\"eng\",\"selected\":true},{\"id\":3,\"type\":\"sub\",\"lang\":\"eng\",\"selected\":false}]");
        Check(session.HasVideo && !session.IsAudioOnly, "video track makes it a video");
        Equal(1, session.AudioTracks.Count, "audio track count");
        Equal(1, session.SubtitleTracks.Count, "subtitle track count");
        Equal(2, session.SelectedAid, "selected audio id");
        Check(session.SelectedSid is null, "no selected subtitle yet");

        engine.RaiseProperty("duration", "120.5");
        engine.RaiseProperty("time-pos", "12.5");
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":1048576,\"cache-end\":30.0}");
        engine.RaiseProperty("pause", "true");
        engine.RaiseProperty("volume", "80");
        engine.RaiseProperty("mute", "true");
        engine.RaiseProperty("speed", "1.5");
        engine.RaiseProperty("hwdec-current", "\"d3d11va\"");
        engine.RaiseProperty("sub-delay", "0.5");
        engine.RaiseProperty("audio-delay", "-0.05");
        engine.RaiseProperty("sid", "3");
        engine.RaiseProperty("aid", "2");

        Equal(120.5, session.Duration, "duration");
        Equal(12.5, session.Position, "position");
        Equal(1048576d, session.FwBytes, "forward bytes");
        Equal(30d, session.BufferEnd, "buffer end");
        Check(session.IsPaused, "paused");
        Equal(80d, session.Volume, "volume");
        Check(session.IsMuted, "muted");
        Equal(1.5, session.Speed, "speed");
        Equal("d3d11va", session.HwdecCurrent, "hwdec");
        Equal(0.5, session.SubDelay, "sub delay");
        Equal(-0.05, session.AudioDelay, "audio delay");
        Equal(3, session.SelectedSid, "selected subtitle from sid");
        Equal(2, session.SelectedAid, "selected audio from aid");

        await session.SetVolumeAsync(120);
        Equal(120d, engine.LastVolume, "command volume");
        Equal(120d, session.Volume, "state volume");
        await session.ChangeVolumeAsync(-20);
        Equal(100d, session.Volume, "relative volume");
        await session.ToggleMuteAsync();
        Check(!session.IsMuted && engine.LastMute == false, "toggle mute");
        await session.SetSpeedAsync(2.0);
        Equal(2.0, session.Speed, "command speed");
        Equal(2.0, engine.LastSpeed, "engine speed");
        engine.RaiseProperty("container-fps", "29.97");
        Equal(29.97, session.SourceFrameRate, "source frame rate from container-fps");
        await session.SetFrameRateAsync(60);
        Equal(60, session.FrameRateOverride, "frame rate override");
        Equal(60, engine.LastFrameRate, "engine frame rate preview");
        await session.SetFrameRateAsync(null);
        Equal(null, session.FrameRateOverride, "frame rate override cleared");
        Equal(null, engine.LastFrameRate, "engine frame rate preview cleared");
        await session.SetEditorHoldAsync(true);
        Check(engine.LastPlaybackFilterSuspended == true, "editor hold suspends playback preview filters");
        await session.SetEditorHoldAsync(false);
        Check(engine.LastPlaybackFilterSuspended == false, "leaving editor hold resumes playback preview filters");
        await session.SeekAbsoluteAsync(45.0);
        Equal(45d, engine.LastSeekAbs, "absolute seek");
        Equal(45d, session.Position, "position after absolute seek");
        await session.SeekRelativeAsync(-10);
        Equal(-10d, engine.LastSeekRel, "relative seek");
        await session.ChangeSubDelayAsync(0.1);
        Check(Math.Abs(session.SubDelay - 0.6) < 0.0001 && engine.LastSubDelay is not null && Math.Abs(engine.LastSubDelay.Value - 0.6) < 0.0001, "sub delay change");
        await session.ChangeAudioDelayAsync(0.05);
        Check(Math.Abs(session.AudioDelay) < 0.0001, "audio delay change resets to zero");
        await session.SelectSubtitleTrackAsync(3);
        Equal(3, engine.SubtitleTrackCalls.Last(), "subtitle track command");
        await session.SelectAudioTrackAsync(2);
        Equal(2, engine.LastAudioTrack, "audio track command");
        await session.LoadSubtitleFileAsync(Path.Combine(dir.Path, "sub.srt"));
        Equal(1, engine.AddedSubs.Count, "subtitle file attached");
        await session.TurnSubtitlesOffAsync();
        Check(engine.SubtitleTrackCalls.Last() is null, "subtitles off command");
        Check(session.SelectedSid is null, "subtitle state cleared");
        await session.ToggleMuteAsync();
        Check(session.IsMuted && engine.LastMute == true, "mute toggles back");
    }

    private static async Task SessionErrorsAndResetChecks()
    {
        using var dir = new TempDir("session-reset");
        var first = Path.Combine(dir.Path, "one.mp4");
        var second = Path.Combine(dir.Path, "two.mp4");
        File.WriteAllText(first, "x");
        File.WriteAllText(second, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var ended = new List<PlaybackEndedEventArgs>();
        session.PlaybackEnded += (_, e) => ended.Add(e);

        await session.LoadAsync(new[] { first, second }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);

        engine.RaisePlaybackEnded();
        await Task.Delay(80);
        Equal(1, session.QueueIndex, "queue advances to second item");
        Equal(second, engine.LoadedPrimaries.Last(), "second item loaded");
        Check(session.HasQueue, "queue remains active while advancing");
        Check(session.IsLoadingMedia, "loading flag set while advancing");
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Equal("two", session.CurrentTitle, "second title");

        engine.RaiseProperty("time-pos", "1.5");
        engine.RaiseProperty("duration", "3");
        engine.RaisePlaybackEnded();
        await Task.Delay(80);
        // Last item ended: keep the media and queue, hold the last frame and offer replay.
        Check(session.HasMedia, "media stays active after the queue ends (last frame held)");
        Check(session.IsEnded, "ended flag set after queue ends");
        Check(session.IsReplayAvailable, "replay is available after queue ends");
        Check(session.IsPaused, "paused while holding the last frame");
        Equal(2, session.QueueCount, "queue kept after end for replay");
        Equal(3d, session.Position, "position holds at the end");
        Equal(3d, session.Duration, "duration kept after natural end");
        Check(!session.IsLoadingMedia, "loading cleared after end");
        Equal(1, ended.Count, "normal end event");
        Check(!ended[0].IsError && !ended[0].IsFatal && ended[0].IsReplayAvailable, "normal end is not an error and offers replay");

        // Replay seeks to zero and resumes in place without reloading.
        var loadsBeforeReplay = engine.LoadedPrimaries.Count;
        await session.ReplayAsync();
        await Task.Delay(40);
        Check(!session.IsEnded && !session.IsPaused, "replay clears ended and resumes playback");
        Equal(0d, engine.LastSeekAbs ?? -1, "replay seeks to zero");
        Equal(false, engine.LastPaused, "replay unpauses the engine");
        Equal(loadsBeforeReplay, engine.LoadedPrimaries.Count, "replay in place does not reload the item");

        // Error end: mapped error is exposed and state is cleared.
        await session.LoadAsync(new[] { first }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("time-pos", "4");
        engine.RaiseProperty("duration", "52");
        engine.RaisePlaybackEnded(mappedError: "This video is DRM-protected.");
        await Task.Delay(80);
        Equal(2, ended.Count, "error end event");
        Check(ended[1].IsError && ended[1].Title == "Could not play this stream", "error end title");
        Equal("This video is DRM-protected.", ended[1].Message, "mapped error message");
        Check(!session.HasMedia && session.QueueCount == 0, "error end clears media and queue");
        Equal(0d, session.Position, "position reset after error end");
        Equal(0d, session.Duration, "duration reset after error end");

        // Loading a new file while media is active stops the old session and resets old state.
        await session.LoadAsync(new[] { first }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "50");
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":2,\"type\":\"sub\",\"selected\":true}]");
        var stopsBeforeReplace = engine.StopCount;
        var secondLoadsBefore = engine.LoadedPrimaries.Count(u => u == second);
        await session.LoadAsync(new[] { second }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        Check(engine.StopCount > stopsBeforeReplace, "new load stops old playback");
        Equal(0d, session.Duration, "duration reset for new media");
        Equal(0, session.SubtitleTracks.Count, "tracks reset for new media");
        Check(!session.HasMedia && session.IsLoadingMedia, "new load clears old media and enters loading");
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Equal(secondLoadsBefore + 1, engine.LoadedPrimaries.Count(u => u == second), "new media loaded once");

        // Fatal session error.
        engine.RaiseProperty("time-pos", "9");
        engine.RaiseProperty("duration", "40");
        engine.RaiseFatal("mpv.exe exited unexpectedly.");
        await Task.Delay(80);
        Equal(3, ended.Count, "fatal end event");
        Check(ended[2].IsError && ended[2].IsFatal, "fatal end flags");
        Equal("The player stopped", ended[2].Title, "fatal title");
        Equal("mpv.exe exited unexpectedly.", ended[2].Message, "fatal message");
        Check(!session.HasMedia && session.SubtitleTracks.Count == 0, "fatal clears state");
        Equal(0d, session.Position, "fatal resets position");
        Equal(0d, session.Duration, "fatal resets duration");

        // Explicit stop resets everything.
        await session.LoadAsync(new[] { first }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        await session.StopAsync();
        Check(!session.HasMedia && !session.IsLoadingMedia && session.QueueCount == 0, "stop clears state");
        Equal(0d, session.Position, "stop clears position");
        Equal(0, session.AudioTracks.Count + session.SubtitleTracks.Count, "stop clears tracks");

        // An end-file error on a queue item makes Retry reload that item, not the first one.
        await session.LoadAsync(new[] { first, second }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaisePlaybackEnded();
        await Task.Delay(80);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaisePlaybackEnded(mappedError: "The second file is damaged.");
        await Task.Delay(80);
        Equal(4, ended.Count, "queue error end event");
        Check(ended[3].IsError && !ended[3].IsFatal, "queue error end flags");
        Check(!session.HasMedia && session.QueueCount == 0, "queue error clears media");
        var loadsBeforeRetry = engine.LoadedPrimaries.Count;
        await session.RetryAsync();
        await Task.Delay(40);
        Equal(loadsBeforeRetry + 1, engine.LoadedPrimaries.Count, "retry loads one item");
        Equal(second, engine.LoadedPrimaries.Last(), "retry reloads the failed queue item");
        Equal(1, session.QueueCount, "retry has only the failed item");
    }

    private static async Task SessionAudioOnlyChecks()
    {
        using var dir = new TempDir("session-audio");
        var audio = Path.Combine(dir.Path, "track.flac");
        File.WriteAllText(audio, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());

        await session.LoadAsync(new[] { audio }, PlaybackHeaders.Empty, false, VideoQuality.AudioOnly);
        Equal(audio, engine.LoadedPrimaries.Last(), "audio file loads regardless of extension");
        Equal("track", session.CurrentTitle, "audio title");
        engine.RaiseFileLoaded();
        await Task.Delay(40);

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"audio\",\"codec\":\"flac\",\"selected\":true}]");
        Check(!session.HasVideo, "audio-only has no video");
        Check(session.IsAudioOnly, "audio-only state");
        Equal(1, session.AudioTracks.Count, "audio tracks listed");
        Equal(0, session.SubtitleTracks.Count, "no subtitle tracks");
        var mediaLoaded = 0;
        session.MediaLoaded += (_, _) => mediaLoaded++;

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"audio\",\"codec\":\"flac\",\"selected\":true},{\"id\":2,\"type\":\"video\",\"codec\":\"h264\",\"selected\":true}]");
        Check(session.HasVideo && !session.IsAudioOnly, "video track turns audio-only off");

        // A video playing must not be reported as audio-only; cover art is not a video track.
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"audio\",\"selected\":true},{\"id\":2,\"type\":\"video\",\"albumart\":true,\"selected\":false}]");
        Check(session.IsAudioOnly, "album art does not count as video");

        await session.StopAsync();
        Check(!session.IsAudioOnly, "audio-only false when idle");
        Check(!session.HasMedia, "stopped audio idle");
    }

    private static async Task SessionSubtitleChecks()
    {
        using var dir = new TempDir("session-subs");
        var file = Path.Combine(dir.Path, "video.mp4");
        File.WriteAllText(file, "x");

        var settings = QuietSettings();
        settings.AutoLoadBuiltInSubtitles = true;
        settings.SubtitleLanguage = "en";

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, settings);

        await session.LoadAsync(new[] { file }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":4,\"type\":\"audio\",\"selected\":false},{\"id\":2,\"type\":\"sub\",\"lang\":\"de\",\"selected\":false},{\"id\":3,\"type\":\"sub\",\"lang\":\"en\",\"selected\":false}]");
        Check(engine.SubtitleTrackCalls.Contains(3), "preferred embedded subtitle language is selected");
        Check(!engine.SubtitleTrackCalls.Contains(2), "other language is not selected");
        Equal(3, session.SelectedSid, "selected subtitle id");
        Equal(2, session.SubtitleTracks.Count, "both subtitle tracks remain listed");

        await session.TurnSubtitlesOffAsync();
        Check(engine.SubtitleTrackCalls.Last() is null, "turning subtitles off sends null track");
        var callsAfterOff = engine.SubtitleTrackCalls.Count;
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":2,\"type\":\"sub\",\"lang\":\"de\",\"selected\":false},{\"id\":3,\"type\":\"sub\",\"lang\":\"en\",\"selected\":false}]");
        Equal(callsAfterOff, engine.SubtitleTrackCalls.Count, "manual off suppresses automatic re-selection");
        Check(session.SelectedSid is null, "subtitle stays off after track refresh");

        // Reopening the same title keeps the saved "subtitles off" choice.
        await session.LoadAsync(new[] { file }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        var callsBeforeStoredOff = engine.SubtitleTrackCalls.Count;
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":5,\"type\":\"sub\",\"lang\":\"en\",\"selected\":false}]");
        Equal(callsBeforeStoredOff, engine.SubtitleTrackCalls.Count, "stored subtitles-off suppresses auto selection on reopen");
        Check(session.SelectedSid is null, "subtitles stay off for the same title");

        // A different video auto-selects subtitles again.
        var other = Path.Combine(dir.Path, "other.mp4");
        File.WriteAllText(other, "x");
        await session.LoadAsync(new[] { other }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":5,\"type\":\"sub\",\"lang\":\"en\",\"selected\":false}]");
        Check(engine.SubtitleTrackCalls.Last() == 5, "new video auto-selects subtitles again");
        Check(!session.IsSpeechRunning, "no speech captions while subtitle tracks exist");
    }

    private static async Task SessionFailureChecks()
    {
        using var dir = new TempDir("session-fail");
        var file = Path.Combine(dir.Path, "clip.mp4");
        File.WriteAllText(file, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var failed = new List<Exception>();
        session.PlaybackFailed += (_, e) => failed.Add(e.Exception);

        await session.LoadAsync(new[] { file }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Check(session.HasMedia, "media playing before invalid input");

        await session.LoadAsync(Array.Empty<string>(), PlaybackHeaders.Empty, false, VideoQuality.Best);
        Equal(1, failed.Count, "empty input raises playback failed");
        Check(failed[0] is PlaybackInputException, "empty input failure type");
        Check(session.HasMedia, "invalid input leaves current media untouched");

        await session.LoadAsync(new[] { Path.Combine(dir.Path, "missing.mp4") }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        Equal(2, failed.Count, "missing path raises playback failed");
        Check(failed[1] is PlaybackInputException && failed[1].Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase), "missing path failure");

        engine.LoadException = new MediaResolutionException("yt-dlp could not read this link.");
        await session.LoadAsync(new[] { file }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        Equal(3, failed.Count, "engine failure raises playback failed");
        Check(failed[2] is MediaResolutionException, "engine failure keeps type");
        Check(!session.HasMedia && !session.IsLoadingMedia, "failed load leaves no media or loading flag");
        Check(!engine.Disposed, "session still usable after failure");
    }

    private static async Task SessionLocalPlaybackChecks()
    {
        using var dir = new TempDir("session-local");
        var first = Path.Combine(dir.Path, "clip1.mp4");
        var second = Path.Combine(dir.Path, "clip2.mp4");
        File.WriteAllText(first, "x");
        File.WriteAllText(second, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var queueEvents = 0;
        session.QueueChanged += (_, _) => queueEvents++;

        await session.LoadAsync(new[] { first }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Check(session.IsLocalPlayback, "local file sets IsLocalPlayback");

        // Local resolution previews live: one scale command, no reload, no position jump.
        engine.RaiseProperty("time-pos", "12");
        var scaleBefore = engine.VideoScaleCalls.Count;
        var loadsBeforeScale = engine.LoadedPrimaries.Count;
        await session.SetLocalResolutionAsync(480);
        await Task.Delay(20);
        Check(engine.VideoScaleCalls.Count > scaleBefore, "local resolution calls the engine scale command");
        Equal(480, engine.VideoScaleCalls.Last(), "local resolution applies the 480p cap live");
        Equal(loadsBeforeScale, engine.LoadedPrimaries.Count, "local resolution preview does not reload the file");
        Check(session.IsLocalPlayback && session.HasMedia && !session.IsLoadingMedia, "local media stays active after a resolution change");
        Equal(12d, session.Position, "local resolution change keeps the playback position");

        await session.SetLocalResolutionAsync(null);
        await Task.Delay(20);
        Check(engine.VideoScaleCalls.Last() is null, "source resolution clears the scale cap");
        Equal(loadsBeforeScale, engine.LoadedPrimaries.Count, "clearing the local cap also stays live");
        engine.RaiseProperty("time-pos", "20");
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":1048576,\"cache-end\":40.0,\"seekable-ranges\":[{\"start\":15.0,\"end\":40.0}]}");
        Equal(40d, session.BufferEnd, "buffer end from cache state");
        Equal(15d, session.BufferStart, "buffer start from seekable ranges");

        // A cache state without seekable ranges resets the buffer start (no stale range after a seek).
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":524288,\"cache-end\":50.0}");
        Equal(0d, session.BufferStart, "buffer start resets when no seekable range is reported");
        Equal(50d, session.BufferEnd, "buffer end updates without ranges");
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":1048576,\"cache-end\":40.0,\"cache-duration\":25.0}");
        Equal(15d, session.BufferStart, "buffer start falls back to cache-duration when no range is reported");
        Equal(40d, session.BufferEnd, "buffer end with cache-duration");
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":1048576,\"cache-end\":40.0,\"seekable-ranges\":[{\"start\":15.0,\"end\":40.0}]}");

        // A big seek: mpv reports the old start range and the new range near the play position.
        // The RAM bar keeps them apart, with an empty gap in the middle.
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":1048576,\"cache-end\":568.0,\"cache-duration\":2.5,\"seekable-ranges\":[{\"start\":554.7,\"end\":565.6},{\"start\":0.0,\"end\":16.2}]}");
        Equal(2, session.BufferRanges.Count, "big seek keeps two separate cached ranges");
        Check(session.BufferRanges.Count == 2 &&
              session.BufferRanges[0].Start == 0d &&
              Math.Abs(session.BufferRanges[0].End - 16.2) < 0.01 &&
              Math.Abs(session.BufferRanges[1].Start - 554.7) < 0.01 &&
              Math.Abs(session.BufferRanges[1].End - 568.0) < 0.01,
            "big seek ranges keep the start cache and the new cache with a gap");
        Equal(568d, session.BufferEnd, "big seek buffer end is the furthest cached point");

        // Right after the seek, before the new range exists, only tiny data sits at the seek point.
        engine.RaiseProperty("demuxer-cache-state", "{\"fw-bytes\":0,\"cache-end\":555.35,\"cache-duration\":0.0,\"seekable-ranges\":[{\"start\":0.0,\"end\":16.2}]}");
        Equal(1, session.BufferRanges.Count, "seek with no new cache shows only the old range");
        Check(session.BufferRanges[0].End <= 16.21, "nothing is shown between the old range and the seek point");

        // Chapter tick hover: only a pointer within 6 px of a tick hits that chapter.
        var chapterList = new[]
        {
            new MediaChapter("Intro", 0),
            new MediaChapter("Middle", 30),
            new MediaChapter("Finale", 60)
        };
        const double railLeft = 7.0;
        const double railWidth = 586.0;
        const double railMax = 120.0;
        var tick30 = railLeft + railWidth * (30.0 / railMax);
        Equal("Middle", ChapterHitTest.FindNear(chapterList, tick30 + 4.0, railLeft, railWidth, railMax, 6.0)?.Title, "chapter tick under the pointer is found");
        Check(ChapterHitTest.FindNear(chapterList, tick30 + 10.0, railLeft, railWidth, railMax, 6.0) is null, "pointer away from every tick finds no chapter");
        Check(ChapterHitTest.FindNear(chapterList, railLeft + 2.0, railLeft, railWidth, railMax, 6.0) is null, "a chapter at the very start has no tick to hover");
        var tick60 = railLeft + railWidth * (60.0 / railMax);
        Equal("Finale", ChapterHitTest.FindNear(chapterList, tick60 - 5.0, railLeft, railWidth, railMax, 6.0)?.Title, "the nearest tick wins beside a tick");
        Check(ChapterHitTest.FindNear(null, tick30, railLeft, railWidth, railMax, 6.0) is null, "no chapters finds nothing");

        // Stall watchdog: a frozen position reloads once, then only warns inside the cooldown.
        var watch = new PlaybackStallWatch();
        Equal(StallDecision.Moving, watch.Check(10.0, 1000), "first position sample starts the watch");
        Equal(StallDecision.Waiting, watch.Check(10.0, 5000), "a still position under 9 s does not trigger");
        Equal(StallDecision.Moving, watch.Check(10.2, 9000), "progress re-anchors the watch");
        Equal(StallDecision.Waiting, watch.Check(10.2, 17000), "8 s after progress is still waiting");
        Equal(StallDecision.Reload, watch.Check(10.2, 18500), "9 s without progress asks for one reload");
        Check(watch.RecoveryInProgress, "recovery flag is set while the reload runs");
        Equal(StallDecision.Waiting, watch.Check(10.2, 28000), "no second decision while the reload runs");
        watch.EndRecovery();
        Equal(StallDecision.Moving, watch.Check(10.2, 40000), "watch re-anchors after recovery");
        Equal(StallDecision.Notice, watch.Check(10.2, 50000), "second stall inside the cooldown only warns");
        Equal(StallDecision.Waiting, watch.Check(10.2, 60000), "the cooldown warning shows once");
        Equal(StallDecision.Waiting, watch.Check(10.2, 70000), "cooldown stays quiet after the warning");
        Equal(StallDecision.Reload, watch.Check(10.2, 79000), "a stall after the cooldown reloads again");
        watch.EndRecovery();
        watch.ResetAll();
        Equal(StallDecision.Moving, watch.Check(10.2, 80000), "a new load restarts the watch");
        Equal(StallDecision.Reload, watch.Check(10.2, 90000), "a new load gets a fresh reload");

        // Split audio preference: WebM/Opus beats a slightly quieter M4A/AAC stream, which can
        // stall after a seek back; M4A is still used when it is the only audio.
        var splitInfo = new YtDlpMediaInfo
        {
            Title = "split",
            Formats =
            {
                new MediaFormat { FormatId = "v", Url = "https://example.test/v.mp4", VCodec = "avc1", ACodec = "none", Ext = "mp4", Height = 1080, Fps = 60, Tbr = 4000 },
                new MediaFormat { FormatId = "a-m4a", Url = "https://example.test/a.m4a", VCodec = "none", ACodec = "mp4a.40.2", Ext = "m4a", Abr = 129.5 },
                new MediaFormat { FormatId = "a-webm", Url = "https://example.test/a.webm", VCodec = "none", ACodec = "opus", Ext = "webm", Abr = 130.8 }
            }
        };
        var pickedSplit = FormatSelector.Select(splitInfo, VideoQuality.Best);
        Equal("https://example.test/v.mp4", pickedSplit.PrimaryUrl, "split stream keeps the best video");
        Equal("https://example.test/a.webm", pickedSplit.SecondaryAudioUrl, "split stream uses WebM/Opus audio when offered");
        var m4aOnly = new YtDlpMediaInfo
        {
            Formats =
            {
                new MediaFormat { FormatId = "v", Url = "https://example.test/v.mp4", VCodec = "avc1", ACodec = "none", Ext = "mp4", Height = 1080, Tbr = 4000 },
                new MediaFormat { FormatId = "a-m4a", Url = "https://example.test/a.m4a", VCodec = "none", ACodec = "mp4a.40.2", Ext = "m4a", Abr = 129.5 }
            }
        };
        Equal("https://example.test/a.m4a", FormatSelector.Select(m4aOnly, VideoQuality.Best).SecondaryAudioUrl, "M4A audio is still used when it is the only audio");

        // Frame stepping pauses playback and sends the right direction (video files only).
        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"codec\":\"h264\",\"selected\":true}]");
        Check(session.HasVideo, "video track enables frame stepping");
        engine.RaiseProperty("pause", "false");
        await session.StepFrameAsync(true);
        Check(engine.FrameStepCalls.Count == 1 && engine.FrameStepCalls[0], "frame forward command");
        Check(session.IsPaused, "frame step leaves playback paused");
        await session.StepFrameAsync(false);
        Check(engine.FrameStepCalls.Count == 2 && !engine.FrameStepCalls[1], "frame back command");

        // Library: append to the running queue, list, switch, and remove without stopping.
        Equal(1, await session.AddLocalInputsAsync(new[] { second }), "library adds a local file to the current queue");
        Equal(2, session.QueueCount, "queue grows while media keeps playing");
        Check(queueEvents > 0, "queue changed event raised");
        Check(session.HasMedia && !session.IsLoadingMedia, "adding to the queue does not stop playback");
        var items = session.GetQueueItems();
        Equal(2, items.Count, "queue items listed");
        Check(items[0].IsCurrent && items[0].IsLocal && !items[1].IsCurrent, "queue item flags");
        Equal(0, await session.AddLocalInputsAsync(new[] { Path.Combine(dir.Path, "missing.mp4") }), "missing library path is rejected");

        await session.PlayQueueIndexAsync(1);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Equal("clip2", session.CurrentTitle, "library switches to the chosen queue item");
        Equal(second, engine.LoadedPrimaries.Last(), "chosen queue item loaded");

        session.RemoveQueueIndex(0);
        Equal(1, session.QueueCount, "queue row removed");
        var afterRemove = session.GetQueueItems();
        Check(afterRemove.Count == 1 && afterRemove[0].IsCurrent && afterRemove[0].Location == second, "current item stays current after removing an earlier row");

        // Real mpv with --keep-open=yes reports the end through the observed eof-reached property.
        var endEvents = 0;
        session.PlaybackEnded += (_, e) =>
        {
            if (!e.IsError && e.IsReplayAvailable)
            {
                endEvents++;
            }
        };
        engine.RaiseProperty("duration", "5");
        engine.RaiseProperty("time-pos", "5");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded && session.IsReplayAvailable && session.IsPaused, "last frame held after eof-reached");
        Equal(1, endEvents, "eof-reached raises one replay end event");

        // A second EOF report from mpv must not raise a duplicate end event.
        engine.RaisePlaybackEnded();
        await Task.Delay(60);
        Equal(1, endEvents, "duplicate EOF does not raise a second end event");

        var frameCallsAtEnd = engine.FrameStepCalls.Count;
        await session.StepFrameAsync(true);
        Equal(frameCallsAtEnd, engine.FrameStepCalls.Count, "frame step is ignored while ended");
        var seekAtEnd = engine.LastSeekRel;
        await session.SeekRelativeAsync(10);
        Equal(seekAtEnd, engine.LastSeekRel, "skip is ignored while ended");

        // In-place replay: media is still open, so seek to zero and unpause.
        await session.ReplayAsync();
        await Task.Delay(40);
        Check(!session.IsEnded && !session.IsPaused, "in-place replay resumes playback");
        Equal(0d, engine.LastSeekAbs ?? -1, "in-place replay seeks to zero");
        Equal(false, engine.LastPaused, "in-place replay unpauses");

        // Back skip at the end: seek back from the duration and resume instead of staying stuck.
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(60);
        Check(session.IsEnded, "end is detected again before the back skip check");
        await session.SeekBackFromEndAsync(2);
        await Task.Delay(40);
        Check(!session.IsEnded && !session.IsPaused, "back skip at the end resumes playback");
        Equal(3d, engine.LastSeekAbs ?? -1, "back skip at the end seeks back from the duration");
        Equal(false, engine.LastPaused, "back skip at the end unpauses");
        Check(Math.Abs(session.Position - 3d) < 0.01, "back skip at the end moves the position back");
        await session.SeekBackFromEndAsync(2);
        await Task.Delay(20);
        Equal(3d, engine.LastSeekAbs ?? -1, "back skip is ignored when playback is not ended");

        // Pipe fallback replay reloads the item instead of seeking in place.
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(60);
        Check(session.IsEnded, "second end is detected again");
        engine.HasActiveMedia = false;
        var loadsBeforeReload = engine.LoadedPrimaries.Count;
        await session.ReplayAsync();
        await Task.Delay(40);
        Check(engine.LoadedPrimaries.Count == loadsBeforeReload + 1 && engine.LoadedPrimaries.Last() == second, "replay without open media reloads the current item");
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Check(!session.IsEnded && session.HasMedia, "reloaded replay is active again");

        // Drag and drop: insert at a position and reorder while the current item keeps playing.
        var third = Path.Combine(dir.Path, "clip3.mp4");
        File.WriteAllText(third, "x");
        Equal(1, await session.InsertLocalInputsAsync(new[] { third }, 0), "insert adds a file at the chosen index");
        var afterInsert = session.GetQueueItems();
        Equal(2, afterInsert.Count, "insert grows the queue");
        Equal(third, afterInsert[0].Location, "insert at 0 puts the new item first");
        Check(afterInsert[1].IsCurrent && afterInsert[1].Location == second, "inserting before the current item keeps it current");
        Check(session.HasMedia && !session.IsLoadingMedia, "inserting into the queue does not stop playback");

        session.MoveQueueIndex(0, 1);
        var afterMove = session.GetQueueItems();
        Check(afterMove[0].IsCurrent && afterMove[0].Location == second, "moving another row keeps the current item current");
        Equal(third, afterMove[1].Location, "reorder moves the dragged row");

        session.MoveQueueIndex(0, 1);
        var afterMoveCurrent = session.GetQueueItems();
        Check(afterMoveCurrent[1].IsCurrent && afterMoveCurrent[1].Location == second, "moving the current row keeps it current");
        Equal(third, afterMoveCurrent[0].Location, "moving the current row changes its index");

        // Removing the playing row keeps it playing, then continues with the row that followed it.
        session.MoveQueueIndex(1, 0);
        var beforeRemoveCurrent = session.GetQueueItems();
        Check(beforeRemoveCurrent[0].IsCurrent && beforeRemoveCurrent[0].Location == second, "current row is first before it is removed");
        session.RemoveQueueIndex(0);
        Equal(1, session.QueueCount, "removing the playing row keeps the rest of the queue");
        var afterRemoveCurrent = session.GetQueueItems();
        Check(afterRemoveCurrent.Count == 1 && !afterRemoveCurrent[0].IsCurrent && afterRemoveCurrent[0].Location == third, "no row is current while the removed item plays");
        Check(session.HasMedia && !session.IsLoadingMedia && session.CurrentTitle == "clip2", "removed playing item stays active");
        var loadsBeforeDetachedEnd = engine.LoadedPrimaries.Count;
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(90);
        Equal(loadsBeforeDetachedEnd + 1, engine.LoadedPrimaries.Count, "end of a removed playing item loads the next queued row");
        Equal(third, engine.LoadedPrimaries.Last(), "the row that followed the removed item plays next");
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        var afterDetachedAdvance = session.GetQueueItems();
        Check(afterDetachedAdvance.Count == 1 && afterDetachedAdvance[0].IsCurrent && afterDetachedAdvance[0].Location == third, "the next queued row becomes current");
        Equal("clip3", session.CurrentTitle, "title updates to the next row after a removed item ends");

        // Removing the last remaining playing row leaves nothing to advance to.
        session.RemoveQueueIndex(0);
        Equal(0, session.QueueCount, "removing the last row empties the queue");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(70);
        Check(session.IsEnded, "with no rows left the last frame is held for replay");
    }

    private static async Task SessionReplayAnyMediaChecks()
    {
        using var dir = new TempDir("session-any");
        var mpv = Path.Combine(dir.Path, "mpv.exe");
        var ytDlp = Path.Combine(dir.Path, "yt-dlp.exe");
        File.WriteAllText(mpv, "x");
        File.WriteAllText(ytDlp, "x");

        var engine = new FakePlaybackEngine();
        var settingsService = new SettingsService();
        await using var session = new PlaybackSession(
            engine,
            settingsService,
            new YtDlpService(),
            new BuiltInSubtitleService(),
            new OpenSubtitlesService(settingsService),
            new LocalSpeechService());
        await session.ApplySettingsAsync(QuietSettings(), new BinaryResolution(mpv, ytDlp, dir.Path));
        var ended = new List<PlaybackEndedEventArgs>();
        session.PlaybackEnded += (_, e) => ended.Add(e);

        // Direct link: no queue entry, but the open mpv session replays in place after the last frame.
        await session.LoadAsync(new[] { "https://example.com/movie.mp4" }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Check(session.HasMedia && !session.IsLocalPlayback, "direct link media is active");
        Check(!session.IsStreamingSource, "direct link is not a streaming source");
        Equal(0, session.QueueCount, "direct link has no queue entry");

        // Direct link resolution previews live through the engine scale command.
        await session.SetPlaybackQualityAsync(VideoQuality.P720);
        await Task.Delay(20);
        Equal(720, engine.VideoScaleCalls.Last(), "direct link resolution applies a live 720p scale cap");
        await session.SetPlaybackQualityAsync(VideoQuality.Best);
        await Task.Delay(20);
        Check(engine.VideoScaleCalls.Last() is null, "direct link source resolution clears the scale cap");
        engine.RaiseProperty("duration", "42");
        engine.RaiseProperty("time-pos", "42");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded && session.IsReplayAvailable, "direct link end offers replay");
        Equal(1, ended.Count, "direct link end event");
        Check(ended[0].IsReplayAvailable, "direct link end event offers replay");
        await session.ReplayAsync();
        await Task.Delay(40);
        Check(!session.IsEnded && !session.IsPaused, "direct link replay resumes playback");
        Equal(0d, engine.LastSeekAbs ?? -1, "direct link replay seeks to zero");
        Equal(false, engine.LastPaused, "direct link replay unpauses");

        // Pipe fallback EOF: the engine already tore down its surface, so the session resets to idle.
        engine.HasActiveMedia = false;
        engine.IsPipeFallbackActive = true;
        engine.RaisePlaybackEnded(isPipeFallback: true);
        await Task.Delay(80);
        Check(!session.HasMedia && !session.IsEnded && session.QueueCount == 0, "pipe fallback end resets to idle");
        Check(ended.Count == 2 && !ended[^1].IsError && !ended[^1].IsReplayAvailable, "pipe fallback end does not offer replay");
        engine.IsPipeFallbackActive = false;

        // Removing the playing row keeps the media active and replay works in place.
        var file = Path.Combine(dir.Path, "only.mp4");
        File.WriteAllText(file, "x");
        await session.LoadAsync(new[] { file }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Equal(1, session.QueueCount, "single local item is queued");
        session.RemoveQueueIndex(0);
        Equal(0, session.QueueCount, "playing queue row is removed");
        Check(session.HasMedia, "removing the playing row keeps the media active");
        Equal(0, session.GetQueueItems().Count, "no queue row is marked current after removing it");
        engine.RaiseProperty("duration", "10");
        engine.RaiseProperty("time-pos", "10");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded && session.IsReplayAvailable, "end after removing the row still offers replay");
        await session.ReplayAsync();
        await Task.Delay(40);
        Check(session.HasMedia && !session.IsEnded && !session.IsPaused, "replay after removing the row restarts in place");
        Equal(0d, engine.LastSeekAbs ?? -1, "replay after removing the row seeks to zero");
    }

    // =====================================================================
    // VideoConverter
    // =====================================================================

    private static ConversionContainerOption Container(ConversionContainer container) =>
        ConversionContainerOption.For(container);

    private static string? ArgAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == flag)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static Task ConverterPlanChecks()
    {
        using var dir = new TempDir("converter-plan");
        var source = Path.Combine(dir.Path, "clip.mov");
        File.WriteAllText(source, "x");
        var outDir = Path.Combine(dir.Path, "out");
        var probe = new MediaProbeInfo(true, "h264", 0, 1080, true, "aac", 1, 65.0, 1920, 30.0, 8_000_000, 192_000, 67_000_000, 8_192_000);
        var options = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);

        var mp4 = VideoConverter.CreatePlan(options, probe, source, outDir);
        Equal(Path.Combine(outDir, "clip_EXP.mp4"), mp4.OutputPath, "MP4 export name ends in _EXP");
        Equal(mp4.OutputPath + ".part", mp4.TempOutputPath, "temp output is .part");
        Check(mp4.VideoCopied && mp4.AudioCopied, "Auto copies matching MP4 codecs");
        Check(mp4.Arguments.Contains("-n"), "ffmpeg never overwrites");
        Equal("pipe:1", ArgAfter(mp4.Arguments, "-progress"), "progress pipe");
        Equal("0:0", ArgAfter(mp4.Arguments, "-map"), "maps video stream index");
        Check(mp4.Arguments.Contains("0:1"), "maps audio stream index");
        Equal("copy", ArgAfter(mp4.Arguments, "-c:v"), "video copy");
        Equal("copy", ArgAfter(mp4.Arguments, "-c:a"), "audio copy");
        Equal("mp4", ArgAfter(mp4.Arguments, "-f"), "MP4 muxer");
        Equal("+faststart", ArgAfter(mp4.Arguments, "-movflags"), "faststart");
        Equal(mp4.TempOutputPath, mp4.Arguments.Last(), "temp path is the last argument");

        var mkv = VideoConverter.CreatePlan(options with { Container = ConversionContainer.Mkv }, probe, source, outDir);
        Check(mkv.VideoCopied && mkv.AudioCopied, "MKV Auto copies H.264 + AAC");
        Equal("matroska", ArgAfter(mkv.Arguments, "-f"), "MKV muxer");
        Equal(Path.Combine(outDir, "clip_EXP.mkv"), mkv.OutputPath, "MKV extension");

        var webm = VideoConverter.CreatePlan(options with { Container = ConversionContainer.WebM }, probe, source, outDir);
        Check(!webm.VideoCopied && !webm.AudioCopied, "WebM re-encodes H.264 + AAC");
        Equal("libvpx-vp9", ArgAfter(webm.Arguments, "-c:v"), "VP9 encoder");
        Equal("libopus", ArgAfter(webm.Arguments, "-c:a"), "Opus encoder");
        Equal("37", ArgAfter(webm.Arguments, "-crf"), "VP9 CRF at compression 50");
        Equal("176k", ArgAfter(webm.Arguments, "-b:a"), "Opus bitrate at compression 50");
        Equal("webm", ArgAfter(webm.Arguments, "-f"), "WebM muxer");
        Equal(Path.Combine(outDir, "clip_EXP.webm"), webm.OutputPath, "WebM extension");

        // MOV with explicit H.265 + AAC: always re-encodes so compression applies.
        var mov = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mov, VideoCodecChoice.H265, AudioCodecChoice.Aac, null, 0), probe, source, outDir);
        Equal("mov", ArgAfter(mov.Arguments, "-f"), "MOV muxer");
        Check(mov.Arguments.Contains("-movflags"), "MOV gets faststart too");
        Equal("libx265", ArgAfter(mov.Arguments, "-c:v"), "H.265 encoder");
        Equal("hvc1", ArgAfter(mov.Arguments, "-tag:v"), "H.265 tag for MOV");
        Equal("20", ArgAfter(mov.Arguments, "-crf"), "H.265 CRF at compression 0");
        Equal("256k", ArgAfter(mov.Arguments, "-b:a"), "AAC bitrate at compression 0");
        Check(!mov.VideoCopied && !mov.AudioCopied, "explicit H.265/AAC re-encodes");
        Equal(Path.Combine(outDir, "clip_EXP.mov"), mov.OutputPath, "MOV extension");

        // Compression 100: biggest CRF and lowest bitrate. Explicit H.264 always re-encodes.
        var small = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 100), probe, source, outDir);
        Equal("36", ArgAfter(small.Arguments, "-crf"), "H.264 CRF at compression 100");
        Equal("96k", ArgAfter(small.Arguments, "-b:a"), "AAC bitrate at compression 100");
        Check(!small.VideoCopied, "explicit H.264 re-encodes an H.264 source so compression applies");

        var av1 = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mkv, VideoCodecChoice.Av1, AudioCodecChoice.Flac, null, 50), probe, source, outDir);
        Equal("libsvtav1", ArgAfter(av1.Arguments, "-c:v"), "AV1 encoder");
        Equal("35", ArgAfter(av1.Arguments, "-crf"), "AV1 CRF at compression 50");
        Equal("flac", ArgAfter(av1.Arguments, "-c:a"), "FLAC encoder");
        Check(ArgAfter(av1.Arguments, "-b:a") is null, "FLAC has no bitrate option");

        // Resolution cap: 1080p source with a 720p cap scales and re-encodes the video.
        var scaled = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, 720, 50), probe, source, outDir);
        Check(!scaled.VideoCopied && scaled.VideoScaled && scaled.AudioCopied, "720p cap re-encodes video and copies AAC");
        Equal("scale=w=-2:h='min(ih,720)'", ArgAfter(scaled.Arguments, "-vf"), "scale filter caps height without upscaling");
        Equal("libx264", ArgAfter(scaled.Arguments, "-c:v"), "scaled Auto uses H.264");

        var copyScaled = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Copy, AudioCodecChoice.Copy, 720, 50), probe, source, outDir);
        Check(!copyScaled.VideoCopied && copyScaled.VideoScaled, "Copy with a height cap re-encodes the video");
        Equal("libx264", ArgAfter(copyScaled.Arguments, "-c:v"), "Copy fallback uses the container encoder");
        Equal("copy", ArgAfter(copyScaled.Arguments, "-c:a"), "Copy keeps audio");

        var lowProbe = new MediaProbeInfo(true, "h264", 0, 360, true, "aac", 1, 10);
        var noScale = VideoConverter.CreatePlan(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Copy, AudioCodecChoice.Copy, 720, 50), lowProbe, source, outDir);
        Check(noScale.VideoCopied && !noScale.VideoScaled, "source below the cap is copied");
        Check(ArgAfter(noScale.Arguments, "-vf") is null, "no scale filter below the cap");

        var webmProbe = new MediaProbeInfo(true, "vp9", 2, 1080, true, "opus", 3, 10);
        var webmCopy = VideoConverter.CreatePlan(options with { Container = ConversionContainer.WebM, Compression = 100 }, webmProbe, source, outDir);
        Check(webmCopy.VideoCopied && webmCopy.AudioCopied, "VP9 + Opus copied for WebM");
        Check(webmCopy.Arguments.Contains("0:2") && webmCopy.Arguments.Contains("0:3"), "custom stream indices are mapped");

        var normalizedWebm = new ExportOptions(ConversionContainer.WebM, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 50).Normalize();
        Check(normalizedWebm.VideoCodec == VideoCodecChoice.Auto && normalizedWebm.AudioCodec == AudioCodecChoice.Auto, "unsupported codecs for a container normalize to Auto");
        var normalizedRange = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, -5, 250).Normalize();
        Check(normalizedRange.Compression == 100 && normalizedRange.MaxHeight is null, "compression clamps and bad height clears");
        Check(ExportOptions.AllowedVideoCodecs(ConversionContainer.WebM).SequenceEqual(new[] { VideoCodecChoice.Auto, VideoCodecChoice.Copy, VideoCodecChoice.Vp9, VideoCodecChoice.Av1 }), "WebM codec list");

        var audioOnly = VideoConverter.CreatePlan(options, new MediaProbeInfo(false, "", null, null, true, "aac", 2, null), source, outDir);
        Check(!audioOnly.Arguments.Contains("-c:v"), "audio-only plan has no video codec");
        Check(audioOnly.Arguments.Contains("0:2"), "audio-only maps audio stream index");
        Check(audioOnly.AudioCopied, "audio-only AAC is copied");

        // Naming: _EXP never doubles; collisions skip existing outputs and .part files.
        var namingOut = Path.Combine(dir.Path, "naming");
        Directory.CreateDirectory(namingOut);
        File.WriteAllText(Path.Combine(namingOut, "same_EXP.mp4"), "existing");
        File.WriteAllText(Path.Combine(namingOut, "same_EXP (1).mp4"), "existing");
        File.WriteAllText(Path.Combine(namingOut, "same_EXP (2).mp4.part"), "partial");
        var sourceSame = Path.Combine(dir.Path, "same.mp4");
        File.WriteAllText(sourceSame, "x");
        var named = VideoConverter.CreatePlan(options, probe, sourceSame, namingOut);
        Equal("same_EXP (3).mp4", Path.GetFileName(named.OutputPath), "naming skips existing _EXP outputs and .part files");
        Equal(Path.Combine(namingOut, "same_EXP (3).mp4.part"), named.TempOutputPath, "naming keeps matching .part");

        var alreadyExp = Path.Combine(dir.Path, "clip_EXP.mov");
        File.Copy(source, alreadyExp, overwrite: true);
        var namedExp = VideoConverter.CreatePlan(options, probe, alreadyExp, outDir);
        Equal(Path.Combine(outDir, "clip_EXP.mp4"), namedExp.OutputPath, "existing _EXP suffix is not doubled");

        var missingSource = Path.Combine(dir.Path, "nope.mov");
        var threw = false;
        try
        {
            VideoConverter.CreatePlan(options, probe, missingSource, outDir);
        }
        catch (ConversionException)
        {
            threw = true;
        }

        Check(threw, "missing source throws ConversionException");

        var defaultFolder = VideoConverter.CreatePlan(options, probe, source, "   ");
        Equal(Path.Combine(dir.Path, "clip_EXP.mp4"), defaultFolder.OutputPath, "blank output folder uses the source folder");

        Equal("h264", VideoConverter.NormalizeCodec("avc1"), "avc1 normalizes to h264");
        Equal("hevc", VideoConverter.NormalizeCodec("hvc1"), "hvc1 normalizes to hevc");
        Equal("av1", VideoConverter.NormalizeCodec("av01"), "av01 normalizes to av1");
        Equal("aac", VideoConverter.NormalizeCodec("mp4a"), "mp4a normalizes to aac");
        Check(VideoConverter.DescribeCompression(options).Contains("CRF 27", StringComparison.Ordinal), "compression hint names the H.264 CRF");
        Equal(ConversionContainer.Mov, Container(ConversionContainer.Mov).Container, "container lookup");

        // Size estimate: copy follows source bitrates; codec, resolution and compression change it.
        var copyEstimate = VideoConverter.EstimateSize(options, probe);
        Check(copyEstimate is not null && copyEstimate.VideoCopied && copyEstimate.AudioCopied, "Auto copy estimate marks copied streams");
        Check(copyEstimate!.VideoBytes == (long)Math.Round(8_000_000 * 65.0 * 1.01 / 8.0), "copied video estimate uses the source bitrate");
        var lowCompression = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 10), probe);
        var highCompression = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 90), probe);
        Check(lowCompression is not null && highCompression is not null && highCompression.TotalBytes < lowCompression.TotalBytes / 2, "higher compression gives a smaller estimate");
        var h264Mid = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, null, 50), probe);
        var h265Mid = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H265, AudioCodecChoice.Aac, null, 50), probe);
        Check(h264Mid is not null && h265Mid is not null && h265Mid.TotalBytes < h264Mid.TotalBytes && h264Mid.TotalBytes < lowCompression!.TotalBytes, "H.265 estimates smaller than H.264 at the same compression");
        var smallMid = VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, 480, 50), probe);
        Check(smallMid is not null && h264Mid is not null && smallMid.VideoBytes < h264Mid!.VideoBytes / 3, "480p estimate is much smaller than 1080p");
        Check(VideoConverter.EstimateSize(options, probe with { DurationSeconds = null }) is null, "estimate needs a duration");
        Check(VideoConverter.FormatEstimatedSize(52_428_800) == "50.0 MB", "size formatter uses MB");
        Check(VideoConverter.FormatEstimatedSize(5 * 1024 * 1024 * 1024L) == "5.00 GB", "size formatter uses GB");

        return Task.CompletedTask;
    }

    private static Task ConverterProgressChecks()
    {
        var parser = new ConversionProgressParser(100);
        Check(parser.Feed("out_time_us=25000000") is null, "out_time_us has no progress line yet");
        Check(parser.Feed("speed=1.50x") is null, "speed has no progress line yet");
        var first = parser.Feed("progress=continue");
        Check(first is not null, "progress=continue produces a progress value");
        Check(Math.Abs(first!.Fraction - 0.25) < 0.0001, "fraction from out_time_us");
        Check(first.Speed is not null && Math.Abs(first.Speed.Value - 1.5) < 0.0001, "speed parsed");
        Check(!first.Completed && first.OutTime == TimeSpan.FromSeconds(25), "not completed and out time");

        parser.Feed("out_time_ms=60000000");
        var second = parser.Feed("progress=continue");
        Check(second is not null && Math.Abs(second.Fraction - 0.6) < 0.0001, "out_time_ms is also microseconds");

        parser.Feed("out_time=00:01:45.250000");
        var third = parser.Feed("progress=end");
        Check(third is not null && third.Completed && Math.Abs(third.Fraction - 1.0) < 0.0001, "progress=end reports completion");
        Check(third!.OutTime is not null && Math.Abs(third.OutTime.Value.TotalSeconds - 105.25) < 0.001, "out_time parsed");

        var unknown = new ConversionProgressParser(null);
        unknown.Feed("out_time_us=5000000");
        var noDuration = unknown.Feed("progress=continue");
        Check(noDuration is not null && noDuration.Fraction == 0, "unknown duration leaves fraction at zero");
        var end = unknown.Feed("progress=end");
        Check(end is not null && end.Completed && end.Fraction == 1, "end with unknown duration completes");

        Check(parser.Feed("speed=N/A") is null, "N/A speed is ignored");
        Check(parser.Feed("") is null && parser.Feed(null) is null, "empty lines are ignored");

        return Task.CompletedTask;
    }

    private static async Task ConverterRealFfmpegChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        var ffprobe = Environment.GetEnvironmentVariable("SPEKTOR_FFPROBE") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the E2E check");
        Check(File.Exists(ffprobe), "SPEKTOR_FFPROBE must point to ffprobe.exe for the E2E check");

        using var dir = new TempDir("converter-e2e");
        var source = Path.Combine(dir.Path, "sample.mkv");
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

        var probe = await VideoConverter.ProbeAsync(ffprobe, source, CancellationToken.None).ConfigureAwait(false);
        Check(probe.HasVideo && probe.HasAudio, "probe finds video and audio");
        Check(probe.DurationSeconds is > 0, "probe finds duration");
        Equal(0, probe.VideoStreamIndex ?? -1, "probe video index");
        Equal(1, probe.AudioStreamIndex ?? -1, "probe audio index");
        Equal(480, probe.VideoHeight ?? -1, "probe video height");
        Check(probe.VideoWidth is > 0 && probe.Fps is > 0 && probe.DurationSeconds is > 0, "probe reads width, frame rate and duration for size estimates");
        Check(
            VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50), probe) is { TotalBytes: > 0 },
            "size estimate works from real ffprobe data");

        // Size estimate without ffprobe: the bundled mpv reports the needed media fields.
        var mpv = Environment.GetEnvironmentVariable("SPEKTOR_MPV") ?? "";
        if (mpv.Length > 0 && File.Exists(mpv))
        {
            var mpvProbe = await VideoConverter.ProbeWithMpvAsync(mpv, source, CancellationToken.None).ConfigureAwait(false);
            Check(mpvProbe.HasVideo && mpvProbe.HasAudio, "mpv probe finds video and audio");
            Equal(480, mpvProbe.VideoHeight ?? -1, "mpv probe video height");
            Check(mpvProbe.VideoWidth is > 0 && mpvProbe.Fps is > 0 && mpvProbe.DurationSeconds is > 0, "mpv probe reads width, frame rate and duration");
            Equal("mpeg4", mpvProbe.VideoCodec, "mpv probe codec name is normalized");
            Check(
                VideoConverter.EstimateSize(new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50), mpvProbe) is { TotalBytes: > 0 },
                "size estimate works from mpv probe data without ffprobe");
            var fallback = await VideoConverter.ProbeBestAvailableAsync(
                new BinaryResolution(mpv, null, dir.Path),
                source,
                CancellationToken.None).ConfigureAwait(false);
            Check(fallback.HasVideo && fallback.HasAudio, "estimate probe falls back to mpv when ffprobe is missing");
        }

        var outputFolder = Path.Combine(dir.Path, "out");
        var auto = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);
        var plan = VideoConverter.CreatePlan(auto, probe, source, outputFolder);
        Check(!plan.VideoCopied && !plan.AudioCopied, "mpeg4/pcm source is re-encoded to H.264/AAC");
        Equal("sample_EXP.mp4", Path.GetFileName(plan.OutputPath), "export file name ends in _EXP");
        var updates = new List<ConversionProgress>();
        var progress = new Progress<ConversionProgress>(update => updates.Add(update));
        await VideoConverter.RunAsync(plan, ffmpeg, progress, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(plan.OutputPath), "exported MP4 exists");
        Check(!File.Exists(plan.TempOutputPath), "temporary .part file was moved or removed");
        Check(new FileInfo(plan.OutputPath).Length > 0, "exported MP4 has data");
        await Task.Delay(50).ConfigureAwait(false);
        Check(updates.Count > 0 && updates[^1].Completed, "progress reported completion");

        var outProbe = await VideoConverter.ProbeAsync(ffprobe, plan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(outProbe.VideoCodec), "exported video codec");
        Equal("aac", VideoConverter.NormalizeCodec(outProbe.AudioCodec), "exported audio codec");
        Equal(480, outProbe.VideoHeight ?? -1, "export keeps the source height without a cap");
        Check(outProbe.DurationSeconds is > 0, "exported file has a duration");

        // Auto on the H.264/AAC result copies streams; the second _EXP name gets (1).
        var copyPlan = VideoConverter.CreatePlan(auto, outProbe, plan.OutputPath, outputFolder);
        Check(copyPlan.VideoCopied && copyPlan.AudioCopied, "H.264/AAC source is copied on the second run");
        Equal("sample_EXP (1).mp4", Path.GetFileName(copyPlan.OutputPath), "second export keeps one _EXP and adds (1)");
        await VideoConverter.RunAsync(copyPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(plan.OutputPath) && File.Exists(copyPlan.OutputPath), "both exports exist");

        // 360p cap with explicit H.264 at compression 70: checks the scale filter and CRF mapping.
        var capOptions = new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, 360, 70);
        var capPlan = VideoConverter.CreatePlan(capOptions, probe, source, outputFolder);
        Check(capPlan.VideoScaled && !capPlan.VideoCopied, "360p cap marks the video as scaled");
        Equal("scale=w=-2:h='min(ih,360)'", ArgAfter(capPlan.Arguments, "-vf"), "scale filter caps height");
        Equal("31", ArgAfter(capPlan.Arguments, "-crf"), "H.264 CRF at compression 70");
        await VideoConverter.RunAsync(capPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var capProbe = await VideoConverter.ProbeAsync(ffprobe, capPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal(360, capProbe.VideoHeight ?? -1, "scaled export height");
        Equal("h264", VideoConverter.NormalizeCodec(capProbe.VideoCodec), "scaled export codec");

        // MKV with Auto -> H.264/AAC.
        var mkvPlan = VideoConverter.CreatePlan(auto with { Container = ConversionContainer.Mkv }, probe, source, outputFolder);
        Check(!mkvPlan.VideoCopied && !mkvPlan.AudioCopied, "mpeg4/pcm source is re-encoded to MKV H.264/AAC");
        Equal("sample_EXP.mkv", Path.GetFileName(mkvPlan.OutputPath), "MKV export name");
        await VideoConverter.RunAsync(mkvPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(mkvPlan.OutputPath) && !File.Exists(mkvPlan.TempOutputPath), "exported MKV exists without a .part file");
        var mkvProbe = await VideoConverter.ProbeAsync(ffprobe, mkvPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(mkvProbe.VideoCodec), "MKV video codec");
        Equal("aac", VideoConverter.NormalizeCodec(mkvProbe.AudioCodec), "MKV audio codec");

        // MOV with Auto from mpeg4/pcm -> H.264/AAC.
        var movPlan = VideoConverter.CreatePlan(auto with { Container = ConversionContainer.Mov }, probe, source, outputFolder);
        Equal("sample_EXP.mov", Path.GetFileName(movPlan.OutputPath), "MOV export name");
        await VideoConverter.RunAsync(movPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var movProbe = await VideoConverter.ProbeAsync(ffprobe, movPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("h264", VideoConverter.NormalizeCodec(movProbe.VideoCodec), "MOV video codec");
        Equal("aac", VideoConverter.NormalizeCodec(movProbe.AudioCodec), "MOV audio codec");

        // WebM with VP9 + Opus, then a stream-copy WebM from that result.
        var webmPlan = VideoConverter.CreatePlan(auto with { Container = ConversionContainer.WebM }, probe, source, outputFolder);
        Check(!webmPlan.VideoCopied && !webmPlan.AudioCopied, "mpeg4/pcm source is re-encoded to WebM VP9/Opus");
        await VideoConverter.RunAsync(webmPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        Check(File.Exists(webmPlan.OutputPath) && !File.Exists(webmPlan.TempOutputPath), "exported WebM exists without a .part file");
        var webmProbe = await VideoConverter.ProbeAsync(ffprobe, webmPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("vp9", VideoConverter.NormalizeCodec(webmProbe.VideoCodec), "WebM video codec");
        Equal("opus", VideoConverter.NormalizeCodec(webmProbe.AudioCodec), "WebM audio codec");

        var webmCopyFolder = Path.Combine(dir.Path, "out-copy");
        var webmCopyPlan = VideoConverter.CreatePlan(auto with { Container = ConversionContainer.WebM }, webmProbe, webmPlan.OutputPath, webmCopyFolder);
        Check(webmCopyPlan.VideoCopied && webmCopyPlan.AudioCopied, "VP9/Opus WebM is copied to WebM");
        Equal("sample_EXP.webm", Path.GetFileName(webmCopyPlan.OutputPath), "copied WebM name keeps one _EXP");
        await VideoConverter.RunAsync(webmCopyPlan, ffmpeg, null, CancellationToken.None).ConfigureAwait(false);
        var copyProbe = await VideoConverter.ProbeAsync(ffprobe, webmCopyPlan.OutputPath, CancellationToken.None).ConfigureAwait(false);
        Equal("vp9", VideoConverter.NormalizeCodec(copyProbe.VideoCodec), "copied WebM video codec");
        Equal("opus", VideoConverter.NormalizeCodec(copyProbe.AudioCodec), "copied WebM audio codec");
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

    private static async Task<ProcessResult> RunProcessAsync(string fileName, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("process did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    // =====================================================================
    // ShellIntegration
    // =====================================================================

    private sealed class MemoryRegistryStore : IRegistryStore
    {
        private readonly Dictionary<string, Dictionary<string, string>> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void SetValue(string subKey, string? name, string value)
        {
            if (!_keys.TryGetValue(subKey, out var values))
            {
                values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _keys[subKey] = values;
            }

            values[name ?? ""] = value;
        }

        public string? GetValue(string subKey, string? name) =>
            _keys.TryGetValue(subKey, out var values) && values.TryGetValue(name ?? "", out var value) ? value : null;

        public bool KeyExists(string subKey) => _keys.ContainsKey(subKey);

        public void DeleteTree(string subKey)
        {
            foreach (var key in _keys.Keys.Where(k => string.Equals(k, subKey, StringComparison.OrdinalIgnoreCase) ||
                                                      k.StartsWith(subKey + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _keys.Remove(key);
            }
        }
    }

    private static Task ShellIntegrationChecks()
    {
        using var dir = new TempDir("shell");
        var exe = Path.Combine(dir.Path, "Spektor.exe");
        File.WriteAllText(exe, "x");

        var store = new MemoryRegistryStore();
        var shell = new ShellContextMenu(store);
        Check(!shell.IsInstalled(), "not installed initially");

        shell.Install(exe);
        Check(shell.IsInstalled(), "installed after Install");
        var full = Path.GetFullPath(exe);
        Equal($"\"{full}\" \"%1\"", ShellContextMenu.BuildCommand(full, "%1"), "quoted command for files");
        Equal("\"C:\\Program Files\\Spektor\\Spektor.exe\" \"%1\"", ShellContextMenu.BuildCommand("\"C:\\Program Files\\Spektor\\Spektor.exe\"", "%1"), "command quoting for spaces");

        foreach (var key in ShellContextMenu.VerbSubKeys)
        {
            var isEditor = key.EndsWith(ShellContextMenu.EditorVerbKeyName, StringComparison.Ordinal);
            Equal(isEditor ? ShellContextMenu.EditorVerbLabel : ShellContextMenu.VerbLabel, store.GetValue(key, null), $"label for {key}");
            Equal("Player", store.GetValue(key, "MultiSelectModel"), $"MultiSelectModel for {key}");
            Equal($"\"{full}\",0", store.GetValue(key, "Icon"), $"Icon for {key}");
            Check(store.KeyExists(key + "\\command"), $"command key exists for {key}");
        }

        Equal(4, ShellContextMenu.VerbSubKeys.Count, "four Explorer verbs are installed");
        Equal($"\"{full}\" \"%1\"", store.GetValue(@"*\shell\OpenInSpektor\command", null), "file command");
        Equal($"\"{full}\" \"%1\"", store.GetValue(@"Directory\shell\OpenInSpektor\command", null), "folder command");
        Equal($"\"{full}\" \"%V\"", store.GetValue(@"Directory\Background\shell\OpenInSpektor\command", null), "folder background command");
        Equal($"\"{full}\" --editor \"%1\"", store.GetValue(@"*\shell\OpenInSpektorEditor\command", null), "editor command with --editor");
        Equal("Open with Spektor Editor", store.GetValue(@"*\shell\OpenInSpektorEditor", null), "editor label");
        Check(!ShellContextMenu.VerbSubKeys.Contains(@"Directory\shell\OpenInSpektorEditor"), "editor verb is for files only");
        Check(!ShellContextMenu.VerbSubKeys.Contains(@"Directory\Background\shell\OpenInSpektorEditor"), "editor verb is not on folder backgrounds");
        Equal(store.GetValue(@"*\shell\OpenInSpektor\command", null), shell.InstalledCommand, "InstalledCommand mirrors file command");

        shell.Install(exe);
        Equal("Open in Spektor", store.GetValue(@"*\shell\OpenInSpektor", null), "Install is idempotent");

        // A partial install (one verb missing its command) is not reported as installed.
        store.DeleteTree(@"Directory\Background\shell\OpenInSpektor\command");
        Check(!shell.IsInstalled(), "partial install is not installed");
        shell.Uninstall();
        foreach (var key in ShellContextMenu.VerbSubKeys)
        {
            Check(!store.KeyExists(key) && !store.KeyExists(key + "\\command"), $"partial install cleanup removed {key}");
        }

        shell.Install(exe);
        Check(shell.IsInstalled(), "reinstalled after partial cleanup");
        shell.Uninstall();
        Check(!shell.IsInstalled(), "uninstalled");
        foreach (var key in ShellContextMenu.VerbSubKeys)
        {
            Check(!store.KeyExists(key) && !store.KeyExists(key + "\\command"), $"removed {key}");
        }

        var threw = false;
        try
        {
            shell.Install(Path.Combine(dir.Path, "missing.exe"));
        }
        catch (ShellIntegrationException)
        {
            threw = true;
        }

        Check(threw, "missing exe throws ShellIntegrationException");

        threw = false;
        try
        {
            shell.Install("  ");
        }
        catch (ShellIntegrationException)
        {
            threw = true;
        }

        Check(threw, "blank exe path throws ShellIntegrationException");

        return Task.CompletedTask;
    }

    // =====================================================================
    // SingleInstance protocol
    // =====================================================================

    private static Task SingleInstanceChecks()
    {
        var args = new[] { @"C:\Music\Björk - Jóga.mp3", @"C:\Video Folder\clip \"".mp4", "" };
        var json = SingleInstanceProtocol.Serialize(args);
        var roundTrip = SingleInstanceProtocol.Deserialize(json);
        Equal(args.Length, roundTrip.Length, "argument count round-trip");
        for (var i = 0; i < args.Length; i++)
        {
            Equal(args[i], roundTrip[i], $"argument {i} round-trip");
        }

        Equal(0, SingleInstanceProtocol.Deserialize(null).Length, "null payload is empty");
        Equal(0, SingleInstanceProtocol.Deserialize("").Length, "empty payload is empty");
        Equal(0, SingleInstanceProtocol.Deserialize("not json").Length, "garbage payload is empty");
        Equal("[]", SingleInstanceProtocol.Serialize(null), "null args serialize to empty array");

        Check(SingleInstanceProtocol.MutexName.StartsWith(@"Local\Spektor.SingleInstance.", StringComparison.Ordinal), "mutex name prefix");
        Check(SingleInstanceProtocol.PipeName.StartsWith("Spektor.Activation.", StringComparison.Ordinal), "pipe name prefix");
        var again = SingleInstanceProtocol.MutexName;
        Equal(again, SingleInstanceProtocol.MutexName, "names are stable within a process");

        return Task.CompletedTask;
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private sealed class TempDir : IDisposable
    {
        public TempDir(string name)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "spektor-checks-" + name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

internal sealed class FakePlaybackEngine : IPlaybackEngine
{
    public MpvLaunchConfig Config { get; set; } = new();
    public bool HasActiveMedia { get; set; }
    public bool IsPipeFallbackActive { get; set; }
    public bool IsPlayerConnected { get; set; } = true;

    public event EventHandler<MpvPropertyEventArgs>? PropertyChanged;
    public event EventHandler<MpvFileLoadedEventArgs>? FileLoaded;
    public event EventHandler<MpvPlaybackEndedEventArgs>? PlaybackEnded;
    public event EventHandler<string>? Notice;
    public event EventHandler<string>? FatalSessionError;

    public List<string> LoadedPrimaries { get; } = new();
    public List<int?> SubtitleTrackCalls { get; } = new();
    public List<string> AddedSubs { get; } = new();
    public List<bool> FrameStepCalls { get; } = new();
    public List<int?> VideoScaleCalls { get; } = new();
    public Exception? LoadException { get; set; }
    public int StopCount { get; private set; }
    public int SubReloads { get; private set; }
    public int UpdateConfigCalls { get; private set; }
    public double? LastVolume { get; private set; }
    public bool? LastMute { get; private set; }
    public bool? LastPaused { get; private set; }
    public double? LastSpeed { get; private set; }
    public double? LastSeekAbs { get; private set; }
    public double? LastSeekRel { get; private set; }
    public int? LastAudioTrack { get; private set; }
    public double? LastSubDelay { get; private set; }
    public double? LastAudioDelay { get; private set; }
    public double? LastSeekExact { get; private set; }
    public string? LastVideoCrop { get; private set; }
    public string? LastVideoFilter { get; private set; }
    public string? LastHwdec { get; private set; }
    public string? LastAudioFilter { get; private set; }
    public bool? LastSubVisibility { get; private set; }
    public double? LastAbLoopA { get; private set; }
    public double? LastAbLoopB { get; private set; }
    public List<(double? A, double? B)> AbLoopCalls { get; } = new();
    public double? TimePosValue { get; set; }
    public List<string> ScreenshotPaths { get; } = new();
    public int BufferLimitCalls { get; private set; }
    public bool Disposed { get; private set; }

    public void UpdateConfig(MpvLaunchConfig config)
    {
        Config = config;
        UpdateConfigCalls++;
    }

    public Task EnsureStandardSessionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StartPipeFallbackAsync(string url, PlaybackHeaders headers, VideoQuality quality, bool playlistMode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IsPipeFallbackActive = true;
        HasActiveMedia = true;
        LoadedPrimaries.Add(url);
        return Task.CompletedTask;
    }

    public Task LoadAsync(string primaryUrl, string? secondaryAudioUrl, PlaybackHeaders headers, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (LoadException is not null)
        {
            return Task.FromException(LoadException);
        }

        HasActiveMedia = true;
        LoadedPrimaries.Add(primaryUrl);
        return Task.CompletedTask;
    }

    public Task SubAddAsync(string filePath)
    {
        AddedSubs.Add(filePath);
        return Task.CompletedTask;
    }

    public Task SubReloadAsync()
    {
        SubReloads++;
        return Task.CompletedTask;
    }

    public Task AddExternalAudioAsync(string source, PlaybackHeaders headers) => Task.CompletedTask;

    public Task SetSubtitleTrackAsync(int? trackId)
    {
        SubtitleTrackCalls.Add(trackId);
        return Task.CompletedTask;
    }

    public Task SetAudioTrackAsync(int trackId)
    {
        LastAudioTrack = trackId;
        return Task.CompletedTask;
    }

    public Task SetSubDelayAsync(double seconds)
    {
        LastSubDelay = seconds;
        return Task.CompletedTask;
    }

    public Task SetAudioDelayAsync(double seconds)
    {
        LastAudioDelay = seconds;
        return Task.CompletedTask;
    }

    public Task CyclePauseAsync() => Task.CompletedTask;

    public Task CycleMuteAsync() => Task.CompletedTask;

    public Task SetMuteAsync(bool muted)
    {
        LastMute = muted;
        return Task.CompletedTask;
    }

    public Task SetPauseAsync(bool paused)
    {
        LastPaused = paused;
        return Task.CompletedTask;
    }

    public Task RecycleIdleStandardSessionAsync() => Task.CompletedTask;

    public Task SetVolumeAsync(double volume)
    {
        LastVolume = volume;
        return Task.CompletedTask;
    }

    public Task SetSpeedAsync(double speed)
    {
        LastSpeed = speed;
        return Task.CompletedTask;
    }

    public int? LastFrameRate { get; private set; }

    public Task SetFrameRatePreviewAsync(int? framesPerSecond)
    {
        LastFrameRate = framesPerSecond;
        return Task.CompletedTask;
    }

    public bool? LastPlaybackFilterSuspended { get; private set; }

    public Task SetPlaybackFilterSuspendedAsync(bool suspended)
    {
        LastPlaybackFilterSuspended = suspended;
        return Task.CompletedTask;
    }

    public Task SeekRelativeAsync(double seconds)
    {
        LastSeekRel = seconds;
        return Task.CompletedTask;
    }

    public Task SeekAbsoluteAsync(double seconds)
    {
        LastSeekAbs = seconds;
        return Task.CompletedTask;
    }

    public Task StepFrameAsync(bool forward)
    {
        FrameStepCalls.Add(forward);
        return Task.CompletedTask;
    }

    public Task SetVideoScaleAsync(int? maxHeight)
    {
        VideoScaleCalls.Add(maxHeight);
        return Task.CompletedTask;
    }

    public Task SeekExactAsync(double seconds)
    {
        LastSeekExact = seconds;
        return Task.CompletedTask;
    }

    public Task<double?> GetTimePosAsync() => Task.FromResult(TimePosValue);

    public Task SetVideoCropAsync(string? crop)
    {
        LastVideoCrop = crop;
        return Task.CompletedTask;
    }

    public Task SetVideoFilterAsync(string? vf)
    {
        LastVideoFilter = vf;
        return Task.CompletedTask;
    }

    public Task SetHwdecAsync(string value)
    {
        LastHwdec = value;
        return Task.CompletedTask;
    }

    public Task SetAudioFilterAsync(string? af)
    {
        LastAudioFilter = af;
        return Task.CompletedTask;
    }

    public Task SetSubVisibilityAsync(bool visible)
    {
        LastSubVisibility = visible;
        return Task.CompletedTask;
    }

    public Task SetAbLoopAsync(double? a, double? b)
    {
        LastAbLoopA = a;
        LastAbLoopB = b;
        AbLoopCalls.Add((a, b));
        return Task.CompletedTask;
    }

    public Task ScreenshotAsync(string filePath)
    {
        ScreenshotPaths.Add(filePath);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        StopCount++;
        HasActiveMedia = false;
        return Task.CompletedTask;
    }

    public Task<bool> ApplyBufferLimitsAsync(int forwardMb, int backMb)
    {
        BufferLimitCalls++;
        return Task.FromResult(true);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    public void RaiseProperty(string name, string json)
    {
        using var document = JsonDocument.Parse(json);
        PropertyChanged?.Invoke(this, new MpvPropertyEventArgs(name, document.RootElement.Clone()));
    }

    public void RaiseFileLoaded(bool isPipeFallback = false)
    {
        FileLoaded?.Invoke(this, new MpvFileLoadedEventArgs(isPipeFallback));
    }

    public void RaisePlaybackEnded(string? mappedError = null, string reason = "eof", bool isPipeFallback = false)
    {
        PlaybackEnded?.Invoke(this, new MpvPlaybackEndedEventArgs(reason, null, mappedError, isPipeFallback));
    }

    public void RaiseFatal(string message)
    {
        FatalSessionError?.Invoke(this, message);
    }

    public void RaiseNotice(string message)
    {
        Notice?.Invoke(this, message);
    }
}
