using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    // Real bundled mpv with --keep-open=yes: seeking to the duration raises eof-reached and holds
    // the last frame paused; seeking back and unpausing clears eof-reached and plays on.
    private static async Task RealMpvSeekToEndChecks()
    {
        var mpv = Environment.GetEnvironmentVariable("SPEKTOR_MPV") ?? "";
        if (mpv.Length == 0 || !File.Exists(mpv))
        {
            Console.WriteLine("      skipped: SPEKTOR_MPV is not set to mpv.exe");
            return;
        }

        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the real mpv check");

        using var dir = new TempDir("mpv-end-seek");
        var source = Path.Combine(dir.Path, "endseek.mkv");
        var generate = await RunProcessAsync(
            ffmpeg,
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=160x120:rate=10",
                "-t", "2", "-c:v", "mpeg4", source
            },
            CancellationToken.None).ConfigureAwait(false);
        Check(generate.ExitCode == 0 && File.Exists(source), "could not generate the mpv test clip: " + generate.StdErr);

        var pipeName = "noct_mpv_end_" + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(mpv)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in new[]
        {
            "--no-config", "--idle=yes", "--keep-open=yes", "--vo=null", "--ao=null", "--terminal=no",
            "--force-window=no", "--audio-display=no", "--pause=no", "--input-ipc-server=\\\\.\\pipe\\" + pipeName, source
        })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("mpv did not start");
        NamedPipeClientStream? pipe = null;
        StreamWriter? writer = null;
        StreamReader? reader = null;
        try
        {
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                try
                {
                    await pipe.ConnectAsync(200).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                }
                catch (IOException)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }

            Check(pipe.IsConnected, "real mpv IPC pipe connected");
            writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            reader = new StreamReader(pipe, new UTF8Encoding(false));
            var requestId = 0;

            async Task<JsonElement> CommandAsync(params object[] command)
            {
                var id = ++requestId;
                await writer.WriteLineAsync(JsonSerializer.Serialize(new Dictionary<string, object?> { ["command"] = command, ["request_id"] = id })).ConfigureAwait(false);
                while (true)
                {
                    var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                    if (line is null)
                    {
                        throw new EndOfStreamException("mpv IPC closed");
                    }

                    if (!line.Contains("\"request_id\":" + id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(line);
                    return document.RootElement.Clone();
                }
            }

            async Task<string?> PropertyAsync(string name)
            {
                var response = await CommandAsync("get_property", name).ConfigureAwait(false);
                if (!response.TryGetProperty("data", out var data))
                {
                    return null;
                }

                return data.ValueKind == JsonValueKind.String ? data.GetString() : data.ToString();
            }

            async Task<bool> WaitForAsync(Func<Task<bool>> predicate, int timeoutMs)
            {
                var until = Environment.TickCount64 + timeoutMs;
                while (Environment.TickCount64 < until)
                {
                    if (await predicate().ConfigureAwait(false))
                    {
                        return true;
                    }

                    await Task.Delay(80).ConfigureAwait(false);
                }

                return await predicate().ConfigureAwait(false);
            }

            var loaded = await WaitForAsync(async () =>
            {
                var duration = await PropertyAsync("duration").ConfigureAwait(false);
                return !string.IsNullOrEmpty(duration) && duration != "null";
            }, 6000).ConfigureAwait(false);
            Check(loaded, "real mpv loaded the test clip with a duration");
            await CommandAsync("set_property", "pause", false).ConfigureAwait(false);
            await Task.Delay(120).ConfigureAwait(false);

            // The session sends an absolute seek to the duration when a forward skip reaches the end.
            await CommandAsync("seek", 0.6, "absolute").ConfigureAwait(false);
            await Task.Delay(120).ConfigureAwait(false);
            await CommandAsync("seek", 2.0, "absolute").ConfigureAwait(false);
            var ended = await WaitForAsync(async () => string.Equals(await PropertyAsync("eof-reached").ConfigureAwait(false), "true", StringComparison.OrdinalIgnoreCase), 2500).ConfigureAwait(false);
            Check(ended, "real mpv reports eof-reached after seeking to the duration");
            Check(string.Equals(await PropertyAsync("pause").ConfigureAwait(false), "true", StringComparison.OrdinalIgnoreCase), "real mpv pauses on the held last frame");
            Check(string.Equals(await PropertyAsync("idle-active").ConfigureAwait(false), "false", StringComparison.OrdinalIgnoreCase), "keep-open mpv stays on the ended media instead of going idle");
            var heldPosition = ParseInvariant(await PropertyAsync("time-pos").ConfigureAwait(false));
            Check(heldPosition is > 1.8, "held end position is at the total time, got " + heldPosition);

            // Timeline seek from the end: seek back, unpause, and the end flag clears.
            await CommandAsync("seek", 0.5, "absolute").ConfigureAwait(false);
            await CommandAsync("set_property", "pause", false).ConfigureAwait(false);
            var resumed = await WaitForAsync(async () => !string.Equals(await PropertyAsync("eof-reached").ConfigureAwait(false), "true", StringComparison.OrdinalIgnoreCase), 1500).ConfigureAwait(false);
            Check(resumed, "real mpv clears eof-reached after seeking back from the end");
            await Task.Delay(250).ConfigureAwait(false);
            var movedPosition = ParseInvariant(await PropertyAsync("time-pos").ConfigureAwait(false));
            Check(movedPosition is > 0.45 and < 1.9, "real mpv plays on after seeking back from the end, position=" + movedPosition);
            try
            {
                await writer.WriteLineAsync("{\"command\":[\"quit\"]}").ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
        }
        finally
        {
            try
            {
                if (writer is not null)
                {
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            try
            {
                reader?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            try
            {
                if (!process.HasExited && !process.WaitForExit(1500))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
        }
    }

    // Real ffmpeg frame extraction for the seek bar hover HUD and storyboard strip.
    private static async Task RealFramePreviewChecks()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("SPEKTOR_FFMPEG") ?? "";
        Check(File.Exists(ffmpeg), "SPEKTOR_FFMPEG must point to ffmpeg.exe for the frame preview check");

        using var dir = new TempDir("frame-preview");
        var source = Path.Combine(dir.Path, "preview.mp4");
        var generate = await RunProcessAsync(
            ffmpeg,
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=size=160x120:rate=10",
                "-t", "2", "-c:v", "mpeg4", source
            },
            CancellationToken.None).ConfigureAwait(false);
        Check(generate.ExitCode == 0 && File.Exists(source), "could not generate the frame preview test clip: " + generate.StdErr);

        using var service = new FramePreviewService { FfmpegPath = ffmpeg };
        Check(service.CanExtract, "ffmpeg path enables frame extraction");
        service.SetMedia("preview-media", source, PlaybackHeaders.Empty, isRemote: false, 2.0, available: true);
        var hover = await service.GetFrameAsync(1.0, 168, CancellationToken.None).ConfigureAwait(false);
        Check(hover is not null, "hover frame preview extracts a frame with real ffmpeg");
        Check(hover!.PixelWidth == 168 && hover.PixelHeight > 0, "hover frame preview is scaled to the HUD width");
        var exact = await service.GetFrameExactAsync(0.5, 160, CancellationToken.None).ConfigureAwait(false);
        Check(exact is not null, "storyboard frame extraction works with real ffmpeg");
        service.Clear();
    }

    private static double? ParseInvariant(string? text) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;
}
