using System.Text.RegularExpressions;

namespace Spektor.Services;

public class MediaResolutionException : Exception
{
    public MediaResolutionException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public sealed class DrmProtectedException : MediaResolutionException
{
    public DrmProtectedException(string message = "This stream is DRM-protected. Spektor can play only non-DRM video.") : base(message)
    {
    }
}

public sealed class BinaryMissingException : Exception
{
    public BinaryMissingException(string binaryName, string message) : base(message)
    {
        BinaryName = binaryName;
    }

    public string BinaryName { get; }
}

/// <summary>Turns technical mpv / yt-dlp failures into short, readable messages.</summary>
public static partial class ErrorFormatter
{
    public const string DrmMessage =
        "This stream is DRM-protected. Spektor can play only non-DRM video.";

    public static string FromYtDlp(string? stderr)
    {
        var clean = StripAnsi(stderr ?? "");
        var errorLine = clean
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
            ?? clean.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
            ?? "";
        var lower = clean.ToLowerInvariant() + "\n" + errorLine.ToLowerInvariant();

        if (lower.Contains("drm"))
        {
            return DrmMessage;
        }

        if (lower.Contains("unsupported url"))
        {
            return "This site is not supported by yt-dlp. Check the link, or update yt-dlp.exe in the bin folder.";
        }

        if (lower.Contains("is not a valid url"))
        {
            return "That does not look like a valid link.";
        }

        if (lower.Contains("sign in to confirm") || lower.Contains("login required") ||
            lower.Contains("private video") || lower.Contains("members-only") ||
            lower.Contains("join this channel") || lower.Contains("cookies") && lower.Contains("authentication"))
        {
            return "This site needs a signed-in session. Add a cookies file for yt-dlp in Settings, then try again.";
        }

        if (lower.Contains("http error 403") || lower.Contains("403: forbidden") || lower.Contains("forbidden"))
        {
            return "The server refused the request (HTTP 403). Open Advanced and add a Referer or User-Agent, or try a cookies file in Settings.";
        }

        if (lower.Contains("http error 404") || lower.Contains("404: not found"))
        {
            return "The server could not find this stream (HTTP 404). Check that the link is complete and current.";
        }

        if (lower.Contains("http error 401") || lower.Contains("unauthorized"))
        {
            return "The server needs authorization (HTTP 401). Add a cookies file in Settings, then try again.";
        }

        if (lower.Contains("requested format is not available"))
        {
            return "The chosen quality is not offered for this video. Try Quality: Best.";
        }

        if (lower.Contains("unable to extract") || lower.Contains("no video formats found") ||
            lower.Contains("failed to parse json") || lower.Contains("unable to download webpage"))
        {
            return "yt-dlp could not read this page. The site may have changed; update yt-dlp.exe in the bin folder and try again.";
        }

        if (lower.Contains("timed out") || lower.Contains("timeout"))
        {
            return "The site did not answer in time. Check your connection and try again.";
        }

        if (lower.Contains("getaddrinfo failed") || lower.Contains("name or service not known") ||
            lower.Contains("connection refused") || lower.Contains("network is unreachable") ||
            lower.Contains("failed to resolve"))
        {
            return "Could not reach the site. Check your internet connection and the link.";
        }

        if (lower.Contains("this live event will begin") || lower.Contains("premieres in"))
        {
            return "This live event has not started yet.";
        }

        if (errorLine.Length > 0)
        {
            var shortened = Regex.Replace(errorLine, @"^ERROR:\s*", "", RegexOptions.IgnoreCase);
            shortened = shortened.Length > 240 ? shortened[..237] + "…" : shortened;
            return $"yt-dlp could not resolve this link: {shortened}";
        }

        return "yt-dlp could not resolve this link. Check the link, or update yt-dlp.exe in the bin folder.";
    }

    public static string FromMpv(string? mpvError, string? mpvLog = null)
    {
        var error = (mpvError ?? "").Trim();
        var combined = (error + "\n" + (mpvLog ?? "")).ToLowerInvariant();

        if (combined.Contains("drm") || combined.Contains("encrypted") || combined.Contains("widevine") ||
            combined.Contains("pssh") || combined.Contains("content protection"))
        {
            return DrmMessage;
        }

        if (error.Contains("unrecognized file format", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("no video or audio streams", StringComparison.OrdinalIgnoreCase))
        {
            return "mpv could not read this stream. It may be offline, DRM-protected, or in a format this mpv build does not support.";
        }

        if (combined.Contains("403") || combined.Contains("forbidden"))
        {
            return "The server refused the stream (HTTP 403). Add a Referer or User-Agent in Advanced, then try again.";
        }

        if (combined.Contains("404") || combined.Contains("not found"))
        {
            return "The stream was not found (HTTP 404). The link may have expired.";
        }

        if (combined.Contains("failed to open") || combined.Contains("loading failed") ||
            combined.Contains("connection refused") || combined.Contains("timed out") ||
            combined.Contains("network is unreachable") || combined.Contains("tcp"))
        {
            return "mpv could not open this stream. It may be offline, blocked, or missing headers. Check the link and Advanced, then try again.";
        }

        if (error.Length > 0)
        {
            var shortened = error.Length > 200 ? error[..197] + "…" : error;
            return $"mpv could not play this stream ({shortened}). It may be unsupported or DRM-protected.";
        }

        return "mpv could not play this stream. It may be unsupported, offline, or DRM-protected.";
    }

    public static string StripAnsi(string text)
    {
        return AnsiRegex().Replace(text, "");
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07]*(?:\x07|\x1B\\)")]
    private static partial Regex AnsiRegex();
}
