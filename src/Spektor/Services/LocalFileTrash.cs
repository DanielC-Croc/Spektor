using System.Globalization;
using System.IO;

namespace Spektor.Services;

/// <summary>One local file that left its folder and can still be put back.</summary>
public sealed record PendingFileDelete(string OriginalPath, string StagedPath, string DisplayName);

/// <summary>
/// Undo window for a deleted local file. <see cref="Stage"/> moves the file into a hidden app trash
/// folder so Undo can move it back; <see cref="Discard"/> deletes the staged copy for good when the
/// undo toast ends without an Undo. Nothing here touches the Windows Recycle Bin.
/// </summary>
public static class LocalFileTrash
{
    public static string TrashRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Spektor",
        "trash");

    /// <summary>Moves a file out of its folder into the app trash folder. Throws when the file is missing or locked.</summary>
    public static PendingFileDelete Stage(string path, string? trashRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("No file path was given.", nameof(path));
        }

        var original = Path.GetFullPath(path);
        if (!File.Exists(original))
        {
            throw new FileNotFoundException("The file is no longer at that location.", original);
        }

        var root = string.IsNullOrWhiteSpace(trashRoot) ? TrashRoot : Path.GetFullPath(trashRoot);
        var name = Path.GetFileName(original);
        var folder = Path.Combine(
            root,
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var staged = Path.Combine(folder, name);
        try
        {
            File.Move(original, staged);
        }
        catch
        {
            RemoveStagingFolder(staged);
            throw;
        }

        return new PendingFileDelete(original, staged, name);
    }

    /// <summary>
    /// Undo: moves the staged copy back to its original path and returns the path it now has. A newer
    /// file with the same name is never overwritten: the restored file gets " (restored)" in its name.
    /// </summary>
    public static string Restore(PendingFileDelete item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!File.Exists(item.StagedPath))
        {
            throw new FileNotFoundException("The deleted copy is no longer there.", item.StagedPath);
        }

        var target = item.OriginalPath;
        var folder = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        if (File.Exists(target))
        {
            target = UniqueRestorePath(target);
        }

        File.Move(item.StagedPath, target, overwrite: false);
        RemoveStagingFolder(item.StagedPath);
        return target;
    }

    /// <summary>Ends the undo window: deletes the staged copy. Failures are ignored because the file is already gone for the user.</summary>
    public static void Discard(PendingFileDelete item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            if (File.Exists(item.StagedPath))
            {
                File.Delete(item.StagedPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        RemoveStagingFolder(item.StagedPath);
    }

    /// <summary>
    /// Deletes staged copies left behind by an earlier run that ended before the undo window closed.
    /// Returns the number of staged files removed.
    /// </summary>
    public static int PurgeStale(string? trashRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(trashRoot) ? TrashRoot : Path.GetFullPath(trashRoot);
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var removed = 0;
        try
        {
            foreach (var folder in Directory.GetDirectories(root))
            {
                try
                {
                    foreach (var file in Directory.GetFiles(folder))
                    {
                        File.Delete(file);
                        removed++;
                    }

                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return removed;
    }

    private static string UniqueRestorePath(string original)
    {
        var folder = Path.GetDirectoryName(original) ?? "";
        var name = Path.GetFileNameWithoutExtension(original);
        var extension = Path.GetExtension(original);
        for (var i = 1; i < 10000; i++)
        {
            var suffix = i == 1 ? " (restored)" : $" (restored {i})";
            var candidate = Path.Combine(folder, name + suffix + extension);
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(folder, name + " (restored " + Guid.NewGuid().ToString("N")[..8] + ")" + extension);
    }

    private static void RemoveStagingFolder(string stagedPath)
    {
        try
        {
            var folder = Path.GetDirectoryName(stagedPath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0)
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }
}
