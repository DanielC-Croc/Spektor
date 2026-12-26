using System.IO;
using System.Text;

namespace Spektor.Services;

/// <summary>
/// Writes timestamped playback diagnostics to %LOCALAPPDATA%\Spektor\logs\playback.log.
/// The log holds response times (mpv IPC, file loads, seeks, UI dispatch) and cache counters
/// so a stutter can be traced to the player, the disk or the UI. It never throws.
/// yt-dlp lookups and their verbose errors go to yt-dlp.log in the same folder.
/// </summary>
public static class PlaybackDiagnostics
{
    private const long MaxBytes = 2_000_000;
    private static readonly object Sync = new();
    private static int _writes;

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Spektor",
        "logs");

    public static string LogPath => Path.Combine(LogDirectory, "playback.log");

    public static string YtDlpLogPath => Path.Combine(LogDirectory, "yt-dlp.log");

    public static void Log(string category, string message)
    {
        var text = (message ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        if (text.Length > 600)
        {
            text = text[..599] + "…";
        }

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{category}] {text}";
        Append(LogPath, line);
    }

    /// <summary>
    /// Appends one yt-dlp diagnostic entry to yt-dlp.log. Line breaks are kept so verbose
    /// yt-dlp output stays readable. Long entries are trimmed.
    /// </summary>
    public static void LogYtDlp(string message)
    {
        var text = (message ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Length > 12000)
        {
            text = text[..12000] + "\n…";
        }

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var lines = text.Split('\n');
        var builder = new StringBuilder();
        builder.Append(stamp).Append(" [yt-dlp] ").Append(lines[0]);
        for (var i = 1; i < lines.Length; i++)
        {
            builder.Append(Environment.NewLine).Append("    ").Append(lines[i]);
        }

        Append(YtDlpLogPath, builder.ToString());
    }

    private static void Append(string path, string text)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDirectory);
                var writes = ++_writes;
                if ((writes % 250) == 0 || path == YtDlpLogPath)
                {
                    RotateIfNeeded(path);
                }

                File.AppendAllText(path, text + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Diagnostics must never disturb playback.
        }
    }

    private static void RotateIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= MaxBytes)
            {
                return;
            }

            var old = path + ".old";
            if (File.Exists(old))
            {
                File.Delete(old);
            }

            File.Move(path, old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }
    }
}
