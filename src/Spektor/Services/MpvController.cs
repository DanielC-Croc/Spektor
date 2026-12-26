using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Spektor.Controls;
using Spektor.Models;

namespace Spektor.Services;

public sealed class MpvLaunchConfig
{
    public string MpvPath { get; set; } = "";
    public string YtDlpPath { get; set; } = "";
    public int ForwardBufferMb { get; set; } = 150;
    public int BackBufferMb { get; set; } = 50;
    public string DefaultUserAgent { get; set; } = "";
    public string CookiesPath { get; set; } = "";

    public static MpvLaunchConfig FromSettings(AppSettings settings, BinaryResolution binaries) => new()
    {
        MpvPath = binaries.MpvPath ?? "",
        YtDlpPath = binaries.YtDlpPath ?? "",
        ForwardBufferMb = settings.ForwardBufferMb,
        BackBufferMb = settings.BackBufferMb,
        DefaultUserAgent = HeaderSanitizer.CleanOrEmpty(settings.DefaultUserAgent),
        CookiesPath = settings.CookiesPath
    };
}

public sealed class MpvPropertyEventArgs : EventArgs
{
    public MpvPropertyEventArgs(string name, JsonElement? value)
    {
        Name = name;
        Value = value;
    }

    public string Name { get; }
    public JsonElement? Value { get; }
}

public sealed class MpvFileLoadedEventArgs : EventArgs
{
    public MpvFileLoadedEventArgs(bool isPipeFallback)
    {
        IsPipeFallback = isPipeFallback;
    }

    public bool IsPipeFallback { get; }
}

public sealed class MpvPlaybackEndedEventArgs : EventArgs
{
    public MpvPlaybackEndedEventArgs(string reason, string? rawError, string? mappedError, bool isPipeFallback, bool isLoadFailure = false)
    {
        Reason = reason;
        RawError = rawError;
        MappedError = mappedError;
        IsPipeFallback = isPipeFallback;
        IsLoadFailure = isLoadFailure;
    }

    public string Reason { get; }
    public string? RawError { get; }
    public string? MappedError { get; }
    public bool IsPipeFallback { get; }

    /// <summary>True when mpv reported this error for a load that had not reached file-loaded yet.</summary>
    public bool IsLoadFailure { get; }
    public bool IsError => !string.IsNullOrEmpty(MappedError);
}

/// <summary>
/// Owns the mpv process (or mpv + yt-dlp pair in Pipe fallback mode), talks to it over
/// JSON IPC, forwards state to the UI, and guarantees cleanup of every child process.
/// </summary>
public sealed class MpvController : IAsyncDisposable, IPlaybackEngine
{
    private enum SessionKind
    {
        None,
        Standard,
        PipeFallback
    }

    // time-pos and demuxer-cache-state are polled at a low rate instead of observed. Observing
    // time-pos sends one event per video frame (about 60 per second), and updating the WPF
    // window at that rate made mpv's video output drop frames during playback.
    private static readonly (int Id, string Name)[] ObservedProperties =
    {
        (1, "duration"),
        (2, "pause"),
        (3, "volume"),
        (4, "mute"),
        (5, "speed"),
        (6, "hwdec-current"),
        (10, "track-list"),
        (11, "sid"),
        (12, "aid"),
        (13, "sub-delay"),
        (14, "audio-delay"),
        (15, "media-title"),
        (16, "metadata"),
        (17, "paused-for-cache"),
        (18, "idle-active"),
        (19, "eof-reached"),
        (20, "current-tracks/audio"),
        (21, "chapter-list"),
        (22, "container-fps"),
        (23, "seeking")
    };

    private static readonly Dictionary<int, string> ObservedNames = ObservedProperties.ToDictionary(x => x.Id, x => x.Name);

    private readonly VideoHost _videoHost;
    private readonly SynchronizationContext _ui;
    private readonly object _gate = new();

    private Process? _mpv;
    private Process? _producer;
    private MpvIpcClient? _ipc;
    private SessionKind _sessionKind = SessionKind.None;
    private int _sessionSequence;
    private int _activeSessionId;
    private bool _hasActiveMedia;
    private bool _awaitingFileLoaded;
    // Split video+audio streams: the separate audio URL waits here until mpv reports that the
    // file is loaded. An audio-add sent while loadfile ... replace is still opening fails, and
    // the reloaded video then plays without sound.
    private string? _pendingAudioUrl;
    private PlaybackHeaders _pendingAudioHeaders = PlaybackHeaders.Empty;
    private int _loadAttempt;
    private bool _fallbackEndRaised;
    private bool _disposed;
    private SessionLog _mpvLog = new("mpv");
    private SessionLog? _producerLog;
    private CancellationTokenSource? _pipeCts;
    private CancellationTokenSource? _pollCts;
    private Task? _forwardTask;
    private Task? _mpvLogTask;
    private Task? _producerLogTask;
    private PlaybackHeaders _activeStreamHeaders = PlaybackHeaders.Empty;
    private const long LocalFileCacheBytes = 200L * 1_000_000L;
    private bool _activeMediaIsLocal;
    private int? _scaleHeight;
    private int? _fpsPreview;
    private string? _rawVideoFilter;
    private bool _playbackFiltersSuspended;
    private Stopwatch? _loadWatch;
    private string _loadLabel = "";

    public MpvController(VideoHost videoHost)
    {
        _videoHost = videoHost;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    }

    public MpvLaunchConfig Config { get; set; } = new();

    public bool HasActiveMedia => _hasActiveMedia;
    public bool IsPipeFallbackActive => _sessionKind == SessionKind.PipeFallback && _mpv is { HasExited: false };
    public bool IsPlayerConnected => _ipc is { IsConnected: true } && _mpv is { HasExited: false };

    public event EventHandler<MpvPropertyEventArgs>? PropertyChanged;
    public event EventHandler<MpvFileLoadedEventArgs>? FileLoaded;
    public event EventHandler<MpvPlaybackEndedEventArgs>? PlaybackEnded;
    public event EventHandler<string>? Notice;
    public event EventHandler<string>? FatalSessionError;

    public static List<string> BuildMpvArguments(MpvLaunchConfig config, string pipePath, IntPtr hostHandle, bool pipeInput)
    {
        var forwardBytes = (long)Math.Clamp(config.ForwardBufferMb, 50, 500) * 1_000_000L;
        var backBytes = (long)Math.Clamp(config.BackBufferMb, 0, 250) * 1_000_000L;
        var wid = unchecked((uint)hostHandle.ToInt64());

        var args = new List<string>
        {
            "--no-config",
            pipeInput ? "--idle=no" : "--idle=yes",
            "--force-window=immediate",
            "--keep-open=yes",
            "--osc=no",
            "--input-default-bindings=no",
            "--input-vo-keyboard=no",
            "--input-terminal=no",
            "--cursor-autohide=no",
            "--osd-on-seek=no",
            "--volume=100",
            "--volume-max=300",
            "--save-position-on-quit=no",
            "--hwdec=auto-safe",
            "--cache=yes",
            "--cache-on-disk=no",
            // mpv issue #18228: HTTP/3 (QUIC) on YouTube can stall a stream while the cache still fills.
            // HTTP/2 (with fallback to HTTP/1.1) avoids those stalls.
            "--curl-http-version=2",
            $"--demuxer-max-bytes={forwardBytes.ToString(CultureInfo.InvariantCulture)}",
            $"--demuxer-max-back-bytes={backBytes.ToString(CultureInfo.InvariantCulture)}",
            "--input-ipc-server=" + pipePath,
            "--wid=" + wid.ToString(CultureInfo.InvariantCulture),
            "--term-status-msg=",
            "--msg-level=all=warn",
            "--ytdl=yes"
        };

        if (!string.IsNullOrWhiteSpace(config.DefaultUserAgent))
        {
            args.Add("--user-agent=" + HeaderSanitizer.CleanOrEmpty(config.DefaultUserAgent));
        }

        if (!string.IsNullOrWhiteSpace(config.YtDlpPath))
        {
            args.Add("--script-opts-append=ytdl_hook-ytdl_path=" + config.YtDlpPath.Trim());
        }

        if (pipeInput)
        {
            args.Add("-");
        }

        return args;
    }

    public void UpdateConfig(MpvLaunchConfig config)
    {
        Config = config;
    }

    /// <summary>Starts the idle standard mpv process if needed. Pipe-fallback sessions are torn down first.</summary>
    public async Task EnsureStandardSessionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sessionKind == SessionKind.Standard && _mpv is { HasExited: false } && _ipc is { IsConnected: true })
        {
            return;
        }

        if (_sessionKind == SessionKind.PipeFallback)
        {
            await CleanupPipeSessionCoreAsync(invalidateSession: true).ConfigureAwait(true);
        }
        else if (_mpv is not null || _ipc is not null)
        {
            await QuitStandardSessionAsync().ConfigureAwait(true);
        }

        await StartStandardSessionAsync(cancellationToken).ConfigureAwait(true);
    }

    private async Task StartStandardSessionAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Config.MpvPath) || !File.Exists(Config.MpvPath))
        {
            throw new BinaryMissingException(
                BinaryLocator.MpvFileName,
                $"mpv.exe was not found. Put it in {BinaryLocator.BinDirectory} or choose it in Settings.");
        }

        _videoHost.SetSurfaceVisible(false);

        var serial = ++_sessionSequence;
        _activeSessionId = serial;
        _sessionKind = SessionKind.None;
        _mpvLog = new SessionLog("mpv");
        _producerLog = null;
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _loadAttempt++;
        _pendingAudioUrl = null;
        _pendingAudioHeaders = PlaybackHeaders.Empty;

        var pipeName = NewPipeName();
        var pipePath = @"\\.\pipe\" + pipeName;
        Process? process = null;
        MpvIpcClient? ipc = null;

        try
        {
            process = StartMpvProcess(serial, SessionKind.Standard, pipePath, pipeInput: false, _mpvLog);
            _mpv = process;

            ipc = new MpvIpcClient();
            await ipc.ConnectAsync(pipeName, TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(true);

            if (serial != _activeSessionId)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _ipc = ipc;
            HookIpc(ipc, serial, SessionKind.Standard);
            await ObservePropertiesAsync(ipc, cancellationToken).ConfigureAwait(true);
            StartPolling(ipc, serial);

            var attached = await _videoHost.AttachToMpvChildAsync(process, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(true);
            if (!attached)
            {
                throw new MediaResolutionException(
                    "mpv started, but its video window did not appear. Check that mpv.exe runs correctly (Settings > Binaries).");
            }

            if (serial != _activeSessionId)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _sessionKind = SessionKind.Standard;
            PlaybackDiagnostics.Log("session", $"started standard mpv session={serial} pid={process.Id} forward={Config.ForwardBufferMb}MB back={Config.BackBufferMb}MB");
        }
        catch (Exception ex)
        {
            if (_activeSessionId == serial)
            {
                _activeSessionId = ++_sessionSequence;
            }

            StopPolling();
            _ipc = null;
            _mpv = null;
            _sessionKind = SessionKind.None;
            _hasActiveMedia = false;
            _awaitingFileLoaded = false;
            _loadAttempt++;
            _pendingAudioUrl = null;
            _pendingAudioHeaders = PlaybackHeaders.Empty;

            _videoHost.DetachMpvChild();
            _videoHost.SetSurfaceVisible(false);

            if (ipc is not null)
            {
                await ipc.DisposeAsync().ConfigureAwait(false);
            }

            if (process is not null)
            {
                KillProcessTree(process);
                process.Dispose();
            }

            if (ex is OperationCanceledException or BinaryMissingException or MediaResolutionException)
            {
                throw;
            }

            if (ex is TimeoutException or IOException)
            {
                var detail = _mpvLog?.Tail();
                throw new MediaResolutionException(
                    "mpv started, but Spektor could not connect to its control pipe." +
                    (string.IsNullOrWhiteSpace(detail) ? "" : " " + Shorten(detail, 180)), ex);
            }

            if (ex is Win32Exception)
            {
                throw new MediaResolutionException("mpv.exe could not start. Check its path and permissions in Settings.", ex);
            }

            throw new MediaResolutionException("mpv could not start. Check the mpv.exe path in Settings.", ex);
        }
    }

    private Process StartMpvProcess(int serial, SessionKind kind, string pipePath, bool pipeInput, SessionLog log)
    {
        var args = BuildMpvArguments(Config, pipePath, _videoHost.HostHandle, pipeInput);
        var startInfo = new ProcessStartInfo
        {
            FileName = Config.MpvPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = pipeInput,
            RedirectStandardOutput = false,
            WorkingDirectory = Path.GetDirectoryName(Config.MpvPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        process.Exited += (_, _) =>
        {
            int exitCode;
            try
            {
                exitCode = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                exitCode = -1;
            }

            PostToUi(() => HandleMpvExitedOnUi(process, kind, serial, exitCode));
        };

        if (!process.Start())
        {
            throw new MediaResolutionException("mpv.exe could not start. Check its path in Settings.");
        }

        JobObjectManager.Shared.Register(process);
        _mpvLogTask = PumpLogAsync(process.StandardError, log);
        return process;
    }

    private Process StartProducerProcess(int serial, string url, PlaybackHeaders headers, VideoQuality quality, bool playlistMode, SessionLog log)
    {
        var args = YtDlpService.BuildPipeArguments(Config.YtDlpPath, url, headers, Config.CookiesPath, quality, playlistMode);
        var startInfo = new ProcessStartInfo
        {
            FileName = Config.YtDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Config.YtDlpPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new MediaResolutionException("yt-dlp.exe could not start for Pipe fallback mode.");
        }

        JobObjectManager.Shared.Register(process);
        PlaybackDiagnostics.LogYtDlp($"PIPE start pid={process.Id} args: {string.Join(" ", args)}");
        _producerLogTask = PumpLogAsync(process.StandardError, log);
        return process;
    }

    /// <summary>Starts yt-dlp -o - (with --logtostderr when the binary supports it) and pipes its stdout into mpv's stdin.</summary>
    public async Task StartPipeFallbackAsync(
        string url,
        PlaybackHeaders headers,
        VideoQuality quality,
        bool playlistMode,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(Config.MpvPath) || !File.Exists(Config.MpvPath))
        {
            throw new BinaryMissingException(
                BinaryLocator.MpvFileName,
                $"mpv.exe was not found. Put it in {BinaryLocator.BinDirectory} or choose it in Settings.");
        }

        if (string.IsNullOrWhiteSpace(Config.YtDlpPath) || !File.Exists(Config.YtDlpPath))
        {
            throw new BinaryMissingException(
                BinaryLocator.YtDlpFileName,
                "Pipe fallback needs yt-dlp.exe. Choose it in Settings, or put it in the bin folder next to Spektor.exe.");
        }

        await QuitStandardSessionAsync().ConfigureAwait(true);
        await CleanupPipeSessionCoreAsync(invalidateSession: true).ConfigureAwait(true);

        _videoHost.SetSurfaceVisible(false);

        var serial = ++_sessionSequence;
        _activeSessionId = serial;
        _mpvLog = new SessionLog("mpv");
        _producerLog = new SessionLog("yt-dlp");
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _loadAttempt++;
        _pendingAudioUrl = null;
        _pendingAudioHeaders = PlaybackHeaders.Empty;
        _fallbackEndRaised = false;

        var pipeName = NewPipeName();
        var pipePath = @"\\.\pipe\" + pipeName;
        Process? producer = null;
        Process? mpv = null;
        MpvIpcClient? ipc = null;

        try
        {
            producer = StartProducerProcess(serial, url, headers, quality, playlistMode, _producerLog);
            _producer = producer;

            mpv = StartMpvProcess(serial, SessionKind.PipeFallback, pipePath, pipeInput: true, _mpvLog);
            _mpv = mpv;

            ipc = new MpvIpcClient();
            await ipc.ConnectAsync(pipeName, TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(true);

            if (serial != _activeSessionId)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _ipc = ipc;
            HookIpc(ipc, serial, SessionKind.PipeFallback);
            await ObservePropertiesAsync(ipc, cancellationToken).ConfigureAwait(true);
            StartPolling(ipc, serial);

            var attached = await _videoHost.AttachToMpvChildAsync(mpv, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(true);
            if (!attached)
            {
                throw new MediaResolutionException(
                    "mpv started, but its video window did not appear in Pipe fallback mode.");
            }

            if (serial != _activeSessionId)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _sessionKind = SessionKind.PipeFallback;
            _pipeCts = new CancellationTokenSource();
            var mpvStdin = mpv.StandardInput.BaseStream;
            var producerStdout = producer.StandardOutput.BaseStream;
            var pipeToken = _pipeCts.Token;
            _forwardTask = Task.Run(() => ForwardPipeAsync(producerStdout, mpvStdin, pipeToken));
        }
        catch (Exception ex)
        {
            await CleanupPipeSessionCoreAsync(invalidateSession: true).ConfigureAwait(true);

            if (ex is OperationCanceledException or BinaryMissingException or MediaResolutionException)
            {
                throw;
            }

            if (ex is TimeoutException or IOException)
            {
                throw new MediaResolutionException(
                    "Pipe fallback started, but mpv's control pipe did not open. Check the mpv.exe path in Settings.", ex);
            }

            if (ex is Win32Exception)
            {
                throw new MediaResolutionException("Could not start mpv.exe or yt-dlp.exe for Pipe fallback mode. Check both paths in Settings.", ex);
            }

            throw new MediaResolutionException("Pipe fallback could not start. Check mpv.exe and yt-dlp.exe in Settings.", ex);
        }
    }

    private static async Task ForwardPipeAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[128 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            try
            {
                destination.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private void HookIpc(MpvIpcClient ipc, int serial, SessionKind kind)
    {
        ipc.EventReceived += root => PostToUi(() => HandleIpcEventOnUi(serial, root));
    }

    private async Task ObservePropertiesAsync(MpvIpcClient ipc, CancellationToken cancellationToken)
    {
        foreach (var (id, name) in ObservedProperties)
        {
            try
            {
                await ipc.ObservePropertyAsync(id, name, cancellationToken).ConfigureAwait(true);
            }
            catch (IOException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Polls the fast-changing properties at a fixed low rate. Observed time-pos changes arrive
    /// once per video frame; that event flood and the UI work it caused made the video output
    /// drop frames. 10 Hz is smooth enough for the clock, timeline and buffer bar.
    /// </summary>
    private void StartPolling(MpvIpcClient ipc, int serial)
    {
        StopPolling();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _ = PollPlaybackPropertiesAsync(ipc, serial, cts.Token);
    }

    private void StopPolling()
    {
        var cts = _pollCts;
        _pollCts = null;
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

    private async Task PollPlaybackPropertiesAsync(MpvIpcClient ipc, int serial, CancellationToken token)
    {
        var cacheTick = 0;
        var summaryTick = 0;
        var lastTick = Environment.TickCount64;
        var stats = new PollStats();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_disposed || serial != Volatile.Read(ref _activeSessionId) || !ReferenceEquals(_ipc, ipc) || !ipc.IsConnected)
            {
                return;
            }

            var now = Environment.TickCount64;
            var tickGap = now - lastTick;
            lastTick = now;
            if (tickGap > 250)
            {
                stats.RecordTickGap(tickGap);
                PlaybackDiagnostics.Log("poll", $"session={serial} loop gap {tickGap}ms");
            }

            try
            {
                var watch = Stopwatch.StartNew();
                var timeResponse = await ipc.GetPropertyAsync("time-pos", token).ConfigureAwait(false);
                stats.RecordTimePos(watch.Elapsed.TotalMilliseconds);
                if (timeResponse.Success)
                {
                    var timeData = timeResponse.Data;
                    var posted = Stopwatch.GetTimestamp();
                    PostToUi(() =>
                    {
                        stats.RecordUiDispatch(Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
                        if (!_disposed && serial == _activeSessionId && _ipc == ipc)
                        {
                            PropertyChanged?.Invoke(this, new MpvPropertyEventArgs("time-pos", timeData));
                        }
                    });
                }

                // The cache state is a larger object; every third tick (about 3-4 Hz) is enough.
                if (++cacheTick >= 3)
                {
                    cacheTick = 0;
                    watch.Restart();
                    var cacheResponse = await ipc.GetPropertyAsync("demuxer-cache-state", token).ConfigureAwait(false);
                    stats.RecordCacheRequest(watch.Elapsed.TotalMilliseconds);
                    if (cacheResponse.Success)
                    {
                        var cacheData = cacheResponse.Data;
                        stats.RecordCacheSnapshot(DescribeCacheState(cacheData));
                        var posted = Stopwatch.GetTimestamp();
                        PostToUi(() =>
                        {
                            stats.RecordUiDispatch(Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
                            if (!_disposed && serial == _activeSessionId && _ipc == ipc)
                            {
                                PropertyChanged?.Invoke(this, new MpvPropertyEventArgs("demuxer-cache-state", cacheData));
                            }
                        });
                    }
                }

                if (++summaryTick >= 50)
                {
                    summaryTick = 0;
                    await LogPollSummaryAsync(ipc, serial, stats, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
            {
                PlaybackDiagnostics.Log("poll", $"session={serial} poll failed: {ex.GetType().Name}: {ex.Message}");
                return;
            }
        }
    }

    private static string DescribeCacheState(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } state)
        {
            return "cache=none";
        }

        var end = Json.Double(state, "cache-end");
        var duration = Json.Double(state, "cache-duration");
        var fw = Json.Long(state, "fw-bytes");
        var eof = Json.Bool(state, "eof");
        var eofCached = Json.Bool(state, "eof-cached");
        var underrun = Json.Bool(state, "underrun");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"cacheEnd={end?.ToString("0.0", CultureInfo.InvariantCulture) ?? "?"}s cacheDur={duration?.ToString("0.0", CultureInfo.InvariantCulture) ?? "?"}s fw={(fw is null ? "?" : (fw.Value / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + "MB")} eof={eof} eofCached={eofCached} underrun={underrun}");
    }

    private async Task LogPollSummaryAsync(MpvIpcClient ipc, int serial, PollStats stats, CancellationToken token)
    {
        var drops = await ipc.GetPropertyAsync("frame-drop-count", token).ConfigureAwait(false);
        var decoderDrops = await ipc.GetPropertyAsync("decoder-frame-drop-count", token).ConfigureAwait(false);
        var delayed = await ipc.GetPropertyAsync("vo-delayed-frame-count", token).ConfigureAwait(false);
        var pausedForCache = await ipc.GetPropertyAsync("paused-for-cache", token).ConfigureAwait(false);
        var fps = await ipc.GetPropertyAsync("estimated-vf-fps", token).ConfigureAwait(false);
        var displayFps = await ipc.GetPropertyAsync("display-fps", token).ConfigureAwait(false);
        var hwdec = await ipc.GetPropertyAsync("hwdec-current", token).ConfigureAwait(false);

        var summary = stats.TakeSummary();
        PlaybackDiagnostics.Log(
            "poll",
            $"session={serial} local={_activeMediaIsLocal} {summary} voDrops={FormatNumber(drops)} decDrops={FormatNumber(decoderDrops)} delayed={FormatNumber(delayed)} pausedForCache={FormatBool(pausedForCache)} estFps={FormatNumber(fps)} displayFps={FormatNumber(displayFps)} hwdec={FormatText(hwdec)}");
    }

    private static string FormatNumber(MpvResponse response) =>
        response.Success ? (Json.ToDouble(response.Data)?.ToString("0.##", CultureInfo.InvariantCulture) ?? "?") : "?";

    private static string FormatBool(MpvResponse response) =>
        response.Success ? (Json.ToBool(response.Data)?.ToString() ?? "?") : "?";

    private static string FormatText(MpvResponse response) =>
        response.Success ? Shorten(Json.ToText(response.Data), 40) : "?";

    /// <summary>Clears per-file delays, editor preview filters, loops and subtitle visibility before a new load or stop.</summary>
    private async Task ResetSessionPropertiesAsync(MpvIpcClient ipc)
    {
        await TrySetPropertyAsync(ipc, "sub-delay", 0).ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "audio-delay", 0).ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "video-crop", "").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "vf", "").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "af", "").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "ab-loop-a", "no").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "ab-loop-b", "no").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "hwdec", "auto-safe").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "sub-visibility", true).ConfigureAwait(true);
    }

    private async Task ApplyGlobalHeadersAsync(PlaybackHeaders headers)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        var clean = headers.Sanitized();
        var headerFields = string.IsNullOrEmpty(clean.Referer) ? "" : $"Referer: {clean.Referer}";
        await TrySetPropertyAsync(ipc, "http-header-fields", headerFields).ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "referrer", clean.Referer ?? "").ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "user-agent", clean.UserAgent ?? Config.DefaultUserAgent ?? "").ConfigureAwait(true);
    }

    private static async Task<bool> TrySetPropertyAsync(MpvIpcClient ipc, string name, object? value)
    {
        try
        {
            var response = await ipc.SetPropertyAsync(name, value).ConfigureAwait(true);
            return response.Success;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static Dictionary<string, string> BuildLoadOptions(PlaybackHeaders headers, bool isDirectUrl)
    {
        var clean = headers.Sanitized();
        var options = new Dictionary<string, string>
        {
            // yt-dlp has already resolved this URL; do not let mpv's hook resolve it a second time.
            ["ytdl"] = "no"
        };

        if (isDirectUrl)
        {
            if (!string.IsNullOrEmpty(clean.UserAgent))
            {
                options["user-agent"] = clean.UserAgent;
            }

            if (!string.IsNullOrEmpty(clean.Referer))
            {
                options["referrer"] = clean.Referer;
                // Set both: referrer covers the main request, http-header-fields makes HLS/DASH
                // segment requests inherit Referer as well.
                options["http-header-fields"] = $"Referer: {clean.Referer}";
            }
        }

        return options;
    }

    /// <summary>
    /// Loads one media source into the standard mpv session. For a split video+audio stream,
    /// the video is loaded with per-file options and the audio is added with
    /// <c>audio-add "&lt;url&gt;" select</c> using the same request headers.
    /// </summary>
    public async Task LoadAsync(
        string primaryUrl,
        string? secondaryAudioUrl,
        PlaybackHeaders headers,
        CancellationToken cancellationToken)
    {
        var ipc = _ipc;
        if (_sessionKind != SessionKind.Standard || ipc is null || !ipc.IsConnected)
        {
            throw new InvalidOperationException("The player is not ready. Try again.");
        }

        _videoHost.SetSurfaceVisible(false);
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _loadAttempt++;
        _pendingAudioUrl = null;
        _pendingAudioHeaders = PlaybackHeaders.Empty;
        _activeStreamHeaders = headers.Sanitized();

        await ResetSessionPropertiesAsync(ipc).ConfigureAwait(true);
        await ApplyGlobalHeadersAsync(PlaybackHeaders.Empty).ConfigureAwait(true);

        var isHttp = UrlInspector.TryGetHttpUri(primaryUrl, out _);
        var options = BuildLoadOptions(headers, isHttp);
        var isLocal = !isHttp;
        _activeMediaIsLocal = isLocal;
        var cacheBytes = ForwardCacheBytes(isLocal);
        var cacheOk = await TrySetPropertyAsync(ipc, "demuxer-max-bytes", cacheBytes).ConfigureAwait(true);
        long? fileSize = null;
        try
        {
            if (isLocal && File.Exists(primaryUrl))
            {
                fileSize = new FileInfo(primaryUrl).Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        _loadLabel = isLocal ? Path.GetFileName(primaryUrl) : Shorten(primaryUrl, 140);
        _loadWatch = Stopwatch.StartNew();
        PlaybackDiagnostics.Log(
            "load",
            $"session={_activeSessionId} local={isLocal} source={_loadLabel} sizeBytes={fileSize?.ToString(CultureInfo.InvariantCulture) ?? "?"} cacheMax={cacheBytes / 1_000_000L}MB back={Config.BackBufferMb}MB setting={Config.ForwardBufferMb}MB localCacheSet={cacheOk}");

        MpvResponse loadResponse;
        var loadCommandWatch = Stopwatch.StartNew();
        try
        {
            loadResponse = await ipc.CommandAsync(
                new object?[] { "loadfile", primaryUrl, "replace", -1, options },
                TimeSpan.FromSeconds(8),
                cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            _loadWatch = null;
            PlaybackDiagnostics.Log("load", $"loadfile failed after {loadCommandWatch.Elapsed.TotalMilliseconds:0.0}ms: {ex.GetType().Name}");
            throw new MediaResolutionException("mpv is not answering. Restart Spektor and try again.", ex);
        }

        PlaybackDiagnostics.Log("load", $"loadfile rtt={loadCommandWatch.Elapsed.TotalMilliseconds:0.0}ms ok={loadResponse.Success}");
        if (!loadResponse.Success)
        {
            _loadWatch = null;
            throw new MediaResolutionException(ErrorFormatter.FromMpv(loadResponse.Error, _mpvLog.Tail()));
        }

        _awaitingFileLoaded = true;

        if (!string.IsNullOrWhiteSpace(secondaryAudioUrl))
        {
            // Add the audio when mpv reports file-loaded (see CompleteFileLoadedAsync): an
            // audio-add sent right after loadfile fails while a replaced file is still opening.
            _pendingAudioUrl = secondaryAudioUrl;
            _pendingAudioHeaders = headers.Sanitized();
        }
    }

    public async Task SubAddAsync(string filePath)
    {
        var ipc = RequireActiveIpc("Start a video first, then load subtitles.");
        var response = await SendAsync(ipc, new object?[] { "sub-add", filePath, "select" }, 10);
        if (!response.Success)
        {
            throw new MediaResolutionException("mpv could not load this subtitle file. Check that it is a valid .srt, .vtt or .ass file.");
        }
    }

    /// <summary>Asks mpv to re-read the selected external subtitle file after it was extended.</summary>
    public async Task SubReloadAsync()
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        await SendAsync(ipc, new object?[] { "sub-reload" }, 5).ConfigureAwait(true);
    }

    public async Task AddExternalAudioAsync(string source, PlaybackHeaders headers)
    {
        var ipc = RequireActiveIpc("Start a video first, then add external audio.");
        if (UrlInspector.TryGetHttpUri(source, out _))
        {
            await ApplyGlobalHeadersAsync(headers).ConfigureAwait(true);
        }

        await TrySetPropertyAsync(ipc, "audio-delay", 0).ConfigureAwait(true);

        var response = await SendAsync(ipc, new object?[] { "audio-add", source, "select" }, 10);
        if (!response.Success)
        {
            throw new MediaResolutionException(
                "mpv could not add this audio source. " + Shorten(ErrorFormatter.FromMpv(response.Error, _mpvLog.Tail()), 180));
        }
    }

    public async Task SetSubtitleTrackAsync(int? trackId)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "sid", trackId is null ? "no" : trackId.Value).ConfigureAwait(true);
    }

    public async Task SetAudioTrackAsync(int trackId)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "aid", trackId).ConfigureAwait(true);
    }

    public async Task SetSubDelayAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "sub-delay", Math.Round(seconds, 3)).ConfigureAwait(true);
    }

    public async Task SetAudioDelayAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "audio-delay", Math.Round(seconds, 3)).ConfigureAwait(true);
    }

    public async Task CyclePauseAsync()
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        await SendAsync(ipc, new object?[] { "cycle", "pause" }, 2).ConfigureAwait(true);
    }

    public async Task CycleMuteAsync()
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await SendAsync(ipc, new object?[] { "cycle", "mute" }, 2).ConfigureAwait(true);
    }

    public async Task SetMuteAsync(bool muted)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "mute", muted).ConfigureAwait(true);
    }

    public async Task SetPauseAsync(bool paused)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "pause", paused).ConfigureAwait(true);
    }

    /// <summary>Closes the idle standard mpv so the next Play starts it with new settings.</summary>
    public async Task RecycleIdleStandardSessionAsync()
    {
        if (_sessionKind == SessionKind.Standard && !_hasActiveMedia && !_awaitingFileLoaded)
        {
            await QuitStandardSessionAsync().ConfigureAwait(true);
        }
    }

    public async Task SetVolumeAsync(double volume)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "volume", Math.Round(Math.Clamp(volume, 0, 300), 1)).ConfigureAwait(true);
    }

    public async Task SetSpeedAsync(double speed)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "speed", Math.Round(Math.Clamp(speed, 0.25, 4.0), 2)).ConfigureAwait(true);
    }

    /// <summary>
    /// Previews a playback frame rate on the current video. A target rate adds the lavfi fps filter,
    /// which duplicates or drops frames the same way the export frame rate does. Null uses the
    /// video's own rate again. The setting survives alongside the local quality scale filter.
    /// </summary>
    public async Task SetFrameRatePreviewAsync(int? framesPerSecond)
    {
        _fpsPreview = framesPerSecond is >= 1 ? Math.Clamp(framesPerSecond.Value, 1, 240) : null;
        await ApplyPlaybackFiltersAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Editor Mode owns the video filter chain while it is active. Suspending the playback preview
    /// filters clears the scale and fps filter so the editor preview is never mixed with them; resuming
    /// applies the saved playback scale and frame rate again.
    /// </summary>
    public async Task SetPlaybackFilterSuspendedAsync(bool suspended)
    {
        _playbackFiltersSuspended = suspended;
        await ApplyPlaybackFiltersAsync().ConfigureAwait(true);
    }

    public async Task SeekRelativeAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var response = await SendAsync(ipc, new object?[] { "seek", seconds, "relative" }, 3).ConfigureAwait(true);
        PlaybackDiagnostics.Log("seek", $"relative {seconds:+0.0;-0.0}s rtt={watch.Elapsed.TotalMilliseconds:0.0}ms ok={response.Success}");
    }

    public async Task SeekAbsoluteAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var response = await SendAsync(ipc, new object?[] { "seek", Math.Max(0, seconds), "absolute" }, 3).ConfigureAwait(true);
        PlaybackDiagnostics.Log("seek", $"absolute {Math.Max(0, seconds):0.0}s rtt={watch.Elapsed.TotalMilliseconds:0.0}ms ok={response.Success}");
    }

    public async Task SeekExactAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        var target = Math.Max(0, seconds);
        var watch = Stopwatch.StartNew();
        var response = await SendAsync(ipc, new object?[] { "seek", target, "absolute+exact" }, 3).ConfigureAwait(true);
        PlaybackDiagnostics.Log("seek", $"exact {target:0.0}s rtt={watch.Elapsed.TotalMilliseconds:0.0}ms ok={response.Success}");
    }

    public async Task<double?> GetTimePosAsync()
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return null;
        }

        try
        {
            var response = await ipc.GetPropertyAsync("time-pos", CancellationToken.None).ConfigureAwait(true);
            return response.Success ? Json.ToDouble(response.Data) : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task SetVideoCropAsync(string? crop)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "video-crop", crop ?? "").ConfigureAwait(true);
    }

    public async Task SetVideoFilterAsync(string? vf)
    {
        // Editor preview filters: the caller (SetEditorPreviewAsync) already set hwdec, so only the
        // vf property changes here. Null clears the editor filter; while playback is suspended the
        // composed playback filters stay off until Editor Mode exits.
        _rawVideoFilter = string.IsNullOrWhiteSpace(vf) ? null : vf;
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "vf", ComposeVideoFilter()).ConfigureAwait(true);
    }

    /// <summary>Applies the composed playback filter chain (quality scale and frame rate) and the hwdec it needs.</summary>
    private async Task ApplyPlaybackFiltersAsync()
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        var filter = ComposeVideoFilter();
        if (filter.Length > 0)
        {
            // lavfi filters and the fps filter need software frames.
            await TrySetPropertyAsync(ipc, "hwdec", "no").ConfigureAwait(true);
            await TrySetPropertyAsync(ipc, "vf", filter).ConfigureAwait(true);
        }
        else
        {
            await TrySetPropertyAsync(ipc, "vf", "").ConfigureAwait(true);
            await TrySetPropertyAsync(ipc, "hwdec", "auto-safe").ConfigureAwait(true);
        }
    }

    private string ComposeVideoFilter()
    {
        if (!string.IsNullOrWhiteSpace(_rawVideoFilter))
        {
            return _rawVideoFilter;
        }

        if (_playbackFiltersSuspended)
        {
            return "";
        }

        var parts = new List<string>();
        if (_scaleHeight is > 0)
        {
            parts.Add($"scale=w=-2:h='min(ih,{_scaleHeight})'");
        }

        if (_fpsPreview is > 0)
        {
            parts.Add($"fps={_fpsPreview.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        return parts.Count == 0 ? "" : "lavfi=[" + string.Join(",", parts) + "]";
    }

    public async Task SetHwdecAsync(string value)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "hwdec", string.IsNullOrWhiteSpace(value) ? "auto-safe" : value).ConfigureAwait(true);
    }

    public async Task SetAudioFilterAsync(string? af)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "af", af ?? "").ConfigureAwait(true);
    }

    public async Task SetSubVisibilityAsync(bool visible)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await TrySetPropertyAsync(ipc, "sub-visibility", visible).ConfigureAwait(true);
    }

    public async Task SetAbLoopAsync(double? a, double? b)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        object valueA = a is { } aValue && double.IsFinite(aValue) ? Math.Round(aValue, 3) : "no";
        object valueB = b is { } bValue && double.IsFinite(bValue) ? Math.Round(bValue, 3) : "no";
        await TrySetPropertyAsync(ipc, "ab-loop-a", valueA).ConfigureAwait(true);
        await TrySetPropertyAsync(ipc, "ab-loop-b", valueB).ConfigureAwait(true);
    }

    public async Task ScreenshotAsync(string filePath)
    {
        var ipc = RequireActiveIpc("Start a video first, then take a screenshot.");
        var response = await SendAsync(ipc, new object?[] { "screenshot-to-file", filePath, "video" }, 8).ConfigureAwait(true);
        if (!response.Success)
        {
            throw new MediaResolutionException(
                "mpv could not save the screenshot. " + Shorten(ErrorFormatter.FromMpv(response.Error, _mpvLog.Tail()), 160));
        }
    }

    /// <summary>Moves one video frame forward or backward and leaves playback paused on that frame.</summary>
    public async Task StepFrameAsync(bool forward)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            return;
        }

        await SendAsync(ipc, new object?[] { forward ? "frame-step" : "frame-back-step" }, 3).ConfigureAwait(true);
    }

    /// <summary>
    /// Scales the video output down to <paramref name="maxHeight"/> (null clears the limit).
    /// A lavfi scale filter needs software frames, so hwdec is set to no while a limit is active.
    /// Both properties apply live, so the playing video previews the new size without a reload.
    /// </summary>
    public async Task SetVideoScaleAsync(int? maxHeight)
    {
        _scaleHeight = maxHeight is > 0 ? maxHeight : null;
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        // Software scale needs software frames. Set hwdec first so the filter chain rebuilds
        // with software frames; mpv applies both live, without a reload.
        await ApplyPlaybackFiltersAsync().ConfigureAwait(true);
        var cap = maxHeight is > 0 ? maxHeight.Value + "p" : "source";
        PlaybackDiagnostics.Log("scale", $"cap={cap} fps={_fpsPreview?.ToString(CultureInfo.InvariantCulture) ?? "source"} suspended={_playbackFiltersSuspended}");

        // Record the output size the video output settles on without delaying the scale change.
        _ = LogVideoOutSizeAsync(ipc, cap);
    }

    private static async Task LogVideoOutSizeAsync(MpvIpcClient ipc, string cap)
    {
        try
        {
            await Task.Delay(250).ConfigureAwait(false);
            if (!ipc.IsConnected)
            {
                return;
            }

            var outParams = await ipc.GetPropertyAsync("video-out-params", CancellationToken.None).ConfigureAwait(false);
            if (outParams.Success && outParams.Data is { ValueKind: JsonValueKind.Object } vp && ipc.IsConnected)
            {
                var outWidth = Json.Long(vp, "w");
                var outHeight = Json.Long(vp, "h");
                PlaybackDiagnostics.Log("scale", $"cap={cap} out={outWidth}x{outHeight}");
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Stops the current media. A standard mpv stays alive (idle); a pipe pair is terminated.</summary>
    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_sessionKind == SessionKind.PipeFallback)
        {
            await CleanupPipeSessionCoreAsync(invalidateSession: true).ConfigureAwait(true);
            return;
        }

        _videoHost.SetSurfaceVisible(false);
        var hadMedia = _hasActiveMedia || _awaitingFileLoaded;
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _loadAttempt++;
        _pendingAudioUrl = null;
        _pendingAudioHeaders = PlaybackHeaders.Empty;

        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        if (hadMedia)
        {
            await SendAsync(ipc, new object?[] { "stop" }, 3).ConfigureAwait(true);
        }

        _activeMediaIsLocal = false;
        _loadWatch = null;
        await ResetSessionPropertiesAsync(ipc).ConfigureAwait(true);
        await ApplyGlobalHeadersAsync(PlaybackHeaders.Empty).ConfigureAwait(true);
    }

    /// <summary>Applies new buffer limits immediately through IPC. Returns true if a live session accepted them.</summary>
    public async Task<bool> ApplyBufferLimitsAsync(int forwardMb, int backMb)
    {
        Config.ForwardBufferMb = Math.Clamp(forwardMb, 50, 500);
        Config.BackBufferMb = Math.Clamp(backMb, 0, 250);

        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || _sessionKind == SessionKind.None)
        {
            return false;
        }

        var local = _activeMediaIsLocal && _hasActiveMedia;
        var forwardBytes = ForwardCacheBytes(local);
        var forward = await TrySetPropertyAsync(ipc, "demuxer-max-bytes", forwardBytes).ConfigureAwait(true);
        var back = await TrySetPropertyAsync(ipc, "demuxer-max-back-bytes", (long)Config.BackBufferMb * 1_000_000L).ConfigureAwait(true);
        PlaybackDiagnostics.Log("cache", $"limits forward={forwardBytes / 1_000_000L}MB back={Config.BackBufferMb}MB local={local} ok={forward && back}");
        return forward && back;
    }

    /// <summary>
    /// Local files get at least 200 MB of forward RAM cache, so a file of up to 200 MB is
    /// loaded completely into memory and plays without disk reads. Larger files keep the 200 MB
    /// lead and then buffer normally. Streaming links use the configured forward buffer limit.
    /// </summary>
    private long ForwardCacheBytes(bool local) =>
        local
            ? Math.Max((long)Math.Clamp(Config.ForwardBufferMb, 50, 500) * 1_000_000L, LocalFileCacheBytes)
            : (long)Math.Clamp(Config.ForwardBufferMb, 50, 500) * 1_000_000L;

    private MpvIpcClient RequireActiveIpc(string message)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected || !_hasActiveMedia)
        {
            throw new InvalidOperationException(message);
        }

        return ipc;
    }

    private static async Task<MpvResponse> SendAsync(MpvIpcClient ipc, object?[] args, double timeoutSeconds)
    {
        try
        {
            return await ipc.CommandAsync(args, TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            return MpvResponse.Failed("mpv is not answering.");
        }
    }

    private void HandleIpcEventOnUi(int serial, JsonElement root)
    {
        if (_disposed || serial != _activeSessionId)
        {
            return;
        }

        var eventName = Json.String(root, "event");
        switch (eventName)
        {
            case "property-change":
            {
                string? name = Json.String(root, "name");
                if (string.IsNullOrEmpty(name) && Json.Int(root, "id") is { } id)
                {
                    ObservedNames.TryGetValue(id, out name);
                }

                if (string.IsNullOrEmpty(name))
                {
                    return;
                }

                JsonElement? data = null;
                if (root.TryGetProperty("data", out var dataElement))
                {
                    data = dataElement.Clone();
                }

                PropertyChanged?.Invoke(this, new MpvPropertyEventArgs(name, data));
                if (name is "paused-for-cache" or "eof-reached" or "hwdec-current")
                {
                    PlaybackDiagnostics.Log("mpv", $"session={serial} {name}={Shorten(Json.ToText(data), 60)}");
                }

                break;
            }

            case "file-loaded":
            {
                if (_sessionKind == SessionKind.None)
                {
                    return;
                }

                // CompleteFileLoadedAsync first adds a pending separate audio stream, then raises
                // FileLoaded so the session's resume seek and track setup include the audio.
                _ = CompleteFileLoadedAsync(serial);
                break;
            }

            case "end-file":
            {
                var reason = Json.String(root, "reason") ?? "";
                var error = Json.String(root, "error");
                HandleEndFileOnUi(serial, reason, error);
                break;
            }
        }
    }

    /// <summary>True while the load attempt that started an async step is still the active one.</summary>
    private bool IsCurrentLoad(MpvIpcClient ipc, int serial, int attempt) =>
        !_disposed && serial == _activeSessionId && attempt == _loadAttempt && _sessionKind != SessionKind.None && ipc.IsConnected;

    /// <summary>
    /// Finishes a load after mpv reports <c>file-loaded</c>: adds the separate audio stream of a
    /// split video+audio load, then raises <see cref="FileLoaded"/>.
    /// </summary>
    private async Task CompleteFileLoadedAsync(int serial)
    {
        var ipc = _ipc;
        if (_disposed || ipc is null || !ipc.IsConnected)
        {
            return;
        }

        var attempt = _loadAttempt;
        var audioUrl = _pendingAudioUrl;
        if (!string.IsNullOrWhiteSpace(audioUrl))
        {
            var audioHeaders = _pendingAudioHeaders;
            _pendingAudioUrl = null;
            _pendingAudioHeaders = PlaybackHeaders.Empty;
            await AddSecondaryAudioAsync(ipc, audioUrl, audioHeaders, serial, attempt).ConfigureAwait(true);
        }

        // Drop the completion when another load, stop, end-file or exit happened meanwhile.
        if (!IsCurrentLoad(ipc, serial, attempt) || (_sessionKind == SessionKind.Standard && !_awaitingFileLoaded))
        {
            return;
        }

        _awaitingFileLoaded = false;
        _hasActiveMedia = true;
        var loadedMs = _loadWatch?.Elapsed.TotalMilliseconds ?? 0;
        _loadWatch = null;
        PlaybackDiagnostics.Log("load", $"session={serial} file-loaded after {loadedMs:0}ms local={_activeMediaIsLocal} source={_loadLabel}");
        FileLoaded?.Invoke(this, new MpvFileLoadedEventArgs(_sessionKind == SessionKind.PipeFallback));
    }

    /// <summary>
    /// Adds the separate audio stream of a split video+audio load with <c>audio-add ... select</c>
    /// once mpv has finished opening the file, using the same request headers as the video.
    /// </summary>
    private async Task AddSecondaryAudioAsync(MpvIpcClient ipc, string audioUrl, PlaybackHeaders headers, int serial, int attempt)
    {
        // audio-add has no per-file options map. Apply the same headers globally for the
        // duration of this file, then add the audio URL and select it.
        if (!IsCurrentLoad(ipc, serial, attempt))
        {
            return;
        }

        await ApplyGlobalHeadersAsync(headers).ConfigureAwait(true);
        if (!IsCurrentLoad(ipc, serial, attempt))
        {
            return;
        }

        try
        {
            var audioResponse = await ipc.CommandAsync(
                new object?[] { "audio-add", audioUrl, "select" },
                TimeSpan.FromSeconds(8),
                CancellationToken.None).ConfigureAwait(true);
            if (audioResponse.Success)
            {
                PlaybackDiagnostics.Log("load", $"audio-add ok session={serial}");
                return;
            }

            var detail = Shorten(ErrorFormatter.FromMpv(audioResponse.Error, _mpvLog.Tail()), 160);
            PlaybackDiagnostics.Log("load", $"audio-add failed session={serial}: {detail}");
            if (IsCurrentLoad(ipc, serial, attempt))
            {
                Notice?.Invoke(this, "Video is playing, but the separate audio stream could not be added: " + detail);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            PlaybackDiagnostics.Log("load", $"audio-add failed session={serial}: {ex.GetType().Name}");
            if (IsCurrentLoad(ipc, serial, attempt))
            {
                Notice?.Invoke(this, "Video is playing, but the separate audio stream could not be added.");
            }
        }
    }

    private void HandleEndFileOnUi(int serial, string reason, string? error)
    {
        if (_disposed || serial != _activeSessionId || _sessionKind == SessionKind.None)
        {
            return;
        }

        // "stop" is produced by our own Stop/Load replace and "redirect" by HLS redirects.
        if (reason is not ("eof" or "error"))
        {
            return;
        }

        if (reason == "error")
        {
            PlaybackDiagnostics.Log("load", $"session={serial} end-file error while loading={_awaitingFileLoaded}: {Shorten(error ?? "", 200)}");
        }

        if (_sessionKind == SessionKind.PipeFallback)
        {
            if (_fallbackEndRaised)
            {
                return;
            }

            _fallbackEndRaised = true;
            _hasActiveMedia = false;
            _awaitingFileLoaded = false;
            _ = FinishPipeFallbackAfterEndFileAsync(serial, reason, error);
            return;
        }

        // On a normal end of file --keep-open=yes holds the last frame and mpv stays paused on it.
        // Keep the media active so the session can replay with a seek or pause change.
        if (reason == "eof")
        {
            _awaitingFileLoaded = false;
            _loadAttempt++;
            _pendingAudioUrl = null;
            _pendingAudioHeaders = PlaybackHeaders.Empty;
            PlaybackEnded?.Invoke(this, new MpvPlaybackEndedEventArgs(reason, error, null, false));
            return;
        }

        var loadFailure = _awaitingFileLoaded;
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _loadAttempt++;
        _pendingAudioUrl = null;
        _pendingAudioHeaders = PlaybackHeaders.Empty;
        _videoHost.SetSurfaceVisible(false);
        var mapped = ErrorFormatter.FromMpv(error, _mpvLog.Tail());
        PlaybackEnded?.Invoke(this, new MpvPlaybackEndedEventArgs(reason, error, mapped, false, loadFailure));
    }

    private async Task FinishPipeFallbackAfterEndFileAsync(int serial, string reason, string? mpvError)
    {
        _videoHost.SetSurfaceVisible(false);
        var producer = _producer;
        var producerLog = _producerLog;
        int? producerExitCode = null;

        if (producer is not null)
        {
            try
            {
                await producer.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(450)).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
            }

            if (producer.HasExited)
            {
                producerExitCode = SafeExitCode(producer);
            }
        }

        var mapped = DetermineFallbackError(reason, mpvError, producerExitCode, producerLog?.ErrorText, _mpvLog?.Tail());
        await CleanupPipeSessionCoreAsync(invalidateSession: false).ConfigureAwait(true);

        if (_disposed || serial != _activeSessionId)
        {
            return;
        }

        PlaybackEnded?.Invoke(this, new MpvPlaybackEndedEventArgs(mapped is null ? "eof" : "error", mpvError, mapped, true));
    }

    private async Task FinishPipeFallbackAfterExitAsync(int serial, int mpvExitCode)
    {
        var producer = _producer;
        var producerLog = _producerLog;
        int? producerExitCode = null;

        if (producer is not null)
        {
            try
            {
                await producer.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(450)).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
            }

            if (producer.HasExited)
            {
                producerExitCode = SafeExitCode(producer);
            }
        }

        var mapped = DetermineFallbackError("exit", null, producerExitCode, producerLog?.ErrorText, _mpvLog?.Tail());
        if (mapped is null && mpvExitCode != 0)
        {
            mapped = ErrorFormatter.FromMpv($"mpv exited with code {mpvExitCode}.", _mpvLog?.Tail());
        }

        await CleanupPipeSessionCoreAsync(invalidateSession: false).ConfigureAwait(true);

        if (_disposed || serial != _activeSessionId)
        {
            return;
        }

        PlaybackEnded?.Invoke(this, new MpvPlaybackEndedEventArgs(mapped is null ? "eof" : "error", null, mapped, true));
    }

    private static string? DetermineFallbackError(
        string reason,
        string? mpvError,
        int? producerExitCode,
        string? producerErrors,
        string? mpvLog)
    {
        if (reason == "error")
        {
            if (!string.IsNullOrWhiteSpace(producerErrors))
            {
                return ErrorFormatter.FromYtDlp(producerErrors + "\n" + (mpvError ?? ""));
            }

            return ErrorFormatter.FromMpv(mpvError, mpvLog);
        }

        if (producerExitCode is > 0)
        {
            return ErrorFormatter.FromYtDlp(producerErrors);
        }

        if (!string.IsNullOrWhiteSpace(producerErrors))
        {
            return ErrorFormatter.FromYtDlp(producerErrors);
        }

        return null;
    }

    private void HandleMpvExitedOnUi(Process process, SessionKind kind, int serial, int exitCode)
    {
        if (_disposed || serial != _activeSessionId)
        {
            return;
        }

        if (kind == SessionKind.Standard)
        {
            if (!ReferenceEquals(_mpv, process))
            {
                return;
            }

            StopPolling();
            var ipc = _ipc;
            _ipc = null;
            _mpv = null;
            _sessionKind = SessionKind.None;
            _hasActiveMedia = false;
            _awaitingFileLoaded = false;
            _loadAttempt++;
            _pendingAudioUrl = null;
            _pendingAudioHeaders = PlaybackHeaders.Empty;
            _videoHost.SetSurfaceVisible(false);
            _videoHost.DetachMpvChild();
            if (ipc is not null)
            {
                _ = ipc.DisposeAsync().AsTask();
            }

            var mapped = ErrorFormatter.FromMpv($"mpv exited with code {exitCode}.", _mpvLog.Tail());
            FatalSessionError?.Invoke(this, mapped);
            return;
        }

        if (kind == SessionKind.PipeFallback)
        {
            if (!ReferenceEquals(_mpv, process))
            {
                return;
            }

            if (_fallbackEndRaised)
            {
                _ = CleanupPipeSessionCoreAsync(invalidateSession: false);
                return;
            }

            _fallbackEndRaised = true;
            _hasActiveMedia = false;
            _awaitingFileLoaded = false;
            _videoHost.SetSurfaceVisible(false);
            _ = FinishPipeFallbackAfterExitAsync(serial, exitCode);
        }
    }

    private async Task CleanupPipeSessionCoreAsync(bool invalidateSession)
    {
        _videoHost.SetSurfaceVisible(false);

        if (invalidateSession)
        {
            _activeSessionId = ++_sessionSequence;
        }

        StopPolling();
        var producer = _producer;
        var mpv = _mpv;
        var ipc = _ipc;
        var forwardTask = _forwardTask;
        var pipeCts = _pipeCts;
        var producerLogTask = _producerLogTask;
        var mpvLogTask = _mpvLogTask;

        _producer = null;
        _mpv = null;
        _ipc = null;
        _pipeCts = null;
        _forwardTask = null;
        _producerLogTask = null;
        _mpvLogTask = null;
        _sessionKind = SessionKind.None;
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _fallbackEndRaised = false;

        try
        {
            pipeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Kill the producer first, then mpv. Both are also in the job object.
        KillProcessTree(producer);
        KillProcessTree(mpv);

        await WaitForExitQuietlyAsync(producer).ConfigureAwait(false);
        await WaitForExitQuietlyAsync(mpv).ConfigureAwait(false);

        if (forwardTask is not null)
        {
            try
            {
                await forwardTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        if (ipc is not null)
        {
            await ipc.DisposeAsync().ConfigureAwait(false);
        }

        await WaitQuietlyAsync(producerLogTask).ConfigureAwait(false);
        await WaitQuietlyAsync(mpvLogTask).ConfigureAwait(false);

        pipeCts?.Dispose();
        producer?.Dispose();
        mpv?.Dispose();

        _videoHost.DetachMpvChild();
    }

    private async Task QuitStandardSessionAsync()
    {
        _videoHost.SetSurfaceVisible(false);

        if (_sessionKind != SessionKind.Standard && _mpv is null && _ipc is null)
        {
            return;
        }

        _activeSessionId = ++_sessionSequence;
        StopPolling();

        var ipc = _ipc;
        var mpv = _mpv;
        var mpvLogTask = _mpvLogTask;

        _ipc = null;
        _mpv = null;
        _sessionKind = SessionKind.None;
        _hasActiveMedia = false;
        _awaitingFileLoaded = false;
        _mpvLogTask = null;

        if (ipc is not null && ipc.IsConnected)
        {
            try
            {
                await ipc.CommandAsync(new object?[] { "quit" }, TimeSpan.FromMilliseconds(450)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
            {
            }
        }

        if (mpv is not null)
        {
            try
            {
                if (!mpv.HasExited)
                {
                    await mpv.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                KillProcessTree(mpv);
                await WaitForExitQuietlyAsync(mpv).ConfigureAwait(false);
            }
        }

        if (ipc is not null)
        {
            await ipc.DisposeAsync().ConfigureAwait(false);
        }

        await WaitQuietlyAsync(mpvLogTask).ConfigureAwait(false);
        mpv?.Dispose();
        _videoHost.DetachMpvChild();
    }

    private static async Task WaitForExitQuietlyAsync(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1800)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            KillProcessTree(process);
        }
    }

    private static async Task WaitQuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static Task PumpLogAsync(StreamReader reader, SessionLog log)
    {
        return Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length > 0)
                    {
                        log.Add(line);
                        if (log.Name == "mpv")
                        {
                            PlaybackDiagnostics.Log("mpv-log", line);
                        }
                        else if (log.Name == "yt-dlp")
                        {
                            PlaybackDiagnostics.LogYtDlp("PIPE " + line);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        });
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void KillProcessTree(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    private static string NewPipeName() => $"spektor-{Environment.ProcessId}-{Guid.NewGuid():N}";

    private static string Shorten(string text, int max)
    {
        var singleLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return singleLine.Length <= max ? singleLine : singleLine[..(max - 1)] + "…";
    }

    private void PostToUi(Action action)
    {
        _ui.Post(_ => action(), null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            await QuitStandardSessionAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        try
        {
            await CleanupPipeSessionCoreAsync(invalidateSession: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        _videoHost.DetachMpvChild();
    }

    private sealed class PollStats
    {
        private readonly object _sync = new();
        private int _timeCount;
        private double _timeSum;
        private double _timeMax;
        private int _cacheCount;
        private double _cacheSum;
        private double _cacheMax;
        private int _uiCount;
        private double _uiSum;
        private double _uiMax;
        private long _tickGapMax;
        private string _cacheSnapshot = "cache=none";

        public void RecordTimePos(double ms)
        {
            lock (_sync)
            {
                _timeCount++;
                _timeSum += ms;
                if (ms > _timeMax)
                {
                    _timeMax = ms;
                }
            }
        }

        public void RecordCacheRequest(double ms)
        {
            lock (_sync)
            {
                _cacheCount++;
                _cacheSum += ms;
                if (ms > _cacheMax)
                {
                    _cacheMax = ms;
                }
            }
        }

        public void RecordUiDispatch(double ms)
        {
            lock (_sync)
            {
                _uiCount++;
                _uiSum += ms;
                if (ms > _uiMax)
                {
                    _uiMax = ms;
                }
            }
        }

        public void RecordTickGap(long ms)
        {
            lock (_sync)
            {
                if (ms > _tickGapMax)
                {
                    _tickGapMax = ms;
                }
            }
        }

        public void RecordCacheSnapshot(string snapshot)
        {
            lock (_sync)
            {
                _cacheSnapshot = snapshot;
            }
        }

        public string TakeSummary()
        {
            lock (_sync)
            {
                var text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"ipc time-pos n={_timeCount} avg={Average(_timeSum, _timeCount):0.0}ms max={_timeMax:0.0}ms; cache n={_cacheCount} avg={Average(_cacheSum, _cacheCount):0.0}ms max={_cacheMax:0.0}ms; ui n={_uiCount} avg={Average(_uiSum, _uiCount):0.0}ms max={_uiMax:0.0}ms; tickGapMax={_tickGapMax}ms; {_cacheSnapshot}");
                _timeCount = 0;
                _timeSum = 0;
                _timeMax = 0;
                _cacheCount = 0;
                _cacheSum = 0;
                _cacheMax = 0;
                _uiCount = 0;
                _uiSum = 0;
                _uiMax = 0;
                _tickGapMax = 0;
                return text;
            }
        }

        private static double Average(double sum, int count) => count > 0 ? sum / count : 0;
    }

    private sealed class SessionLog
    {
        private readonly Queue<string> _lines = new();
        private readonly object _sync = new();

        public SessionLog(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public void Add(string line)
        {
            if (line.Length > 1000)
            {
                line = line[..1000];
            }

            lock (_sync)
            {
                _lines.Enqueue(line);
                while (_lines.Count > 80)
                {
                    _lines.Dequeue();
                }
            }
        }

        public string Tail()
        {
            lock (_sync)
            {
                return string.Join("\n", _lines);
            }
        }

        public string ErrorText
        {
            get
            {
                lock (_sync)
                {
                    return string.Join("\n", _lines.Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase)));
                }
            }
        }
    }
}
