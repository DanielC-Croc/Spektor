using System.Windows;
using System.Windows.Threading;
using Spektor.Services;
using Spektor.Views;

namespace Spektor;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstanceGuard;
    private MainWindow? _mainWindow;
    private ImageViewerWindow? _imageViewer;
    private readonly List<string> _pendingInputs = new();
    private DispatcherTimer? _pendingTimer;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, _) => JobObjectManager.Shared.Dispose();

        // The hidden update script replaces the app right after the old window closes.
        if (AppUpdater.IsUpdateInProgress())
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MessageBox.Show(
                "Spektor is finishing an installation of an update. Open Spektor again in a few seconds.",
                "Spektor",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var args = e.Args ?? Array.Empty<string>();
        var guard = SingleInstanceGuard.TryAcquire();
        if (guard is null)
        {
            // Another Spektor owns this user session. Hand over files/folders (or just activate it)
            // and exit without creating a window.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                await SingleInstanceClient.TrySendAsync(args, TimeSpan.FromSeconds(4)).ConfigureAwait(true);
            }
            catch
            {
                // The primary instance is closing or unreachable; nothing else to wait for.
            }

            Shutdown(0);
            return;
        }

        _singleInstanceGuard = guard;
        // Apply the saved accent color before any window is built so every DynamicResource starts correct.
        var startupSettings = SettingsService.LoadForStartup();
        ThemeAccent.Apply(ThemeAccent.Parse(startupSettings.AccentColor));

        // Image-only launches open the viewer directly, without a video player behind it.
        var editorIntent = args.Any(a => string.Equals(a, "--editor", StringComparison.OrdinalIgnoreCase));
        var pathArgs = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        var split = ImageFiles.SplitInputs(pathArgs);
        if (!editorIntent && split.ImageFiles.Count > 0 && split.OtherInputs.Count == 0)
        {
            ShowImageViewer(split.ImageFiles, activate: false);
        }
        else
        {
            var window = new MainWindow(args);
            _mainWindow = window;
            MainWindow = window;
            window.Show();
        }

        guard.StartListening(HandleSecondaryActivation);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pendingTimer?.Stop();
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;

        // Closing the job terminates anything still alive (including mpv/yt-dlp/ffmpeg on a crash path).
        JobObjectManager.Shared.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the app alive for a recoverable UI exception; process cleanup is handled by the job object.
        e.Handled = true;
        if (MainWindow is MainWindow main)
        {
            main.ReportUnexpectedError(e.Exception);
        }
    }

    /// <summary>
    /// Shows the image viewer window, or adds the files to the open one. Used by the player window
    /// when images arrive by picker, drop, pasted path or Explorer, and by the viewer itself.
    /// </summary>
    public void ShowImageViewer(IEnumerable<string> files, bool activate = true)
    {
        var wanted = (files ?? Array.Empty<string>())
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        if (_imageViewer is null)
        {
            var viewer = new ImageViewerWindow(wanted);
            _imageViewer = viewer;
            viewer.Closed += (_, _) =>
            {
                if (ReferenceEquals(_imageViewer, viewer))
                {
                    _imageViewer = null;
                }
            };
            if (_mainWindow is null)
            {
                // Viewer-only session: closing the viewer closes the app.
                MainWindow = viewer;
            }

            viewer.Show();
            if (activate)
            {
                viewer.Activate();
            }

            return;
        }

        _imageViewer.AddFiles(wanted);
        if (activate)
        {
            if (_imageViewer.WindowState == WindowState.Minimized)
            {
                _imageViewer.WindowState = WindowState.Normal;
            }

            _imageViewer.Activate();
        }
    }

    /// <summary>Called from the single-instance pipe thread; forwards to the UI thread.</summary>
    private void HandleSecondaryActivation(string[]? args)
    {
        var copy = args ?? Array.Empty<string>();
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(new Action(() => QueueSecondaryActivation(copy)));
    }

    private void QueueSecondaryActivation(string[] args)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        var inputs = args
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .ToList();
        if (inputs.Count == 0)
        {
            ActivateMainSurface();
            return;
        }

        if (_mainWindow is not null)
        {
            // The player window batches multi-file Explorer launches itself.
            _mainWindow.HandleShellActivation(inputs.ToArray());
            return;
        }

        // Viewer-only session: batch near-simultaneous launches so a multi-file selection becomes one queue.
        _pendingInputs.AddRange(inputs);
        if (_pendingTimer is null)
        {
            _pendingTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(200) };
            _pendingTimer.Tick += (_, _) => FlushSecondaryActivation();
        }

        _pendingTimer.Stop();
        _pendingTimer.Start();
    }

    private void FlushSecondaryActivation()
    {
        _pendingTimer?.Stop();
        if (_pendingInputs.Count == 0)
        {
            return;
        }

        var batch = _pendingInputs.ToArray();
        _pendingInputs.Clear();
        if (_mainWindow is not null)
        {
            _mainWindow.HandleShellActivation(batch);
            return;
        }

        var editorIntent = batch.Any(a => string.Equals(a, "--editor", StringComparison.OrdinalIgnoreCase));
        var split = ImageFiles.SplitInputs(batch.Where(a => !a.StartsWith("--", StringComparison.Ordinal)));
        if (editorIntent || split.OtherInputs.Count > 0)
        {
            // Video, audio, links, folders with media, or the editor: start the player window.
            OpenMainWindow(batch);
            return;
        }

        if (split.ImageFiles.Count > 0)
        {
            ShowImageViewer(split.ImageFiles, activate: true);
            return;
        }

        ActivateMainSurface();
    }

    private void OpenMainWindow(string[] args)
    {
        var window = new MainWindow(args);
        _mainWindow = window;
        MainWindow = window;
        window.Show();
        window.Activate();
    }

    private void ActivateMainSurface()
    {
        Window? target = (Window?)_mainWindow ?? _imageViewer;
        if (target is null)
        {
            return;
        }

        if (target.WindowState == WindowState.Minimized)
        {
            target.WindowState = WindowState.Normal;
        }

        if (!target.IsVisible)
        {
            target.Show();
        }

        target.Activate();
    }
}
