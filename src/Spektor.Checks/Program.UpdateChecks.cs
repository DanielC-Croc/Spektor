using System.IO;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    private static Task AppUpdaterChecks()
    {
        // Version tags
        Check(AppUpdater.TryParseTag("v1.2.3", out var tagVersion) && tagVersion.Equals(new Version(1, 2, 3)), "tag v1.2.3 parses");
        Check(AppUpdater.TryParseTag("1.2.3.4", out var fourPart) && AppUpdater.FormatVersion(fourPart) == "1.2.3", "a four-part tag keeps major.minor.build");
        Check(AppUpdater.TryParseTag("v2.0", out var twoPart) && twoPart.Equals(new Version(2, 0, 0)), "a two-part tag fills zero");
        Check(AppUpdater.TryParseTag("v1.1.0-beta.1", out var suffix) && suffix.Equals(new Version(1, 1, 0)), "a prerelease suffix is ignored in a tag");
        Check(!AppUpdater.TryParseTag("latest", out _), "a non-version tag is skipped");
        Check(!AppUpdater.TryParseTag("", out _), "an empty tag is skipped");

        // Newer comparison
        var current = new Version(1, 0, 0);
        Check(AppUpdater.IsNewer(new Version(1, 1, 0), current), "1.1.0 is newer than 1.0.0");
        Check(AppUpdater.IsNewer(new Version(1, 0, 1), current), "1.0.1 is newer than 1.0.0");
        Check(AppUpdater.IsNewer(new Version(2, 0, 0), new Version(1, 9, 9)), "a major bump is newer");
        Check(!AppUpdater.IsNewer(current, current), "equal versions are not newer");
        Check(!AppUpdater.IsNewer(new Version(1, 0, 0), new Version(1, 0, 1)), "an older version is not newer");

        // Release list parsing
        var json = """
        [
          { "tag_name": "v1.1.0", "draft": false, "prerelease": false, "body": "first notes",
            "assets": [ { "name": "Spektor-1.1.0_setup.exe", "browser_download_url": "https://example.test/Spektor-1.1.0_setup.exe" } ] },
          { "tag_name": "v1.2.0-beta", "draft": false, "prerelease": true, "body": "beta notes",
            "assets": [ { "name": "Spektor-1.2.0_setup.exe", "browser_download_url": "https://example.test/beta.exe" } ] },
          { "tag_name": "v1.2.0", "draft": false, "prerelease": false, "body": "second notes",
            "assets": [ { "name": "Spektor-1.0.0-win-x64.zip", "browser_download_url": "https://example.test/x.zip" },
                        { "name": "Spektor-1.2.0_setup.exe", "browser_download_url": "https://example.test/Spektor-1.2.0_setup.exe" } ] },
          { "tag_name": "v1.0.0", "draft": false, "prerelease": false, "body": "old notes",
            "assets": [ { "name": "Spektor-1.0.0_setup.exe", "browser_download_url": "https://example.test/old.exe" } ] }
        ]
        """;
        var parsed = AppUpdater.ParseReleases(json, current);
        Check(!parsed.HasError, "the release list parses without error");
        Check(parsed.HasUpdate && parsed.NewerVersion is not null && parsed.NewerVersion.Equals(new Version(1, 2, 0)), "the newest release with a setup asset is the target");
        Check(parsed.SetupName == "Spektor-1.2.0_setup.exe" && parsed.SetupUrl == "https://example.test/Spektor-1.2.0_setup.exe", "the setup asset is chosen for the target release");
        Check(parsed.Notes == "first notes\n\nsecond notes", "notes join the newer release bodies, oldest first: " + parsed.Notes.Replace("\n", "\\n"));

        var upToDate = AppUpdater.ParseReleases(json, new Version(1, 2, 0));
        Check(!upToDate.HasUpdate && !upToDate.HasError, "the same version finds no update");

        var pendingAsset = AppUpdater.ParseReleases("""
        [ { "tag_name": "v1.3.0", "draft": false, "prerelease": false, "body": "notes without a setup file", "assets": [] } ]
        """, current);
        Check(!pendingAsset.HasError && !pendingAsset.HasUpdate, "a release without a setup asset is not offered yet");

        var draft = AppUpdater.ParseReleases("""
        [ { "tag_name": "v9.9.9", "draft": true, "prerelease": false, "body": "draft", "assets": [ { "name": "Spektor-9.9.9_setup.exe", "browser_download_url": "https://example.test/d.exe" } ] } ]
        """, current);
        Check(!draft.HasError && !draft.HasUpdate, "drafts are ignored");

        var badJson = AppUpdater.ParseReleases("not json", current);
        Check(badJson.HasError && !badJson.HasUpdate, "bad JSON reports an error");

        var apiError = AppUpdater.ParseReleases("{\"message\":\"API rate limit exceeded\"}", current);
        Check(apiError.HasError && !apiError.HasUpdate, "an API error object reports an error");

        // Changelog helpers
        var changelog = "# Changelog\n\n## [1.1.0] - 2026-12-27\n\n### **Highlights**\n\n·\t**Auto-update.** It checks GitHub.\n\n## [1.0.0] - 2026-12-26\n\nFirst release.\n";
        var section = AppUpdater.ExtractChangelogSection(changelog, "1.1.0");
        Check(section is not null && section.Contains("Auto-update", StringComparison.Ordinal) && !section.Contains("First release", StringComparison.Ordinal), "a changelog section stops at the next version");
        Check(AppUpdater.ExtractChangelogSection(changelog, "1.0.0")?.Contains("First release", StringComparison.Ordinal) == true, "the 1.0.0 changelog section is found");
        Check(AppUpdater.ExtractChangelogSection(changelog, "9.9.9") is null, "a missing version returns no changelog section");

        var text = AppUpdater.MarkdownToText("### **Highlights**\n\n·\t**Auto-update.** It checks `GitHub`.\n\n- second item\n");
        Check(!text.Contains('#') && !text.Contains("**") && !text.Contains('`'), "markdown markers are removed: " + text.Replace("\n", "\\n"));
        Check(text.Contains("•  Auto-update. It checks GitHub.", StringComparison.Ordinal), "a bullet becomes plain text");
        Check(text.Contains("Highlights", StringComparison.Ordinal), "heading text is kept");

        // Installed-copy detection
        Check(AppUpdater.IsInstalledLocation(@"C:\Programs\Spektor", @"c:\programs\spektor\"), "the installed location is case-insensitive and ignores a trailing slash");
        Check(!AppUpdater.IsInstalledLocation(@"C:\Programs\Spektor", @"C:\Programs\Spektor-1.1.0"), "different folders are not the installed location");
        Check(!AppUpdater.IsInstalledLocation(@"C:\Programs\Spektor", null), "a missing registry value is not installed");

        // Apply script
        var script = AppUpdater.BuildApplyScript(
            @"C:\Users\O'Brien\AppData\Local\Spektor\updates",
            @"C:\Users\O'Brien\AppData\Local\Programs\Spektor",
            @"C:\updates\Spektor-1.2.0_setup.exe",
            4242,
            "1.2.0.0");
        Check(script.Contains("O''Brien", StringComparison.Ordinal), "single quotes in paths are escaped for PowerShell");
        Check(script.Contains("'/S /D=' + $installDir", StringComparison.Ordinal), "the apply script installs the setup silently over the current folder");
        Check(!script.Contains("Uninstall.exe", StringComparison.Ordinal), "the apply script does not run the uninstaller");
        Check(!script.Contains("bin-backup", StringComparison.Ordinal), "an in-place install needs no bin backup");
        Check(script.Contains("Get-Process -Id 4242", StringComparison.Ordinal), "the apply script waits for the old process");
        Check(script.Contains("Spektor.dll", StringComparison.Ordinal) && script.Contains("$expectedVersion = '1.2.0.0'", StringComparison.Ordinal), "the apply script checks the installed version after setup");
        Check(script.Contains("install-files.txt", StringComparison.Ordinal), "the apply script reads the install file list");
        Check(script.Contains("Remove-Item -LiteralPath $old -Force", StringComparison.Ordinal), "the apply script removes old files not in the new version");
        Check(script.Contains("installing.lock", StringComparison.Ordinal), "the apply script writes the update lock");
        Check(script.IndexOf("Start-Process -FilePath $setup", StringComparison.Ordinal) < script.IndexOf("foreach ($entry in $oldFiles)", StringComparison.Ordinal), "old-file cleanup runs only after the setup");
        Check(script.IndexOf("$installedVersion -eq $expectedVersion", StringComparison.Ordinal) < script.IndexOf("foreach ($entry in $oldFiles)", StringComparison.Ordinal), "old-file cleanup runs only after the new version is confirmed");

        // Pending changelog and lock files
        using var dir = new TempDir("updater");
        var changelogPath = Path.Combine(dir.Path, "CHANGELOG.md");
        File.WriteAllText(changelogPath, changelog);

        Check(AppUpdater.ConsumePendingChangelog(dir.Path, "1.2.0", null) is null, "no pending changelog returns null");

        Check(AppUpdater.WritePendingChangelog(dir.Path, "1.2.0", "release notes text"), "the pending changelog writes");
        var notes = AppUpdater.ConsumePendingChangelog(dir.Path, "1.2.0", null);
        Check(notes == "release notes text", "the pending changelog returns the saved notes");
        Check(!File.Exists(AppUpdater.PendingChangelogPath(dir.Path)), "the pending changelog is deleted after one read");

        AppUpdater.WritePendingChangelog(dir.Path, "1.2.0", "should not show");
        Check(AppUpdater.ConsumePendingChangelog(dir.Path, "1.1.0", null) is null, "notes for another version are not shown");
        Check(!File.Exists(AppUpdater.PendingChangelogPath(dir.Path)), "a mismatched pending changelog is deleted");

        AppUpdater.WritePendingChangelog(dir.Path, "1.1.0", "");
        var fallback = AppUpdater.ConsumePendingChangelog(dir.Path, "1.1.0", changelogPath);
        Check(fallback is not null && fallback.Contains("Auto-update", StringComparison.Ordinal), "an empty release body falls back to the bundled CHANGELOG.md");

        var lockPath = AppUpdater.UpdateLockPath(dir.Path);
        Check(!AppUpdater.HasRecentUpdateLock(lockPath), "no lock file means no update in progress");
        File.WriteAllText(lockPath, "updating");
        Check(AppUpdater.HasRecentUpdateLock(lockPath), "a fresh lock means an update is in progress");
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddMinutes(-10));
        Check(!AppUpdater.HasRecentUpdateLock(lockPath), "an old lock is ignored");

        // Settings default
        Check(new AppSettings().AutoUpdateEnabled, "auto-update is on by default");
        var settings = new AppSettings { AutoUpdateEnabled = false };
        settings.Normalize();
        Check(!settings.AutoUpdateEnabled && !settings.Clone().AutoUpdateEnabled, "the auto-update toggle survives normalize and clone");

        return Task.CompletedTask;
    }
}
