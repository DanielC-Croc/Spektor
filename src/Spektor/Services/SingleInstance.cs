using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spektor.Services;

/// <summary>Names and the tiny wire format shared by the primary window and secondary launches.</summary>
public static class SingleInstanceProtocol
{
    private static readonly string KeySuffix = BuildKeySuffix();

    public static string MutexName => @"Local\Spektor.SingleInstance." + KeySuffix;
    public static string PipeName => "Spektor.Activation." + KeySuffix;

    public static string Serialize(IEnumerable<string>? args) =>
        JsonSerializer.Serialize((args ?? Array.Empty<string>()).ToArray());

    public static string[] Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static string BuildKeySuffix()
    {
        var identity = Environment.UserName + "|" + Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return Convert.ToHexString(bytes, 0, 6);
    }
}

/// <summary>Holds the primary-instance mutex and accepts activation requests over a named pipe.</summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _pipeName;
    private Task? _listenTask;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
    }

    public static SingleInstanceGuard? TryAcquire()
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: true, SingleInstanceProtocol.MutexName, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return null;
            }

            return new SingleInstanceGuard(mutex, SingleInstanceProtocol.PipeName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return null;
        }
    }

    public void StartListening(Action<string[]> onArguments)
    {
        if (_listenTask is not null || _disposed)
        {
            return;
        }

        _listenTask = Task.Run(() => ListenAsync(onArguments));
    }

    private async Task ListenAsync(Action<string[]> onArguments)
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                string? line;
                try
                {
                    line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                {
                    continue;
                }

                var args = SingleInstanceProtocol.Deserialize(line);
                try
                {
                    onArguments(args);
                    await writer.WriteLineAsync("OK").ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await Task.Delay(120, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }

        _mutex.Dispose();
        _cts.Dispose();
    }
}

/// <summary>Hands the arguments of a secondary launch to the primary window and waits for its OK.</summary>
public static class SingleInstanceClient
{
    public static async Task<bool> TrySendAsync(string[] args, TimeSpan timeout)
    {
        var payload = SingleInstanceProtocol.Serialize(args);
        var deadline = Environment.TickCount64 + (long)Math.Max(500, timeout.TotalMilliseconds);
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", SingleInstanceProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(220).ConfigureAwait(false);
                using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, Encoding.UTF8, false, 1024, leaveOpen: true);
                await writer.WriteLineAsync(payload).ConfigureAwait(false);
                var ack = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
                return string.Equals(ack, "OK", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                try
                {
                    await Task.Delay(120).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        return false;
    }
}
