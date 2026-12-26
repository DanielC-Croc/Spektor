using System.Globalization;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Builds the open-source filter chains for a layer's sound: speed (tempo), pitch (semitones) and a basic filter.
/// The same ffmpeg filters run in mpv (lavfi) for the live preview and in ffmpeg for clip exports.
/// </summary>
public static class LayerAudioFx
{
    public const double MinSpeed = 0.5;
    public const double MaxSpeed = 2.0;
    public const double MinPitchSemitones = -12;
    public const double MaxPitchSemitones = 12;
    public const int DefaultSampleRate = 48000;

    public static double ClampSpeed(double speed) =>
        double.IsFinite(speed) ? Math.Round(Math.Clamp(speed, MinSpeed, MaxSpeed), 2) : 1.0;

    public static double ClampPitch(double semitones) =>
        double.IsFinite(semitones) ? Math.Round(Math.Clamp(semitones, MinPitchSemitones, MaxPitchSemitones), 1) : 0;

    public static LayerAudioFilter ParseFilter(string? value)
    {
        var cleaned = (value ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "");
        return cleaned switch
        {
            "bassboost" or "bass" => LayerAudioFilter.BassBoost,
            "voice" or "voiceclarity" => LayerAudioFilter.Voice,
            "trebleboost" or "treble" => LayerAudioFilter.TrebleBoost,
            "lowpass" => LayerAudioFilter.LowPass,
            "highpass" => LayerAudioFilter.HighPass,
            "normalize" or "normalizeloudness" or "loudness" => LayerAudioFilter.Normalize,
            _ => LayerAudioFilter.Off
        };
    }

    public static string FilterLabel(LayerAudioFilter filter) => filter switch
    {
        LayerAudioFilter.BassBoost => "Bass boost",
        LayerAudioFilter.Voice => "Voice clarity",
        LayerAudioFilter.TrebleBoost => "Treble boost",
        LayerAudioFilter.LowPass => "Low pass",
        LayerAudioFilter.HighPass => "High pass",
        LayerAudioFilter.Normalize => "Normalize loudness",
        _ => "Off"
    };

    public static bool HasEffects(EditorLayer layer) =>
        Math.Abs(layer.AudioSpeed - 1.0) > 0.0001 || Math.Abs(layer.AudioPitchSemitones) > 0.0001 || layer.AudioFilter != LayerAudioFilter.Off;

    /// <summary>True when the layer audio chain changes the sound and therefore must be re-encoded on export.</summary>
    public static bool HasAudioEffects(EditorLayer layer) => HasEffects(layer);

    private static string FilterPreset(LayerAudioFilter filter) => filter switch
    {
        LayerAudioFilter.BassBoost => "bass=g=6",
        LayerAudioFilter.Voice => "highpass=f=120,equalizer=f=2500:t=q:w=1.5:g=3",
        LayerAudioFilter.TrebleBoost => "treble=g=6",
        LayerAudioFilter.LowPass => "lowpass=f=1200",
        LayerAudioFilter.HighPass => "highpass=f=300",
        LayerAudioFilter.Normalize => "dynaudnorm=f=200:g=15:p=0.9:m=10",
        _ => ""
    };

    /// <summary>
    /// Chain of ffmpeg audio filters for pitch and the basic filter (no speed). Shared by preview and export.
    /// </summary>
    public static string BuildPitchAndFilter(double pitchSemitones, LayerAudioFilter filter, int sampleRate = DefaultSampleRate)
    {
        var parts = new List<string>();
        var pitch = ClampPitch(pitchSemitones);
        if (Math.Abs(pitch) > 0.0001)
        {
            // Change the sample rate to shift pitch, then restore the original rate and tempo.
            var factor = Math.Pow(2.0, pitch / 12.0);
            var shiftedRate = Math.Round(sampleRate * factor);
            parts.Add("asetrate=" + shiftedRate.ToString("0", CultureInfo.InvariantCulture));
            parts.Add("aresample=" + sampleRate.ToString(CultureInfo.InvariantCulture));
            parts.Add("atempo=" + (1.0 / factor).ToString("0.######", CultureInfo.InvariantCulture));
        }

        var preset = FilterPreset(filter);
        if (preset.Length > 0)
        {
            parts.Add(preset);
        }

        return string.Join(",", parts);
    }

    /// <summary>
    /// Full ffmpeg audio filter chain for exports: pitch, speed (atempo) and filter preset, then a limiter.
    /// Empty when the layer sound is unchanged.
    /// </summary>
    public static string BuildFfmpeg(double speed, double pitchSemitones, LayerAudioFilter filter, int sampleRate = DefaultSampleRate)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(BuildPitchAndFilter(pitchSemitones, filter, sampleRate)))
        {
            parts.Add(BuildPitchAndFilter(pitchSemitones, filter, sampleRate));
        }

        var clampedSpeed = ClampSpeed(speed);
        if (Math.Abs(clampedSpeed - 1.0) > 0.0001)
        {
            parts.Add("atempo=" + clampedSpeed.ToString("0.###", CultureInfo.InvariantCulture));
        }

        if (parts.Count == 0)
        {
            return "";
        }

        parts.Add("alimiter=limit=0.95");
        return string.Join(",", parts);
    }

    /// <summary>
    /// The value for mpv's `af` property. Speed runs through mpv's own `speed` property (audio pitch correction),
    /// so this chain holds only the pitch shift and the filter preset.
    /// </summary>
    public static string BuildMpvAf(double pitchSemitones, LayerAudioFilter filter, int sampleRate = DefaultSampleRate)
    {
        var chain = BuildPitchAndFilter(pitchSemitones, filter, sampleRate);
        if (chain.Length == 0)
        {
            return "";
        }

        // The limiter keeps boosted filters from clipping in the preview.
        return "lavfi=[" + chain + ",alimiter=limit=0.95]";
    }

    /// <summary>Source second that matches a timeline second for a layer with a playback speed.</summary>
    public static double SourceSecondsAt(EditorLayer layer, double timelineSeconds)
    {
        var speed = ClampSpeed(layer.AudioSpeed);
        return layer.SourceInSeconds + (timelineSeconds - layer.StartSeconds) * speed;
    }

    /// <summary>How many source seconds a timeline overlap needs when the layer plays at its speed.</summary>
    public static double SourceSpanSeconds(EditorLayer layer, double timelineSeconds)
    {
        var speed = ClampSpeed(layer.AudioSpeed);
        return Math.Max(0, timelineSeconds) * speed;
    }
}
