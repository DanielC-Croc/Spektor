using System.IO;
using System.Text.RegularExpressions;

namespace Spektor.Services;

public enum InputKind
{
    Invalid,
    LocalFile,
    DirectUrl,
    StreamUrl
}

public sealed record ClassifiedInput(InputKind Kind, string Location, string? Error = null)
{
    public bool IsPlayable => Kind != InputKind.Invalid;
    public bool IsDirect => Kind is InputKind.LocalFile or InputKind.DirectUrl;
}

/// <summary>Classifies user input as a local file, a direct stream/media URL, or a site link for yt-dlp.</summary>
public static partial class UrlInspector
{
    private static readonly HashSet<string> DirectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Adaptive streaming manifests and playlists.
        ".m3u8", ".mpd", ".m3u",
        // Video containers.
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv", ".f4v",
        ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".m2v", ".3gp", ".3g2", ".ogv", ".vob", ".asf", ".rm", ".rmvb", ".divx"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".flac", ".wav", ".ogg", ".oga", ".opus", ".wma", ".alac", ".aiff", ".aif", ".ac3", ".eac3", ".dts", ".mka"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".vtt", ".ass", ".ssa", ".sub", ".idx"
    };

    private static readonly HashSet<string> SubtitleOnlySchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "mailto", "javascript", "data", "about", "magnet", "ftp", "ftps", "ssh", "tel", "ms-settings"
    };

    public static bool IsSubtitleFile(string path)
    {
        var ext = Path.GetExtension(path);
        return SubtitleExtensions.Contains(ext);
    }

    /// <summary>True for the video and audio extensions Spektor lists when it expands a folder.</summary>
    public static bool IsKnownMediaExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return DirectExtensions.Contains(ext) || AudioExtensions.Contains(ext);
    }

    public static bool IsDirectMediaUrl(string? value)
    {
        if (!TryGetHttpUri(value, out var uri))
        {
            return false;
        }

        var ext = Path.GetExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        return DirectExtensions.Contains(ext) || AudioExtensions.Contains(ext);
    }

    public static bool IsDirectAudioUrl(string? value)
    {
        if (!TryGetHttpUri(value, out var uri))
        {
            return false;
        }

        var ext = Path.GetExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        return AudioExtensions.Contains(ext) || DirectExtensions.Contains(ext);
    }

    public static bool IsHlsOrDash(string? value)
    {
        if (!TryGetHttpUri(value, out var uri))
        {
            return false;
        }

        var ext = Path.GetExtension(uri.AbsolutePath);
        return ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryGetHttpUri(string? value, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    /// <summary>Returns the first http(s) link in a block of pasted text, or null.</summary>
    public static string? FindFirstHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = HttpUrlInText().Match(text);
        if (match.Success)
        {
            return TrimUrlTail(match.Value);
        }

        return null;
    }

    /// <summary>Cleans an input from the URL bar. Local files come back as full paths.</summary>
    public static ClassifiedInput Classify(string? rawInput)
    {
        var raw = (rawInput ?? "").Trim();
        if (raw.Length == 0)
        {
            return new ClassifiedInput(InputKind.Invalid, "", "Enter or paste a link first.");
        }

        raw = StripWrapping(raw);

        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
            {
                var filePath = fileUri.LocalPath;
                if (File.Exists(filePath))
                {
                    return new ClassifiedInput(InputKind.LocalFile, Path.GetFullPath(filePath));
                }

                return new ClassifiedInput(InputKind.Invalid, raw, "That local file does not exist.");
            }
        }

        // A local path, including paths with spaces. Expand %USERPROFILE% and ~.
        var candidatePath = ExpandLocalPath(raw);
        if (LooksLikeLocalPath(raw, candidatePath))
        {
            try
            {
                if (File.Exists(candidatePath))
                {
                    return new ClassifiedInput(InputKind.LocalFile, Path.GetFullPath(candidatePath));
                }

                if (Directory.Exists(candidatePath))
                {
                    return new ClassifiedInput(InputKind.Invalid, raw, "That is a folder. Choose a media file inside it.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Fall through to URL checks.
            }
        }

        if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute))
        {
            if (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
            {
                if (string.IsNullOrWhiteSpace(absolute.Host))
                {
                    return new ClassifiedInput(InputKind.Invalid, raw, "That link has no host name.");
                }

                var normalized = absolute.AbsoluteUri;
                return new ClassifiedInput(
                    IsDirectMediaUrl(normalized) ? InputKind.DirectUrl : InputKind.StreamUrl,
                    normalized);
            }

            if (absolute.Scheme.Length > 1)
            {
                // Windows drive letters (C:\...) parse as a URI scheme of length 1, so anything else is a real scheme.
                return new ClassifiedInput(
                    InputKind.Invalid,
                    raw,
                    $"Links that start with “{absolute.Scheme}:” are not supported. Use an http(s) link or a local file.");
            }
        }

        // "example.com/watch?v=…" and "localhost:8080/live.m3u8" are common pastes without a scheme.
        if (!raw.Any(char.IsWhiteSpace) && (raw.Contains('.') || raw.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            if (Uri.TryCreate("https://" + raw, UriKind.Absolute, out var guessed) && !string.IsNullOrWhiteSpace(guessed.Host))
            {
                var normalized = guessed.AbsoluteUri;
                return new ClassifiedInput(
                    IsDirectMediaUrl(normalized) ? InputKind.DirectUrl : InputKind.StreamUrl,
                    normalized);
            }
        }

        if (raw.Any(char.IsWhiteSpace))
        {
            var firstUrl = FindFirstHttpUrl(raw);
            if (firstUrl is not null && Uri.TryCreate(firstUrl, UriKind.Absolute, out var extracted))
            {
                var normalized = extracted.AbsoluteUri;
                return new ClassifiedInput(
                    IsDirectMediaUrl(normalized) ? InputKind.DirectUrl : InputKind.StreamUrl,
                    normalized);
            }

            return new ClassifiedInput(InputKind.Invalid, raw, "That does not look like a link or an existing file.");
        }

        return new ClassifiedInput(InputKind.Invalid, raw, "That does not look like a link or an existing file.");
    }

    private static bool LooksLikeLocalPath(string raw, string expanded)
    {
        if (raw.StartsWith("\\\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (raw.Length >= 3 && char.IsLetter(raw[0]) && raw[1] == ':' && (raw[2] == '\\' || raw[2] == '/'))
        {
            return true;
        }

        if (raw.StartsWith("./", StringComparison.Ordinal) || raw.StartsWith(".\\", StringComparison.Ordinal) ||
            raw.StartsWith("../", StringComparison.Ordinal) || raw.StartsWith("..\\", StringComparison.Ordinal) ||
            raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal) ||
            Path.IsPathRooted(expanded))
        {
            return true;
        }

        return File.Exists(expanded);
    }

    private static string ExpandLocalPath(string raw)
    {
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            expanded = Path.Combine(home, expanded[2..]);
        }

        return expanded;
    }

    private static string StripWrapping(string value)
    {
        var result = value.Trim();
        while (result.Length >= 2)
        {
            var first = result[0];
            var last = result[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\'') || (first == '<' && last == '>'))
            {
                result = result[1..^1].Trim();
                continue;
            }

            break;
        }

        return result.TrimEnd('.', ',', ';');
    }

    private static string TrimUrlTail(string value) => value.TrimEnd('.', ',', ';', ')', ']', '>', '"', '\'');

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlInText();
}
