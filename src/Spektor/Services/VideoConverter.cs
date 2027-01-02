using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Spektor.Models;

namespace Spektor.Services;

public sealed class ConversionException : Exception
{
    public ConversionException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public enum ConversionContainer
{
    Mp4,
    Mkv,
    WebM,
    Mov,
    Gif,
    AnimatedWebP
}

public enum VideoCodecChoice
{
    Auto,
    Copy,
    H264,
    H265,
    Vp9,
    Av1
}

public enum AudioCodecChoice
{
    Auto,
    Copy,
    Aac,
    Opus,
    Mp3,
    Flac
}

public sealed record ConversionContainerOption(ConversionContainer Container, string Label, string Extension, string Muxer)
{
    public static IReadOnlyList<ConversionContainerOption> All { get; } = new[]
    {
        new ConversionContainerOption(ConversionContainer.Mp4, "MP4", ".mp4", "mp4"),
        new ConversionContainerOption(ConversionContainer.Mkv, "MKV", ".mkv", "matroska"),
        new ConversionContainerOption(ConversionContainer.WebM, "WebM", ".webm", "webm"),
        new ConversionContainerOption(ConversionContainer.Mov, "MOV", ".mov", "mov"),
        new ConversionContainerOption(ConversionContainer.Gif, "GIF (animated)", ".gif", "gif"),
        new ConversionContainerOption(ConversionContainer.AnimatedWebP, "Animated WebP", ".webp", "webp")
    };

    public static ConversionContainerOption For(ConversionContainer container) =>
        All.FirstOrDefault(o => o.Container == container) ?? All[0];

    public override string ToString() => Label;
}

public sealed record VideoCodecOption(VideoCodecChoice Value, string Label)
{
    public static IReadOnlyList<VideoCodecOption> All { get; } = new[]
    {
        new VideoCodecOption(VideoCodecChoice.Auto, "Auto (best for format)"),
        new VideoCodecOption(VideoCodecChoice.Copy, "Copy (no re-encode)"),
        new VideoCodecOption(VideoCodecChoice.H264, "H.264"),
        new VideoCodecOption(VideoCodecChoice.H265, "H.265 / HEVC"),
        new VideoCodecOption(VideoCodecChoice.Vp9, "VP9"),
        new VideoCodecOption(VideoCodecChoice.Av1, "AV1")
    };

    public override string ToString() => Label;
}

public sealed record AudioCodecOption(AudioCodecChoice Value, string Label)
{
    public static IReadOnlyList<AudioCodecOption> All { get; } = new[]
    {
        new AudioCodecOption(AudioCodecChoice.Auto, "Auto (best for format)"),
        new AudioCodecOption(AudioCodecChoice.Copy, "Copy (no re-encode)"),
        new AudioCodecOption(AudioCodecChoice.Aac, "AAC"),
        new AudioCodecOption(AudioCodecChoice.Opus, "Opus"),
        new AudioCodecOption(AudioCodecChoice.Mp3, "MP3"),
        new AudioCodecOption(AudioCodecChoice.Flac, "FLAC (lossless)")
    };

    public override string ToString() => Label;
}

public sealed record ResolutionOption(int? MaxHeight, string Label)
{
    public static IReadOnlyList<ResolutionOption> All { get; } = new[]
    {
        new ResolutionOption(null, "Keep source resolution"),
        new ResolutionOption(2160, "2160p (4K)"),
        new ResolutionOption(1080, "1080p"),
        new ResolutionOption(720, "720p"),
        new ResolutionOption(480, "480p"),
        new ResolutionOption(360, "360p")
    };

    public override string ToString() => Label;
}

/// <summary>Output frame rate choices for export. Null keeps the source frame rate.</summary>
public sealed record FrameRateOption(int? Value, string Label)
{
    public static IReadOnlyList<FrameRateOption> All { get; } = new[]
    {
        new FrameRateOption(null, "Keep source frame rate"),
        new FrameRateOption(24, "24 fps"),
        new FrameRateOption(25, "25 fps"),
        new FrameRateOption(30, "30 fps"),
        new FrameRateOption(50, "50 fps"),
        new FrameRateOption(60, "60 fps"),
        new FrameRateOption(120, "120 fps"),
        new FrameRateOption(240, "240 fps")
    };

    public override string ToString() => Label;
}

public sealed record ExportOptions(
    ConversionContainer Container,
    VideoCodecChoice VideoCodec,
    AudioCodecChoice AudioCodec,
    int? MaxHeight,
    int Compression,
    int? FrameRate = null)
{
    public static ExportOptions Default { get; } = new(ConversionContainer.Mp4, VideoCodecChoice.Auto, AudioCodecChoice.Auto, null, 50);

    /// <summary>Returns options with values that fit the container, the 0-100 compression range and the 1-240 frame rate range.</summary>
    public ExportOptions Normalize()
    {
        var video = AllowedVideoCodecs(Container).Contains(VideoCodec) ? VideoCodec : VideoCodecChoice.Auto;
        var audio = AllowedAudioCodecs(Container).Contains(AudioCodec) ? AudioCodec : AudioCodecChoice.Auto;
        var height = MaxHeight is > 0 ? MaxHeight : null;
        var frameRate = FrameRate is { } fps ? Math.Clamp(fps, 1, 240) : (int?)null;
        return this with { VideoCodec = video, AudioCodec = audio, MaxHeight = height, Compression = Math.Clamp(Compression, 0, 100), FrameRate = frameRate };
    }

    public static IReadOnlyList<VideoCodecChoice> AllowedVideoCodecs(ConversionContainer container) => container switch
    {
        ConversionContainer.Gif or ConversionContainer.AnimatedWebP => new[] { VideoCodecChoice.Auto },
        ConversionContainer.WebM => new[] { VideoCodecChoice.Auto, VideoCodecChoice.Copy, VideoCodecChoice.Vp9, VideoCodecChoice.Av1 },
        ConversionContainer.Mkv => new[] { VideoCodecChoice.Auto, VideoCodecChoice.Copy, VideoCodecChoice.H264, VideoCodecChoice.H265, VideoCodecChoice.Vp9, VideoCodecChoice.Av1 },
        ConversionContainer.Mov => new[] { VideoCodecChoice.Auto, VideoCodecChoice.Copy, VideoCodecChoice.H264, VideoCodecChoice.H265 },
        _ => new[] { VideoCodecChoice.Auto, VideoCodecChoice.Copy, VideoCodecChoice.H264, VideoCodecChoice.H265, VideoCodecChoice.Av1 }
    };

    public static IReadOnlyList<AudioCodecChoice> AllowedAudioCodecs(ConversionContainer container) => container switch
    {
        ConversionContainer.Gif or ConversionContainer.AnimatedWebP => new[] { AudioCodecChoice.Auto },
        ConversionContainer.WebM => new[] { AudioCodecChoice.Auto, AudioCodecChoice.Copy, AudioCodecChoice.Opus },
        ConversionContainer.Mkv => new[] { AudioCodecChoice.Auto, AudioCodecChoice.Copy, AudioCodecChoice.Aac, AudioCodecChoice.Opus, AudioCodecChoice.Mp3, AudioCodecChoice.Flac },
        _ => new[] { AudioCodecChoice.Auto, AudioCodecChoice.Copy, AudioCodecChoice.Aac, AudioCodecChoice.Mp3 }
    };

    public static VideoCodecChoice DefaultVideoEncoder(ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => VideoCodecChoice.Vp9,
        _ => VideoCodecChoice.H264
    };

    public static AudioCodecChoice DefaultAudioEncoder(ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => AudioCodecChoice.Opus,
        _ => AudioCodecChoice.Aac
    };

    public IReadOnlyList<VideoCodecChoice> AllowedVideoCodecs() => AllowedVideoCodecs(Container);
    public IReadOnlyList<AudioCodecChoice> AllowedAudioCodecs() => AllowedAudioCodecs(Container);
}

public sealed record MediaProbeInfo(
    bool HasVideo,
    string VideoCodec,
    int? VideoStreamIndex,
    int? VideoHeight,
    bool HasAudio,
    string AudioCodec,
    int? AudioStreamIndex,
    double? DurationSeconds,
    int? VideoWidth = null,
    double? Fps = null,
    double? VideoBitRate = null,
    double? AudioBitRate = null,
    long? FormatSizeBytes = null,
    double? FormatBitRate = null);

/// <summary>Rough export size for the chosen settings, like the estimate a transcoder shows.</summary>
public sealed record EstimatedExportSize(long TotalBytes, long VideoBytes, long AudioBytes, bool VideoCopied, bool AudioCopied, double DurationSeconds);

public sealed record ConversionProgress(double Fraction, TimeSpan? OutTime, double? Speed, bool Completed);

/// <summary>Inputs for one clip export: export options, the In/Out range, the crop and the source frame size. TimelineStartSeconds is the matching edited-timeline start for layers; null uses StartSeconds.</summary>
public sealed record ClipExportOptions(
    ExportOptions Base,
    double StartSeconds,
    double EndSeconds,
    CropSettings Crop,
    int SourceWidth,
    int SourceHeight,
    IReadOnlyList<EditorLayer>? Layers = null,
    double? TimelineStartSeconds = null);

public sealed class ConversionPlan
{
    public ConversionContainerOption Container { get; init; } = ConversionContainerOption.All[0];
    public ExportOptions Options { get; init; } = ExportOptions.Default;
    public string InputPath { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string TempOutputPath { get; init; } = "";
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public bool VideoCopied { get; init; }
    public bool AudioCopied { get; init; }
    public bool VideoScaled { get; init; }
    public double? DurationSeconds { get; init; }
    public bool IsClip { get; init; }
    public bool CopyFallback { get; init; }
    public bool FastCopyKeyframeRisk => IsClip && VideoCopied;
    public int ClipNumber { get; init; }
    public double TrimStartSeconds { get; init; }
    public double TrimDurationSeconds { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    public CropSettings? Crop { get; init; }
    public bool Cropped { get; init; }
    public bool HasVideo { get; init; } = true;
    public bool HasAudio { get; init; } = true;

    /// <summary>Number of timeline layers composited into this clip.</summary>
    public int ComposedLayerCount { get; init; }

    /// <summary>True when layer audio was mixed with the main audio.</summary>
    public bool AudioMixed { get; init; }

    /// <summary>Folder used as ffmpeg's working directory (for sidecar text files); null uses the ffmpeg folder.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>True when the export replaces the original source file instead of writing a new file.</summary>
    public bool ReplaceOutput { get; init; }

    /// <summary>The file that is replaced when ReplaceOutput is true (the original source path).</summary>
    public string? ReplaceTargetPath { get; init; }

    /// <summary>Sidecar files (text layer content) removed after the export finishes or is cancelled.</summary>
    public IReadOnlyList<string> CleanupPaths { get; init; } = Array.Empty<string>();
}

/// <summary>Reads ffmpeg -progress lines and turns them into conversion progress.</summary>
public sealed class ConversionProgressParser
{
    private readonly double _durationSeconds;
    private double _outSeconds;
    private double? _speed;

    public ConversionProgressParser(double? durationSeconds)
    {
        _durationSeconds = durationSeconds is > 0 && double.IsFinite(durationSeconds.Value) ? durationSeconds.Value : 0;
    }

    public double OutSeconds => _outSeconds;
    public double? Speed => _speed;

    public ConversionProgress? Feed(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var text = line.Trim();
        if (text.StartsWith("out_time_us=", StringComparison.Ordinal) || text.StartsWith("out_time_ms=", StringComparison.Ordinal))
        {
            var value = text[(text.IndexOf('=') + 1)..];
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
            {
                _outSeconds = Math.Max(0, micros / 1_000_000.0);
            }

            return null;
        }

        if (text.StartsWith("out_time=", StringComparison.Ordinal))
        {
            var value = text["out_time=".Length..].Trim();
            if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time))
            {
                _outSeconds = Math.Max(0, time.TotalSeconds);
            }

            return null;
        }

        if (text.StartsWith("speed=", StringComparison.Ordinal))
        {
            var value = text["speed=".Length..].Trim().TrimEnd('x');
            _speed = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) && double.IsFinite(speed) && speed > 0
                ? speed
                : null;
            return null;
        }

        if (text.Equals("progress=continue", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("progress=end", StringComparison.OrdinalIgnoreCase))
        {
            var completed = text.EndsWith("end", StringComparison.OrdinalIgnoreCase);
            var fraction = _durationSeconds > 0 ? Math.Clamp(_outSeconds / _durationSeconds, 0, 1) : 0;
            if (completed)
            {
                fraction = 1;
            }

            return new ConversionProgress(fraction, TimeSpan.FromSeconds(_outSeconds), _speed, completed);
        }

        return null;
    }
}

/// <summary>
/// Deep module behind the converter: probes a file with ffprobe, plans a preset transcode
/// (stream copy when the codecs already fit), runs ffmpeg with progress and cancellation, and
/// finalises output through a .part file. Existing files are never overwritten.
/// </summary>
public static partial class VideoConverter
{
    public static async Task<MediaProbeInfo> ProbeAsync(string ffprobePath, string inputPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
        {
            throw new ConversionException("ffprobe.exe was not found. Put ffprobe.exe in the bin folder next to Spektor.exe or set its path in Settings.");
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            throw new ConversionException("The source file was not found.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ffprobePath) ?? AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-print_format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("-show_format");
        startInfo.ArgumentList.Add("-show_streams");
        startInfo.ArgumentList.Add(inputPath);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new ConversionException("ffprobe.exe could not start. Check its path in Settings.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ConversionException("ffprobe.exe could not start. Check its path in Settings.", ex);
        }

        JobObjectManager.Shared.Register(process);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using (cancellationToken.Register(() => TryKill(process)))
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                TryWaitQuietly(process);
                throw;
            }
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new ConversionException("ffprobe could not read this file. " + ShortenError(stderr, 360));
        }

        try
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement;
            string videoCodec = "";
            int? videoIndex = null;
            int? videoHeight = null;
            int? videoWidth = null;
            double? videoFps = null;
            double? videoBitRate = null;
            string audioCodec = "";
            int? audioIndex = null;
            double? audioBitRate = null;
            long? formatSize = null;
            double? formatBitRate = null;

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                var fallbackIndex = 0;
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var index = stream.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out var parsedIndex)
                        ? parsedIndex
                        : fallbackIndex;
                    var type = stream.TryGetProperty("codec_type", out var typeElement) ? typeElement.GetString() ?? "" : "";
                    var codec = stream.TryGetProperty("codec_name", out var codecElement) ? codecElement.GetString() ?? "" : "";

                    if (type == "video" && videoIndex is null)
                    {
                        var attachedPic = false;
                        if (stream.TryGetProperty("disposition", out var disposition) &&
                            disposition.ValueKind == JsonValueKind.Object &&
                            disposition.TryGetProperty("attached_pic", out var attached) &&
                            attached.TryGetInt32(out var attachedValue))
                        {
                            attachedPic = attachedValue == 1;
                        }

                        if (!attachedPic)
                        {
                            videoCodec = codec;
                            videoIndex = index;
                            if (stream.TryGetProperty("width", out var widthElement) &&
                                widthElement.TryGetInt32(out var parsedWidth) &&
                                parsedWidth > 0)
                            {
                                videoWidth = parsedWidth;
                            }

                            if (stream.TryGetProperty("height", out var heightElement) &&
                                heightElement.TryGetInt32(out var parsedHeight) &&
                                parsedHeight > 0)
                            {
                                videoHeight = parsedHeight;
                            }

                            videoFps = ParseFrameRate(stream, "avg_frame_rate") ?? ParseFrameRate(stream, "r_frame_rate");
                            videoBitRate = ParseStreamBitRate(stream);
                        }
                    }
                    else if (type == "audio" && audioIndex is null)
                    {
                        audioCodec = codec;
                        audioIndex = index;
                        audioBitRate = ParseStreamBitRate(stream);
                    }

                    fallbackIndex++;
                }
            }

            double? duration = null;
            if (root.TryGetProperty("format", out var format) &&
                format.ValueKind == JsonValueKind.Object &&
                format.TryGetProperty("duration", out var durationElement) &&
                durationElement.ValueKind == JsonValueKind.String &&
                double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration) &&
                parsedDuration > 0 &&
                double.IsFinite(parsedDuration))
            {
                duration = parsedDuration;
            }

            if (format.ValueKind == JsonValueKind.Object)
            {
                if (format.TryGetProperty("size", out var sizeElement) &&
                    sizeElement.ValueKind == JsonValueKind.String &&
                    long.TryParse(sizeElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize) &&
                    parsedSize > 0)
                {
                    formatSize = parsedSize;
                }

                if (format.TryGetProperty("bit_rate", out var rateElement) &&
                    rateElement.ValueKind == JsonValueKind.String &&
                    double.TryParse(rateElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedRate) &&
                    parsedRate > 0 && double.IsFinite(parsedRate))
                {
                    formatBitRate = parsedRate;
                }
            }

            var hasVideo = videoIndex is not null;
            var hasAudio = audioIndex is not null;
            if (!hasVideo && !hasAudio)
            {
                throw new ConversionException("This file has no video or audio streams to convert.");
            }

            return new MediaProbeInfo(
                hasVideo,
                videoCodec,
                videoIndex,
                videoHeight,
                hasAudio,
                audioCodec,
                audioIndex,
                duration,
                videoWidth,
                videoFps,
                videoBitRate,
                audioBitRate,
                formatSize,
                formatBitRate);
        }
        catch (JsonException ex)
        {
            throw new ConversionException("ffprobe returned data Spektor could not read.", ex);
        }
    }

    private const string MpvProbeMarker = "SPEKTOR_PROBE|";
    private const string MpvProbeMessage =
        MpvProbeMarker + "${duration}|${width}|${height}|${estimated-vf-fps}|${container-fps}|${video-codec}|${audio-codec}";

    /// <summary>
    /// Probes a file for the size estimate. ffprobe is used when it is available; otherwise the
    /// bundled mpv reports duration, dimensions, frame rate and codecs, so the estimate works
    /// without the ffmpeg tools installed.
    /// </summary>
    public static async Task<MediaProbeInfo> ProbeBestAvailableAsync(
        BinaryResolution binaries,
        string inputPath,
        CancellationToken cancellationToken)
    {
        if (binaries.HasFfprobe)
        {
            try
            {
                return await ProbeAsync(binaries.FfprobePath!, inputPath, cancellationToken).ConfigureAwait(false);
            }
            catch (ConversionException) when (binaries.HasMpv)
            {
                // An old or broken ffprobe falls back to mpv below.
            }
        }

        if (binaries.HasMpv)
        {
            return await ProbeWithMpvAsync(binaries.MpvPath!, inputPath, cancellationToken).ConfigureAwait(false);
        }

        throw new ConversionException("The size estimate needs mpv.exe or ffprobe.exe. Set its path in Settings.");
    }

    /// <summary>
    /// Reads basic media information with mpv's --term-playing-msg and a null video/audio output.
    /// One frame is decoded so the properties are filled, then mpv exits on its own.
    /// </summary>
    public static async Task<MediaProbeInfo> ProbeWithMpvAsync(string mpvPath, string inputPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mpvPath) || !File.Exists(mpvPath))
        {
            throw new ConversionException("mpv.exe was not found. Put mpv.exe in the bin folder next to Spektor.exe or set its path in Settings.");
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            throw new ConversionException("The source file was not found.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = mpvPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(mpvPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in new[]
                 {
                     "--no-config", "--terminal=yes", "--vo=null", "--ao=null", "--hwdec=no", "--frames=1",
                     "--term-playing-msg=" + MpvProbeMessage, inputPath
                 })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new ConversionException("mpv.exe could not start. Check its path in Settings.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ConversionException("mpv.exe could not start. Check its path in Settings.", ex);
        }

        JobObjectManager.Shared.Register(process);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using (timeoutCts.Token.Register(() => TryKill(process)))
        {
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                TryWaitQuietly(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                throw new ConversionException("mpv took too long to read this file for the size estimate.");
            }
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var markerLine = stdout
            .Replace("\r", "", StringComparison.Ordinal)
            .Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith(MpvProbeMarker, StringComparison.Ordinal));
        if (markerLine is null)
        {
            var detail = ShortenError(stderr.Length > 0 ? stderr : stdout, 360);
            throw new ConversionException(process.ExitCode == 0
                ? "mpv could not read this file's media information."
                : "mpv could not read this file. " + detail);
        }

        var fields = markerLine[MpvProbeMarker.Length..].Split('|');
        if (fields.Length < 7)
        {
            throw new ConversionException("mpv returned media information Spektor could not read.");
        }

        var duration = ParseMpvDuration(fields[0]);
        var width = ParseMpvInt(fields[1]);
        var height = ParseMpvInt(fields[2]);
        var fps = ParseMpvDouble(fields[4]) ?? ParseMpvDouble(fields[3]);
        if (fps is < 1 or > 240)
        {
            fps = null;
        }

        var videoCodec = NormalizeMpvCodec(fields[5]);
        var audioCodec = NormalizeMpvCodec(fields[6]);
        var hasVideo = width is > 0 && height is > 0;
        if (!hasVideo && videoCodec.Length > 0 && audioCodec.Length == 0)
        {
            hasVideo = true;
        }

        var hasAudio = audioCodec.Length > 0;
        if (!hasVideo && !hasAudio)
        {
            throw new ConversionException("This file has no video or audio streams to convert.");
        }

        long fileSize = 0;
        try
        {
            fileSize = new FileInfo(inputPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }

        double? formatBitRate = duration is > 0 && fileSize > 0 ? fileSize * 8.0 / duration.Value : null;
        return new MediaProbeInfo(
            hasVideo,
            videoCodec,
            hasVideo ? 0 : null,
            height,
            hasAudio,
            audioCodec,
            hasAudio ? 1 : null,
            duration,
            width,
            fps,
            null,
            null,
            fileSize > 0 ? fileSize : null,
            formatBitRate);
    }

    private static double? ParseMpvDuration(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0 || value.StartsWith("(unavailable)", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (value.Contains(':', StringComparison.Ordinal))
        {
            var parts = value.Split(':');
            if (parts.Length is 2 or 3)
            {
                double total = 0;
                foreach (var part in parts)
                {
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var piece) ||
                        piece < 0 || !double.IsFinite(piece))
                    {
                        return null;
                    }

                    total = total * 60 + piece;
                }

                return total > 0 && double.IsFinite(total) ? total : null;
            }

            return null;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
               seconds > 0 && double.IsFinite(seconds)
            ? seconds
            : null;
    }

    private static double? ParseMpvDouble(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0 || value.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
               double.IsFinite(number)
            ? number
            : null;
    }

    private static int? ParseMpvInt(string? text)
    {
        var number = ParseMpvDouble(text);
        return number is > 0 and <= int.MaxValue ? (int)Math.Round(number.Value) : null;
    }

    private static string NormalizeMpvCodec(string? text)
    {
        var value = (text ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0 || value.Contains("unavailable", StringComparison.Ordinal))
        {
            return "";
        }

        if (value.Contains("h.264", StringComparison.Ordinal) || value.Contains("avc", StringComparison.Ordinal) ||
            value.Contains("h264", StringComparison.Ordinal))
        {
            return "h264";
        }

        if (value.Contains("hevc", StringComparison.Ordinal) || value.Contains("h.265", StringComparison.Ordinal) ||
            value.Contains("h265", StringComparison.Ordinal))
        {
            return "hevc";
        }

        if (value.Contains("av1", StringComparison.Ordinal))
        {
            return "av1";
        }

        if (value.Contains("vp9", StringComparison.Ordinal))
        {
            return "vp9";
        }

        if (value.Contains("vp8", StringComparison.Ordinal))
        {
            return "vp8";
        }

        if (value.Contains("mpeg-4", StringComparison.Ordinal) || value.Contains("mpeg4", StringComparison.Ordinal))
        {
            return "mpeg4";
        }

        if (value.Contains("aac", StringComparison.Ordinal))
        {
            return "aac";
        }

        if (value.Contains("mp3", StringComparison.Ordinal) || value.Contains("mpeg audio", StringComparison.Ordinal))
        {
            return "mp3";
        }

        if (value.Contains("flac", StringComparison.Ordinal))
        {
            return "flac";
        }

        if (value.Contains("opus", StringComparison.Ordinal))
        {
            return "opus";
        }

        if (value.Contains("vorbis", StringComparison.Ordinal))
        {
            return "vorbis";
        }

        var first = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? value;
        return NormalizeCodec(first);
    }

    public static ConversionPlan CreatePlan(
        ExportOptions options,
        MediaProbeInfo probe,
        string inputPath,
        string? outputFolder)
    {
        if (options is null)
        {
            throw new ConversionException("Choose export options.");
        }

        options = options.Normalize();
        var container = ConversionContainerOption.For(options.Container);
        var animated = IsAnimatedImage(options.Container);
        var sourcePath = Path.GetFullPath(inputPath);
        if (!File.Exists(sourcePath))
        {
            throw new ConversionException("The source file was not found.");
        }

        if (animated && !probe.HasVideo)
        {
            throw new ConversionException("GIF and animated WebP need a video source.");
        }

        var folder = string.IsNullOrWhiteSpace(outputFolder)
            ? Path.GetDirectoryName(sourcePath) ?? ""
            : outputFolder.Trim().Trim('"');
        if (folder.Length == 0)
        {
            throw new ConversionException("Choose an output folder.");
        }

        try
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ConversionException("The output folder could not be created: " + ex.Message, ex);
        }

        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "converted";
        }

        // Every export ends in _EXP so it is easy to spot in Explorer.
        var exportBase = baseName.EndsWith("_EXP", StringComparison.OrdinalIgnoreCase) ? baseName : baseName + "_EXP";
        var (outputPath, tempPath) = AllocateOutputPath(folder, exportBase, container.Extension, sourcePath);

        var decision = DecideEncoding(options, probe);
        var needsScale = decision.NeedsScale;
        var videoCopy = decision.VideoCopy;
        var videoEncoder = decision.VideoEncoder;
        var audioCopy = decision.AudioCopy;
        var audioEncoder = decision.AudioEncoder;
        var videoCrf = decision.VideoCrf;
        var audioBitrate = decision.AudioKbps.ToString(CultureInfo.InvariantCulture);

        var args = new List<string>
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-n",
            "-i", sourcePath
        };

        if (probe.HasVideo)
        {
            var videoIndex = probe.VideoStreamIndex ?? 0;
            args.Add("-map");
            args.Add("0:" + videoIndex.ToString(CultureInfo.InvariantCulture));
        }

        if (probe.HasAudio && !animated)
        {
            var audioIndex = probe.AudioStreamIndex ?? 0;
            args.Add("-map");
            args.Add("0:" + audioIndex.ToString(CultureInfo.InvariantCulture));
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_metadata");
        args.Add("0");

        if (probe.HasVideo)
        {
            if (animated)
            {
                var filters = new List<string>();
                if (needsScale && options.MaxHeight is { } cap)
                {
                    filters.Add($"scale=w=-2:h='min(ih,{cap})'");
                }

                AppendAnimationEncoderArguments(args, options.Container, filters, options.Compression, options.FrameRate ?? 15);
            }
            else if (videoCopy)
            {
                args.Add("-c:v");
                args.Add("copy");
            }
            else
            {
                var filters = new List<string>();
                if (needsScale && options.MaxHeight is { } cap)
                {
                    // Never upscale: min(ih, cap) keeps smaller sources at their height.
                    filters.Add($"scale=w=-2:h='min(ih,{cap})'");
                }

                if (options.FrameRate is { } frameRate)
                {
                    filters.Add($"fps={frameRate.ToString(CultureInfo.InvariantCulture)}");
                }

                if (filters.Count > 0)
                {
                    args.Add("-vf");
                    args.Add(string.Join(",", filters));
                }

                AppendVideoEncoderArguments(args, videoEncoder, videoCrf, options.Container);
            }
        }

        if (probe.HasAudio && !animated)
        {
            if (audioCopy)
            {
                args.Add("-c:a");
                args.Add("copy");
            }
            else
            {
                AppendAudioEncoderArguments(args, audioEncoder, audioBitrate);
            }
        }

        AppendFrameRateOutputArguments(args, options, probe.HasVideo && !animated);

        if (options.Container is ConversionContainer.Mp4 or ConversionContainer.Mov)
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add("-f");
        args.Add(container.Muxer);
        args.Add(tempPath);

        return new ConversionPlan
        {
            Container = container,
            Options = options,
            InputPath = sourcePath,
            OutputPath = outputPath,
            TempOutputPath = tempPath,
            Arguments = args,
            VideoCopied = animated ? false : videoCopy,
            AudioCopied = animated ? false : audioCopy,
            VideoScaled = needsScale && !videoCopy && !animated,
            DurationSeconds = probe.DurationSeconds,
            HasVideo = probe.HasVideo,
            HasAudio = animated ? false : probe.HasAudio
        };
    }

    // =====================================================================
    // Clip export
    // =====================================================================

    public const string FastCopyNotice = "Fast copy: the video stream is copied without re-encoding. The cut starts at the nearest keyframe, so it can begin slightly before In or end slightly after Out.";
    public const string AccurateCutNotice = "Video is re-encoded so the cut is frame-accurate at In and Out.";
    public const string CropCopyFallbackNotice = "Crop and reframe need re-encoding; Copy falls back to the default encoder.";
    public const string FrameRateCopyFallbackNotice = "Changing the frame rate needs re-encoding; Copy falls back to the default encoder.";
    public const string CodecCopyFallbackNotice = "Copy does not fit this file type for the source video; Copy falls back to the default encoder.";
    public const string AudioOnlyNotice = "This file has no video. The clip exports audio only.";
    public const string AnimationNotice = "GIF and animated WebP are re-encoded frame by frame (15 fps by default, or the chosen frame rate). The sound track is not included.";
    public const string AnimationLayersError = "GIF and animated WebP clips cannot include timeline layers. Choose MP4, MKV, WebM or MOV for layered clips.";

    public static bool IsAnimatedImage(ConversionContainer container) =>
        container is ConversionContainer.Gif or ConversionContainer.AnimatedWebP;

    /// <summary>
    /// Plans one clip export from the same source file without changing the source. Video is re-encoded by
    /// default so the cut is frame-accurate at In and Out; Video codec Copy is a keyframe-snapped fast copy
    /// only when no crop or framing is applied and the codec fits the container. The output name is
    /// &lt;base&gt;_CLIP&lt;N&gt;_EXP (an existing trailing _EXP on the source base name is dropped).
    /// </summary>
    public static ConversionPlan CreateClipPlan(
        ClipExportOptions options,
        MediaProbeInfo probe,
        string inputPath,
        string? outputFolder,
        int clipNumber,
        bool replaceOriginal = false)
    {
        if (options is null)
        {
            throw new ConversionException("Choose export options.");
        }

        if (probe is null)
        {
            throw new ConversionException("The source file could not be read.");
        }

        var sourcePath = Path.GetFullPath(inputPath ?? "");
        if (!File.Exists(sourcePath))
        {
            throw new ConversionException("The source file was not found.");
        }

        var folder = string.IsNullOrWhiteSpace(outputFolder)
            ? Path.GetDirectoryName(sourcePath) ?? ""
            : outputFolder.Trim().Trim('"');
        if (folder.Length == 0)
        {
            throw new ConversionException("Choose an output folder.");
        }

        try
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ConversionException("The output folder could not be created: " + ex.Message, ex);
        }

        var decision = DecideClip(options, probe);
        var baseOptions = decision.Base;
        var container = ConversionContainerOption.For(baseOptions.Container);
        var number = Math.Max(1, clipNumber);

        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        if (!string.IsNullOrWhiteSpace(baseName) && baseName.EndsWith("_EXP", StringComparison.OrdinalIgnoreCase))
        {
            baseName = baseName[..^4];
        }

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "clip";
        }

        var exportBase = string.Create(CultureInfo.InvariantCulture, $"{baseName}_CLIP{number}_EXP");
        var (outputPath, tempPath) = AllocateOutputPath(folder, exportBase, container.Extension, sourcePath);

        var animated = IsAnimatedImage(baseOptions.Container);
        if (animated && !probe.HasVideo)
        {
            throw new ConversionException("GIF and animated WebP need a video source.");
        }

        if (replaceOriginal)
        {
            if (!string.Equals(Path.GetExtension(sourcePath), container.Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ConversionException("Replacing the original needs the same file type as the source file. Choose " + container.Label + " only for a " + container.Extension + " source.");
            }

            outputPath = sourcePath;
            tempPath = AllocateReplaceTempPath(sourcePath);
        }

        var layerTimelineStart = options.TimelineStartSeconds ?? decision.StartSeconds;
        var layerTimelineEnd = layerTimelineStart + (decision.EndSeconds - decision.StartSeconds);
        var activeLayers = ClipLayerComposer.ActiveLayers(options.Layers, layerTimelineStart, layerTimelineEnd, probe.HasVideo);
        if (activeLayers.Count > 0)
        {
            if (animated)
            {
                throw new ConversionException(AnimationLayersError);
            }

            return CreateComposedClipPlan(options, probe, decision, activeLayers, sourcePath, folder, container, number, outputPath, tempPath, replaceOriginal);
        }

        var args = new List<string>
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-n",
            "-ss", FormatSeconds(decision.StartSeconds),
            "-i", sourcePath,
            "-t", FormatSeconds(decision.DurationSeconds)
        };

        var filter = decision.Filter;
        var videoIndex = (probe.VideoStreamIndex ?? 0).ToString(CultureInfo.InvariantCulture);
        var audioIndex = (probe.AudioStreamIndex ?? 0).ToString(CultureInfo.InvariantCulture);

        if (probe.HasVideo)
        {
            if (animated)
            {
                if (filter?.FilterComplex is { Length: > 0 } complex)
                {
                    args.Add("-filter_complex");
                    args.Add(BuildAnimationComplex(complex, baseOptions.Container, baseOptions.Compression, baseOptions.FrameRate ?? 15));
                    args.Add("-map");
                    args.Add("[outv]");
                    AppendAnimationEncoderArguments(args, baseOptions.Container, null, baseOptions.Compression, baseOptions.FrameRate ?? 15);
                }
                else
                {
                    args.Add("-map");
                    args.Add("0:" + videoIndex);
                    var preFilters = string.IsNullOrWhiteSpace(filter?.Vf) ? Array.Empty<string>() : filter!.Vf!.Split(',');
                    AppendAnimationEncoderArguments(args, baseOptions.Container, preFilters, baseOptions.Compression, baseOptions.FrameRate ?? 15);
                }
            }
            else if (filter?.FilterComplex is { Length: > 0 } complex)
            {
                args.Add("-filter_complex");
                args.Add(complex);
                args.Add("-map");
                args.Add("[outv]");
            }
            else
            {
                args.Add("-map");
                args.Add("0:" + videoIndex);
                if (filter?.Vf is { Length: > 0 } vf)
                {
                    args.Add("-vf");
                    args.Add(vf);
                }
            }
        }

        if (probe.HasAudio && !animated)
        {
            args.Add("-map");
            args.Add("0:" + audioIndex);
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_metadata");
        args.Add("0");

        if (!animated && (decision.VideoCopy || decision.AudioCopy))
        {
            args.Add("-avoid_negative_ts");
            args.Add("make_zero");
        }

        if (probe.HasVideo && !animated)
        {
            if (decision.VideoCopy)
            {
                args.Add("-c:v");
                args.Add("copy");
            }
            else
            {
                AppendVideoEncoderArguments(args, decision.VideoEncoder, decision.VideoCrf, baseOptions.Container);
            }
        }

        if (probe.HasAudio && !animated)
        {
            if (decision.AudioCopy)
            {
                args.Add("-c:a");
                args.Add("copy");
            }
            else
            {
                AppendAudioEncoderArguments(args, decision.AudioEncoder, decision.AudioKbps.ToString(CultureInfo.InvariantCulture));
            }
        }

        AppendFrameRateOutputArguments(args, baseOptions, probe.HasVideo && !animated);

        if (baseOptions.Container is ConversionContainer.Mp4 or ConversionContainer.Mov)
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add("-f");
        args.Add(container.Muxer);
        args.Add(tempPath);

        return new ConversionPlan
        {
            Container = container,
            Options = baseOptions,
            InputPath = sourcePath,
            OutputPath = outputPath,
            TempOutputPath = tempPath,
            Arguments = args,
            VideoCopied = animated ? false : decision.VideoCopy,
            AudioCopied = animated ? false : decision.AudioCopy,
            VideoScaled = decision.Scaled,
            DurationSeconds = decision.DurationSeconds,
            IsClip = true,
            CopyFallback = animated ? false : decision.CopyFallback,
            ClipNumber = number,
            TrimStartSeconds = decision.StartSeconds,
            TrimDurationSeconds = decision.DurationSeconds,
            OutputWidth = decision.OutputWidth,
            OutputHeight = decision.OutputHeight,
            Crop = decision.Crop,
            Cropped = decision.Cropped,
            HasVideo = probe.HasVideo,
            HasAudio = animated ? false : probe.HasAudio,
            ReplaceOutput = replaceOriginal,
            ReplaceTargetPath = replaceOriginal ? sourcePath : null
        };
    }

    /// <summary>Notice line for the clip export dialog: fast-copy warning, accurate re-encode note or fallback note.</summary>
    public static string ClipNotice(ExportOptions options, CropSettings crop, MediaProbeInfo probe)
    {
        var normalized = (options ?? ExportOptions.Default).Normalize();
        if (IsAnimatedImage(normalized.Container))
        {
            return AnimationNotice;
        }

        if (probe is null || !probe.HasVideo)
        {
            return AudioOnlyNotice;
        }

        var hasTransform = NeedsTransform(crop, probe);
        if (normalized.VideoCodec == VideoCodecChoice.Copy)
        {
            if (hasTransform)
            {
                return normalized.FrameRate is not null ? FrameRateCopyFallbackNotice : CropCopyFallbackNotice;
            }

            if (normalized.FrameRate is not null)
            {
                return FrameRateCopyFallbackNotice;
            }

            if (!VideoCodecFitsContainer(NormalizeCodec(probe.VideoCodec), normalized.Container))
            {
                return CodecCopyFallbackNotice;
            }

            return FastCopyNotice;
        }

        return AccurateCutNotice;
    }

    /// <summary>One-line plan summary for a clip export, for example "video re-encoded, cropped to 1080×1920 · audio copied".</summary>
    public static string DescribeClipPlan(ConversionPlan plan)
    {
        if (plan is null)
        {
            return "";
        }

        if (IsAnimatedImage(plan.Container.Container))
        {
            var label = plan.Container.Container == ConversionContainer.Gif ? "GIF" : "animated WebP";
            var extra = plan.Cropped || plan.VideoScaled ? $" ({plan.OutputWidth}×{plan.OutputHeight})" : "";
            return $"{label} re-encoded{extra} · no sound";
        }

        var parts = new List<string>(2);
        if (!plan.HasVideo)
        {
            parts.Add("no video");
        }
        else if (plan.VideoCopied)
        {
            parts.Add("video copied (fast copy)");
        }
        else
        {
            var text = plan.ComposedLayerCount > 0
                ? $"video re-encoded with {plan.ComposedLayerCount.ToString(CultureInfo.InvariantCulture)} layer{(plan.ComposedLayerCount == 1 ? "" : "s")}"
                : "video re-encoded";
            if (plan.CopyFallback)
            {
                text += " (Copy falls back to the default encoder)";
            }

            var framing = plan.Crop?.Framing ?? CropFraming.Crop;
            if (framing == CropFraming.BlurFill)
            {
                text += $", {AspectLabel(plan.Crop?.Aspect ?? CropAspect.Original)} blur fill ({plan.OutputWidth}×{plan.OutputHeight})";
            }
            else if (framing == CropFraming.BlackBars)
            {
                text += $", {AspectLabel(plan.Crop?.Aspect ?? CropAspect.Original)} black bars ({plan.OutputWidth}×{plan.OutputHeight})";
            }
            else if (plan.Cropped)
            {
                text += $", cropped to {plan.OutputWidth}×{plan.OutputHeight}";
            }
            else if (plan.VideoScaled)
            {
                text += $", scaled to {plan.OutputWidth}×{plan.OutputHeight}";
            }

            parts.Add(text);
        }

        parts.Add(!plan.HasAudio ? "no audio" : plan.AudioMixed ? "audio mixed" : plan.AudioCopied ? "audio copied" : "audio re-encoded");
        return string.Join(" · ", parts);
    }

    /// <summary>Estimated size of one clip export, using the clip duration and the effective output frame size.</summary>
    public static EstimatedExportSize? EstimateClipSize(ClipExportOptions options, MediaProbeInfo probe)
    {
        if (options is null || probe is null)
        {
            return null;
        }

        if (IsAnimatedImage((options.Base ?? ExportOptions.Default).Container))
        {
            return null;
        }

        ClipDecision decision;
        try
        {
            decision = DecideClip(options, probe);
        }
        catch (ConversionException)
        {
            return null;
        }

        var duration = decision.DurationSeconds;
        double videoBits = 0;
        if (probe.HasVideo)
        {
            if (decision.VideoCopy)
            {
                if (probe.VideoBitRate is > 0)
                {
                    videoBits = probe.VideoBitRate.Value * duration;
                }
                else if (probe.FormatSizeBytes is > 0)
                {
                    var sourceDuration = probe.DurationSeconds is > 0 ? probe.DurationSeconds.Value : duration;
                    var audioBytesInSource = probe.HasAudio
                        ? (probe.AudioBitRate is > 0 ? probe.AudioBitRate.Value : 192_000) * sourceDuration / 8.0
                        : 0;
                    videoBits = Math.Max(0, probe.FormatSizeBytes.Value - audioBytesInSource) * 8.0 / sourceDuration * duration;
                }
                else
                {
                    videoBits = EstimateVideoBitRate(decision.VideoEncoder, decision.VideoCrf, probe.VideoWidth, probe.VideoHeight, decision.Base.FrameRate ?? probe.Fps) * duration;
                }
            }
            else
            {
                var width = decision.OutputWidth > 0 ? decision.OutputWidth : probe.VideoWidth;
                var height = decision.OutputHeight > 0 ? decision.OutputHeight : probe.VideoHeight;
                videoBits = EstimateVideoBitRate(decision.VideoEncoder, decision.VideoCrf, width, height, decision.Base.FrameRate ?? probe.Fps) * duration;
            }
        }

        double audioBits = 0;
        if (probe.HasAudio)
        {
            if (decision.AudioCopy)
            {
                audioBits = (probe.AudioBitRate is > 0 ? probe.AudioBitRate.Value : 192_000) * duration;
            }
            else if (decision.AudioEncoder == AudioCodecChoice.Flac)
            {
                audioBits = 900_000 * duration;
            }
            else
            {
                audioBits = decision.AudioKbps * 1000.0 * duration;
            }
        }

        const double containerOverhead = 1.01;
        var videoBytes = (long)Math.Round(videoBits * containerOverhead / 8.0);
        var audioBytes = (long)Math.Round(audioBits * containerOverhead / 8.0);
        return new EstimatedExportSize(videoBytes + audioBytes, videoBytes, audioBytes, probe.HasVideo && decision.VideoCopy, decision.AudioCopy, duration);
    }

    private sealed record ClipDecision(
        ExportOptions Base,
        double StartSeconds,
        double EndSeconds,
        double DurationSeconds,
        int SourceWidth,
        int SourceHeight,
        CropSettings Crop,
        bool Cropped,
        bool Scaled,
        bool VideoCopy,
        bool CopyFallback,
        VideoCodecChoice VideoEncoder,
        int? ScaleCap,
        bool AudioCopy,
        AudioCodecChoice AudioEncoder,
        int AudioKbps,
        string VideoCrf,
        VideoFilterPlan? Filter,
        int OutputWidth,
        int OutputHeight);

    private static ClipDecision DecideClip(ClipExportOptions options, MediaProbeInfo probe)
    {
        if (options is null)
        {
            throw new ConversionException("Choose export options.");
        }

        var baseOptions = (options.Base ?? ExportOptions.Default).Normalize();
        if (!double.IsFinite(options.StartSeconds) || !double.IsFinite(options.EndSeconds) || options.StartSeconds < 0)
        {
            throw new ConversionException("The clip range is not valid. Choose a start at 0 or later and an end after the start.");
        }

        var start = Math.Round(options.StartSeconds, 3, MidpointRounding.AwayFromZero);
        var end = Math.Round(options.EndSeconds, 3, MidpointRounding.AwayFromZero);
        if (probe.DurationSeconds is > 0 && double.IsFinite(probe.DurationSeconds.Value))
        {
            end = Math.Min(end, Math.Round(probe.DurationSeconds.Value, 3, MidpointRounding.AwayFromZero));
        }

        if (end <= start)
        {
            throw new ConversionException("Choose a clip range with an end after its start.");
        }

        var trimDuration = Math.Round(end - start, 3, MidpointRounding.AwayFromZero);
        if (trimDuration <= 0)
        {
            throw new ConversionException("Choose a clip range with an end after its start.");
        }

        var sw = options.SourceWidth > 0 ? options.SourceWidth : probe.VideoWidth ?? 0;
        var sh = options.SourceHeight > 0 ? options.SourceHeight : probe.VideoHeight ?? 0;
        var dimsKnown = probe.HasVideo && sw > 0 && sh > 0;
        if (probe.HasVideo && !dimsKnown && options.SourceWidth > 0 && options.SourceHeight > 0)
        {
            // The caller supplied dimensions even though the probe did not report any.
            sw = options.SourceWidth;
            sh = options.SourceHeight;
            dimsKnown = true;
        }

        var requestedCrop = options.Crop ?? CropSettings.Default(dimsKnown ? sw : 2, dimsKnown ? sh : 2);
        var crop = dimsKnown ? EditorMath.NormalizeCrop(requestedCrop, sw, sh) : requestedCrop;

        var cropFraming = crop.Framing == CropFraming.Crop;
        var hasFraming = probe.HasVideo && !cropFraming;
        var hasCrop = false;
        var needsScaleCap = false;
        if (probe.HasVideo)
        {
            if (!dimsKnown && (!cropFraming || crop.Aspect != CropAspect.Original || crop.Framing != CropFraming.Crop))
            {
                throw new ConversionException("The source dimensions are needed to crop or reframe this clip.");
            }

            if (dimsKnown)
            {
                var box = EditorMath.EffectiveCropBox(crop, sw, sh);
                hasCrop = cropFraming && box != EditorMath.FullBox(sw, sh);
                if (baseOptions.MaxHeight is { } cap && cap > 0)
                {
                    if (cropFraming)
                    {
                        var dims = EditorMath.ComputeCropOutput(sw, sh, crop, null);
                        needsScaleCap = cap < Math.Min(dims.Width, dims.Height);
                    }
                    else
                    {
                        var dims = EditorMath.ComputeCanvasOutput(sw, sh, crop, null);
                        needsScaleCap = cap < Math.Min(dims.Width, dims.Height);
                    }
                }
            }
        }

        var hasTransform = hasCrop || hasFraming;
        var sourceVideo = NormalizeCodec(probe.VideoCodec);
        var defaultVideo = ExportOptions.DefaultVideoEncoder(baseOptions.Container);
        var defaultAudio = ExportOptions.DefaultAudioEncoder(baseOptions.Container);
        var videoCopy = false;
        var copyFallback = false;
        VideoCodecChoice videoEncoder;
        int? scaleCap = null;
        if (!probe.HasVideo)
        {
            videoEncoder = defaultVideo;
        }
        else if (baseOptions.VideoCodec == VideoCodecChoice.Copy)
        {
            if (!hasTransform && !needsScaleCap && baseOptions.FrameRate is null && VideoCodecFitsContainer(sourceVideo, baseOptions.Container))
            {
                videoCopy = true;
                videoEncoder = defaultVideo;
            }
            else
            {
                // Copy cannot crop, reframe, scale or change the frame rate: fall back to the default encoder at source resolution.
                copyFallback = true;
                videoEncoder = defaultVideo;
                scaleCap = null;
            }
        }
        else
        {
            videoEncoder = baseOptions.VideoCodec == VideoCodecChoice.Auto ? defaultVideo : baseOptions.VideoCodec;
            scaleCap = baseOptions.MaxHeight;
        }

        VideoFilterPlan? filter = null;
        if (probe.HasVideo && !videoCopy && dimsKnown)
        {
            filter = EditorMath.BuildVideoFilter(crop, sw, sh, scaleCap);
        }

        var outputWidth = dimsKnown ? sw : probe.VideoWidth ?? 0;
        var outputHeight = dimsKnown ? sh : probe.VideoHeight ?? 0;
        if (filter is not null)
        {
            outputWidth = filter.OutputWidth;
            outputHeight = filter.OutputHeight;
        }

        var scaled = false;
        if (probe.HasVideo && !videoCopy && dimsKnown)
        {
            if (cropFraming)
            {
                scaled = EditorMath.ComputeCropOutput(sw, sh, crop, null) != EditorMath.ComputeCropOutput(sw, sh, crop, scaleCap);
            }
            else
            {
                scaled = EditorMath.ComputeCanvasOutput(sw, sh, crop, null) != EditorMath.ComputeCanvasOutput(sw, sh, crop, scaleCap);
            }
        }

        var sourceAudio = NormalizeCodec(probe.AudioCodec);
        var audioChoice = baseOptions.AudioCodec == AudioCodecChoice.Auto ? defaultAudio : baseOptions.AudioCodec;
        var audioCopy = !IsAnimatedImage(baseOptions.Container) && probe.HasAudio &&
                        ((baseOptions.AudioCodec == AudioCodecChoice.Auto && AudioCodecAutoCopies(sourceAudio, baseOptions.Container)) ||
                         (audioChoice == AudioCodecChoice.Copy && AudioCodecFitsContainer(sourceAudio, baseOptions.Container)));
        var audioEncoder = audioCopy ? defaultAudio : (audioChoice == AudioCodecChoice.Copy ? defaultAudio : audioChoice);
        var compression = Math.Clamp(baseOptions.Compression, 0, 100);
        var videoCrf = VideoCrf(videoEncoder, compression);
        var audioKbps = int.Parse(AudioBitrateKbps(compression), CultureInfo.InvariantCulture);

        return new ClipDecision(
            baseOptions, start, end, trimDuration, sw, sh, crop, hasCrop, scaled,
            videoCopy, copyFallback, videoEncoder, scaleCap,
            audioCopy, audioEncoder, audioKbps, videoCrf, filter, outputWidth, outputHeight);
    }

    private static bool NeedsTransform(CropSettings? crop, MediaProbeInfo probe)
    {
        if (crop is null)
        {
            return false;
        }

        if (crop.Framing != CropFraming.Crop)
        {
            return true;
        }

        if (crop.Aspect == CropAspect.Original)
        {
            return false;
        }

        var sw = probe.VideoWidth ?? 0;
        var sh = probe.VideoHeight ?? 0;
        if (sw <= 0 || sh <= 0)
        {
            return true;
        }

        var normalized = EditorMath.NormalizeCrop(crop, sw, sh);
        return EditorMath.EffectiveCropBox(normalized, sw, sh) != EditorMath.FullBox(sw, sh);
    }

    private static string AspectLabel(CropAspect aspect) => aspect switch
    {
        CropAspect.Widescreen16x9 => "16:9",
        CropAspect.Vertical9x16 => "9:16",
        CropAspect.Square1x1 => "1:1",
        CropAspect.Free => "Free",
        _ => "Original"
    };

    private static string FormatSeconds(double seconds) =>
        Math.Round(Math.Max(0, seconds), 3, MidpointRounding.AwayFromZero).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Temp file in the source folder for an export that replaces the original file.</summary>
    private static string AllocateReplaceTempPath(string sourcePath)
    {
        var folder = Path.GetDirectoryName(sourcePath) ?? "";
        var baseName = Path.GetFileName(sourcePath);
        for (var index = 0; index <= 999; index++)
        {
            var suffix = index == 0 ? "" : $" ({index})";
            var candidate = Path.Combine(folder, $".{baseName}.spektor-replace{suffix}.part");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(folder, $".{baseName}.spektor-replace-{Guid.NewGuid():N}.part");
    }

    private static int GifPaletteColors(int compression) => compression >= 70 ? 96 : compression >= 40 ? 160 : 256;

    private static string AnimationPaletteStage(ConversionContainer container, int compression) =>
        container == ConversionContainer.Gif
            ? $"split[s0][s1];[s0]palettegen=max_colors={GifPaletteColors(compression).ToString(CultureInfo.InvariantCulture)}:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=5"
            : "";

    /// <summary>Adds the frame rate and GIF palette stage to an existing filter_complex graph that ends in [outv].</summary>
    private static string BuildAnimationComplex(string complex, ConversionContainer container, int compression, int fps)
    {
        const string outLabel = "[outv]";
        var body = complex.EndsWith(outLabel, StringComparison.Ordinal) ? complex[..^outLabel.Length] : complex;
        var fpsText = fps.ToString(CultureInfo.InvariantCulture);
        return container == ConversionContainer.Gif
            ? $"{body}[basev];[basev]fps={fpsText},{AnimationPaletteStage(container, compression)}[outv]"
            : $"{body}[basev];[basev]fps={fpsText}[outv]";
    }

    /// <summary>
    /// GIF or animated WebP output. <paramref name="preFilters"/> is the simple -vf chain before the fps and palette
    /// stage; pass null when the filter_complex graph already includes them (see BuildAnimationComplex).
    /// </summary>
    private static void AppendAnimationEncoderArguments(
        List<string> args,
        ConversionContainer container,
        IReadOnlyList<string>? preFilters,
        int compression,
        int fps)
    {
        if (preFilters is not null)
        {
            var chain = new List<string>(preFilters);
            if (!chain.Any(f => f.StartsWith("fps=", StringComparison.Ordinal)))
            {
                chain.Add($"fps={fps.ToString(CultureInfo.InvariantCulture)}");
            }

            var joined = string.Join(",", chain);
            if (container == ConversionContainer.Gif)
            {
                joined += "," + AnimationPaletteStage(container, compression);
            }

            args.Add("-vf");
            args.Add(joined);
        }

        if (container == ConversionContainer.Gif)
        {
            args.Add("-c:v");
            args.Add("gif");
            args.Add("-loop");
            args.Add("0");
        }
        else
        {
            var quality = Math.Clamp(95 - (int)Math.Round(0.65 * Math.Clamp(compression, 0, 100)), 20, 95);
            args.Add("-c:v");
            args.Add("libwebp_anim");
            args.Add("-lossless");
            args.Add("0");
            args.Add("-q:v");
            args.Add(quality.ToString(CultureInfo.InvariantCulture));
            args.Add("-loop");
            args.Add("0");
        }

        args.Add("-an");
    }

    private static (string OutputPath, string TempPath) AllocateOutputPath(string folder, string exportBase, string extension, string sourcePath)
    {
        for (var index = 0; index <= 9999; index++)
        {
            var fileName = index == 0 ? exportBase + extension : $"{exportBase} ({index}){extension}";
            var candidate = Path.Combine(folder, fileName);
            var candidateTemp = candidate + ".part";
            if (string.Equals(candidate, sourcePath, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(candidate) || Directory.Exists(candidate) ||
                File.Exists(candidateTemp) || Directory.Exists(candidateTemp))
            {
                continue;
            }

            return (candidate, candidateTemp);
        }

        throw new ConversionException("No free output name was found in that folder.");
    }

    /// <summary>Adds the output frame rate option when the export asks for one, so copied and re-encoded video streams match the chosen rate.</summary>
    private static void AppendFrameRateOutputArguments(List<string> args, ExportOptions options, bool hasVideo)
    {
        if (hasVideo && options.FrameRate is { } frameRate)
        {
            args.Add("-r");
            args.Add(frameRate.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void AppendVideoEncoderArguments(List<string> args, VideoCodecChoice encoder, string videoCrf, ConversionContainer container)
    {
        switch (encoder)
        {
            case VideoCodecChoice.H265:
                args.Add("-c:v");
                args.Add("libx265");
                args.Add("-preset");
                args.Add("medium");
                args.Add("-crf");
                args.Add(videoCrf);
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (container is ConversionContainer.Mp4 or ConversionContainer.Mov)
                {
                    args.Add("-tag:v");
                    args.Add("hvc1");
                }

                break;
            case VideoCodecChoice.Vp9:
                args.Add("-c:v");
                args.Add("libvpx-vp9");
                args.Add("-b:v");
                args.Add("0");
                args.Add("-crf");
                args.Add(videoCrf);
                args.Add("-row-mt");
                args.Add("1");
                args.Add("-deadline");
                args.Add("good");
                args.Add("-cpu-used");
                args.Add("2");
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;
            case VideoCodecChoice.Av1:
                args.Add("-c:v");
                args.Add("libsvtav1");
                args.Add("-preset");
                args.Add("6");
                args.Add("-crf");
                args.Add(videoCrf);
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;
            default:
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-preset");
                args.Add("medium");
                args.Add("-crf");
                args.Add(videoCrf);
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;
        }
    }

    private static void AppendAudioEncoderArguments(List<string> args, AudioCodecChoice encoder, string audioBitrate)
    {
        switch (encoder)
        {
            case AudioCodecChoice.Opus:
                args.Add("-c:a");
                args.Add("libopus");
                args.Add("-b:a");
                args.Add(audioBitrate + "k");
                break;
            case AudioCodecChoice.Mp3:
                args.Add("-c:a");
                args.Add("libmp3lame");
                args.Add("-b:a");
                args.Add(audioBitrate + "k");
                break;
            case AudioCodecChoice.Flac:
                args.Add("-c:a");
                args.Add("flac");
                break;
            default:
                args.Add("-c:a");
                args.Add("aac");
                args.Add("-b:a");
                args.Add(audioBitrate + "k");
                break;
        }
    }

    /// <summary>One-line description of what the compression slider does with these options.</summary>
    public static string DescribeCompression(ExportOptions options)
    {
        var normalized = options.Normalize();
        var value = normalized.Compression;
        var label = value switch
        {
            <= 15 => "Best quality",
            <= 40 => "High quality",
            <= 60 => "Balanced",
            <= 85 => "Small file",
            _ => "Smallest file"
        };
        if (IsAnimatedImage(normalized.Container))
        {
            return normalized.Container == ConversionContainer.Gif
                ? $"{label} · GIF palette {GifPaletteColors(value)} colors · 15 fps for Keep source"
                : $"{label} · WebP quality {Math.Clamp(95 - (int)Math.Round(0.65 * value), 20, 95)} · 15 fps for Keep source";
        }
        var codec = normalized.VideoCodec is VideoCodecChoice.Auto or VideoCodecChoice.Copy
            ? ExportOptions.DefaultVideoEncoder(normalized.Container)
            : normalized.VideoCodec;
        var audio = normalized.AudioCodec is AudioCodecChoice.Auto or AudioCodecChoice.Copy
            ? ExportOptions.DefaultAudioEncoder(normalized.Container)
            : normalized.AudioCodec;
        var videoName = codec switch
        {
            VideoCodecChoice.H265 => "H.265",
            VideoCodecChoice.Vp9 => "VP9",
            VideoCodecChoice.Av1 => "AV1",
            _ => "H.264"
        };
        var audioText = audio == AudioCodecChoice.Flac
            ? "FLAC lossless"
            : $"{AudioBitrateKbps(value)}k {audio.ToString().ToUpperInvariant()}";
        return $"{label} · CRF {VideoCrf(codec, value)} for {videoName} · {audioText}";
    }

    private sealed record EncodingDecision(
        bool VideoCopy,
        VideoCodecChoice VideoEncoder,
        bool NeedsScale,
        int? ScaleHeight,
        bool AudioCopy,
        AudioCodecChoice AudioEncoder,
        int AudioKbps,
        string VideoCrf);

    /// <summary>Shared copy/scale/encode decision for the plan and the size estimate.</summary>
    private static EncodingDecision DecideEncoding(ExportOptions options, MediaProbeInfo probe)
    {
        options = options.Normalize();
        if (IsAnimatedImage(options.Container))
        {
            var animatedScale = probe.HasVideo && options.MaxHeight is { } animHeight &&
                                probe.VideoHeight is { } animSourceHeight && animSourceHeight > animHeight;
            return new EncodingDecision(false, VideoCodecChoice.H264, animatedScale, animatedScale ? options.MaxHeight : null, false, AudioCodecChoice.Aac, 0, "23");
        }

        var defaultVideo = ExportOptions.DefaultVideoEncoder(options.Container);
        var defaultAudio = ExportOptions.DefaultAudioEncoder(options.Container);
        var sourceVideo = NormalizeCodec(probe.VideoCodec);
        var sourceAudio = NormalizeCodec(probe.AudioCodec);

        // Scaling is needed only when the source height is above the chosen cap.
        var needsScale = probe.HasVideo && options.MaxHeight is { } height &&
                         probe.VideoHeight is { } sourceHeight && sourceHeight > height;

        var videoChoice = options.VideoCodec == VideoCodecChoice.Auto ? defaultVideo : options.VideoCodec;
        bool videoCopy;
        if (!probe.HasVideo || needsScale || options.FrameRate is not null)
        {
            // A chosen frame rate always re-encodes so the fps filter and rate apply.
            videoCopy = false;
        }
        else if (options.VideoCodec == VideoCodecChoice.Auto)
        {
            // Auto remuxes modern codecs that fit the container unchanged.
            videoCopy = VideoCodecAutoCopies(sourceVideo, options.Container);
        }
        else if (videoChoice == VideoCodecChoice.Copy)
        {
            // Copy remuxes any codec the container accepts; otherwise it falls back to an encoder.
            videoCopy = VideoCodecFitsContainer(sourceVideo, options.Container);
        }
        else
        {
            // An explicitly chosen codec always re-encodes so compression and size apply.
            videoCopy = false;
        }

        var videoEncoder = videoCopy ? defaultVideo : (videoChoice == VideoCodecChoice.Copy ? defaultVideo : videoChoice);

        var audioChoice = options.AudioCodec == AudioCodecChoice.Auto ? defaultAudio : options.AudioCodec;
        var audioCopy = probe.HasAudio &&
                        ((options.AudioCodec == AudioCodecChoice.Auto && AudioCodecAutoCopies(sourceAudio, options.Container)) ||
                         (audioChoice == AudioCodecChoice.Copy && AudioCodecFitsContainer(sourceAudio, options.Container)));
        var audioEncoder = audioCopy ? defaultAudio : (audioChoice == AudioCodecChoice.Copy ? defaultAudio : audioChoice);
        var compression = Math.Clamp(options.Compression, 0, 100);
        var videoCrf = VideoCrf(videoEncoder, compression);
        var audioKbps = int.Parse(AudioBitrateKbps(compression), CultureInfo.InvariantCulture);
        int? scaleHeight = needsScale ? options.MaxHeight : null;
        return new EncodingDecision(videoCopy, videoEncoder, needsScale, scaleHeight, audioCopy, audioEncoder, audioKbps, videoCrf);
    }

    /// <summary>
    /// Estimates the exported file size from the source dimensions, frame rate and duration,
    /// the chosen codec and the compression strength. Copied streams keep their source size.
    /// The value is an estimate: real size depends on how much detail the video holds.
    /// </summary>
    public static EstimatedExportSize? EstimateSize(ExportOptions options, MediaProbeInfo probe)
    {
        if (options is null || probe.DurationSeconds is not { } rawDuration || !double.IsFinite(rawDuration) || rawDuration <= 0)
        {
            return null;
        }

        var duration = rawDuration;
        var normalized = options.Normalize();
        if (IsAnimatedImage(normalized.Container))
        {
            return null;
        }

        var decision = DecideEncoding(normalized, probe);

        double videoBits = 0;
        if (probe.HasVideo)
        {
            if (decision.VideoCopy)
            {
                if (probe.VideoBitRate is > 0)
                {
                    videoBits = probe.VideoBitRate.Value * duration;
                }
                else if (probe.FormatSizeBytes is > 0)
                {
                    var audioBytesInSource = probe.HasAudio
                        ? (probe.AudioBitRate is > 0 ? probe.AudioBitRate.Value : 192_000) * duration / 8.0
                        : 0;
                    videoBits = Math.Max(0, probe.FormatSizeBytes.Value - audioBytesInSource) * 8.0;
                }
                else
                {
                    videoBits = EstimateVideoBitRate(decision.VideoEncoder, decision.VideoCrf, probe.VideoWidth, probe.VideoHeight, normalized.FrameRate ?? probe.Fps) * duration;
                }
            }
            else
            {
                var (targetWidth, targetHeight) = TargetDimensions(probe.VideoWidth, probe.VideoHeight, decision.ScaleHeight);
                videoBits = EstimateVideoBitRate(decision.VideoEncoder, decision.VideoCrf, targetWidth, targetHeight, normalized.FrameRate ?? probe.Fps) * duration;
            }
        }

        double audioBits = 0;
        if (probe.HasAudio)
        {
            if (decision.AudioCopy)
            {
                var sourceAudioBits = probe.AudioBitRate is > 0 ? probe.AudioBitRate.Value : 192_000;
                audioBits = sourceAudioBits * duration;
            }
            else if (decision.AudioEncoder == AudioCodecChoice.Flac)
            {
                // Stereo 16-bit lossless lands around 900 kbps.
                audioBits = 900_000 * duration;
            }
            else
            {
                audioBits = decision.AudioKbps * 1000.0 * duration;
            }
        }

        // Small container overhead for indexes and headers.
        const double containerOverhead = 1.01;
        var videoBytes = (long)Math.Round(videoBits * containerOverhead / 8.0);
        var audioBytes = (long)Math.Round(audioBits * containerOverhead / 8.0);
        return new EstimatedExportSize(videoBytes + audioBytes, videoBytes, audioBytes, decision.VideoCopy, decision.AudioCopy, duration);
    }

    public static string FormatEstimatedSize(long bytes)
    {
        if (bytes < 1024)
        {
            return Math.Max(0, bytes).ToString(CultureInfo.InvariantCulture) + " B";
        }

        var kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return kb.ToString("0", CultureInfo.InvariantCulture) + " KB";
        }

        var mb = kb / 1024.0;
        if (mb < 1024)
        {
            return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        return (mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
    }

    private static (int Width, int Height) TargetDimensions(int? width, int? height, int? capHeight)
    {
        var sourceHeight = height is > 0 ? height.Value : 1080;
        var sourceWidth = width is > 0 ? width.Value : (int)Math.Round(sourceHeight * 16.0 / 9.0);
        var targetHeight = capHeight is { } cap && cap > 0 && cap < sourceHeight ? cap : sourceHeight;
        var targetWidth = (int)Math.Round(sourceWidth * (double)targetHeight / sourceHeight);
        targetWidth -= targetWidth % 2;
        targetHeight -= targetHeight % 2;
        return (Math.Max(2, targetWidth), Math.Max(2, targetHeight));
    }

    private static double EstimateVideoBitRate(VideoCodecChoice codec, string crfText, int? width, int? height, double? fps)
    {
        var (targetWidth, targetHeight) = TargetDimensions(width, height, null);
        var frameRate = fps is > 1 and <= 120 ? fps.Value : 30.0;
        var crf = int.TryParse(crfText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCrf) ? parsedCrf : 23;

        // Bits per pixel per frame at the codec's reference CRF. Each 6 CRF steps halve or
        // double the bitrate, which is the usual x264/x265/VP9/AV1 rule of thumb.
        var (referenceCrf, referenceBpp) = codec switch
        {
            VideoCodecChoice.H265 => (28.0, 0.055),
            VideoCodecChoice.Vp9 => (31.0, 0.060),
            VideoCodecChoice.Av1 => (32.0, 0.045),
            _ => (23.0, 0.085)
        };
        var bpp = referenceBpp * Math.Pow(2.0, (referenceCrf - crf) / 6.0);
        return targetWidth * (double)targetHeight * frameRate * bpp;
    }

    private static double? ParseFrameRate(JsonElement stream, string name)
    {
        if (!stream.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = item.GetString() ?? "";
        var slash = text.IndexOf('/');
        if (slash > 0 &&
            double.TryParse(text[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(text[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
            numerator > 0 && denominator > 0 && double.IsFinite(numerator / denominator))
        {
            var fps = numerator / denominator;
            return fps is >= 1 and <= 240 ? fps : null;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain) && plain is >= 1 and <= 240
            ? plain
            : null;
    }

    private static double? ParseStreamBitRate(JsonElement stream)
    {
        if (!stream.TryGetProperty("bit_rate", out var item) || item.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return double.TryParse(item.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 && double.IsFinite(value)
            ? value
            : null;
    }

    private static string VideoCrf(VideoCodecChoice codec, int compression)
    {
        // Higher compression means a higher CRF (more loss, smaller file).
        var crf = codec switch
        {
            VideoCodecChoice.H265 => 20 + (int)Math.Round(0.18 * compression),
            VideoCodecChoice.Vp9 => 24 + (int)Math.Round(0.26 * compression),
            VideoCodecChoice.Av1 => 20 + (int)Math.Round(0.30 * compression),
            _ => 18 + (int)Math.Round(0.18 * compression)
        };
        return crf.ToString(CultureInfo.InvariantCulture);
    }

    private static string AudioBitrateKbps(int compression)
    {
        var kbps = Math.Clamp((int)Math.Round(256 - (1.6 * compression)), 64, 320);
        return kbps.ToString(CultureInfo.InvariantCulture);
    }

    private static bool VideoCodecAutoCopies(string codec, ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => codec is "vp9" or "vp8" or "av1",
        ConversionContainer.Mov => codec is "h264" or "hevc",
        ConversionContainer.Mp4 => codec is "h264" or "hevc" or "av1",
        _ => codec is "h264" or "hevc" or "vp9" or "av1"
    };

    private static bool VideoCodecFitsContainer(string codec, ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => codec is "vp9" or "vp8" or "av1",
        ConversionContainer.Mov => codec is "h264" or "hevc",
        ConversionContainer.Mp4 => codec is "h264" or "hevc" or "av1" or "mpeg4",
        _ => true
    };

    private static bool AudioCodecAutoCopies(string codec, ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => codec is "opus" or "vorbis",
        ConversionContainer.Mp4 or ConversionContainer.Mov => codec is "aac" or "mp3",
        _ => codec is "aac" or "opus" or "mp3" or "flac" or "vorbis"
    };

    private static bool AudioCodecFitsContainer(string codec, ConversionContainer container) => container switch
    {
        ConversionContainer.WebM => codec is "opus" or "vorbis",
        ConversionContainer.Mp4 or ConversionContainer.Mov => codec is "aac" or "mp3",
        _ => true
    };

    /// <param name="beforeReplaceAsync">When the plan replaces the original file, runs after ffmpeg finishes
    /// and before the swap. Return false to cancel the swap and keep the original. The temp file is removed.</param>
    public static async Task RunAsync(
        ConversionPlan plan,
        string ffmpegPath,
        IProgress<ConversionProgress>? progress,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? beforeReplaceAsync = null)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            throw new ConversionException("ffmpeg.exe was not found. Put ffmpeg.exe in the bin folder next to Spektor.exe or set its path in Settings.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = !string.IsNullOrWhiteSpace(plan.WorkingDirectory) && Directory.Exists(plan.WorkingDirectory)
                ? plan.WorkingDirectory
                : Path.GetDirectoryName(ffmpegPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in plan.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        var errorText = new StringBuilder();
        var errorGate = new object();
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            lock (errorGate)
            {
                if (errorText.Length < 16000)
                {
                    errorText.AppendLine(e.Data);
                }
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new ConversionException("ffmpeg.exe could not start. Check its path in Settings.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ConversionException("ffmpeg.exe could not start. Check its path in Settings.", ex);
        }

        JobObjectManager.Shared.Register(process);
        process.BeginErrorReadLine();

        var parser = new ConversionProgressParser(plan.DurationSeconds);
        var outputTask = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    var update = parser.Feed(line);
                    if (update is not null)
                    {
                        progress?.Report(update);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        });

        var moved = false;
        try
        {
            using (cancellationToken.Register(() => TryKill(process)))
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);
                    TryWaitQuietly(process);
                    throw;
                }
            }

            await outputTask.ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (process.ExitCode != 0)
            {
                string errors;
                lock (errorGate)
                {
                    errors = errorText.ToString();
                }

                throw new ConversionException("ffmpeg could not convert this file. " + ShortenError(errors, 420));
            }

            if (!File.Exists(plan.TempOutputPath) || new FileInfo(plan.TempOutputPath).Length == 0)
            {
                throw new ConversionException("ffmpeg finished but wrote no output file.");
            }

            if (plan.ReplaceOutput)
            {
                if (beforeReplaceAsync is not null)
                {
                    // The encode is finished, so the editor session and playback survive a failed or cancelled encode.
                    bool proceed;
                    try
                    {
                        proceed = await beforeReplaceAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException)
                    {
                        throw new ConversionException("Playback could not be stopped for the replace: " + ex.Message, ex);
                    }

                    if (!proceed)
                    {
                        throw new OperationCanceledException("Replace original was cancelled. No file was changed.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                var target = plan.ReplaceTargetPath ?? plan.OutputPath;
                ReplaceOriginalFile(plan.TempOutputPath, target);
                moved = true;
            }
            else
            {
                try
                {
                    File.Move(plan.TempOutputPath, plan.OutputPath, overwrite: false);
                    moved = true;
                }
                catch (IOException ex) when (File.Exists(plan.OutputPath))
                {
                    throw new ConversionException("The output file already exists. Nothing was overwritten.", ex);
                }
            }

            progress?.Report(new ConversionProgress(
                1,
                plan.DurationSeconds is { } duration ? TimeSpan.FromSeconds(duration) : null,
                parser.Speed,
                Completed: true));
        }
        finally
        {
            if (!moved)
            {
                TryDeleteFile(plan.TempOutputPath);
            }

            foreach (var cleanupPath in plan.CleanupPaths)
            {
                TryDeleteFile(cleanupPath);
            }
        }
    }

    /// <summary>Swaps the finished temp file over the original file. The temp file is in the same folder.</summary>
    private static void ReplaceOriginalFile(string tempPath, string targetPath)
    {
        try
        {
            if (File.Exists(targetPath))
            {
                File.Replace(tempPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(tempPath))
            {
                throw new ConversionException("The original file could not be replaced. " + ex.Message, ex);
            }

            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                throw new ConversionException("The original file could not be replaced. It may be in use by playback or another app, or it may be read-only. Stop playback and try again. " + moveEx.Message, moveEx);
            }
        }
    }

    public static string NormalizeCodec(string? codec)
    {
        var value = (codec ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            "avc1" or "avc" or "h264" or "x264" => "h264",
            "hev1" or "hvc1" or "hevc" or "h265" or "x265" => "hevc",
            "vp09" or "vp9" => "vp9",
            "vp08" or "vp8" => "vp8",
            "av01" or "av1" => "av1",
            "mp4v" or "mpeg4" or "xvid" or "divx" => "mpeg4",
            "mp4a" or "aac" => "aac",
            "mp3" => "mp3",
            "flac" => "flac",
            "vorbis" => "vorbis",
            "opus" => "opus",
            _ => value
        };
    }

    private static string ShortenError(string? text, int maxLength)
    {
        var lines = (text ?? "")
            .Replace("\r", "", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0)
            .ToArray();
        var message = lines.Length == 0 ? "" : string.Join(" ", lines.TakeLast(4));
        if (message.Length == 0)
        {
            return "ffmpeg reported an error.";
        }

        return message.Length <= maxLength ? message : message[..(maxLength - 1)] + "…";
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
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static void TryWaitQuietly(Process process)
    {
        try
        {
            process.WaitForExit(1500);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
