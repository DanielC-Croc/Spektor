using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>
/// Plays the last 5 seconds of a local clip inside a VideoHost for hover previews. Each start
/// runs one short mpv process with caching off and no audio, starts 5 seconds before the end,
/// and exits when the clip ends. Nothing is stored or reused between hovers.
/// </summary>
public sealed class ClipPreviewPlayer : IAsyncDisposable
{
    private readonly VideoHost _host;
    private readonly string _mpvPath;
    private readonly SynchronizationContext _ui;
    private Process? _mpv;
    private CancellationTokenSource? _cts;
    private int _generation;
    private bool _disposed;

    public ClipPreviewPlayer(VideoHost host, string mpvPath)
    {
        _host = host;
        _mpvPath = (mpvPath ?? "").Trim();
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    }

    public async Task<bool> StartAsync(string filePath)
    {
        Stop();
        if (_disposed)
        {
            return false;
        }

        var hostHandle = _host.HostHandle;
        if (hostHandle == IntPtr.Zero || _mpvPath.Length == 0 || !File.Exists(_mpvPath) || !File.Exists(filePath))
        {
            return false;
        }

        var generation = ++_generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        var stopwatch = Stopwatch.StartNew();
        var pipeName = "spektor-preview-" + Guid.NewGuid().ToString("N");

        var startInfo = new ProcessStartInfo
        {
            FileName = _mpvPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_mpvPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in new[]
                 {
                     "--no-config", "--force-window=immediate", "--keep-open=no", "--idle=no",
                     "--osc=no", "--input-default-bindings=no", "--input-vo-keyboard=no",
                     "--input-terminal=no", "--cursor-autohide=no", "--osd-on-seek=no",
                     "--mute=yes", "--volume=0", "--aid=no", "--sid=no",
                     "--cache=no", "--cache-on-disk=no", "--vo=gpu", "--hwdec=no",
                     "--start=-5", "--length=5",
                     "--wid=" + hostHandle.ToString(CultureInfo.InvariantCulture),
                     "--input-ipc-server=" + @"\\.\pipe\" + pipeName,
                     "--msg-level=all=error", "--term-status-msg=",
                     filePath
                 })
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process process;
        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                return false;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            PlaybackDiagnostics.Log("preview", $"start failed: {ex.GetType().Name}");
            return false;
        }

        JobObjectManager.Shared.Register(process);
        _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
        _mpv = process;

        try
        {
            // Wait for mpv to configure video output and start playing before the host is shown,
            // so the card never flashes a black box while the decoder warms up.
            var firstFrameTask = WaitForFirstFrameAsync(pipeName, TimeSpan.FromMilliseconds(2500), token);
            var attached = await _host.AttachToMpvChildAsync(process, TimeSpan.FromSeconds(3), token).ConfigureAwait(true);
            if (generation != _generation || token.IsCancellationRequested || _disposed)
            {
                return false;
            }

            if (attached)
            {
                var frameReady = await firstFrameTask.ConfigureAwait(true);
                if (generation != _generation || token.IsCancellationRequested || _disposed)
                {
                    return false;
                }

                if (!process.HasExited)
                {
                    _host.SetSurfaceVisible(true);
                }

                PlaybackDiagnostics.Log(
                    "preview",
                    $"started {Path.GetFileName(filePath)} attached={attached} frame={frameReady} after={stopwatch.ElapsedMilliseconds}ms");
            }
            else
            {
                PlaybackDiagnostics.Log("preview", $"started {Path.GetFileName(filePath)} attached=False after={stopwatch.ElapsedMilliseconds}ms");
            }

            _ = WatchExitAsync(process, generation);
            return attached;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            PlaybackDiagnostics.Log("preview", $"attach failed: {ex.GetType().Name}");
            return false;
        }
    }

    private async Task WatchExitAsync(Process process, int generation)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        _ui.Post(_ =>
        {
            if (generation != _generation || _disposed)
            {
                return;
            }

            _host.SetSurfaceVisible(false);
            _host.DetachMpvChild();
            if (ReferenceEquals(_mpv, process))
            {
                _mpv = null;
                process.Dispose();
            }
        }, null);
    }

    /// <summary>Stops the preview process and hides the preview surface. Safe to call repeatedly.</summary>
    public void Stop()
    {
        _generation++;
        var cts = _cts;
        _cts = null;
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

        var process = _mpv;
        _mpv = null;
        if (process is not null)
        {
            Kill(process);
            process.Dispose();
        }

        if (!_disposed)
        {
            _host.SetSurfaceVisible(false);
            _host.DetachMpvChild();
        }
    }

    private static async Task<bool> WaitForFirstFrameAsync(string pipeName, TimeSpan timeout, CancellationToken token)
    {
        var ipc = new MpvIpcClient();
        try
        {
            await ipc.ConnectAsync(pipeName, TimeSpan.FromMilliseconds(1500), token).ConfigureAwait(false);
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout && !token.IsCancellationRequested && ipc.IsConnected)
            {
                var configured = await ipc.GetPropertyAsync("vo-configured", token).ConfigureAwait(false);
                if (configured.Success && Json.ToBool(configured.Data) == true)
                {
                    var idle = await ipc.GetPropertyAsync("core-idle", token).ConfigureAwait(false);
                    if (idle.Success && Json.ToBool(idle.Data) == false)
                    {
                        return true;
                    }
                }

                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            await ipc.DisposeAsync().ConfigureAwait(false);
        }

        return false;
    }

    private static void Kill(Process process)
    {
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

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        Stop();
        return ValueTask.CompletedTask;
    }
}
