using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace Spektor.Services;

/// <summary>Progress report for an optional tool download.</summary>
public sealed record ToolInstallProgress(long BytesReceived, long? TotalBytes, bool Completed = false)
{
    public double? Fraction => TotalBytes is > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes.Value, 0, 1)
        : null;
}

/// <summary>
/// Web addresses for the optional media tools and the one-click ffmpeg installer used by the
/// Install tools guide. mpv.exe and yt-dlp.exe come with Spektor (AppUpdater keeps those updated).
/// </summary>
public static class ToolSetup
{
    public const string FfmpegZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    public const string FfmpegBuildsPageUrl = "https://www.gyan.dev/ffmpeg/builds/";
    public const string WingetFfmpegCommand = "winget install -e --id Gyan.FFmpeg";
    public const string WhisperReleasesPageUrl = "https://github.com/ggml-org/whisper.cpp/releases";
    public const string OpenSubtitlesKeysPageUrl = "https://www.opensubtitles.com/consumers";
    private const long MinimumFfmpegBytes = 1_000_000;

    public static string DownloadsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Spektor",
        "downloads");

    /// <summary>
    /// Picks ffmpeg.exe and ffprobe.exe from a zip entry list. Entries must sit in a folder named
    /// "bin" (for example "ffmpeg-9.1-essentials_build/bin/ffmpeg.exe"); ffplay and other files are
    /// ignored. Pure: used by the checks too.
    /// </summary>
    public static (string? Ffmpeg, string? Ffprobe) FindFfmpegEntries(IEnumerable<string> entryNames)
    {
        string? ffmpeg = null;
        string? ffprobe = null;
        foreach (var raw in entryNames)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            var parts = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !string.Equals(parts[^2], "bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ffmpeg is null && string.Equals(parts[^1], BinaryLocator.FfmpegFileName, StringComparison.OrdinalIgnoreCase))
            {
                ffmpeg = raw;
            }
            else if (ffprobe is null && string.Equals(parts[^1], BinaryLocator.FfprobeFileName, StringComparison.OrdinalIgnoreCase))
            {
                ffprobe = raw;
            }
        }

        return (ffmpeg, ffprobe);
    }

    /// <summary>
    /// Copies ffmpeg.exe and ffprobe.exe from an ffmpeg zip (gyan.dev essentials build) into
    /// <paramref name="binDirectory"/>. Each file is written through a .part file and checked for size
    /// before it replaces the old file. Throws IOException when the zip does not hold both tools.
    /// </summary>
    public static void ExtractFfmpeg(string zipPath, string binDirectory)
    {
        Directory.CreateDirectory(binDirectory);
        using var archive = ZipFile.OpenRead(zipPath);
        var names = archive.Entries.Select(entry => entry.FullName);
        var (ffmpegName, ffprobeName) = FindFfmpegEntries(names);
        if (ffmpegName is null || ffprobeName is null)
        {
            throw new IOException("The ffmpeg archive did not contain ffmpeg.exe and ffprobe.exe in its bin folder.");
        }

        var ffmpegEntry = archive.GetEntry(ffmpegName)
            ?? throw new IOException("The ffmpeg archive could not be read. Try again.");
        var ffprobeEntry = archive.GetEntry(ffprobeName)
            ?? throw new IOException("The ffmpeg archive could not be read. Try again.");
        var ffmpegDestination = Path.Combine(binDirectory, BinaryLocator.FfmpegFileName);
        var ffprobeDestination = Path.Combine(binDirectory, BinaryLocator.FfprobeFileName);
        var ffmpegPart = ffmpegDestination + ".part";
        var ffprobePart = ffprobeDestination + ".part";
        try
        {
            ExtractToPart(ffmpegEntry, ffmpegPart, BinaryLocator.FfmpegFileName);
            ExtractToPart(ffprobeEntry, ffprobePart, BinaryLocator.FfprobeFileName);
            File.Move(ffmpegPart, ffmpegDestination, overwrite: true);
            File.Move(ffprobePart, ffprobeDestination, overwrite: true);
        }
        catch
        {
            TryDelete(ffmpegPart);
            TryDelete(ffprobePart);
            throw;
        }
    }

    /// <summary>
    /// Downloads ffmpeg-release-essentials.zip from gyan.dev, then puts ffmpeg.exe and ffprobe.exe into
    /// <paramref name="binDirectory"/>. The zip is kept in %LOCALAPPDATA%\Spektor\downloads while it is
    /// in use and removed afterwards. The download goes through a .part file.
    /// </summary>
    public static async Task InstallFfmpegAsync(
        string binDirectory,
        IProgress<ToolInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(binDirectory);
        Directory.CreateDirectory(DownloadsDirectory);
        var zipPath = Path.Combine(DownloadsDirectory, "ffmpeg-release-essentials.zip");
        var partPath = zipPath + ".part";
        TryDelete(partPath);

        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, FfmpegZipUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", "Spektor/" + AppUpdater.CurrentVersionText);

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException($"gyan.dev answered HTTP {(int)response.StatusCode}.");
            }

            var total = response.Content.Headers.ContentLength;
            progress?.Report(new ToolInstallProgress(0, total));

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                var buffer = new byte[131072];
                long received = 0;
                long lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;
                    if (received - lastReport >= 2_000_000 || (total is > 0 && received >= total.Value))
                    {
                        lastReport = received;
                        progress?.Report(new ToolInstallProgress(received, total));
                    }
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (received < MinimumFfmpegBytes)
                {
                    throw new IOException("The downloaded ffmpeg archive is too small to be valid.");
                }

                if (total is > 0 && received != total.Value)
                {
                    throw new IOException("The ffmpeg download was incomplete. Try again.");
                }

                progress?.Report(new ToolInstallProgress(received, total ?? received));
            }

            File.Move(partPath, zipPath, overwrite: true);
        }
        catch (HttpRequestException ex)
        {
            TryDelete(partPath);
            throw new IOException("Could not reach gyan.dev. Check your internet connection and try again.", ex);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw new IOException("The ffmpeg download timed out. Try again.");
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }

        try
        {
            ExtractFfmpeg(zipPath, binDirectory);
        }
        finally
        {
            TryDelete(zipPath);
        }

        progress?.Report(new ToolInstallProgress(1, 1, Completed: true));
    }

    private static void ExtractToPart(ZipArchiveEntry entry, string partPath, string fileName)
    {
        using (var source = entry.Open())
        using (var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(target);
        }

        if (new FileInfo(partPath).Length < MinimumFfmpegBytes)
        {
            throw new IOException($"The {fileName} file in the archive is too small to be valid.");
        }
    }

    private static void TryDelete(string path)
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
}
