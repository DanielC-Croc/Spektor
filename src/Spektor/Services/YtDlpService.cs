using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Runs yt-dlp.exe in metadata-only mode (-J). No media is downloaded to disk.
/// It also builds the arguments for the optional yt-dlp | mpv pipe fallback.
/// </summary>
public sealed class YtDlpService
{
    public const int MinTimeoutSeconds = 5;
    public const int MaxTimeoutSeconds = 300;
    public const int DefaultTimeoutSeconds = 60;

    public static int ClampTimeout(int seconds) => Math.Clamp(seconds, MinTimeoutSeconds, MaxTimeoutSeconds);

    public static void AddConnectionArguments(List<string> args, PlaybackHeaders headers, string? cookiesPath)
    {
        if (!string.IsNullOrWhiteSpace(cookiesPath))
        {
            args.Add("--cookies");
            args.Add(cookiesPath.Trim());
        }

        var clean = headers.Sanitized();
        if (!string.IsNullOrEmpty(clean.Referer))
        {
            args.Add("--referer");
            args.Add(clean.Referer);
        }

        if (!string.IsNullOrEmpty(clean.UserAgent))
        {
            args.Add("--user-agent");
            args.Add(clean.UserAgent);
        }
    }

    public static List<string> BuildDumpArguments(
        string url,
        PlaybackHeaders headers,
        string? cookiesPath,
        bool playlistMode,
        bool flatPlaylist)
    {
        var args = new List<string>
        {
            "-J",
            "-v",
            "--no-warnings",
            "--socket-timeout",
            "20"
        };

        if (playlistMode)
        {
            args.Add("--yes-playlist");
            if (flatPlaylist)
            {
                args.Add("--flat-playlist");
            }
        }
        else
        {
            args.Add("--no-playlist");
        }

        AddConnectionArguments(args, headers, cookiesPath);
        args.Add(url);
        return args;
    }

    private static readonly object LogToStderrProbeSync = new();
    private static readonly Dictionary<string, bool> LogToStderrSupport = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Newer yt-dlp builds removed the --logtostderr option and always log to stderr; older builds
    /// still accept (and need) it. Probe once per binary file and cache the result.
    /// </summary>
    public static bool SupportsLogToStderr(string ytDlpPath)
    {
        if (string.IsNullOrWhiteSpace(ytDlpPath))
        {
            return false;
        }

        string key;
        try
        {
            key = ytDlpPath + "|" + File.GetLastWriteTimeUtc(ytDlpPath).Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        lock (LogToStderrProbeSync)
        {
            if (LogToStderrSupport.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var supported = ProbeLogToStderr(ytDlpPath);
        lock (LogToStderrProbeSync)
        {
            LogToStderrSupport[key] = supported;
        }

        return supported;
    }

    private static bool ProbeLogToStderr(string ytDlpPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ytDlpPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ytDlpPath) ?? AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add("--logtostderr");
            startInfo.ArgumentList.Add("--help");

            using var probe = Process.Start(startInfo);
            if (probe is null)
            {
                return false;
            }

            // Drain output so the child cannot block while printing its help text.
            _ = probe.StandardOutput.ReadToEndAsync();
            _ = probe.StandardError.ReadToEndAsync();
            if (!probe.WaitForExit(6000))
            {
                try
                {
                    probe.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                }

                return false;
            }

            return probe.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Arguments for the optional stdin pipe fallback: media goes to stdout, logs to stderr.
    /// --logtostderr is included only when the installed yt-dlp accepts it.
    /// </summary>
    public static List<string> BuildPipeArguments(
        string ytDlpPath,
        string url,
        PlaybackHeaders headers,
        string? cookiesPath,
        VideoQuality quality,
        bool playlistMode)
    {
        var args = new List<string>
        {
            "-o",
            "-",
            "--no-progress",
            "--newline",
            "--socket-timeout",
            "20",
            "--no-part",
            "-f",
            quality.PipeFormatSelector()
        };

        if (SupportsLogToStderr(ytDlpPath))
        {
            args.Insert(2, "--logtostderr");
        }

        args.Add(playlistMode ? "--yes-playlist" : "--no-playlist");
        AddConnectionArguments(args, headers, cookiesPath);
        args.Add(url);
        return args;
    }

    public async Task<YtDlpResult> DumpAsync(
        string ytDlpPath,
        string url,
        PlaybackHeaders headers,
        string? cookiesPath,
        bool playlistMode,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ytDlpPath) || !File.Exists(ytDlpPath))
        {
            throw new BinaryMissingException(
                BinaryLocator.YtDlpFileName,
                "yt-dlp.exe was not found. Choose it in Settings, or put it in the bin folder next to Spektor.exe.");
        }

        var args = BuildDumpArguments(url, headers, cookiesPath, playlistMode, flatPlaylist: playlistMode);
        var mode = playlistMode ? "playlist" : "single";
        var timeout = ClampTimeout(timeoutSeconds);
        var watch = Stopwatch.StartNew();
        PlaybackDiagnostics.LogYtDlp($"START mode={mode} timeout={timeout}s url={url}");
        PlaybackDiagnostics.LogYtDlp($"args: {DescribeArguments(args)}");
        PlaybackDiagnostics.LogYtDlp($"binary: {DescribeYtDlpBinary(ytDlpPath)}");

        var startInfo = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ytDlpPath) ?? AppContext.BaseDirectory
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process? process = null;
        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                PlaybackDiagnostics.LogYtDlp($"START-FAIL process start returned false url={url}");
                throw new MediaResolutionException("yt-dlp.exe could not start. Check its path in Settings.");
            }

            JobObjectManager.Shared.Register(process);
            PlaybackDiagnostics.LogYtDlp($"pid={process.Id}");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));
            using (timeoutCts.Token.Register(() => TryKillTree(process)))
            {
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKillTree(process);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        var timeoutStderr = await CollectStderrAfterKillAsync(stderrTask).ConfigureAwait(false);
                        PlaybackDiagnostics.LogYtDlp(
                            $"TIMEOUT elapsed={watch.ElapsedMilliseconds}ms timeout={timeout}s url={url}\n{FormatStderrTail(timeoutStderr)}");
                        throw new MediaResolutionException(
                            $"yt-dlp did not answer within {timeout} seconds. Raise the link timeout in Settings, or check the link and try again.");
                    }

                    PlaybackDiagnostics.LogYtDlp($"CANCELED elapsed={watch.ElapsedMilliseconds}ms url={url}");
                    throw;
                }
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                PlaybackDiagnostics.LogYtDlp($"CANCELED elapsed={watch.ElapsedMilliseconds}ms exit={process.ExitCode} url={url}");
                throw new OperationCanceledException(cancellationToken);
            }

            if (process.ExitCode != 0)
            {
                PlaybackDiagnostics.LogYtDlp(
                    $"FAIL exit={process.ExitCode} elapsed={watch.ElapsedMilliseconds}ms url={url}\n{FormatStderrTail(stderr)}");
                throw new MediaResolutionException(ErrorFormatter.FromYtDlp(stderr));
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                PlaybackDiagnostics.LogYtDlp(
                    $"FAIL exit=0 but stdout is empty; elapsed={watch.ElapsedMilliseconds}ms url={url}\n{FormatStderrTail(stderr)}");
                throw new MediaResolutionException(ErrorFormatter.FromYtDlp(stderr));
            }

            try
            {
                var parsed = ParseJson(stdout, url);
                var summary = parsed.IsPlaylist
                    ? $"entries={parsed.Entries.Count}"
                    : $"formats={parsed.Media?.Formats.Count ?? 0}";
                PlaybackDiagnostics.LogYtDlp(
                    $"OK mode={mode} elapsed={watch.ElapsedMilliseconds}ms {summary} stdoutChars={stdout.Length} stderrLines={CountStderrLines(stderr)} url={url}");
                return parsed;
            }
            catch (JsonException ex)
            {
                var head = stdout.Length > 400 ? stdout[..400] : stdout;
                PlaybackDiagnostics.LogYtDlp(
                    $"PARSE-FAIL elapsed={watch.ElapsedMilliseconds}ms error={ex.Message} url={url}\nstdout head: {head}\n{FormatStderrTail(stderr, maxLines: 25, maxChars: 3000)}");
                throw new MediaResolutionException(
                    "yt-dlp returned data Spektor could not read. Update yt-dlp.exe in the bin folder and try again.", ex);
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            PlaybackDiagnostics.LogYtDlp($"START-FAIL elapsed={watch.ElapsedMilliseconds}ms error={ex.GetType().Name}: {ex.Message} url={url}");
            throw new MediaResolutionException("yt-dlp.exe could not start. Check its path and permissions in Settings.", ex);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    TryKillTree(process);
                }

                process.Dispose();
            }
        }
    }

    public static YtDlpResult ParseJson(string json, string originalUrl)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new MediaResolutionException("yt-dlp returned an unexpected response for this link.");
        }

        var type = Json.String(root, "_type");
        var hasEntries = root.TryGetProperty("entries", out var entriesElement) &&
                         entriesElement.ValueKind == JsonValueKind.Array;

        if (hasEntries && (type is null || type.Equals("playlist", StringComparison.OrdinalIgnoreCase) ||
                           type.Equals("multi_video", StringComparison.OrdinalIgnoreCase)))
        {
            var entries = new List<PlaylistEntryInfo>();
            foreach (var entry in entriesElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var entryUrl = EntryUrl(entry);
                if (string.IsNullOrWhiteSpace(entryUrl))
                {
                    continue;
                }

                var entryTitle = Json.String(entry, "title") ??
                                 Json.String(entry, "fulltitle") ??
                                 $"Item {entries.Count + 1}";
                entries.Add(new PlaylistEntryInfo(entryTitle, entryUrl, Json.Double(entry, "duration")));
            }

            if (entries.Count == 0)
            {
                if (string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MediaResolutionException(
                        "This playlist is empty or private. Check the link, or add a cookies file in Settings for a signed-in playlist.");
                }
            }
            else
            {
                return new YtDlpResult { IsPlaylist = true, Entries = entries };
            }
        }

        var media = ParseMedia(root, originalUrl);
        return new YtDlpResult { IsPlaylist = false, Media = media };
    }

    private static YtDlpMediaInfo ParseMedia(JsonElement root, string originalUrl)
    {
        var formats = new List<MediaFormat>();
        if (root.TryGetProperty("formats", out var formatsElement) && formatsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in formatsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                formats.Add(ParseFormat(item));
            }
        }

        var rootUrl = Json.String(root, "url");
        if (formats.Count == 0 && !string.IsNullOrWhiteSpace(rootUrl))
        {
            formats.Add(new MediaFormat
            {
                FormatId = Json.String(root, "format_id") ?? "0",
                Url = rootUrl!,
                VCodec = Json.String(root, "vcodec"),
                ACodec = Json.String(root, "acodec"),
                Ext = Json.String(root, "ext"),
                Protocol = Json.String(root, "protocol"),
                FormatNote = Json.String(root, "format_note"),
                Width = Json.Int(root, "width"),
                Height = Json.Int(root, "height"),
                Fps = Json.Double(root, "fps"),
                Tbr = Json.Double(root, "tbr"),
                Abr = Json.Double(root, "abr"),
                Vbr = Json.Double(root, "vbr"),
                FileSize = Json.Long(root, "filesize") ?? Json.Long(root, "filesize_approx"),
                LanguagePreference = Json.Double(root, "language_preference"),
                HasDrm = Json.Bool(root, "has_drm") ?? false
            });
        }

        var title = Json.String(root, "title") ?? Json.String(root, "fulltitle") ?? "Untitled stream";
        var thumbnail = BestThumbnail(root);
        return new YtDlpMediaInfo
        {
            Title = title,
            DurationSeconds = Json.Double(root, "duration"),
            ThumbnailUrl = thumbnail,
            WebpageUrl = Json.String(root, "webpage_url") ?? originalUrl,
            Extractor = Json.String(root, "extractor_key") ?? Json.String(root, "extractor"),
            IsLive = Json.Bool(root, "is_live") ?? false,
            HasDrm = Json.Bool(root, "has_drm") ?? false,
            Formats = formats,
            Subtitles = ParseSubtitles(root),
            Chapters = ParseChapters(root)
        };
    }

    /// <summary>Reads the root "chapters" array (title, start_time, end_time), sorted by start time.</summary>
    private static List<MediaChapter> ParseChapters(JsonElement root)
    {
        var chapters = new List<MediaChapter>();
        if (!root.TryGetProperty("chapters", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return chapters;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var start = Json.Double(item, "start_time");
            if (start is null || !double.IsFinite(start.Value) || start.Value < 0)
            {
                continue;
            }

            var end = Json.Double(item, "end_time");
            if (end is not null && (!double.IsFinite(end.Value) || end.Value < start.Value))
            {
                end = null;
            }

            var title = (Json.String(item, "title") ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
            chapters.Add(new MediaChapter(title, start.Value, end));
        }

        return chapters.OrderBy(c => c.StartSeconds).ToList();
    }

    /// <summary>
    /// Reads yt-dlp's "subtitles" (manual) and "automatic_captions" maps. mpv can display
    /// WebVTT and SubRip, so one usable track per language is kept, preferring VTT.
    /// </summary>
    private static List<SubtitleSource> ParseSubtitles(JsonElement root)
    {
        var sources = new List<SubtitleSource>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSubtitleMap(root, "subtitles", automatic: false, sources, seen);
        AddSubtitleMap(root, "automatic_captions", automatic: true, sources, seen);
        return sources;
    }

    private static void AddSubtitleMap(
        JsonElement root,
        string propertyName,
        bool automatic,
        List<SubtitleSource> sources,
        HashSet<string> seen)
    {
        if (!root.TryGetProperty(propertyName, out var map) || map.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var languageEntry in map.EnumerateObject())
        {
            var language = languageEntry.Name.Trim();
            if (language.Length == 0 || languageEntry.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            string? chosenUrl = null;
            var chosenExt = "";
            string? chosenName = null;
            foreach (var wantedExt in new[] { "vtt", "srt" })
            {
                foreach (var item in languageEntry.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var ext = (Json.String(item, "ext") ?? "").Trim().ToLowerInvariant();
                    var url = Json.String(item, "url");
                    if (ext == wantedExt && UrlInspector.TryGetHttpUri(url, out _))
                    {
                        chosenUrl = url;
                        chosenExt = ext;
                        chosenName = Json.String(item, "name");
                        break;
                    }
                }

                if (chosenUrl is not null)
                {
                    break;
                }
            }

            if (chosenUrl is null)
            {
                continue;
            }

            var key = (automatic ? "auto:" : "manual:") + language;
            if (!seen.Add(key))
            {
                continue;
            }

            sources.Add(new SubtitleSource
            {
                Language = language,
                Label = string.IsNullOrWhiteSpace(chosenName) ? LanguageNames.Display(language) : chosenName!.Trim(),
                Ext = chosenExt,
                Url = chosenUrl,
                Automatic = automatic
            });
        }
    }

    private static MediaFormat ParseFormat(JsonElement item)
    {
        return new MediaFormat
        {
            FormatId = Json.String(item, "format_id") ?? "",
            Url = Json.String(item, "url") ?? "",
            VCodec = Json.String(item, "vcodec"),
            ACodec = Json.String(item, "acodec"),
            Ext = Json.String(item, "ext"),
            Protocol = Json.String(item, "protocol"),
            FormatNote = Json.String(item, "format_note"),
            Width = Json.Int(item, "width"),
            Height = Json.Int(item, "height"),
            Fps = Json.Double(item, "fps"),
            Tbr = Json.Double(item, "tbr"),
            Abr = Json.Double(item, "abr"),
            Vbr = Json.Double(item, "vbr"),
            FileSize = Json.Long(item, "filesize") ?? Json.Long(item, "filesize_approx"),
            LanguagePreference = Json.Double(item, "language_preference"),
            HasDrm = Json.Bool(item, "has_drm") ?? false
        };
    }

    private static string? BestThumbnail(JsonElement root)
    {
        var direct = Json.String(root, "thumbnail");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (!root.TryGetProperty("thumbnails", out var thumbnails) || thumbnails.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? best = null;
        double bestWidth = -1;
        foreach (var thumb in thumbnails.EnumerateArray())
        {
            if (thumb.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var url = Json.String(thumb, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var width = Json.Double(thumb, "width") ?? 0;
            if (width >= bestWidth)
            {
                bestWidth = width;
                best = url;
            }
        }

        return best;
    }

    private static string? EntryUrl(JsonElement entry)
    {
        var webpage = Json.String(entry, "webpage_url");
        if (UrlInspector.TryGetHttpUri(webpage, out _))
        {
            return webpage;
        }

        var url = Json.String(entry, "url");
        if (UrlInspector.TryGetHttpUri(url, out _))
        {
            return url;
        }

        // Flat YouTube entries can carry only a video id in "url".
        var extractor = Json.String(entry, "ie_key") ?? Json.String(entry, "extractor_key") ?? Json.String(entry, "extractor") ?? "";
        var id = Json.String(entry, "id");
        var candidate = !string.IsNullOrWhiteSpace(url) ? url : id;
        if (!string.IsNullOrWhiteSpace(candidate) &&
            (extractor.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
             (extractor.Length == 0 && candidate.Length == 11)))
        {
            return "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(candidate);
        }

        return null;
    }

    private static string DescribeYtDlpBinary(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
            return string.IsNullOrWhiteSpace(version)
                ? path
                : $"{Path.GetFileName(path)} ({version.Trim()}) at {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private static string DescribeArguments(IEnumerable<string> args) =>
        string.Join(" ", args.Select(a => a.Any(char.IsWhiteSpace) ? "\"" + a + "\"" : a));

    private static int CountStderrLines(string? stderr) =>
        string.IsNullOrWhiteSpace(stderr)
            ? 0
            : stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string FormatStderrTail(string? stderr, int maxLines = 80, int maxChars = 9000)
    {
        var clean = ErrorFormatter.StripAnsi(stderr ?? "").Trim();
        if (clean.Length == 0)
        {
            return "(no stderr output)";
        }

        var lines = clean.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length > maxLines)
        {
            lines = lines[^maxLines..];
        }

        var text = string.Join("\n", lines);
        return text.Length > maxChars ? "…" + text[^maxChars..] : text;
    }

    private static async Task<string> CollectStderrAfterKillAsync(Task<string> stderrTask)
    {
        try
        {
            var finished = await Task.WhenAny(stderrTask, Task.Delay(750)).ConfigureAwait(false);
            return finished == stderrTask ? await stderrTask.ConfigureAwait(false) : "";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or AggregateException)
        {
            return "";
        }
    }

    private static void TryKillTree(Process process)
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
            // Already gone.
        }
    }
}

/// <summary>Small, forgiving JSON reader helpers for yt-dlp and mpv data.</summary>
public static class Json
{
    public static string? String(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    public static double? Double(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    public static long? Long(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var integer))
            {
                return integer;
            }

            if (value.TryGetDouble(out var number))
            {
                return (long)number;
            }
        }

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static int? Int(JsonElement element, string property)
    {
        var value = Long(element, property);
        if (value is null)
        {
            return null;
        }

        return value > int.MaxValue ? int.MaxValue : value < int.MinValue ? int.MinValue : (int)value;
    }

    public static bool? Bool(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public static string ToText(JsonElement? value)
    {
        if (value is null)
        {
            return "";
        }

        var element = value.Value;
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            JsonValueKind.True => "yes",
            JsonValueKind.False => "no",
            _ => element.GetRawText()
        };
    }

    public static double? ToDouble(JsonElement? value)
    {
        if (value is null)
        {
            return null;
        }

        var element = value.Value;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    public static bool? ToBool(JsonElement? value)
    {
        if (value is null)
        {
            return null;
        }

        var element = value.Value;
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(element.GetString(), out var parsed) => parsed,
            _ => null
        };
    }
}
