using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>One parsed playlist entry: a local file path or a remote link.</summary>
public sealed record M3uEntry(string Location, string Title, bool IsLocal, string HostLabel);

/// <summary>Result of parsing an .m3u file. Skipped counts entries dropped because a local file was missing.</summary>
public sealed record M3uParseResult(IReadOnlyList<M3uEntry> Entries, int SkippedCount, string? Error);

/// <summary>Writes and reads extended M3U playlist files (.m3u only; .m3u8 is HLS and not handled here).</summary>
public static class M3uPlaylist
{
    public const string EmptyError = "That playlist has no playable items.";
    public const string MissingError = "That playlist was not found.";
    public const string UnreadableError = "That playlist could not be read.";

    public static string Format(IEnumerable<(string Location, string Title)> items)
    {
        var builder = new StringBuilder();
        builder.Append("#EXTM3U").Append("\r\n");
        if (items is null)
        {
            return builder.ToString();
        }

        foreach (var (location, title) in items)
        {
            var cleanLocation = (location ?? "").Trim();
            if (cleanLocation.Length == 0 || cleanLocation.Contains('\n') || cleanLocation.Contains('\r'))
            {
                continue;
            }

            var cleanTitle = CleanTitle(title);
            if (cleanTitle.Length == 0)
            {
                cleanTitle = DefaultTitle(cleanLocation);
            }

            builder.Append("#EXTINF:-1,").Append(cleanTitle).Append("\r\n");
            builder.Append(cleanLocation).Append("\r\n");
        }

        return builder.ToString();
    }

    public static M3uParseResult ParseFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new M3uParseResult(Array.Empty<M3uEntry>(), 0, MissingError);
            }

            var fullPath = Path.GetFullPath(path);
            var text = File.ReadAllText(fullPath, Encoding.UTF8);
            var folder = Path.GetDirectoryName(fullPath) ?? "";
            return Parse(text, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new M3uParseResult(Array.Empty<M3uEntry>(), 0, UnreadableError);
        }
    }

    public static M3uParseResult Parse(string text, string playlistFolder)
    {
        var entries = new List<M3uEntry>();
        var skipped = 0;
        if (string.IsNullOrEmpty(text))
        {
            return new M3uParseResult(entries, 0, EmptyError);
        }

        if (text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var folder = "";
        try
        {
            folder = string.IsNullOrWhiteSpace(playlistFolder) ? "" : Path.GetFullPath(playlistFolder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            folder = "";
        }

        string? pendingTitle = null;
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var rawLine in normalized.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '#')
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = line["#EXTINF:".Length..];
                    var comma = rest.IndexOf(',');
                    pendingTitle = comma >= 0 ? CleanTitle(rest[(comma + 1)..]) : "";
                }

                continue;
            }

            var title = pendingTitle;
            pendingTitle = null;

            if (TryResolve(line, folder, out var entry, out var missing))
            {
                if (missing)
                {
                    skipped++;
                    continue;
                }

                var finalTitle = string.IsNullOrWhiteSpace(title) ? DefaultTitle(entry!.Location) : title!;
                entries.Add(entry! with { Title = finalTitle });
            }
            else
            {
                skipped++;
            }
        }

        return new M3uParseResult(entries, skipped, entries.Count == 0 ? EmptyError : null);
    }

    private static bool TryResolve(string line, string folder, out M3uEntry? entry, out bool missing)
    {
        entry = null;
        missing = false;

        if (line.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(line, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
            {
                return TryResolveLocal(fileUri.LocalPath, out entry, out missing);
            }

            return false;
        }

        // Windows drive paths (C:\ or C:/) and UNC paths are local files, not URIs.
        if (IsRootedLocalPath(line))
        {
            return TryResolveLocal(line, out entry, out missing);
        }

        if (Uri.TryCreate(line, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Scheme))
        {
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            {
                var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
                entry = new M3uEntry(line, "", false, host);
                return true;
            }

            // Other stream schemes (rtsp, rtmp, udp, mms...) stay remote links.
            if (line.Contains("://", StringComparison.Ordinal))
            {
                entry = new M3uEntry(line, "", false, "");
                return true;
            }

            if (uri.Scheme.Length > 1)
            {
                entry = new M3uEntry(line, "", false, "");
                return true;
            }
        }

        var local = line;

        if (folder.Length == 0)
        {
            return false;
        }

        var combined = local.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        return TryResolveLocal(Path.Combine(folder, combined), out entry, out missing);
    }

    private static bool IsRootedLocalPath(string value)
    {
        if (value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/'))
        {
            return true;
        }

        return value.StartsWith('/') && value.Length > 1 && value[1] != '/';
    }

    private static bool TryResolveLocal(string path, out M3uEntry? entry, out bool missing)
    {
        entry = null;
        missing = false;
        try
        {
            var cleaned = path.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (cleaned.Length == 0)
            {
                missing = true;
                return true;
            }

            var full = Path.GetFullPath(cleaned);
            if (!File.Exists(full))
            {
                missing = true;
                return true;
            }

            entry = new M3uEntry(full, "", true, Path.GetDirectoryName(full) ?? "");
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            missing = true;
            return true;
        }
    }

    private static string CleanTitle(string? title)
    {
        var clean = (title ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        while (clean.Contains("  ", StringComparison.Ordinal))
        {
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        }

        return clean;
    }

    private static string DefaultTitle(string location)
    {
        try
        {
            if (UrlInspector.TryGetHttpUri(location, out var uri))
            {
                var last = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
                var name = Path.GetFileNameWithoutExtension(last);
                return string.IsNullOrWhiteSpace(name) ? (uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host) : name;
            }

            var fileName = Path.GetFileNameWithoutExtension(location);
            return string.IsNullOrWhiteSpace(fileName) ? location : fileName;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UriFormatException)
        {
            return location;
        }
    }
}
