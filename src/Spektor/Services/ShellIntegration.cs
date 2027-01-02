using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Spektor.Services;

public sealed class ShellIntegrationException : Exception
{
    public ShellIntegrationException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>Small seam over HKCU so the Explorer verb can be checked with an in-memory store.</summary>
public interface IRegistryStore
{
    void SetValue(string subKey, string? name, string value);
    string? GetValue(string subKey, string? name);
    bool KeyExists(string subKey);
    void DeleteTree(string subKey);
}

public sealed class RegistryStore : IRegistryStore
{
    private const string Root = @"Software\Classes";

    private static string FullPath(string subKey) => Root + "\\" + subKey.TrimStart('\\');

    public void SetValue(string subKey, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(FullPath(subKey), writable: true)
                        ?? throw new IOException("The registry key could not be created.");
        key.SetValue(name ?? "", value, RegistryValueKind.String);
    }

    public string? GetValue(string subKey, string? name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(FullPath(subKey), writable: false);
        return key?.GetValue(name ?? "") as string;
    }

    public bool KeyExists(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(FullPath(subKey), writable: false);
        return key is not null;
    }

    public void DeleteTree(string subKey)
    {
        Registry.CurrentUser.DeleteSubKeyTree(FullPath(subKey), throwOnMissingSubKey: false);
    }
}

/// <summary>
/// Classic per-user Explorer context-menu entry ("Open in Spektor") for files, folders and folder
/// backgrounds. Writes only under HKCU\Software\Classes, so no administrator rights are needed.
/// On Windows 11 the classic entry sits under "Show more options".
/// </summary>
public sealed class ShellContextMenu
{
    public const string VerbKeyName = "OpenInSpektor";
    public const string VerbLabel = "Open in Spektor";
    public const string EditorVerbKeyName = "OpenInSpektorEditor";
    public const string EditorVerbLabel = "Open with Spektor Editor";

    private static readonly (string SubKey, string Placeholder, string Label, bool IsEditor)[] Verbs =
    {
        (@"*\shell\" + VerbKeyName, "%1", VerbLabel, false),
        (@"Directory\shell\" + VerbKeyName, "%1", VerbLabel, false),
        (@"Directory\Background\shell\" + VerbKeyName, "%V", VerbLabel, false),
        (@"*\shell\" + EditorVerbKeyName, "%1", EditorVerbLabel, true)
    };

    private readonly IRegistryStore _store;

    public ShellContextMenu(IRegistryStore? store = null)
    {
        _store = store ?? new RegistryStore();
    }

    public static IReadOnlyList<string> VerbSubKeys => Verbs.Select(v => v.SubKey).ToArray();

    public static string BuildCommand(string exePath, string placeholder)
    {
        var clean = (exePath ?? "").Trim().Trim('"');
        return $"\"{clean}\" \"{placeholder}\"";
    }

    /// <summary>Command for the file-only editor entry: "&lt;exe&gt;" --editor "%1".</summary>
    public static string BuildEditorCommand(string exePath)
    {
        var clean = (exePath ?? "").Trim().Trim('"');
        return $"\"{clean}\" --editor \"%1\"";
    }

    public void Install(string exePath)
    {
        var clean = (exePath ?? "").Trim().Trim('"');
        if (clean.Length == 0)
        {
            throw new ShellIntegrationException("Spektor.exe path is empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(clean);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ShellIntegrationException("The Spektor.exe path is not valid.", ex);
        }

        if (!File.Exists(fullPath))
        {
            throw new ShellIntegrationException("Spektor.exe was not found at " + fullPath);
        }

        try
        {
            foreach (var (subKey, placeholder, label, isEditor) in Verbs)
            {
                _store.SetValue(subKey, null, label);
                _store.SetValue(subKey, "Icon", $"\"{fullPath}\",0");
                // Explorer invokes a legacy verb once per item unless the model is Player; the
                // single-instance handoff queues every launch in the running window either way.
                _store.SetValue(subKey, "MultiSelectModel", "Player");
                _store.SetValue(
                    subKey + @"\command",
                    null,
                    isEditor ? BuildEditorCommand(fullPath) : BuildCommand(fullPath, placeholder));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            throw new ShellIntegrationException("Could not update the Explorer menu: " + ex.Message, ex);
        }

        // Explorer caches verb icons per path; tell it the exe icon changed so shortcuts and menus refresh.
        ShellIntegration.RefreshShellIcons(fullPath);
    }

    public void Uninstall()
    {
        try
        {
            foreach (var (subKey, _, _, _) in Verbs)
            {
                _store.DeleteTree(subKey);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            throw new ShellIntegrationException("Could not remove the Explorer menu: " + ex.Message, ex);
        }
    }

    public bool IsInstalled()
    {
        try
        {
            foreach (var (subKey, _, _, _) in Verbs)
            {
                if (string.IsNullOrWhiteSpace(_store.GetValue(subKey + @"\command", null)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            return false;
        }
    }

    public string? InstalledCommand
    {
        get
        {
            try
            {
                return _store.GetValue(Verbs[0].SubKey + @"\command", null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
            {
                return null;
            }
        }
    }
}

/// <summary>Tells the Windows shell to drop cached icons for Spektor.exe and its context-menu verbs.</summary>
public static class ShellIntegration
{
    private const int ShcneAssocChanged = 0x08000000;
    private const int ShcneUpdateItem = 0x00002000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfIdList = 0x0000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string? item1, string? item2);

    /// <summary>Asks Explorer to refresh the file icon of <paramref name="exePath"/> (default: the running exe)
    /// and reload shell extension and association icons. Safe to call at startup; it never throws.</summary>
    public static void RefreshShellIcons(string? exePath = null)
    {
        try
        {
            var path = (string.IsNullOrWhiteSpace(exePath) ? Environment.ProcessPath : exePath)?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                SHChangeNotify(ShcneUpdateItem, ShcnfPathW, path, null);
            }

            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, null, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }
}
