using System.IO;
using System.Text.Json;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    // Playback core workstream checks: editor hold, exact seek, A-B loop, chapters, resume,
    // per-title memory, repeat/shuffle, next/previous, audio filters, subtitle active path and
    // delay rounding, queue modes, preview source, screenshots, .m3u intake, yt-dlp chapters.
    private static async Task PlaybackExtraChecks()
    {
        await PlaybackEditorHoldChecks();
        await PlaybackExactSeekChecks();
        await PlaybackLoopChecks();
        await PlaybackChapterChecks();
        await PlaybackResumeChecks();
        await PlaybackRepeatShuffleChecks();
        await PlaybackAudioAndVolumeChecks();
        await PlaybackSubtitleFileChecks();
        await PlaybackScreenshotAndPreviewChecks();
        await PlaybackIntakeChecks();
    }

    private static async Task<PlaybackSession> NewStoreSessionAsync(FakePlaybackEngine engine, AppSettings settings, TitleStateService store)
    {
        var settingsService = new SettingsService();
        var session = new PlaybackSession(
            engine,
            settingsService,
            new YtDlpService(),
            new BuiltInSubtitleService(),
            new OpenSubtitlesService(settingsService),
            new LocalSpeechService(),
            store);
        await session.ApplySettingsAsync(settings, new BinaryResolution(null, null, Path.Combine(Path.GetTempPath(), "spektor-checks-bin")));
        return session;
    }

    private static string JsonQuoted(string value) => JsonSerializer.Serialize(value);

    private static async Task PlaybackEditorHoldChecks()
    {
        using var dir = new TempDir("pb-hold");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");

        var store = TitleStateService.CreateInMemory();
        var engine = new FakePlaybackEngine();
        await using var session = await NewStoreSessionAsync(engine, QuietSettings(), store);
        var ended = new List<PlaybackEndedEventArgs>();
        session.PlaybackEnded += (_, e) => ended.Add(e);

        await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "100");
        engine.RaiseProperty("time-pos", "30");

        await session.SetEditorHoldAsync(true);
        Check(session.EditorHold && session.SuppressQueueAdvance, "editor hold locks the session and queue advance");
        Equal(false, engine.LastSubVisibility, "editor hold hides subtitles in mpv");
        Equal(30d, store.Find(a, true)?.ResumeSeconds ?? -1, "entering the editor saves the current position");

        // While the editor holds the session, normal progress must not write resume, recent or prefs.
        engine.RaiseProperty("time-pos", "42");
        engine.RaiseProperty("pause", "true");
        await session.SetSpeedAsync(1.5);
        await session.FlushStateAsync();
        Equal(30d, store.Find(a, true)?.ResumeSeconds ?? -1, "editor hold freezes resume saving");

        // End of media in the editor holds the frame on the same item: no queue advance and no repeat.
        session.ApplyQueueMode(RepeatMode.All, false);
        var loadsBeforeEnd = engine.LoadedPrimaries.Count;
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded && session.IsPaused, "editor hold keeps the last frame");
        Equal(0, session.QueueIndex, "editor hold does not advance the queue");
        Equal(loadsBeforeEnd, engine.LoadedPrimaries.Count, "editor hold does not load the next item");
        Check(ended.Count == 1 && ended[0].IsReplayAvailable && !ended[0].IsError, "editor hold raises a replayable end event");
        Equal(30d, store.Find(a, true)?.ResumeSeconds ?? -1, "editor end does not rewrite the saved resume");
        session.ApplyQueueMode(RepeatMode.Off, false);

        // Preview loop drives mpv only and never touches the player A-B loop state.
        await session.SetPreviewLoopAsync(5, 9);
        Check(engine.LastAbLoopA == 5 && engine.LastAbLoopB == 9, "preview loop uses mpv ab-loop");
        Check(session.LoopA is null && session.LoopB is null, "preview loop leaves player loop state alone");

        await session.SetEditorHoldAsync(false);
        Check(!session.EditorHold && !session.SuppressQueueAdvance, "leaving the editor releases the hold");
        Equal(true, engine.LastSubVisibility, "leaving the editor shows subtitles again");
    }

    private static async Task PlaybackExactSeekChecks()
    {
        using var dir = new TempDir("pb-seek");
        var a = Path.Combine(dir.Path, "a.mp4");
        File.WriteAllText(a, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "100");

        engine.TimePosValue = 33.333;
        var exact = await session.GetExactPositionAsync();
        Check(Math.Abs(exact - 33.333) < 0.0001, "exact position comes from the engine");
        engine.TimePosValue = null;
        engine.RaiseProperty("time-pos", "15");
        Equal(15d, await session.GetExactPositionAsync(), "exact position falls back to the polled position");

        await session.SeekExactAsync(12.345);
        Equal(12.345, engine.LastSeekExact ?? -1, "exact seek sends the exact time");
        Equal(12.345, session.Position, "exact seek updates the position");
        await session.SeekExactAsync(500);
        Equal(100d, engine.LastSeekExact ?? -1, "exact seek clamps to the duration");

        await session.SetPausedAsync(true);
        Check(session.IsPaused && engine.LastPaused == true, "SetPausedAsync pauses");
        await session.SetPausedAsync(false);
        Check(!session.IsPaused && engine.LastPaused == false, "SetPausedAsync unpauses");

        await session.RestartFromBeginningAsync();
        Equal(0d, engine.LastSeekExact ?? -1, "Home restarts from the exact beginning");

        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(60);
        Check(session.IsEnded, "end before restart check");
        await session.RestartFromBeginningAsync();
        await Task.Delay(40);
        Check(!session.IsEnded && !session.IsPaused, "Home at the end replays the item");
        Equal(0d, engine.LastSeekAbs ?? -1, "replay at the end seeks to zero");
    }

    private static async Task PlaybackLoopChecks()
    {
        using var dir = new TempDir("pb-loop");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var notices = new List<string>();
        session.Notice += (_, e) => notices.Add(e.Message);

        await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "100");

        engine.TimePosValue = 20;
        await session.SetLoopBAsync();
        Check(session.LoopB is null && notices.Last() == "Set A first (A).", "B needs A first");

        engine.TimePosValue = 10;
        await session.SetLoopAAsync();
        Check(session.LoopA == 10 && session.LoopB is null, "A is stored from the exact position");
        Equal("A set at 00:10.0", notices.Last(), "A notice text");
        Check(engine.LastAbLoopA == 10 && engine.LastAbLoopB is null, "A is sent to mpv");

        engine.TimePosValue = 20;
        await session.SetLoopBAsync();
        Check(session.LoopB == 20 && engine.LastAbLoopB == 20, "B is stored and sent to mpv");
        Equal("A–B loop: 00:10.0 – 00:20.0 (X clears)", notices.Last(), "B notice text");

        engine.TimePosValue = 5;
        await session.SetLoopBAsync();
        Check(session.LoopB == 20 && notices.Last() == "B must be after A.", "B before A is rejected");

        engine.TimePosValue = 25;
        await session.SetLoopAAsync();
        Check(session.LoopA == 25 && session.LoopB is null, "moving A past B clears B");
        Equal("A set at 00:25.0. B was cleared because it is before A.", notices.Last(), "A clears B notice");
        Check(engine.LastAbLoopB is null, "clearing B is sent to mpv");

        await session.ClearLoopAsync();
        Check(session.LoopA is null && session.LoopB is null && notices.Last() == "A–B loop cleared.", "clear loop state and notice");
        Check(engine.LastAbLoopA is null && engine.LastAbLoopB is null, "clear loop is sent to mpv");

        await session.SetLoopAAsync();
        Check(session.LoopA == 25, "A can be set again after clearing");
        await session.ClearLoopAsync();
        var noticesBeforeClearNone = notices.Count;
        await session.ClearLoopAsync();
        Equal(noticesBeforeClearNone, notices.Count, "clearing an empty loop does nothing");

        await session.RestoreLoopAsync(4, 8);
        Check(session.LoopA == 4 && session.LoopB == 8 && engine.LastAbLoopA == 4 && engine.LastAbLoopB == 8, "restore loop sets state and mpv");
        await session.LoadAsync(new[] { b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        Check(session.LoopA is null && session.LoopB is null, "a new load clears the A-B loop");
    }

    private static async Task PlaybackChapterChecks()
    {
        using var dir = new TempDir("pb-chapters");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var notices = new List<string>();
        session.Notice += (_, e) => notices.Add(e.Message);
        var chapterEvents = 0;
        session.StateChanged += (_, e) =>
        {
            if ((e.Changes & PlaybackStateChange.Chapters) != 0)
            {
                chapterEvents++;
            }
        };

        await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "100");

        engine.RaiseProperty("chapter-list", "[{\"title\":\"Intro\",\"time\":0},{\"title\":\"Part 2\",\"time\":30},{\"time\":60}]");
        Equal(3, session.Chapters.Count, "mpv chapter-list fills Chapters");
        Equal("Intro", session.Chapters[0].Title, "chapter title");
        Equal(30d, session.Chapters[1].StartSeconds, "chapter start");
        Equal(30d, session.Chapters[0].EndSeconds ?? -1, "chapter end comes from the next chapter");
        Check(chapterEvents > 0, "chapter list raises the Chapters flag");

        engine.RaiseProperty("time-pos", "10");
        Check(await session.NextChapterAsync(), "next chapter exists");
        Equal(30d, session.Position, "next chapter seeks to its start");
        Equal(30d, engine.LastSeekExact ?? -1, "next chapter uses exact seek");
        Equal("Chapter: Part 2", notices.Last(), "next chapter notice");
        Check(await session.NextChapterAsync(), "second next chapter");
        Equal(60d, session.Position, "unnamed chapter seeks");
        Equal("Chapter: Chapter 3", notices.Last(), "unnamed chapter label");
        Check(!await session.NextChapterAsync(), "no chapter after the last one");

        engine.RaiseProperty("time-pos", "60");
        Check(await session.PreviousChapterAsync(), "previous chapter exists");
        Equal(30d, session.Position, "previous chapter seeks to its start");
        Equal("Chapter: Part 2", notices.Last(), "previous chapter notice");

        engine.RaiseProperty("time-pos", "5");
        Check(await session.PreviousChapterAsync(), "previous near the first chapter jumps to that chapter");
        Equal(0d, session.Position, "previous at the first chapter seeks to its start");
        Equal("Chapter: Intro", notices.Last(), "previous chapter notice at the first chapter");

        engine.RaiseProperty("time-pos", "0.5");
        Check(await session.PreviousChapterAsync(), "previous before the first chapter seeks to the start");
        Equal(0d, session.Position, "previous before the first chapter seeks to 0");
        Equal("Start of video", notices.Last(), "start notice");

        await session.LoadAsync(new[] { b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("chapter-list", "[]");
        Equal(0, session.Chapters.Count, "new media clears chapters");
        Check(!await session.NextChapterAsync() && !await session.PreviousChapterAsync(), "no chapters means no chapter jumps");

        var parsed = YtDlpService.ParseJson(
            "{\"title\":\"T\",\"webpage_url\":\"https://example.com/w\",\"formats\":[{\"format_id\":\"1\",\"url\":\"https://cdn.example/x.mp4\",\"vcodec\":\"h264\",\"acodec\":\"aac\"}],\"chapters\":[{\"title\":\"B\",\"start_time\":30,\"end_time\":40},{\"title\":\"A\",\"start_time\":0,\"end_time\":10},{\"title\":\"bad\",\"start_time\":-5}]}",
            "https://example.com/w");
        Check(parsed.Media is not null && parsed.Media.Chapters.Count == 2, "yt-dlp chapters parsed and invalid entries skipped");
        Equal("A", parsed.Media!.Chapters[0].Title, "yt-dlp chapters sorted by start");
        Equal(30d, parsed.Media.Chapters[1].StartSeconds, "yt-dlp chapter start");
        Equal(40d, parsed.Media.Chapters[1].EndSeconds ?? -1, "yt-dlp chapter end");
    }

    private static async Task PlaybackResumeChecks()
    {
        using var dir = new TempDir("pb-resume");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");
        var statePath = Path.Combine(dir.Path, "state.json");

        // Save resume on pause and flush to disk.
        var store = new TitleStateService(statePath);
        await store.LoadAsync();
        var engine = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine, QuietSettings(), store))
        {
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine.RaiseFileLoaded();
            await Task.Delay(40);
            engine.RaiseProperty("duration", "100");
            engine.RaiseProperty("time-pos", "30");
            engine.RaiseProperty("pause", "true");
            Equal(30d, store.Find(a, true)?.ResumeSeconds ?? -1, "pause saves the resume position");
            Check(store.GetRecent().Any(e => string.Equals(e.Location, a, StringComparison.OrdinalIgnoreCase)), "playing records a recent item");
            await session.FlushStateAsync();
            Check(File.Exists(statePath), "FlushStateAsync writes state.json");
        }

        // A new session resumes the saved position and shows the notice once.
        var reloaded = new TitleStateService(statePath);
        await reloaded.LoadAsync();
        Equal(30d, TitleStateService.ResumableSeconds(reloaded.Find(a, true)) ?? -1, "saved resume survives a reload from disk");
        var engine2 = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine2, QuietSettings(), reloaded))
        {
            var notices = new List<string>();
            session.Notice += (_, e) => notices.Add(e.Message);
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine2.RaiseFileLoaded();
            await Task.Delay(40);
            Equal(30d, session.Position, "resume position is held until the duration arrives");
            engine2.RaiseProperty("duration", "100");
            await Task.Delay(30);
            Equal(30d, engine2.LastSeekAbs ?? -1, "resume seeks to the saved position");
            Check(
                notices.Any(n => n.StartsWith("Resumed at 00:30. Press Home to start over.", StringComparison.Ordinal)),
                "resume notice text");

            await session.RestartFromBeginningAsync();
            Equal(0d, session.Position, "Home seeks to zero");
        }

        // Editor hold suppresses resume for the next load (picker / Explorer launch).
        var engine3 = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine3, QuietSettings(), reloaded))
        {
            await session.SetEditorHoldAsync(true);
            await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine3.RaiseFileLoaded();
            await Task.Delay(40);
            engine3.RaiseProperty("duration", "100");
            await Task.Delay(20);
            Equal(0d, session.Position, "editor launch starts at 0, not at the saved resume");
            Check(engine3.LastSeekAbs is null, "editor launch does not seek to the saved resume");
            await session.SetEditorHoldAsync(false);
        }

        // RememberPlaybackState = false: no resume, no prefs, no writes.
        var offSettings = QuietSettings();
        offSettings.RememberPlaybackState = false;
        var offStore = TitleStateService.CreateInMemory();
        offStore.RecordStart(a, true, "a", null, 100);
        offStore.SaveResume(a, true, 40, 100);
        offStore.SavePrefs(a, true, null, null, null, null, null, null, false, 1.5, 220);
        var engine4 = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine4, offSettings, offStore))
        {
            await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine4.RaiseFileLoaded();
            await Task.Delay(40);
            Equal(0d, session.Position, "no resume when remembering is off");
            Equal(1.0, session.Speed, "no stored speed when remembering is off");
            Equal(100d, session.Volume, "no stored volume when remembering is off");
            engine4.RaiseProperty("duration", "100");
            engine4.RaiseProperty("time-pos", "50");
            engine4.RaiseProperty("pause", "true");
            Equal(40d, offStore.Find(a, true)?.ResumeSeconds ?? -1, "no resume writes when remembering is off");
        }

        // Thresholds of the saved position.
        Check(TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 4, DurationSeconds = 100 }) is null, "resume in the first 5 s is ignored");
        Check(TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 96, DurationSeconds = 100 }) is null, "resume near the end is ignored");
        Equal(96d, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 96 }) ?? -1, "unknown duration accepts a late resume");

        // Per-title memory: volume, speed, audio track by id, saving user changes.
        var prefStore = TitleStateService.CreateInMemory();
        prefStore.SavePrefs(a, true, 7, "English", "eng", null, null, null, false, 1.5, 220);
        prefStore.SavePrefs(b, true, 99, "Director", "eng", null, null, null, false, null, null);
        var engine5 = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine5, QuietSettings(), prefStore))
        {
            await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine5.RaiseFileLoaded();
            await Task.Delay(40);
            Equal(1.5, session.Speed, "stored speed applies at load");
            Equal(220d, session.Volume, "stored volume applies at load");
            Equal(1.5, engine5.LastSpeed ?? -1, "stored speed reaches mpv");
            Equal(220d, engine5.LastVolume ?? -1, "stored volume reaches mpv");
            engine5.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"audio\",\"lang\":\"jpn\",\"selected\":true},{\"id\":7,\"type\":\"audio\",\"title\":\"English\",\"lang\":\"eng\",\"selected\":false},{\"id\":2,\"type\":\"sub\",\"lang\":\"eng\",\"selected\":false}]");
            Equal(7, session.SelectedAid ?? -1, "stored audio track applies by id");
            Equal(7, engine5.LastAudioTrack ?? -1, "stored audio track reaches mpv");

            await session.SelectAudioTrackAsync(1);
            Equal(1, prefStore.Find(a, true)?.AudioTrackId ?? -1, "audio track change saves per-title");
            await session.SelectSubtitleTrackAsync(2);
            Equal(2, prefStore.Find(a, true)?.SubtitleTrackId ?? -1, "subtitle track change saves per-title");
            await session.SetSpeedAsync(2.0);
            Equal(2.0, prefStore.Find(a, true)?.Speed ?? -1, "speed change saves per-title");
            await session.SetVolumeAsync(300);
            Equal(300d, prefStore.Find(a, true)?.Volume ?? -1, "volume change saves per-title");
            await session.TurnSubtitlesOffAsync();
            Check(prefStore.Find(a, true)?.SubtitlesOff == true, "subtitles off is saved per-title");
        }

        // A title with a missing stored id matches the audio track by title + language.
        var engine6 = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine6, QuietSettings(), prefStore))
        {
            await session.LoadAsync(new[] { b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine6.RaiseFileLoaded();
            await Task.Delay(40);
            engine6.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"audio\",\"lang\":\"jpn\",\"selected\":true},{\"id\":5,\"type\":\"audio\",\"title\":\"Director\",\"lang\":\"eng\",\"selected\":false}]");
            Equal(5, session.SelectedAid ?? -1, "stored audio track falls back to title and language");
            Equal(5, engine6.LastAudioTrack ?? -1, "fallback audio track reaches mpv");
        }
    }

    private static async Task PlaybackRepeatShuffleChecks()
    {
        using var dir = new TempDir("pb-repeat");
        var a = Path.Combine(dir.Path, "a.mp4");
        var b = Path.Combine(dir.Path, "b.mp4");
        var c = Path.Combine(dir.Path, "c.mp4");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");
        File.WriteAllText(c, "x");

        // Repeat mode cycles and raises QueueModeChanged.
        var engine = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engine, QuietSettings()))
        {
            var modeEvents = 0;
            session.QueueModeChanged += (_, _) => modeEvents++;
            session.CycleRepeatMode();
            Equal(RepeatMode.All, session.RepeatMode, "repeat cycle Off -> All");
            session.CycleRepeatMode();
            Equal(RepeatMode.One, session.RepeatMode, "repeat cycle All -> One");
            session.CycleRepeatMode();
            Equal(RepeatMode.Off, session.RepeatMode, "repeat cycle One -> Off");
            Equal(3, modeEvents, "repeat cycle raises QueueModeChanged");
            session.ApplyQueueMode(RepeatMode.All, true);
            Check(session.RepeatMode == RepeatMode.All && session.Shuffle, "ApplyQueueMode sets both");
            Equal(4, modeEvents, "ApplyQueueMode raises once when changed");
            session.ApplyQueueMode(RepeatMode.All, true);
            Equal(4, modeEvents, "ApplyQueueMode stays silent when unchanged");
            session.ToggleShuffle();
            Check(!session.Shuffle, "ToggleShuffle flips shuffle");
            Equal(5, modeEvents, "ToggleShuffle raises QueueModeChanged");
        }

        // Repeat One restarts the same item at 0 without advancing.
        var engineR1 = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engineR1, QuietSettings()))
        {
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineR1.RaiseFileLoaded();
            await Task.Delay(40);
            engineR1.RaiseProperty("duration", "100");
            engineR1.RaiseProperty("time-pos", "50");
            session.ApplyQueueMode(RepeatMode.One, false);
            var loads = engineR1.LoadedPrimaries.Count;
            engineR1.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(loads, engineR1.LoadedPrimaries.Count, "Repeat One does not reload the item");
            Equal(0, session.QueueIndex, "Repeat One stays on the same row");
            Check(!session.IsEnded && !session.IsPaused, "Repeat One restarts playback");
            Equal(0d, engineR1.LastSeekAbs ?? -1, "Repeat One seeks to zero");
            Equal(false, engineR1.LastPaused, "Repeat One unpauses");

            // Without an open mpv session Repeat One reloads the same row at 0.
            engineR1.HasActiveMedia = false;
            engineR1.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(loads + 1, engineR1.LoadedPrimaries.Count, "Repeat One reloads when media is closed");
            Equal(a, engineR1.LoadedPrimaries.Last(), "Repeat One reloads the same item");
            Equal(0, session.QueueIndex, "Repeat One reload keeps the row");
            engineR1.RaiseFileLoaded();
            await Task.Delay(40);
            Equal(0d, session.Position, "Repeat One reload starts at 0");
        }

        // Repeat All advances, wraps to the first item at 0, and the wrap suppresses a saved resume.
        var wrapStore = TitleStateService.CreateInMemory();
        wrapStore.SaveResume(a, true, 25, 100);
        var engineRA = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engineRA, QuietSettings(), wrapStore))
        {
            await session.LoadAsync(new[] { a, b }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineRA.RaiseFileLoaded();
            await Task.Delay(40);
            engineRA.RaiseProperty("duration", "100");
            await Task.Delay(30);
            Equal(25d, session.Position, "manual open applies a saved resume");
            session.ApplyQueueMode(RepeatMode.All, false);
            await session.PlayQueueIndexAsync(1);
            engineRA.RaiseFileLoaded();
            await Task.Delay(40);
            engineRA.RaiseProperty("duration", "100");
            Equal(25d, wrapStore.Find(a, true)?.ResumeSeconds ?? -1, "switching rows saves the first item's resume");
            engineRA.RaisePlaybackEnded();
            await Task.Delay(80);
            Equal(0, session.QueueIndex, "Repeat All wraps to the first row");
            Equal(a, engineRA.LoadedPrimaries.Last(), "Repeat All wrap reloads the first item");
            var seeksBeforeWrapFileLoaded = engineRA.LastSeekAbs;
            engineRA.RaiseFileLoaded();
            await Task.Delay(40);
            engineRA.RaiseProperty("duration", "100");
            await Task.Delay(30);
            Equal(0d, session.Position, "Repeat All wrap starts at 0 even with a saved resume");
            Equal(seeksBeforeWrapFileLoaded, engineRA.LastSeekAbs, "Repeat All wrap does not seek to the saved resume");
        }

        // Manual Next/Previous use queue order, wrap only under Repeat All, and apply saved resume.
        var navStore = TitleStateService.CreateInMemory();
        navStore.SaveResume(a, true, 25, 100);
        var engineNav = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engineNav, QuietSettings(), navStore))
        {
            await session.LoadAsync(new[] { a, b, c }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            engineNav.RaiseProperty("duration", "100");
            await Task.Delay(30);

            await session.PlayNextAsync();
            Equal(1, session.QueueIndex, "Next moves to the next queue row");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            await session.PlayNextAsync();
            Equal(2, session.QueueIndex, "Next moves to the last row");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            var loadsAtEnd = engineNav.LoadedPrimaries.Count;
            await session.PlayNextAsync();
            Equal(2, session.QueueIndex, "Next at the end does nothing when Repeat is off");
            Equal(loadsAtEnd, engineNav.LoadedPrimaries.Count, "Next at the end loads nothing");
            await session.PlayPreviousAsync();
            Equal(1, session.QueueIndex, "Previous moves back one row");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            await session.PlayPreviousAsync();
            Equal(0, session.QueueIndex, "Previous moves to the first row");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            var loadsAtStart = engineNav.LoadedPrimaries.Count;
            await session.PlayPreviousAsync();
            Equal(0, session.QueueIndex, "Previous at the first row does nothing when Repeat is off");
            Equal(loadsAtStart, engineNav.LoadedPrimaries.Count, "Previous at the start loads nothing");

            session.ApplyQueueMode(RepeatMode.All, false);
            await session.PlayPreviousAsync();
            Equal(2, session.QueueIndex, "Previous at the first row wraps under Repeat All");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            await session.PlayNextAsync();
            Equal(0, session.QueueIndex, "Next at the last row wraps under Repeat All");
            engineNav.RaiseFileLoaded();
            await Task.Delay(40);
            Equal(25d, session.Position, "manual wrap applies the saved resume");
        }

        // Shuffle avoids repeats inside a cycle, ends with Repeat off, and keeps going with Repeat All.
        var engineSh = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engineSh, QuietSettings()))
        {
            await session.LoadAsync(new[] { a, b, c }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineSh.RaiseFileLoaded();
            await Task.Delay(40);
            session.ToggleShuffle();
            Check(session.Shuffle, "shuffle toggle on");
            var visited = new List<int> { session.QueueIndex };
            for (var i = 0; i < 2; i++)
            {
                engineSh.RaisePlaybackEnded();
                await Task.Delay(80);
                engineSh.RaiseFileLoaded();
                await Task.Delay(30);
                visited.Add(session.QueueIndex);
            }

            Equal(3, visited.Distinct().Count(), "shuffle visits every item once per cycle");
            Check(visited[1] != 0 && visited[2] != 0 && visited[2] != visited[1], "shuffle avoids repeats inside a cycle");
            var loadsBefore = engineSh.LoadedPrimaries.Count;
            engineSh.RaisePlaybackEnded();
            await Task.Delay(80);
            Check(session.IsEnded && engineSh.LoadedPrimaries.Count == loadsBefore, "shuffle ends after the last item when Repeat is off");

            session.ApplyQueueMode(RepeatMode.All, true);
            await session.LoadAsync(new[] { a, b, c }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engineSh.RaiseFileLoaded();
            await Task.Delay(40);
            var previous = session.QueueIndex;
            var sequence = new List<int> { previous };
            for (var i = 0; i < 6; i++)
            {
                engineSh.RaisePlaybackEnded();
                await Task.Delay(80);
                engineSh.RaiseFileLoaded();
                await Task.Delay(20);
                Check(session.QueueIndex != previous, "shuffle repeat never plays the same row twice in a row");
                previous = session.QueueIndex;
                sequence.Add(previous);
            }

            Equal(3, sequence.Distinct().Count(), "shuffle repeat visits all rows");
            Check(sequence.Count(i => i == 0) >= 2, "shuffle repeat wraps around the queue");
        }
    }

    private static async Task PlaybackAudioAndVolumeChecks()
    {
        using var dir = new TempDir("pb-audio");
        var a = Path.Combine(dir.Path, "a.mp4");
        File.WriteAllText(a, "x");

        var settings = QuietSettings();
        settings.AudioEqPreset = "BassBoost";
        settings.AudioNormalize = true;
        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, settings);
        var chain = AudioFilters.BuildChain(AudioEqPreset.BassBoost, true);
        Equal(chain, engine.LastAudioFilter ?? "", "settings apply the EQ chain at startup");
        Check(
            chain.Contains("equalizer=f=80:t=o:w=2:g=6", StringComparison.Ordinal) &&
            chain.Contains("dynaudnorm=f=200:g=15:p=0.9:m=10", StringComparison.Ordinal) &&
            chain.EndsWith("alimiter=limit=0.95]", StringComparison.Ordinal),
            "EQ chain contents");

        await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        Equal(chain, engine.LastAudioFilter ?? "", "audio chain is re-applied after a load");

        await session.SetAudioEqAsync("Voice");
        Equal(AudioFilters.BuildChain(AudioEqPreset.Voice, true), engine.LastAudioFilter ?? "", "SetAudioEqAsync applies the preset with normalization");
        await session.SetAudioNormalizeAsync(false);
        Equal(AudioFilters.BuildChain(AudioEqPreset.Voice, false), engine.LastAudioFilter ?? "", "SetAudioNormalizeAsync applies");
        Equal("", AudioFilters.BuildChain(AudioEqPreset.Off, false), "off without normalize is an empty chain");

        await session.SetVolumeAsync(250);
        Equal(250d, session.Volume, "volume boost above 150");
        Equal(250d, engine.LastVolume ?? -1, "boost reaches mpv");
        await session.SetVolumeAsync(999);
        Equal(300d, session.Volume, "volume caps at 300");
        engine.RaiseProperty("volume", "280");
        Equal(280d, session.Volume, "volume property accepts boost values");
        engine.RaiseProperty("volume", "999");
        Equal(300d, session.Volume, "volume property clamps at 300");
    }

    private static async Task PlaybackSubtitleFileChecks()
    {
        using var dir = new TempDir("pb-subs");
        var a = Path.Combine(dir.Path, "a.mp4");
        var sub = Path.Combine(dir.Path, "movie.srt");
        File.WriteAllText(a, "x");
        File.WriteAllText(sub, "1\r\n00:00:01,000 --> 00:00:02,000\r\nHello\r\n\r\n");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "100");

        var subtitleFileEvents = 0;
        session.StateChanged += (_, e) =>
        {
            if ((e.Changes & PlaybackStateChange.SubtitleFile) != 0)
            {
                subtitleFileEvents++;
            }
        };

        engine.RaiseProperty("track-list", $"[{{\"id\":1,\"type\":\"video\",\"selected\":true}},{{\"id\":4,\"type\":\"sub\",\"external\":true,\"external-filename\":{JsonQuoted(sub)},\"selected\":true}}]");
        Check(string.Equals(session.ActiveSubtitlePath, Path.GetFullPath(sub), StringComparison.OrdinalIgnoreCase), "selected external text subtitle becomes the active subtitle path");
        Check(subtitleFileEvents > 0, "subtitle file change raises the SubtitleFile flag");

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":5,\"type\":\"sub\",\"lang\":\"eng\",\"selected\":true}]");
        Check(session.ActiveSubtitlePath is null, "embedded subtitle has no active file");
        await session.TurnSubtitlesOffAsync();
        Check(session.ActiveSubtitlePath is null, "subtitles off clears the active subtitle path");

        engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true}]");
        await session.LoadSubtitleFileAsync(sub);
        Check(string.Equals(session.ActiveSubtitlePath, Path.GetFullPath(sub), StringComparison.OrdinalIgnoreCase), "attaching a text subtitle exposes it before the track refresh");
        engine.RaiseProperty("track-list", $"[{{\"id\":1,\"type\":\"video\",\"selected\":true}},{{\"id\":6,\"type\":\"sub\",\"external\":true,\"external-filename\":{JsonQuoted(sub)},\"selected\":true}}]");
        Check(string.Equals(session.ActiveSubtitlePath, Path.GetFullPath(sub), StringComparison.OrdinalIgnoreCase), "track refresh keeps the active path");

        await session.SetSubDelayAsync(0.37);
        Equal(0.35, session.SubDelay, "subtitle delay rounds to 0.05 s steps");
        Equal(0.35, engine.LastSubDelay ?? -1, "engine receives the rounded delay");
        await session.ChangeSubDelayAsync(0.1);
        Equal(0.45, session.SubDelay, "CC buttons still add 0.1 s steps");
        await session.ResetSubDelayAsync();
        Equal(0d, session.SubDelay, "subtitle delay reset");
    }

    private static async Task PlaybackScreenshotAndPreviewChecks()
    {
        using var dir = new TempDir("pb-shot");
        var a = Path.Combine(dir.Path, "a.mp4");
        var mpv = Path.Combine(dir.Path, "mpv.exe");
        File.WriteAllText(a, "x");
        File.WriteAllText(mpv, "x");

        var engine = new FakePlaybackEngine();
        await using (var session = await NewSessionAsync(engine, QuietSettings()))
        {
            await session.LoadAsync(new[] { a }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            engine.RaiseFileLoaded();
            await Task.Delay(40);
            var threw = false;
            try
            {
                await session.TakeScreenshotAsync(Path.Combine(dir.Path, "shot.png"));
            }
            catch (InvalidOperationException ex)
            {
                threw = ex.Message == "There is no video frame to capture.";
            }

            Check(threw, "screenshot without a video track is refused with a readable message");

            engine.RaiseProperty("track-list", "[{\"id\":1,\"type\":\"video\",\"selected\":true},{\"id\":2,\"type\":\"audio\",\"selected\":true}]");
            var shot = Path.Combine(dir.Path, "shot.png");
            await session.TakeScreenshotAsync(shot);
            Equal(1, engine.ScreenshotPaths.Count, "screenshot calls the engine");
            Equal(shot, engine.ScreenshotPaths[0], "screenshot file path reaches the engine");

            var preview = session.GetPreviewSource();
            Check(
                preview is not null && !preview.IsRemote && string.Equals(preview.InputPath, Path.GetFullPath(a), StringComparison.OrdinalIgnoreCase),
                "local preview source is the local file");
        }

        // Direct link preview source keeps the resolved URL and request headers.
        var settings = QuietSettings();
        var engine2 = new FakePlaybackEngine();
        var settingsService = new SettingsService();
        await using (var session = new PlaybackSession(
                         engine2,
                         settingsService,
                         new YtDlpService(),
                         new BuiltInSubtitleService(),
                         new OpenSubtitlesService(settingsService),
                         new LocalSpeechService(),
                         TitleStateService.CreateInMemory()))
        {
            await session.ApplySettingsAsync(settings, new BinaryResolution(mpv, mpv, dir.Path));
            await session.LoadAsync(new[] { "https://example.com/movie.mp4" }, new PlaybackHeaders("https://ref.example", "AgentX"), false, VideoQuality.Best);
            engine2.RaiseFileLoaded();
            await Task.Delay(40);
            var preview = session.GetPreviewSource();
            Check(preview is not null && preview.IsRemote && preview.InputPath == "https://example.com/movie.mp4", "direct link preview source is the URL");
            Equal("AgentX", preview!.Headers.UserAgent ?? "", "preview source keeps request headers");
            Check(!session.IsLocalPlayback, "direct link stays non-local");
        }
    }

    private static async Task SessionLinkTimeoutChecks()
    {
        using var dir = new TempDir("link-timeout");
        var mpv = Path.Combine(dir.Path, "mpv.exe");
        File.WriteAllText(mpv, "x");
        var engine = new FakePlaybackEngine();
        var settingsService = new SettingsService();
        await using var session = new PlaybackSession(
            engine,
            settingsService,
            new YtDlpService(),
            new BuiltInSubtitleService(),
            new OpenSubtitlesService(settingsService),
            new LocalSpeechService());
        var settings = QuietSettings();
        settings.LinkTimeoutSeconds = YtDlpService.MinTimeoutSeconds;
        await session.ApplySettingsAsync(settings, new BinaryResolution(mpv, mpv, dir.Path));
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadingEvents = 0;
        session.LoadingStarted += (_, _) => loadingEvents++;
        session.PlaybackFailed += (_, e) => failed.TrySetResult(e.Exception);

        await session.LoadAsync(new[] { "https://example.com/movie.mp4" }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        Check(session.IsLoadingMedia, "direct link waits for the engine file-loaded event");
        Check(loadingEvents >= 1, "link load shows the loading screen");

        var exception = await failed.Task.WaitAsync(TimeSpan.FromSeconds(YtDlpService.MinTimeoutSeconds + 5)).ConfigureAwait(false);
        Check(exception is MediaResolutionException, "stuck link raises a readable media resolution error");
        Check(exception.Message.Contains("did not open within", StringComparison.Ordinal), "timeout message names the timeout");
        Check(!session.IsLoadingMedia && !session.HasMedia, "stuck link resets the session");
        Equal(0, session.QueueCount, "stuck link clears the queue entry");
        Check(engine.StopCount >= 1, "stuck link stops the engine");
    }

    private static async Task PlaybackIntakeChecks()
    {
        using var dir = new TempDir("pb-intake");
        var l1 = Path.Combine(dir.Path, "l1.mp4");
        File.WriteAllText(l1, "x");
        var playlist = Path.Combine(dir.Path, "list.m3u");
        File.WriteAllText(
            playlist,
            "#EXTM3U\r\n#EXTINF:-1,First\r\nl1.mp4\r\n#EXTINF:-1,Missing\r\nmissing.mp4\r\n#EXTINF:-1,Remote\r\nhttps://example.com/stream.mp4\r\n");

        var intake = MediaIntake.Resolve(new[] { playlist });
        Check(intake.IsValid, "m3u playlist resolves");
        Equal(2, intake.Queue.Count, "playlist keeps local and remote entries and skips missing files");
        Equal(1, intake.SkippedCount, "playlist reports skipped entries");
        Check(intake.Queue[0].IsLocal && intake.Queue[0].Location == l1 && intake.Queue[0].Title == "First", "local playlist entry");
        Check(
            !intake.Queue[1].IsLocal &&
            intake.Queue[1].Location == "https://example.com/stream.mp4" &&
            intake.Queue[1].StreamLabel == "Playlist item" &&
            intake.Queue[1].HostLabel == "example.com",
            "remote playlist entry");

        var empty = Path.Combine(dir.Path, "empty.m3u");
        File.WriteAllText(empty, "#EXTM3U\r\n# only comments\r\n");
        var emptyIntake = MediaIntake.Resolve(new[] { empty });
        Check(!emptyIntake.IsValid && emptyIntake.Error == "That playlist has no playable items.", "empty playlist error");

        var hls = Path.Combine(dir.Path, "stream.m3u8");
        File.WriteAllText(hls, "#EXTM3U\r\n");
        var hlsIntake = MediaIntake.Resolve(new[] { hls });
        Check(hlsIntake.IsValid && hlsIntake.Queue.Count == 1 && hlsIntake.Queue[0].IsLocal && hlsIntake.Queue[0].Location == hls, ".m3u8 stays a direct local file, not a playlist");

        // A local .m3u opened in the session builds a queue.
        var store = TitleStateService.CreateInMemory();
        var engine = new FakePlaybackEngine();
        await using (var session = await NewStoreSessionAsync(engine, QuietSettings(), store))
        {
            await session.LoadAsync(new[] { playlist }, PlaybackHeaders.Empty, false, VideoQuality.Best);
            Equal(2, session.QueueCount, "playlist file builds the session queue");
            Equal(l1, engine.LoadedPrimaries.Last(), "playlist starts with its first local item");
            Equal("First", session.CurrentTitle, "playlist title comes from EXTINF");
        }
    }
}
