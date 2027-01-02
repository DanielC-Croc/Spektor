using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Shell;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Taskbar jump list with quick tasks and the most recent local files.</summary>
public static class JumpListService
{
    public const string OpenFileFlag = "--open-file";
    public const string OpenFolderFlag = "--open-folder";
    private const int MaxRecentItems = 5;
    private static string? _lastKey;

    public static void Update(IEnumerable<TitleStateEntry>? recent)
    {
        try
        {
            if (Application.Current is null)
            {
                return;
            }

            var jumpList = new JumpList
            {
                ShowFrequentCategory = false,
                ShowRecentCategory = false
            };
            jumpList.JumpItems.Add(new JumpTask
            {
                Title = "Open a file\u2026",
                Description = "Choose a video, audio or image file",
                Arguments = OpenFileFlag
            });
            jumpList.JumpItems.Add(new JumpTask
            {
                Title = "Open a folder\u2026",
                Description = "Play every video in a folder as a playlist",
                Arguments = OpenFolderFlag
            });

            var count = 0;
            foreach (var entry in recent ?? Array.Empty<TitleStateEntry>())
            {
                if (count >= MaxRecentItems)
                {
                    break;
                }

                if (!entry.IsLocal || string.IsNullOrWhiteSpace(entry.Location))
                {
                    continue;
                }

                string path;
                try
                {
                    path = Path.GetFullPath(entry.Location);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (!File.Exists(path))
                {
                    continue;
                }

                var title = string.IsNullOrWhiteSpace(entry.Title) ? Path.GetFileName(path) : entry.Title.Trim();
                if (title.Length > 60)
                {
                    title = title[..57] + "\u2026";
                }

                jumpList.JumpItems.Add(new JumpTask
                {
                    Title = title,
                    Description = path,
                    Arguments = $"{OpenFileFlag} \"{path}\"",
                    CustomCategory = "Recent",
                    WorkingDirectory = Path.GetDirectoryName(path) ?? ""
                });
                count++;
            }

            // Saving the resume position raises change events every few seconds; skip the shell call when nothing changed.
            var key = (Environment.ProcessPath ?? "") + "|" + string.Join("\u001f", jumpList.JumpItems.OfType<JumpTask>().Select(task => task.Arguments));
            if (string.Equals(key, _lastKey, StringComparison.Ordinal))
            {
                return;
            }

            JumpList.SetJumpList(Application.Current, jumpList);
            _lastKey = key;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or COMException or UnauthorizedAccessException
            or ArgumentException or IOException)
        {
            // The jump list is optional; never let it block startup or playback.
        }
    }
}
