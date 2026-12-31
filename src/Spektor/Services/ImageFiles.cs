using System.IO;

namespace Spektor.Services;

/// <summary>Raw inputs split into images for the image viewer and everything else for the player.</summary>
public sealed record ImageInputSplit(IReadOnlyList<string> ImageFiles, IReadOnlyList<string> OtherInputs);

/// <summary>
/// Image file rules for the image viewer: which extensions open as images, and how inputs from
/// the file picker, drops and Explorer split between the image queue and the video player.
/// </summary>
public static class ImageFiles
{
    public static readonly string[] SupportedExtensions =
    {
        ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".svg"
    };

    public const string DialogPattern = "*.png;*.jpg;*.jpeg;*.jfif;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.webp;*.svg";
    public const string DialogFilter = "Image files|" + DialogPattern + "|All files (*.*)|*.*";

    public static bool IsSupportedImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True for SVG files. The viewer draws them itself and they cannot be edited.</summary>
    public static bool IsSvg(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Existing image files go to the image viewer. A folder goes to the image viewer only when it holds
    /// images and no video or audio files (then its images are added in natural file-name order). Media
    /// folders, non-image files, links, playlists and missing paths stay with the player, unchanged.
    /// </summary>
    public static ImageInputSplit SplitInputs(IEnumerable<string>? rawInputs)
    {
        var images = new List<string>();
        var others = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawInputs ?? Array.Empty<string>())
        {
            var text = CleanRaw(raw);
            if (text.Length == 0)
            {
                continue;
            }

            string candidate;
            try
            {
                candidate = Path.GetFullPath(text);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                others.Add(raw);
                continue;
            }

            try
            {
                if (File.Exists(candidate))
                {
                    if (IsSupportedImage(candidate))
                    {
                        if (seen.Add(candidate))
                        {
                            images.Add(candidate);
                        }
                    }
                    else
                    {
                        others.Add(raw);
                    }

                    continue;
                }

                if (Directory.Exists(candidate))
                {
                    var files = Directory.EnumerateFiles(candidate, "*", SearchOption.TopDirectoryOnly).ToList();
                    if (files.Any(UrlInspector.IsKnownMediaExtension))
                    {
                        // A media folder: the player expands it the same way as before.
                        others.Add(raw);
                        continue;
                    }

                    var found = files
                        .Where(IsSupportedImage)
                        .OrderBy(path => Path.GetFileName(path), MediaIntake.NaturalFileNameComparer.Instance)
                        .ToList();
                    if (found.Count == 0)
                    {
                        others.Add(raw);
                        continue;
                    }

                    foreach (var file in found)
                    {
                        var fullPath = Path.GetFullPath(file);
                        if (seen.Add(fullPath))
                        {
                            images.Add(fullPath);
                        }
                    }

                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                others.Add(raw);
                continue;
            }

            others.Add(raw);
        }

        return new ImageInputSplit(images, others);
    }

    private static string CleanRaw(string? raw)
    {
        var value = (raw ?? "").Trim();
        while (value.Length >= 2 &&
               ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            value = value[1..^1].Trim();
        }

        return value;
    }
}
