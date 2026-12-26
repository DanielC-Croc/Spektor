using System.IO;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static Task LocalFileTrashChecks()
    {
        using var dir = new TempDir("trash");
        var trash = Path.Combine(dir.Path, "trash-root");
        var videos = Path.Combine(dir.Path, "videos");
        Directory.CreateDirectory(videos);
        var a = Path.Combine(videos, "clip one.mp4");
        File.WriteAllText(a, "video-bytes");

        // Delete: the file leaves its folder at once, the staged copy waits for Undo.
        var pending = LocalFileTrash.Stage(a, trash);
        Check(!File.Exists(a), "a staged delete removes the file from its folder");
        Check(File.Exists(pending.StagedPath), "the staged copy exists for undo");
        Equal("clip one.mp4", pending.DisplayName, "a pending delete keeps the file name");
        Equal("video-bytes", File.ReadAllText(pending.StagedPath), "the staged copy keeps the bytes");
        Check(pending.StagedPath.StartsWith(trash, StringComparison.OrdinalIgnoreCase), "the staged copy lives under the trash root");

        // Undo: file is back where it was, staging folder is gone.
        var restored = LocalFileTrash.Restore(pending);
        Equal(a, restored, "undo restores the original path when it is free");
        Check(File.Exists(a), "undo puts the file back in its folder");
        Equal("video-bytes", File.ReadAllText(a), "undo keeps the bytes");
        Check(!Directory.Exists(Path.GetDirectoryName(pending.StagedPath)!), "undo removes the staging folder");

        // No undo: the staged copy is deleted for good.
        var discarded = LocalFileTrash.Stage(a, trash);
        LocalFileTrash.Discard(discarded);
        Check(!File.Exists(a) && !File.Exists(discarded.StagedPath), "discard removes the staged copy after the undo window");
        Check(!Directory.Exists(Path.GetDirectoryName(discarded.StagedPath)!), "discard removes the staging folder");

        // A newer file with the same name is never overwritten by an Undo.
        File.WriteAllText(a, "old");
        var pendingB = LocalFileTrash.Stage(a, trash);
        File.WriteAllText(a, "new");
        var restoredB = LocalFileTrash.Restore(pendingB);
        Equal("new", File.ReadAllText(a), "undo leaves the newer file with the same name untouched");
        Equal(Path.Combine(videos, "clip one (restored).mp4"), restoredB, "undo names the restored file with a suffix");
        Equal("old", File.ReadAllText(restoredB), "the restored copy keeps the deleted bytes");
        File.WriteAllText(Path.Combine(videos, "clip one (restored).mp4"), "taken");
        var pendingC = LocalFileTrash.Stage(a, trash);
        File.WriteAllText(a, "taken too");
        var restoredC = LocalFileTrash.Restore(pendingC);
        Equal(Path.Combine(videos, "clip one (restored 2).mp4"), restoredC, "a second name clash takes the next suffix");
        Equal("new", File.ReadAllText(restoredC), "the second restored copy keeps the deleted bytes");

        // Leftovers from an earlier run are removed at startup.
        var stale = LocalFileTrash.Stage(restoredC, trash);
        Equal(1, LocalFileTrash.PurgeStale(trash), "purge removes staged files left from an earlier run");
        Check(!File.Exists(stale.StagedPath) && !Directory.Exists(Path.GetDirectoryName(stale.StagedPath)!), "purge removes the stale staging folder");
        Equal(0, LocalFileTrash.PurgeStale(trash), "purge on an empty trash folder removes nothing");

        // Missing files fail cleanly.
        var missing = false;
        try
        {
            LocalFileTrash.Stage(Path.Combine(videos, "gone.mp4"), trash);
        }
        catch (FileNotFoundException)
        {
            missing = true;
        }

        Check(missing, "deleting a file that is already gone fails cleanly");

        return Task.CompletedTask;
    }
}
