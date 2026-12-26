using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>One saved editor project: the main-video parts, clips and layers of a video, stored in the app cache.</summary>
public sealed class EditorProjectFile
{
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public string Fingerprint { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public long SourceLength { get; set; }
    public string SavedAtUtc { get; set; } = "";
    /// <summary>Legacy version 1 clip marks. Read from old files only; never written or restored.</summary>
    public double? InPoint { get; set; }
    public double? OutPoint { get; set; }
    public CropSettings? WorkingCrop { get; set; }
    public List<EditorClip> Clips { get; set; } = new();
    public List<EditorLayer> Layers { get; set; } = new();

    /// <summary>Main-track parts. Null in version 1 files, where the whole source was the main track.</summary>
    public List<EditorMainSegment>? MainSegments { get; set; }
}

public sealed record EditorProjectCleanupResult(int Kept, int Relocated, int Missing, int Removed, int Total);

/// <summary>
/// Stores editor projects (clips and layers) under %LOCALAPPDATA%\Spektor\editor-projects, keyed by a content
/// fingerprint. The fingerprint is constant when the video is moved or renamed, so a moved video finds its clips again.
/// The original video file is never changed.
/// </summary>
public static class EditorProjectStore
{
    public const int FingerprintChunkBytes = 256 * 1024;

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v", ".wmv", ".ts", ".mts", ".m2ts", ".flv", ".mpg", ".mpeg",
        ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".mka"
    };

    private static readonly HashSet<string> SkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "$recycle.bin", "program files", "program files (x86)", "programdata", "appdata",
        "system volume information", "recovery", "perflogs", "msocache", "config.msi", "node_modules", ".git",
        "$windows.~bt", "$windows.~ws", "intel", "amd", "nvidia"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spektor", "editor-projects");

    public static string CachePathFor(string fingerprint, string? cacheDirectory = null) =>
        Path.Combine(string.IsNullOrWhiteSpace(cacheDirectory) ? CacheDirectory : cacheDirectory, SanitizeKey(fingerprint) + ".json");

    private static string SanitizeKey(string fingerprint)
    {
        var cleaned = new string((fingerprint ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return cleaned.Length == 0 ? "unknown" : cleaned;
    }

    /// <summary>
    /// Content id of a media file: SHA-256 over its length and up to three 256 KiB slices (start, middle, end).
    /// The same bytes give the same id after a move or rename. Empty when the file cannot be read.
    /// </summary>
    public static string ComputeFingerprint(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return "";
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.RandomAccess);
            var length = stream.Length;
            if (length <= 0)
            {
                return "";
            }

            using var sha = SHA256.Create();
            var lengthBytes = BitConverter.GetBytes(length);
            sha.TransformBlock(lengthBytes, 0, lengthBytes.Length, null, 0);
            var chunk = (int)Math.Min(FingerprintChunkBytes, length);
            var buffer = new byte[chunk];
            var offsets = new[] { 0L, Math.Max(0, length / 2 - chunk / 2), Math.Max(0, length - chunk) };
            foreach (var offset in offsets)
            {
                stream.Position = offset;
                var read = 0;
                while (read < chunk)
                {
                    var got = stream.Read(buffer, read, chunk - read);
                    if (got <= 0)
                    {
                        break;
                    }

                    read += got;
                }

                sha.TransformBlock(buffer, 0, read, null, 0);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return "";
        }
    }

    /// <summary>
    /// True when a saved project differs from a pristine editor session: it has clips, layers, an emptied main
    /// track, or a main-video part that is not the untouched full source. Legacy projects without main parts
    /// only qualify through their clips or layers.
    /// </summary>
    public static bool HasRestorableProject(EditorProjectFile? saved, double duration)
    {
        if (saved is null)
        {
            return false;
        }

        if (saved.Clips.Count > 0 || saved.Layers.Count > 0)
        {
            return true;
        }

        if (saved.MainSegments is null)
        {
            return false;
        }

        if (saved.MainSegments.Count != 1)
        {
            return true;
        }

        var part = saved.MainSegments[0];
        return part is null || Math.Abs(part.StartSeconds) > 0.0005 || Math.Abs(part.EndSeconds - duration) > 0.0005 ||
               Math.Abs(part.SourceStartSeconds - part.StartSeconds) > 0.0005;
    }

    public static EditorProjectFile? Load(string fingerprint, string? cacheDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        try
        {
            var path = CachePathFor(fingerprint, cacheDirectory);
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var entry = JsonSerializer.Deserialize<EditorProjectFile>(json, JsonOptions);
            if (entry is null || !string.Equals(entry.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            entry.Clips ??= new List<EditorClip>();
            entry.Layers ??= new List<EditorLayer>();
            if (entry.Version < 3 && entry.MainSegments is not null)
            {
                // Version 2 parts played the matching source range, so source start equals timeline start.
                foreach (var segment in entry.MainSegments)
                {
                    if (segment is not null)
                    {
                        segment.SourceStartSeconds = segment.StartSeconds;
                    }
                }

                entry.Version = EditorProjectFile.CurrentVersion;
            }

            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static bool Save(EditorProjectFile entry, string? cacheDirectory = null)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Fingerprint))
        {
            return false;
        }

        try
        {
            var directory = string.IsNullOrWhiteSpace(cacheDirectory) ? CacheDirectory : cacheDirectory;
            Directory.CreateDirectory(directory);
            var path = CachePathFor(entry.Fingerprint, directory);
            var temp = path + ".tmp";
            var json = JsonSerializer.Serialize(entry, JsonOptions);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    public static void Delete(string fingerprint, string? cacheDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return;
        }

        TryDeleteFile(CachePathFor(fingerprint, cacheDirectory));
    }

    /// <summary>
    /// Startup cache check. For each saved project:
    /// - the recorded video path still exists with the same fingerprint: keep it;
    /// - the path is missing: look for the same content on the old drive (same length, then fingerprint) and update the
    ///   path when found; when it is not found the entry is kept as missing, still keyed by its content fingerprint, so
    ///   opening the moved or copied video later (on any drive) restores it;
    /// - the file exists but its content changed, or the entry is unreadable: delete the cache entry (an entry that
    ///   cannot be read right now is kept, because a locked file is not a different video).
    /// </summary>
    public static EditorProjectCleanupResult CleanupOnStartup(
        string? cacheDirectory = null,
        IEnumerable<string>? searchRoots = null,
        int maxCandidatesPerEntry = 4000,
        double maxSearchSeconds = 4.0)
    {
        var directory = string.IsNullOrWhiteSpace(cacheDirectory) ? CacheDirectory : cacheDirectory;
        if (!Directory.Exists(directory))
        {
            return new EditorProjectCleanupResult(0, 0, 0, 0, 0);
        }

        var kept = 0;
        var relocated = 0;
        var missing = 0;
        var removed = 0;
        var total = 0;
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new EditorProjectCleanupResult(0, 0, 0, 0, 0);
        }

        foreach (var file in files)
        {
            total++;
            EditorProjectFile? entry = null;
            try
            {
                entry = JsonSerializer.Deserialize<EditorProjectFile>(File.ReadAllText(file), JsonOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
            }

            if (entry is null || string.IsNullOrWhiteSpace(entry.Fingerprint) || string.IsNullOrWhiteSpace(entry.SourcePath))
            {
                TryDeleteFile(file);
                removed++;
                continue;
            }

            var fingerprint = entry.Fingerprint;
            if (File.Exists(entry.SourcePath))
            {
                var current = ComputeFingerprint(entry.SourcePath);
                if (current.Length == 0 || string.Equals(current, fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    // Unreadable right now (locked or IO error): keep the project instead of guessing it changed.
                    kept++;
                    continue;
                }

                // The recorded file changed into a different video, so the old project no longer belongs to it.
                TryDeleteFile(file);
                removed++;
                continue;
            }

            var moved = TryRelocate(entry, searchRoots, maxCandidatesPerEntry, maxSearchSeconds);
            if (moved is not null)
            {
                entry.SourcePath = moved;
                try
                {
                    entry.SourceLength = new FileInfo(moved).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                if (Save(entry, directory))
                {
                    relocated++;
                    continue;
                }
            }

            // Not found on the old drive: keep the entry under its content fingerprint. Opening the moved or copied
            // video later (any folder, any drive) finds this project by content; storage stays a few KB per video.
            missing++;
        }

        return new EditorProjectCleanupResult(kept, relocated, missing, removed, total);
    }

    private static string? TryRelocate(EditorProjectFile entry, IEnumerable<string>? searchRoots, int maxCandidates, double maxSeconds)
    {
        var roots = new List<string>();
        if (searchRoots is not null)
        {
            roots.AddRange(searchRoots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)));
        }

        if (roots.Count == 0)
        {
            var oldRoot = Path.GetPathRoot(entry.SourcePath);
            if (!string.IsNullOrWhiteSpace(oldRoot) && Directory.Exists(oldRoot))
            {
                roots.Add(oldRoot);
            }
            else
            {
                roots.AddRange(DefaultSearchRoots());
            }
        }

        var stopwatch = Stopwatch.StartNew();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (FindInRoot(entry, root, maxCandidates, maxSeconds, stopwatch) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static IEnumerable<string> DefaultSearchRoots()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var drive in drives)
        {
            var ready = false;
            try
            {
                ready = drive.IsReady && drive.DriveType == DriveType.Fixed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (ready)
            {
                yield return drive.RootDirectory.FullName;
            }
        }
    }

    private static string? FindInRoot(EditorProjectFile entry, string root, int maxCandidates, double maxSeconds, Stopwatch stopwatch)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var checkedCandidates = 0;
        var visited = 0;
        while (stack.Count > 0)
        {
            if (checkedCandidates >= maxCandidates || stopwatch.Elapsed.TotalSeconds >= maxSeconds)
            {
                return null;
            }

            var directory = stack.Pop();
            string[] subdirectories;
            string[] files;
            try
            {
                subdirectories = Directory.GetDirectories(directory);
                files = Directory.GetFiles(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (++visited > 200_000 || stopwatch.Elapsed.TotalSeconds >= maxSeconds)
                {
                    return null;
                }

                if (!MediaExtensions.Contains(Path.GetExtension(file)))
                {
                    continue;
                }

                long length;
                try
                {
                    length = new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (entry.SourceLength > 0 && length != entry.SourceLength)
                {
                    continue;
                }

                checkedCandidates++;
                if (string.Equals(ComputeFingerprint(file), entry.Fingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }

                if (checkedCandidates >= maxCandidates)
                {
                    return null;
                }
            }

            foreach (var subdirectory in subdirectories)
            {
                try
                {
                    var attributes = File.GetAttributes(subdirectory);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden)) != 0)
                    {
                        continue;
                    }

                    if (SkipDirectoryNames.Contains(Path.GetFileName(subdirectory)))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                stack.Push(subdirectory);
            }
        }

        return null;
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
}
