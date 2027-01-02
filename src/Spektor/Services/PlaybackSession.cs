using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Spektor.Controls;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Seam between the Playback session module and the real mpv process. Tests use a fake.</summary>
public interface IPlaybackEngine : IAsyncDisposable
{
    MpvLaunchConfig Config { get; set; }
    bool HasActiveMedia { get; }
    bool IsPipeFallbackActive { get; }
    bool IsPlayerConnected { get; }

    event EventHandler<MpvPropertyEventArgs>? PropertyChanged;
    event EventHandler<MpvFileLoadedEventArgs>? FileLoaded;
    event EventHandler<MpvPlaybackEndedEventArgs>? PlaybackEnded;
    event EventHandler<string>? Notice;
    event EventHandler<string>? FatalSessionError;

    void UpdateConfig(MpvLaunchConfig config);
    Task EnsureStandardSessionAsync(CancellationToken cancellationToken);
    Task StartPipeFallbackAsync(string url, PlaybackHeaders headers, VideoQuality quality, bool playlistMode, CancellationToken cancellationToken);
    Task LoadAsync(string primaryUrl, string? secondaryAudioUrl, PlaybackHeaders headers, CancellationToken cancellationToken);
    Task SubAddAsync(string filePath);
    Task SubReloadAsync();
    Task AddExternalAudioAsync(string source, PlaybackHeaders headers);
    Task SetSubtitleTrackAsync(int? trackId);
    Task SetAudioTrackAsync(int trackId);
    Task SetSubDelayAsync(double seconds);
    Task SetAudioDelayAsync(double seconds);
    Task CyclePauseAsync();
    Task CycleMuteAsync();
    Task SetMuteAsync(bool muted);
    Task SetPauseAsync(bool paused);
    Task RecycleIdleStandardSessionAsync();
    Task SetVolumeAsync(double volume);
    Task SetSpeedAsync(double speed);
    Task SetFrameRatePreviewAsync(int? framesPerSecond);
    Task SetPlaybackFilterSuspendedAsync(bool suspended);
    Task SeekRelativeAsync(double seconds);
    Task SeekAbsoluteAsync(double seconds);
    Task StepFrameAsync(bool forward);
    Task SetVideoScaleAsync(int? maxHeight);
    Task StopAsync();
    Task<bool> ApplyBufferLimitsAsync(int forwardMb, int backMb);
    Task SeekExactAsync(double seconds);
    Task<double?> GetTimePosAsync();
    Task SetVideoCropAsync(string? crop);
    Task SetVideoFilterAsync(string? vf);
    Task SetHwdecAsync(string value);
    Task SetAudioFilterAsync(string? af);
    Task SetSubVisibilityAsync(bool visible);
    Task SetAbLoopAsync(double? a, double? b);
    Task ScreenshotAsync(string filePath);
}

/// <summary>Input source for hover frame previews and the storyboard strip.</summary>
public sealed record PreviewSourceInfo(string InputPath, PlaybackHeaders Headers, bool IsRemote);

[Flags]
public enum PlaybackStateChange
{
    None = 0,
    Transport = 1,
    Timeline = 2,
    Cache = 4,
    Hwdec = 8,
    Tracks = 16,
    Delays = 32,
    NowPlaying = 64,
    Loops = 128,
    Chapters = 256,
    SubtitleFile = 512,
    All = Transport | Timeline | Cache | Hwdec | Tracks | Delays | NowPlaying | Loops | Chapters | SubtitleFile
}

public sealed class PlaybackStateChangedEventArgs : EventArgs
{
    public PlaybackStateChangedEventArgs(PlaybackStateChange changes)
    {
        Changes = changes;
    }

    public PlaybackStateChange Changes { get; }
}

public sealed class PlaybackLoadingEventArgs : EventArgs
{
    public PlaybackLoadingEventArgs(string title, string detail, string? thumbnailUrl = null)
    {
        Title = title;
        Detail = detail;
        ThumbnailUrl = thumbnailUrl;
    }

    public string Title { get; }
    public string Detail { get; }
    public string? ThumbnailUrl { get; }
}

public sealed class PlaybackMediaLoadedEventArgs : EventArgs
{
    public PlaybackMediaLoadedEventArgs(bool isPipeFallback, bool isAudioOnly)
    {
        IsPipeFallback = isPipeFallback;
        IsAudioOnly = isAudioOnly;
    }

    public bool IsPipeFallback { get; }
    public bool IsAudioOnly { get; }
}

public sealed class PlaybackFailedEventArgs : EventArgs
{
    public PlaybackFailedEventArgs(Exception exception)
    {
        Exception = exception;
    }

    public Exception Exception { get; }
}

public sealed class PlaybackEndedEventArgs : EventArgs
{
    public PlaybackEndedEventArgs(bool isError, bool isFatal, string title, string message, bool replayAvailable = false)
    {
        IsError = isError;
        IsFatal = isFatal;
        Title = title;
        Message = message;
        IsReplayAvailable = replayAvailable;
    }

    public bool IsError { get; }
    public bool IsFatal { get; }
    public string Title { get; }
    public string Message { get; }

    /// <summary>True when the last frame is held on screen and Replay can start the item again.</summary>
    public bool IsReplayAvailable { get; }
}

/// <summary>One row in the session queue, for the Library playlist section.</summary>
public sealed record QueueItemInfo(int Index, string Title, string Location, bool IsLocal, bool IsCurrent);

public sealed class PlaybackNoticeEventArgs : EventArgs
{
    public PlaybackNoticeEventArgs(string message, double seconds = 4.5)
    {
        Message = message;
        Seconds = seconds;
    }

    public string Message { get; }
    public double Seconds { get; }
}

/// <summary>Raised when the typed input is not a usable file, folder or link.</summary>
public sealed class PlaybackInputException : Exception
{
    public PlaybackInputException(string message) : base(message)
    {
    }
}

/// <summary>
/// Deep playback module. It owns the playback state, queue, load/stop/reset lifecycle, temp-file
/// cleanup, subtitle automation and every playback command. The window renders state and forwards
/// input; mpv sits behind the IPlaybackEngine seam.
/// </summary>
public sealed class PlaybackSession : IAsyncDisposable
{
    private readonly record struct QueueEntry(string Location, string Title, bool IsLocal, string HostLabel);

    private readonly IPlaybackEngine _engine;
    private readonly SettingsService _settingsService;
    private readonly YtDlpService _ytDlp;
    private readonly BuiltInSubtitleService _builtInSubtitles;
    private readonly OpenSubtitlesService _openSubtitles;
    private readonly LocalSpeechService _speech;
    private readonly SynchronizationContext _ui;

    private AppSettings _settings = new();
    private BinaryResolution _binaries = new(null, null, BinaryLocator.BinDirectory);

    private readonly List<QueueEntry> _queue = new();
    private int _queueIndex = -1;
    private bool _queueModeHasQueue;
    private int _detachedNextIndex = -1;

    private CancellationTokenSource? _operationCts;
    private CancellationTokenSource? _linkLoadWatchCts;
    private int _linkLoadGeneration;
    private bool _watchLinkLoad;
    private CancellationTokenSource? _externalAudioCts;
    private CancellationTokenSource? _subtitleFlowCts;
    private int _subtitleFlowGeneration;
    private SubtitleSource? _autoSubtitleCandidate;
    private bool _autoSubtitleLoaded;
    private bool _subsManuallyDisabled;
    private bool _speechFallbackAttempted;
    private bool _sessionConfigDirty;
    private bool _disposed;
    private int? _localTargetHeight;
    private double? _pendingResumeSeconds;
    private double? _pendingDurationSeek;

    private readonly TitleStateService _titleState;
    private CancellationTokenSource? _titleFlushCts;
    private long _lastResumeSaveTick;
    private bool _resumeDecisionDoneForLoad;
    private bool _suppressResumeOnce;
    private bool _pendingResumeNotice;
    private TitleStateEntry? _titlePrefs;
    private bool _appliedAudioForLoad;
    private bool _appliedSubtitleForLoad;
    private bool _applyingStoredPrefs;
    private bool _saveSubtitlePrefsOnTrackRefresh;
    private string _lastAttachedTextPath = "";
    private string _resolvedStreamUrl = "";
    private PlaybackHeaders _resolvedHeaders = PlaybackHeaders.Empty;

    // Webpage link of the active yt-dlp-resolved item. Set while its direct URL loads in mpv and
    // cleared on file-loaded or after one retry. Used to retry through the yt-dlp pipe when the
    // site's CDN refuses the direct request from mpv (for example TikTok HTTP 403).
    private string _autoPipeRetryUrl = "";

    // Silent-stall watchdog: a streaming item whose position stops moving while it is supposed to
    // play gets one reload at the same position (mpv can freeze with the RAM cache still full).
    private readonly PlaybackStallWatch _stallWatch = new();
    private bool _mpvSeeking;
    private bool _isLiveSource;
    private bool _chaptersFromYtDlp;
    private readonly List<int> _shuffleBag = new();
    private bool _shuffleCycleWrapped;
    private AudioEqPreset _audioEqPreset = AudioEqPreset.Off;
    private bool _audioNormalize;
    private string _audioFilterChain = "";

    private IReadOnlyList<string> _lastAttemptInputs = Array.Empty<string>();
    private string _lastAttemptInput = "";
    private PlaybackHeaders _lastAttemptHeaders = PlaybackHeaders.Empty;
    private PlaybackHeaders _currentPlaybackHeaders = PlaybackHeaders.Empty;
    private bool _lastAttemptPlaylistWanted;
    private VideoQuality _lastAttemptQuality = VideoQuality.Best;
    private VideoQuality _requestedQuality = VideoQuality.Best;
    private VideoQuality? _pendingQualityAfterLoad;

    private string _currentTitle = "";
    private string _currentStreamLabel = "";
    private string _currentHostLabel = "";
    private string? _currentThumbnailUrl;

    public PlaybackSession(
        IPlaybackEngine engine,
        SettingsService? settingsService = null,
        YtDlpService? ytDlp = null,
        BuiltInSubtitleService? builtInSubtitles = null,
        OpenSubtitlesService? openSubtitles = null,
        LocalSpeechService? speech = null,
        TitleStateService? titleState = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settingsService = settingsService ?? new SettingsService();
        _ytDlp = ytDlp ?? new YtDlpService();
        _builtInSubtitles = builtInSubtitles ?? new BuiltInSubtitleService();
        _openSubtitles = openSubtitles ?? new OpenSubtitlesService(_settingsService);
        _speech = speech ?? new LocalSpeechService();
        _titleState = titleState ?? TitleStateService.CreateInMemory();
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();

        _engine.PropertyChanged += Engine_PropertyChanged;
        _engine.FileLoaded += Engine_FileLoaded;
        _engine.PlaybackEnded += Engine_PlaybackEnded;
        _engine.Notice += Engine_Notice;
        _engine.FatalSessionError += Engine_FatalSessionError;
        _speech.CueAdded += Speech_CueAdded;
        _speech.CaptioningFailed += Speech_CaptioningFailed;
    }

    /// <summary>Creates the real module for the WPF window so the window never sees MpvController.</summary>
    public static PlaybackSession CreateForWindow(VideoHost videoHost, SettingsService settingsService, TitleStateService? titleState = null) =>
        new(new MpvController(videoHost), settingsService, titleState: titleState);

    public event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    public event EventHandler<PlaybackLoadingEventArgs>? LoadingStarted;
    public event EventHandler<PlaybackMediaLoadedEventArgs>? MediaLoaded;
    public event EventHandler<PlaybackFailedEventArgs>? PlaybackFailed;
    public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded;
    public event EventHandler<PlaybackNoticeEventArgs>? Notice;
    public event EventHandler? QueueChanged;
    public event EventHandler? QueueModeChanged;

    public bool HasMedia { get; private set; }
    public bool IsLoadingMedia { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsMuted { get; private set; }
    public bool Buffering { get; private set; }
    public double Position { get; private set; }
    public double Duration { get; private set; }
    public double BufferStart { get; private set; }
    public double BufferEnd { get; private set; }

    /// <summary>Separate time ranges held in the RAM cache, in timeline order. A big seek leaves a gap.</summary>
    public IReadOnlyList<BufferRange> BufferRanges { get; private set; } = Array.Empty<BufferRange>();

    /// <summary>True when the current item is a local file (no OpenSubtitles search).</summary>
    public bool IsLocalPlayback { get; private set; }

    /// <summary>
    /// True when the current item comes from a streaming-site link resolved with yt-dlp. Local files
    /// and direct URLs scale live; streaming links reload at the chosen quality.
    /// </summary>
    public bool IsStreamingSource { get; private set; }

    /// <summary>True when the last item reached its end and its last frame is held for Replay.</summary>
    public bool IsEnded { get; private set; }

    // Replay needs either an open mpv session (keep-open holds the file) or a queue entry to reload.
    public bool IsReplayAvailable => IsEnded && HasMedia &&
                                     (_engine.HasActiveMedia || (_queueIndex >= 0 && _queueIndex < _queue.Count));
    public double FwBytes { get; private set; }
    public double Volume { get; private set; } = 100;
    public double Speed { get; private set; } = 1.0;

    /// <summary>Playback frame rate preview in frames per second. Null uses the video's own rate.</summary>
    public int? FrameRateOverride { get; private set; }

    /// <summary>Frame rate mpv reports for the loaded video, or 0 when unknown.</summary>
    public double SourceFrameRate { get; private set; }
    public double SubDelay { get; private set; }
    public double AudioDelay { get; private set; }
    public string HwdecCurrent { get; private set; } = "";
    public int? SelectedSid { get; private set; }
    public int? SelectedAid { get; private set; }
    public ObservableCollection<TrackInfo> SubtitleTracks { get; } = new();
    public ObservableCollection<TrackInfo> AudioTracks { get; } = new();
    public bool HasVideo { get; private set; }
    public bool IsAudioOnly => HasMedia && !HasVideo;

    public string CurrentTitle => _currentTitle;
    public string CurrentStreamLabel => _currentStreamLabel;
    public string CurrentHostLabel => _currentHostLabel;
    public string? CurrentThumbnailUrl => _currentThumbnailUrl;
    public string LastAttemptInput => _lastAttemptInput;
    public int QueueIndex => _queueIndex;
    public int QueueCount => _queue.Count;
    public bool HasQueue => _queue.Count > 1;
    public bool IsPipeFallbackActive => _engine.IsPipeFallbackActive;
    public bool IsPlayerConnected => _engine.IsPlayerConnected;
    public bool IsSpeechRunning => _speech.IsRunning;
    public MpvLaunchConfig Config => _engine.Config;
    public ObservableCollection<MediaChapter> Chapters { get; } = new();
    public string? ActiveSubtitlePath { get; private set; }
    public double? LoopA { get; private set; }
    public double? LoopB { get; private set; }
    public RepeatMode RepeatMode { get; private set; } = RepeatMode.Off;
    public bool Shuffle { get; private set; }
    public bool AutoNext { get; private set; }
    public bool EditorHold { get; private set; }
    public bool SuppressQueueAdvance { get; set; }

    /// <summary>Applies settings, live buffer limits and any idle player recycle. Returns true when buffers applied live.</summary>
    public async Task<bool> ApplySettingsAsync(AppSettings settings, BinaryResolution binaries)
    {
        _settings = settings ?? new AppSettings();
        _binaries = binaries;
        AutoNext = _settings.AutoNext;
        var oldConfig = _engine.Config;
        var newConfig = MpvLaunchConfig.FromSettings(_settings, _binaries);
        var mpvChanged = !string.Equals(oldConfig.MpvPath, newConfig.MpvPath, StringComparison.OrdinalIgnoreCase);
        _engine.UpdateConfig(newConfig);

        var liveApplied = await _engine.ApplyBufferLimitsAsync(_settings.ForwardBufferMb, _settings.BackBufferMb).ConfigureAwait(true);
        if (mpvChanged && _engine.IsPlayerConnected)
        {
            _sessionConfigDirty = true;
            await _engine.RecycleIdleStandardSessionAsync().ConfigureAwait(true);
            if (!_engine.HasActiveMedia)
            {
                _sessionConfigDirty = false;
            }
        }

        if (!_settings.SpeechFallbackEnabled && _speech.IsRunning)
        {
            await _speech.StopAsync().ConfigureAwait(true);
        }

        if (!_settings.AutoLoadBuiltInSubtitles)
        {
            _builtInSubtitles.DeleteAllTempFiles();
        }

        _audioEqPreset = AudioFilters.ParsePreset(_settings.AudioEqPreset);
        _audioNormalize = _settings.AudioNormalize;
        await ApplyAudioFilterAsync().ConfigureAwait(true);
        return liveApplied;
    }

    public bool OpenSubtitlesHasValidToken => OpenSubtitlesService.HasValidCachedToken(_settings);

    // =====================================================================
    // Loading and queue
    // =====================================================================

    public async Task LoadAsync(IReadOnlyList<string> rawInputs, PlaybackHeaders headers, bool playlistWanted, VideoQuality quality)
    {
        if (_disposed)
        {
            return;
        }

        if (HasMedia)
        {
            // Save where the old item stopped before its location is replaced by the new input.
            SaveResumeNow();
        }

        var cleanHeaders = headers.Sanitized();
        var intake = MediaIntake.Resolve(rawInputs);
        if (!intake.IsValid)
        {
            IsLoadingMedia = false;
            EndLinkLoadWatch();
            _lastAttemptInput = (rawInputs ?? Array.Empty<string>()).Select(v => (v ?? "").Trim()).FirstOrDefault(v => v.Length > 0) ?? "";
            _lastAttemptInputs = (rawInputs ?? Array.Empty<string>()).ToArray();
            _lastAttemptHeaders = cleanHeaders;
            _lastAttemptPlaylistWanted = playlistWanted;
            _lastAttemptQuality = quality;
            RaiseFailed(new PlaybackInputException(intake.Error ?? "Enter or paste a valid link, or drop a media file here."));
            return;
        }

        var cts = ReplaceOperation();
        var token = cts.Token;
        CancelExternalAudio();
        _suppressResumeOnce = false;
        _resumeDecisionDoneForLoad = false;

        _lastAttemptInput = intake.DisplayInput;
        _lastAttemptInputs = (rawInputs ?? Array.Empty<string>()).ToArray();
        _lastAttemptHeaders = cleanHeaders;
        _lastAttemptPlaylistWanted = playlistWanted;
        _lastAttemptQuality = quality;
        _requestedQuality = quality;
        _localTargetHeight = quality.TargetHeight();
        _currentPlaybackHeaders = cleanHeaders;

        _binaries = BinaryLocator.Resolve(_settings);
        _engine.UpdateConfig(MpvLaunchConfig.FromSettings(_settings, _binaries));

        IsLoadingMedia = true;

        try
        {
            await StopForNewRequestAsync().ConfigureAwait(true);

            if (intake.Queue.Count > 0)
            {
                _queue.Clear();
                foreach (var item in intake.Queue)
                {
                    _queue.Add(new QueueEntry(item.Location, item.Title, item.IsLocal, item.HostLabel));
                }

                _queueIndex = 0;
                _queueModeHasQueue = _queue.Count > 1;
                ResetShuffleBagFor(0);
                RaiseQueueChanged();
                await PlayQueueEntryAsync(0, cleanHeaders, token, quality).ConfigureAwait(true);
                return;
            }

            await BeginRemoteAsync(intake.Remote!, cleanHeaders, playlistWanted, quality, cts).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // A newer request or window close superseded this one.
        }
        catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
        {
            IsLoadingMedia = false;
            EndLinkLoadWatch();
            RaiseFailed(ex);
        }
    }

    public Task RetryAsync()
    {
        var inputs = _lastAttemptInputs;
        if (inputs.Count == 0 && !string.IsNullOrWhiteSpace(_lastAttemptInput))
        {
            inputs = new[] { _lastAttemptInput };
        }

        return LoadAsync(inputs, _lastAttemptHeaders, _lastAttemptPlaylistWanted, _lastAttemptQuality);
    }

    private async Task StopForNewRequestAsync()
    {
        await _engine.StopAsync().ConfigureAwait(true);
        await StopSpeechCaptionsAsync().ConfigureAwait(true);
        _openSubtitles.DeleteAllTempFiles();
        _builtInSubtitles.DeleteAllTempFiles();
        if (_sessionConfigDirty)
        {
            await _engine.RecycleIdleStandardSessionAsync().ConfigureAwait(true);
            _sessionConfigDirty = false;
        }

        ClearQueue();
        ResetPlaybackStateForNewMedia();
    }

    private async Task BeginRemoteAsync(ClassifiedInput classified, PlaybackHeaders headers, bool playlistWanted, VideoQuality quality, CancellationTokenSource cts)
    {
        var token = cts.Token;

        if (!_binaries.HasMpv)
        {
            throw new BinaryMissingException(
                BinaryLocator.MpvFileName,
                $"mpv.exe was not found. Put it in {BinaryLocator.BinDirectory} or choose it in Settings.");
        }

        if (classified.Kind == InputKind.LocalFile)
        {
            var entry = new QueueEntry(classified.Location, TitleFromPath(classified.Location), true, Path.GetDirectoryName(classified.Location) ?? "");
            _queue.Clear();
            _queue.Add(entry);
            _queueIndex = 0;
            _queueModeHasQueue = false;
            ResetShuffleBagFor(0);
            RaiseQueueChanged();
            await PlayQueueEntryAsync(0, headers, token, quality).ConfigureAwait(true);
            return;
        }

        BeginLinkLoadWatch();
        if (classified.IsDirect)
        {
            await PlayDirectUrlAsync(classified.Location, headers, token).ConfigureAwait(true);
            return;
        }

        IsStreamingSource = true;
        if (!_binaries.HasYtDlp)
        {
            throw new BinaryMissingException(
                BinaryLocator.YtDlpFileName,
                "yt-dlp.exe is needed to open streaming-site links. Direct .m3u8 / .mpd links and local files still play without it. Locate yt-dlp.exe to continue.");
        }

        var host = HostOf(classified.Location);
        if (_settings.PipeFallbackEnabled)
        {
            IsLocalPlayback = false;
            PrepareTitleForLoad(classified.Location, false);
            SetNowPlaying(TitleFromUrl(classified.Location), $"Pipe fallback · {quality.Label()}", host, null, buffering: false);
            RaiseLoading(_currentTitle, $"yt-dlp → mpv stdin · {quality.Label()} · {host}");
            await _engine.StartPipeFallbackAsync(classified.Location, headers, quality, playlistWanted, token).ConfigureAwait(true);
            return;
        }

        if (playlistWanted)
        {
            RaiseLoading("Reading the playlist…", $"yt-dlp is listing the items · {host}");
            var playlistResult = await _ytDlp.DumpAsync(
                _binaries.YtDlpPath!,
                classified.Location,
                headers,
                _settings.CookiesPath,
                playlistMode: true,
                _settings.LinkTimeoutSeconds,
                token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();

            if (playlistResult.IsPlaylist && playlistResult.Entries.Count > 0)
            {
                _queue.Clear();
                foreach (var entry in playlistResult.Entries)
                {
                    _queue.Add(new QueueEntry(entry.Url, entry.Title, false, HostOf(entry.Url)));
                }

                _queueIndex = 0;
                _queueModeHasQueue = _queue.Count > 1;
                ResetShuffleBagFor(0);
                RaiseQueueChanged();
                await PlayQueueEntryAsync(0, headers, token, quality).ConfigureAwait(true);
                return;
            }

            if (playlistResult.Media is null)
            {
                throw new MediaResolutionException("yt-dlp did not return playable media for this link.");
            }

            await PlayResolvedMediaAsync(playlistResult.Media, headers, quality, token).ConfigureAwait(true);
            return;
        }

        RaiseLoading("Reading the link…", $"yt-dlp is finding formats · {host}");
        var result = await _ytDlp.DumpAsync(
            _binaries.YtDlpPath!,
            classified.Location,
            headers,
            _settings.CookiesPath,
            playlistMode: false,
            _settings.LinkTimeoutSeconds,
            token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        if (result.Media is null)
        {
            if (result.IsPlaylist && result.Entries.Count > 0)
            {
                throw new MediaResolutionException("That link is a playlist. Turn on \"Load full playlists from links\" in the queue sidebar to queue it, or open a single video from it.");
            }

            throw new MediaResolutionException("yt-dlp did not return playable media for this link.");
        }

        await PlayResolvedMediaAsync(result.Media, headers, quality, token).ConfigureAwait(true);
    }

    private async Task PlayDirectUrlAsync(string location, PlaybackHeaders headers, CancellationToken token)
    {
        var label = UrlInspector.IsHlsOrDash(location) ? "Direct stream" : "Direct media";
        IsLocalPlayback = false;
        IsStreamingSource = false;
        SetNowPlaying(TitleFromUrl(location), label, HostOf(location), null, buffering: false);
        _autoSubtitleCandidate = null;
        ResetAutoSubtitleFlags();
        _resolvedStreamUrl = location;
        _resolvedHeaders = headers.Sanitized();
        _isLiveSource = false;
        PrepareTitleForLoad(location, false);

        var detail = "Opening the direct link in mpv…";
        if (headers.HasAny)
        {
            detail += " Headers are attached to this load.";
        }

        RaiseLoading(_currentTitle, detail);
        await _engine.EnsureStandardSessionAsync(token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        await _engine.SetVideoScaleAsync(_localTargetHeight).ConfigureAwait(true);
        await _engine.LoadAsync(location, null, headers, token).ConfigureAwait(true);
    }

    private async Task PlayResolvedMediaAsync(YtDlpMediaInfo info, PlaybackHeaders headers, VideoQuality quality, CancellationToken token)
    {
        var selected = FormatSelector.Select(info, quality);
        token.ThrowIfCancellationRequested();

        var host = HostOf(info.WebpageUrl);
        if (host.Length == 0)
        {
            host = HostOf(_lastAttemptInput);
        }

        if (info.IsLive)
        {
            host = host.Length == 0 ? "Live" : host + " · Live";
        }

        var entryLocation = string.IsNullOrWhiteSpace(info.WebpageUrl) ? _lastAttemptInput : info.WebpageUrl;
        if (_queueIndex < 0 || _queueIndex >= _queue.Count)
        {
            // A single link has no queue entry yet. Keep one so a later resolution change can
            // resolve the link again at the new quality.
            _queue.Clear();
            _queue.Add(new QueueEntry(entryLocation, info.Title, false, HostOf(entryLocation)));
            _queueIndex = 0;
            _queueModeHasQueue = false;
            ResetShuffleBagFor(0);
            RaiseQueueChanged();
        }

        IsLocalPlayback = false;
        IsStreamingSource = true;
        SetNowPlaying(info.Title, selected.Label, host, info.ThumbnailUrl, buffering: false);
        _autoSubtitleCandidate = _settings.AutoLoadBuiltInSubtitles
            ? BuiltInSubtitleSelector.Select(info.Subtitles, _settings.SubtitleLanguage)
            : null;
        ResetAutoSubtitleFlags(keepCandidate: true);
        _resolvedStreamUrl = selected.PrimaryUrl;
        _resolvedHeaders = headers.Sanitized();
        _isLiveSource = info.IsLive;
        if (!_resumeDecisionDoneForLoad)
        {
            PrepareTitleForLoad(_lastAttemptInput, false);
        }

        SetYtDlpChapters(info.Chapters);

        RaiseLoading(info.Title, $"{selected.Label} · Opening in mpv…", info.ThumbnailUrl);
        _autoPipeRetryUrl = entryLocation;
        await _engine.EnsureStandardSessionAsync(token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        await _engine.SetVideoScaleAsync(null).ConfigureAwait(true);
        await _engine.LoadAsync(selected.PrimaryUrl, selected.SecondaryAudioUrl, headers, token).ConfigureAwait(true);
    }

    private async Task PlayQueueEntryAsync(int index, PlaybackHeaders headers, CancellationToken token, VideoQuality quality)
    {
        if (index < 0 || index >= _queue.Count)
        {
            throw new MediaResolutionException("The playlist has no more playable items.");
        }

        _queueIndex = index;
        _detachedNextIndex = -1;
        _requestedQuality = quality;
        var entry = _queue[index];
        var buffering = false;
        var recovering = _stallWatch.RecoveryInProgress;
        if (!recovering)
        {
            // A user-driven load starts with a fresh reload budget; an automatic recovery keeps its cooldown.
            _stallWatch.ResetAll();
        }

        IsStreamingSource = !entry.IsLocal;
        RaiseQueueChanged();

        if (entry.IsLocal)
        {
            EndLinkLoadWatch();
            IsLocalPlayback = true;
            _lastAttemptInput = entry.Location;
            _lastAttemptInputs = new[] { entry.Location };
            _lastAttemptHeaders = headers;
            SetNowPlaying(entry.Title, "Local file", entry.HostLabel, null, buffering);
            _autoSubtitleCandidate = null;
            ResetAutoSubtitleFlags();
            PrepareTitleForLoad(entry.Location, true);
            RaiseLoading(entry.Title, "Opening the local file in mpv…");
            await _engine.EnsureStandardSessionAsync(token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            await _engine.SetVideoScaleAsync(_localTargetHeight).ConfigureAwait(true);
            await _engine.LoadAsync(entry.Location, null, headers, token).ConfigureAwait(true);
            return;
        }

        IsLocalPlayback = false;
        _lastAttemptInput = entry.Location;
        _lastAttemptInputs = new[] { entry.Location };
        _lastAttemptHeaders = headers;
        BeginLinkLoadWatch();

        SetNowPlaying(entry.Title, recovering ? "Rejoining" : "Playlist item", entry.HostLabel, null, buffering);
        _autoSubtitleCandidate = null;
        ResetAutoSubtitleFlags();
        PrepareTitleForLoad(entry.Location, false);
        RaiseLoading(entry.Title, recovering
            ? $"Rejoining at {FormatClock(_pendingResumeSeconds ?? Position)} · Reading with yt-dlp…"
            : $"Playlist item {index + 1} of {_queue.Count} · Reading with yt-dlp…");

        if (!_binaries.HasYtDlp)
        {
            throw new BinaryMissingException(
                BinaryLocator.YtDlpFileName,
                "yt-dlp.exe is needed to open streaming-site links. Locate yt-dlp.exe in Settings.");
        }

        var result = await _ytDlp.DumpAsync(
            _binaries.YtDlpPath!,
            entry.Location,
            headers,
            _settings.CookiesPath,
            playlistMode: false,
            _settings.LinkTimeoutSeconds,
            token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        if (result.Media is null)
        {
            throw new MediaResolutionException($"Playlist item {index + 1} has no playable media.");
        }

        await PlayResolvedMediaAsync(result.Media, headers, quality, token).ConfigureAwait(true);
    }

    private void SetNowPlaying(string title, string streamLabel, string hostLabel, string? thumbnailUrl, bool buffering)
    {
        _currentTitle = title ?? "";
        _currentStreamLabel = streamLabel ?? "";
        _currentHostLabel = hostLabel ?? "";
        _currentThumbnailUrl = thumbnailUrl;
        Buffering = buffering;
        RecordStartIfTracking();
        Notify(PlaybackStateChange.NowPlaying);
    }

    private void ClearQueue()
    {
        var hadItems = _queue.Count > 0 || _queueIndex >= 0;
        _queue.Clear();
        _queueIndex = -1;
        _detachedNextIndex = -1;
        _queueModeHasQueue = false;
        _shuffleBag.Clear();
        _shuffleCycleWrapped = false;
        if (hadItems)
        {
            RaiseQueueChanged();
        }
    }

    private void RaiseQueueChanged()
    {
        if (!_disposed)
        {
            QueueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task StopPlaybackCoreAsync()
    {
        if (HasMedia)
        {
            SaveResumeNow(immediateFlush: true);
        }

        IsLoadingMedia = false;
        CancelExternalAudio();
        CancelSubtitleFlow();
        await _engine.StopAsync().ConfigureAwait(true);
        await StopSpeechCaptionsAsync().ConfigureAwait(true);
        _openSubtitles.DeleteAllTempFiles();
        _builtInSubtitles.DeleteAllTempFiles();
        ClearQueue();
        ResetPlaybackStateForNewMedia();
    }

    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        CancelOperation();
        await StopPlaybackCoreAsync().ConfigureAwait(true);
        Notify(PlaybackStateChange.All);
    }

    private void ResetPlaybackStateForNewMedia()
    {
        // Leaves IsLoadingMedia alone: callers decide whether a load is starting or media ended.
        EndLinkLoadWatch();
        HasMedia = false;
        IsPaused = false;
        IsEnded = false;
        IsLocalPlayback = false;
        IsStreamingSource = false;
        Buffering = false;
        Position = 0;
        Duration = 0;
        BufferStart = 0;
        BufferEnd = 0;
        BufferRanges = Array.Empty<BufferRange>();
        _pendingResumeSeconds = null;
        _pendingDurationSeek = null;
        _pendingQualityAfterLoad = null;
        _resumeDecisionDoneForLoad = false;
        _pendingResumeNotice = false;
        _titlePrefs = null;
        _appliedAudioForLoad = false;
        _appliedSubtitleForLoad = false;
        _saveSubtitlePrefsOnTrackRefresh = false;
        _lastAttachedTextPath = "";
        _resolvedStreamUrl = "";
        _resolvedHeaders = PlaybackHeaders.Empty;
        _autoPipeRetryUrl = "";
        _mpvSeeking = false;
        _stallWatch.ResetAll();
        _isLiveSource = false;
        _chaptersFromYtDlp = false;
        LoopA = null;
        LoopB = null;
        ActiveSubtitlePath = null;
        Chapters.Clear();
        FwBytes = 0;
        HwdecCurrent = "";
        SubDelay = 0;
        AudioDelay = 0;
        SelectedSid = null;
        SelectedAid = null;
        HasVideo = false;
        SourceFrameRate = 0;

        _currentTitle = "";
        _currentStreamLabel = "";
        _currentHostLabel = "";
        _currentThumbnailUrl = null;

        SubtitleTracks.Clear();
        AudioTracks.Clear();

        CancelSubtitleFlow();
        _autoSubtitleCandidate = null;
        _autoSubtitleLoaded = false;
        _subsManuallyDisabled = false;
        _speechFallbackAttempted = false;
        _builtInSubtitles.DeleteAllTempFiles();
        Notify(PlaybackStateChange.All);
    }

    private void ResetAutoSubtitleFlags(bool keepCandidate = false)
    {
        if (!keepCandidate)
        {
            _autoSubtitleCandidate = null;
        }

        _autoSubtitleLoaded = false;
        _subsManuallyDisabled = false;
        _speechFallbackAttempted = false;
    }

    // =====================================================================
    // Title state: resume, recent items, per-title choices
    // =====================================================================

    /// <summary>Reads the saved resume/prefs for the item that is about to load and applies volume/speed/subtitles-off.</summary>
    private void PrepareTitleForLoad(string location, bool isLocal)
    {
        _resumeDecisionDoneForLoad = true;
        _titlePrefs = null;
        _appliedAudioForLoad = false;
        _appliedSubtitleForLoad = false;
        _pendingResumeNotice = false;
        var suppressResume = _suppressResumeOnce;
        _suppressResumeOnce = false;
        if (EditorHold || !_settings.RememberPlaybackState || string.IsNullOrWhiteSpace(location))
        {
            return;
        }

        var entry = _titleState.Find(location, isLocal);
        if (entry is null)
        {
            return;
        }

        _titlePrefs = entry;
        if (entry.Speed is { } speed && double.IsFinite(speed))
        {
            Speed = Math.Clamp(speed, 0.25, 4.0);
            Notify(PlaybackStateChange.Transport);
        }

        // A saved entry is authoritative: no stored value means the video's own rate (Source),
        // so a previous title's preview override does not leak into this one.
        var restoredFrameRate = entry.FrameRate is { } savedFrameRate ? (int?)Math.Clamp(savedFrameRate, 1, 240) : null;
        if (FrameRateOverride != restoredFrameRate)
        {
            FrameRateOverride = restoredFrameRate;
            Notify(PlaybackStateChange.Transport);
        }

        if (entry.Volume is { } volume && double.IsFinite(volume))
        {
            Volume = Math.Clamp(Math.Round(volume), 0, AudioFilters.VolumeMax);
            Notify(PlaybackStateChange.Transport);
        }

        if (entry.SubtitlesOff)
        {
            _subsManuallyDisabled = true;
            _autoSubtitleCandidate = null;
        }

        if (!suppressResume && _pendingResumeSeconds is null)
        {
            var resume = TitleStateService.ResumableSeconds(entry);
            if (resume is { } value)
            {
                _pendingResumeSeconds = value;
                _pendingResumeNotice = true;
            }
        }
    }

    private void RecordStartIfTracking()
    {
        if (_disposed || EditorHold || !_settings.RememberPlaybackState)
        {
            return;
        }

        var location = _lastAttemptInput;
        if (string.IsNullOrWhiteSpace(location))
        {
            return;
        }

        var duration = Duration > 0 ? Duration : (double?)null;
        _titleState.RecordStart(location, IsLocalPlayback, _currentTitle, _currentThumbnailUrl, duration);
        ScheduleTitleFlush();
    }

    private void SaveResumeNow(bool immediateFlush = false)
    {
        if (_disposed || !HasMedia || EditorHold || !_settings.RememberPlaybackState)
        {
            return;
        }

        var location = _lastAttemptInput;
        if (string.IsNullOrWhiteSpace(location))
        {
            return;
        }

        var duration = Duration > 0 ? Duration : (double?)null;
        if (IsEnded)
        {
            _titleState.ClearResume(location, IsLocalPlayback);
        }
        else
        {
            _titleState.SaveResume(location, IsLocalPlayback, Position, duration);
        }

        ScheduleTitleFlush(immediateFlush);
    }

    private void MaybeSaveResumeDuringPlayback()
    {
        if (_disposed || !HasMedia || IsPaused || IsEnded || EditorHold || !_settings.RememberPlaybackState)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastResumeSaveTick < 3000)
        {
            return;
        }

        _lastResumeSaveTick = now;
        SaveResumeNow();
    }

    /// <summary>
    /// Catches a silent mpv stall: the stream position stops moving while playback is supposed to run,
    /// even though the RAM cache still holds data ahead. One automatic reload at the same position
    /// fetches fresh stream URLs and restarts the player. A second stall within the cooldown only
    /// logs and tells the user.
    /// </summary>
    private void TrackPlaybackProgress()
    {
        var index = _queueIndex;
        if (_disposed || !HasMedia || IsLoadingMedia || IsPaused || IsEnded || Buffering || EditorHold || _mpvSeeking ||
            IsPipeFallbackActive || !IsStreamingSource || IsLocalPlayback || _isLiveSource ||
            index < 0 || index >= _queue.Count || _queue[index].IsLocal)
        {
            _stallWatch.Reset();
            return;
        }

        var decision = _stallWatch.Check(Position, Environment.TickCount64);
        if (decision is StallDecision.Moving or StallDecision.Waiting)
        {
            return;
        }

        var ahead = Math.Max(0, BufferEnd - Position);
        PlaybackDiagnostics.Log("stall", FormattableString.Invariant(
            $"no progress for {PlaybackStallWatch.StallSeconds:0}s at pos={Position:0.0}s duration={Duration:0.0}s cacheAhead={ahead:0.0}s fw={FwBytes / (1024.0 * 1024.0):0.0}MB ranges={BufferRanges.Count} buffering={Buffering} hwdec={HwdecCurrent}"));

        if (decision == StallDecision.Notice)
        {
            RaiseNotice("Playback stopped moving. Skip or reload the video if it stays frozen.", 6);
            return;
        }

        PlaybackDiagnostics.Log("stall", FormattableString.Invariant($"reloading the link at {Position:0.0}s"));
        RaiseNotice("Playback stopped moving. Reloading the link at the same position…", 5);
        _ = RecoverFromStallAsync();
    }

    private async Task RecoverFromStallAsync()
    {
        try
        {
            await ReloadActiveQueueEntryForQualityAsync(_requestedQuality).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Fire-and-forget boundary: log the fault instead of leaving an unobserved task.
            PlaybackDiagnostics.Log("stall", $"reload failed: {ex.GetType().Name}");
        }
        finally
        {
            _stallWatch.EndRecovery();
        }
    }

    private void SaveTitlePrefsNow()
    {
        if (_disposed || _applyingStoredPrefs || EditorHold || !_settings.RememberPlaybackState || !HasMedia)
        {
            return;
        }

        var location = _lastAttemptInput;
        if (string.IsNullOrWhiteSpace(location))
        {
            return;
        }

        var audio = SelectedAid is { } aid ? AudioTracks.FirstOrDefault(t => t.Id == aid) : null;
        var subtitle = SelectedSid is { } sid ? SubtitleTracks.FirstOrDefault(t => t.Id == sid) : null;
        var subtitlesOff = _subsManuallyDisabled && SelectedSid is null;
        _titleState.SavePrefs(
            location,
            IsLocalPlayback,
            audio?.Id ?? SelectedAid,
            audio?.Title ?? "",
            audio?.Lang ?? "",
            subtitle?.Id ?? SelectedSid,
            subtitle?.Title ?? "",
            subtitle?.Lang ?? "",
            subtitlesOff,
            Speed,
            Volume,
            FrameRateOverride);

        if (_titlePrefs is not null &&
            string.Equals(TitleStateService.MakeKey(location, IsLocalPlayback), _titlePrefs.Key, StringComparison.Ordinal))
        {
            _titlePrefs.AudioTrackId = audio?.Id ?? SelectedAid;
            _titlePrefs.AudioTrackTitle = audio?.Title ?? "";
            _titlePrefs.AudioTrackLang = audio?.Lang ?? "";
            _titlePrefs.SubtitleTrackId = subtitle?.Id ?? SelectedSid;
            _titlePrefs.SubtitleTrackTitle = subtitle?.Title ?? "";
            _titlePrefs.SubtitleTrackLang = subtitle?.Lang ?? "";
            _titlePrefs.SubtitlesOff = subtitlesOff;
            _titlePrefs.Speed = Speed;
            _titlePrefs.FrameRate = FrameRateOverride;
            _titlePrefs.Volume = Volume;
        }

        ScheduleTitleFlush();
    }

    private void ScheduleTitleFlush(bool immediate = false)
    {
        if (_disposed || _titleState.InMemory)
        {
            return;
        }

        CancelPendingTitleFlush();
        var cts = new CancellationTokenSource();
        _titleFlushCts = cts;
        if (immediate)
        {
            _ = SaveTitleStoreAsync(cts);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await SaveTitleStoreAsync(cts).ConfigureAwait(false);
        });
    }

    private void CancelPendingTitleFlush()
    {
        var cts = _titleFlushCts;
        _titleFlushCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    private async Task SaveTitleStoreAsync(CancellationTokenSource owner)
    {
        try
        {
            await _titleState.SaveAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_titleFlushCts, owner))
            {
                _titleFlushCts = null;
            }

            owner.Dispose();
        }
    }

    // =====================================================================
    // Per-title track choices and the active subtitle file
    // =====================================================================

    private bool ApplyStoredTrackChoices()
    {
        var prefs = _titlePrefs;
        if (prefs is null || EditorHold || !_settings.RememberPlaybackState || !HasMedia)
        {
            return false;
        }

        var handledSubtitle = false;
        _applyingStoredPrefs = true;
        try
        {
            if (!_appliedAudioForLoad)
            {
                var audio = FindStoredTrack(AudioTracks, prefs.AudioTrackId, prefs.AudioTrackTitle, prefs.AudioTrackLang);
                if (audio is not null)
                {
                    _appliedAudioForLoad = true;
                    if (SelectedAid != audio.Id)
                    {
                        SelectedAid = audio.Id;
                        UpdateTrackSelectionFlags();
                        Notify(PlaybackStateChange.Tracks);
                        _ = SafeSetAudioTrackAsync(audio.Id);
                    }
                }
            }

            if (!_appliedSubtitleForLoad)
            {
                if (prefs.SubtitlesOff)
                {
                    _appliedSubtitleForLoad = true;
                    _subsManuallyDisabled = true;
                    _autoSubtitleCandidate = null;
                    handledSubtitle = true;
                    CancelSubtitleFlow();
                    if (SelectedSid is not null)
                    {
                        SelectedSid = null;
                        UpdateTrackSelectionFlags();
                        Notify(PlaybackStateChange.Tracks);
                        _ = SafeSetSubtitleTrackAsync(null);
                    }
                }
                else
                {
                    var subtitle = FindStoredTrack(SubtitleTracks, prefs.SubtitleTrackId, prefs.SubtitleTrackTitle, prefs.SubtitleTrackLang);
                    if (subtitle is not null)
                    {
                        _appliedSubtitleForLoad = true;
                        handledSubtitle = true;
                        if (SelectedSid != subtitle.Id)
                        {
                            _subsManuallyDisabled = false;
                            SelectedSid = subtitle.Id;
                            UpdateTrackSelectionFlags();
                            Notify(PlaybackStateChange.Tracks);
                            _ = SafeSetSubtitleTrackAsync(subtitle.Id);
                        }
                    }
                }
            }
        }
        finally
        {
            _applyingStoredPrefs = false;
        }

        return handledSubtitle;
    }

    private static TrackInfo? FindStoredTrack(IEnumerable<TrackInfo> tracks, int? id, string? title, string? lang)
    {
        var list = tracks.ToList();
        if (id is { } trackId)
        {
            var byId = list.FirstOrDefault(t => t.Id == trackId);
            if (byId is not null)
            {
                return byId;
            }
        }

        var wantedTitle = (title ?? "").Trim();
        var wantedLang = (lang ?? "").Trim();
        if (wantedTitle.Length == 0 && wantedLang.Length == 0)
        {
            return null;
        }

        return list.FirstOrDefault(t =>
        {
            var trackTitle = (t.Title ?? "").Trim();
            var trackLang = (t.Lang ?? "").Trim();
            var titleOk = wantedTitle.Length == 0 || string.Equals(trackTitle, wantedTitle, StringComparison.OrdinalIgnoreCase);
            var langOk = wantedLang.Length == 0 || string.Equals(trackLang, wantedLang, StringComparison.OrdinalIgnoreCase);
            return titleOk && langOk;
        });
    }

    private async Task SafeSetSubtitleTrackAsync(int? id)
    {
        try
        {
            await _engine.SetSubtitleTrackAsync(id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task SafeSetAudioTrackAsync(int id)
    {
        try
        {
            await _engine.SetAudioTrackAsync(id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void UpdateActiveSubtitlePath()
    {
        string? next = null;
        if (!_subsManuallyDisabled)
        {
            var track = SelectedSid is { } sid ? SubtitleTracks.FirstOrDefault(t => t.Id == sid) : null;
            next = SubtitleCueService.SelectActiveSubtitlePath(SubtitleTracks, SelectedSid);
            if (next is null && !string.IsNullOrEmpty(_lastAttachedTextPath))
            {
                if (track is null && SelectedSid is null && SubtitleTracks.Count == 0)
                {
                    next = _lastAttachedTextPath;
                }
                else if (track is not null && track.External && string.IsNullOrWhiteSpace(track.FilePath))
                {
                    next = _lastAttachedTextPath;
                }
            }
        }

        if (!string.Equals(next, ActiveSubtitlePath, StringComparison.OrdinalIgnoreCase))
        {
            ActiveSubtitlePath = next;
            Notify(PlaybackStateChange.SubtitleFile);
        }
    }

    // =====================================================================
    // Chapters
    // =====================================================================

    private void SetYtDlpChapters(IReadOnlyList<MediaChapter> chapters)
    {
        _chaptersFromYtDlp = true;
        Chapters.Clear();
        foreach (var chapter in chapters.Where(c => double.IsFinite(c.StartSeconds) && c.StartSeconds >= 0).OrderBy(c => c.StartSeconds))
        {
            Chapters.Add(chapter);
        }

        Notify(PlaybackStateChange.Chapters);
    }

    private void ApplyChapterList(JsonElement? value)
    {
        if (_chaptersFromYtDlp || value is null || value.Value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var parsed = new List<MediaChapter>();
        foreach (var item in value.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var time = Json.Double(item, "time");
            if (time is null || !double.IsFinite(time.Value) || time.Value < 0)
            {
                continue;
            }

            var title = (Json.String(item, "title") ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
            parsed.Add(new MediaChapter(title, time.Value));
        }

        parsed = parsed.OrderBy(c => c.StartSeconds).ToList();
        Chapters.Clear();
        for (var i = 0; i < parsed.Count; i++)
        {
            double? end = i + 1 < parsed.Count ? parsed[i + 1].StartSeconds : null;
            Chapters.Add(parsed[i] with { EndSeconds = end });
        }

        Notify(PlaybackStateChange.Chapters);
    }

    private string ChapterLabel(MediaChapter chapter)
    {
        var title = (chapter.Title ?? "").Trim();
        if (title.Length > 0)
        {
            return title;
        }

        var index = Chapters.IndexOf(chapter);
        return index >= 0 ? $"Chapter {index + 1}" : "Chapter";
    }

    // =====================================================================
    // Repeat and shuffle helpers
    // =====================================================================

    private void RaiseQueueModeChanged()
    {
        if (!_disposed)
        {
            QueueModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Starts a fresh shuffle cycle for the given current item (manual start or queue edit).</summary>
    private void ResetShuffleBagFor(int currentIndex)
    {
        _shuffleBag.Clear();
        _shuffleCycleWrapped = false;
        if (!Shuffle || currentIndex < 0 || currentIndex >= _queue.Count)
        {
            return;
        }

        var indices = new List<int>(_queue.Count);
        for (var i = 0; i < _queue.Count; i++)
        {
            if (i != currentIndex)
            {
                indices.Add(i);
            }
        }

        ShuffleIndices(indices);
        _shuffleBag.AddRange(indices);
    }

    /// <summary>Fills the bag with every queue index except the excluded one (used when a Repeat All shuffle cycle wraps).</summary>
    private void RefillShuffleBag(int excludeIndex)
    {
        _shuffleBag.Clear();
        var indices = new List<int>(_queue.Count);
        for (var i = 0; i < _queue.Count; i++)
        {
            if (i != excludeIndex)
            {
                indices.Add(i);
            }
        }

        ShuffleIndices(indices);
        _shuffleBag.AddRange(indices);
    }

    private static void ShuffleIndices(IList<int> indices)
    {
        for (var i = indices.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }
    }

    private async Task ApplyAudioFilterAsync()
    {
        _audioFilterChain = AudioFilters.BuildChain(_audioEqPreset, _audioNormalize);
        await _engine.SetAudioFilterAsync(_audioFilterChain).ConfigureAwait(true);
    }

    // =====================================================================
    // Engine events
    // =====================================================================

    private void Engine_PropertyChanged(object? sender, MpvPropertyEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var value = e.Value;
        switch (e.Name)
        {
            case "time-pos":
                // While the last frame is held, keep the timeline at the duration. mpv can still send an
                // older position after the EOF seek, which used to leave the timeline behind the end screen.
                if (IsEnded && !IsLoadingMedia)
                {
                    break;
                }

                if (Json.ToDouble(value) is { } position && double.IsFinite(position))
                {
                    var clamped = Math.Max(0, position);
                    Position = Duration > 0.05 ? Math.Clamp(clamped, 0, Duration) : clamped;
                    Notify(PlaybackStateChange.Timeline);
                    MaybeSaveResumeDuringPlayback();
                    TrackPlaybackProgress();
                }

                break;

            case "chapter-list":
                ApplyChapterList(value);
                break;

            case "duration":
                if (Json.ToDouble(value) is { } duration && double.IsFinite(duration) && duration > 0)
                {
                    Duration = duration;
                    Notify(PlaybackStateChange.Timeline);
                    if (_pendingDurationSeek is { } pendingSeek)
                    {
                        _pendingDurationSeek = null;
                        var target = Math.Clamp(pendingSeek, 0, Duration);
                        Position = target;
                        Notify(PlaybackStateChange.Timeline);
                        _ = SeekQuietlyAsync(target);
                    }
                }

                break;

            case "container-fps":
                if (Json.ToDouble(value) is { } containerFps && double.IsFinite(containerFps) && containerFps >= 0)
                {
                    if (Math.Abs(SourceFrameRate - containerFps) > 0.001)
                    {
                        SourceFrameRate = containerFps;
                        Notify(PlaybackStateChange.Transport);
                    }
                }

                break;

            case "demuxer-cache-state":
                ApplyCacheState(value);
                break;

            case "demuxer-cache-time":
                if (Json.ToDouble(value) is { } cacheTime && double.IsFinite(cacheTime))
                {
                    BufferEnd = Math.Max(0, cacheTime);
                    Notify(PlaybackStateChange.Timeline);
                }

                break;

            case "pause":
                if (Json.ToBool(value) is { } paused && IsPaused != paused)
                {
                    IsPaused = paused;
                    Notify(PlaybackStateChange.Transport);
                    if (IsPaused && HasMedia && !IsEnded)
                    {
                        SaveResumeNow();
                    }
                }

                break;

            case "volume":
                if (Json.ToDouble(value) is { } volume && double.IsFinite(volume))
                {
                    Volume = Math.Clamp(Math.Round(volume), 0, AudioFilters.VolumeMax);
                    Notify(PlaybackStateChange.Transport);
                }

                break;

            case "mute":
                if (Json.ToBool(value) is { } muted && IsMuted != muted)
                {
                    IsMuted = muted;
                    Notify(PlaybackStateChange.Transport);
                }

                break;

            case "speed":
                if (Json.ToDouble(value) is { } speed && double.IsFinite(speed) && speed > 0)
                {
                    Speed = speed;
                    Notify(PlaybackStateChange.Transport);
                }

                break;

            case "hwdec-current":
                HwdecCurrent = Json.ToText(value).Trim();
                Notify(PlaybackStateChange.Hwdec);
                break;

            case "track-list":
                ApplyTrackList(value);
                break;

            case "sid":
                ApplySid(value);
                break;

            case "aid":
                ApplyAid(value);
                break;

            case "sub-delay":
                if (Json.ToDouble(value) is { } subDelay && double.IsFinite(subDelay))
                {
                    SubDelay = subDelay;
                    Notify(PlaybackStateChange.Delays);
                }

                break;

            case "audio-delay":
                if (Json.ToDouble(value) is { } audioDelay && double.IsFinite(audioDelay))
                {
                    AudioDelay = audioDelay;
                    Notify(PlaybackStateChange.Delays);
                }

                break;

            case "seeking":
                _mpvSeeking = Json.ToBool(value) ?? false;
                if (_mpvSeeking)
                {
                    _stallWatch.Reset();
                }

                break;

            case "paused-for-cache":
                if (Json.ToBool(value) is { } buffering && Buffering != buffering)
                {
                    Buffering = buffering;
                    Notify(PlaybackStateChange.NowPlaying);
                }

                break;

            case "eof-reached":
                // With --keep-open=yes mpv holds the last frame and may not send end-file, so
                // the observed eof-reached property is the reliable end signal for local files
                // and direct streams. Pipe fallback ends through its own end-file path.
                if (Json.ToBool(value) == true && HasMedia && !IsEnded && !IsLoadingMedia && !IsPipeFallbackActive)
                {
                    Engine_PlaybackEnded(this, new MpvPlaybackEndedEventArgs("eof", null, null, false));
                }

                break;

            case "media-title":
                if (!HasMedia)
                {
                    break;
                }

                var title = Json.ToText(value).Trim();
                if (title.Length > 0 && string.IsNullOrWhiteSpace(_currentTitle))
                {
                    _currentTitle = title;
                    Notify(PlaybackStateChange.NowPlaying);
                }

                break;
        }
    }

    private async void Engine_FileLoaded(object? sender, MpvFileLoadedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        EndLinkLoadWatch();
        _autoPipeRetryUrl = "";
        _mpvSeeking = false;
        _stallWatch.Reset();
        IsLoadingMedia = false;
        HasMedia = true;
        IsPaused = false;
        IsEnded = false;
        Buffering = false;
        BufferStart = 0;
        BufferEnd = 0;
        BufferRanges = Array.Empty<BufferRange>();
        _pendingDurationSeek = null;

        Notify(PlaybackStateChange.All);

        try
        {
            await _engine.SetPauseAsync(false).ConfigureAwait(true);
            await _engine.SetVolumeAsync(Volume).ConfigureAwait(true);
            await _engine.SetMuteAsync(IsMuted).ConfigureAwait(true);
            await _engine.SetSpeedAsync(Speed).ConfigureAwait(true);
            await _engine.SetFrameRatePreviewAsync(FrameRateOverride).ConfigureAwait(true);
            await _engine.SetAudioFilterAsync(_audioFilterChain).ConfigureAwait(true);
            if (_pendingResumeSeconds is > 0 and var resume)
            {
                if (Duration > 0)
                {
                    var target = Math.Clamp(resume, 0, Duration);
                    Position = target;
                    await _engine.SeekAbsoluteAsync(target).ConfigureAwait(true);
                    Notify(PlaybackStateChange.Timeline);
                    if (_pendingResumeNotice)
                    {
                        RaiseNotice($"Resumed at {MpvJson.FormatTimestamp(target)}. Press Home to start over.", 5);
                    }
                }
                else
                {
                    // The duration is not known yet (for example right after a resolution reload).
                    // Hold the position and seek as soon as the duration property arrives.
                    _pendingDurationSeek = resume;
                    Position = resume;
                    Notify(PlaybackStateChange.Timeline);
                    if (_pendingResumeNotice)
                    {
                        RaiseNotice($"Resumed at {MpvJson.FormatTimestamp(resume)}. Press Home to start over.", 5);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            _pendingResumeSeconds = null;
            _pendingResumeNotice = false;
            _lastResumeSaveTick = Environment.TickCount64;
        }

        if (_pendingQualityAfterLoad is { } pendingQuality)
        {
            _pendingQualityAfterLoad = null;
            var pendingIndex = _queueIndex;
            if (!_disposed && !IsPipeFallbackActive && pendingIndex >= 0 &&
                pendingIndex < _queue.Count && !_queue[pendingIndex].IsLocal)
            {
                // The resolution changed while this link was opening: resolve it again at that
                // quality now and keep the position. The next file-loaded finishes the load.
                await ReloadActiveQueueEntryForQualityAsync(pendingQuality).ConfigureAwait(true);
                return;
            }
        }

        StartSubtitleAutomation();

        if (!_disposed)
        {
            MediaLoaded?.Invoke(this, new PlaybackMediaLoadedEventArgs(e.IsPipeFallback, IsAudioOnly));
        }
    }

    private async void Engine_PlaybackEnded(object? sender, MpvPlaybackEndedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // The last item already ended and holds its last frame; ignore a second EOF report.
        if (!e.IsError && IsEnded && !IsLoadingMedia)
        {
            return;
        }

        // mpv failed before file-loaded for the media we just asked for: handle it.
        // An end-file for old media while a new load is starting has IsLoadFailure false.
        if (!e.IsPipeFallback && e.IsError && !IsLoadingMedia && !HasMedia)
        {
            // Handle it below.
        }
        else if (!e.IsPipeFallback && e.IsError && IsLoadingMedia && e.IsLoadFailure)
        {
            // Handle it below: the load that is still starting failed.
        }
        else if (IsLoadingMedia && (!e.IsError || !e.IsPipeFallback))
        {
            return;
        }

        if (e.IsError)
        {
            // The CDN of a resolved site link can refuse mpv's direct request while yt-dlp itself
            // can download it (TikTok returns HTTP 403). Retry once through the yt-dlp pipe.
            if (!e.IsPipeFallback && !_settings.PipeFallbackEnabled && _autoPipeRetryUrl.Length > 0)
            {
                var retryUrl = _autoPipeRetryUrl;
                _autoPipeRetryUrl = "";
                IsLoadingMedia = true;
                PlaybackDiagnostics.Log("load", $"direct load failed; retrying through the yt-dlp pipe for {retryUrl}");
                RaiseLoading(_currentTitle, "The stream refused the direct player request. Trying the yt-dlp pipe instead…");
                RestartLinkLoadWatch();
                try
                {
                    await _engine.StartPipeFallbackAsync(retryUrl, _currentPlaybackHeaders, _requestedQuality, false, _operationCts?.Token ?? CancellationToken.None).ConfigureAwait(true);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    PlaybackDiagnostics.Log("load", $"yt-dlp pipe retry could not start: {ex.GetType().Name}: {ex.Message}");
                    IsLoadingMedia = false;
                    // Fall through and report the original direct-load error.
                }
            }

            IsLoadingMedia = false;
            await StopSpeechCaptionsAsync().ConfigureAwait(true);
            _openSubtitles.DeleteAllTempFiles();
            ResetPlaybackStateForNewMedia();
            _lastAttemptHeaders = _currentPlaybackHeaders;
            if (_queueIndex >= 0 && _queueIndex < _queue.Count)
            {
                var failedEntry = _queue[_queueIndex];
                _lastAttemptInput = failedEntry.Location;
                _lastAttemptInputs = new[] { failedEntry.Location };
            }

            var message = e.MappedError ?? ErrorFormatter.FromMpv(e.RawError);
            ClearQueue();
            PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(true, false, "Could not play this stream", message));
            return;
        }

        // Pipe fallback already closed its mpv session and video surface at end of stream:
        // reset to idle instead of holding a stale media state with no replay possible.
        if (e.IsPipeFallback)
        {
            IsLoadingMedia = false;
            await StopSpeechCaptionsAsync().ConfigureAwait(true);
            CancelSubtitleFlow();
            _openSubtitles.DeleteAllTempFiles();
            _builtInSubtitles.DeleteAllTempFiles();
            ResetPlaybackStateForNewMedia();
            ClearQueue();
            Notify(PlaybackStateChange.All);
            PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(false, false, "", "", replayAvailable: false));
            return;
        }

        // Normal end of file. The finished item is completed: clear its saved resume position.
        if (!EditorHold && _settings.RememberPlaybackState && _lastAttemptInput.Length > 0)
        {
            _titleState.ClearResume(_lastAttemptInput, IsLocalPlayback);
            ScheduleTitleFlush();
        }

        // Editor Mode holds the queue: keep the media, hold the last frame, never advance.
        if (SuppressQueueAdvance)
        {
            await HoldAtEndAsync().ConfigureAwait(true);
            return;
        }

        // Auto next is off: hold the last frame and offer Replay instead of switching items.
        // Repeat One still restarts the same item because it does not switch to another item.
        if (!AutoNext && RepeatMode != RepeatMode.One)
        {
            await HoldAtEndAsync().ConfigureAwait(true);
            return;
        }

        // The playing row was removed from the queue: continue with the row that followed it.
        if (_queueIndex < 0 || _queueIndex >= _queue.Count)
        {
            if (_queueIndex < 0 && _detachedNextIndex >= 0 && _detachedNextIndex < _queue.Count)
            {
                ResetShuffleBagFor(_detachedNextIndex);
                await AdvanceToQueueEntryAsync(_detachedNextIndex, suppressResume: false).ConfigureAwait(true);
                return;
            }

            await HoldAtEndAsync().ConfigureAwait(true);
            return;
        }

        if (RepeatMode == RepeatMode.One)
        {
            // Restart the same item at 0; the saved resume position is never applied to a loop restart.
            await RestartCurrentFromEndAsync().ConfigureAwait(true);
            return;
        }

        var count = _queue.Count;
        int nextIndex;
        var suppressResume = false;

        if (Shuffle)
        {
            if (_shuffleBag.Count == 0)
            {
                if (RepeatMode != RepeatMode.All)
                {
                    await HoldAtEndAsync().ConfigureAwait(true);
                    return;
                }

                // Excluding the just-finished row keeps a single-item queue empty so it restarts in place.
                RefillShuffleBag(excludeIndex: _queueIndex);
                if (_shuffleBag.Count == 0)
                {
                    // Single-item queue under Repeat All: restart the same item at 0.
                    await RestartCurrentFromEndAsync().ConfigureAwait(true);
                    return;
                }

                // Every pick after a wrap refill starts at 0 until a manual start begins a new cycle.
                _shuffleCycleWrapped = true;
            }

            nextIndex = _shuffleBag[0];
            _shuffleBag.RemoveAt(0);
            suppressResume = _shuffleCycleWrapped;
        }
        else
        {
            nextIndex = _queueIndex + 1;
            if (nextIndex >= count)
            {
                if (RepeatMode == RepeatMode.All)
                {
                    if (count == 1)
                    {
                        await RestartCurrentFromEndAsync().ConfigureAwait(true);
                        return;
                    }

                    nextIndex = 0;
                    suppressResume = true;
                }
                else
                {
                    await HoldAtEndAsync().ConfigureAwait(true);
                    return;
                }
            }
        }

        await AdvanceToQueueEntryAsync(nextIndex, suppressResume).ConfigureAwait(true);
    }

    /// <summary>Holds the last frame on the current item and offers Replay.</summary>
    private async Task HoldAtEndAsync()
    {
        IsLoadingMedia = false;
        await StopSpeechCaptionsAsync().ConfigureAwait(true);
        CancelSubtitleFlow();
        _openSubtitles.DeleteAllTempFiles();
        _builtInSubtitles.DeleteAllTempFiles();
        IsEnded = true;
        IsPaused = true;
        Buffering = false;
        if (Duration > 0.05)
        {
            Position = Duration;
        }

        BufferStart = 0;
        BufferEnd = Math.Max(BufferEnd, Position);
        BufferRanges = BufferEnd > 0 ? new[] { new BufferRange(0, BufferEnd) } : Array.Empty<BufferRange>();
        Notify(PlaybackStateChange.All);
        PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(false, false, "", "", replayAvailable: IsReplayAvailable));
    }

    /// <summary>Repeat One / single-item wrap: play the current item again from 0.</summary>
    private async Task RestartCurrentFromEndAsync()
    {
        if (_queueIndex < 0 || _queueIndex >= _queue.Count)
        {
            await HoldAtEndAsync().ConfigureAwait(true);
            return;
        }

        if (_engine.HasActiveMedia && !IsPipeFallbackActive)
        {
            await ResumeActiveFromEndAsync(0, resetBufferEnd: true).ConfigureAwait(true);
            return;
        }

        await AdvanceToQueueEntryAsync(_queueIndex, suppressResume: true).ConfigureAwait(true);
    }

    /// <summary>Loads the next queue entry after the current item ended (auto-advance, wrap or shuffle pick).</summary>
    private async Task AdvanceToQueueEntryAsync(int nextIndex, bool suppressResume)
    {
        if (nextIndex < 0 || nextIndex >= _queue.Count)
        {
            await HoldAtEndAsync().ConfigureAwait(true);
            return;
        }

        var nextEntry = _queue[nextIndex];
        IsLoadingMedia = false;
        await StopSpeechCaptionsAsync().ConfigureAwait(true);
        _openSubtitles.DeleteAllTempFiles();
        ResetPlaybackStateForNewMedia();
        var cts = ReplaceOperation();
        var token = cts.Token;
        IsLoadingMedia = true;
        _currentPlaybackHeaders = _lastAttemptHeaders;
        _suppressResumeOnce = suppressResume;
        Notify(PlaybackStateChange.All);
        try
        {
            await PlayQueueEntryAsync(nextIndex, _currentPlaybackHeaders, token, _lastAttemptQuality).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
        {
            IsLoadingMedia = false;
            _lastAttemptInput = nextEntry.Location;
            _lastAttemptInputs = new[] { nextEntry.Location };
            ClearQueue();
            RaiseFailed(ex);
        }
    }

    private void Engine_Notice(object? sender, string message)
    {
        if (!_disposed)
        {
            Notice?.Invoke(this, new PlaybackNoticeEventArgs(message, 7));
        }
    }

    private void Engine_FatalSessionError(object? sender, string message)
    {
        if (_disposed)
        {
            return;
        }

        IsLoadingMedia = false;
        _ = StopSpeechCaptionsAsync();
        _openSubtitles.DeleteAllTempFiles();
        ClearQueue();
        ResetPlaybackStateForNewMedia();
        PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(true, true, "The player stopped", message));
    }

    private void ApplyCacheState(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var root = value.Value;
        var fwBytes = Json.ToDouble(root.TryGetProperty("fw-bytes", out var fw) ? fw : null) ?? 0;
        if (double.IsFinite(fwBytes) && fwBytes >= 0)
        {
            FwBytes = fwBytes;
            Notify(PlaybackStateChange.Cache);
        }

        double? cacheEnd = null;
        foreach (var name in new[] { "cache-end", "reader-pts" })
        {
            if (root.TryGetProperty(name, out var item))
            {
                var number = Json.ToDouble(item);
                if (number is > 0 && double.IsFinite(number.Value))
                {
                    cacheEnd = number;
                    break;
                }
            }
        }

        var cacheDuration = root.TryGetProperty("cache-duration", out var durationElement) ? Json.ToDouble(durationElement) : null;

        // seekable-ranges lists the time ranges currently held in the demuxer cache (RAM).
        // After a big seek mpv lists the old range and the new range with a gap between them,
        // so keep every range apart instead of merging them into one span.
        var ranges = new List<BufferRange>();
        if (root.TryGetProperty("seekable-ranges", out var seekable) && seekable.ValueKind == JsonValueKind.Array)
        {
            foreach (var range in seekable.EnumerateArray())
            {
                if (range.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var start = Json.ToDouble(range.TryGetProperty("start", out var startElement) ? startElement : null);
                var end = Json.ToDouble(range.TryGetProperty("end", out var endElement) ? endElement : null);
                if (start is null || end is null || !double.IsFinite(start.Value) || !double.IsFinite(end.Value) || end.Value <= start.Value)
                {
                    continue;
                }

                ranges.Add(new BufferRange(Math.Max(0, start.Value), end.Value));
            }
        }

        // cache-duration is the forward span held in RAM. Add it as a range: it fills in the loaded
        // range for local files (where seekable-ranges can describe the file on disk, not RAM) and
        // covers data at the play position that has no seekable range yet.
        if (cacheEnd is > 0 && cacheDuration is > 0 && double.IsFinite(cacheDuration.Value))
        {
            var cachedStart = Math.Max(0, cacheEnd.Value - cacheDuration.Value);
            if (cacheEnd.Value > cachedStart)
            {
                ranges.Add(new BufferRange(cachedStart, cacheEnd.Value));
            }
        }

        if (ranges.Count == 0 && cacheEnd is > 0)
        {
            // No range data at all: treat everything up to the cache end as loaded.
            ranges.Add(new BufferRange(0, cacheEnd.Value));
        }

        ranges = MergeBufferRanges(ranges);
        if (ranges.Count > 0 || cacheEnd is not null)
        {
            BufferRanges = ranges;
            var end = Math.Max(0, cacheEnd ?? 0);
            foreach (var range in ranges)
            {
                end = Math.Max(end, range.End);
            }

            BufferEnd = end;
            BufferStart = ranges.Count > 0 ? ranges[0].Start : 0;
            Notify(PlaybackStateChange.Timeline);
        }
    }

    /// <summary>Sorts cached ranges by start and joins ranges that touch or overlap.</summary>
    private static List<BufferRange> MergeBufferRanges(List<BufferRange> ranges)
    {
        if (ranges.Count <= 1)
        {
            return ranges;
        }

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<BufferRange>(ranges.Count) { ranges[0] };
        for (var i = 1; i < ranges.Count; i++)
        {
            var range = ranges[i];
            var last = merged[^1];
            if (range.Start <= last.End + 0.25)
            {
                if (range.End > last.End)
                {
                    merged[^1] = new BufferRange(last.Start, range.End);
                }
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    private void ApplyTrackList(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var subtitles = new List<TrackInfo>();
        var audio = new List<TrackInfo>();
        var hasVideo = false;

        foreach (var item in value.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = Json.String(item, "type") ?? "";
            var albumArt = Json.Bool(item, "albumart") ?? false;
            if (type == "video" && !albumArt)
            {
                hasVideo = true;
            }

            var external = Json.Bool(item, "external") ?? false;
            var externalFile = external ? (Json.String(item, "external-filename") ?? "").Trim() : "";
            if (externalFile.Length > 0)
            {
                try
                {
                    externalFile = Path.IsPathRooted(externalFile) ? externalFile : "";
                }
                catch (ArgumentException)
                {
                    externalFile = "";
                }
            }

            var track = new TrackInfo
            {
                Id = Json.Int(item, "id") ?? 0,
                Type = type,
                Title = Json.String(item, "title") ?? "",
                Lang = Json.String(item, "lang") ?? "",
                Codec = Json.String(item, "codec") ?? "",
                CodecDescription = Json.String(item, "codec-desc") ?? "",
                Channels = Json.Int(item, "demux-channel-count") ?? Json.Int(item, "demux_w") ?? 0,
                Selected = Json.Bool(item, "selected") ?? false,
                External = external,
                IsDefault = Json.Bool(item, "default") ?? false,
                FilePath = externalFile
            };

            if (type == "sub")
            {
                subtitles.Add(track);
            }
            else if (type == "audio")
            {
                audio.Add(track);
            }
        }

        HasVideo = hasVideo;
        SubtitleTracks.Clear();
        AudioTracks.Clear();
        foreach (var track in subtitles)
        {
            SubtitleTracks.Add(track);
        }

        foreach (var track in audio)
        {
            AudioTracks.Add(track);
        }

        SelectedSid = SubtitleTracks.FirstOrDefault(t => t.Selected)?.Id;
        SelectedAid = AudioTracks.FirstOrDefault(t => t.Selected)?.Id;
        UpdateTrackSelectionFlags();
        var handledSubtitle = ApplyStoredTrackChoices();
        if (_saveSubtitlePrefsOnTrackRefresh && SelectedSid is not null)
        {
            _saveSubtitlePrefsOnTrackRefresh = false;
            SaveTitlePrefsNow();
        }

        UpdateActiveSubtitlePath();
        Notify(PlaybackStateChange.Tracks | PlaybackStateChange.NowPlaying);

        // Videos with embedded subtitle tracks: pick the preferred language when mpv has not
        // already selected one. The speech fallback never runs when subtitle tracks exist.
        if (_settings.AutoLoadBuiltInSubtitles && HasMedia && !EditorHold && !_autoSubtitleLoaded && !_subsManuallyDisabled &&
            !handledSubtitle && SelectedSid is null && SubtitleTracks.Count > 0 && !_speech.IsRunning)
        {
            var preferred = PickPreferredSubtitleTrack(SubtitleTracks);
            if (preferred is not null)
            {
                _ = SelectEmbeddedSubtitleAsync(preferred.Id);
            }
        }
    }

    private void ApplySid(JsonElement? value)
    {
        if (value is null)
        {
            return;
        }

        var text = Json.ToText(value).Trim();
        if (text.Equals("no", StringComparison.OrdinalIgnoreCase) || text.Length == 0)
        {
            SelectedSid = null;
        }
        else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            SelectedSid = id;
        }
        else if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            // Keep whatever the track list reports as selected.
        }

        UpdateTrackSelectionFlags();
        UpdateActiveSubtitlePath();
        Notify(PlaybackStateChange.Tracks);
    }

    private void ApplyAid(JsonElement? value)
    {
        if (value is null)
        {
            return;
        }

        var text = Json.ToText(value).Trim();
        if (text.Equals("no", StringComparison.OrdinalIgnoreCase) || text.Length == 0)
        {
            SelectedAid = null;
        }
        else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            SelectedAid = id;
        }

        UpdateTrackSelectionFlags();
        Notify(PlaybackStateChange.Tracks);
    }

    private void UpdateTrackSelectionFlags()
    {
        for (var i = 0; i < SubtitleTracks.Count; i++)
        {
            var track = SubtitleTracks[i];
            var selected = SelectedSid is not null && track.Id == SelectedSid.Value;
            if (track.Selected != selected)
            {
                SubtitleTracks[i] = CloneTrack(track, selected);
            }
        }

        for (var i = 0; i < AudioTracks.Count; i++)
        {
            var track = AudioTracks[i];
            var selected = SelectedAid is not null && track.Id == SelectedAid.Value;
            if (track.Selected != selected)
            {
                AudioTracks[i] = CloneTrack(track, selected);
            }
        }
    }

    private static TrackInfo CloneTrack(TrackInfo t, bool selected) => new()
    {
        Id = t.Id,
        Type = t.Type,
        Title = t.Title,
        Lang = t.Lang,
        Codec = t.Codec,
        CodecDescription = t.CodecDescription,
        Channels = t.Channels,
        Selected = selected,
        External = t.External,
        IsDefault = t.IsDefault,
        FilePath = t.FilePath
    };

    // =====================================================================
    // Subtitle automation and captions
    // =====================================================================

    private void CancelSubtitleFlow()
    {
        _subtitleFlowGeneration++;
        var cts = _subtitleFlowCts;
        _subtitleFlowCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void StartSubtitleAutomation()
    {
        CancelSubtitleFlow();
        if (EditorHold)
        {
            _autoSubtitleLoaded = false;
            return;
        }

        _autoSubtitleLoaded = false;
        _subsManuallyDisabled = false;
        _speechFallbackAttempted = false;

        var cts = new CancellationTokenSource();
        _subtitleFlowCts = cts;
        var generation = _subtitleFlowGeneration;
        _ = RunSubtitleFlowAsync(cts, generation);
    }

    private async Task RunSubtitleFlowAsync(CancellationTokenSource cts, int generation)
    {
        var token = cts.Token;
        try
        {
            if (_settings.AutoLoadBuiltInSubtitles && _autoSubtitleCandidate is { } candidate)
            {
                try
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                    if (generation != _subtitleFlowGeneration || !HasMedia || EditorHold)
                    {
                        return;
                    }

                    if (SubtitleTracks.Count == 0)
                    {
                        var path = await _builtInSubtitles.DownloadAsync(candidate, _currentPlaybackHeaders, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (generation != _subtitleFlowGeneration || !HasMedia || EditorHold)
                        {
                            return;
                        }

                        if (SubtitleCueService.IsTextSubtitlePath(path))
                        {
                            _lastAttachedTextPath = path;
                        }

                        _saveSubtitlePrefsOnTrackRefresh = true;
                        await _engine.SubAddAsync(path).ConfigureAwait(true);
                        _autoSubtitleLoaded = true;
                        UpdateActiveSubtitlePath();
                        RaiseNotice("Subtitles loaded: " + candidate.DisplayLabel, 4);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is MediaResolutionException or IOException or InvalidOperationException or TimeoutException or ObjectDisposedException or HttpRequestException)
                {
                    // The site subtitle could not be loaded. The fallback decision below still runs.
                }
            }

            // Give mpv's track-list event (and any subtitle just added) time to arrive.
            await Task.Delay(900, token).ConfigureAwait(false);
            if (generation != _subtitleFlowGeneration || !HasMedia || EditorHold)
            {
                return;
            }

            if (SubtitleTracks.Count > 0 || _autoSubtitleLoaded || _titlePrefs?.SubtitlesOff == true)
            {
                return;
            }

            if (!_settings.SpeechFallbackEnabled || _subsManuallyDisabled || EditorHold)
            {
                return;
            }

            if (_speechFallbackAttempted || _speech.IsRunning)
            {
                return;
            }

            _speechFallbackAttempted = true;
            await StartSpeechFallbackAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_subtitleFlowCts, cts))
            {
                _subtitleFlowCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task StartSpeechFallbackAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_speech.IsRunning || EditorHold)
        {
            return;
        }

        var serverReady = SpeechSetup.IsServerPresent(_settings);
        var modelReady = SpeechSetup.IsModelPresent(_settings);
        if (!serverReady || !modelReady)
        {
            var missing = !serverReady ? SpeechSetup.ServerFileName : SpeechSetup.ModelFileName;
            RaiseNotice($"No subtitles found. Local speech captions need {missing}. Set up Speech captions in Settings.", 7);
            return;
        }

        RaiseNotice("No subtitles found. Starting local speech captions on this PC…", 5);
        try
        {
            await _speech.StartAsync(_settings, () => Position, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SpeechCaptionException ex)
        {
            if (!_disposed)
            {
                RaiseNotice(Shorten(ex.Message, 200), 8);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or ObjectDisposedException)
        {
            if (!_disposed)
            {
                RaiseNotice("Local speech captions could not start: " + Shorten(ex.Message, 160), 8);
            }
        }
    }

    private async Task StopSpeechCaptionsAsync()
    {
        try
        {
            await _speech.StopAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private void Speech_CueAdded(SpeechCue cue)
    {
        PostToUi(() => _ = AttachSpeechCueAsync(cue));
    }

    private async Task AttachSpeechCueAsync(SpeechCue cue)
    {
        if (_disposed || !HasMedia || EditorHold)
        {
            return;
        }

        try
        {
            if (cue.FirstCue)
            {
                if (SubtitleCueService.IsTextSubtitlePath(cue.SrtPath))
                {
                    _lastAttachedTextPath = cue.SrtPath;
                    _saveSubtitlePrefsOnTrackRefresh = true;
                }

                await _engine.SubAddAsync(cue.SrtPath).ConfigureAwait(true);
                UpdateActiveSubtitlePath();
            }
            else
            {
                await _engine.SubReloadAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is MediaResolutionException or IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void Speech_CaptioningFailed(string message)
    {
        PostToUi(() =>
        {
            if (!_disposed)
            {
                RaiseNotice(message, 7);
            }
        });
    }

    private TrackInfo? PickPreferredSubtitleTrack(IEnumerable<TrackInfo> tracks)
    {
        var list = tracks.ToList();
        if (list.Count == 0)
        {
            return null;
        }

        var preferred = (_settings.SubtitleLanguage ?? "").Trim().ToLowerInvariant();
        if (preferred.Length > 0 && preferred != "auto")
        {
            var match = list.FirstOrDefault(t => LanguageCodes.Matches(t.Lang, preferred));
            if (match is not null)
            {
                return match;
            }
        }

        return list[0];
    }

    private async Task SelectEmbeddedSubtitleAsync(int trackId)
    {
        try
        {
            SelectedSid = trackId;
            UpdateTrackSelectionFlags();
            UpdateActiveSubtitlePath();
            Notify(PlaybackStateChange.Tracks);
            await _engine.SetSubtitleTrackAsync(trackId).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    // =====================================================================
    // Commands
    // =====================================================================

    public Task CyclePauseAsync() => _engine.CyclePauseAsync();

    public async Task ToggleMuteAsync()
    {
        IsMuted = !IsMuted;
        Notify(PlaybackStateChange.Transport);
        await _engine.SetMuteAsync(IsMuted).ConfigureAwait(true);
    }

    public async Task SetVolumeAsync(double volume)
    {
        var value = Math.Clamp(Math.Round(volume), 0, AudioFilters.VolumeMax);
        Volume = value;
        Notify(PlaybackStateChange.Transport);
        await _engine.SetVolumeAsync(value).ConfigureAwait(true);
        if (!_applyingStoredPrefs)
        {
            SaveTitlePrefsNow();
        }
    }

    public Task ChangeVolumeAsync(double delta) => SetVolumeAsync(Volume + delta);

    public async Task SetSpeedAsync(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0)
        {
            return;
        }

        Speed = Math.Clamp(speed, 0.25, 4.0);
        Notify(PlaybackStateChange.Transport);
        await _engine.SetSpeedAsync(Speed).ConfigureAwait(true);
        if (!_applyingStoredPrefs)
        {
            SaveTitlePrefsNow();
        }
    }

    /// <summary>Sets a playback frame rate preview (1–240 fps), or null to use the video's own rate.</summary>
    public async Task SetFrameRateAsync(int? framesPerSecond)
    {
        var value = framesPerSecond is { } fps ? Math.Clamp(fps, 1, 240) : (int?)null;
        if (FrameRateOverride == value)
        {
            return;
        }

        FrameRateOverride = value;
        Notify(PlaybackStateChange.Transport);
        await _engine.SetFrameRatePreviewAsync(FrameRateOverride).ConfigureAwait(true);
        if (!_applyingStoredPrefs)
        {
            SaveTitlePrefsNow();
        }
    }

    public async Task SeekRelativeAsync(double seconds)
    {
        if (_disposed || !HasMedia || IsEnded || !double.IsFinite(seconds) || seconds == 0)
        {
            return;
        }

        var rawTarget = Position + seconds;
        var target = Duration > 0 ? Math.Clamp(rawTarget, 0, Duration) : Math.Max(0, rawTarget);
        if (Math.Abs(target - Position) < 0.0001)
        {
            return;
        }

        Position = target;
        Notify(PlaybackStateChange.Timeline);
        if (Duration > 0 && (rawTarget >= Duration || rawTarget <= 0))
        {
            // A skip that reaches or crosses an edge must seek to the clamped time. A relative seek past
            // the duration made mpv jump to the last frame while the timeline could stay at the old time.
            await _engine.SeekAbsoluteAsync(target).ConfigureAwait(true);
        }
        else
        {
            await _engine.SeekRelativeAsync(seconds).ConfigureAwait(true);
        }

        SaveResumeNow();
    }

    /// <summary>
    /// Seeks to a time. On the held last frame this clears the end state and resumes playback from
    /// the chosen time, so clicking or dragging the timeline works after a video ends.
    /// </summary>
    public async Task SeekAbsoluteAsync(double seconds)
    {
        if (_disposed || !HasMedia || !double.IsFinite(seconds))
        {
            return;
        }

        var target = Duration > 0 ? Math.Clamp(seconds, 0, Duration) : Math.Max(0, seconds);
        if (IsEnded)
        {
            if (_engine.HasActiveMedia)
            {
                await ResumeActiveFromEndAsync(target, resetBufferEnd: false).ConfigureAwait(true);
                return;
            }

            // The held-end engine is gone (for example a closed pipe): reload the current item and seek there.
            var index = _queueIndex;
            if (index < 0 || index >= _queue.Count)
            {
                return;
            }

            IsLoadingMedia = true;
            IsEnded = false;
            IsPaused = false;
            Position = target;
            _pendingResumeSeconds = target;
            _pendingResumeNotice = false;
            _currentPlaybackHeaders = _lastAttemptHeaders;
            _suppressResumeOnce = true;
            _resumeDecisionDoneForLoad = false;
            ResetShuffleBagFor(index);
            Notify(PlaybackStateChange.All);
            var cts = ReplaceOperation();
            var token = cts.Token;
            try
            {
                await PlayQueueEntryAsync(index, _currentPlaybackHeaders, token, _lastAttemptQuality).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
            {
                IsLoadingMedia = false;
                EndLinkLoadWatch();
                RaiseFailed(ex);
            }

            return;
        }

        Position = target;
        Notify(PlaybackStateChange.Timeline);
        await _engine.SeekAbsoluteAsync(target).ConfigureAwait(true);
        SaveResumeNow();
    }

    /// <summary>Frame-accurate seek (mpv absolute+exact). Clears the ended state when used on the held last frame.</summary>
    public async Task SeekExactAsync(double seconds)
    {
        if (_disposed || !HasMedia || !double.IsFinite(seconds))
        {
            return;
        }

        var target = Duration > 0 ? Math.Clamp(seconds, 0, Duration) : Math.Max(0, seconds);
        if (IsEnded)
        {
            IsEnded = false;
        }

        Position = target;
        Notify(PlaybackStateChange.Timeline | PlaybackStateChange.Transport);
        await _engine.SeekExactAsync(target).ConfigureAwait(true);
        SaveResumeNow();
    }

    /// <summary>Asks mpv for the exact current time; falls back to the last polled position.</summary>
    public async Task<double> GetExactPositionAsync()
    {
        if (_disposed || !HasMedia)
        {
            return Position;
        }

        try
        {
            var exact = await _engine.GetTimePosAsync().ConfigureAwait(true);
            if (exact is { } value && double.IsFinite(value) && value >= 0)
            {
                return Duration > 0 ? Math.Clamp(value, 0, Duration) : value;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }

        return Position;
    }

    public async Task SetPausedAsync(bool paused)
    {
        if (_disposed || !HasMedia)
        {
            return;
        }

        if (!paused && IsEnded)
        {
            IsEnded = false;
        }

        IsPaused = paused;
        Notify(PlaybackStateChange.Transport);
        await _engine.SetPauseAsync(paused).ConfigureAwait(true);
        if (paused)
        {
            SaveResumeNow();
        }
        else
        {
            _lastResumeSaveTick = Environment.TickCount64;
        }
    }

    /// <summary>Home key: restarts the item from 0 (replays when the last frame is held).</summary>
    public async Task RestartFromBeginningAsync()
    {
        if (_disposed || !HasMedia)
        {
            return;
        }

        if (IsEnded)
        {
            await ReplayAsync().ConfigureAwait(true);
            return;
        }

        await SeekExactAsync(0).ConfigureAwait(true);
    }

    // =====================================================================
    // Editor hold, preview loop, A-B loop, chapters, audio tools, screenshot
    // =====================================================================

    /// <summary>Locks the session for Editor Mode: no queue advance, no subtitle automation, hidden subtitles, no resume saves.</summary>
    public async Task SetEditorHoldAsync(bool active)
    {
        if (_disposed)
        {
            return;
        }

        if (active)
        {
            if (HasMedia)
            {
                SaveResumeNow(immediateFlush: true);
            }

            EditorHold = true;
            SuppressQueueAdvance = true;
            CancelSubtitleFlow();
            await StopSpeechCaptionsAsync().ConfigureAwait(true);
            await _engine.SetSubVisibilityAsync(false).ConfigureAwait(true);
            // Editor preview owns the filter chain: clear playback scale and fps filters first.
            await _engine.SetPlaybackFilterSuspendedAsync(true).ConfigureAwait(true);
            return;
        }

        EditorHold = false;
        SuppressQueueAdvance = false;
        _lastResumeSaveTick = Environment.TickCount64;
        await _engine.SetSubVisibilityAsync(true).ConfigureAwait(true);
        // Restore the saved playback frame rate and quality scale filters.
        await _engine.SetPlaybackFilterSuspendedAsync(false).ConfigureAwait(true);
    }

    /// <summary>Starts speech captions again at the current position (used when Editor Mode restores an active caption session).</summary>
    public async Task<bool> RestartSpeechCaptionsAsync()
    {
        if (_disposed || !HasMedia || EditorHold || !_settings.SpeechFallbackEnabled)
        {
            return false;
        }

        if (_speech.IsRunning)
        {
            return true;
        }

        CancelSubtitleFlow();
        try
        {
            await _speech.StartAsync(_settings, () => Position, CancellationToken.None).ConfigureAwait(true);
            return _speech.IsRunning;
        }
        catch (Exception ex) when (ex is SpeechCaptionException or IOException or InvalidOperationException or HttpRequestException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Editor preview loop: drives mpv ab-loop directly and never changes the player's A-B loop state.</summary>
    public Task SetPreviewLoopAsync(double? a, double? b) => _engine.SetAbLoopAsync(a, b);

    /// <summary>Editor preview layer: sets mpv hwdec, video-crop and vf together. Null clears the property.</summary>
    public async Task SetEditorPreviewAsync(string? videoCrop, string? videoFilter, bool softwareDecode)
    {
        if (_disposed)
        {
            return;
        }

        // Software filters need software frames, so hwdec changes first (like the local scale cap).
        await _engine.SetHwdecAsync(softwareDecode ? "no" : "auto-safe").ConfigureAwait(true);
        await _engine.SetVideoCropAsync(videoCrop).ConfigureAwait(true);
        await _engine.SetVideoFilterAsync(videoFilter).ConfigureAwait(true);
    }

    public async Task SetLoopAAsync()
    {
        if (_disposed || !HasMedia || Duration <= 0)
        {
            return;
        }

        var position = Math.Round(await GetExactPositionAsync().ConfigureAwait(true), 3);
        LoopA = position;
        var cleared = false;
        if (LoopB is { } b && position >= b)
        {
            LoopB = null;
            cleared = true;
        }

        await _engine.SetAbLoopAsync(LoopA, LoopB).ConfigureAwait(true);
        Notify(PlaybackStateChange.Loops);
        var stamp = FormatLoopTime(position);
        if (cleared)
        {
            RaiseNotice($"A set at {stamp}. B was cleared because it is before A.", 5);
        }
        else
        {
            RaiseNotice($"A set at {stamp}", 2.5);
        }
    }

    public async Task SetLoopBAsync()
    {
        if (_disposed || !HasMedia || Duration <= 0)
        {
            return;
        }

        if (LoopA is not { } a)
        {
            RaiseNotice("Set A first (A).", 3);
            return;
        }

        var position = Math.Round(await GetExactPositionAsync().ConfigureAwait(true), 3);
        if (position <= a + 0.05)
        {
            RaiseNotice("B must be after A.", 3);
            return;
        }

        LoopB = position;
        await _engine.SetAbLoopAsync(LoopA, LoopB).ConfigureAwait(true);
        Notify(PlaybackStateChange.Loops);
        RaiseNotice($"A–B loop: {FormatLoopTime(a)} – {FormatLoopTime(position)} (X clears)", 3.5);
    }

    public async Task ClearLoopAsync()
    {
        if (_disposed || (LoopA is null && LoopB is null))
        {
            return;
        }

        LoopA = null;
        LoopB = null;
        await _engine.SetAbLoopAsync(null, null).ConfigureAwait(true);
        Notify(PlaybackStateChange.Loops);
        RaiseNotice("A–B loop cleared.", 2.5);
    }

    public async Task RestoreLoopAsync(double? a, double? b)
    {
        if (_disposed)
        {
            return;
        }

        LoopA = a;
        LoopB = b;
        await _engine.SetAbLoopAsync(a, b).ConfigureAwait(true);
        Notify(PlaybackStateChange.Loops);
    }

    private static string FormatClock(double seconds)
    {
        var total = (long)Math.Max(0, Math.Floor(seconds));
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}");
    }

    private static string FormatLoopTime(double seconds)
    {
        var totalTenths = (int)Math.Round(Math.Max(0, seconds) * 10.0);
        var hours = totalTenths / 36000;
        var minutes = totalTenths % 36000 / 600;
        var wholeSeconds = totalTenths % 600 / 10;
        var tenths = totalTenths % 10;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{wholeSeconds:00}.{tenths}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{wholeSeconds:00}.{tenths}");
    }

    public async Task<bool> NextChapterAsync()
    {
        if (_disposed || !HasMedia || Chapters.Count == 0)
        {
            return false;
        }

        var position = Position;
        var next = Chapters.Where(c => c.StartSeconds > position + 1.0).OrderBy(c => c.StartSeconds).FirstOrDefault();
        if (next is null)
        {
            return false;
        }

        await SeekExactAsync(next.StartSeconds).ConfigureAwait(true);
        RaiseNotice("Chapter: " + ChapterLabel(next), 2.5);
        return true;
    }

    public async Task<bool> PreviousChapterAsync()
    {
        if (_disposed || !HasMedia || Chapters.Count == 0)
        {
            return false;
        }

        var position = Position;
        var previous = Chapters.Where(c => c.StartSeconds < position - 1.0).OrderByDescending(c => c.StartSeconds).FirstOrDefault();
        if (previous is null)
        {
            await SeekExactAsync(0).ConfigureAwait(true);
            RaiseNotice("Start of video", 2);
            return true;
        }

        await SeekExactAsync(previous.StartSeconds).ConfigureAwait(true);
        RaiseNotice("Chapter: " + ChapterLabel(previous), 2.5);
        return true;
    }

    public async Task SetAudioEqAsync(string preset)
    {
        _audioEqPreset = AudioFilters.ParsePreset(preset);
        await ApplyAudioFilterAsync().ConfigureAwait(true);
    }

    public async Task SetAudioNormalizeAsync(bool normalize)
    {
        _audioNormalize = normalize;
        await ApplyAudioFilterAsync().ConfigureAwait(true);
    }

    public async Task TakeScreenshotAsync(string filePath)
    {
        if (_disposed || !HasMedia || !HasVideo)
        {
            throw new InvalidOperationException("There is no video frame to capture.");
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Choose a file name for the screenshot.", nameof(filePath));
        }

        await _engine.ScreenshotAsync(filePath).ConfigureAwait(true);
    }

    public async Task SetSubDelayAsync(double seconds)
    {
        SubDelay = NormalizeSubDelay(seconds);
        Notify(PlaybackStateChange.Delays);
        await _engine.SetSubDelayAsync(SubDelay).ConfigureAwait(true);
    }

    public async Task SetAudioDelayAsync(double seconds)
    {
        AudioDelay = NormalizeAudioDelay(seconds);
        Notify(PlaybackStateChange.Delays);
        await _engine.SetAudioDelayAsync(AudioDelay).ConfigureAwait(true);
    }

    public void ApplyQueueMode(RepeatMode repeat, bool shuffle)
    {
        var changed = RepeatMode != repeat || Shuffle != shuffle;
        var shuffleChanged = Shuffle != shuffle;
        RepeatMode = repeat;
        Shuffle = shuffle;
        if (shuffleChanged)
        {
            ResetShuffleBagFor(_queueIndex);
            _shuffleCycleWrapped = false;
        }

        if (changed)
        {
            RaiseQueueModeChanged();
        }
    }

    public void CycleRepeatMode()
    {
        RepeatMode = RepeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off
        };
        RaiseQueueModeChanged();
    }

    public void ToggleShuffle()
    {
        Shuffle = !Shuffle;
        ResetShuffleBagFor(_queueIndex);
        RaiseQueueModeChanged();
    }

    public void SetAutoNext(bool enabled)
    {
        AutoNext = enabled;
    }

    public Task PlayNextAsync() => PlayRelativeQueueAsync(1);

    public Task PlayPreviousAsync() => PlayRelativeQueueAsync(-1);

    private async Task PlayRelativeQueueAsync(int step)
    {
        if (_disposed || IsLoadingMedia || _queue.Count == 0)
        {
            return;
        }

        var current = _queueIndex;
        if (current < 0 || current >= _queue.Count)
        {
            return;
        }

        var target = current + step;
        if (target < 0)
        {
            if (RepeatMode != RepeatMode.All)
            {
                return;
            }

            target = _queue.Count - 1;
        }
        else if (target >= _queue.Count)
        {
            if (RepeatMode != RepeatMode.All)
            {
                return;
            }

            target = 0;
        }

        await PlayQueueIndexAsync(target).ConfigureAwait(true);
    }

    public PreviewSourceInfo? GetPreviewSource()
    {
        if (_disposed || !HasMedia || IsPipeFallbackActive)
        {
            return null;
        }

        if (IsLocalPlayback)
        {
            var path = _lastAttemptInput;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return new PreviewSourceInfo(Path.GetFullPath(path), PlaybackHeaders.Empty, false);
            }

            return null;
        }

        if (_isLiveSource || string.IsNullOrWhiteSpace(_resolvedStreamUrl))
        {
            return null;
        }

        return new PreviewSourceInfo(_resolvedStreamUrl, _resolvedHeaders, true);
    }

    /// <summary>Writes the saved resume position and flushes the title store to disk (window close, stop).</summary>
    public async Task FlushStateAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (HasMedia && !IsEnded && !EditorHold && _settings.RememberPlaybackState)
        {
            SaveResumeNow(immediateFlush: false);
        }

        CancelPendingTitleFlush();
        try
        {
            await _titleState.SaveAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>Moves one frame and leaves playback paused. The window shows the skip indicator.</summary>
    public async Task StepFrameAsync(bool forward)
    {
        if (!HasMedia || IsEnded || !HasVideo)
        {
            return;
        }

        if (!IsPaused)
        {
            IsPaused = true;
            Notify(PlaybackStateChange.Transport);
        }

        await _engine.StepFrameAsync(forward).ConfigureAwait(true);
    }

    /// <summary>Remembers a resolution cap from its pixel height and previews it on the playing media.</summary>
    public Task SetLocalResolutionAsync(int? maxHeight) =>
        SetPlaybackQualityAsync(VideoQualityExtensions.FromTargetHeight(maxHeight is > 0 ? maxHeight : null));

    /// <summary>
    /// Previews a resolution choice on the media that is playing now, like a video site quality
    /// menu. Local files and direct links get a live scale filter (no reload, no position jump).
    /// yt-dlp links are resolved again at the chosen quality and resume at the current position.
    /// </summary>
    public async Task SetPlaybackQualityAsync(VideoQuality quality)
    {
        if (_disposed)
        {
            return;
        }

        var maxHeight = quality.TargetHeight();
        if (quality != VideoQuality.AudioOnly)
        {
            _lastAttemptQuality = quality;
        }

        // Audio Only shares a null height with Best/Source, so compare the full choice:
        // streaming links must still reload between Best and Audio Only.
        if (_requestedQuality == quality && _localTargetHeight == maxHeight)
        {
            return;
        }

        _requestedQuality = quality;
        _localTargetHeight = maxHeight;

        if (IsLoadingMedia && IsStreamingSource && !IsLocalPlayback && !IsPipeFallbackActive)
        {
            // A link is still resolving or opening: reload it at this choice as soon as it opens.
            _pendingQualityAfterLoad = quality;
            return;
        }

        if (!HasMedia)
        {
            return;
        }

        PlaybackDiagnostics.Log("scale", $"requested {quality.Label()} ({(maxHeight is null ? "source" : maxHeight.Value + "p")}) local={IsLocalPlayback} pipe={IsPipeFallbackActive} loading={IsLoadingMedia}");

        if (IsLocalPlayback || IsPipeFallbackActive)
        {
            await _engine.SetVideoScaleAsync(maxHeight).ConfigureAwait(true);
            return;
        }

        var index = _queueIndex;
        if (index < 0 || index >= _queue.Count || _queue[index].IsLocal)
        {
            // Direct link: there is no format list to resolve again, so cap the picture live.
            await _engine.SetVideoScaleAsync(quality == VideoQuality.AudioOnly ? null : maxHeight).ConfigureAwait(true);
            return;
        }

        await ReloadActiveQueueEntryForQualityAsync(quality).ConfigureAwait(true);
    }

    private async Task ReloadActiveQueueEntryForQualityAsync(VideoQuality quality)
    {
        var index = _queueIndex;
        if (_disposed || index < 0 || index >= _queue.Count || _queue[index].IsLocal || IsPipeFallbackActive)
        {
            return;
        }

        var cts = ReplaceOperation();
        var token = cts.Token;
        _pendingResumeSeconds = IsEnded ? 0 : Position;
        _suppressResumeOnce = false;
        _resumeDecisionDoneForLoad = false;
        LoopA = null;
        LoopB = null;
        IsLoadingMedia = true;
        IsEnded = false;
        Notify(PlaybackStateChange.All);
        try
        {
            await PlayQueueEntryAsync(index, _lastAttemptHeaders, token, quality).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
        {
            IsLoadingMedia = false;
            EndLinkLoadWatch();
            RaiseFailed(ex);
        }
    }

    private async Task SeekQuietlyAsync(double target)
    {
        try
        {
            await _engine.SeekAbsoluteAsync(target).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Starts the current item again from the beginning after it ended.</summary>
    public async Task ReplayAsync()
    {
        PlaybackDiagnostics.Log("replay", FormattableString.Invariant(
            $"request hasMedia={HasMedia} ended={IsEnded} paused={IsPaused} active={_engine.HasActiveMedia} loading={IsLoadingMedia} pipe={IsPipeFallbackActive} index={_queueIndex} count={_queue.Count}"));
        if (_disposed || !HasMedia || !IsEnded)
        {
            return;
        }

        var index = _queueIndex;
        var cts = ReplaceOperation();
        var token = cts.Token;

        // Standard mpv keeps the file open (--keep-open=yes): seek back and play in place.
        // This also covers direct links and a current item whose queue row was removed.
        if (_engine.HasActiveMedia)
        {
            await ResumeActiveFromEndAsync(0, resetBufferEnd: true).ConfigureAwait(true);
            PlaybackDiagnostics.Log("replay", FormattableString.Invariant(
                $"in-place replay finished at {Position:0.0}s paused={IsPaused} ended={IsEnded} buffering={Buffering}"));
            return;
        }

        if (index < 0 || index >= _queue.Count)
        {
            PlaybackDiagnostics.Log("replay", "no open player and no queue row to reload");
            return;
        }

        // Pipe fallback (or a closed session) must load the item again at 0 (never at a saved resume).
        IsLoadingMedia = true;
        _currentPlaybackHeaders = _lastAttemptHeaders;
        _suppressResumeOnce = true;
        _resumeDecisionDoneForLoad = false;
        ResetShuffleBagFor(index);
        Notify(PlaybackStateChange.All);
        try
        {
            await PlayQueueEntryAsync(index, _currentPlaybackHeaders, token, _lastAttemptQuality).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
        {
            IsLoadingMedia = false;
            EndLinkLoadWatch();
            RaiseFailed(ex);
        }
    }

    /// <summary>
    /// Goes back a number of seconds after the last frame was reached, then resumes playback.
    /// The left arrow and the back skip button use this so seeking still works at the end.
    /// </summary>
    public async Task SeekBackFromEndAsync(double seconds)
    {
        if (_disposed || !HasMedia || !IsEnded || seconds <= 0 || !double.IsFinite(seconds))
        {
            return;
        }

        if (!_engine.HasActiveMedia)
        {
            await ReplayAsync().ConfigureAwait(true);
            return;
        }

        var duration = Duration > 0.05 ? Duration : Position;
        var target = Math.Max(0, duration - seconds);
        await ResumeActiveFromEndAsync(target, resetBufferEnd: false).ConfigureAwait(true);
    }

    /// <summary>Seeks the held last frame to a target time and resumes playback.</summary>
    private async Task ResumeActiveFromEndAsync(double target, bool resetBufferEnd)
    {
        IsEnded = false;
        IsPaused = false;
        Position = target;
        BufferStart = 0;
        BufferEnd = resetBufferEnd ? 0 : Math.Max(BufferEnd, target);
        BufferRanges = BufferEnd > 0 ? new[] { new BufferRange(0, BufferEnd) } : Array.Empty<BufferRange>();
        Notify(PlaybackStateChange.All);
        try
        {
            await _engine.SeekAbsoluteAsync(target).ConfigureAwait(true);
            await _engine.SetPauseAsync(false).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
            PlaybackDiagnostics.Log("replay", $"resume from the end failed: {ex.GetType().Name}: {ex.Message}");
        }

        StartSubtitleAutomation();
    }

    // =====================================================================
    // Queue access for the Library window
    // =====================================================================

    public IReadOnlyList<QueueItemInfo> GetQueueItems()
    {
        var items = new List<QueueItemInfo>(_queue.Count);
        for (var i = 0; i < _queue.Count; i++)
        {
            var entry = _queue[i];
            items.Add(new QueueItemInfo(i, entry.Title, entry.Location, entry.IsLocal, i == _queueIndex));
        }

        return items;
    }

    /// <summary>Appends local files or folders to the current queue without stopping playback.</summary>
    public Task<int> AddLocalInputsAsync(IReadOnlyList<string> rawInputs) =>
        InsertLocalInputsAsync(rawInputs, _queue.Count);

    /// <summary>Auto playlist: keeps the current queue, appends new local inputs and starts the first new item.
    /// Returns false when nothing local was added or no video is loaded yet.</summary>
    public async Task<bool> AppendAndPlayLocalInputsAsync(IReadOnlyList<string> rawInputs)
    {
        if (_disposed || IsLoadingMedia || !HasMedia)
        {
            return false;
        }

        var entries = new List<QueueEntry>();
        foreach (var raw in rawInputs ?? Array.Empty<string>())
        {
            var value = (raw ?? "").Trim().Trim('"');
            if (!IsLocalPathInput(value))
            {
                continue;
            }

            var intake = MediaIntake.Resolve(new[] { value });
            if (!intake.IsValid)
            {
                continue;
            }

            foreach (var item in intake.Queue)
            {
                entries.Add(new QueueEntry(item.Location, item.Title, true, item.HostLabel));
            }
        }

        if (entries.Count == 0)
        {
            return false;
        }

        var firstNew = _queue.Count;
        _queue.AddRange(entries);
        _queueModeHasQueue = _queue.Count > 1;
        ResetShuffleBagFor(_queueIndex);
        RaiseQueueChanged();
        await PlayQueueIndexAsync(firstNew).ConfigureAwait(true);
        return true;
    }

    private static bool IsLocalPathInput(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            return false;
        }

        try
        {
            return File.Exists(value) || Directory.Exists(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Inserts local files or folders at a queue position (drag and drop) without stopping playback.</summary>
    public async Task<int> InsertLocalInputsAsync(IReadOnlyList<string> rawInputs, int insertIndex)
    {
        if (_disposed)
        {
            return 0;
        }

        var entries = new List<QueueEntry>();
        foreach (var raw in rawInputs ?? Array.Empty<string>())
        {
            var intake = MediaIntake.Resolve(new[] { raw });
            if (!intake.IsValid)
            {
                continue;
            }

            foreach (var item in intake.Queue)
            {
                entries.Add(new QueueEntry(item.Location, item.Title, true, item.HostLabel));
            }
        }

        if (entries.Count == 0)
        {
            return 0;
        }

        insertIndex = Math.Clamp(insertIndex, 0, _queue.Count);
        _queue.InsertRange(insertIndex, entries);
        if (_queueIndex >= insertIndex)
        {
            _queueIndex += entries.Count;
        }

        if (_detachedNextIndex >= insertIndex)
        {
            _detachedNextIndex += entries.Count;
        }

        _queueModeHasQueue = _queue.Count > 1;
        ResetShuffleBagFor(_queueIndex);
        RaiseQueueChanged();
        if (!HasMedia && !IsLoadingMedia && _queueIndex < 0)
        {
            await PlayQueueIndexAsync(insertIndex).ConfigureAwait(true);
        }

        return entries.Count;
    }

    /// <summary>Moves a queue row to a new index. The current item stays current.</summary>
    public void MoveQueueIndex(int fromIndex, int toIndex)
    {
        if (_disposed || fromIndex < 0 || fromIndex >= _queue.Count || _queue.Count < 2)
        {
            return;
        }

        toIndex = Math.Clamp(toIndex, 0, _queue.Count - 1);
        if (fromIndex == toIndex)
        {
            return;
        }

        var entry = _queue[fromIndex];
        _queue.RemoveAt(fromIndex);
        _queue.Insert(toIndex, entry);

        if (_queueIndex == fromIndex)
        {
            _queueIndex = toIndex;
        }
        else if (fromIndex < _queueIndex && toIndex >= _queueIndex)
        {
            _queueIndex--;
        }
        else if (fromIndex > _queueIndex && toIndex <= _queueIndex)
        {
            _queueIndex++;
        }

        if (_detachedNextIndex >= 0)
        {
            if (_detachedNextIndex == fromIndex)
            {
                _detachedNextIndex = toIndex;
            }
            else if (fromIndex < _detachedNextIndex && toIndex >= _detachedNextIndex)
            {
                _detachedNextIndex--;
            }
            else if (fromIndex > _detachedNextIndex && toIndex <= _detachedNextIndex)
            {
                _detachedNextIndex++;
            }
        }

        _queueModeHasQueue = _queue.Count > 1;
        ResetShuffleBagFor(_queueIndex);
        RaiseQueueChanged();
    }

    /// <summary>Stops the current item, keeps the queue, and plays the queued item at <paramref name="index"/>.</summary>
    public async Task PlayQueueIndexAsync(int index)
    {
        if (_disposed || index < 0 || index >= _queue.Count)
        {
            return;
        }

        if (HasMedia)
        {
            SaveResumeNow();
        }

        var cts = ReplaceOperation();
        var token = cts.Token;
        CancelExternalAudio();
        IsLoadingMedia = true;
        try
        {
            await _engine.StopAsync().ConfigureAwait(true);
            await StopSpeechCaptionsAsync().ConfigureAwait(true);
            _openSubtitles.DeleteAllTempFiles();
            _builtInSubtitles.DeleteAllTempFiles();
            if (_sessionConfigDirty)
            {
                await _engine.RecycleIdleStandardSessionAsync().ConfigureAwait(true);
                _sessionConfigDirty = false;
            }

            ResetPlaybackStateForNewMedia();
            _queueModeHasQueue = _queue.Count > 1;
            _suppressResumeOnce = false;
            ResetShuffleBagFor(index);
            await PlayQueueEntryAsync(index, _lastAttemptHeaders, token, _lastAttemptQuality).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsCurrentOperation(cts) && !token.IsCancellationRequested)
        {
            IsLoadingMedia = false;
            EndLinkLoadWatch();
            RaiseFailed(ex);
        }
    }

    /// <summary>Removes a queue row. Playback of the current item continues.</summary>
    public void RemoveQueueIndex(int index)
    {
        if (index < 0 || index >= _queue.Count)
        {
            return;
        }

        _queue.RemoveAt(index);
        if (_queue.Count == 0)
        {
            _queueIndex = -1;
            _detachedNextIndex = -1;
            _queueModeHasQueue = false;
        }
        else
        {
            if (_queueIndex >= 0)
            {
                if (index < _queueIndex)
                {
                    _queueIndex--;
                }
                else if (index == _queueIndex)
                {
                    // The playing media stays active with no row pointing at it. When it ends,
                    // continue with the row that followed it, if there is one.
                    _queueIndex = -1;
                    _detachedNextIndex = index < _queue.Count ? index : -1;
                }
            }

            if (_detachedNextIndex >= 0)
            {
                if (_detachedNextIndex > index)
                {
                    _detachedNextIndex--;
                }
                else if (_detachedNextIndex == index && index >= _queue.Count)
                {
                    _detachedNextIndex = -1;
                }
            }

            if (_queueIndex >= _queue.Count)
            {
                _queueIndex = _queue.Count - 1;
            }

            _queueModeHasQueue = _queue.Count > 1;
        }

        ResetShuffleBagFor(_queueIndex);
        RaiseQueueChanged();
    }

    public async Task SelectSubtitleTrackAsync(int trackId)
    {
        _subsManuallyDisabled = false;
        _lastAttachedTextPath = "";
        _saveSubtitlePrefsOnTrackRefresh = false;
        SelectedSid = trackId;
        UpdateTrackSelectionFlags();
        UpdateActiveSubtitlePath();
        Notify(PlaybackStateChange.Tracks);
        await _engine.SetSubtitleTrackAsync(trackId).ConfigureAwait(true);
        SaveTitlePrefsNow();
    }

    public async Task TurnSubtitlesOffAsync()
    {
        _subsManuallyDisabled = true;
        _lastAttachedTextPath = "";
        _saveSubtitlePrefsOnTrackRefresh = false;
        SelectedSid = null;
        UpdateTrackSelectionFlags();
        UpdateActiveSubtitlePath();
        Notify(PlaybackStateChange.Tracks);
        CancelSubtitleFlow();
        await StopSpeechCaptionsAsync().ConfigureAwait(true);
        if (HasMedia)
        {
            await _engine.SetSubtitleTrackAsync(null).ConfigureAwait(true);
        }

        SaveTitlePrefsNow();
    }

    public async Task LoadSubtitleFileAsync(string path)
    {
        _subsManuallyDisabled = false;
        if (SubtitleCueService.IsTextSubtitlePath(path))
        {
            try
            {
                _lastAttachedTextPath = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _lastAttachedTextPath = path;
            }
        }

        _saveSubtitlePrefsOnTrackRefresh = true;
        UpdateActiveSubtitlePath();
        await _engine.SubAddAsync(path).ConfigureAwait(true);
        SaveTitlePrefsNow();
    }

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchOpenSubtitlesAsync(string query, string language, CancellationToken cancellationToken)
    {
        if (HasStoredCredentials(_settings) && !OpenSubtitlesService.HasValidCachedToken(_settings))
        {
            await _openSubtitles.EnsureBearerTokenAsync(_settings, forceLogin: false, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var results = await _openSubtitles.SearchAsync(_settings, query, language, cancellationToken).ConfigureAwait(false);
        return results.Take(30).ToList();
    }

    public async Task AttachOpenSubtitleAsync(SubtitleSearchResult result, CancellationToken cancellationToken)
    {
        var downloadedPath = await _openSubtitles.DownloadAsync(_settings, result, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _subsManuallyDisabled = false;
            if (SubtitleCueService.IsTextSubtitlePath(downloadedPath))
            {
                _lastAttachedTextPath = downloadedPath;
            }

            _saveSubtitlePrefsOnTrackRefresh = true;
            UpdateActiveSubtitlePath();
            await _engine.SubAddAsync(downloadedPath).ConfigureAwait(true);
            SaveTitlePrefsNow();
        }
        catch
        {
            _openSubtitles.DeleteTempFile(downloadedPath);
            throw;
        }
    }

    private static bool HasStoredCredentials(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.OpenSubtitlesUsername) && !string.IsNullOrEmpty(settings.OpenSubtitlesPassword);

    public async Task ChangeSubDelayAsync(double delta)
    {
        SubDelay = NormalizeSubDelay(SubDelay + delta);
        Notify(PlaybackStateChange.Delays);
        await _engine.SetSubDelayAsync(SubDelay).ConfigureAwait(true);
    }

    public async Task ResetSubDelayAsync()
    {
        SubDelay = 0;
        Notify(PlaybackStateChange.Delays);
        await _engine.SetSubDelayAsync(0).ConfigureAwait(true);
    }

    public async Task SelectAudioTrackAsync(int trackId)
    {
        SelectedAid = trackId;
        UpdateTrackSelectionFlags();
        Notify(PlaybackStateChange.Tracks);
        await _engine.SetAudioTrackAsync(trackId).ConfigureAwait(true);
        SaveTitlePrefsNow();
    }

    public async Task ChangeAudioDelayAsync(double delta)
    {
        AudioDelay = NormalizeAudioDelay(AudioDelay + delta);
        Notify(PlaybackStateChange.Delays);
        await _engine.SetAudioDelayAsync(AudioDelay).ConfigureAwait(true);
    }

    public async Task ResetAudioDelayAsync()
    {
        AudioDelay = 0;
        Notify(PlaybackStateChange.Delays);
        await _engine.SetAudioDelayAsync(0).ConfigureAwait(true);
    }

    private static double NormalizeSubDelay(double value)
    {
        var rounded = Math.Round(value * 20.0) / 20.0;
        rounded = Math.Clamp(rounded, -600.0, 600.0);
        return Math.Abs(rounded) < 0.0005 ? 0.0 : rounded;
    }

    private static double NormalizeAudioDelay(double value)
    {
        var rounded = Math.Round(value * 20.0) / 20.0;
        rounded = Math.Clamp(rounded, -600.0, 600.0);
        return Math.Abs(rounded) < 0.0005 ? 0.0 : rounded;
    }

    public async Task AddExternalAudioAsync(string rawInput, PlaybackHeaders headers)
    {
        if (!HasMedia)
        {
            throw new InvalidOperationException("Start a video first, then add an external audio source.");
        }

        var classified = UrlInspector.Classify(rawInput);
        if (!classified.IsPlayable)
        {
            throw new MediaResolutionException(classified.Error ?? "Enter a link or audio file path.");
        }

        CancelExternalAudio();
        var cts = new CancellationTokenSource();
        _externalAudioCts = cts;
        var token = cts.Token;
        var cleanHeaders = headers.Sanitized();

        try
        {
            string source;
            if (classified.IsDirect)
            {
                source = classified.Location;
            }
            else
            {
                var currentBinaries = BinaryLocator.Resolve(_settings);
                _engine.UpdateConfig(MpvLaunchConfig.FromSettings(_settings, currentBinaries));
                if (!currentBinaries.HasYtDlp)
                {
                    throw new BinaryMissingException(BinaryLocator.YtDlpFileName, "yt-dlp.exe is missing. Add it in Settings to resolve audio links.");
                }

                var result = await _ytDlp.DumpAsync(
                    currentBinaries.YtDlpPath!,
                    classified.Location,
                    cleanHeaders,
                    _settings.CookiesPath,
                    playlistMode: false,
                    _settings.LinkTimeoutSeconds,
                    token).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();

                if (result.Media is null)
                {
                    throw new MediaResolutionException("yt-dlp did not find an audio source at that link.");
                }

                var selected = FormatSelector.Select(result.Media, VideoQuality.AudioOnly);
                source = selected.PrimaryUrl;
                RaiseNotice("Attaching external audio to the current video…", 15);
            }

            if (token.IsCancellationRequested || !HasMedia)
            {
                return;
            }

            await _engine.AddExternalAudioAsync(source, headers).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            AudioDelay = 0;
            Notify(PlaybackStateChange.Delays);
        }
        finally
        {
            if (ReferenceEquals(_externalAudioCts, cts))
            {
                _externalAudioCts = null;
                cts.Dispose();
            }
        }
    }

    // =====================================================================
    // Small helpers
    // =====================================================================

    /// <summary>Starts the link-load timeout from the next loading step until the first frame or an error.</summary>
    private void BeginLinkLoadWatch()
    {
        _watchLinkLoad = true;
        RestartLinkLoadWatch();
    }

    /// <summary>Gives every loading step (link lookup, mpv open, pipe start) its own full timeout.</summary>
    private void RestartLinkLoadWatch()
    {
        if (!_watchLinkLoad || _disposed)
        {
            return;
        }

        CancelLinkLoadWatchToken();
        var generation = ++_linkLoadGeneration;
        var cts = new CancellationTokenSource();
        _linkLoadWatchCts = cts;
        _ = WatchLinkLoadAsync(generation, cts);
    }

    private void EndLinkLoadWatch()
    {
        if (_watchLinkLoad)
        {
            _watchLinkLoad = false;
            _linkLoadGeneration++;
        }

        CancelLinkLoadWatchToken();
    }

    private void CancelLinkLoadWatchToken()
    {
        var cts = _linkLoadWatchCts;
        _linkLoadWatchCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task WatchLinkLoadAsync(int generation, CancellationTokenSource cts)
    {
        try
        {
            var seconds = YtDlpService.ClampTimeout(_settings.LinkTimeoutSeconds);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_disposed || generation != _linkLoadGeneration || !IsLoadingMedia)
            {
                return;
            }

            _watchLinkLoad = false;
            if (ReferenceEquals(_linkLoadWatchCts, cts))
            {
                _linkLoadWatchCts = null;
            }

            CancelOperation();
            try
            {
                await StopPlaybackCoreAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
            {
            }

            if (_disposed || generation != _linkLoadGeneration)
            {
                return;
            }

            RaiseFailed(new MediaResolutionException(
                $"The link did not open within {seconds} seconds. Raise the link timeout in Settings, or check the link and try again."));
        }
        finally
        {
            if (ReferenceEquals(_linkLoadWatchCts, cts))
            {
                _linkLoadWatchCts = null;
            }

            cts.Dispose();
        }
    }

    private CancellationTokenSource ReplaceOperation()
    {
        CancelOperation();
        var cts = new CancellationTokenSource();
        _operationCts = cts;
        return cts;
    }

    private void CancelOperation()
    {
        var cts = _operationCts;
        _operationCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    private bool IsCurrentOperation(CancellationTokenSource cts) => ReferenceEquals(_operationCts, cts);

    private void CancelExternalAudio()
    {
        var cts = _externalAudioCts;
        _externalAudioCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    private void Notify(PlaybackStateChange changes)
    {
        if (!_disposed)
        {
            StateChanged?.Invoke(this, new PlaybackStateChangedEventArgs(changes));
        }
    }

    private void RaiseNotice(string message, double seconds = 4.5)
    {
        if (!_disposed)
        {
            Notice?.Invoke(this, new PlaybackNoticeEventArgs(message, seconds));
        }
    }

    private void RaiseLoading(string title, string detail, string? thumbnailUrl = null)
    {
        if (!_disposed)
        {
            RestartLinkLoadWatch();
            LoadingStarted?.Invoke(this, new PlaybackLoadingEventArgs(title, detail, thumbnailUrl));
        }
    }

    private void RaiseFailed(Exception exception)
    {
        if (!_disposed)
        {
            PlaybackFailed?.Invoke(this, new PlaybackFailedEventArgs(exception));
        }
    }

    private void PostToUi(Action action)
    {
        _ui.Post(_ => action(), null);
    }

    private static string TitleFromPath(string path)
    {
        var title = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(title) ? Path.GetFileName(path) : title;
    }

    private static string HostOf(string? url)
    {
        if (UrlInspector.TryGetHttpUri(url, out var uri))
        {
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }

        return "";
    }

    private static string TitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "Stream";
        }

        var lastSegment = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        var name = Path.GetFileNameWithoutExtension(lastSegment);
        name = System.Text.RegularExpressions.Regex.Replace(name, @"[._]+", " ").Trim();
        if (name.Length == 0)
        {
            name = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }

        return name;
    }

    private static string Shorten(string? value, int maxLength)
    {
        var text = (value ?? "").Trim();
        if (text.Length <= maxLength)
        {
            return text;
        }

        return maxLength <= 1 ? text[..maxLength] : text[..(maxLength - 1)] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EndLinkLoadWatch();
        CancelOperation();
        CancelExternalAudio();
        CancelSubtitleFlow();
        CancelPendingTitleFlush();

        try
        {
            await _engine.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        try
        {
            await _speech.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }

        try
        {
            _openSubtitles.DeleteAllTempFiles();
            _openSubtitles.Dispose();
            _builtInSubtitles.Dispose();
        }
        catch
        {
        }
    }
}
