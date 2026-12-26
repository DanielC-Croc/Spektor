using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Downloads subtitles that a site reported through yt-dlp (for example YouTube captions) into a
/// temp folder. Only the small text subtitle file is fetched; media is never downloaded to disk.
/// </summary>
public sealed class BuiltInSubtitleService : IDisposable
{
    private const int MaxSubtitleBytes = 10 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly string _tempDirectory;
    private readonly HashSet<string> _tempFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    public BuiltInSubtitleService()
    {
        _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "Spektor",
            $"builtin-subs-{Environment.ProcessId}-{Guid.NewGuid():N}");

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Spektor/1.0");
        CleanupStaleDirectories();
    }

    public async Task<string> DownloadAsync(SubtitleSource source, PlaybackHeaders headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!UrlInspector.TryGetHttpUri(source.Url, out var uri))
        {
            throw new MediaResolutionException("The built-in subtitle link is not a valid HTTP address.");
        }

        var clean = headers.Sanitized();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(clean.UserAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", clean.UserAgent);
        }

        if (!string.IsNullOrEmpty(clean.Referer))
        {
            request.Headers.TryAddWithoutValidation("Referer", clean.Referer);
        }

        byte[] bytes;
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new MediaResolutionException($"The built-in subtitle download failed (HTTP {(int)response.StatusCode}).");
            }

            if (response.Content.Headers.ContentLength is > MaxSubtitleBytes)
            {
                throw new MediaResolutionException("The built-in subtitle file is too large to load.");
            }

            bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MediaResolutionException("Could not download the built-in subtitle file.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MediaResolutionException("The built-in subtitle download timed out.", ex);
        }

        if (bytes.Length == 0 || bytes.Length > MaxSubtitleBytes)
        {
            throw new MediaResolutionException("The built-in subtitle file is empty or too large.");
        }

        // A real WebVTT or SubRip file always has at least one timing arrow. Anything else
        // (for example a sign-in or error page) is rejected so the speech fallback can run.
        var text = Encoding.UTF8.GetString(bytes);
        if (text.IndexOf("-->", StringComparison.Ordinal) < 0)
        {
            throw new MediaResolutionException("The site returned a subtitle file Spektor could not read.");
        }

        Directory.CreateDirectory(_tempDirectory);
        var extension = string.Equals(source.Ext, "srt", StringComparison.OrdinalIgnoreCase) ? ".srt" : ".vtt";
        var language = new string((source.Language ?? "und").Where(char.IsLetterOrDigit).Take(12).ToArray());
        if (language.Length == 0)
        {
            language = "und";
        }

        var localPath = Path.Combine(_tempDirectory, $"builtin-{language}-{Guid.NewGuid():N}{extension}");
        await File.WriteAllBytesAsync(localPath, bytes, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            _tempFiles.Add(localPath);
        }

        return localPath;
    }

    /// <summary>Deletes every built-in subtitle file downloaded during this run. Safe to call often.</summary>
    public void DeleteAllTempFiles()
    {
        lock (_gate)
        {
            foreach (var path in _tempFiles)
            {
                TryDeleteFile(path);
            }

            _tempFiles.Clear();
        }

        TryDeleteDirectoryIfEmpty(_tempDirectory);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void CleanupStaleDirectories()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "Spektor");
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(root, "builtin-subs-*"))
            {
                if (string.Equals(directory, _tempDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddHours(-12))
                {
                    try
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DeleteAllTempFiles();
        TryDeleteDirectoryIfEmpty(_tempDirectory);
        _http.Dispose();
    }
}
