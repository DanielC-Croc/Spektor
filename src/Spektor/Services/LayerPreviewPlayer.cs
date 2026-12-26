using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Spektor.Models;
using Spektor.Views;

namespace Spektor.Services;

/// <summary>
/// Live preview player for one timeline layer. A video layer runs a second mpv in a small owned overlay window;
/// an audio layer runs a headless mpv. Both follow the main editor transport (position, play/pause, volume).
/// </summary>
internal sealed class LayerPreviewPlayer : IAsyncDisposable
{
    private readonly Window _owner;
    private readonly EditorLayer _layer;
    private readonly string _mpvPath;
    private readonly string _pipeName;
    private readonly string _pipePath;
    private readonly bool _isVideo;

    private Process? _process;
    private MpvIpcClient? _ipc;
    private LayerPreviewWindow? _window;
    private TaskCompletionSource<bool>? _fileLoadedTcs;
    private Task<bool>? _startTask;

    private bool _disposed;
    private bool _fileLoaded;
    private bool _failed;
    private bool? _paused;
    private double _lastSeek = double.NaN;
    private double _lastVolume = double.NaN;
    private double _lastSpeed = double.NaN;
    private string? _lastAf;
    private string _startedPath = "";
    private long _lastDriftCheckTick;
    private bool _windowShown;
    private bool _surfaceAttached;
    private bool _loggedReady;

    public LayerPreviewPlayer(Window owner, EditorLayer layer, string mpvPath)
    {
        _owner = owner;
        _layer = layer;
        _mpvPath = mpvPath;
        _isVideo = layer.Kind == LayerKind.Video;
        _pipeName = "spektor-layer-" + Guid.NewGuid().ToString("N");
        _pipePath = @"\\.\pipe\" + _pipeName;
    }

    public EditorLayer Layer => _layer;
    public bool Failed => _failed;

    /// <summary>True when the layer now points at a different file, so the pump replaces this player.</summary>
    public bool NeedsRestart => _startedPath.Length > 0 && !string.Equals(_startedPath, _layer.SourcePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Syncs the layer player with the main timeline. <paramref name="timelinePos"/> is the main position in source seconds.
    /// <paramref name="pipRect"/> is the screen rectangle for video layers, in device-independent pixels.
    /// </summary>
    public async Task SyncAsync(
        double timelinePos,
        bool playing,
        bool forceSeek,
        double masterVolume,
        bool masterMuted,
        Rect pipRect,
        bool ownerTopmost)
    {
        if (_disposed || _failed || !_isVideo && _layer.Kind != LayerKind.Audio)
        {
            return;
        }

        var inRange = timelinePos >= _layer.StartSeconds - 0.001 && timelinePos <= _layer.EndSeconds + 0.001;
        var videoActive = _isVideo && inRange && !_layer.Hidden;
        var audioActive = inRange && !_layer.Muted && _layer.Volume > 0 && (string.IsNullOrEmpty(_layer.SourcePath) == false);
        var active = videoActive || (inRange && !_layer.Muted);

        if (!active)
        {
            if (_window is not null && _windowShown)
            {
                _window.Hide();
                _windowShown = false;
                _window.Host.SetSurfaceVisible(false);
            }

            if (_ipc is { IsConnected: true })
            {
                await TrySetPauseAsync(true).ConfigureAwait(true);
            }

            return;
        }

        if (!await EnsureStartedAsync().ConfigureAwait(true))
        {
            return;
        }

        if (_layer.Kind == LayerKind.Audio && (_layer.Muted || _layer.Volume <= 0))
        {
            await TrySetPauseAsync(true).ConfigureAwait(true);
            return;
        }

        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        await ApplyAudioFxAsync(ipc).ConfigureAwait(true);

        // Video window visibility and placement.
        if (_isVideo && _window is not null)
        {
            if (videoActive)
            {
                _window.Place(pipRect.Left, pipRect.Top, pipRect.Width, pipRect.Height, ownerTopmost);
                if (!_window.IsVisible)
                {
                    _window.ShowPassive(ownerTopmost);
                }
                else if (_window.Topmost != ownerTopmost)
                {
                    _window.Topmost = ownerTopmost;
                }

                if (!_windowShown)
                {
                    _windowShown = true;
                    _window.Host.SetSurfaceVisible(true);
                }
            }
            else if (_windowShown)
            {
                _window.Hide();
                _windowShown = false;
                _window.Host.SetSurfaceVisible(false);
            }
        }

        // Volume: layer gain times the main player volume, unless muted.
        var desiredVolume = _layer.Muted || masterMuted
            ? 0.0
            : Math.Clamp(Math.Round(masterVolume * _layer.Volume / 100.0), 0, 300);
        if (double.IsNaN(_lastVolume) || Math.Abs(desiredVolume - _lastVolume) >= 1)
        {
            _lastVolume = desiredVolume;
            await TrySetVolumeAsync(desiredVolume).ConfigureAwait(true);
        }

        var maxSource = _layer.SourceDurationSeconds > 0 ? _layer.SourceDurationSeconds : double.MaxValue;
        var speed = LayerAudioFx.ClampSpeed(_layer.AudioSpeed);
        var target = Math.Clamp(_layer.SourceInSeconds + (timelinePos - _layer.StartSeconds) * speed, 0, Math.Max(0, maxSource - 0.01));
        if (double.IsNaN(target) || target < 0)
        {
            target = 0;
        }

        // Audio layers pause when muted; a video layer keeps playing (silently) so its picture stays live.
        var effectivePlaying = playing && inRange && (_isVideo || !_layer.Muted);
        if (!effectivePlaying)
        {
            var wasPaused = _paused != true;
            if (wasPaused)
            {
                await TrySetPauseAsync(true).ConfigureAwait(true);
            }

            if (forceSeek || wasPaused || double.IsNaN(_lastSeek) || Math.Abs(target - _lastSeek) > 0.02)
            {
                await TrySeekAsync(target).ConfigureAwait(true);
            }

            return;
        }

        if (_paused != false)
        {
            await TrySetPauseAsync(false).ConfigureAwait(true);
            if (forceSeek || double.IsNaN(_lastSeek) || Math.Abs(target - _lastSeek) > 0.12)
            {
                await TrySeekAsync(target).ConfigureAwait(true);
            }

            _lastDriftCheckTick = Environment.TickCount64;
            return;
        }

        if (forceSeek || double.IsNaN(_lastSeek) || Math.Abs(target - _lastSeek) > 0.4)
        {
            await TrySeekAsync(target).ConfigureAwait(true);
            _lastDriftCheckTick = Environment.TickCount64;
            return;
        }

        // While playing, correct slow drift about once a second.
        var now = Environment.TickCount64;
        if (now - _lastDriftCheckTick < 1000)
        {
            return;
        }

        _lastDriftCheckTick = now;
        try
        {
            var response = await ipc.GetPropertyAsync("time-pos").ConfigureAwait(true);
            if (response.Success && response.Data is { } data && data.ValueKind == JsonValueKind.Number && data.TryGetDouble(out var layerPos))
            {
                if (Math.Abs(layerPos - target) > 0.35)
                {
                    await TrySeekAsync(target).ConfigureAwait(true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task<bool> EnsureStartedAsync()
    {
        if (_fileLoaded)
        {
            return true;
        }

        if (_startTask is not null)
        {
            return await _startTask.ConfigureAwait(true);
        }

        _startTask = StartCoreAsync();
        var ok = await _startTask.ConfigureAwait(true);
        if (!ok)
        {
            _failed = true;
        }

        return ok;
    }

    private async Task<bool> StartCoreAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_mpvPath) || !File.Exists(_mpvPath) ||
                string.IsNullOrWhiteSpace(_layer.SourcePath) || !File.Exists(_layer.SourcePath))
            {
                return false;
            }

            IntPtr hostHandle = IntPtr.Zero;
            if (_isVideo)
            {
                _window = new LayerPreviewWindow(_owner);
                _window.ShowPassive(_owner.Topmost);
                for (var i = 0; i < 60 && _window.Host.HostHandle == IntPtr.Zero; i++)
                {
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    if (_window.Host.HostHandle == IntPtr.Zero)
                    {
                        await Task.Delay(25).ConfigureAwait(true);
                    }
                }

                hostHandle = _window.Host.HostHandle;
                if (hostHandle == IntPtr.Zero)
                {
                    return false;
                }
            }

            var args = new List<string>
            {
                "--no-config",
                "--idle=yes",
                "--keep-open=yes",
                "--pause=yes",
                "--osc=no",
                "--osd-level=0",
                "--osd-on-seek=no",
                "--input-default-bindings=no",
                "--input-vo-keyboard=no",
                "--input-terminal=no",
                "--cursor-autohide=no",
                "--volume=100",
                "--volume-max=300",
                "--save-position-on-quit=no",
                "--cache=yes",
                "--cache-on-disk=no",
                "--demuxer-max-bytes=100000000",
                "--demuxer-max-back-bytes=50000000",
                "--msg-level=all=error",
                "--input-ipc-server=" + _pipePath
            };

            if (_isVideo)
            {
                args.Add("--force-window=immediate");
                args.Add("--hwdec=auto-safe");
                args.Add("--wid=" + unchecked((uint)hostHandle.ToInt64()).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                args.Add("--no-video");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = _mpvPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = false,
                WorkingDirectory = Path.GetDirectoryName(_mpvPath) ?? AppContext.BaseDirectory
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return false;
            }

            JobObjectManager.Shared.Register(process);
            _process = process;
            _ = DrainErrorsAsync(process);

            var ipc = new MpvIpcClient();
            ipc.EventReceived += OnIpcEvent;
            await ipc.ConnectAsync(_pipeName, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(true);
            _ipc = ipc;

            _fileLoadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadResponse = await ipc.CommandAsync(new object?[] { "loadfile", _layer.SourcePath, "replace" }, TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            if (!loadResponse.Success)
            {
                return false;
            }

            if (_isVideo && _window is not null)
            {
                var attached = await _window.Host.AttachToMpvChildAsync(process, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(true);
                if (!attached)
                {
                    return false;
                }

                _surfaceAttached = true;
                _window.Host.SetSurfaceVisible(true);
            }

            var loaded = await Task.WhenAny(_fileLoadedTcs.Task, Task.Delay(6000)).ConfigureAwait(true);
            if (loaded != _fileLoadedTcs.Task)
            {
                PlaybackDiagnostics.Log("layer", $"load timeout for {_layer.Kind} layer {_layer.Id}");
                return false;
            }

            _fileLoaded = true;
            _startedPath = _layer.SourcePath;
            if (!_loggedReady)
            {
                _loggedReady = true;
                PlaybackDiagnostics.Log("layer", $"started {_layer.Kind} layer {_layer.Id} video={_isVideo} source={Path.GetFileName(_layer.SourcePath)}");
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
            PlaybackDiagnostics.Log("layer", $"start failed for layer {_layer.Id}: {ex.GetType().Name}");
            return false;
        }
    }

    private void OnIpcEvent(JsonElement element)
    {
        try
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty("event", out var name) &&
                name.GetString() == "file-loaded")
            {
                _fileLoadedTcs?.TrySetResult(true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private static async Task DrainErrorsAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Applies the layer's sound effects: playback speed plus the ffmpeg pitch / filter chain.</summary>
    private async Task ApplyAudioFxAsync(MpvIpcClient ipc)
    {
        var speed = LayerAudioFx.ClampSpeed(_layer.AudioSpeed);
        if (double.IsNaN(_lastSpeed) || Math.Abs(speed - _lastSpeed) > 0.0001)
        {
            try
            {
                var response = await ipc.SetPropertyAsync("speed", speed).ConfigureAwait(true);
                if (response.Success)
                {
                    _lastSpeed = speed;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        var af = LayerAudioFx.BuildMpvAf(_layer.AudioPitchSemitones, _layer.AudioFilter);
        if (_lastAf is null || !string.Equals(_lastAf, af, StringComparison.Ordinal))
        {
            try
            {
                var response = await ipc.SetPropertyAsync("af", af).ConfigureAwait(true);
                if (response.Success)
                {
                    _lastAf = af;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task TrySetPauseAsync(bool paused)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        try
        {
            var response = await ipc.SetPropertyAsync("pause", paused).ConfigureAwait(true);
            if (response.Success)
            {
                _paused = paused;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task TrySeekAsync(double seconds)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        try
        {
            var response = await ipc.CommandAsync(new object?[] { "seek", seconds, "absolute+exact" }, TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            if (response.Success)
            {
                _lastSeek = seconds;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task TrySetVolumeAsync(double volume)
    {
        var ipc = _ipc;
        if (ipc is null || !ipc.IsConnected)
        {
            return;
        }

        try
        {
            await ipc.SetPropertyAsync("volume", volume).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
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
            if (_ipc is { IsConnected: true })
            {
                await _ipc.CommandAsync(new object?[] { "quit" }, TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        if (_ipc is not null)
        {
            _ipc.EventReceived -= OnIpcEvent;
            try
            {
                await _ipc.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }

            _ipc = null;
        }

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }

            _process.Dispose();
            _process = null;
        }

        if (_window is not null)
        {
            try
            {
                if (_surfaceAttached)
                {
                    _window.Host.DetachMpvChild();
                }

                _window.Host.SetSurfaceVisible(false);
                _window.Close();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            _window = null;
        }
    }
}
