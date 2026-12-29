using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>
/// Popup guide opened from Settings > Media tool paths. Shows which optional tools are present,
/// offers a one-click ffmpeg install into the bin folder, and links to the download pages for
/// whisper-server.exe and OpenSubtitles.
/// </summary>
public partial class ToolsGuideWindow : Window
{
    private const string DefaultFfmpegActionText =
        "Install to bin folder downloads ffmpeg-release-essentials.zip from gyan.dev and copies ffmpeg.exe and ffprobe.exe into the bin folder. It works at once, with no restart. The winget command installs ffmpeg on PATH instead; restart Spektor after it finishes.";

    private const string DefaultWhisperActionText =
        "whisper-server.exe is not included. Put it and its DLL files in the bin folder, then pick Download model in Settings > Speech captions. The model download also works before the engine is installed.";

    private readonly AppSettings _settings;
    private CancellationTokenSource? _installCts;
    private bool _installing;

    public ToolsGuideWindow(AppSettings settings)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);
        _settings = settings;

        BinHintText.Text = $"Files go into Spektor's bin folder: {BinaryLocator.BinDirectory}";
        FfmpegActionText.Text = DefaultFfmpegActionText;
        WhisperActionText.Text = DefaultWhisperActionText;
        RefreshStatus();

        Activated += (_, _) =>
        {
            if (!_installing)
            {
                RefreshStatus();
            }
        };
        Closing += (_, _) =>
        {
            try
            {
                _installCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        Loaded += (_, _) => CloseButton.Focus();
    }

    private void RefreshStatus()
    {
        var binaries = BinaryLocator.Resolve(_settings);
        FfmpegStatusText.Text =
            $"ffmpeg.exe: {Describe(binaries.FfmpegPath)}\nffprobe.exe: {Describe(binaries.FfprobePath)}";

        var whisper = SpeechSetup.ResolveServerPath(_settings);
        WhisperStatusText.Text = SpeechSetup.IsServerPresent(_settings)
            ? $"Found · {whisper}"
            : $"Not found · expected at {whisper} (keep its DLL files in the same folder)";

        IncludedToolsText.Text =
            $"mpv.exe: {Describe(binaries.MpvPath)}\nyt-dlp.exe: {Describe(binaries.YtDlpPath)}";
    }

    private static string Describe(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "Not found" : $"Found · {path}";

    private async void InstallFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        if (_installing)
        {
            return;
        }

        _installing = true;
        InstallFfmpegButton.IsEnabled = false;
        InstallFfmpegButton.Content = "Downloading…";
        FfmpegProgressBar.Visibility = Visibility.Visible;
        FfmpegProgressBar.IsIndeterminate = false;
        FfmpegProgressBar.Value = 0;
        FfmpegActionText.Text = "Starting the ffmpeg download from gyan.dev…";
        WhisperActionText.Text = DefaultWhisperActionText;

        var cts = new CancellationTokenSource();
        _installCts = cts;
        var progress = new Progress<ToolInstallProgress>(report =>
        {
            if (!_installing)
            {
                return;
            }

            if (report.Completed)
            {
                FfmpegProgressBar.IsIndeterminate = false;
                FfmpegProgressBar.Value = 100;
                FfmpegActionText.Text = "Download finished. Copying ffmpeg.exe and ffprobe.exe into the bin folder…";
                return;
            }

            var receivedMb = report.BytesReceived / (1024.0 * 1024.0);
            if (report.Fraction is { } fraction)
            {
                FfmpegProgressBar.IsIndeterminate = false;
                FfmpegProgressBar.Value = fraction * 100.0;
                var totalMb = report.TotalBytes is > 0 ? $"{report.TotalBytes.Value / (1024.0 * 1024.0):0} MB" : "?";
                FfmpegActionText.Text = $"Downloading ffmpeg: {receivedMb:0} MB of {totalMb}";
            }
            else
            {
                FfmpegProgressBar.IsIndeterminate = true;
                FfmpegActionText.Text = $"Downloading ffmpeg: {receivedMb:0} MB";
            }
        });

        var succeeded = false;
        try
        {
            await ToolSetup.InstallFfmpegAsync(BinaryLocator.BinDirectory, progress, cts.Token);
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            FfmpegActionText.Text = "The ffmpeg install was cancelled. The partial download was removed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or NotSupportedException)
        {
            FfmpegActionText.Text = "ffmpeg install failed: " + ex.Message;
        }
        finally
        {
            _installing = false;
            _installCts = null;
            cts.Dispose();
            FfmpegProgressBar.Visibility = Visibility.Collapsed;
            InstallFfmpegButton.IsEnabled = true;
            InstallFfmpegButton.Content = "Install to bin folder (about 115 MB)";
        }

        if (succeeded)
        {
            FfmpegActionText.Text = "Installed ffmpeg.exe and ffprobe.exe in the bin folder. They work now; no restart is needed. Close this window and Settings with Save settings to keep any other changes.";
            RefreshStatus();
        }
    }

    private void FfmpegPage_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl(ToolSetup.FfmpegBuildsPageUrl, FfmpegActionText);
    }

    private void CopyWinget_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ToolSetup.WingetFfmpegCommand);
            FfmpegActionText.Text = "Copied the winget command. Paste it in a terminal and run it, then restart Spektor. winget installs ffmpeg and adds it to PATH; no admin rights are needed for the user scope.";
        }
        catch (ExternalException)
        {
            FfmpegActionText.Text = "Could not copy to the clipboard. Try again, or run this in a terminal: " + ToolSetup.WingetFfmpegCommand;
        }
    }

    private void WhisperPage_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl(ToolSetup.WhisperReleasesPageUrl, WhisperActionText);
    }

    private void OpenSubtitles_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl(ToolSetup.OpenSubtitlesKeysPageUrl, OpenSubtitlesActionText);
    }

    private void OpenBin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(BinaryLocator.BinDirectory);
            var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            startInfo.ArgumentList.Add(BinaryLocator.BinDirectory);
            Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            FfmpegActionText.Text = "Could not open the bin folder: " + ex.Message;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        FfmpegActionText.Text = DefaultFfmpegActionText;
        WhisperActionText.Text = DefaultWhisperActionText;
        OpenSubtitlesActionText.Text = string.Empty;
        RefreshStatus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static void OpenUrl(string url, TextBlock? feedback)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            if (feedback is not null)
            {
                feedback.Text = "Could not open the browser. Use this address: " + url;
            }
        }
    }
}
