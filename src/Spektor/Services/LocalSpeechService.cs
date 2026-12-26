using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Spektor.Models;

namespace Spektor.Services;

public sealed class SpeechCaptionException : Exception
{
    public SpeechCaptionException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public sealed record SpeechCue(string SrtPath, bool FirstCue, double Start, double End, string Text);

/// <summary>
/// Last-resort captions from local speech-to-text. Starts whisper-server.exe on 127.0.0.1 with a
/// free port, captures the default playback device through WASAPI loopback, posts each silent-gated
/// 16 kHz mono WAV chunk (6 seconds at first, then 4-24 seconds to match the measured inference
/// time) to /inference as multipart form data (file, response_format=json, temperature=0.0,
/// language), and grows an SRT file that mpv shows as an external subtitle track. Audio stays on
/// this PC.
/// </summary>
public sealed class LocalSpeechService : IAsyncDisposable
{
    private const int InitialChunkSeconds = 6;
    private const int MinChunkSeconds = 4;
    private const int MaxChunkSeconds = 24;
    private const int SampleRate = WasapiLoopbackCapture.OutputSampleRate;
    private static readonly TimeSpan ServerReadyTimeout = TimeSpan.FromSeconds(45);
    private static readonly Regex BlankMarkerPattern = new(@"\[[^\]]*\]|\([^)]*\)|[♪♫\s\p{P}\p{S}]", RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly HttpClient _http;
    private readonly StringBuilder _serverLog = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _startDone;
    private bool _starting;
    private Task? _pumpTask;
    private Channel<AudioChunk>? _chunks;
    private WasapiLoopbackCapture? _capture;
    private Process? _server;
    private string? _srtPath;
    private int _cueIndex;
    private double _lastCueEnd;
    private bool _subtitleAdded;
    private bool _running;

    public LocalSpeechService()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
    }

    /// <summary>Raised on a background thread when a new caption cue has been written to the SRT file.</summary>
    public event Action<SpeechCue>? CueAdded;

    /// <summary>Raised on a background thread when captions stop because of a runtime error.</summary>
    public event Action<string>? CaptioningFailed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    public string? SrtPath
    {
        get
        {
            lock (_gate)
            {
                return _srtPath;
            }
        }
    }

    /// <summary>
    /// Starts whisper-server.exe, waits for it to answer and begins capturing the default audio
    /// output device. Throws <see cref="SpeechCaptionException"/> with a readable message when the
    /// engine, model, or audio device is not available.
    /// </summary>
    public async Task StartAsync(AppSettings settings, Func<double> positionProvider, CancellationToken cancellationToken)
    {
        var serverPath = SpeechSetup.ResolveServerPath(settings);
        var modelPath = SpeechSetup.ResolveModelPath(settings);
        if (!File.Exists(serverPath))
        {
            throw new SpeechCaptionException(
                $"whisper-server.exe was not found at {serverPath}. Put whisper-server.exe (with its DLL files) in the bin folder next to Spektor.exe, or choose it in Settings.");
        }

        if (!File.Exists(modelPath))
        {
            throw new SpeechCaptionException(
                $"The Whisper model {SpeechSetup.ModelFileName} was not found at {modelPath}. Download it in Settings under Speech captions.");
        }

        var language = string.IsNullOrWhiteSpace(settings.SpeechLanguage) ? "en" : settings.SpeechLanguage.Trim();

        CancellationTokenSource cts;
        TaskCompletionSource<bool> startDone;
        lock (_gate)
        {
            if (_running || _starting)
            {
                return;
            }

            // Linked to the caller's token so a Stop, new load or exit during whisper-server
            // startup cancels the startup and its cleanup instead of leaking the process.
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _cts = cts;
            _startDone = startDone;
            _starting = true;
        }

        var token = cts.Token;
        var process = new Process();
        WasapiLoopbackCapture? capture = null;
        Channel<AudioChunk>? chunks = null;
        Task? pump = null;
        string? srtPath = null;

        try
        {
            var port = FindFreeLoopbackPort();
            StartServer(process, serverPath, modelPath, port, token);
            var baseUrl = $"http://127.0.0.1:{port}";
            await WaitForServerAsync(process, baseUrl, token).ConfigureAwait(false);

            srtPath = Path.Combine(
                Path.GetTempPath(),
                "Spektor",
                $"speech-{Environment.ProcessId}-{Guid.NewGuid():N}.srt");
            Directory.CreateDirectory(Path.GetDirectoryName(srtPath)!);

            chunks = Channel.CreateBounded<AudioChunk>(new BoundedChannelOptions(6)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });

            capture = new WasapiLoopbackCapture(InitialChunkSeconds);
            capture.ChunkReady += samples =>
            {
                if (IsSilentChunk(samples))
                {
                    // Sending silence wastes a full inference pass and whisper tends to invent
                    // phrases such as "Thank you." on it, so silent chunks are skipped.
                    return;
                }

                var end = Math.Max(0, SafePosition(positionProvider));
                var start = Math.Max(0, end - (double)samples.Length / SampleRate);
                if (end - start < 0.15)
                {
                    start = Math.Max(0, end - InitialChunkSeconds);
                }

                chunks.Writer.TryWrite(new AudioChunk(samples, start, end));
            };
            capture.Failed += ex =>
            {
                CaptioningFailed?.Invoke(FriendlyCaptureError(ex));
            };

            await capture.StartAsync().WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);

            var inferenceUrl = baseUrl + "/inference";
            var activeCapture = capture;
            pump = Task.Run(
                () => TranscribeLoopAsync(chunks.Reader, inferenceUrl, language, srtPath, activeCapture.SetChunkSeconds, positionProvider, CaptureToken(cts)),
                CancellationToken.None);

            lock (_gate)
            {
                _server = process;
                _capture = capture;
                _chunks = chunks;
                _srtPath = srtPath;
                _cueIndex = 0;
                _lastCueEnd = 0;
                _subtitleAdded = false;
                _running = true;
                _starting = false;
                _pumpTask = pump;
            }

            startDone.TrySetResult(true);
        }
        catch (Exception ex) when (ex is not SpeechCaptionException and not OperationCanceledException)
        {
            await CleanupFailedStartAsync(process, capture, chunks, pump, srtPath, cts).ConfigureAwait(false);
            FinishFailedStart(startDone);
            if (ex is TimeoutException)
            {
                throw new SpeechCaptionException("Windows loopback audio capture did not start in time. Check the playback device and try again.", ex);
            }

            if (ex is System.Runtime.InteropServices.COMException or NotSupportedException)
            {
                throw new SpeechCaptionException(FriendlyCaptureError(ex), ex);
            }

            throw new SpeechCaptionException("Local speech captions could not start: " + ex.Message, ex);
        }
        catch
        {
            await CleanupFailedStartAsync(process, capture, chunks, pump, srtPath, cts).ConfigureAwait(false);
            FinishFailedStart(startDone);
            throw;
        }
    }

    private void FinishFailedStart(TaskCompletionSource<bool> startDone)
    {
        lock (_gate)
        {
            _cts = null;
            _startDone = null;
            _starting = false;
            _running = false;
            _pumpTask = null;
            _server = null;
            _capture = null;
            _chunks = null;
            _srtPath = null;
        }

        startDone.TrySetResult(false);
    }

    /// <summary>Stops capture, ends whisper-server.exe and deletes the generated SRT file.</summary>
    public async Task StopAsync()
    {
        Task? startTask = null;
        CancellationTokenSource? startingCts = null;
        lock (_gate)
        {
            if (_starting)
            {
                startTask = _startDone?.Task;
                startingCts = _cts;
            }
        }

        if (startingCts is not null)
        {
            try
            {
                startingCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (startTask is not null)
        {
            // Wait for StartAsync to kill whisper-server.exe and release the capture it
            // created before StopAsync takes its snapshot.
            try
            {
                await Task.WhenAny(startTask, Task.Delay(8000)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        CancellationTokenSource? cts;
        Task? pump;
        Channel<AudioChunk>? chunks;
        WasapiLoopbackCapture? capture;
        Process? server;
        string? srtPath;

        lock (_gate)
        {
            _running = false;
            _starting = false;
            cts = _cts;
            pump = _pumpTask;
            chunks = _chunks;
            capture = _capture;
            server = _server;
            srtPath = _srtPath;
            _cts = null;
            _startDone = null;
            _pumpTask = null;
            _chunks = null;
            _capture = null;
            _server = null;
            _srtPath = null;
            _cueIndex = 0;
            _lastCueEnd = 0;
            _subtitleAdded = false;
        }

        if (cts is null && pump is null && chunks is null && capture is null && server is null && srtPath is null)
        {
            return;
        }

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

        capture?.Dispose();
        chunks?.Writer.TryComplete();

        if (pump is not null)
        {
            try
            {
                await Task.WhenAny(pump, Task.Delay(2500)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
        }

        KillServer(server);
        cts?.Dispose();

        TryDeleteFile(srtPath);
        TryDeleteDirectoryIfEmpty(Path.GetDirectoryName(srtPath ?? ""));
        lock (_serverLog)
        {
            _serverLog.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _http.Dispose();
    }

    private static bool IsSilentChunk(float[] samples)
    {
        if (samples.Length == 0)
        {
            return true;
        }

        double sum = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            sum += samples[i] * samples[i];
        }

        return Math.Sqrt(sum / samples.Length) < 0.0015;
    }

    private static double SafePosition(Func<double> positionProvider)
    {
        try
        {
            var value = positionProvider();
            return double.IsFinite(value) ? value : 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return 0;
        }
    }

    private static CancellationToken CaptureToken(CancellationTokenSource cts)
    {
        try
        {
            return cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return CancellationToken.None;
        }
    }

    private static int FindFreeLoopbackPort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private void StartServer(Process process, string serverPath, string modelPath, int port, CancellationToken token)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = serverPath,
            WorkingDirectory = Path.GetDirectoryName(serverPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-m");
        startInfo.ArgumentList.Add(modelPath);
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(Math.Clamp(Environment.ProcessorCount, 4, 16).ToString(CultureInfo.InvariantCulture));

        process.StartInfo = startInfo;
        process.EnableRaisingEvents = true;
        process.OutputDataReceived += (_, e) => AppendServerLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendServerLog(e.Data);

        try
        {
            if (!process.Start())
            {
                throw new SpeechCaptionException("whisper-server.exe could not start. Check its path and permissions in Settings.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new SpeechCaptionException("whisper-server.exe could not start. Check its path and DLL files in Settings.", ex);
        }

        JobObjectManager.Shared.Register(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        token.ThrowIfCancellationRequested();
    }

    private void AppendServerLog(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        lock (_serverLog)
        {
            _serverLog.AppendLine(line.Trim());
            if (_serverLog.Length > 8000)
            {
                _serverLog.Remove(0, _serverLog.Length - 6000);
            }
        }
    }

    private string ServerLogTail()
    {
        lock (_serverLog)
        {
            var lines = _serverLog.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.StartsWith("load_backend:", StringComparison.OrdinalIgnoreCase))
                .TakeLast(3);
            return string.Join(" ", lines);
        }
    }

    private async Task WaitForServerAsync(Process process, string baseUrl, CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < ServerReadyTimeout)
        {
            token.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                var tail = ServerLogTail();
                throw new SpeechCaptionException(
                    "whisper-server.exe stopped before it was ready. Check that the model file is complete and that whisper-server.exe has its DLL files next to it." +
                    (tail.Length > 0 ? " (" + Shorten(tail, 180) + ")" : ""));
            }

            using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                probeCts.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    using var response = await _http.GetAsync(baseUrl + "/", HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
                    return;
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // Probe timed out; try again until the main deadline.
                }
            }

            await Task.Delay(250, token).ConfigureAwait(false);
        }

        var logTail = ServerLogTail();
        throw new SpeechCaptionException(
            "whisper-server.exe did not start in time while loading the model." +
            (logTail.Length > 0 ? " (" + Shorten(logTail, 180) + ")" : ""));
    }

    private async Task TranscribeLoopAsync(
        ChannelReader<AudioChunk> reader,
        string inferenceUrl,
        string language,
        string srtPath,
        Action<int> adaptChunkSeconds,
        Func<double> livePosition,
        CancellationToken token)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (chunk.End - chunk.Start < 0.15)
                {
                    continue;
                }

                string text;
                var inferenceWatch = Stopwatch.StartNew();
                try
                {
                    text = await TranscribeChunkAsync(chunk.Samples, inferenceUrl, language, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
                {
                    if (!token.IsCancellationRequested)
                    {
                        CaptioningFailed?.Invoke("Local captions stopped: " + Shorten(ex.Message, 150));
                    }

                    break;
                }

                // On a CPU without a fast backend one request can take longer than a short chunk.
                // Grow the next chunks to about the measured inference time so captions cover
                // the whole audio instead of falling behind and dropping pieces.
                inferenceWatch.Stop();
                var suggestedChunk = (int)Math.Ceiling(inferenceWatch.Elapsed.TotalSeconds) + 1;
                adaptChunkSeconds(Math.Clamp(suggestedChunk, MinChunkSeconds, MaxChunkSeconds));

                if (text.Length == 0)
                {
                    continue;
                }

                // Captions are written for the moment they become ready, not for the audio time they
                // describe: a result always arrives after its audio was heard, and mpv never shows a
                // cue whose time range is already in the past. Each cue stays on screen for about the
                // length of the audio it covers (3-30 seconds).
                var now = Math.Max(0, SafePosition(livePosition));
                var duration = Math.Clamp(chunk.End - chunk.Start, 3.0, 30.0);
                var cueStart = Math.Max(Math.Max(0, now - 0.2), _lastCueEnd);
                var cueEnd = cueStart + duration;
                _lastCueEnd = cueEnd;

                var cueIndex = ++_cueIndex;
                var block = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{cueIndex}\r\n{FormatSrtTime(cueStart)} --> {FormatSrtTime(cueEnd)}\r\n{text}\r\n\r\n");
                await File.AppendAllTextAsync(srtPath, block, new UTF8Encoding(false), token).ConfigureAwait(false);

                var first = !_subtitleAdded;
                _subtitleAdded = true;
                CueAdded?.Invoke(new SpeechCue(srtPath, first, cueStart, cueEnd, text));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException ex)
        {
            if (!token.IsCancellationRequested)
            {
                CaptioningFailed?.Invoke("Local captions could not be written to the temp folder: " + Shorten(ex.Message, 130));
            }
        }
    }

    private async Task<string> TranscribeChunkAsync(float[] samples, string inferenceUrl, string language, CancellationToken token)
    {
        using var form = new MultipartFormDataContent();
        var wav = BuildWav(samples);
        var fileContent = new ByteArrayContent(wav);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent("json"), "response_format");
        form.Add(new StringContent("0.0", Encoding.UTF8, "text/plain"), "temperature");
        form.Add(new StringContent(language), "language");

        using var response = await _http.PostAsync(inferenceUrl, form, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"whisper-server answered HTTP {(int)response.StatusCode}.");
        }

        string? rawText = null;
        using (var document = JsonDocument.Parse(body))
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                rawText = Json.String(root, "text");
            }
            else if (root.ValueKind == JsonValueKind.String)
            {
                rawText = root.GetString();
            }
        }

        var cleaned = Regex.Replace((rawText ?? "").Replace("-->", "->"), @"\s+", " ").Trim();
        if (cleaned.Length == 0)
        {
            return "";
        }

        // Skip non-speech markers such as [BLANK_AUDIO], (music) or lone note symbols.
        if (BlankMarkerPattern.Replace(cleaned, "").Length == 0)
        {
            return "";
        }

        return cleaned.Length > 400 ? cleaned[..400] : cleaned;
    }

    private async Task CleanupFailedStartAsync(
        Process process,
        WasapiLoopbackCapture? capture,
        Channel<AudioChunk>? chunks,
        Task? pump,
        string? srtPath,
        CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        capture?.Dispose();
        chunks?.Writer.TryComplete();
        KillServer(process);

        if (pump is not null)
        {
            try
            {
                await Task.WhenAny(pump, Task.Delay(1000)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
        }

        cts.Dispose();
        TryDeleteFile(srtPath);
        lock (_serverLog)
        {
            _serverLog.Clear();
        }
    }

    private static void KillServer(Process? process)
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

            process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
        finally
        {
            try
            {
                process.Dispose();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static string FriendlyCaptureError(Exception ex)
    {
        if (ex is System.Runtime.InteropServices.COMException com && com.ErrorCode == unchecked((int)0x80070490))
        {
            return "No playback device is available for loopback audio capture. Connect a speaker or headphone output and try again.";
        }

        if (ex is NotSupportedException)
        {
            return "The playback device uses an audio format that loopback capture does not support. " + ex.Message;
        }

        return "Windows loopback audio capture could not start. Check that a playback device is active and try again. " + ex.Message;
    }

    private static byte[] BuildWav(float[] samples)
    {
        var dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        WriteAscii(wav, 0, "RIFF");
        WriteInt32(wav, 4, 36 + dataBytes);
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        WriteInt32(wav, 16, 16);
        WriteInt16(wav, 20, 1); // PCM
        WriteInt16(wav, 22, 1); // mono
        WriteInt32(wav, 24, SampleRate);
        WriteInt32(wav, 28, SampleRate * 2);
        WriteInt16(wav, 32, 2); // block align
        WriteInt16(wav, 34, 16); // bits per sample
        WriteAscii(wav, 36, "data");
        WriteInt32(wav, 40, dataBytes);

        for (var i = 0; i < samples.Length; i++)
        {
            var sample = Math.Clamp((int)Math.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            wav[44 + i * 2] = (byte)(sample & 0xFF);
            wav[44 + i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        return wav;
    }

    private static void WriteAscii(byte[] buffer, int offset, string text)
    {
        Encoding.ASCII.GetBytes(text, 0, text.Length, buffer, offset);
    }

    private static void WriteInt16(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    private static string FormatSrtTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00},{span.Milliseconds:000}");
    }

    private static string Shorten(string text, int max)
    {
        var single = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return single.Length <= max ? single : single[..Math.Max(0, max - 1)].TrimEnd() + "…";
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "Spektor");
            if (string.Equals(path, directory, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private sealed record AudioChunk(float[] Samples, double Start, double End);
}
