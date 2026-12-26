using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Spektor.Models;

namespace Spektor.Services;

public sealed class OpenSubtitlesException : Exception
{
    public OpenSubtitlesException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// OpenSubtitles REST API v1: subtitle search, optional login with a 24-hour cached bearer token,
/// and download into a per-run temp folder. Temp files are removed on stop/close.
/// </summary>
public sealed class OpenSubtitlesService : IDisposable
{
    private const string BaseUrl = "https://api.opensubtitles.com/api/v1";
    private const string UserAgentText = "Spektor v1.0";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(24);

    private readonly SettingsService _settingsService;
    private readonly HttpClient _http;
    private readonly HttpClient _downloadHttp;
    private readonly string _tempDirectory;
    private readonly HashSet<string> _tempFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tempGate = new();
    private bool _disposed;

    public event Action<AppSettings>? SettingsUpdated;

    public OpenSubtitlesService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "Spektor",
            $"subtitles-{Environment.ProcessId}-{Guid.NewGuid():N}");

        _http = CreateHttpClient(TimeSpan.FromSeconds(30));
        _downloadHttp = CreateHttpClient(TimeSpan.FromSeconds(60));
        CleanupStaleDirectories();
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        })
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgentText);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<List<SubtitleSearchResult>> SearchAsync(
        AppSettings settings,
        string query,
        string language,
        CancellationToken cancellationToken)
    {
        var apiKey = HeaderSanitizer.Clean(settings.OpenSubtitlesApiKey);
        if (apiKey is null)
        {
            throw new OpenSubtitlesException("Add your OpenSubtitles API key in Settings to search online.");
        }

        var cleanQuery = (query ?? "").Trim();
        if (cleanQuery.Length == 0)
        {
            throw new OpenSubtitlesException("Enter a title or keyword to search OpenSubtitles.");
        }

        var languageCode = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();
        // Sorted, lowercase query parameters are recommended by OpenSubtitles for cache hits.
        var url = $"{BaseUrl}/subtitles?languages={Uri.EscapeDataString(languageCode.ToLowerInvariant())}&query={Uri.EscapeDataString(cleanQuery)}";

        var token = GetValidCachedToken(settings);
        var response = await SendApiAsync(HttpMethod.Get, url, apiKey, token, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null)
        {
            // A stale or revoked token should not block a public search.
            response.Dispose();
            response = await SendApiAsync(HttpMethod.Get, url, apiKey, null, null, cancellationToken).ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OpenSubtitlesException(FriendlyApiError(response.StatusCode, body, "search"));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return ParseSearchResults(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new OpenSubtitlesException("OpenSubtitles returned data Spektor could not read.", ex);
        }
    }

    public async Task<string> DownloadAsync(
        AppSettings settings,
        SubtitleSearchResult result,
        CancellationToken cancellationToken)
    {
        var apiKey = HeaderSanitizer.Clean(settings.OpenSubtitlesApiKey);
        if (apiKey is null)
        {
            throw new OpenSubtitlesException("Add your OpenSubtitles API key in Settings to download subtitles.");
        }

        var token = await EnsureBearerTokenAsync(settings, forceLogin: false, cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["file_id"] = result.FileId });
        var response = await SendApiAsync(
            HttpMethod.Post,
            $"{BaseUrl}/download",
            apiKey,
            token,
            payload,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized && HasCredentials(settings))
        {
            // The cached token may have been revoked on the server. Sign in once more.
            response.Dispose();
            InvalidateToken(settings);
            token = await EnsureBearerTokenAsync(settings, forceLogin: true, cancellationToken).ConfigureAwait(false);
            response = await SendApiAsync(
                HttpMethod.Post,
                $"{BaseUrl}/download",
                apiKey,
                token,
                payload,
                cancellationToken).ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OpenSubtitlesException(FriendlyApiError(response.StatusCode, body, "download"));
        }

        string? link;
        string? remoteFileName;
        try
        {
            using var document = JsonDocument.Parse(body);
            link = Json.String(document.RootElement, "link");
            remoteFileName = Json.String(document.RootElement, "file_name");
        }
        catch (JsonException ex)
        {
            throw new OpenSubtitlesException("OpenSubtitles returned an unreadable download reply.", ex);
        }

        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(link, UriKind.Absolute, out var linkUri) ||
            (linkUri.Scheme != Uri.UriSchemeHttp && linkUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new OpenSubtitlesException("OpenSubtitles did not return a usable subtitle download link.");
        }

        byte[] bytes;
        try
        {
            using var fileResponse = await _downloadHttp.GetAsync(linkUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!fileResponse.IsSuccessStatusCode)
            {
                throw new OpenSubtitlesException($"The subtitle file download failed (HTTP {(int)fileResponse.StatusCode}).");
            }

            bytes = await fileResponse.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new OpenSubtitlesException("Could not download the subtitle file. Check your connection and try again.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OpenSubtitlesException("The subtitle download timed out. Try again.", ex);
        }

        if (bytes.Length == 0)
        {
            throw new OpenSubtitlesException("OpenSubtitles returned an empty subtitle file.");
        }

        if (bytes.Length > 20 * 1024 * 1024)
        {
            throw new OpenSubtitlesException("The subtitle file is unexpectedly large and was not loaded.");
        }

        Directory.CreateDirectory(_tempDirectory);
        var extension = PickExtension(result.FileName, remoteFileName, result.Format);
        var localPath = Path.Combine(_tempDirectory, $"os-{result.FileId}-{Guid.NewGuid():N}{extension}");
        await File.WriteAllBytesAsync(localPath, bytes, cancellationToken).ConfigureAwait(false);

        lock (_tempGate)
        {
            _tempFiles.Add(localPath);
        }

        return localPath;
    }

    /// <summary>
    /// Returns a cached bearer token when it is less than 24 hours old. Otherwise signs in
    /// with the saved username/password and caches the new token in settings.json.
    /// </summary>
    public async Task<string?> EnsureBearerTokenAsync(
        AppSettings settings,
        bool forceLogin,
        CancellationToken cancellationToken)
    {
        var apiKey = HeaderSanitizer.Clean(settings.OpenSubtitlesApiKey);
        if (apiKey is null)
        {
            throw new OpenSubtitlesException("Add your OpenSubtitles API key in Settings.");
        }

        if (!HasCredentials(settings))
        {
            return null;
        }

        if (!forceLogin)
        {
            var cached = GetValidCachedToken(settings);
            if (cached is not null)
            {
                return cached;
            }
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["username"] = settings.OpenSubtitlesUsername.Trim(),
            ["password"] = settings.OpenSubtitlesPassword
        });

        var response = await SendApiAsync(HttpMethod.Post, $"{BaseUrl}/login", apiKey, null, payload, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OpenSubtitlesException(FriendlyApiError(response.StatusCode, body, "login"));
        }

        string? token;
        try
        {
            using var document = JsonDocument.Parse(body);
            token = Json.String(document.RootElement, "token");
        }
        catch (JsonException ex)
        {
            throw new OpenSubtitlesException("OpenSubtitles returned an unreadable login reply.", ex);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new OpenSubtitlesException("OpenSubtitles did not return a sign-in token.");
        }

        settings.OpenSubtitlesToken = HeaderSanitizer.CleanOrEmpty(token);
        settings.OpenSubtitlesTokenExpiresUtc = DateTimeOffset.UtcNow.Add(TokenLifetime);

        try
        {
            await _settingsService.SaveAsync(settings, CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The token still works for this run even if settings.json could not be written.
        }
        catch (UnauthorizedAccessException)
        {
        }

        SettingsUpdated?.Invoke(settings);
        return settings.OpenSubtitlesToken;
    }

    public void InvalidateToken(AppSettings settings)
    {
        settings.OpenSubtitlesToken = "";
        settings.OpenSubtitlesTokenExpiresUtc = null;
    }

    public static bool HasValidCachedToken(AppSettings settings)
    {
        return !string.IsNullOrWhiteSpace(settings.OpenSubtitlesToken) &&
               settings.OpenSubtitlesTokenExpiresUtc is { } expiry &&
               expiry > DateTimeOffset.UtcNow.AddMinutes(1);
    }

    private static string? GetValidCachedToken(AppSettings settings) =>
        HasValidCachedToken(settings) ? HeaderSanitizer.Clean(settings.OpenSubtitlesToken) : null;

    private static bool HasCredentials(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.OpenSubtitlesUsername) &&
        !string.IsNullOrEmpty(settings.OpenSubtitlesPassword);

    private async Task<HttpResponseMessage> SendApiAsync(
        HttpMethod method,
        string url,
        string apiKey,
        string? bearerToken,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Api-Key", HeaderSanitizer.CleanOrEmpty(apiKey));
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgentText);
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HeaderSanitizer.CleanOrEmpty(bearerToken));
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new OpenSubtitlesException("Could not reach OpenSubtitles. Check your internet connection and try again.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OpenSubtitlesException("OpenSubtitles did not answer in time. Try again.", ex);
        }
    }

    private static List<SubtitleSearchResult> ParseSearchResults(JsonElement root)
    {
        var results = new List<SubtitleSearchResult>();
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var numericId = int.TryParse(Json.String(item, "id"), out var parsedId) ? parsedId : 0;
            if (!item.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!attributes.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var firstFile = files.EnumerateArray().FirstOrDefault(f => f.ValueKind == JsonValueKind.Object);
            if (firstFile.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var fileId = Json.Int(firstFile, "file_id");
            if (fileId is null)
            {
                continue;
            }

            var fileName = Json.String(firstFile, "file_name") ?? "";
            var release = Json.String(attributes, "release") ?? "";
            var language = Json.String(attributes, "language") ?? "";

            string? featureTitle = null;
            int? year = null;
            if (attributes.TryGetProperty("feature_details", out var feature) && feature.ValueKind == JsonValueKind.Object)
            {
                featureTitle = Json.String(feature, "title") ?? Json.String(feature, "movie_name");
                year = Json.Int(feature, "year");
            }

            var format = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
            if (format.Length == 0)
            {
                format = "srt";
            }

            results.Add(new SubtitleSearchResult
            {
                FileId = fileId.Value,
                SubtitleId = numericId,
                FileName = fileName,
                Release = release,
                Language = language,
                Format = format,
                Downloads = Json.Int(attributes, "download_count") ?? 0,
                FeatureTitle = featureTitle,
                Year = year
            });
        }

        return results;
    }

    private static string PickExtension(string? resultFileName, string? remoteFileName, string? format)
    {
        foreach (var candidate in new[] { resultFileName, remoteFileName, format is null ? null : "x." + format })
        {
            var ext = Path.GetExtension(candidate ?? "").ToLowerInvariant();
            if (ext is ".srt" or ".vtt" or ".ass" or ".ssa" or ".sub")
            {
                return ext;
            }
        }

        return ".srt";
    }

    private static string FriendlyApiError(HttpStatusCode statusCode, string body, string operation)
    {
        var message = ExtractApiMessage(body);
        var code = (int)statusCode;

        if (operation == "login")
        {
            if (code == 401)
            {
                return "OpenSubtitles sign-in failed. Check your username and password in Settings.";
            }

            if (code == 403)
            {
                return "OpenSubtitles rejected the API key. Check the Api-Key in Settings.";
            }

            if (code == 429)
            {
                return "OpenSubtitles is rate-limiting sign-in attempts. Wait a moment, then try again.";
            }
        }

        return code switch
        {
            400 => "OpenSubtitles did not accept the request" + (message is null ? "." : $": {message}"),
            401 => "OpenSubtitles needs you to sign in again. Check your credentials in Settings.",
            403 => "OpenSubtitles rejected the API key. Check the Api-Key in Settings.",
            404 => "That subtitle is no longer available on OpenSubtitles.",
            406 => "OpenSubtitles could not provide this subtitle in a compatible format.",
            429 => "OpenSubtitles is rate-limiting requests. Wait a moment, then try again.",
            _ when code == 407 || code == 408 => "OpenSubtitles could not create a download link for this subtitle. Try another result.",
            _ => "OpenSubtitles request failed" + (message is null ? $" (HTTP {code})." : $": {message}")
        };
    }

    private static string? ExtractApiMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var message = Json.String(root, "message");
            if (!string.IsNullOrWhiteSpace(message))
            {
                return message.Trim();
            }

            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.String)
                {
                    return errors.GetString();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            var first = property.Value.EnumerateArray().FirstOrDefault();
                            if (first.ValueKind == JsonValueKind.String)
                            {
                                return first.GetString();
                            }
                        }
                        else if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            return property.Value.GetString();
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>Deletes every subtitle file downloaded during this run. Safe to call often.</summary>
    public void DeleteAllTempFiles()
    {
        lock (_tempGate)
        {
            foreach (var path in _tempFiles)
            {
                TryDeleteFile(path);
            }

            _tempFiles.Clear();
        }

        TryDeleteDirectoryIfEmpty(_tempDirectory);
    }

    public void DeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        lock (_tempGate)
        {
            _tempFiles.Remove(path);
        }

        TryDeleteFile(path);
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

            foreach (var directory in Directory.EnumerateDirectories(root, "subtitles-*"))
            {
                if (string.Equals(directory, _tempDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Leave recent folders alone in case another Spektor window is running.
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
        _downloadHttp.Dispose();
    }
}
