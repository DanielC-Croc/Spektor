using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Pure rules for which timeline layers take part in a clip export.</summary>
public static class ClipLayerComposer
{
    public const double MinOverlapSeconds = 0.0005;

    /// <summary>True when a layer changes the exported clip picture or sound.</summary>
    public static bool IsEffective(EditorLayer? layer, bool sourceHasVideo)
    {
        if (layer is null || layer.EndSeconds <= layer.StartSeconds + MinOverlapSeconds)
        {
            return false;
        }

        return layer.Kind switch
        {
            LayerKind.Video => sourceHasVideo &&
                               ((!layer.Hidden && layer.SourceHasVideo && !string.IsNullOrWhiteSpace(layer.SourcePath)) ||
                                (!layer.Muted && layer.SourceHasAudio && layer.Volume > 0 && !string.IsNullOrWhiteSpace(layer.SourcePath))),
            LayerKind.Audio => !layer.Muted && layer.SourceHasAudio && layer.Volume > 0 && !string.IsNullOrWhiteSpace(layer.SourcePath),
            LayerKind.Text => sourceHasVideo && !layer.Hidden && !string.IsNullOrWhiteSpace(layer.Text),
            _ => false
        };
    }

    /// <summary>Effective layers that overlap the clip [clipStart, clipEnd], in draw order (bottom to top).</summary>
    public static List<EditorLayer> ActiveLayers(IEnumerable<EditorLayer>? layers, double clipStart, double clipEnd, bool sourceHasVideo)
    {
        var active = new List<EditorLayer>();
        if (layers is null || clipEnd <= clipStart)
        {
            return active;
        }

        foreach (var layer in layers)
        {
            if (layer is null || !IsEffective(layer, sourceHasVideo))
            {
                continue;
            }

            var overlap = Math.Min(layer.EndSeconds, clipEnd) - Math.Max(layer.StartSeconds, clipStart);
            if (overlap > MinOverlapSeconds)
            {
                active.Add(layer);
            }
        }

        return active;
    }

    public static bool ClipHasLayers(IReadOnlyList<EditorLayer>? layers, double clipStart, double clipEnd, bool sourceHasVideo) =>
        ActiveLayers(layers, clipStart, clipEnd, sourceHasVideo).Count > 0;

    /// <summary>Text layers that are visible at a timeline time, in draw order.</summary>
    public static List<EditorLayer> TextLayersAt(IReadOnlyList<EditorLayer>? layers, double timeSeconds)
    {
        var visible = new List<EditorLayer>();
        if (layers is null)
        {
            return visible;
        }

        foreach (var layer in layers)
        {
            if (layer.Kind == LayerKind.Text && !layer.Hidden && !string.IsNullOrWhiteSpace(layer.Text) &&
                timeSeconds >= layer.StartSeconds - 1e-6 && timeSeconds <= layer.EndSeconds + 1e-6)
            {
                visible.Add(layer);
            }
        }

        return visible;
    }
}

public static partial class VideoConverter
{
    public const string LayersNotice = "Layers are composited into the clip, so the video and layered audio are re-encoded.";

    /// <summary>Legacy preset font size in pixels on the export canvas (text layers without a pixel size).</summary>
    public static int TextFontPixels(TextSizeOption size, int canvasHeight)
    {
        var fraction = size switch
        {
            TextSizeOption.Small => 0.05,
            TextSizeOption.Medium => 0.075,
            _ => 0.11
        };
        return Math.Max(12, (int)Math.Round(Math.Max(2, canvasHeight) * fraction));
    }

    /// <summary>Size and position of a picture-in-picture video layer inside an output canvas of W x H pixels.</summary>
    public static (int X, int Y, int Width, int Height) PipRect(int canvasWidth, int canvasHeight, int layerWidth, int layerHeight, PipCorner corner, int widthPercent)
    {
        var w = Math.Max(2, canvasWidth & ~1);
        var h = Math.Max(2, canvasHeight & ~1);
        var pct = Math.Clamp(widthPercent, 20, 45);
        var pipW = EvenRound(w * pct / 100.0);
        pipW = Math.Clamp(pipW, 16, Math.Max(16, w));
        var aspect = layerWidth > 0 && layerHeight > 0 ? (double)layerHeight / layerWidth : 9.0 / 16.0;
        var pipH = EvenRound(pipW * aspect);
        pipH = Math.Clamp(pipH, 16, Math.Max(16, h));
        var margin = Math.Max(4, (int)Math.Round(w * 0.03));
        var (x, y) = corner switch
        {
            PipCorner.TopLeft => (margin, margin),
            PipCorner.TopRight => (w - margin - pipW, margin),
            PipCorner.BottomLeft => (margin, h - margin - pipH),
            PipCorner.Center => ((w - pipW) / 2, (h - pipH) / 2),
            _ => (w - margin - pipW, h - margin - pipH)
        };
        return (Math.Max(0, x), Math.Max(0, y), pipW, pipH);
    }

    private static int EvenRound(double value) => Math.Max(2, 2 * (int)Math.Round(value / 2.0, MidpointRounding.AwayFromZero));

    private static ConversionPlan CreateComposedClipPlan(
        ClipExportOptions options,
        MediaProbeInfo probe,
        ClipDecision decision,
        IReadOnlyList<EditorLayer> activeLayers,
        string sourcePath,
        string folder,
        ConversionContainerOption container,
        int number,
        string outputPath,
        string tempPath,
        bool replaceOutput = false)
    {
        var baseOptions = decision.Base;
        var start = decision.StartSeconds;
        var clipDuration = decision.DurationSeconds;
        var layerStart = options.TimelineStartSeconds ?? start;
        var layerEnd = layerStart + clipDuration;
        var hasVideo = probe.HasVideo;
        var canvasW = Math.Max(2, decision.OutputWidth > 0 ? decision.OutputWidth : probe.VideoWidth ?? 0);
        var canvasH = Math.Max(2, decision.OutputHeight > 0 ? decision.OutputHeight : probe.VideoHeight ?? 0);
        var cleanup = new List<string>();

        try
        {
            var args = new List<string>
            {
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-progress", "pipe:1",
                "-nostats",
                "-n",
                "-ss", FormatSeconds(start),
                "-t", FormatSeconds(clipDuration),
                "-i", sourcePath
            };

            var nextInput = 1;
            var graph = new List<string>();
            var labelCounter = 0;
            string? videoLabel = null;
            if (hasVideo)
            {
                if (decision.Filter?.FilterComplex is { Length: > 0 } complex)
                {
                    var idx = complex.LastIndexOf("[outv]", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        graph.Add(complex[..idx] + "[vbase0]");
                        videoLabel = "[vbase0]";
                    }
                    else
                    {
                        graph.Add(complex);
                        videoLabel = "[outv]";
                    }
                }
                else if (!string.IsNullOrWhiteSpace(decision.Filter?.Vf))
                {
                    graph.Add("[0:v]" + decision.Filter!.Vf + "[vbase0]");
                    videoLabel = "[vbase0]";
                }
                else
                {
                    videoLabel = "[0:v]";
                }
            }

            var audioPieces = new List<(int InputIndex, double To, double Volume, double Speed, double Pitch, LayerAudioFilter Filter)>();
            var composedCount = 0;

            foreach (var layer in activeLayers)
            {
                var overlapStart = Math.Max(layer.StartSeconds, layerStart);
                var overlapEnd = Math.Min(layer.EndSeconds, layerEnd);
                var overlap = overlapEnd - overlapStart;
                if (overlap <= ClipLayerComposer.MinOverlapSeconds)
                {
                    continue;
                }

                var to = Round3(overlapStart - layerStart);
                var duration = Round3(overlap);
                var speed = LayerAudioFx.ClampSpeed(layer.AudioSpeed);
                var sourceTime = Math.Max(0, Round3(LayerAudioFx.SourceSecondsAt(layer, overlapStart)));

                if (layer.Kind == LayerKind.Text)
                {
                    if (!hasVideo || layer.Hidden || string.IsNullOrWhiteSpace(layer.Text))
                    {
                        continue;
                    }

                    var textFileName = "spektor_text_" + Guid.NewGuid().ToString("N") + ".txt";
                    var textFilePath = Path.Combine(folder, textFileName);
                    File.WriteAllText(textFilePath, layer.Text ?? "", new UTF8Encoding(false));
                    cleanup.Add(textFilePath);
                    composedCount++;

                    var fontOption = BuildFontOption(layer.TextFont, layer.TextBold);
                    var color = "0x" + LayerTextColors.Hex(layer.TextColor);
                    var sourceWidth = Math.Max(2, probe.VideoWidth ?? canvasW);
                    var sourceHeight = Math.Max(2, probe.VideoHeight ?? canvasH);
                    var scaleX = canvasW / (double)sourceWidth;
                    var scaleY = canvasH / (double)sourceHeight;
                    int fontSize;
                    string xExpr;
                    string yExpr;
                    string boxOptions;
                    if (layer.TextX >= 0 && layer.TextY >= 0)
                    {
                        // Pixel-precise text: x/y and size are kept in source-video pixels.
                        var sourcePixelSize = TextFonts.PixelSize(layer, sourceHeight);
                        fontSize = Math.Max(8, (int)Math.Round(sourcePixelSize * scaleY));
                        xExpr = ((int)Math.Round(layer.TextX * scaleX)).ToString(CultureInfo.InvariantCulture);
                        yExpr = ((int)Math.Round(layer.TextY * scaleY)).ToString(CultureInfo.InvariantCulture);
                        var border = Math.Max(2, (int)Math.Round(fontSize * 0.28));
                        var opacity = Math.Clamp(layer.TextBackgroundOpacity, 0, 100) / 100.0;
                        boxOptions = opacity <= 0.001
                            ? "box=0"
                            : $"box=1:boxcolor=0x{LayerTextColors.Hex(layer.TextBackgroundColor)}@{opacity.ToString("0.##", CultureInfo.InvariantCulture)}:boxborderw={border.ToString(CultureInfo.InvariantCulture)}";
                    }
                    else
                    {
                        // Legacy auto placement from old projects.
                        fontSize = layer.TextPixelSize > 0
                            ? Math.Max(8, (int)Math.Round(layer.TextPixelSize * scaleY))
                            : TextFontPixels(layer.TextSize, canvasH);
                        xExpr = "(w-text_w)/2";
                        yExpr = layer.TextPlacement switch
                        {
                            TextPlacement.Top => "h*0.07",
                            TextPlacement.Center => "(h-text_h)/2",
                            _ => "h*0.93-text_h"
                        };
                        boxOptions = "box=1:boxcolor=black@0.35:boxborderw=10";
                    }

                    var enable = $"enable='between(t,{FormatSeconds(to)},{FormatSeconds(to + duration)})'";
                    var filter = $"drawtext={fontOption}textfile='{textFileName}':fontsize={fontSize.ToString(CultureInfo.InvariantCulture)}:fontcolor={color}" +
                                 $":shadowcolor=black@0.6:shadowx=2:shadowy=2:{boxOptions}:expansion=none:x={xExpr}:y={yExpr}:{enable}";
                    var nextLabel = $"[v{++labelCounter}]";
                    graph.Add($"{videoLabel}{filter}{nextLabel}");
                    videoLabel = nextLabel;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(layer.SourcePath) || !File.Exists(layer.SourcePath))
                {
                    continue;
                }

                var wantsVideo = layer.Kind == LayerKind.Video && hasVideo && layer.SourceHasVideo && !layer.Hidden;
                var wantsAudio = layer.SourceHasAudio && !layer.Muted && layer.Volume > 0;
                if (!wantsVideo && !wantsAudio)
                {
                    continue;
                }

                composedCount++;

                // Faster layers consume more source seconds over the same timeline span.
                var inputSpan = duration * speed;
                if (layer.SourceDurationSeconds > 0)
                {
                    var remaining = Math.Max(0, layer.SourceDurationSeconds - sourceTime);
                    inputSpan = Math.Min(inputSpan, remaining);
                }

                args.Add("-ss");
                args.Add(FormatSeconds(sourceTime));
                args.Add("-t");
                args.Add(FormatSeconds(Math.Max(0.01, inputSpan)));
                args.Add("-i");
                args.Add(layer.SourcePath);
                var inputIndex = nextInput++;

                if (wantsVideo)
                {
                    var rect = PipRect(canvasW, canvasH, layer.SourceWidth, layer.SourceHeight, layer.PipCorner, layer.PipWidthPercent);
                    var timeExpr = Math.Abs(speed - 1.0) > 0.0001
                        ? $"(PTS-STARTPTS)/{speed.ToString("0.###", CultureInfo.InvariantCulture)}+{FormatSeconds(to)}/TB"
                        : $"PTS-STARTPTS+{FormatSeconds(to)}/TB";
                    graph.Add($"[{inputIndex}:v]scale={rect.Width.ToString(CultureInfo.InvariantCulture)}:{rect.Height.ToString(CultureInfo.InvariantCulture)}:flags=lanczos,setsar=1,setpts={timeExpr}[ov{inputIndex}]");
                    var nextLabel = $"[v{++labelCounter}]";
                    var enable = $"enable='between(t,{FormatSeconds(to)},{FormatSeconds(to + duration)})'";
                    graph.Add($"{videoLabel}[ov{inputIndex}]overlay={rect.X.ToString(CultureInfo.InvariantCulture)}:{rect.Y.ToString(CultureInfo.InvariantCulture)}:{enable}:eof_action=pass{nextLabel}");
                    videoLabel = nextLabel;
                }

                if (wantsAudio)
                {
                    audioPieces.Add((inputIndex, to, layer.Volume, speed, LayerAudioFx.ClampPitch(layer.AudioPitchSemitones), layer.AudioFilter));
                }
            }

            // Finish the video chain with one clean pixel format for the encoder.
            var hasVideoGraph = false;
            if (hasVideo)
            {
                if (graph.Count > 0)
                {
                    graph.Add($"{videoLabel}format=yuv420p[vout]");
                    hasVideoGraph = true;
                }
            }

            // Audio: either the normal clip rules or a mix of the main audio and layer audio.
            var audioEncoder = baseOptions.AudioCodec is AudioCodecChoice.Auto or AudioCodecChoice.Copy
                ? ExportOptions.DefaultAudioEncoder(baseOptions.Container)
                : baseOptions.AudioCodec;
            var audioMixed = audioPieces.Count > 0;
            var audioCopy = !audioMixed && decision.AudioCopy;

            if (audioMixed)
            {
                var labels = new List<string>();
                if (probe.HasAudio)
                {
                    graph.Add("[0:a]aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo[amain]");
                    labels.Add("[amain]");
                }

                var pieceIndex = 0;
                foreach (var piece in audioPieces)
                {
                    var gain = (piece.Volume / 100.0).ToString("0.###", CultureInfo.InvariantCulture);
                    var delayMs = (int)Math.Round(piece.To * 1000.0);
                    var label = $"[ald{pieceIndex++}]";
                    var layerFx = LayerAudioFx.BuildFfmpeg(piece.Speed, piece.Pitch, piece.Filter);
                    var fxPrefix = layerFx.Length > 0 ? layerFx + "," : "";
                    graph.Add($"[{piece.InputIndex}:a]aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo,{fxPrefix}volume={gain},adelay={delayMs.ToString(CultureInfo.InvariantCulture)}:all=1{label}");
                    labels.Add(label);
                }

                if (labels.Count == 1)
                {
                    graph.Add($"{labels[0]}alimiter=limit=0.95[aout]");
                }
                else
                {
                    graph.Add($"{string.Concat(labels)}amix=inputs={labels.Count.ToString(CultureInfo.InvariantCulture)}:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.95[aout]");
                }
            }

            if (graph.Count > 0)
            {
                args.Add("-filter_complex");
                args.Add(string.Join(";", graph));
            }

            if (hasVideo)
            {
                args.Add("-map");
                args.Add(hasVideoGraph ? "[vout]" : "0:" + (probe.VideoStreamIndex ?? 0).ToString(CultureInfo.InvariantCulture));
            }

            if (probe.HasAudio || audioMixed)
            {
                args.Add("-map");
                args.Add(audioMixed ? "[aout]" : "0:" + (probe.AudioStreamIndex ?? 0).ToString(CultureInfo.InvariantCulture));
            }

            args.Add("-sn");
            args.Add("-dn");
            args.Add("-map_metadata");
            args.Add("0");
            args.Add("-t");
            args.Add(FormatSeconds(clipDuration));

            if (hasVideo)
            {
                var encoder = decision.VideoEncoder == VideoCodecChoice.Copy
                    ? ExportOptions.DefaultVideoEncoder(baseOptions.Container)
                    : decision.VideoEncoder;
                AppendVideoEncoderArguments(args, encoder, decision.VideoCrf, baseOptions.Container);
            }

            if (probe.HasAudio || audioMixed)
            {
                if (audioCopy)
                {
                    args.Add("-c:a");
                    args.Add("copy");
                }
                else
                {
                    AppendAudioEncoderArguments(args, audioEncoder, decision.AudioKbps.ToString(CultureInfo.InvariantCulture));
                }
            }

            AppendFrameRateOutputArguments(args, baseOptions, hasVideo);

            if (baseOptions.Container is ConversionContainer.Mp4 or ConversionContainer.Mov)
            {
                args.Add("-movflags");
                args.Add("+faststart");
            }

            args.Add("-f");
            args.Add(container.Muxer);
            args.Add(tempPath);

            var videoReencodedFromCopy = baseOptions.VideoCodec == VideoCodecChoice.Copy && decision.VideoCopy;
            return new ConversionPlan
            {
                Container = container,
                Options = baseOptions,
                InputPath = sourcePath,
                OutputPath = outputPath,
                TempOutputPath = tempPath,
                Arguments = args,
                VideoCopied = false,
                AudioCopied = audioCopy,
                AudioMixed = audioMixed,
                VideoScaled = decision.Scaled,
                DurationSeconds = clipDuration,
                IsClip = true,
                CopyFallback = decision.CopyFallback || videoReencodedFromCopy,
                ClipNumber = number,
                TrimStartSeconds = start,
                TrimDurationSeconds = clipDuration,
                OutputWidth = canvasW,
                OutputHeight = canvasH,
                Crop = decision.Crop,
                Cropped = decision.Cropped,
                HasVideo = probe.HasVideo,
                HasAudio = probe.HasAudio || audioMixed,
                ComposedLayerCount = composedCount,
                ReplaceOutput = replaceOutput,
                ReplaceTargetPath = replaceOutput ? sourcePath : null,
                WorkingDirectory = folder,
                CleanupPaths = cleanup
            };
        }
        catch
        {
            foreach (var path in cleanup)
            {
                TryDeleteFile(path);
            }

            throw;
        }
    }

    private static string BuildFontOption(string? family, bool bold)
    {
        var full = TextFonts.ResolveFile(family, bold);
        if (!string.IsNullOrEmpty(full) && File.Exists(full))
        {
            // Escape the real font path so Windows installed on another drive still works.
            var escaped = full.Replace('\\', '/').Replace(":", "\\:");
            return $"fontfile='{escaped}':";
        }

        return "";
    }

    private static double Round3(double seconds) => Math.Round(seconds, 3, MidpointRounding.AwayFromZero);
}
