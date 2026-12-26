using System.Globalization;

namespace Spektor.Models
{
    /// <summary>Live playback EQ presets. Exports are never changed by these.</summary>
    public enum AudioEqPreset
    {
        Off,
        BassBoost,
        Voice,
        TrebleBoost
    }
}

namespace Spektor.Services
{
    using Spektor.Models;

    /// <summary>Builds the mpv `af` chain for the EQ presets and loudness normalization.</summary>
    public static class AudioFilters
    {
        public const int VolumeMax = 300;

        private static readonly int[] BandHz = { 80, 250, 1000, 4000, 12000 };

        private static readonly int[] BassBoostGains = { 6, 3, 0, 0, 0 };
        private static readonly int[] VoiceGains = { -4, -2, 3, 4, 1 };
        private static readonly int[] TrebleBoostGains = { 0, 0, 0, 3, 6 };

        private const string NormalizeFilter = "dynaudnorm=f=200:g=15:p=0.9:m=10";
        private const string LimiterFilter = "alimiter=limit=0.95";

        public static AudioEqPreset ParsePreset(string? value)
        {
            var cleaned = (value ?? "").Trim().ToLowerInvariant();
            return cleaned switch
            {
                "bassboost" or "bass boost" or "bass" => AudioEqPreset.BassBoost,
                "voice" => AudioEqPreset.Voice,
                "trebleboost" or "treble boost" or "treble" => AudioEqPreset.TrebleBoost,
                "off" or "flat" or "flat (off)" or "none" or "0" => AudioEqPreset.Off,
                "1" => AudioEqPreset.BassBoost,
                "2" => AudioEqPreset.Voice,
                "3" => AudioEqPreset.TrebleBoost,
                _ => AudioEqPreset.Off
            };
        }

        public static string PresetToSetting(AudioEqPreset preset) => preset switch
        {
            AudioEqPreset.BassBoost => "BassBoost",
            AudioEqPreset.Voice => "Voice",
            AudioEqPreset.TrebleBoost => "TrebleBoost",
            _ => "Off"
        };

        public static string PresetLabel(AudioEqPreset preset) => preset switch
        {
            AudioEqPreset.BassBoost => "Bass boost",
            AudioEqPreset.Voice => "Voice",
            AudioEqPreset.TrebleBoost => "Treble boost",
            _ => "Flat (off)"
        };

        /// <summary>
        /// The value for mpv's `af` property: an empty string when every effect is off, otherwise
        /// `lavfi=[equalizer=...,dynaudnorm=...,alimiter=limit=0.95]`.
        /// </summary>
        public static string BuildChain(AudioEqPreset preset, bool normalize)
        {
            var gains = preset switch
            {
                AudioEqPreset.BassBoost => BassBoostGains,
                AudioEqPreset.Voice => VoiceGains,
                AudioEqPreset.TrebleBoost => TrebleBoostGains,
                _ => null
            };

            var parts = new List<string>();
            if (gains is not null)
            {
                for (var i = 0; i < BandHz.Length && i < gains.Length; i++)
                {
                    if (gains[i] == 0)
                    {
                        continue;
                    }

                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"equalizer=f={BandHz[i]}:t=o:w=2:g={gains[i]}"));
                }
            }

            if (normalize)
            {
                parts.Add(NormalizeFilter);
            }

            if (parts.Count == 0)
            {
                return "";
            }

            parts.Add(LimiterFilter);
            return "lavfi=[" + string.Join(",", parts) + "]";
        }
    }
}
