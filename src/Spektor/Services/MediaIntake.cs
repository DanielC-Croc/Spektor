using System.IO;
using System.Text.RegularExpressions;

namespace Spektor.Services;

/// <summary>One ordered item produced by media intake. Local files and folder members use this shape.</summary>
public sealed record MediaQueueItem(string Location, string Title, bool IsLocal, string StreamLabel, string HostLabel);

/// <summary>Result of resolving raw user input: a local queue, one remote input, or a readable error.</summary>
public sealed class MediaIntakeResult
{
    public IReadOnlyList<MediaQueueItem> Queue { get; init; } = Array.Empty<MediaQueueItem>();
    public ClassifiedInput? Remote { get; init; }
    public string? Error { get; init; }
    public string DisplayInput { get; init; } = "";
    public int SkippedCount { get; init; }

    public bool IsValid => Error is null && (Queue.Count > 0 || Remote is not null);
}

/// <summary>
/// One intake rule for every entry point (URL bar, paste, drop, file picker, CLI, Explorer, folders):
/// local files and folders become an ordered local queue; a single link is classified for playback.
/// A real local file is accepted with any extension; mpv decides whether it can play it.
/// </summary>
public static partial class MediaIntake
{
    public static MediaIntakeResult Resolve(IReadOnlyList<string>? rawInputs)
    {
        var inputs = (rawInputs ?? Array.Empty<string>())
            .Select(CleanRaw)
            .Where(value => value.Length > 0)
            .ToList();

        if (inputs.Count == 0)
        {
            return new MediaIntakeResult { Error = "Enter or paste a link first." };
        }

        var items = new List<MediaQueueItem>();
        var remoteInputs = new List<string>();
        var errors = new List<string>();
        var skippedCount = 0;

        foreach (var raw in inputs)
        {
            if (TryResolveLocal(raw, out var localItems, out var error, out var skipped))
            {
                skippedCount += skipped;
                if (localItems.Count > 0)
                {
                    items.AddRange(localItems);
                }
                else if (!string.IsNullOrEmpty(error))
                {
                    errors.Add(error);
                }

                continue;
            }

            remoteInputs.Add(raw);
        }

        if (items.Count > 0)
        {
            if (remoteInputs.Count > 0)
            {
                return new MediaIntakeResult
                {
                    Error = "Open a link by itself, or drop local files and folders."
                };
            }

            return new MediaIntakeResult
            {
                Queue = items,
                DisplayInput = items[0].Location,
                SkippedCount = skippedCount
            };
        }

        if (remoteInputs.Count == 1)
        {
            var raw = remoteInputs[0];
            var classified = UrlInspector.Classify(raw);
            if (!classified.IsPlayable)
            {
                return new MediaIntakeResult
                {
                    Error = classified.Error ?? "That does not look like a link or an existing file.",
                    DisplayInput = raw
                };
            }

            if (classified.Kind == InputKind.LocalFile && File.Exists(classified.Location))
            {
                var single = LocalItem(classified.Location);
                return new MediaIntakeResult
                {
                    Queue = new[] { single },
                    DisplayInput = single.Location
                };
            }

            return new MediaIntakeResult
            {
                Remote = classified,
                DisplayInput = classified.Location
            };
        }

        if (remoteInputs.Count > 1)
        {
            return new MediaIntakeResult
            {
                Error = "Open one link at a time, or choose local files and folders.",
                DisplayInput = remoteInputs[0]
            };
        }

        return new MediaIntakeResult
        {
            Error = errors.FirstOrDefault() ?? "That does not look like a link or an existing file.",
            DisplayInput = inputs[0]
        };
    }

    /// <summary>Returns true when the input names a local file, a folder, or a file:// URI.</summary>
    private static bool TryResolveLocal(string raw, out List<MediaQueueItem> items, out string? error, out int skipped)
    {
        items = new List<MediaQueueItem>();
        error = null;
        skipped = 0;

        var candidate = raw;
        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
            {
                candidate = fileUri.LocalPath;
            }
            else
            {
                return false;
            }
        }
        else
        {
            candidate = ExpandLocalPath(raw);
        }

        try
        {
            if (File.Exists(candidate))
            {
                var fullPath = Path.GetFullPath(candidate);
                if (IsM3uPlaylistPath(fullPath))
                {
                    var parsed = M3uPlaylist.ParseFile(fullPath);
                    skipped = parsed.SkippedCount;
                    if (parsed.Entries.Count == 0)
                    {
                        error = parsed.Error ?? M3uPlaylist.EmptyError;
                        return true;
                    }

                    foreach (var entry in parsed.Entries)
                    {
                        if (entry.IsLocal)
                        {
                            var title = entry.Title.Length > 0 ? entry.Title : TitleFromPath(entry.Location);
                            items.Add(new MediaQueueItem(entry.Location, title, IsLocal: true, StreamLabel: "Local file", HostLabel: Path.GetDirectoryName(entry.Location) ?? ""));
                        }
                        else
                        {
                            var title = entry.Title.Length > 0 ? entry.Title : TitleFromUrl(entry.Location);
                            items.Add(new MediaQueueItem(entry.Location, title, IsLocal: false, StreamLabel: "Playlist item", HostLabel: entry.HostLabel));
                        }
                    }

                    return true;
                }

                items.Add(LocalItem(fullPath));
                return true;
            }

            if (Directory.Exists(candidate))
            {
                var fullDirectory = Path.GetFullPath(candidate);
                var files = Directory.EnumerateFiles(fullDirectory, "*", SearchOption.TopDirectoryOnly)
                    .Where(UrlInspector.IsKnownMediaExtension)
                    .OrderBy(path => Path.GetFileName(path), NaturalFileNameComparer.Instance)
                    .ToList();

                if (files.Count == 0)
                {
                    error = $"That folder has no media files: {fullDirectory}";
                }
                else
                {
                    items.AddRange(files.Select(LocalItem));
                }

                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = "That file or folder could not be read: " + ex.Message;
            return true;
        }

        // A local-looking path that does not exist is not sent to URL guessing.
        if (LooksLikeMissingLocalPath(raw))
        {
            error = "That local file or folder does not exist.";
            return true;
        }

        return false;
    }

    private static MediaQueueItem LocalItem(string fullPath)
    {
        var title = Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = Path.GetFileName(fullPath);
        }

        return new MediaQueueItem(
            fullPath,
            title,
            IsLocal: true,
            StreamLabel: "Local file",
            HostLabel: Path.GetDirectoryName(fullPath) ?? "");
    }

    /// <summary>True for an .m3u playlist file; .m3u8 is an HLS stream, not a playlist.</summary>
    public static bool IsM3uPlaylistPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return string.Equals(Path.GetExtension(path), ".m3u", StringComparison.OrdinalIgnoreCase);
    }

    private static string TitleFromPath(string path)
    {
        var title = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(title) ? Path.GetFileName(path) : title;
    }

    private static string TitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var lastSegment = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        var name = Path.GetFileNameWithoutExtension(lastSegment);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }

        return string.IsNullOrWhiteSpace(name) ? url : name;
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

    private static string ExpandLocalPath(string raw)
    {
        var expanded = raw;
        try
        {
            expanded = Environment.ExpandEnvironmentVariables(raw);
        }
        catch (ArgumentException)
        {
        }

        if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), expanded[2..]);
        }

        return expanded;
    }

    private static bool LooksLikeMissingLocalPath(string raw)
    {
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal) ||
            raw.StartsWith("./", StringComparison.Ordinal) || raw.StartsWith(@".\", StringComparison.Ordinal) ||
            raw.StartsWith("../", StringComparison.Ordinal) || raw.StartsWith(@"..\", StringComparison.Ordinal) ||
            raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith(@"~\", StringComparison.Ordinal))
        {
            return true;
        }

        if (raw.Length >= 3 && char.IsLetter(raw[0]) && raw[1] == ':' && (raw[2] == '\\' || raw[2] == '/'))
        {
            return true;
        }

        return !raw.Contains("://", StringComparison.Ordinal) &&
               !raw.Contains(' ') &&
               !raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase) &&
               !raw.Contains('.');
    }

    public sealed partial class NaturalFileNameComparer : IComparer<string>
    {
        public static readonly NaturalFileNameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = x ?? "";
            var b = y ?? "";
            var ia = 0;
            var ib = 0;
            while (ia < a.Length && ib < b.Length)
            {
                if (char.IsDigit(a[ia]) && char.IsDigit(b[ib]))
                {
                    var startA = ia;
                    var startB = ib;
                    while (ia < a.Length && char.IsDigit(a[ia]))
                    {
                        ia++;
                    }

                    while (ib < b.Length && char.IsDigit(b[ib]))
                    {
                        ib++;
                    }

                    var numberA = a.AsSpan(startA, ia - startA).TrimStart('0');
                    var numberB = b.AsSpan(startB, ib - startB).TrimStart('0');
                    if (numberA.Length != numberB.Length)
                    {
                        return numberA.Length.CompareTo(numberB.Length);
                    }

                    var numeric = numberA.SequenceCompareTo(numberB);
                    if (numeric != 0)
                    {
                        return numeric;
                    }

                    continue;
                }

                var charCompare = char.ToUpperInvariant(a[ia]).CompareTo(char.ToUpperInvariant(b[ib]));
                if (charCompare != 0)
                {
                    return charCompare;
                }

                ia++;
                ib++;
            }

            var lengthCompare = (a.Length - ia).CompareTo(b.Length - ib);
            return lengthCompare != 0 ? lengthCompare : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
