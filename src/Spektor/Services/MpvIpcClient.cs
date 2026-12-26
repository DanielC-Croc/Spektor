using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Spektor.Services;

public sealed record MpvResponse(bool Success, string Error, JsonElement? Data)
{
    public static MpvResponse Failed(string error) => new(false, error, null);
}

/// <summary>
/// JSON IPC client for mpv over a Windows named pipe.
/// Requests and replies are newline-delimited JSON objects, as mpv specifies.
/// </summary>
public sealed class MpvIpcClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly ConcurrentDictionary<long, TaskCompletionSource<MpvResponse>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private Task? _readTask;
    private long _nextRequestId;
    private int _disposed;
    private int _connected;

    public event Action<JsonElement>? EventReceived;
    public event Action<string>? Disconnected;
    public event Action<string>? ProtocolWarning;

    public bool IsConnected => Volatile.Read(ref _connected) == 1 && _pipe is { IsConnected: true };

    public async Task ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        Exception? lastError = null;

        while (stopwatch.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            try
            {
                var attemptMs = (int)Math.Clamp(remaining.TotalMilliseconds, 1, 400);
                await pipe.ConnectAsync(attemptMs, cancellationToken).ConfigureAwait(false);
                _pipe = pipe;
                _reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
                Volatile.Write(ref _connected, 1);
                _readTask = Task.Run(ReadLoopAsync, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                lastError = ex;
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var delay = TimeSpan.FromMilliseconds(60);
            if (delay > timeout - stopwatch.Elapsed)
            {
                delay = Timeout.InfiniteTimeSpan;
            }

            if (delay != Timeout.InfiniteTimeSpan)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException("The mpv control pipe did not open in time.", lastError);
    }

    public async Task<MpvResponse> CommandAsync(
        object?[] arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected || _pipe is null)
        {
            throw new IOException("mpv is not connected.");
        }

        var id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<MpvResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["command"] = arguments,
                ["request_id"] = id
            };
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            var line = new byte[jsonBytes.Length + 1];
            Buffer.BlockCopy(jsonBytes, 0, line, 0, jsonBytes.Length);
            line[^1] = (byte)'\n';

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!IsConnected || _pipe is null)
                {
                    throw new IOException("mpv is not connected.");
                }

                await _pipe.WriteAsync(line.AsMemory(0, line.Length), cancellationToken).ConfigureAwait(false);
                await _pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return MpvResponse.Failed("The player did not answer in time.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task<MpvResponse> SetPropertyAsync(string name, object? value, CancellationToken cancellationToken = default) =>
        CommandAsync(new object?[] { "set_property", name, value }, null, cancellationToken);

    public Task<MpvResponse> GetPropertyAsync(string name, CancellationToken cancellationToken = default) =>
        CommandAsync(new object?[] { "get_property", name }, null, cancellationToken);

    public Task<MpvResponse> ObservePropertyAsync(int observeId, string name, CancellationToken cancellationToken = default) =>
        CommandAsync(new object?[] { "observe_property", observeId, name }, null, cancellationToken);

    private async Task ReadLoopAsync()
    {
        var reason = "The mpv control pipe closed.";
        try
        {
            while (!_readCts.IsCancellationRequested && _reader is not null)
            {
                var line = await _reader.ReadLineAsync(_readCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(line);
                    HandleMessage(document.RootElement);
                }
                catch (JsonException ex)
                {
                    ProtocolWarning?.Invoke("mpv sent an unreadable IPC message: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "The mpv control pipe was closed by Spektor.";
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            reason = "The mpv control pipe closed: " + ex.Message;
        }
        finally
        {
            var wasConnected = Interlocked.Exchange(ref _connected, 0) == 1;
            foreach (var pair in _pending)
            {
                pair.Value.TrySetResult(MpvResponse.Failed("mpv disconnected."));
            }

            _pending.Clear();
            if (wasConnected && Volatile.Read(ref _disposed) == 0)
            {
                Disconnected?.Invoke(reason);
            }
        }
    }

    private void HandleMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        long requestId = 0;
        var hasRequestId = root.TryGetProperty("request_id", out var requestIdElement) &&
                           requestIdElement.ValueKind == JsonValueKind.Number &&
                           requestIdElement.TryGetInt64(out requestId);

        var isEvent = root.TryGetProperty("event", out _);
        if (!isEvent)
        {
            if (hasRequestId && _pending.TryRemove(requestId, out var tcs))
            {
                var error = Json.String(root, "error") ?? "unknown error";
                var success = error.Equals("success", StringComparison.OrdinalIgnoreCase);
                JsonElement? data = null;
                if (root.TryGetProperty("data", out var dataElement))
                {
                    data = dataElement.Clone();
                }

                tcs.TrySetResult(new MpvResponse(success, error, data));
            }

            return;
        }

        // Asynchronous commands can also send a final reply with a request_id.
        if (hasRequestId && _pending.TryRemove(requestId, out var asyncTcs))
        {
            var error = Json.String(root, "error") ?? "unknown error";
            asyncTcs.TrySetResult(new MpvResponse(error.Equals("success", StringComparison.OrdinalIgnoreCase), error, null));
        }

        EventReceived?.Invoke(root.Clone());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _readCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _pipe?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        if (_readTask is not null)
        {
            try
            {
                await _readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        foreach (var pair in _pending)
        {
            pair.Value.TrySetResult(MpvResponse.Failed("mpv IPC was disposed."));
        }

        _pending.Clear();
        _readCts.Dispose();
        _writeLock.Dispose();
    }
}
