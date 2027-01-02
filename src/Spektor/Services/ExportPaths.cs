using System.IO;

namespace Spektor.Services;

/// <summary>
/// Default export folders. Every export goes under C:\Videos\Spektor:
/// exports\ for normal player, converter and image exports, clips\ for clips cut in Editor Mode.
/// The user can point the root somewhere else in Settings (ExportFolder).
/// </summary>
public static class ExportPaths
{
    public const string DefaultRoot = @"C:\Videos\Spektor";

    /// <summary>The base folder. Empty or invalid settings fall back to C:\Videos\Spektor.</summary>
    public static string Root(string? configuredRoot)
    {
        var value = (configuredRoot ?? "").Trim().Trim('"');
        if (value.Length == 0)
        {
            return DefaultRoot;
        }

        try
        {
            value = Environment.ExpandEnvironmentVariables(value);
            if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
            {
                value = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), value[2..]);
            }

            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return DefaultRoot;
        }
    }

    public static string ExportsDirectory(string? configuredRoot) => Path.Combine(Root(configuredRoot), "exports");

    public static string ClipsDirectory(string? configuredRoot) => Path.Combine(Root(configuredRoot), "clips");

    /// <summary>Returns the exports folder, creating it when needed. Null when the folder cannot be created.</summary>
    public static string? EnsureExports(string? configuredRoot) => TryEnsure(ExportsDirectory(configuredRoot));

    /// <summary>Returns the clips folder, creating it when needed. Null when the folder cannot be created.</summary>
    public static string? EnsureClips(string? configuredRoot) => TryEnsure(ClipsDirectory(configuredRoot));

    private static string? TryEnsure(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
