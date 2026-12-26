using System.Runtime.InteropServices;
using System.Threading;

namespace Spektor.Services;

/// <summary>
/// Captures the audio that Windows renders to the default playback device with WASAPI loopback
/// (AUDCLNT_STREAMFLAGS_LOOPBACK). Audio is mixed to mono, resampled to 16 kHz and handed over in
/// fixed chunks for local speech-to-text. Samples are only kept in memory or in the temp folder
/// that whisper-server reads on this PC.
/// </summary>
public sealed class WasapiLoopbackCapture : IDisposable
{
    public const int OutputSampleRate = 16000;

    private int _chunkSamples;
    private readonly object _gate = new();
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public WasapiLoopbackCapture(int chunkSeconds = 6)
    {
        _chunkSamples = OutputSampleRate * Math.Clamp(chunkSeconds, 2, 30);
    }

    /// <summary>
    /// Sets the length of the next chunk. The chunk that is being collected keeps its current
    /// length, so callers can grow chunks after they measure how fast speech recognition runs.
    /// </summary>
    public void SetChunkSeconds(int seconds)
    {
        Volatile.Write(ref _chunkSamples, OutputSampleRate * Math.Clamp(seconds, 2, 30));
    }

    /// <summary>Raised on the capture thread with a complete chunk of 16 kHz mono samples.</summary>
    public event Action<float[]>? ChunkReady;

    /// <summary>Raised on the capture thread when an initialized capture stops because of an error.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Starts loopback capture. The returned task completes when the audio client is running.</summary>
    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(WasapiLoopbackCapture));
            }

            if (_thread is not null)
            {
                throw new InvalidOperationException("Audio capture is already running.");
            }

            _cts = new CancellationTokenSource();
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _thread = new Thread(() => CaptureThread(_cts.Token, ready))
            {
                IsBackground = true,
                Name = "Spektor WASAPI loopback"
            };
            _thread.Start();
            return ready.Task;
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_gate)
        {
            cts = _cts;
            thread = _thread;
            _cts = null;
            _thread = null;
        }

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

        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join(3000);
        }

        cts.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void CaptureThread(CancellationToken token, TaskCompletionSource<bool> ready)
    {
        var comInitialized = false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        var mixFormatPointer = IntPtr.Zero;
        var started = false;

        try
        {
            var initHr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
            comInitialized = initHr >= 0;

            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device));

            var clientIid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref clientIid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out audioClient));
            Marshal.ThrowExceptionForHR(audioClient.GetMixFormat(out mixFormatPointer));
            var format = ParseMixFormat(mixFormatPointer);

            var sessionGuid = Guid.Empty;
            const uint loopbackFlag = 0x00020000; // AUDCLNT_STREAMFLAGS_LOOPBACK
            var hr = audioClient.Initialize(0 /* shared */, loopbackFlag, 1_000_000, 0, mixFormatPointer, ref sessionGuid);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            var captureIid = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(audioClient.GetService(ref captureIid, out captureClient));
            Marshal.ThrowExceptionForHR(audioClient.Start());
            started = true;
            ready.TrySetResult(true);

            var output = new ChunkAssembler(() => Volatile.Read(ref _chunkSamples), ChunkReady);
            var resampler = new StreamingResampler(format.SampleRate, OutputSampleRate, output.Push);
            var mixBuffer = new float[4096];
            var byteBuffer = new byte[4096 * 4];

            while (!token.IsCancellationRequested)
            {
                var packetHr = captureClient.GetNextPacketSize(out var nextPacketFrames);
                if (packetHr < 0)
                {
                    Marshal.ThrowExceptionForHR(packetHr);
                }

                if (nextPacketFrames == 0)
                {
                    Thread.Sleep(8);
                    continue;
                }

                while (nextPacketFrames > 0 && !token.IsCancellationRequested)
                {
                    var bufferHr = captureClient.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                    if (bufferHr < 0)
                    {
                        Marshal.ThrowExceptionForHR(bufferHr);
                    }

                    try
                    {
                        if (frames > 0 && data != IntPtr.Zero)
                        {
                            // AUDCLNT_BUFFERFLAGS_SILENT means the packet is silence; data is undefined.
                            var silent = (flags & 0x2) != 0;
                            FeedFrames(data, (int)frames, format, silent, resampler, mixBuffer, byteBuffer);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(frames);
                    }

                    packetHr = captureClient.GetNextPacketSize(out nextPacketFrames);
                    if (packetHr < 0)
                    {
                        Marshal.ThrowExceptionForHR(packetHr);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!ready.TrySetException(ex) && !token.IsCancellationRequested)
            {
                Failed?.Invoke(ex);
            }
        }
        finally
        {
            if (audioClient is not null && started)
            {
                try
                {
                    audioClient.Stop();
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                }
            }

            if (mixFormatPointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(mixFormatPointer);
            }

            ReleaseCom(captureClient);
            ReleaseCom(audioClient);
            ReleaseCom(device);
            ReleaseCom(enumerator);

            if (comInitialized)
            {
                CoUninitialize();
            }
        }
    }

    private static void FeedFrames(
        IntPtr data,
        int frames,
        MixFormat format,
        bool silent,
        StreamingResampler resampler,
        float[] floatBuffer,
        byte[] byteBuffer)
    {
        var channels = format.Channels;
        var totalSamples = frames * channels;

        if (silent)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                resampler.Push(0f);
            }

            return;
        }

        switch (format.Kind)
        {
            case SampleKind.Float32:
            {
                if (floatBuffer.Length < totalSamples)
                {
                    floatBuffer = new float[totalSamples];
                }

                Marshal.Copy(data, floatBuffer, 0, totalSamples);
                for (var frame = 0; frame < frames; frame++)
                {
                    var sum = 0f;
                    var offset = frame * channels;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        sum += floatBuffer[offset + channel];
                    }

                    resampler.Push(sum / channels);
                }

                break;
            }

            case SampleKind.Pcm16:
            {
                var bytes = totalSamples * 2;
                if (byteBuffer.Length < bytes)
                {
                    byteBuffer = new byte[bytes];
                }

                Marshal.Copy(data, byteBuffer, 0, bytes);
                for (var frame = 0; frame < frames; frame++)
                {
                    var sum = 0f;
                    var offset = frame * channels * 2;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var index = offset + channel * 2;
                        var value = (short)(byteBuffer[index] | (byteBuffer[index + 1] << 8));
                        sum += value / 32768f;
                    }

                    resampler.Push(sum / channels);
                }

                break;
            }

            case SampleKind.Pcm24:
            {
                var bytes = totalSamples * 3;
                if (byteBuffer.Length < bytes)
                {
                    byteBuffer = new byte[bytes];
                }

                Marshal.Copy(data, byteBuffer, 0, bytes);
                for (var frame = 0; frame < frames; frame++)
                {
                    var sum = 0f;
                    var offset = frame * channels * 3;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var index = offset + channel * 3;
                        var value = byteBuffer[index] | (byteBuffer[index + 1] << 8) | ((sbyte)byteBuffer[index + 2] << 16);
                        sum += value / 8388608f;
                    }

                    resampler.Push(sum / channels);
                }

                break;
            }

            case SampleKind.Pcm32:
            {
                var bytes = totalSamples * 4;
                if (byteBuffer.Length < bytes)
                {
                    byteBuffer = new byte[bytes];
                }

                Marshal.Copy(data, byteBuffer, 0, bytes);
                for (var frame = 0; frame < frames; frame++)
                {
                    var sum = 0f;
                    var offset = frame * channels * 4;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var index = offset + channel * 4;
                        var value = byteBuffer[index] | (byteBuffer[index + 1] << 8) | (byteBuffer[index + 2] << 16) | (byteBuffer[index + 3] << 24);
                        sum += value / 2147483648f;
                    }

                    resampler.Push(sum / channels);
                }

                break;
            }
        }
    }

    private static MixFormat ParseMixFormat(IntPtr pointer)
    {
        var formatTag = (ushort)Marshal.ReadInt16(pointer, 0);
        var channels = (ushort)Marshal.ReadInt16(pointer, 2);
        var sampleRate = unchecked((int)(uint)Marshal.ReadInt32(pointer, 4));
        var bitsPerSample = (ushort)Marshal.ReadInt16(pointer, 14);

        if (channels == 0 || sampleRate < 8000 || sampleRate > 384000)
        {
            throw new NotSupportedException("The playback device reported an unusual audio format.");
        }

        var effectiveTag = formatTag;
        if (formatTag == 0xFFFE)
        {
            // WAVEFORMATEXTENSIBLE: SubFormat GUID starts at byte 24.
            effectiveTag = (ushort)Marshal.ReadInt32(pointer, 24);
        }

        SampleKind kind;
        if (effectiveTag == 3 && bitsPerSample == 32)
        {
            kind = SampleKind.Float32;
        }
        else if (effectiveTag == 1)
        {
            kind = bitsPerSample switch
            {
                16 => SampleKind.Pcm16,
                24 => SampleKind.Pcm24,
                32 => SampleKind.Pcm32,
                _ => throw new NotSupportedException($"Unsupported playback format ({bitsPerSample}-bit PCM).")
            };
        }
        else
        {
            throw new NotSupportedException($"Unsupported playback format (tag {effectiveTag}, {bitsPerSample}-bit).");
        }

        return new MixFormat(sampleRate, channels, kind);
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try
            {
                Marshal.ReleaseComObject(value);
            }
            catch (Exception ex) when (ex is InvalidCastException or COMException)
            {
            }
        }
    }

    private enum SampleKind
    {
        Float32,
        Pcm16,
        Pcm24,
        Pcm32
    }

    private sealed record MixFormat(int SampleRate, int Channels, SampleKind Kind);

    /// <summary>Collects resampled mono samples into fixed-size chunks.</summary>
    private sealed class ChunkAssembler
    {
        private readonly Func<int> _nextChunkLength;
        private readonly Action<float[]>? _chunkReady;
        private float[] _chunk;
        private int _position;

        public ChunkAssembler(Func<int> nextChunkLength, Action<float[]>? chunkReady)
        {
            _nextChunkLength = nextChunkLength;
            _chunkReady = chunkReady;
            _chunk = new float[Math.Max(1, nextChunkLength())];
        }

        public void Push(float sample)
        {
            _chunk[_position++] = sample;
            if (_position < _chunk.Length)
            {
                return;
            }

            var finished = _chunk;
            _chunk = new float[Math.Max(1, _nextChunkLength())];
            _position = 0;
            _chunkReady?.Invoke(finished);
        }
    }

    /// <summary>Streaming linear resampler from the device mix rate to 16 kHz.</summary>
    private sealed class StreamingResampler
    {
        private readonly double _step;
        private readonly Action<float> _emit;
        private long _inputIndex = -1;
        private double _nextOutput;
        private float _previous;
        private float _current;

        public StreamingResampler(int sourceRate, int targetRate, Action<float> emit)
        {
            _step = (double)sourceRate / targetRate;
            _emit = emit;
        }

        public void Push(float sample)
        {
            _inputIndex++;
            if (_inputIndex == 0)
            {
                _previous = sample;
                _current = sample;
                return;
            }

            _previous = _current;
            _current = sample;
            while (_nextOutput <= _inputIndex)
            {
                var fraction = _nextOutput - (_inputIndex - 1);
                if (fraction < 0)
                {
                    fraction = 0;
                }
                else if (fraction > 1)
                {
                    fraction = 1;
                }

                _emit((float)(_previous + (_current - _previous) * fraction));
                _nextOutput += _step;
            }
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.Interface)] out IAudioClient audioClient);

        [PreserveSig]
        int OpenPropertyStore(uint access, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr format, ref Guid audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint frames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint frames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr deviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAudioCaptureClient service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint numFramesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
