using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Spektor.Services;

/// <summary>One saved image edit project: the source identity and the complete non-destructive edit state.</summary>
public sealed class ImageEditProjectFile
{
    public int Version { get; set; } = 1;
    public string SourcePath { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string SavedAtUtc { get; set; } = "";
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public ImageEditState State { get; set; } = new();
}

/// <summary>
/// Stores image editor projects under %LOCALAPPDATA%\Spektor\image-projects, keyed by a content fingerprint
/// (SHA-256 over the file length and up to three 256 KiB slices). The same bytes keep the same project after a
/// move or rename. The original image is never changed by saving a project.
/// </summary>
public static class ImageEditProjectStore
{
    public const int FingerprintChunkBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spektor", "image-projects");

    private static string DirectoryFor(string? cacheDirectory) =>
        string.IsNullOrWhiteSpace(cacheDirectory) ? CacheDirectory : cacheDirectory;

    /// <summary>Cache file path for a fingerprint; the key is sanitized to letters and digits.</summary>
    public static string PathFor(string fingerprint, string? cacheDirectory = null)
    {
        var cleaned = new string((fingerprint ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (cleaned.Length == 0)
        {
            cleaned = "unknown";
        }

        return Path.Combine(DirectoryFor(cacheDirectory), cleaned + ".json");
    }

    /// <summary>
    /// Content id of an image: SHA-256 over its length and up to three 256 KiB slices (start, middle, end),
    /// identical to the pattern used by the video editor project store. Empty when the file cannot be read.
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

    public static string Serialize(ImageEditProjectFile project) => JsonSerializer.Serialize(project, JsonOptions);

    public static ImageEditProjectFile? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ImageEditProjectFile>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Reads the saved project for a fingerprint. Returns null when missing, corrupt or for different image dimensions.</summary>
    public static ImageEditProjectFile? Load(string fingerprint, int sourceWidth, int sourceHeight, string? cacheDirectory = null)
    {
        try
        {
            var path = PathFor(fingerprint, cacheDirectory);
            if (!File.Exists(path))
            {
                return null;
            }

            var project = TryDeserialize(File.ReadAllText(path));
            if (project?.State is null)
            {
                return null;
            }

            if (project.SourceWidth != sourceWidth || project.SourceHeight != sourceHeight)
            {
                return null;
            }

            if (!string.Equals(project.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            ImageEditMath.Normalize(project.State, sourceWidth, sourceHeight);
            return project;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Writes the project atomically. Returns the saved file path.</summary>
    public static string Save(string sourcePath, string fingerprint, int sourceWidth, int sourceHeight, ImageEditState state, string? cacheDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            fingerprint = "path-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(sourcePath ?? "")))).ToLowerInvariant()[..24];
        }

        var normalized = state.Clone();
        ImageEditMath.Normalize(normalized, sourceWidth, sourceHeight);
        var project = new ImageEditProjectFile
        {
            Version = 1,
            SourcePath = sourcePath ?? "",
            Fingerprint = fingerprint,
            SavedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            SourceWidth = sourceWidth,
            SourceHeight = sourceHeight,
            State = normalized
        };

        var directory = DirectoryFor(cacheDirectory);
        Directory.CreateDirectory(directory);
        var path = PathFor(fingerprint, directory);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, Serialize(project));
        File.Move(tempPath, path, overwrite: true);
        return path;
    }

    /// <summary>Removes the saved project for a fingerprint. Returns true when a file was removed.</summary>
    public static bool Delete(string fingerprint, string? cacheDirectory = null)
    {
        try
        {
            var path = PathFor(fingerprint, cacheDirectory);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
