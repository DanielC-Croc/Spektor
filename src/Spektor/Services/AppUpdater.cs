using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Spektor.Services;

/// <summary>An update that is downloaded and ready to install when Spektor closes.</summary>
public sealed record AvailableUpdate(Version Version, string SetupPath, string Notes);

/// <summary>Result of asking GitHub for releases newer than the running version.</summary>
public sealed record UpdateCheckResult(
    Version CurrentVersion,
    Version? NewerVersion,
    string TagName,
    string SetupName,
    string SetupUrl,
    string Notes,
    string Error)
{
    public bool HasUpdate => NewerVersion is not null && SetupUrl.Length > 0 && Error.Length == 0;
    public bool HasError => Error.Length > 0;
}

/// <summary>
/// GitHub release check, installer download, "What's new" notes and the script that updates the
/// installed copy when Spektor closes. The new setup installs over the current version (no uninstall
/// first), so a failed setup leaves the old app in place. User data in %LOCALAPPDATA%\Spektor and
/// extra tools in the install bin folder (for example ffmpeg.exe) are left alone. Only after the new
/// version is confirmed does the script remove old files that are not part of the new version.
/// </summary>
public static class AppUpdater
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/DanielC-Croc/Spektor/releases?per_page=30";
    public const string ReleasesPageUrl = "https://github.com/DanielC-Croc/Spektor/releases";
    public const string InstallRegistryKey = @"HKEY_CURRENT_USER\Software\Spektor";
    public const string InstallRegistryValue = "InstallDir";
    public const string PendingChangelogFileName = "pending-changelog.json";
    public const string ApplyScriptFileName = "apply-update.ps1";
    public const string ApplyLogFileName = "apply-update.log";
    public const string UpdateLockFileName = "installing.lock";
    private const string UserAgentText = "Spektor-Updater";
    private const long MinimumInstallerBytes = 1_000_000;

    private static readonly JsonSerializerOptions ChangelogJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // =====================================================================
    // Version helpers (pure)
    // =====================================================================

    /// <summary>Version of the running Spektor.exe (from the assembly version, for example 1.1.0).</summary>
    public static Version CurrentVersion => NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version);

    public static string CurrentVersionText => FormatVersion(CurrentVersion);

    public static Version NormalizeVersion(Version? version) => new(
        Math.Max(0, version?.Major ?? 0),
        Math.Max(0, version?.Minor ?? 0),
        Math.Max(0, version?.Build ?? 0));

    public static string FormatVersion(Version version) =>
        $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

    /// <summary>Parses a release tag such as "v1.1.0", "1.1.0.0" or "v1.2" (a suffix like -beta is ignored).</summary>
    public static bool TryParseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        var text = (tag ?? "").Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            text = text[1..].Trim();
        }

        if (text.Length == 0)
        {
            return false;
        }

        var cut = text.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0)
        {
            text = text[..cut];
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0)
            {
                return false;
            }

            if (i < 3)
            {
                numbers[i] = value;
            }
        }

        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public static bool IsNewer(Version candidate, Version current) => CompareVersions(candidate, current) > 0;

    private static int CompareVersions(Version a, Version b)
    {
        var result = a.Major.CompareTo(b.Major);
        if (result != 0)
        {
            return result;
        }

        result = a.Minor.CompareTo(b.Minor);
        return result != 0 ? result : Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
    }

    // =====================================================================
    // Release list parsing (pure)
    // =====================================================================

    /// <summary>
    /// Reads the GitHub /releases JSON array. Drafts, prereleases and tags that are not newer than
    /// <paramref name="current"/> are ignored. The newest release that has a setup asset becomes the
    /// target; the notes join every newer release body, oldest first.
    /// </summary>
    public static UpdateCheckResult ParseReleases(string json, Version current)
    {
        current = NormalizeVersion(current);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Failed(current, "GitHub sent a release list that Spektor could not read.");
            }

            var releases = new List<ReleaseEntry>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (GetBool(item, "draft") || GetBool(item, "prerelease"))
                {
                    continue;
                }

                var tag = GetString(item, "tag_name") ?? "";
                if (!TryParseTag(tag, out var version) || !IsNewer(version, current))
                {
                    continue;
                }

                var body = GetString(item, "body") ?? "";
                var expected = $"Spektor-{FormatVersion(version)}_setup.exe";
                string? setupName = null;
                string? setupUrl = null;
                if (item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        if (asset.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var name = GetString(asset, "name") ?? "";
                        var url = GetString(asset, "browser_download_url") ?? "";
                        if (name.Length == 0 || url.Length == 0)
                        {
                            continue;
                        }

                        if (string.Equals(name, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            setupName = name;
                            setupUrl = url;
                            break;
                        }

                        if (setupName is null && name.EndsWith("_setup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            setupName = name;
                            setupUrl = url;
                        }
                    }
                }

                releases.Add(new ReleaseEntry(version, tag, body, setupName, setupUrl));
            }

            if (releases.Count == 0)
            {
                return new UpdateCheckResult(current, null, "", "", "", "", "");
            }

            var notes = string.Join("\n\n", releases
                .OrderBy(entry => entry.Version.Major)
                .ThenBy(entry => entry.Version.Minor)
                .ThenBy(entry => Math.Max(0, entry.Version.Build))
                .Select(entry => (entry.Body ?? "").Trim())
                .Where(body => body.Length > 0));

            var target = releases
                .Where(entry => entry.SetupUrl is not null)
                .OrderByDescending(entry => entry.Version.Major)
                .ThenByDescending(entry => entry.Version.Minor)
                .ThenByDescending(entry => Math.Max(0, entry.Version.Build))
                .FirstOrDefault();
            if (target?.SetupUrl is null || target.SetupName is null)
            {
                // A newer release exists but its setup file is not uploaded yet: wait for a later check.
                return new UpdateCheckResult(current, null, "", "", "", notes, "");
            }

            return new UpdateCheckResult(
                current, target.Version, target.Tag, target.SetupName, target.SetupUrl, notes, "");
        }
        catch (JsonException)
        {
            return Failed(current, "GitHub sent a release list that Spektor could not read.");
        }
    }

    private static UpdateCheckResult Failed(Version current, string message) =>
        new(current, null, "", "", "", "", message);

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private sealed record ReleaseEntry(Version Version, string Tag, string Body, string? SetupName, string? SetupUrl);

    // =====================================================================
    // Changelog text (pure)
    // =====================================================================

    /// <summary>Returns the body of one version section from CHANGELOG.md (heading line excluded).</summary>
    public static string? ExtractChangelogSection(string? changelogMarkdown, string version)
    {
        if (string.IsNullOrWhiteSpace(changelogMarkdown) || string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var wanted = version.Trim().TrimStart('v', 'V');
        var lines = changelogMarkdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("## ", StringComparison.Ordinal))
            {
                continue;
            }

            var heading = line[3..].Trim();
            string headingVersion;
            if (heading.StartsWith('['))
            {
                var close = heading.IndexOf(']');
                headingVersion = close > 1 ? heading[1..close].Trim() : "";
            }
            else
            {
                var space = heading.IndexOf(' ');
                headingVersion = space > 0 ? heading[..space].Trim() : heading;
            }

            if (!string.Equals(headingVersion, wanted, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var builder = new StringBuilder();
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (lines[j].TrimStart().StartsWith("## ", StringComparison.Ordinal))
                {
                    break;
                }

                builder.AppendLine(lines[j]);
            }

            var section = builder.ToString().Trim();
            return section.Length > 0 ? section : null;
        }

        return null;
    }

    /// <summary>Turns the small markdown used in release notes into plain text for the What's new window.</summary>
    public static string MarkdownToText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "";
        }

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var builder = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                var heading = trimmed.TrimStart('#');
                if (heading.StartsWith(' '))
                {
                    heading = heading[1..];
                }

                line = heading.Trim();
            }
            else if (trimmed.StartsWith('·'))
            {
                line = "•  " + trimmed.TrimStart('·', '\t', ' ');
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                line = "•  " + trimmed[2..].TrimStart();
            }

            line = line.Replace("**", "").Replace("`", "");
            builder.AppendLine(line);
        }

        var text = builder.ToString();
        while (text.Contains("\n\n\n", StringComparison.Ordinal))
        {
            text = text.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
        }

        return text.Trim();
    }

    // =====================================================================
    // Paths and state
    // =====================================================================

    public static string UpdatesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spektor", "updates");

    public static string BundledChangelogPath => Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md");

    public static string PendingChangelogPath(string updatesDir) => Path.Combine(updatesDir, PendingChangelogFileName);

    public static string UpdateLockPath(string updatesDir) => Path.Combine(updatesDir, UpdateLockFileName);

    /// <summary>True while the apply script is replacing the app (or for 3 minutes after a crash).</summary>
    public static bool HasRecentUpdateLock(string lockPath)
    {
        try
        {
            if (!File.Exists(lockPath))
            {
                return false;
            }

            return File.GetLastWriteTimeUtc(lockPath) > DateTime.UtcNow.AddMinutes(-3);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsUpdateInProgress() => HasRecentUpdateLock(UpdateLockPath(UpdatesDirectory));

    /// <summary>True when the running exe sits in the folder the setup installer recorded for this user.</summary>
    public static bool IsInstalledLocation(string? exeDirectory, string? registryInstallDirectory)
    {
        if (string.IsNullOrWhiteSpace(exeDirectory) || string.IsNullOrWhiteSpace(registryInstallDirectory))
        {
            return false;
        }

        try
        {
            var a = Path.GetFullPath(exeDirectory.Trim().Trim('"'))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(registryInstallDirectory.Trim().Trim('"'))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// True for the setup install (%LOCALAPPDATA%\Programs\Spektor by default): the exe folder matches
    /// the InstallDir registry value and holds Uninstall.exe. Portable and zip copies return false.
    /// </summary>
    public static bool IsInstalledCopy(out string installDirectory)
    {
        installDirectory = "";
        try
        {
            var exePath = Environment.ProcessPath;
            var exeDirectory = string.IsNullOrWhiteSpace(exePath) ? "" : Path.GetDirectoryName(exePath) ?? "";
            if (exeDirectory.Length == 0)
            {
                return false;
            }

            var registryDirectory = Registry.GetValue(InstallRegistryKey, InstallRegistryValue, null) as string;
            if (!IsInstalledLocation(exeDirectory, registryDirectory))
            {
                return false;
            }

            if (!File.Exists(Path.Combine(exeDirectory, "Uninstall.exe")))
            {
                return false;
            }

            installDirectory = exeDirectory;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // =====================================================================
    // Pending changelog (shown once after an update)
    // =====================================================================

    public static bool WritePendingChangelog(string updatesDir, string version, string? notes)
    {
        try
        {
            Directory.CreateDirectory(updatesDir);
            var file = new PendingChangelogFile { Version = version, Notes = notes ?? "" };
            File.WriteAllText(PendingChangelogPath(updatesDir), JsonSerializer.Serialize(file, ChangelogJsonOptions));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads and deletes pending-changelog.json. Notes are returned only when the saved version matches
    /// <paramref name="currentVersion"/> (the update really ran). An empty release body falls back to the
    /// bundled CHANGELOG.md section for the version.
    /// </summary>
    public static string? ConsumePendingChangelog(string updatesDir, string currentVersion, string? bundledChangelogPath)
    {
        var path = PendingChangelogPath(updatesDir);
        string json;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            json = File.ReadAllText(path);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        PendingChangelogFile? file;
        try
        {
            file = JsonSerializer.Deserialize<PendingChangelogFile>(json, ChangelogJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (file is null)
        {
            return null;
        }

        var saved = (file.Version ?? "").Trim().TrimStart('v', 'V');
        var running = (currentVersion ?? "").Trim().TrimStart('v', 'V');
        if (saved.Length == 0 || !string.Equals(saved, running, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var notes = (file.Notes ?? "").Trim();
        if (notes.Length == 0 && !string.IsNullOrWhiteSpace(bundledChangelogPath))
        {
            try
            {
                if (File.Exists(bundledChangelogPath))
                {
                    notes = ExtractChangelogSection(File.ReadAllText(bundledChangelogPath), running) ?? "";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes = "";
            }
        }

        return notes.Length > 0 ? notes : null;
    }

    public static string? ConsumePendingChangelog(string currentVersion) =>
        ConsumePendingChangelog(UpdatesDirectory, currentVersion, BundledChangelogPath);

    private sealed class PendingChangelogFile
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "";

        [JsonPropertyName("notes")]
        public string Notes { get; set; } = "";
    }

    // =====================================================================
    // GitHub check and download
    // =====================================================================

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        })
        {
            Timeout = timeout
        };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgentText);
        return http;
    }

    /// <summary>Asks the GitHub API for releases. Never throws for network or JSON errors; see Error.</summary>
    public static async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken = default)
    {
        var current = CurrentVersion;
        try
        {
            using var http = CreateHttpClient(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var message = (int)response.StatusCode == 403
                    ? "GitHub refused the check for now (rate limit). Try again later."
                    : $"GitHub answered HTTP {(int)response.StatusCode}.";
                return Failed(current, message);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseReleases(json, current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return Failed(current, "The update check timed out. Check your internet connection and try again.");
        }
        catch (HttpRequestException)
        {
            return Failed(current, "Could not reach GitHub. Check your internet connection and try again.");
        }
    }

    /// <summary>Downloads the setup installer into <paramref name="updatesDir"/> through a .part file.</summary>
    public static async Task<string> DownloadSetupAsync(
        string url,
        string fileName,
        string updatesDir,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(updatesDir);
        var safeName = Path.GetFileName(fileName ?? "");
        if (safeName.Length == 0)
        {
            throw new IOException("The release has no setup file name.");
        }

        foreach (var old in Directory.GetFiles(updatesDir, "Spektor-*"))
        {
            TryDelete(old);
        }

        var finalPath = Path.Combine(updatesDir, safeName);
        var partPath = finalPath + ".part";
        TryDelete(partPath);

        using var http = CreateHttpClient(TimeSpan.FromMinutes(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"GitHub answered HTTP {(int)response.StatusCode} when Spektor tried to download the installer.");
        }

        var total = response.Content.Headers.ContentLength;
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
            var buffer = new byte[131072];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (received < MinimumInstallerBytes)
            {
                throw new IOException("The downloaded installer is too small to be valid.");
            }

            if (total is > 0 && received != total.Value)
            {
                throw new IOException("The installer download was incomplete.");
            }
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }

        File.Move(partPath, finalPath, overwrite: true);
        return finalPath;
    }

    private static void TryDelete(string path)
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

    // =====================================================================
    // Apply script (uninstall silently, install the new setup, restore extra bin tools)
    // =====================================================================

    /// <summary>
    /// PowerShell script text that runs after Spektor exits. Pure: used by the checks too. It installs
    /// the new setup over the current version, checks that Spektor.dll reports the expected version,
    /// and only then removes files from the previous install-files.txt that are not in the new list.
    /// </summary>
    public static string BuildApplyScript(string updatesDir, string installDir, string setupPath, int processId, string expectedVersion)
    {
        var script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        script.AppendLine("$updates = " + Quote(updatesDir));
        script.AppendLine("$installDir = " + Quote(installDir));
        script.AppendLine("$setup = " + Quote(setupPath));
        script.AppendLine("$expectedVersion = " + Quote(expectedVersion));
        script.AppendLine("$log = Join-Path $updates " + Quote(ApplyLogFileName));
        script.AppendLine("$lock = Join-Path $updates " + Quote(UpdateLockFileName));
        script.AppendLine("$fileList = Join-Path $installDir 'install-files.txt'");
        script.AppendLine("function Write-Log([string]$text) {");
        script.AppendLine("    Add-Content -LiteralPath $log -Value ('[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $text)");
        script.AppendLine("}");
        script.AppendLine("Write-Log " + Quote($"update started for process {processId}"));
        script.AppendLine("$oldFiles = @()");
        script.AppendLine("$hadOldList = $false");
        script.AppendLine("if (Test-Path -LiteralPath $fileList) {");
        script.AppendLine("    $oldFiles = @(Get-Content -LiteralPath $fileList)");
        script.AppendLine("    $hadOldList = $true");
        script.AppendLine("}");
        script.AppendLine("$deadline = (Get-Date).AddSeconds(60)");
        script.AppendLine($"while ((Get-Process -Id {processId} -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {{");
        script.AppendLine("    Start-Sleep -Milliseconds 250");
        script.AppendLine("}");
        script.AppendLine($"if (Get-Process -Id {processId} -ErrorAction SilentlyContinue) {{");
        script.AppendLine("    Write-Log 'old process is still running; stopping it'");
        script.AppendLine($"    Stop-Process -Id {processId} -Force -ErrorAction SilentlyContinue");
        script.AppendLine("    Start-Sleep -Milliseconds 500");
        script.AppendLine("}");
        script.AppendLine("Set-Content -LiteralPath $lock -Value 'updating'");
        script.AppendLine("Write-Log 'installing the new version over the current one'");
        script.AppendLine("Start-Process -FilePath $setup -ArgumentList ('/S /D=' + $installDir) -Wait");
        script.AppendLine("Write-Log 'install finished'");
        script.AppendLine("$dll = Join-Path $installDir 'Spektor.dll'");
        script.AppendLine("$installedVersion = ''");
        script.AppendLine("if (Test-Path -LiteralPath $dll) {");
        script.AppendLine("    $installedVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dll).FileVersion");
        script.AppendLine("}");
        script.AppendLine("if ($installedVersion -eq $expectedVersion) {");
        script.AppendLine("    Write-Log ('update finished: version ' + $installedVersion)");
        script.AppendLine("    if ($hadOldList -and (Test-Path -LiteralPath $fileList)) {");
        script.AppendLine("        $newFiles = @{}");
        script.AppendLine("        Get-Content -LiteralPath $fileList | ForEach-Object {");
        script.AppendLine("            $entry = \"$_\".Trim()");
        script.AppendLine("            if ($entry.Length -gt 0) { $newFiles[$entry.ToLowerInvariant()] = $true }");
        script.AppendLine("        }");
        script.AppendLine("        $removed = 0");
        script.AppendLine("        foreach ($entry in $oldFiles) {");
        script.AppendLine("            $name = \"$entry\".Trim()");
        script.AppendLine("            if ($name.Length -eq 0) { continue }");
        script.AppendLine("            if ($name.StartsWith('\\') -or $name.StartsWith('/') -or $name.Contains(':') -or $name.Contains('..')) { continue }");
        script.AppendLine("            if ($newFiles.ContainsKey($name.ToLowerInvariant())) { continue }");
        script.AppendLine("            $old = Join-Path $installDir $name");
        script.AppendLine("            if (Test-Path -LiteralPath $old) {");
        script.AppendLine("                Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue");
        script.AppendLine("                $removed++");
        script.AppendLine("            }");
        script.AppendLine("        }");
        script.AppendLine("        Write-Log ('removed {0} old file(s) not in the new version' -f $removed)");
        script.AppendLine("    } else {");
        script.AppendLine("        Write-Log 'no file list from the previous version; skipped old-file cleanup'");
        script.AppendLine("    }");
        script.AppendLine("    Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue");
        script.AppendLine("} else {");
        script.AppendLine("    Write-Log ('update failed: Spektor.dll reports version [{0}], expected {1}. The previous version stays in place.' -f $installedVersion, $expectedVersion)");
        script.AppendLine("}");
        script.AppendLine("Remove-Item -LiteralPath $lock -Force -ErrorAction SilentlyContinue");
        return script.ToString();
    }

    private static string Quote(string? value) => "'" + (value ?? "").Replace("'", "''") + "'";

    /// <summary>Writes apply-update.ps1 and starts it hidden. It waits for this process to exit first.</summary>
    public static bool LaunchApplyScript(string installDir, string setupPath, Version targetVersion)
    {
        try
        {
            var updatesDir = UpdatesDirectory;
            Directory.CreateDirectory(updatesDir);
            var scriptPath = Path.Combine(updatesDir, ApplyScriptFileName);
            var expectedVersion = FormatVersion(NormalizeVersion(targetVersion)) + ".0";
            var script = BuildApplyScript(updatesDir, installDir, setupPath, Environment.ProcessId, expectedVersion);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = updatesDir
            };
            return Process.Start(startInfo) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
