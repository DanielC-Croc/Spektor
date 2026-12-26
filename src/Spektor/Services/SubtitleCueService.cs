using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>One subtitle cue with times in seconds.</summary>
public sealed record SubtitleCue(int Index, double StartSeconds, double EndSeconds, string Text);

/// <summary>
/// Reads SRT and WebVTT subtitle files, shifts cue times, and writes plain SRT. Pure text functions,
/// so the checks cover every rule.
/// </summary>
public static class SubtitleCueService
{
    private static readonly Regex TagPattern = new("<[^>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsTextSubtitlePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path.Trim());
        return extension.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<IReadOnlyList<SubtitleCue>> ParseFileAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return Array.Empty<SubtitleCue>();
            }

            var extension = Path.GetExtension(path);
            if (extension.Equals(".srt", StringComparison.OrdinalIgnoreCase))
            {
                var text = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false);
                return ParseSrt(text);
            }

            if (extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase))
            {
                var text = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(false);
                return ParseVtt(text);
            }

            return Array.Empty<SubtitleCue>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            return Array.Empty<SubtitleCue>();
        }
    }

    public static IReadOnlyList<SubtitleCue> ParseSrt(string text)
    {
        var cues = new List<SubtitleCue>();
        foreach (var block in SplitBlocks(text))
        {
            if (TryParseCueBlock(block, vtt: false, allowIdentifier: true, out var start, out var end, out var body))
            {
                cues.Add(new SubtitleCue(cues.Count + 1, start, end, body));
            }
        }

        return cues;
    }

    public static IReadOnlyList<SubtitleCue> ParseVtt(string text)
    {
        var cues = new List<SubtitleCue>();
        var isFirstBlock = true;
        foreach (var block in SplitBlocks(text))
        {
            if (block.Count == 0)
            {
                continue;
            }

            var first = block[0].Trim();
            if (isFirstBlock)
            {
                isFirstBlock = false;
                if (first.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (IsVttNonCueBlock(first))
            {
                continue;
            }

            if (!TryParseCueBlock(block, vtt: true, allowIdentifier: true, out var start, out var end, out var body))
            {
                continue;
            }

            var plain = CleanVttText(body);
            if (plain.Trim().Length == 0)
            {
                // A cue with only markup adds nothing to an SRT file.
                continue;
            }

            cues.Add(new SubtitleCue(cues.Count + 1, start, end, plain));
        }

        return cues;
    }

    /// <summary>Shifts cues by an offset, drops cues that end at or before 0, clamps straddling starts to 0, renumbers.</summary>
    public static IReadOnlyList<SubtitleCue> Shift(IReadOnlyList<SubtitleCue> cues, double offsetSeconds)
    {
        var result = new List<SubtitleCue>();
        if (cues is null || cues.Count == 0)
        {
            return result;
        }

        var offset = double.IsFinite(offsetSeconds) ? offsetSeconds : 0;
        foreach (var cue in cues)
        {
            if (cue is null || !double.IsFinite(cue.StartSeconds) || !double.IsFinite(cue.EndSeconds))
            {
                continue;
            }

            var start = RoundMs(cue.StartSeconds + offset);
            var end = RoundMs(cue.EndSeconds + offset);
            if (end <= 0)
            {
                continue;
            }

            if (start < 0)
            {
                start = 0;
            }

            if (end <= start)
            {
                continue;
            }

            result.Add(new SubtitleCue(result.Count + 1, start, end, cue.Text ?? ""));
        }

        return result;
    }

    public static string FormatSrt(IReadOnlyList<SubtitleCue> cues)
    {
        var builder = new StringBuilder();
        if (cues is null)
        {
            return "";
        }

        var number = 0;
        foreach (var cue in cues)
        {
            if (cue is null)
            {
                continue;
            }

            number++;
            var text = (cue.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            builder.Append(number.ToString(CultureInfo.InvariantCulture)).Append('\n');
            builder.Append(FormatTimestamp(cue.StartSeconds)).Append(" --> ").Append(FormatTimestamp(cue.EndSeconds)).Append('\n');
            builder.Append(text).Append('\n');
            builder.Append('\n');
        }

        return builder.ToString();
    }

    public static byte[] FormatSrtUtf8(IReadOnlyList<SubtitleCue> cues)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return encoding.GetBytes(FormatSrt(cues));
    }

    public static bool IsSamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var left = FullPathOrTrimmed(a);
        var right = FullPathOrTrimmed(b);
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    public static string DefaultExportFileName(string subtitlePath)
    {
        var name = "";
        try
        {
            name = Path.GetFileNameWithoutExtension(subtitlePath ?? "");
        }
        catch (ArgumentException)
        {
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "subtitles";
        }

        return name + ".synced.srt";
    }

    /// <summary>
    /// The full path of the selected subtitle track when it is an external .srt or .vtt file that
    /// exists on disk. Embedded, other formats, missing files, or no selection return null.
    /// </summary>
    public static string? SelectActiveSubtitlePath(IEnumerable<TrackInfo> tracks, int? selectedSid)
    {
        if (tracks is null || selectedSid is null)
        {
            return null;
        }

        TrackInfo? selected = null;
        foreach (var track in tracks)
        {
            if (track is not null && track.Id == selectedSid.Value)
            {
                selected = track;
                break;
            }
        }

        if (selected is null || !selected.External)
        {
            return null;
        }

        var path = selected.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            if (!Path.IsPathRooted(path))
            {
                return null;
            }

            var full = Path.GetFullPath(path);
            if (!IsTextSubtitlePath(full) || !File.Exists(full))
            {
                return null;
            }

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<List<string>> SplitBlocks(string? text)
    {
        var block = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        if (text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                if (block.Count > 0)
                {
                    yield return block;
                    block = new List<string>();
                }

                continue;
            }

            block.Add(line);
        }

        if (block.Count > 0)
        {
            yield return block;
        }
    }

    private static bool IsVttNonCueBlock(string firstLine)
    {
        if (firstLine.Equals("NOTE", StringComparison.OrdinalIgnoreCase) ||
            firstLine.StartsWith("NOTE ", StringComparison.OrdinalIgnoreCase) ||
            firstLine.StartsWith("NOTE\t", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return firstLine.Equals("STYLE", StringComparison.OrdinalIgnoreCase) ||
               firstLine.StartsWith("STYLE ", StringComparison.OrdinalIgnoreCase) ||
               firstLine.Equals("REGION", StringComparison.OrdinalIgnoreCase) ||
               firstLine.StartsWith("REGION ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseCueBlock(List<string> block, bool vtt, bool allowIdentifier, out double start, out double end, out string body)
    {
        start = 0;
        end = 0;
        body = "";

        var timingIndex = -1;
        for (var i = 0; i < block.Count && i < 2; i++)
        {
            if (block[i].Contains("-->", StringComparison.Ordinal))
            {
                timingIndex = i;
                break;
            }
        }

        if (timingIndex < 0 || (timingIndex > 0 && !allowIdentifier))
        {
            return false;
        }

        var timing = block[timingIndex];
        var arrow = timing.IndexOf("-->", StringComparison.Ordinal);
        var left = timing[..arrow].Trim();
        var right = timing[(arrow + 3)..].Trim();
        var rightToken = right.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!TryParseTimestamp(left, vtt, out start) || !TryParseTimestamp(rightToken, vtt, out end))
        {
            return false;
        }

        start = RoundMs(start);
        end = RoundMs(end);
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end < 0 || end <= start)
        {
            return false;
        }

        var lines = new List<string>();
        for (var i = timingIndex + 1; i < block.Count; i++)
        {
            lines.Add(block[i]);
        }

        body = string.Join("\n", lines).Trim('\n');
        if (body.Trim().Length == 0)
        {
            return false;
        }

        if (start < 0)
        {
            start = 0;
        }

        return true;
    }

    private static bool TryParseTimestamp(string text, bool vtt, out double seconds)
    {
        seconds = 0;
        var value = (text ?? "").Trim();
        if (value.Length == 0)
        {
            return false;
        }

        // The millisecond separator can be a comma or a dot. Trailing coordinates/settings are already removed.
        value = value.Replace(',', '.');
        var parts = value.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        double? hours = null;
        double? minutes;
        double? secs;
        if (parts.Length == 3)
        {
            if (!double.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h))
            {
                return false;
            }

            hours = h;
            minutes = ParseIntegerPart(parts[1]);
            secs = ParseSecondsPart(parts[2]);
        }
        else
        {
            minutes = ParseIntegerPart(parts[0]);
            secs = ParseSecondsPart(parts[1]);
        }

        if (minutes is null || secs is null)
        {
            return false;
        }

        var total = (hours ?? 0) * 3600 + minutes.Value * 60 + secs.Value;
        if (!double.IsFinite(total) || total < 0)
        {
            return false;
        }

        seconds = total;
        return true;
    }

    private static double? ParseIntegerPart(string text)
    {
        var token = (text ?? "").Trim();
        if (token.Length == 0 || !token.All(char.IsDigit))
        {
            return null;
        }

        return double.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? ParseSecondsPart(string text)
    {
        var token = (text ?? "").Trim();
        if (token.Length == 0)
        {
            return null;
        }

        var dot = token.IndexOf('.');
        var wholeText = dot >= 0 ? token[..dot] : token;
        var fractionText = dot >= 0 ? token[(dot + 1)..] : "";
        if (wholeText.Length == 0 || !wholeText.All(char.IsDigit) || (fractionText.Length > 0 && !fractionText.All(char.IsDigit)))
        {
            return null;
        }

        if (!double.TryParse(wholeText, NumberStyles.None, CultureInfo.InvariantCulture, out var whole))
        {
            return null;
        }

        double fraction = 0;
        if (fractionText.Length > 0)
        {
            if (!double.TryParse("0." + fractionText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out fraction))
            {
                return null;
            }
        }

        return whole + fraction;
    }

    private static string CleanVttText(string body)
    {
        var withoutTags = TagPattern.Replace(body, "");
        return withoutTags
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase)
            .Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
    }

    private static double RoundMs(double seconds) =>
        Math.Round(seconds * 1000.0, MidpointRounding.AwayFromZero) / 1000.0;

    private static string FormatTimestamp(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var totalMs = (long)Math.Round(seconds * 1000.0, MidpointRounding.AwayFromZero);
        var hours = totalMs / 3_600_000;
        var minutes = totalMs / 60_000 % 60;
        var secs = totalMs / 1000 % 60;
        var millis = totalMs % 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{secs:00},{millis:000}");
    }

    private static string FullPathOrTrimmed(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }
}

/// <summary>Mouse math for the subtitle timing lane.</summary>
public static class SubtitleLaneMath
{
    public const double PixelsPerSecond = 80.0;
    public const double StepSeconds = 0.05;
    public const double MaxAbsSeconds = 600.0;

    /// <summary>New delay for a drag: 80 px = 1 s, rounded to 0.05 s, clamped to ±600 s.</summary>
    public static double RoundDelay(double baseDelay, double deltaPixels)
    {
        if (!double.IsFinite(baseDelay))
        {
            baseDelay = 0;
        }

        if (!double.IsFinite(deltaPixels))
        {
            deltaPixels = 0;
        }

        return NormalizeDelay(baseDelay + deltaPixels / PixelsPerSecond);
    }

    /// <summary>Rounds a delay to 0.05 s steps and clamps it to ±600 s.</summary>
    public static double NormalizeDelay(double delaySeconds)
    {
        if (!double.IsFinite(delaySeconds))
        {
            return 0;
        }

        var rounded = Math.Round(delaySeconds * 20.0, MidpointRounding.AwayFromZero) / 20.0;
        rounded = Math.Clamp(rounded, -MaxAbsSeconds, MaxAbsSeconds);
        return Math.Abs(rounded) < 0.0005 ? 0.0 : rounded;
    }
}
