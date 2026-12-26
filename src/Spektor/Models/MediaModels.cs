using System.Globalization;
using System.Text.RegularExpressions;

namespace Spektor.Models;

public enum VideoQuality
{
    Best,
    P1080,
    P720,
    P480,
    AudioOnly
}

public static class VideoQualityExtensions
{
    public static string Label(this VideoQuality quality) => quality switch
    {
        VideoQuality.P1080 => "1080p",
        VideoQuality.P720 => "720p",
        VideoQuality.P480 => "480p",
        VideoQuality.AudioOnly => "Audio Only",
        _ => "Best"
    };

    public static int? TargetHeight(this VideoQuality quality) => quality switch
    {
        VideoQuality.P1080 => 1080,
        VideoQuality.P720 => 720,
        VideoQuality.P480 => 480,
        _ => null
    };

    public static VideoQuality FromTargetHeight(int? maxHeight) => maxHeight switch
    {
        1080 => VideoQuality.P1080,
        720 => VideoQuality.P720,
        480 => VideoQuality.P480,
        _ => VideoQuality.Best
    };

    public static VideoQuality Parse(string? label) => label?.Trim().ToLowerInvariant() switch
    {
        "1080p" => VideoQuality.P1080,
        "720p" => VideoQuality.P720,
        "480p" => VideoQuality.P480,
        "audio only" or "audio-only" or "audio" => VideoQuality.AudioOnly,
        _ => VideoQuality.Best
    };

    public static string NormalizeMaxResolution(string? label)
    {
        var q = Parse(label);
        return q == VideoQuality.AudioOnly ? "Best" : q.Label();
    }

    /// <summary>A single-stream selector for yt-dlp when piping media to mpv's stdin.</summary>
    public static string PipeFormatSelector(this VideoQuality quality)
    {
        var cap = quality.TargetHeight();
        if (quality == VideoQuality.AudioOnly)
        {
            return "bestaudio/best";
        }

        return cap is null
            ? "best[height<=2160]/best"
            : $"best[height<={cap}]/best";
    }
}

public sealed record QualityOption(VideoQuality Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One time range of the timeline that is held in the RAM cache, in seconds.</summary>
public readonly record struct BufferRange(double Start, double End);

/// <summary>Per-stream HTTP request headers. Call <see cref="Sanitized"/> before any network or IPC use.</summary>
public sealed record PlaybackHeaders(string? Referer, string? UserAgent)
{
    public static readonly PlaybackHeaders Empty = new(null, null);

    public bool HasAny => !string.IsNullOrEmpty(Referer) || !string.IsNullOrEmpty(UserAgent);

    public PlaybackHeaders Sanitized() => new(HeaderSanitizer.Clean(Referer), HeaderSanitizer.Clean(UserAgent));
}

public static class HeaderSanitizer
{
    /// <summary>Removes CR, LF, NUL and outer whitespace. Returns null for an empty value.</summary>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var cleaned = value.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace("\0", "", StringComparison.Ordinal)
            .Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    public static string CleanOrEmpty(string? value) => Clean(value) ?? "";
}

public enum HeaderField
{
    Referer,
    UserAgent
}

public sealed record HeaderParseResult(string? Referer, string? UserAgent, bool IsHeaderSnippet, bool HadMultipleLines)
{
    public bool FoundAny => Referer is not null || UserAgent is not null;
}

/// <summary>
/// Reads raw "Referer: …" / "User-Agent: …" lines, or cURL-style -H / --header / -e / -A arguments.
/// Values are always passed through <see cref="HeaderSanitizer.Clean"/>.
/// </summary>
public static partial class HeaderParser
{
    [GeneratedRegex(@"(?:^|\s)(?:-H|--header)\s+(?:""(?<v>(?:\\.|[^""])*)""|'(?<v>[^']*)'|(?<v>[^\s]+))", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CurlHeaderArgument();

    [GeneratedRegex(@"(?:^|\s)(?:-e|--referer)\s+(?:""(?<v>(?:\\.|[^""])*)""|'(?<v>[^']*)'|(?<v>[^\s]+))", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CurlRefererArgument();

    [GeneratedRegex(@"(?:^|\s)(?:-A|--user-agent)\s+(?:""(?<v>(?:\\.|[^""])*)""|'(?<v>[^']*)'|(?<v>[^\s]+))", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CurlUserAgentArgument();

    [GeneratedRegex(@"^\s*(?<name>Referer|User-Agent)\s*:\s*(?<value>.*?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainHeaderLine();

    [GeneratedRegex(@"(?:^|\s)(?:-H|--header|-e|--referer|-A|--user-agent)(?:\s|$)|^\s*curl(?:\.exe)?\s", RegexOptions.IgnoreCase)]
    private static partial Regex CurlLike();

    public static HeaderParseResult ParsePasted(string? text, HeaderField targetField)
    {
        var raw = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var hadMultipleLines = raw.Contains('\n');
        if (raw.Trim().Length == 0)
        {
            return new HeaderParseResult(null, null, false, hadMultipleLines);
        }

        string? referer = null;
        string? userAgent = null;
        var snippet = false;

        // 1. cURL header arguments (-H / --header), including several on one line.
        foreach (Match match in CurlHeaderArgument().Matches(raw))
        {
            snippet = true;
            var header = UnescapeCurlValue(match.Groups["v"].Value);
            var colon = header.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = header[..colon].Trim();
            var value = header[(colon + 1)..];
            if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
            {
                referer = HeaderSanitizer.Clean(value) ?? referer;
            }
            else if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                userAgent = HeaderSanitizer.Clean(value) ?? userAgent;
            }
        }

        // 2. Shorthand cURL arguments.
        foreach (Match match in CurlRefererArgument().Matches(raw))
        {
            snippet = true;
            var value = HeaderSanitizer.Clean(UnescapeCurlValue(match.Groups["v"].Value));
            if (value is not null)
            {
                referer = value;
            }
        }

        foreach (Match match in CurlUserAgentArgument().Matches(raw))
        {
            snippet = true;
            var value = HeaderSanitizer.Clean(UnescapeCurlValue(match.Groups["v"].Value));
            if (value is not null)
            {
                userAgent = value;
            }
        }

        // 3. Plain header lines, one per line.
        if (referer is null || userAgent is null)
        {
            foreach (var rawLine in raw.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.EndsWith('\\') || line.EndsWith('^'))
                {
                    line = line[..^1].TrimEnd();
                }

                var match = PlainHeaderLine().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                snippet = true;
                var name = match.Groups["name"].Value;
                var value = HeaderSanitizer.Clean(TrimWrappingQuotes(match.Groups["value"].Value));
                if (value is null)
                {
                    continue;
                }

                if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                {
                    referer ??= value;
                }
                else
                {
                    userAgent ??= value;
                }
            }
        }

        if (snippet)
        {
            return new HeaderParseResult(referer, userAgent, true, hadMultipleLines);
        }

        if (hadMultipleLines || CurlLike().IsMatch(raw))
        {
            // Looks like a snippet, but no Referer or User-Agent was found.
            return new HeaderParseResult(null, null, true, hadMultipleLines);
        }

        // A normal, single-line paste goes into the field that received it.
        var plain = HeaderSanitizer.Clean(TrimWrappingQuotes(raw));
        if (plain is null)
        {
            return new HeaderParseResult(null, null, false, false);
        }

        // A single "Name: value" line is still a header snippet.
        var single = PlainHeaderLine().Match(raw.Trim());
        if (single.Success)
        {
            var name = single.Groups["name"].Value;
            var value = HeaderSanitizer.Clean(TrimWrappingQuotes(single.Groups["value"].Value));
            if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
            {
                return new HeaderParseResult(value, null, true, false);
            }

            return new HeaderParseResult(null, value, true, false);
        }

        return targetField == HeaderField.Referer
            ? new HeaderParseResult(plain, null, false, false)
            : new HeaderParseResult(null, plain, false, false);
    }

    private static string TrimWrappingQuotes(string value)
    {
        var trimmed = value.Trim().TrimEnd(',').Trim();
        if (trimmed.Length >= 2)
        {
            var first = trimmed[0];
            var last = trimmed[^1];
            if ((first == '\'' && last == '\'') || (first == '"' && last == '"'))
            {
                return trimmed[1..^1];
            }
        }

        return trimmed;
    }

    private static string UnescapeCurlValue(string value) =>
        value.Replace("\\\"", "\"", StringComparison.Ordinal)
            .Replace("\\'", "'", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);
}

public sealed class MediaFormat
{
    public string FormatId { get; init; } = "";
    public string Url { get; init; } = "";
    public string? VCodec { get; init; }
    public string? ACodec { get; init; }
    public string? Ext { get; init; }
    public string? Protocol { get; init; }
    public string? FormatNote { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? Fps { get; init; }
    public double? Tbr { get; init; }
    public double? Abr { get; init; }
    public double? Vbr { get; init; }
    public long? FileSize { get; init; }
    public double? LanguagePreference { get; init; }
    public bool HasDrm { get; init; }

    public bool HasVideo => !IsAbsent(VCodec);
    public bool HasAudio => !IsAbsent(ACodec);
    public bool IsAudioOnly => IsExplicitlyNone(VCodec) && HasAudio;
    public bool IsVideoOnly => HasVideo && IsExplicitlyNone(ACodec);

    public static bool IsExplicitlyNone(string? codec) =>
        !string.IsNullOrWhiteSpace(codec) && codec.Equals("none", StringComparison.OrdinalIgnoreCase);

    public static bool IsAbsent(string? codec) => IsExplicitlyNone(codec);
}

public sealed class YtDlpMediaInfo
{
    public string Title { get; init; } = "Untitled stream";
    public double? DurationSeconds { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string WebpageUrl { get; init; } = "";
    public string? Extractor { get; init; }
    public bool IsLive { get; init; }
    public bool HasDrm { get; init; }
    public List<MediaFormat> Formats { get; init; } = new();

    /// <summary>Subtitles (manual first, then auto-generated) that the site offers for this video.</summary>
    public List<SubtitleSource> Subtitles { get; init; } = new();

    /// <summary>Chapters that yt-dlp reported for this video, sorted by start time.</summary>
    public List<MediaChapter> Chapters { get; init; } = new();
}

/// <summary>One chapter mark: a title and a start time in seconds (end time when known).</summary>
public sealed record MediaChapter(string Title, double StartSeconds, double? EndSeconds = null);

/// <summary>Finds the chapter whose tick mark sits closest to a pointer x position on a seek rail.</summary>
public static class ChapterHitTest
{
    /// <summary>Returns the chapter whose tick is within <paramref name="tolerancePixels"/> of the pointer, or null.</summary>
    public static MediaChapter? FindNear(
        IReadOnlyList<MediaChapter>? chapters,
        double pointerX,
        double railLeft,
        double railWidth,
        double maximum,
        double tolerancePixels)
    {
        if (chapters is null || chapters.Count == 0 || !double.IsFinite(pointerX) || railWidth <= 1 || maximum <= 0.05)
        {
            return null;
        }

        MediaChapter? best = null;
        var bestDistance = tolerancePixels;
        foreach (var chapter in chapters)
        {
            // The seek bar draws ticks only for chapters inside the rail.
            if (chapter is null || !double.IsFinite(chapter.StartSeconds) || chapter.StartSeconds <= 0 || chapter.StartSeconds >= maximum)
            {
                continue;
            }

            var tickX = railLeft + railWidth * (chapter.StartSeconds / maximum);
            var distance = Math.Abs(pointerX - tickX);
            if (distance <= bestDistance)
            {
                best = chapter;
                bestDistance = distance;
            }
        }

        return best;
    }
}

/// <summary>Playlist repeat mode for automatic end-of-item advance.</summary>
public enum RepeatMode
{
    Off,
    All,
    One
}

public static class RepeatModeExtensions
{
    public static string ToSettingValue(this RepeatMode mode) => mode switch
    {
        RepeatMode.All => "All",
        RepeatMode.One => "One",
        _ => "Off"
    };

    public static RepeatMode ParseRepeatMode(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "all" => RepeatMode.All,
        "one" => RepeatMode.One,
        _ => RepeatMode.Off
    };
}

/// <summary>One subtitle track that yt-dlp reported for a site link (for example YouTube captions).</summary>
public sealed class SubtitleSource
{
    public string Language { get; init; } = "";
    public string Label { get; init; } = "";
    public string Ext { get; init; } = "";
    public string Url { get; init; } = "";
    public bool Automatic { get; init; }

    public string DisplayLabel
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(Label) ? LanguageNames.Display(Language) : Label.Trim();
            if (name.Length == 0)
            {
                name = Language;
            }

            return Automatic ? $"{name} (auto-generated)" : name;
        }
    }
}

/// <summary>Chooses which built-in subtitle track to load for a resolved video.</summary>
public static class BuiltInSubtitleSelector
{
    public static SubtitleSource? Select(IReadOnlyList<SubtitleSource> sources, string? preferredLanguage)
    {
        if (sources.Count == 0)
        {
            return null;
        }

        var preferred = LanguageCodes.Normalize(preferredLanguage);
        if (preferred.Length == 0 || preferred == "auto")
        {
            return sources.FirstOrDefault(s => !s.Automatic) ?? sources[0];
        }

        SubtitleSource? best = null;
        var bestScore = -1;
        foreach (var source in sources)
        {
            var lang = LanguageCodes.Normalize(source.Language);
            if (lang.Length == 0)
            {
                continue;
            }

            int score;
            if (lang == preferred)
            {
                score = 100;
            }
            else if (lang.StartsWith(preferred + "-", StringComparison.Ordinal) || preferred.StartsWith(lang + "-", StringComparison.Ordinal))
            {
                score = 80;
            }
            else if (LanguageCodes.Matches(lang, preferred))
            {
                score = 60;
            }
            else
            {
                continue;
            }

            if (!source.Automatic)
            {
                score += 10;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = source;
            }
        }

        return best ?? sources.FirstOrDefault(s => !s.Automatic) ?? sources[0];
    }
}

public sealed record PlaylistEntryInfo(string Title, string Url, double? DurationSeconds);

public sealed class YtDlpResult
{
    public bool IsPlaylist { get; init; }
    public IReadOnlyList<PlaylistEntryInfo> Entries { get; init; } = Array.Empty<PlaylistEntryInfo>();
    public YtDlpMediaInfo? Media { get; init; }
}

/// <summary>The playable stream(s) chosen from a yt-dlp info dictionary.</summary>
public sealed record SelectedStream(
    string PrimaryUrl,
    string? SecondaryAudioUrl,
    string Label,
    bool IsAudioOnly);

/// <summary>A yt-dlp-extracted title/thumbnail kept for the "now playing" strip.</summary>
public sealed record ResolvedMediaSummary(string Title, double? DurationSeconds, string? ThumbnailUrl, string? Uploader);

public sealed class TrackInfo
{
    public int Id { get; init; }
    public string Type { get; init; } = "";
    public string Title { get; init; } = "";
    public string Lang { get; init; } = "";
    public string Codec { get; init; } = "";
    public string CodecDescription { get; init; } = "";
    public int Channels { get; init; }
    public bool Selected { get; init; }
    public bool External { get; init; }
    public bool IsDefault { get; init; }

    /// <summary>Local file path of an external subtitle track (mpv external-filename), empty for embedded tracks.</summary>
    public string FilePath { get; init; } = "";

    public bool IsExternalFile => External;

    public string Label
    {
        get
        {
            var title = (Title ?? "").Trim();
            var lang = LanguageNames.Display(Lang);
            if (title.Length > 0)
            {
                if (lang.Length > 0 && !title.Contains(lang, StringComparison.OrdinalIgnoreCase) &&
                    !title.Equals(Lang, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{title} · {lang}";
                }

                return title;
            }

            return lang.Length > 0 ? lang : $"Track {Id}";
        }
    }

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (External)
            {
                parts.Add("External");
            }

            var codec = !string.IsNullOrWhiteSpace(CodecDescription) ? CodecDescription.Trim() : (Codec ?? "").Trim();
            if (codec.Length > 0)
            {
                parts.Add(codec);
            }

            if (Type == "audio" && Channels > 0)
            {
                parts.Add(Channels switch
                {
                    1 => "Mono",
                    2 => "Stereo",
                    6 => "5.1",
                    8 => "7.1",
                    _ => $"{Channels} channels"
                });
            }

            if (parts.Count == 0)
            {
                parts.Add(IsDefault ? "Default track" : $"Track {Id}");
            }

            return string.Join(" · ", parts);
        }
    }
}

public sealed class SubtitleSearchResult
{
    public int FileId { get; init; }
    public int SubtitleId { get; init; }
    public string FileName { get; init; } = "";
    public string Release { get; init; } = "";
    public string Language { get; init; } = "";
    public string Format { get; init; } = "";
    public int Downloads { get; init; }
    public string? FeatureTitle { get; init; }
    public int? Year { get; init; }

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Release))
            {
                return Release.Trim();
            }

            if (!string.IsNullOrWhiteSpace(FeatureTitle))
            {
                return FeatureTitle!.Trim();
            }

            return FileName;
        }
    }

    public string DisplaySubtitle
    {
        get
        {
            var parts = new List<string>();
            var lang = LanguageNames.Display(Language);
            if (lang.Length > 0)
            {
                parts.Add(lang);
            }

            if (!string.IsNullOrWhiteSpace(Format))
            {
                parts.Add(Format.ToUpperInvariant());
            }

            if (Downloads > 0)
            {
                parts.Add($"{Downloads:N0} downloads");
            }

            if (!string.IsNullOrWhiteSpace(FeatureTitle) &&
                !string.Equals(FeatureTitle, DisplayTitle, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(Year is > 0 ? $"{FeatureTitle} ({Year})" : FeatureTitle!);
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Formatting rules for the Playback button badge: speed and frame rate as "speed:fps",
/// for example "2:60" for double speed at 60 fps or "1.5:30" for 1.5× speed at 30 fps.
/// </summary>
public static class PlaybackFormatting
{
    public const int DefaultFrameRate = 60;

    public static string FormatSpeed(double speed) =>
        Math.Clamp(double.IsFinite(speed) ? speed : 1.0, 0.25, 4.0).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Chosen preview rate, otherwise the rounded source rate, otherwise 60 when no video rate is known.</summary>
    public static int DisplayFrameRate(int? frameRateOverride, double sourceFrameRate)
    {
        if (frameRateOverride is { } fps)
        {
            return Math.Clamp(fps, 1, 240);
        }

        if (double.IsFinite(sourceFrameRate) && sourceFrameRate > 0.01)
        {
            return Math.Clamp((int)Math.Round(sourceFrameRate, MidpointRounding.AwayFromZero), 1, 240);
        }

        return DefaultFrameRate;
    }

    public static string FormatBadge(double speed, int? frameRateOverride, double sourceFrameRate) =>
        $"{FormatSpeed(speed)}:{DisplayFrameRate(frameRateOverride, sourceFrameRate)}";
}

public sealed record LanguageOption(string Code, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Small language-code to display-name table for tracks, subtitles and the subtitle search picker.</summary>
public static class LanguageNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English", ["eng"] = "English",
        ["es"] = "Spanish", ["spa"] = "Spanish",
        ["fr"] = "French", ["fre"] = "French", ["fra"] = "French",
        ["de"] = "German", ["ger"] = "German", ["deu"] = "German",
        ["it"] = "Italian", ["ita"] = "Italian",
        ["pt"] = "Portuguese", ["por"] = "Portuguese",
        ["pt-br"] = "Brazilian Portuguese",
        ["nl"] = "Dutch", ["dut"] = "Dutch", ["nld"] = "Dutch",
        ["pl"] = "Polish", ["pol"] = "Polish",
        ["ru"] = "Russian", ["rus"] = "Russian",
        ["uk"] = "Ukrainian", ["ukr"] = "Ukrainian",
        ["tr"] = "Turkish", ["tur"] = "Turkish",
        ["ar"] = "Arabic", ["ara"] = "Arabic",
        ["hi"] = "Hindi", ["hin"] = "Hindi",
        ["ja"] = "Japanese", ["jpn"] = "Japanese",
        ["ko"] = "Korean", ["kor"] = "Korean",
        ["zh"] = "Chinese", ["chi"] = "Chinese", ["zho"] = "Chinese",
        ["zh-cn"] = "Chinese (Simplified)", ["zh-hans"] = "Chinese (Simplified)",
        ["zh-tw"] = "Chinese (Traditional)", ["zh-hant"] = "Chinese (Traditional)",
        ["sv"] = "Swedish", ["swe"] = "Swedish",
        ["da"] = "Danish", ["dan"] = "Danish",
        ["fi"] = "Finnish", ["fin"] = "Finnish",
        ["no"] = "Norwegian", ["nor"] = "Norwegian", ["nb"] = "Norwegian",
        ["cs"] = "Czech", ["cze"] = "Czech", ["ces"] = "Czech",
        ["el"] = "Greek", ["gre"] = "Greek", ["ell"] = "Greek",
        ["he"] = "Hebrew", ["heb"] = "Hebrew",
        ["ro"] = "Romanian", ["rum"] = "Romanian", ["ron"] = "Romanian",
        ["hu"] = "Hungarian", ["hun"] = "Hungarian",
        ["und"] = ""
    };

    public static string Display(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "";
        }

        var trimmed = code.Trim();
        if (Names.TryGetValue(trimmed, out var exact))
        {
            return exact;
        }

        var primary = trimmed.Split('-', '_')[0];
        if (Names.TryGetValue(primary, out var name))
        {
            return name;
        }

        return trimmed.Length <= 3 ? trimmed.ToUpperInvariant() : trimmed;
    }
}

/// <summary>
/// Normalizes language codes for matching. mpv and container metadata often use ISO 639-2
/// codes (eng, deu, fra, ...) while preferences use two-letter codes, so every 639-2 code is
/// mapped to its two-letter primary code and regional variants become lower-case "xx-yy".
/// </summary>
public static class LanguageCodes
{
    private static readonly Dictionary<string, string> TwoLetter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en", ["spa"] = "es", ["fre"] = "fr", ["fra"] = "fr", ["ger"] = "de", ["deu"] = "de",
        ["ita"] = "it", ["por"] = "pt", ["dut"] = "nl", ["nld"] = "nl", ["pol"] = "pl", ["rus"] = "ru",
        ["ukr"] = "uk", ["tur"] = "tr", ["ara"] = "ar", ["hin"] = "hi", ["jpn"] = "ja", ["kor"] = "ko",
        ["chi"] = "zh", ["zho"] = "zh", ["swe"] = "sv", ["dan"] = "da", ["fin"] = "fi", ["nor"] = "no",
        ["nob"] = "no", ["nno"] = "no", ["cze"] = "cs", ["ces"] = "cs", ["gre"] = "el", ["ell"] = "el",
        ["heb"] = "he", ["iw"] = "he", ["rum"] = "ro", ["ron"] = "ro", ["hun"] = "hu", ["in"] = "id"
    };

    public static string Normalize(string? code)
    {
        var trimmed = (code ?? "").Trim().ToLowerInvariant().Replace('_', '-');
        if (trimmed.Length == 0)
        {
            return "";
        }

        var parts = trimmed.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "";
        }

        var primary = TwoLetter.TryGetValue(parts[0], out var twoLetter) ? twoLetter : parts[0];
        if (parts.Length == 1)
        {
            return primary;
        }

        var suffix = parts[1];
        if (primary == "zh")
        {
            if (suffix is "hans" or "sg") suffix = "cn";
            else if (suffix is "hant") suffix = "tw";
        }

        return primary + "-" + suffix;
    }

    /// <summary>
    /// True when the track language fits the preference: same language, or one regional
    /// variant of it. Two different regions (pt-BR vs pt-PT, zh-CN vs zh-TW) do not match.
    /// </summary>
    public static bool Matches(string? trackLanguage, string? preferred)
    {
        var track = Normalize(trackLanguage);
        var want = Normalize(preferred);
        if (track.Length == 0 || want.Length == 0)
        {
            return false;
        }

        if (track == want)
        {
            return true;
        }

        var trackParts = track.Split('-');
        var wantParts = want.Split('-');
        if (trackParts[0] != wantParts[0])
        {
            return false;
        }

        return trackParts.Length == 1 || wantParts.Length == 1 || trackParts[1] == wantParts[1];
    }
}

/// <summary>Shared language pickers for subtitle preferences and speech captions.</summary>
public static class LanguageCatalog
{
    private static readonly IReadOnlyList<LanguageOption> SubtitleLanguages = new[]
    {
        new LanguageOption("en", "English"),
        new LanguageOption("es", "Spanish"),
        new LanguageOption("fr", "French"),
        new LanguageOption("de", "German"),
        new LanguageOption("it", "Italian"),
        new LanguageOption("pt-BR", "Portuguese (Brazil)"),
        new LanguageOption("pt-PT", "Portuguese"),
        new LanguageOption("nl", "Dutch"),
        new LanguageOption("pl", "Polish"),
        new LanguageOption("ru", "Russian"),
        new LanguageOption("uk", "Ukrainian"),
        new LanguageOption("tr", "Turkish"),
        new LanguageOption("ar", "Arabic"),
        new LanguageOption("hi", "Hindi"),
        new LanguageOption("ja", "Japanese"),
        new LanguageOption("ko", "Korean"),
        new LanguageOption("zh-CN", "Chinese (Simplified)"),
        new LanguageOption("zh-TW", "Chinese (Traditional)"),
        new LanguageOption("sv", "Swedish"),
        new LanguageOption("da", "Danish"),
        new LanguageOption("fi", "Finnish"),
        new LanguageOption("no", "Norwegian"),
        new LanguageOption("cs", "Czech"),
        new LanguageOption("el", "Greek"),
        new LanguageOption("he", "Hebrew"),
        new LanguageOption("ro", "Romanian"),
        new LanguageOption("hu", "Hungarian")
    };

    private static readonly IReadOnlyList<LanguageOption> SpeechLanguages = BuildSpeech();

    public static IReadOnlyList<LanguageOption> SubtitleChoices() => SubtitleLanguages;

    public static IReadOnlyList<LanguageOption> SpeechChoices() => SpeechLanguages;

    private static IReadOnlyList<LanguageOption> BuildSpeech()
    {
        var list = new List<LanguageOption> { new("auto", "Auto detect") };
        foreach (var option in SubtitleLanguages)
        {
            var code = option.Code.Split('-')[0];
            if (list.All(o => o.Code != code))
            {
                list.Add(new LanguageOption(code, option.Name));
            }
        }

        return list;
    }
}

public sealed record MpvOption(string Name, string Value);
