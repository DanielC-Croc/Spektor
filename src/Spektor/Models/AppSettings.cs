using Spektor.Services;

namespace Spektor.Models;

/// <summary>Persisted user settings. Stored as JSON in %LOCALAPPDATA%\Spektor\settings.json.</summary>
public sealed class AppSettings
{
    public int ForwardBufferMb { get; set; } = 150;
    public int BackBufferMb { get; set; } = 50;

    /// <summary>Best, 1080p, 720p or 480p.</summary>
    public string PreferredMaxResolution { get; set; } = "Best";

    /// <summary>Seconds skipped by the skip buttons and the Left/Right keys (1–60).</summary>
    public int SkipSeconds { get; set; } = 10;

    /// <summary>Seconds the "Screenshot taken" toast stays visible, with its Open button (1–15).</summary>
    public int ScreenshotToastSeconds { get; set; } = 3;

    /// <summary>Seconds a link may take to open before Spektor stops it and shows an error (5–300).</summary>
    public int LinkTimeoutSeconds { get; set; } = YtDlpService.DefaultTimeoutSeconds;

    /// <summary>Folder scanned by the Library for captures. Empty means %USERPROFILE%\Videos\Captures (or Videos).</summary>
    public string CaptureFolder { get; set; } = "";

    public string DefaultUserAgent { get; set; } = "";
    public string CookiesPath { get; set; } = "";

    public string OpenSubtitlesApiKey { get; set; } = "";
    public string OpenSubtitlesUsername { get; set; } = "";
    public string OpenSubtitlesPassword { get; set; } = "";
    public string OpenSubtitlesToken { get; set; } = "";
    public DateTimeOffset? OpenSubtitlesTokenExpiresUtc { get; set; }

    public string MpvPath { get; set; } = "";
    public string YtDlpPath { get; set; } = "";

    /// <summary>Empty means bin\ffmpeg.exe next to Spektor.exe (needed by the converter).</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>Empty means bin\ffprobe.exe next to Spektor.exe (needed by the converter).</summary>
    public string FfprobePath { get; set; } = "";

    /// <summary>Library captures view: "Grid" (thumbnail cards) or "List" (rows without thumbnails).</summary>
    public string LibraryView { get; set; } = "Grid";

    /// <summary>Queue sidebar dock side: "Right" or "Left".</summary>
    public string QueueSidebarSide { get; set; } = "Right";

    /// <summary>Queue sidebar width in device-independent pixels (drag the inner edge to change).</summary>
    public double QueueSidebarWidth { get; set; } = 316;

    /// <summary>Classic per-user Explorer right-click entry for files and folders.</summary>
    public bool ExplorerContextMenuEnabled { get; set; }

    public bool PipeFallbackEnabled { get; set; }

    /// <summary>Keep the main window above other windows in normal mode.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>Register the media keys (play/pause, stop, next, previous) for Spektor.</summary>
    public bool GlobalMediaKeys { get; set; } = true;

    /// <summary>Mouse wheel over the video: "Volume", "Seek" or "Off".</summary>
    public string WheelOnVideo { get; set; } = "Volume";

    /// <summary>Mouse wheel over the timeline: "Seek", "Volume" or "Off".</summary>
    public string WheelOnTimeline { get; set; } = "Seek";

    /// <summary>Remember resume positions, recent items and per-title choices.</summary>
    public bool RememberPlaybackState { get; set; } = true;

    /// <summary>Check GitHub for a newer release on startup and install it when Spektor closes.</summary>
    public bool AutoUpdateEnabled { get; set; } = true;

    /// <summary>Global accent color as #RRGGBB. Drives selection highlights, the playhead and accent buttons.</summary>
    public string AccentColor { get; set; } = ThemeAccent.DefaultHex;

    /// <summary>Theme family: midnight, ember, tide or moss.</summary>
    public string ThemePreset { get; set; } = "midnight";

    /// <summary>Theme mode: Dark, Light or FollowWindows (match the Windows app mode).</summary>
    public string ThemeMode { get; set; } = "Dark";

    /// <summary>When another video is playing, a newly opened file is added to the queue and played; Previous returns to the old one.</summary>
    public bool AutoPlaylist { get; set; } = true;

    /// <summary>When a video ends, play the next queue item automatically. Off by default: hold the last frame and offer Replay.</summary>
    public bool AutoNext { get; set; }

    /// <summary>Base folder for exports. Empty means C:\Videos\Spektor with exports\ and clips\ subfolders.</summary>
    public string ExportFolder { get; set; } = "";

    /// <summary>Seconds on each side of the playhead that New clip uses for the new clip start and end (1–120).</summary>
    public int EditorNewClipSeconds { get; set; } = 5;

    /// <summary>How many editor changes Undo keeps (1–200). Older changes drop off the history.</summary>
    public int EditorUndoSteps { get; set; } = 20;

    /// <summary>Editor properties sidebar width in device-independent pixels (drag its edge to change).</summary>
    public double EditorSidebarWidth { get; set; } = 300;

    /// <summary>Editor timeline panel height in device-independent pixels (drag its top edge to change).</summary>
    public double EditorTimelineHeight { get; set; } = 198;

    /// <summary>Live audio EQ preset: "Off", "BassBoost", "Voice" or "TrebleBoost".</summary>
    public string AudioEqPreset { get; set; } = "Off";

    /// <summary>Live loudness normalization on this PC (playback only).</summary>
    public bool AudioNormalize { get; set; }

    /// <summary>Queue repeat mode: "Off", "All" or "One".</summary>
    public string RepeatMode { get; set; } = "Off";

    /// <summary>Play queue items in random order (automatic advance only).</summary>
    public bool ShuffleQueue { get; set; }

    /// <summary>Show a frame preview above the seek bar on hover.</summary>
    public bool ShowSeekPreview { get; set; } = true;

    /// <summary>Show the storyboard strip under the seek bar for local videos.</summary>
    public bool ShowStoryboard { get; set; } = true;

    /// <summary>Use subtitle tracks built into a stream, and subtitles that yt-dlp reports for a site link.</summary>
    public bool AutoLoadBuiltInSubtitles { get; set; } = true;

    /// <summary>Preferred subtitle language code, or "auto" to take the first track a video offers.</summary>
    public string SubtitleLanguage { get; set; } = "en";

    /// <summary>Last-resort live captions from local speech-to-text (whisper.cpp server).</summary>
    public bool SpeechFallbackEnabled { get; set; }

    /// <summary>Empty means bin\whisper-server.exe next to Spektor.exe.</summary>
    public string WhisperServerPath { get; set; } = "";

    /// <summary>Empty means %LOCALAPPDATA%\Spektor\models\ggml-large-v3-turbo-q5_0.bin.</summary>
    public string WhisperModelPath { get; set; } = "";

    /// <summary>Language passed to whisper-server, or "auto" to let it detect the language.</summary>
    public string SpeechLanguage { get; set; } = "en";

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    /// <summary>Clamps values that can arrive from an old or hand-edited file.</summary>
    public void Normalize()
    {
        ForwardBufferMb = Math.Clamp(ForwardBufferMb, 50, 500);
        BackBufferMb = Math.Clamp(BackBufferMb, 0, 250);
        PreferredMaxResolution = VideoQualityExtensions.NormalizeMaxResolution(PreferredMaxResolution);
        SkipSeconds = Math.Clamp(SkipSeconds, 1, 60);
        ScreenshotToastSeconds = Math.Clamp(ScreenshotToastSeconds, 1, 15);
        LinkTimeoutSeconds = YtDlpService.ClampTimeout(LinkTimeoutSeconds);
        CaptureFolder = (CaptureFolder ?? "").Trim();
        DefaultUserAgent = (DefaultUserAgent ?? "").Trim();
        CookiesPath = (CookiesPath ?? "").Trim();
        OpenSubtitlesApiKey = (OpenSubtitlesApiKey ?? "").Trim();
        OpenSubtitlesUsername = (OpenSubtitlesUsername ?? "").Trim();
        OpenSubtitlesPassword ??= "";
        OpenSubtitlesToken ??= "";
        MpvPath = (MpvPath ?? "").Trim();
        YtDlpPath = (YtDlpPath ?? "").Trim();
        FfmpegPath = (FfmpegPath ?? "").Trim();
        FfprobePath = (FfprobePath ?? "").Trim();
        LibraryView = string.Equals((LibraryView ?? "").Trim(), "List", StringComparison.OrdinalIgnoreCase) ? "List" : "Grid";
        QueueSidebarSide = string.Equals((QueueSidebarSide ?? "").Trim(), "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";
        QueueSidebarWidth = double.IsFinite(QueueSidebarWidth) ? Math.Clamp(QueueSidebarWidth, 220, 640) : 316;
        SubtitleLanguage = NormalizeLanguage(SubtitleLanguage, "en", allowAuto: true);
        WhisperServerPath = (WhisperServerPath ?? "").Trim();
        WhisperModelPath = (WhisperModelPath ?? "").Trim();
        SpeechLanguage = NormalizeLanguage(SpeechLanguage, "en", allowAuto: true);
        WheelOnVideo = NormalizeWheel(WheelOnVideo, "Volume", allowSeek: true);
        WheelOnTimeline = NormalizeWheel(WheelOnTimeline, "Seek", allowSeek: true);
        AudioEqPreset = NormalizeEqPreset(AudioEqPreset);
        RepeatMode = NormalizeRepeatMode(RepeatMode);
        AccentColor = ThemeAccent.TryParse(AccentColor, out var accent) ? ThemeAccent.ToHex(accent) : ThemeAccent.DefaultHex;
        ThemePreset = ThemeManager.NormalizePreset(ThemePreset);
        ThemeMode = ThemeManager.NormalizeMode(ThemeMode);
        ExportFolder = (ExportFolder ?? "").Trim();
        EditorNewClipSeconds = Math.Clamp(EditorNewClipSeconds, 1, 120);
        EditorUndoSteps = Math.Clamp(EditorUndoSteps, 1, 200);
        EditorSidebarWidth = double.IsFinite(EditorSidebarWidth) ? Math.Clamp(EditorSidebarWidth, 240, 560) : 300;
        EditorTimelineHeight = double.IsFinite(EditorTimelineHeight) ? Math.Clamp(EditorTimelineHeight, 120, 460) : 198;
    }

    private static string NormalizeWheel(string? value, string fallback, bool allowSeek)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant();
        return cleaned switch
        {
            "volume" => "Volume",
            "seek" when allowSeek => "Seek",
            "off" => "Off",
            _ => fallback
        };
    }

    private static string NormalizeEqPreset(string? value)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant();
        return cleaned switch
        {
            "bassboost" or "bass boost" or "bass" => "BassBoost",
            "voice" => "Voice",
            "trebleboost" or "treble boost" or "treble" => "TrebleBoost",
            _ => "Off"
        };
    }

    private static string NormalizeRepeatMode(string? value)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant();
        return cleaned switch
        {
            "all" => "All",
            "one" => "One",
            _ => "Off"
        };
    }

    private static string NormalizeLanguage(string? value, string fallback, bool allowAuto)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant();
        if (cleaned.Length == 0)
        {
            return fallback;
        }

        if (cleaned == "auto")
        {
            return allowAuto ? "auto" : fallback;
        }

        return cleaned.Length <= 12 && cleaned.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')
            ? cleaned
            : fallback;
    }
}
