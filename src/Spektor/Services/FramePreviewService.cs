using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using Spektor.Models;

namespace Spektor.Controls
{
    /// <summary>One storyboard tile: the tile index and the exact time it shows.</summary>
    public sealed record StoryboardTile(int Index, double TimeSeconds);
}

namespace Spektor.Services
{
using Spektor.Controls;

/// <summary>Pure storyboard and hover-frame planning helpers.</summary>
public static class StoryboardPlan
{
    public const double BucketSeconds = 0.5;

    /// <summary>Snaps a time to its 0.5 s bucket, kept inside [0, duration).</summary>
    public static double QuantizeTime(double seconds, double duration)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            return 0;
        }

        var hasDuration = double.IsFinite(duration) && duration > 0;
        var quantized = Math.Floor(seconds / BucketSeconds) * BucketSeconds;
        if (hasDuration)
        {
            var max = Math.Max(0, duration - 0.01);
            if (quantized > max)
            {
                quantized = Math.Max(0, Math.Floor(max / BucketSeconds) * BucketSeconds);
            }

            return Math.Clamp(quantized, 0, max);
        }

        return Math.Max(0, quantized);
    }

    /// <summary>Tile count and centered sample times for a strip of the given width.</summary>
    public static IReadOnlyList<StoryboardTile> Compute(double durationSeconds, double barWidth)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
        {
            return Array.Empty<StoryboardTile>();
        }

        var width = double.IsFinite(barWidth) && barWidth > 0 ? barWidth : 0;
        var count = Math.Clamp((int)Math.Floor(width / 96.0), 6, 16);
        var tiles = new List<StoryboardTile>(count);
        for (var i = 0; i < count; i++)
        {
            var time = (i + 0.5) * durationSeconds / count;
            tiles.Add(new StoryboardTile(i, time));
        }

        return tiles;
    }
}

/// <summary>
/// Extracts frames with ffmpeg into memory for the seek-bar hover preview and the storyboard strip.
/// Frames stay in an in-memory LRU cache (no disk cache); extraction runs at most two ffmpeg
/// processes at a time and repeats share one task.
/// </summary>
public sealed class FramePreviewService : IDisposable
{
    private const int CacheCapacity = 160;
    private const int MaxWidth = 1920;

    private sealed class CacheNode
    {
        public CacheNode(string key, BitmapSource frame)
        {
            Key = key;
            Frame = frame;
        }

        public string Key { get; }
        public BitmapSource Frame { get; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheNode>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheNode> _lru = new();
    private readonly Dictionary<string, Task<BitmapSource?>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(2, 2);
    private CancellationTokenSource _mediaCts = new();

    private bool _disposed;
    private long _generation;
    private string? _signature;
    private string? _mediaKey;
    private string? _inputPath;
    private PlaybackHeaders _headers = PlaybackHeaders.Empty;
    private bool _isRemote;
    private double _duration;
    private bool _available;

    public FramePreviewService()
    {
        _mediaCts = new CancellationTokenSource();
    }

    public string? FfmpegPath { get; set; }

    public bool CanExtract => !string.IsNullOrWhiteSpace(FfmpegPath) && File.Exists(FfmpegPath);

    /// <summary>Sets the current media. A different media clears the cache and cancels running extractions.</summary>
    public void SetMedia(string? mediaKey, string? inputPath, PlaybackHeaders headers, bool isRemote, double durationSeconds, bool available)
    {
        var cleanHeaders = (headers ?? PlaybackHeaders.Empty).Sanitized();
        var duration = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0;
        var isAvailable = available && !string.IsNullOrWhiteSpace(mediaKey) && !string.IsNullOrWhiteSpace(inputPath);
        var signature = string.Join(
            "\n",
            mediaKey ?? "",
            inputPath ?? "",
            isRemote ? "1" : "0",
            isAvailable ? "1" : "0",
            duration.ToString("0.####", CultureInfo.InvariantCulture),
            cleanHeaders.Referer ?? "",
            cleanHeaders.UserAgent ?? "");

        lock (_gate)
        {
            if (_disposed || string.Equals(signature, _signature, StringComparison.Ordinal))
            {
                return;
            }

            _signature = signature;
            _mediaKey = mediaKey;
            _inputPath = inputPath;
            _headers = cleanHeaders;
            _isRemote = isRemote;
            _duration = duration;
            _available = isAvailable;
            ResetLocked();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _signature = null;
            _mediaKey = null;
            _inputPath = null;
            _headers = PlaybackHeaders.Empty;
            _isRemote = false;
            _duration = 0;
            _available = false;
            ResetLocked();
        }
    }

    /// <summary>Frame for the hover preview, quantized to 0.5 s buckets.</summary>
    public Task<BitmapSource?> GetFrameAsync(double seconds, int width, CancellationToken cancellationToken)
    {
        double duration;
        lock (_gate)
        {
            duration = _duration;
        }

        var time = StoryboardPlan.QuantizeTime(seconds, duration);
        return RequestAsync(time, width, cancellationToken);
    }

    /// <summary>Frame at an exact time, for storyboard tiles.</summary>
    public Task<BitmapSource?> GetFrameExactAsync(double seconds, int width, CancellationToken cancellationToken)
    {
        double duration;
        lock (_gate)
        {
            duration = _duration;
        }

        var time = double.IsFinite(seconds) ? Math.Max(0, seconds) : 0;
        if (duration > 0)
        {
            time = Math.Min(time, Math.Max(0, duration - 0.01));
        }

        time = Math.Round(time, 3, MidpointRounding.AwayFromZero);
        return RequestAsync(time, width, cancellationToken);
    }

    private async Task<BitmapSource?> RequestAsync(double time, int width, CancellationToken cancellationToken)
    {
        width = Math.Clamp(width, 16, MaxWidth);
        Task<BitmapSource?> task;
        lock (_gate)
        {
            if (_disposed || !_available || string.IsNullOrWhiteSpace(_inputPath) || string.IsNullOrWhiteSpace(_mediaKey))
            {
                return null;
            }

            var ffmpeg = FfmpegPath;
            if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
            {
                return null;
            }

            var key = string.Create(CultureInfo.InvariantCulture, $"{_generation}|{_mediaKey}|{time:0.000}|{width}");
            if (_cache.TryGetValue(key, out var existingNode))
            {
                _lru.Remove(existingNode);
                _lru.AddFirst(existingNode);
                return existingNode.Value.Frame;
            }

            if (_inflight.TryGetValue(key, out var running))
            {
                task = running;
            }
            else
            {
                var input = _inputPath!;
                var headers = _headers;
                var remote = _isRemote;
                var generation = _generation;
                task = ExtractSharedAsync(ffmpeg, input, headers, remote, time, width, key, generation);
                _inflight[key] = task;
            }
        }

        try
        {
            var result = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<BitmapSource?> ExtractSharedAsync(
        string ffmpeg,
        string input,
        PlaybackHeaders headers,
        bool remote,
        double time,
        int width,
        string key,
        long generation)
    {
        var acquired = false;
        try
        {
            CancellationToken token;
            lock (_gate)
            {
                token = _mediaCts.Token;
            }

            await _slots.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var frame = await ExtractAsync(ffmpeg, input, headers, remote, time, width, token).ConfigureAwait(false);
            if (frame is not null)
            {
                lock (_gate)
                {
                    _inflight.Remove(key);
                    if (!_disposed && generation == _generation)
                    {
                        AddCacheLocked(key, frame);
                    }
                }
            }

            return frame;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                _slots.Release();
            }

            lock (_gate)
            {
                _inflight.Remove(key);
            }
        }
    }

    private static async Task<BitmapSource?> ExtractAsync(
        string ffmpeg,
        string input,
        PlaybackHeaders headers,
        bool remote,
        double time,
        int width,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-ss");
        startInfo.ArgumentList.Add(time.ToString("0.###", CultureInfo.InvariantCulture));
        if (remote)
        {
            var clean = headers.Sanitized();
            if (!string.IsNullOrEmpty(clean.UserAgent))
            {
                startInfo.ArgumentList.Add("-user_agent");
                startInfo.ArgumentList.Add(clean.UserAgent);
            }

            if (!string.IsNullOrEmpty(clean.Referer))
            {
                startInfo.ArgumentList.Add("-referer");
                startInfo.ArgumentList.Add(clean.Referer);
            }
        }

        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(input);
        startInfo.ArgumentList.Add("-frames:v");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add("scale=" + width.ToString(CultureInfo.InvariantCulture) + ":-2");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("image2pipe");
        startInfo.ArgumentList.Add("-vcodec");
        startInfo.ArgumentList.Add("png");
        startInfo.ArgumentList.Add("pipe:1");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }

        JobObjectManager.Shared.Register(process);

        try
        {
            using var registration = token.Register(() => TryKill(process));
            using var buffer = new MemoryStream();
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(buffer, 81920, token);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await stdoutTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }

            try
            {
                await process.WaitForExitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                TryWaitQuietly(process);
                return null;
            }

            try
            {
                await stderrTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }

            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || buffer.Length == 0)
            {
                return null;
            }

            var bytes = buffer.ToArray();
            return DecodePng(bytes);
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
                TryWaitQuietly(process);
            }
        }
    }

    private void ResetLocked()
    {
        _generation++;
        _cache.Clear();
        _lru.Clear();
        _inflight.Clear();
        try
        {
            _mediaCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _mediaCts = new CancellationTokenSource();
    }

    private void AddCacheLocked(string key, BitmapSource frame)
    {
        if (_cache.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            _cache.Remove(key);
        }

        var node = new LinkedListNode<CacheNode>(new CacheNode(key, frame));
        _lru.AddFirst(node);
        _cache[key] = node;
        while (_cache.Count > CacheCapacity && _lru.Last is { } last)
        {
            _lru.RemoveLast();
            _cache.Remove(last.Value.Key);
        }
    }

    private static BitmapSource? DecodePng(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.None;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException or OverflowException)
        {
            return null;
        }
    }

    private static void TryKill(Process process)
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

    private static void TryWaitQuietly(Process process)
    {
        try
        {
            process.WaitForExit(1500);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation++;
            _cache.Clear();
            _lru.Clear();
            _inflight.Clear();
            try
            {
                _mediaCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
}
