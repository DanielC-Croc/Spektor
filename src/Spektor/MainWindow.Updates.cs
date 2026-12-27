using System.IO;
using System.Net.Http;
using System.Text.Json;
using Spektor.Services;
using Spektor.Views;

namespace Spektor;

public partial class MainWindow
{
    private CancellationTokenSource? _updateCts;
    private AvailableUpdate? _readyUpdate;
    private bool _autoUpdateCheckStarted;

    // =====================================================================
    // Auto-update: check GitHub after startup, download, install when the app closes
    // =====================================================================

    private void StartAutoUpdateCheck()
    {
        if (!_settings.AutoUpdateEnabled || _autoUpdateCheckStarted)
        {
            return;
        }

        if (!AppUpdater.IsInstalledCopy(out _))
        {
            PlaybackDiagnostics.Log("update", "automatic updates stay off: this copy is not the setup install");
            return;
        }

        _autoUpdateCheckStarted = true;
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        _ = RunAutoUpdateCheckAsync(_updateCts.Token);
    }

    private void StopAutoUpdate()
    {
        _autoUpdateCheckStarted = false;
        _readyUpdate = null;
        try
        {
            _updateCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyAutoUpdateSetting()
    {
        if (_settings.AutoUpdateEnabled)
        {
            StartAutoUpdateCheck();
        }
        else
        {
            StopAutoUpdate();
        }
    }

    private async Task RunAutoUpdateCheckAsync(CancellationToken token)
    {
        try
        {
            // Let the window settle first: startup playback and drawing come before the network check.
            await Task.Delay(TimeSpan.FromSeconds(4), token).ConfigureAwait(true);
            var result = await AppUpdater.CheckLatestAsync(token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !_settings.AutoUpdateEnabled)
            {
                return;
            }

            if (result.HasError)
            {
                PlaybackDiagnostics.Log("update", "check failed: " + result.Error);
                return;
            }

            if (!result.HasUpdate || result.NewerVersion is null)
            {
                PlaybackDiagnostics.Log("update", $"up to date ({AppUpdater.CurrentVersionText})");
                return;
            }

            var versionText = AppUpdater.FormatVersion(result.NewerVersion);
            PlaybackDiagnostics.Log("update", $"new version {versionText} found; downloading {result.SetupName}");
            var setupPath = await AppUpdater.DownloadSetupAsync(
                result.SetupUrl, result.SetupName, AppUpdater.UpdatesDirectory, token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !_settings.AutoUpdateEnabled)
            {
                return;
            }

            _readyUpdate = new AvailableUpdate(result.NewerVersion, setupPath, result.Notes);
            PlaybackDiagnostics.Log("update", $"update {versionText} is ready: {setupPath}");
            ShowToast($"Spektor {versionText} is ready. It installs when you close Spektor.", 8);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException)
        {
            PlaybackDiagnostics.Log("update", "check or download failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Called at the end of shutdown, after settings, resume state and projects are flushed. Saves the
    /// release notes for the What's new window and starts the hidden script that installs the new
    /// setup over the current version, checks the new version and then removes old leftover files.
    /// </summary>
    private void LaunchReadyUpdateOnExit()
    {
        var ready = _readyUpdate;
        if (ready is null || !_settings.AutoUpdateEnabled)
        {
            return;
        }

        if (!AppUpdater.IsInstalledCopy(out var installDirectory) || installDirectory.Length == 0)
        {
            return;
        }

        if (!File.Exists(ready.SetupPath))
        {
            return;
        }

        var versionText = AppUpdater.FormatVersion(ready.Version);
        AppUpdater.WritePendingChangelog(AppUpdater.UpdatesDirectory, versionText, ready.Notes);
        if (AppUpdater.LaunchApplyScript(installDirectory, ready.SetupPath, ready.Version))
        {
            PlaybackDiagnostics.Log("update", $"installer script started for {versionText}");
        }
        else
        {
            PlaybackDiagnostics.Log("update", "installer script could not start");
        }
    }

    /// <summary>Shows the release notes saved by the last update once the new version is running.</summary>
    private void ShowPendingUpdateChangelog()
    {
        var notes = AppUpdater.ConsumePendingChangelog(AppUpdater.CurrentVersionText);
        if (string.IsNullOrWhiteSpace(notes))
        {
            return;
        }

        var dialog = new WhatsNewWindow(AppUpdater.CurrentVersionText, notes) { Owner = this };
        dialog.ShowDialog();
        FocusKeyboardSurface();
    }
}
