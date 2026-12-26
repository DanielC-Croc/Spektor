using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Picks a stream that mpv can open straight from yt-dlp's format list.
/// A single muxed URL is preferred when it is as good as the best split option.
/// When video-only is better, the best audio-only URL is returned as a second stream
/// (WebM/Opus audio is preferred over M4A/AAC for that second stream).
/// </summary>
public static class FormatSelector
{
    private static readonly HashSet<string> NonDirectProtocols = new(StringComparer.OrdinalIgnoreCase)
    {
        "mhtml", "storyboard"
    };

    public static SelectedStream Select(YtDlpMediaInfo info, VideoQuality quality)
    {
        ArgumentNullException.ThrowIfNull(info);

        var formats = info.Formats
            .Where(IsDirect)
            .ToList();
        var drmOnly = info.Formats.Count > 0 && info.Formats.All(f => f.HasDrm || !IsDirect(f)) && formats.Count == 0;

        if (formats.Count == 0)
        {
            if (info.HasDrm || drmOnly)
            {
                throw new DrmProtectedException();
            }

            throw new MediaResolutionException(
                "No playable formats were found. The site may need a signed-in session (add cookies in Settings), or the media may be DRM-protected.");
        }

        if (quality == VideoQuality.AudioOnly)
        {
            return SelectAudioOnly(formats);
        }

        var targetHeight = quality.TargetHeight();
        var videoFormats = formats
            .Where(f => f.HasVideo && f.Height is > 0)
            .ToList();

        if (videoFormats.Count == 0)
        {
            // Some audio-only sites return no video formats at all. Play the best audio as a stream.
            return SelectAudioOnly(formats);
        }

        var eligible = targetHeight is null
            ? videoFormats
            : videoFormats.Where(f => f.Height <= targetHeight).ToList();

        if (eligible.Count == 0)
        {
            // Nothing fits under the cap: use the smallest available video instead of failing.
            var smallestHeight = videoFormats.Min(f => f.Height ?? int.MaxValue);
            eligible = videoFormats.Where(f => (f.Height ?? int.MaxValue) == smallestHeight).ToList();
        }

        var bestHeight = eligible.Max(f => f.Height ?? 0);
        var atHeight = eligible.Where(f => (f.Height ?? 0) == bestHeight).ToList();
        var muxedAtHeight = atHeight
            .Where(f => f.HasVideo && f.HasAudio)
            .OrderByDescending(VideoScore)
            .FirstOrDefault();

        if (muxedAtHeight is not null)
        {
            return new SelectedStream(
                muxedAtHeight.Url,
                null,
                BuildLabel(muxedAtHeight, split: false),
                IsAudioOnly: false);
        }

        var videoOnly = atHeight
            .Where(f => f.IsVideoOnly || (f.HasVideo && !f.HasAudio))
            .OrderByDescending(VideoScore)
            .FirstOrDefault();

        if (videoOnly is not null)
        {
            var audio = BestAudio(formats);
            if (audio is not null)
            {
                return new SelectedStream(
                    videoOnly.Url,
                    audio.Url,
                    BuildLabel(videoOnly, split: true),
                    IsAudioOnly: false);
            }

            // No separate audio exists. Prefer a muxed stream (even at another height) over silence.
            var fallbackMuxed = PickMuxed(formats, targetHeight);
            if (fallbackMuxed is not null)
            {
                return new SelectedStream(
                    fallbackMuxed.Url,
                    null,
                    BuildLabel(fallbackMuxed, split: false),
                    IsAudioOnly: false);
            }

            return new SelectedStream(videoOnly.Url, null, BuildLabel(videoOnly, split: false), IsAudioOnly: false);
        }

        // Last resort: any direct format at all.
        var fallback = formats
            .OrderByDescending(f => f.Height ?? 0)
            .ThenByDescending(VideoScore)
            .First();
        return new SelectedStream(fallback.Url, null, BuildLabel(fallback, split: false), IsAudioOnly: false);
    }

    private static SelectedStream SelectAudioOnly(List<MediaFormat> formats)
    {
        var audioOnly = formats
            .Where(f => f.IsAudioOnly)
            .OrderByDescending(AudioScore)
            .FirstOrDefault();

        if (audioOnly is not null)
        {
            return new SelectedStream(audioOnly.Url, null, BuildAudioLabel(audioOnly), IsAudioOnly: true);
        }

        // No audio-only format: use the best muxed format (plays as a single URL).
        var muxed = formats
            .Where(f => f.HasVideo && f.HasAudio)
            .OrderByDescending(VideoScore)
            .FirstOrDefault();

        if (muxed is not null)
        {
            return new SelectedStream(muxed.Url, null, BuildLabel(muxed, split: false), IsAudioOnly: true);
        }

        var audio = BestAudio(formats);
        if (audio is not null)
        {
            return new SelectedStream(audio.Url, null, BuildAudioLabel(audio), IsAudioOnly: true);
        }

        throw new MediaResolutionException("No playable audio format was found for this link.");
    }

    private static MediaFormat? BestAudio(List<MediaFormat> formats)
    {
        return formats
            .Where(f => f.IsAudioOnly || (f.HasAudio && !f.HasVideo))
            .OrderByDescending(AudioScore)
            .FirstOrDefault();
    }

    private static MediaFormat? PickMuxed(List<MediaFormat> formats, int? targetHeight)
    {
        var muxed = formats.Where(f => f.HasVideo && f.HasAudio).ToList();
        if (muxed.Count == 0)
        {
            return null;
        }

        if (targetHeight is not null)
        {
            var under = muxed.Where(f => (f.Height ?? 0) <= targetHeight).ToList();
            if (under.Count > 0)
            {
                return under.OrderByDescending(f => f.Height ?? 0).ThenByDescending(VideoScore).First();
            }
        }

        return muxed.OrderByDescending(f => f.Height ?? 0).ThenByDescending(VideoScore).First();
    }

    private static bool IsDirect(MediaFormat format)
    {
        if (format.HasDrm || string.IsNullOrWhiteSpace(format.Url))
        {
            return false;
        }

        if (format.Protocol is not null && NonDirectProtocols.Contains(format.Protocol))
        {
            return false;
        }

        // mpv can open HTTP(S) URLs directly. Protocol-relative URLs are completed by yt-dlp.
        return format.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               format.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static double VideoScore(MediaFormat format)
    {
        var score = (format.Height ?? 0) * 1000.0;
        score += (format.Fps ?? 0) * 40.0;
        score += (format.Tbr ?? format.Vbr ?? 0) * 2.0;

        // Prefer MP4/H.264 for the widest hardware decode support; this only breaks close calls.
        if (string.Equals(format.Ext, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            score += 30;
        }
        else if (string.Equals(format.Ext, "webm", StringComparison.OrdinalIgnoreCase))
        {
            score += 5;
        }

        if (format.VCodec is not null)
        {
            if (format.VCodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase) || format.VCodec.StartsWith("h264", StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }
            else if (format.VCodec.StartsWith("hev", StringComparison.OrdinalIgnoreCase) || format.VCodec.StartsWith("h265", StringComparison.OrdinalIgnoreCase))
            {
                score += 12;
            }
        }

        return score;
    }

    private static double AudioScore(MediaFormat format)
    {
        var score = (format.Abr ?? format.Tbr ?? 0);
        score += (format.LanguagePreference ?? 0) * 5.0;

        // A separate audio stream prefers WebM/Opus over M4A/AAC. mpv's M4A audio stream can
        // stop delivering sound after a far seek followed by a seek back (the video cache stays
        // full while playback waits for audio), while WebM/Opus audio keeps playing. Bitrate
        // still decides between formats of the same kind.
        if (string.Equals(format.Ext, "webm", StringComparison.OrdinalIgnoreCase))
        {
            score += 4;
        }
        else if (string.Equals(format.Ext, "m4a", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(format.Ext, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            score += 1;
        }

        if (string.Equals(format.ACodec, "opus", StringComparison.OrdinalIgnoreCase))
        {
            score += 3;
        }
        else if (string.Equals(format.ACodec, "aac", StringComparison.OrdinalIgnoreCase))
        {
            score += 1;
        }

        return score;
    }

    private static string BuildLabel(MediaFormat format, bool split)
    {
        var parts = new List<string>();
        parts.Add(format.Height is > 0 ? $"{format.Height}p" : "Video");
        if (format.Fps is > 0 && Math.Abs(format.Fps.Value - 30) > 0.6 && format.Fps.Value >= 50)
        {
            parts.Add($"{format.Fps.Value:0}fps");
        }

        if (!string.IsNullOrWhiteSpace(format.Ext))
        {
            parts.Add(format.Ext!);
        }

        if (split)
        {
            parts.Add("video + audio");
        }

        return string.Join(" · ", parts);
    }

    private static string BuildAudioLabel(MediaFormat format)
    {
        var parts = new List<string> { "Audio" };
        var bitrate = format.Abr ?? format.Tbr;
        if (bitrate is > 0)
        {
            parts.Add($"{bitrate.Value:0} kbps");
        }

        if (!string.IsNullOrWhiteSpace(format.Ext))
        {
            parts.Add(format.Ext!);
        }

        return string.Join(" · ", parts);
    }
}
