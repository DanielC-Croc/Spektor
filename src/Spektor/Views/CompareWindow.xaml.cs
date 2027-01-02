using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>
/// Side-by-side playback of the original file and an exported file. Each side runs its own mpv process
/// on its own IPC pipe. The export is muted so the two sound tracks do not echo.
/// </summary>
public partial class CompareWindow : Window
{
    private sealed class Side
    {
        public string Path = "";
        public VideoHost Host = null!;
        public string PipeName = "";
        public string PipePath = "";
        public bool Muted;
        public Process? Process;
        public MpvIpcClient? Ipc;
        public TaskCompletionSource<bool>? FileLoaded;
        public bool Ready;
    }

    private readonly AppSettings _settings;
    private Side? _left;
    private Side? _right;
    private string _originalPath = "";
    private string _exportedPath = "";
    private bool _started;
    private bool _starting;
    private bool _paused = true;
    private bool _closed;

    public CompareWindow(AppSettings settings, string originalPath, string exportedPath, Window owner)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);
        _settings = settings.Clone();
        Owner = owner;
        UpdateLabels(originalPath, exportedPath);
        Loaded += async (_, _) => await StartPairAsync();
        Closed += async (_, _) =>
        {
            _closed = true;
            await StopPairAsync();
        };
    }

    /// <summary>Shows another pair in the same window.</summary>
    public async void LoadPair(string originalPath, string exportedPath)
    {
        UpdateLabels(originalPath, exportedPath);
        if (_closed || !IsLoaded)
        {
            return;
        }

        while (_starting && !_closed)
        {
            await Task.Delay(50).ConfigureAwait(true);
        }

        if (_closed)
        {
            return;
        }

        await StopPairAsync().ConfigureAwait(true);
        await StartPairAsync().ConfigureAwait(true);
    }

    private void UpdateLabels(string originalPath, string exportedPath)
    {
        _originalPath = originalPath;
        _exportedPath = exportedPath;
        OriginalNameText.Text = "Original · " + System.IO.Path.GetFileName(originalPath);
        ExportNameText.Text = "Export · " + System.IO.Path.GetFileName(exportedPath);
        OriginalPathText.Text = originalPath;
        ExportPathText.Text = exportedPath;
        OriginalPathText.ToolTip = originalPath;
        ExportPathText.ToolTip = exportedPath;
        Title = "Compare export — " + System.IO.Path.GetFileName(exportedPath) + " — Spektor";
    }

    private async Task StartPairAsync()
    {
        if (_starting || _closed)
        {
            return;
        }

        _starting = true;
        RestartButton.IsEnabled = false;
        PlayPauseButton.IsEnabled = false;
        PlayPauseButton.Content = "Play";
        try
        {
            var binaries = BinaryLocator.Resolve(_settings);
            var mpvPath = binaries.MpvPath;
            if (string.IsNullOrWhiteSpace(mpvPath) || !File.Exists(mpvPath))
            {
                StatusText.Text = "mpv.exe was not found. Put mpv.exe in the bin folder next to Spektor.exe or set its path in Settings.";
                return;
            }

            if (!File.Exists(_originalPath) || !File.Exists(_exportedPath))
            {
                StatusText.Text = "One of the files was not found.";
                return;
            }

            var leftHandle = await WaitForHandleAsync(OriginalHost).ConfigureAwait(true);
            var rightHandle = await WaitForHandleAsync(ExportHost).ConfigureAwait(true);
            if (_closed)
            {
                return;
            }

            if (leftHandle == IntPtr.Zero || rightHandle == IntPtr.Zero)
            {
                StatusText.Text = "The video surface could not start.";
                return;
            }

            StatusText.Text = "Loading both videos…";
            var left = new Side
            {
                Path = _originalPath,
                Host = OriginalHost,
                PipeName = "spektor-compare-" + Guid.NewGuid().ToString("N"),
                Muted = false
            };
            left.PipePath = @"\\.\pipe\" + left.PipeName;
            var right = new Side
            {
                Path = _exportedPath,
                Host = ExportHost,
                PipeName = "spektor-compare-" + Guid.NewGuid().ToString("N"),
                Muted = true
            };
            right.PipePath = @"\\.\pipe\" + right.PipeName;
            _left = left;
            _right = right;

            var results = await Task.WhenAll(StartSideAsync(mpvPath, left), StartSideAsync(mpvPath, right)).ConfigureAwait(true);
            if (_closed)
            {
                // The window closed while mpv processes were still starting; stop the local sides too.
                await StopSideAsync(left).ConfigureAwait(true);
                await StopSideAsync(right).ConfigureAwait(true);
                return;
            }

            if (!results[0] && !results[1])
            {
                StatusText.Text = "The videos could not be played. Check that mpv.exe works and the files are valid.";
                return;
            }

            _started = true;
            RestartButton.IsEnabled = true;
            PlayPauseButton.IsEnabled = true;
            if (!results[0])
            {
                StatusText.Text = "The original could not be played. Showing the export only.";
            }
            else if (!results[1])
            {
                StatusText.Text = "The export could not be played. Showing the original only.";
            }
            else
            {
                StatusText.Text = "Both videos play from the start together. The export is muted so the sound does not echo.";
            }

            await SetPausedAsync(false).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            StatusText.Text = "The compare window could not start playback: " + ex.Message;
        }
        finally
        {
            _starting = false;
        }
    }

    private static async Task<IntPtr> WaitForHandleAsync(VideoHost host)
    {
        for (var i = 0; i < 80; i++)
        {
            if (host.HostHandle != IntPtr.Zero)
            {
                return host.HostHandle;
            }

            await Task.Delay(25).ConfigureAwait(true);
        }

        return host.HostHandle;
    }

    private async Task<bool> StartSideAsync(string mpvPath, Side side)
    {
        try
        {
            if (side.Host.HostHandle == IntPtr.Zero)
            {
                return false;
            }

            var args = new List<string>
            {
                "--no-config",
                "--idle=yes",
                "--keep-open=yes",
                "--pause=yes",
                "--osc=no",
                "--osd-level=0",
                "--osd-on-seek=no",
                "--input-default-bindings=no",
                "--input-vo-keyboard=no",
                "--input-terminal=no",
                "--cursor-autohide=no",
                "--save-position-on-quit=no",
                "--cache=yes",
                "--cache-on-disk=no",
                "--msg-level=all=error",
                "--hwdec=auto-safe",
                "--force-window=immediate",
                "--volume=100",
                "--volume-max=300",
                "--input-ipc-server=" + side.PipePath,
                "--wid=" + unchecked((uint)side.Host.HostHandle.ToInt64()).ToString(CultureInfo.InvariantCulture)
            };
            if (side.Muted)
            {
                args.Add("--mute=yes");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = mpvPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = false,
                WorkingDirectory = System.IO.Path.GetDirectoryName(mpvPath) ?? AppContext.BaseDirectory
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return false;
            }

            JobObjectManager.Shared.Register(process);
            side.Process = process;
            _ = DrainErrorsAsync(process);

            var ipc = new MpvIpcClient();
            side.FileLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ipc.EventReceived += element =>
            {
                try
                {
                    if (element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("event", out var name) && name.GetString() == "file-loaded")
                    {
                        side.FileLoaded?.TrySetResult(true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                }
            };
            await ipc.ConnectAsync(side.PipeName, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(true);
            side.Ipc = ipc;

            var load = await ipc.CommandAsync(new object?[] { "loadfile", side.Path, "replace" }, TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            if (!load.Success)
            {
                return false;
            }

            var attached = await side.Host.AttachToMpvChildAsync(process, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(true);
            if (!attached)
            {
                return false;
            }

            side.Host.SetSurfaceVisible(true);
            var loaded = await Task.WhenAny(side.FileLoaded.Task, Task.Delay(6000)).ConfigureAwait(true);
            side.Ready = loaded == side.FileLoaded.Task;
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task DrainErrorsAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task SetPausedAsync(bool paused)
    {
        _paused = paused;
        PlayPauseButton.Content = paused ? "Play" : "Pause";
        foreach (var side in new[] { _left, _right })
        {
            if (side?.Ipc is { IsConnected: true } ipc)
            {
                try
                {
                    await ipc.SetPropertyAsync("pause", paused).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task RestartBothAsync()
    {
        foreach (var side in new[] { _left, _right })
        {
            if (side?.Ipc is { IsConnected: true } ipc)
            {
                try
                {
                    await ipc.CommandAsync(new object?[] { "seek", 0, "absolute" }, TimeSpan.FromSeconds(3)).ConfigureAwait(true);
                    await ipc.SetPropertyAsync("pause", false).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }

        _paused = false;
        PlayPauseButton.Content = "Pause";
    }

    private async Task StopPairAsync()
    {
        var sides = new[] { _left, _right };
        _left = null;
        _right = null;
        _started = false;
        foreach (var side in sides)
        {
            await StopSideAsync(side).ConfigureAwait(true);
        }
    }

    private static async Task StopSideAsync(Side? side)
    {
        if (side is null)
        {
            return;
        }

        {
            var ipc = side.Ipc;
            side.Ipc = null;
            if (ipc is not null)
            {
                try
                {
                    if (ipc.IsConnected)
                    {
                        await ipc.CommandAsync(new object?[] { "quit" }, TimeSpan.FromMilliseconds(350)).ConfigureAwait(true);
                    }
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }

                try
                {
                    await ipc.DisposeAsync().ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            var process = side.Process;
            side.Process = null;
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }

                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or OperationCanceledException)
                {
                }

                process.Dispose();
            }

            try
            {
                side.Host.DetachMpvChild();
                side.Host.SetSurfaceVisible(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            return;
        }

        await SetPausedAsync(!_paused).ConfigureAwait(true);
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (!_started)
        {
            return;
        }

        await RestartBothAsync().ConfigureAwait(true);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
