using System.IO;
using Spektor.Models;

namespace Spektor.Services;

public sealed record BinaryResolution(
    string? MpvPath,
    string? YtDlpPath,
    string BinDirectory,
    string? FfmpegPath = null,
    string? FfprobePath = null)
{
    public bool HasMpv => !string.IsNullOrEmpty(MpvPath);
    public bool HasYtDlp => !string.IsNullOrEmpty(YtDlpPath);
    public bool AllPresent => HasMpv && HasYtDlp;
    public bool HasFfmpeg => !string.IsNullOrEmpty(FfmpegPath);
    public bool HasFfprobe => !string.IsNullOrEmpty(FfprobePath);
    public bool ConverterReady => HasFfmpeg && HasFfprobe;
}

/// <summary>
/// Finds helper executables (mpv, yt-dlp, ffmpeg, ffprobe): explicit setting first, then ./bin
/// next to Spektor.exe. ffmpeg and ffprobe also fall back to a folder on PATH.
/// </summary>
public static class BinaryLocator
{
    public const string MpvFileName = "mpv.exe";
    public const string YtDlpFileName = "yt-dlp.exe";
    public const string FfmpegFileName = "ffmpeg.exe";
    public const string FfprobeFileName = "ffprobe.exe";

    public static string BinDirectory => Path.Combine(AppContext.BaseDirectory, "bin");

    public static BinaryResolution Resolve(AppSettings settings) =>
        new(
            ResolveOne(settings.MpvPath, MpvFileName),
            ResolveOne(settings.YtDlpPath, YtDlpFileName),
            BinDirectory,
            ResolveOne(settings.FfmpegPath, FfmpegFileName, searchPath: true),
            ResolveOne(settings.FfprobePath, FfprobeFileName, searchPath: true));

    public static string? ResolveOne(string? configuredPath, string fileName, bool searchPath = false)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
            try
            {
                if (Directory.Exists(expanded))
                {
                    var fromDir = Path.Combine(expanded, fileName);
                    if (File.Exists(fromDir))
                    {
                        return Path.GetFullPath(fromDir);
                    }
                }
                else if (File.Exists(expanded))
                {
                    return Path.GetFullPath(expanded);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A bad custom path falls through to the local ./bin lookup.
            }
        }

        var local = Path.Combine(BinDirectory, fileName);
        if (File.Exists(local))
        {
            return local;
        }

        return searchPath ? FindOnPath(fileName) : null;
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawEntry in pathVariable.Split(Path.PathSeparator))
        {
            var entry = rawEntry.Trim().Trim('"');
            if (entry.Length == 0)
            {
                continue;
            }

            try
            {
                var folder = Environment.ExpandEnvironmentVariables(entry);
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                var candidate = Path.Combine(folder, fileName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Skip a malformed PATH entry and keep looking.
            }
        }

        return null;
    }
}
