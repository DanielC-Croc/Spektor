using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;
using Spektor.Views;

namespace Spektor;

public partial class MainWindow : Window
{
    private const double MiniDefaultWidth = 420;
    private const double MiniDefaultHeight = 236;
    private const double MiniMinWidth = 280;
    private const double MiniMinHeight = 158;
    private const double MiniAspect = 16.0 / 9.0;
    private const double NormalMinWidth = 900;
    private const double NormalMinHeight = 560;
    private const double QueueSidebarMinWidth = 220;
    private const double QueueSidebarMaxWidth = 640;
    // Width the player area keeps so the bottom control row never clips with the sidebar open.
    private const double QueueSidebarMainAreaMinWidth = 964;

    private static readonly QualityOption[] LocalResolutionOptions =
    {
        new(VideoQuality.Best, "Source"),
        new(VideoQuality.P1080, "1080p"),
        new(VideoQuality.P720, "720p"),
        new(VideoQuality.P480, "480p")
    };

    private static readonly QualityOption[] StreamingResolutionOptions =
    {
        new(VideoQuality.Best, "Best"),
        new(VideoQuality.P1080, "1080p"),
        new(VideoQuality.P720, "720p"),
        new(VideoQuality.P480, "480p"),
        new(VideoQuality.AudioOnly, "Audio Only")
    };
    private const int WmSizing = 0x0214;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmNcHitTest = 0x0084;

    private enum OverlayMode
    {
        Idle,
        Setup,
        Loading,
        Error
    }

    private enum ErrorAction
    {
        None,
        Retry,
        Dismiss,
        LocateMpv,
        LocateYtDlp,
        OpenSettings
    }

    private static readonly HttpClient ThumbnailHttp = CreateThumbnailHttpClient();

    private readonly SettingsService _settingsService = new();
    private readonly string[] _startupArgs;
    private readonly PlaybackSession _session;

    private readonly ObservableCollection<SubtitleSearchResult> _subtitleResults = new();

    private readonly DispatcherTimer _toastTimer = new();
    private readonly DispatcherTimer _miniOverlayTimer = new();
    private readonly DispatcherTimer _fullscreenTimer = new();
    private readonly DispatcherTimer _skipHudTimer = new();
    private readonly DispatcherTimer _uiHealthTimer = new();
    private long _lastUiHealthTick;

    private AppSettings _settings = new();
    private BinaryResolution _binaries = new(null, null, BinaryLocator.BinDirectory);

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _thumbnailCts;

    private bool _uiReady;
    private bool _isMini;
    private bool _isFullscreen;
    private bool _isClosing;
    private bool _shutdownComplete;
    private bool _returnToMiniAfterFullscreen;
    private bool _setupDismissed;

    private OverlayMode _overlayMode = OverlayMode.Idle;
    private ErrorAction _errorPrimaryAction = ErrorAction.None;
    private ErrorAction _errorSecondaryAction = ErrorAction.None;
    private string _miniStatusText = "Nothing playing";
    private string _loadingTitle = "";
    private DoubleAnimation? _loadingAnimation;

    // Window-owned presentation state only. Playback state lives in PlaybackSession.
    private string _lastSubtitleQuerySource = "";
    private ConverterWindow? _converterWindow;
    private LibraryWindow? _libraryWindow;
    private ReplayOverlayWindow? _replayOverlay;
    private bool _replayOverlayVisible;

    // Skip buttons, skip indicator, and resolution selection guards.
    private int _skipSeconds = 10;
    private int _skipHudDirection;
    private bool _skipHudFrames;
    private int _skipHudAmount;
    private long _skipHudExpireTick;
    private bool _suppressQualityEvent;
    private bool _streamingResolutionMode;

    // Queue sidebar layout (resizable inner edge, left or right side).
    private bool _queueSidebarResizing;
    private bool _queueSidebarDropHighlight;
    private double _queueSidebarResizeStartWidth;
    private double _queueSidebarResizeStartX;
    private readonly List<string> _pendingShellInputs = new();
    private DispatcherTimer? _shellBatchTimer;

    // UI update guards.
    private bool _suppressVolumeEvent;

    // Normal-player timeline scrub: live frame preview while the pointer is held down.
    private readonly SemaphoreSlim _timelineScrubSeekLock = new(1, 1);
    private double _timelineScrubTarget;
    private bool _timelineScrubSeekPending;
    private bool _timelineScrubActive;
    private bool _timelineScrubPausedForDrag;
    private bool _timelineScrubResumeOnRelease;
    private int _timelineScrubGeneration;
    private Action? _toastAction;
    private bool _downloadingSubtitle;
    private bool _pendingMiniDrag;
    private long _miniLastPointerActivityTick;
    private long _lastTimelineUiTick;
    private long _lastCacheUiTick;
    private Rect _miniResizeStartRect;

    // Window mode restore state.
    private Rect _preMiniBounds;
    private WindowState _preMiniWindowState = WindowState.Normal;
    private bool _preMiniTopmost;
    private Rect _preFullscreenBounds;
    private bool _preFullscreenWasMaximized;
    private bool _preFullscreenTopmost;

    public MainWindow(string[]? startupArgs = null)
    {
        _startupArgs = (startupArgs ?? Array.Empty<string>()).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();

        InitializeComponent();

        _session = PlaybackSession.CreateForWindow(VideoHost, _settingsService, _titleState);

        SubtitleTracksList.ItemsSource = _session.SubtitleTracks;
        AudioTracksList.ItemsSource = _session.AudioTracks;
        SubtitleResultsList.ItemsSource = _subtitleResults;

        QueueSidebarList.Session = _session;
        QueueSidebarList.StatusSink = message => ShowToast(message);
        QueueSidebarList.EmptyMessage = "Nothing queued yet. Drop videos here to add them to the queue.";

        _streamingResolutionMode = false;
        ResolutionBox.ItemsSource = LocalResolutionOptions;
        ResolutionBox.SelectedIndex = 0;

        SubtitleLanguageBox.ItemsSource = CreateLanguageOptions();
        SubtitleLanguageBox.SelectedIndex = 0;

        _toastTimer.Interval = TimeSpan.FromSeconds(4.5);
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastAction = null;
            if (ToastActionButton is not null)
            {
                ToastActionButton.Visibility = Visibility.Collapsed;
            }

            ToastBar.Visibility = Visibility.Collapsed;
            FinalizePendingDelete();
        };

        _miniOverlayTimer.Interval = TimeSpan.FromMilliseconds(80);
        _miniOverlayTimer.Tick += (_, _) => MiniOverlayPollTick();

        _fullscreenTimer.Interval = TimeSpan.FromSeconds(2.4);
        _fullscreenTimer.Tick += (_, _) => MaybeHideFullscreenChrome();

        _skipHudTimer.Interval = TimeSpan.FromMilliseconds(40);
        _skipHudTimer.Tick += (_, _) => SkipHudTick();
        SkipIndicatorPopup.Opened += (_, _) => MakePopupClickThrough(SkipIndicatorPopup);

        _uiHealthTimer.Interval = TimeSpan.FromMilliseconds(100);
        _uiHealthTimer.Tick += (_, _) => UiHealthTick();

        ResolutionBox.SelectionChanged += ResolutionBox_SelectionChanged;
        ResolutionBox.DropDownClosed += (_, _) => FocusKeyboardSurface();

        VideoHost.VideoMouseMoved += (_, _) => HandleSurfacePointerMove();
        VideoHost.VideoMouseLeft += (_, _) => _pendingMiniDrag = false;
        VideoHost.VideoMouseDown += (_, _) =>
        {
            // The press landed on mpv's child window (another process), which takes Win32 focus.
            // Pull keyboard focus back so Space, F, M, Esc and arrow shortcuts keep working.
            FocusKeyboardSurface();
            HandleSurfaceMouseDown();
        };
        VideoHost.VideoDoubleClicked += (_, _) =>
        {
            _pendingMiniDrag = false;
            FocusKeyboardSurface();
            if (_editorActive)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(ToggleFullscreen), DispatcherPriority.Input);
        };

        _session.StateChanged += Session_StateChanged;
        _session.LoadingStarted += Session_LoadingStarted;
        _session.MediaLoaded += Session_MediaLoaded;
        _session.PlaybackFailed += Session_PlaybackFailed;
        _session.PlaybackEnded += Session_PlaybackEnded;
        _session.Notice += Session_Notice;
        _session.QueueChanged += Session_QueueChanged;
        ThemeManager.Changed += OnThemeManagerChanged;

        PreviewMouseMove += (_, _) =>
        {
            if (_isFullscreen && !_isClosing)
            {
                ShowFullscreenChrome();
            }
        };
        PreviewMouseDown += Window_PreviewMouseDown;
        LocationChanged += (_, _) => PositionReplayOverlay();
        ViewportContainer.SizeChanged += (_, _) => PositionReplayOverlay();

        DataObject.AddPastingHandler(UrlBox, UrlBox_Pasting);
        DataObject.AddPastingHandler(RefererBox, HeaderBox_Pasting);
        DataObject.AddPastingHandler(HeaderUserAgentBox, HeaderBox_Pasting);

        SourceInitialized += (_, _) =>
        {
            WindowAppearance.ApplyRoundedCorners(this);
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WndProc);
            }
        };

        InitializeTools();
        InitializeEditorControls();
        ApplyQueueSidebarLayout();
        UpdatePlaybackUi(forceInputs: true);
        _uiReady = true;
    }

    // =====================================================================
    // Startup and settings
    // =====================================================================

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            VideoHost.SetSurfaceVisible(false);
            _lastUiHealthTick = Environment.TickCount64;
            _uiHealthTimer.Start();

            await _titleState.LoadAsync();
            var purgedDeletes = LocalFileTrash.PurgeStale();
            if (purgedDeletes > 0)
            {
                PlaybackDiagnostics.Log("delete", $"purged {purgedDeletes} staged file(s) left from an earlier run");
            }

            _settings = await _settingsService.LoadAsync();
            _settings.Normalize();
            ApplyQueueSidebarLayout();
            ApplyAccentColor();
            ApplyEditorLayout();

            RefreshBinaries();
            await _session.ApplySettingsAsync(_settings, _binaries);
            EnsureExplorerIntegration();
            ApplyToolSettings();
            StartEditorProjectCleanup();

            _skipSeconds = _settings.SkipSeconds;
            UpdateSkipUi();
            SelectQuality(VideoQualityExtensions.Parse(_settings.PreferredMaxResolution));
            UpdateVolumeUi();
            UpdateMuteVisuals();
            UpdatePlayPauseVisuals();
            UpdateFullscreenIcon();

            RefererBox.Text = "";
            HeaderUserAgentBox.Text = _settings.DefaultUserAgent;
            UpdateHeadersIndicator();

            UpdateTimelineUi();
            UpdateTransportLabels();
            UpdateCacheReadout();
            UpdateHwdecReadout();
            UpdateDelayUi();
            UpdateTrackLists();
            UpdateNowPlayingText();

            UpdateAudioSurface();
            RefreshIdleSurface();
            HideSurfaceWhenOverlayVisible();
            UpdateJumpList();

            if (_startupArgs.Length > 0)
            {
                await HandleShellActivationAsync(_startupArgs);
            }

            StartAutoUpdateCheck();
            ShowPendingUpdateChangelog();
        }
        catch (Exception ex)
        {
            ReportUnexpectedError(ex);
        }
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenSettingsAsync();
    }

    private async void SetupSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenSettingsAsync();
    }

    private async Task OpenSettingsAsync()
    {
        if (_isClosing)
        {
            return;
        }

        ClosePopups();
        if (_isFullscreen)
        {
            ExitFullscreen();
        }

        var dialog = new SettingsWindow(_settings) { Owner = this };
        var result = dialog.ShowDialog();
        if (result == true && dialog.Result is not null)
        {
            await ApplySettingsAsync(dialog.Result);
        }
        else
        {
            // The Install tools guide can add ffmpeg/ffprobe to bin even when Settings is closed without saving.
            var previous = _binaries;
            RefreshBinaries();
            if (!string.Equals(previous.FfmpegPath, _binaries.FfmpegPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(previous.FfprobePath, _binaries.FfprobePath, StringComparison.OrdinalIgnoreCase))
            {
                ApplyToolSettings();
                ShowToast("New ffmpeg files found in the bin folder. They are ready to use.");
            }
        }

        FocusKeyboardSurface();
    }

    private async Task ApplySettingsAsync(AppSettings updated)
    {
        var oldConfig = _session.Config;
        _settings = updated.Clone();
        _settings.Normalize();
        ApplyQueueSidebarLayout();
        ApplyAccentColor();
        ApplyEditorLayout();

        try
        {
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast("Settings could not be written to disk: " + ex.Message, 6);
        }

        RefreshBinaries();
        _skipSeconds = _settings.SkipSeconds;
        if (_editor is not null)
        {
            _editor.HistoryLimit = _settings.EditorUndoSteps;
        }

        UpdateSkipUi();
        var newConfig = MpvLaunchConfig.FromSettings(_settings, _binaries);
        var liveApplied = await _session.ApplySettingsAsync(_settings, _binaries);
        _converterWindow?.UpdateSettings(_settings);
        _libraryWindow?.UpdateSettings(_settings);
        ApplyToolSettings();
        ApplyAutoUpdateSetting();
        UpdateJumpList();

        // Update the header User-Agent field only if the user has not typed a custom value.
        var currentUa = HeaderSanitizer.CleanOrEmpty(HeaderUserAgentBox.Text);
        if (currentUa.Length == 0 || string.Equals(currentUa, oldConfig.DefaultUserAgent, StringComparison.Ordinal))
        {
            HeaderUserAgentBox.Text = newConfig.DefaultUserAgent;
        }

        UpdateHeadersIndicator();

        if (!_session.HasMedia && !_session.IsLoadingMedia)
        {
            SelectQuality(VideoQualityExtensions.Parse(_settings.PreferredMaxResolution));
        }

        _setupDismissed = _binaries.AllPresent;
        RefreshIdleSurface();
        if (_editorActive && _editor is not null)
        {
            RefreshEditorUi();
        }

        var message = liveApplied
            ? "Settings saved. Buffer limits are active in the player."
            : "Settings saved.";
        if (_session.IsPipeFallbackActive &&
            (!string.Equals(oldConfig.CookiesPath, newConfig.CookiesPath, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(oldConfig.MpvPath, newConfig.MpvPath, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(oldConfig.YtDlpPath, newConfig.YtDlpPath, StringComparison.OrdinalIgnoreCase)))
        {
            message += " Pipe fallback uses the new paths on the next play.";
        }

        ShowToast(message);
    }

    private void RefreshBinaries()
    {
        _binaries = BinaryLocator.Resolve(_settings);
    }

    private void EnsureExplorerIntegration()
    {
        // Refresh the Explorer icon cache after an update, even when the context menu entry is already installed.
        ShellIntegration.RefreshShellIcons();
        if (!_settings.ExplorerContextMenuEnabled)
        {
            return;
        }

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                new ShellContextMenu().Install(exePath);
            }
        }
        catch (ShellIntegrationException)
        {
            // Best effort: the Settings toggle can retry and shows a clear error.
        }
    }

    private async Task SaveBinaryPathsAsync()
    {
        try
        {
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast("Settings could not be written to disk: " + ex.Message, 6);
        }

        RefreshBinaries();
        await _session.ApplySettingsAsync(_settings, _binaries);
        _converterWindow?.UpdateSettings(_settings);
    }

    private void RefreshIdleSurface()
    {
        if (_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        if (NeedsSetup())
        {
            ShowSetupOverlay();
        }
        else
        {
            ShowIdleOverlay();
        }
    }

    private bool NeedsSetup() => !_binaries.HasMpv || (!_binaries.HasYtDlp && !_setupDismissed);

    // =====================================================================
    // URL bar, paste and headers
    // =====================================================================

    private async void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await StartFromBarAsync();
        }
    }

    private async void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await PasteAndPlayFromClipboardAsync();
    }

    /// <summary>Stops the current video, clears the queue and returns to the blank start page.</summary>
    private async void RemoveCurrentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        _pendingMiniDrag = false;
        ClosePopups();
        HideReplayPopup();
        CancelAuxiliaryOperations();
        UrlBox.Text = "";
        await _session.StopAsync();
        ResetThumbnailUi();
        UpdateCacheReadout();
        UpdateHwdecReadout();
        UpdateTimelineUi();
        UpdateTransportLabels();
        RefreshIdleSurface();
        RefreshQueueSidebar();
        FocusKeyboardSurface();
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await StartFromBarAsync();
    }

    private async Task StartFromBarAsync()
    {
        if (_isClosing)
        {
            return;
        }

        var raw = (UrlBox.Text ?? "").Trim();
        await PlayInputsAsync(new[] { raw }, CurrentHeaders(), resetHeadersAfterSubmit: KeepHeadersCheck.IsChecked != true);
    }

    private async Task PasteAndPlayFromClipboardAsync()
    {
        if (_isClosing)
        {
            return;
        }

        if (_editorActive)
        {
            return;
        }

        string text;
        var handledMedia = false;
        try
        {
            // Images copied from a browser, Paint or a screenshot tool open in the image viewer.
            if (Clipboard.ContainsImage())
            {
                handledMedia = true;
                await OpenClipboardImageAsync();
            }
            else if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList()
                    .Cast<string>()
                    .Where(file => !string.IsNullOrWhiteSpace(file) && (File.Exists(file) || Directory.Exists(file)))
                    .ToArray();
                if (files.Length > 0)
                {
                    handledMedia = true;
                    await PlayInputsAsync(files, CurrentHeaders(), resetHeadersAfterSubmit: false);
                }
            }

            if (handledMedia)
            {
                return;
            }

            if (!Clipboard.ContainsText())
            {
                ShowToast("The clipboard is empty.");
                return;
            }

            text = Clipboard.GetText();
        }
        catch (COMException)
        {
            ShowToast("The clipboard is busy. Try again in a moment.");
            return;
        }

        var candidate = UrlInspector.FindFirstHttpUrl(text) ?? FirstNonEmptyLine(text);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            ShowToast("The clipboard has no link.");
            return;
        }

        // Images and image-only folders open in the image viewer before the player intake rejects them.
        if (ImageFiles.SplitInputs(new[] { candidate }).ImageFiles.Count > 0)
        {
            await PlayInputsAsync(new[] { candidate }, CurrentHeaders(), resetHeadersAfterSubmit: false);
            return;
        }

        // Use the same intake rule as the URL bar, drop and picker so a copied folder also works.
        var intake = MediaIntake.Resolve(new[] { candidate });
        if (!intake.IsValid)
        {
            ShowToast(intake.Error ?? "The clipboard has no playable link.");
            return;
        }

        UrlBox.Text = candidate;
        await StartFromBarAsync();
    }

    /// <summary>Saves a copied bitmap as a PNG under %LOCALAPPDATA%\Spektor\pasted and opens it in the image viewer.</summary>
    private async Task OpenClipboardImageAsync()
    {
        try
        {
            var source = Clipboard.GetImage();
            if (source is null)
            {
                ShowToast("The clipboard image could not be read.");
                return;
            }

            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Spektor", "pasted");
            Directory.CreateDirectory(folder);
            var name = $"pasted-{DateTime.Now:yyyyMMdd-HHmmss}";
            var path = Path.Combine(folder, name + ".png");
            for (var index = 1; File.Exists(path) && index < 1000; index++)
            {
                path = Path.Combine(folder, $"{name}-{index}.png");
            }

            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                encoder.Save(stream);
            }

            if (_session.HasMedia && !_session.IsPaused && !_session.IsEnded)
            {
                try
                {
                    await _session.CyclePauseAsync();
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or ObjectDisposedException)
                {
                }
            }

            (Application.Current as App)?.ShowImageViewer(new[] { path });
            ShowToast("Clipboard image opened in the image viewer.");
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or OutOfMemoryException)
        {
            ShowToast("The clipboard image could not be opened: " + Shorten(ex.Message, 100), 6);
        }
    }

    private static string FirstNonEmptyLine(string text)
    {
        foreach (var line in (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return "";
    }

    private void UrlBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            return;
        }

        var text = e.DataObject.GetData(DataFormats.UnicodeText) as string ?? "";
        var candidate = UrlInspector.FindFirstHttpUrl(text);
        if (candidate is null)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0 || trimmed.Contains('\n'))
            {
                candidate = FirstNonEmptyLine(trimmed);
            }
            else
            {
                candidate = trimmed;
            }
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        var classified = UrlInspector.Classify(candidate);
        if (!classified.IsPlayable)
        {
            // Let a normal paste happen so the user can edit it by hand.
            return;
        }

        e.CancelCommand();
        UrlBox.Text = classified.Location;
        UrlBox.CaretIndex = UrlBox.Text.Length;
        Dispatcher.BeginInvoke(new Action(async () => await StartFromBarAsync()), DispatcherPriority.Background);
    }

    private PlaybackHeaders CurrentHeaders() =>
        new(HeaderSanitizer.Clean(RefererBox.Text), HeaderSanitizer.Clean(HeaderUserAgentBox.Text));

    private void HeaderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            var text = box.Text ?? "";
            if (text.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            {
                var clean = HeaderSanitizer.CleanOrEmpty(text);
                box.Text = clean;
                box.CaretIndex = clean.Length;
            }
        }

        UpdateHeadersIndicator();
    }

    private void HeaderBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not TextBox box || !e.DataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            return;
        }

        var text = e.DataObject.GetData(DataFormats.UnicodeText) as string ?? "";
        var target = ReferenceEquals(box, RefererBox) ? HeaderField.Referer : HeaderField.UserAgent;
        var parsed = HeaderParser.ParsePasted(text, target);

        if (parsed.FoundAny)
        {
            e.CancelCommand();
            if (parsed.Referer is not null)
            {
                RefererBox.Text = parsed.Referer;
                RefererBox.CaretIndex = RefererBox.Text.Length;
            }

            if (parsed.UserAgent is not null)
            {
                HeaderUserAgentBox.Text = parsed.UserAgent;
                HeaderUserAgentBox.CaretIndex = HeaderUserAgentBox.Text.Length;
            }

            UpdateHeadersIndicator();
            if (parsed.Referer is not null && parsed.UserAgent is not null)
            {
                ShowToast("Filled Referer and User-Agent from the pasted snippet.");
            }

            return;
        }

        if (parsed.IsHeaderSnippet)
        {
            e.CancelCommand();
            ShowToast("That snippet has no Referer or User-Agent header.");
            return;
        }

        // Plain single-line paste: keep it inline and strip line breaks immediately.
        e.CancelCommand();
        var value = HeaderSanitizer.CleanOrEmpty(text);
        var selectionStart = box.SelectionStart;
        var selectionLength = box.SelectionLength;
        var current = box.Text ?? "";
        var updated = current.Remove(selectionStart, selectionLength).Insert(selectionStart, value);
        box.Text = HeaderSanitizer.CleanOrEmpty(updated);
        box.CaretIndex = Math.Min(box.Text.Length, selectionStart + value.Length);
        UpdateHeadersIndicator();
    }

    private void UpdateHeadersIndicator()
    {
        if (HeadersDot is null)
        {
            return;
        }

        var hasAny = !string.IsNullOrWhiteSpace(RefererBox.Text) || !string.IsNullOrWhiteSpace(HeaderUserAgentBox.Text);
        HeadersDot.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HeadersToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (HeadersRow is null)
        {
            return;
        }

        var open = HeadersToggle.IsChecked == true;
        HeadersRow.Visibility = open && !_isMini && !_isFullscreen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HeadersClearButton_Click(object sender, RoutedEventArgs e)
    {
        RefererBox.Text = "";
        HeaderUserAgentBox.Text = _settings.DefaultUserAgent;
        UpdateHeadersIndicator();
        ShowToast("Referer and User-Agent cleared.");
        FocusKeyboardSurface();
    }

    private void PlaylistToggle_Changed(object sender, RoutedEventArgs e)
    {
        UpdateQueueSidebar();
        if (PlaylistToggle.IsChecked == true)
        {
            RefreshQueueSidebar();
        }
    }

    private void QueueSidebarClose_Click(object sender, RoutedEventArgs e)
    {
        PlaylistToggle.IsChecked = false;
    }

    private void UpdateQueueSidebar()
    {
        if (QueueSidebar is null || PlaylistToggle is null)
        {
            return;
        }

        var open = PlaylistToggle.IsChecked == true && !_isMini && !_isFullscreen && !_editorActive;
        QueueSidebar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (QueueSidebarResizeGrip is not null)
        {
            QueueSidebarResizeGrip.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }

        PlaylistToggle.ToolTip = open
            ? "Hide the queue sidebar"
            : "Show the queue sidebar: what is queued, switch, reorder and remove";
    }

    private bool IsQueueSidebarOnLeft() =>
        string.Equals(_settings.QueueSidebarSide, "Left", StringComparison.OrdinalIgnoreCase);

    /// <summary>Places the queue sidebar on the left or right and applies its saved width.</summary>
    private void ApplyQueueSidebarLayout()
    {
        if (QueueSidebar is null || FirstColumn is null || SecondColumn is null)
        {
            return;
        }

        var left = IsQueueSidebarOnLeft();
        var width = double.IsFinite(_settings.QueueSidebarWidth)
            ? Math.Clamp(_settings.QueueSidebarWidth, QueueSidebarMinWidth, QueueSidebarMaxWidth)
            : 316;
        _settings.QueueSidebarWidth = width;

        // The sidebar sits in the Auto column; the main area fills the star column.
        FirstColumn.Width = left ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SecondColumn.Width = left ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;

        var mainColumn = left ? 1 : 0;
        var sidebarColumn = left ? 0 : 1;
        foreach (var element in new FrameworkElement[] { HeadersRow, ViewportContainer, ToastBar, StatusStrip, TransportBar, EditorSidePanel })
        {
            if (element is not null)
            {
                Grid.SetColumn(element, mainColumn);
            }
        }

        Grid.SetColumn(QueueSidebar, sidebarColumn);
        QueueSidebar.Width = EffectiveQueueSidebarWidth();
        QueueSidebar.BorderThickness = left ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);

        if (QueueSidebarResizeGrip is not null)
        {
            Grid.SetColumn(QueueSidebarResizeGrip, sidebarColumn);
            QueueSidebarResizeGrip.HorizontalAlignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }

        if (QueueSidebarDockIcon is not null)
        {
            QueueSidebarDockIcon.Data = (Geometry)FindResource(left ? "IconSidebarRight" : "IconSidebarLeft");
        }

        if (QueueSidebarDockButton is not null)
        {
            QueueSidebarDockButton.ToolTip = left ? "Move the queue sidebar to the right side" : "Move the queue sidebar to the left side";
        }

        UpdateQueueSidebar();
    }

    /// <summary>The saved sidebar width, limited so the main area keeps room for the bottom controls.</summary>
    private double EffectiveQueueSidebarWidth()
    {
        var preferred = double.IsFinite(_settings.QueueSidebarWidth)
            ? Math.Clamp(_settings.QueueSidebarWidth, QueueSidebarMinWidth, QueueSidebarMaxWidth)
            : 316;
        var available = ActualWidth > 0 ? ActualWidth : Width;
        var maxByWindow = Math.Max(QueueSidebarMinWidth, available - QueueSidebarMainAreaMinWidth);
        return Math.Min(preferred, Math.Min(QueueSidebarMaxWidth, maxByWindow));
    }

    private async void QueueSidebarDock_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        _settings.QueueSidebarSide = IsQueueSidebarOnLeft() ? "Right" : "Left";
        ApplyQueueSidebarLayout();
        await SaveSettingsQuietlyAsync();
        ShowToast("Queue sidebar moved to the " + (IsQueueSidebarOnLeft() ? "left" : "right") + " side.");
        FocusKeyboardSurface();
    }

    private void QueueSidebarGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || QueueSidebar is null || !QueueSidebar.IsVisible)
        {
            return;
        }

        _queueSidebarResizing = true;
        _queueSidebarResizeStartWidth = QueueSidebar.ActualWidth > 0 ? QueueSidebar.ActualWidth : _settings.QueueSidebarWidth;
        _queueSidebarResizeStartX = e.GetPosition(this).X;
        QueueSidebarResizeGrip.CaptureMouse();
        e.Handled = true;
    }

    private void QueueSidebarGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_queueSidebarResizing)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishQueueSidebarResize();
            return;
        }

        var delta = e.GetPosition(this).X - _queueSidebarResizeStartX;
        var maxWidth = Math.Min(QueueSidebarMaxWidth, Math.Max(QueueSidebarMinWidth, ActualWidth - QueueSidebarMainAreaMinWidth));
        var width = IsQueueSidebarOnLeft()
            ? _queueSidebarResizeStartWidth + delta
            : _queueSidebarResizeStartWidth - delta;
        width = Math.Clamp(width, QueueSidebarMinWidth, maxWidth);
        QueueSidebar.Width = width;
        _settings.QueueSidebarWidth = width;
    }

    private async void QueueSidebarGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_queueSidebarResizing)
        {
            return;
        }

        e.Handled = true;
        FinishQueueSidebarResize();
        await SaveSettingsQuietlyAsync();
    }

    private async void QueueSidebarGrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_queueSidebarResizing)
        {
            return;
        }

        FinishQueueSidebarResize();
        await SaveSettingsQuietlyAsync();
    }

    private void FinishQueueSidebarResize()
    {
        if (!_queueSidebarResizing)
        {
            return;
        }

        _queueSidebarResizing = false;
        if (QueueSidebarResizeGrip is not null && QueueSidebarResizeGrip.IsMouseCaptured)
        {
            QueueSidebarResizeGrip.ReleaseMouseCapture();
        }
    }

    private async Task SaveSettingsQuietlyAsync()
    {
        try
        {
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast("Settings could not be written to disk: " + ex.Message, 6);
        }
    }

    private static bool CanAddFromQueueDrop(IDataObject data) =>
        data.GetDataPresent(QueueListPanel.CaptureDragFormat) || data.GetDataPresent(DataFormats.FileDrop);

    private static List<string> PathsFromQueueDrop(IDataObject data)
    {
        var paths = new List<string>();
        if (data.GetDataPresent(QueueListPanel.CaptureDragFormat) &&
            data.GetData(QueueListPanel.CaptureDragFormat) is string path && path.Length > 0)
        {
            paths.Add(path);
        }
        else if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files)
        {
            paths.AddRange(files.Where(f => !string.IsNullOrWhiteSpace(f)));
        }

        return paths;
    }

    private void QueueSidebar_DragOver(object sender, DragEventArgs e)
    {
        if (_isClosing || QueueSidebar is null || !CanAddFromQueueDrop(e.Data))
        {
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        SetQueueSidebarDropHighlight(true);
    }

    private void QueueSidebar_DragLeave(object sender, DragEventArgs e)
    {
        if (QueueSidebar is null)
        {
            return;
        }

        var position = e.GetPosition(QueueSidebar);
        if (position.X < 0 || position.Y < 0 || position.X >= QueueSidebar.ActualWidth || position.Y >= QueueSidebar.ActualHeight)
        {
            SetQueueSidebarDropHighlight(false);
        }
    }

    private async void QueueSidebar_Drop(object sender, DragEventArgs e)
    {
        SetQueueSidebarDropHighlight(false);
        if (_isClosing || !CanAddFromQueueDrop(e.Data))
        {
            return;
        }

        e.Handled = true;
        var paths = PathsFromQueueDrop(e.Data);
        if (paths.Count == 0)
        {
            return;
        }

        // Images open in the image viewer; media files join the player queue as before.
        var split = ImageFiles.SplitInputs(paths);
        if (split.ImageFiles.Count > 0)
        {
            (Application.Current as App)?.ShowImageViewer(split.ImageFiles);
        }

        var mediaPaths = split.OtherInputs.ToList();
        if (mediaPaths.Count == 0)
        {
            if (split.ImageFiles.Count > 0)
            {
                ShowToast(split.ImageFiles.Count == 1
                    ? "Opened 1 image in the image viewer."
                    : $"Opened {split.ImageFiles.Count} images in the image viewer.");
            }

            return;
        }

        try
        {
            var added = await _session.AddLocalInputsAsync(mediaPaths);
            ShowToast(added > 0
                ? $"Added {added} item{(added == 1 ? "" : "s")} to the queue."
                : "No media files were added.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowToast("The drop could not be added: " + ex.Message, 6);
        }
    }

    private void SetQueueSidebarDropHighlight(bool highlight)
    {
        if (QueueSidebar is null || _queueSidebarDropHighlight == highlight)
        {
            return;
        }

        _queueSidebarDropHighlight = highlight;
        QueueSidebar.BorderBrush = (Brush)FindResource(highlight ? "SignalBrush" : "SlateBrush");
    }

    private void Session_QueueChanged(object? sender, EventArgs e)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(RefreshQueueSidebar), DispatcherPriority.Background);
    }

    private void RefreshQueueSidebar()
    {
        if (QueueSidebarList is null)
        {
            return;
        }

        var count = _session.QueueCount;
        QueueSidebarCountText.Text = count switch
        {
            0 => "Empty",
            1 => "1 item",
            _ => $"{count} items"
        };
        QueueSidebarList.Refresh();
        RefreshPlaylistNav();
    }

    /// <summary>Shows the Previous/Next arrows in the status strip only while the playlist has more than one item.</summary>
    private void RefreshPlaylistNav()
    {
        if (PlaylistNavPanel is null || PlaylistPreviousButton is null || PlaylistNextButton is null || PlaylistAutoNextToggle is null)
        {
            return;
        }

        var show = _session.HasQueue && !_editorActive;
        PlaylistNavPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var autoNext = _settings?.AutoNext == true;
        if (PlaylistAutoNextToggle.IsChecked != autoNext)
        {
            PlaylistAutoNextToggle.IsChecked = autoNext;
        }

        if (!show)
        {
            return;
        }

        var index = _session.QueueIndex;
        var count = _session.QueueCount;
        var repeatAll = _session.RepeatMode == RepeatMode.All;
        PlaylistPreviousButton.IsEnabled = index > 0 || (repeatAll && count > 0);
        PlaylistNextButton.IsEnabled = index >= 0 && (index < count - 1 || (repeatAll && index >= count - 1));
    }

    private async void PlaylistPreviousButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        if (_session.QueueIndex <= 0 && _session.RepeatMode != RepeatMode.All)
        {
            return;
        }

        await StepPlaylistAsync(previous: true);
    }

    private async void PlaylistNextButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        if (_session.QueueIndex < 0 || (_session.QueueIndex >= _session.QueueCount - 1 && _session.RepeatMode != RepeatMode.All))
        {
            return;
        }

        await StepPlaylistAsync(previous: false);
    }

    private async void PlaylistAutoNextToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _settings is null || PlaylistAutoNextToggle is null)
        {
            return;
        }

        var enabled = PlaylistAutoNextToggle.IsChecked == true;
        if (_settings.AutoNext == enabled)
        {
            return;
        }

        _settings.AutoNext = enabled;
        _session.SetAutoNext(enabled);
        await SaveSettingsQuietlyAsync();
        FocusKeyboardSurface();
    }

    private async Task StepPlaylistAsync(bool previous)
    {
        try
        {
            if (previous)
            {
                await _session.PlayPreviousAsync();
            }
            else
            {
                await _session.PlayNextAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException
            or MediaResolutionException or PlaybackInputException or BinaryMissingException or DrmProtectedException)
        {
            ShowToast(Shorten(ex.Message, 140), 6);
        }
        finally
        {
            FocusKeyboardSurface();
        }
    }

    private void UpdateJumpList()
    {
        if (_settings is null)
        {
            return;
        }

        var recent = _settings.RememberPlaybackState ? _titleState.GetRecent() : Array.Empty<TitleStateEntry>();
        JumpListService.Update(recent);
    }

    private void UiHealthTick()
    {
        var now = Environment.TickCount64;
        var gap = now - _lastUiHealthTick;
        _lastUiHealthTick = now;
        if (gap >= 250 && _session.HasMedia && !_session.IsLoadingMedia)
        {
            PlaybackDiagnostics.Log(
                "ui",
                $"UI thread gap {gap}ms during playback (pos={_session.Position:0.0}s paused={_session.IsPaused} buffering={_session.Buffering})");
        }
    }

    // =====================================================================
    // Main playback flow
    // =====================================================================

    private void CancelAuxiliaryOperations()
    {
        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _downloadCts);
        CancelAndDispose(ref _thumbnailCts);
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current is not null)
        {
            try
            {
                current.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            current.Dispose();
        }
    }

    private async Task PlayInputsAsync(IReadOnlyList<string> rawInputs, PlaybackHeaders headers, bool resetHeadersAfterSubmit, bool allowAutoPlaylist = true)
    {
        if (_isClosing)
        {
            return;
        }

        if (_editorActive)
        {
            ShowToast("Exit editor mode to open another file.", 6);
            return;
        }

        var inputs = (rawInputs ?? Array.Empty<string>())
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .ToList();

        ClosePopups();
        CancelTimelineScrub();
        _pendingMiniDrag = false;
        if (resetHeadersAfterSubmit)
        {
            RefererBox.Text = "";
            HeaderUserAgentBox.Text = _settings.DefaultUserAgent;
            UpdateHeadersIndicator();
        }

        CancelAuxiliaryOperations();

        // Image files open in the image viewer window; everything else plays in this window as before.
        var split = ImageFiles.SplitInputs(inputs);
        if (split.ImageFiles.Count > 0)
        {
            UrlBox.Text = split.ImageFiles[0];
            if (_session.HasMedia && !_session.IsPaused && !_session.IsEnded)
            {
                try
                {
                    await _session.CyclePauseAsync();
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or ObjectDisposedException)
                {
                }
            }

            (Application.Current as App)?.ShowImageViewer(split.ImageFiles);
        }

        var playInputs = split.OtherInputs.ToList();
        if (playInputs.Count == 0 && split.ImageFiles.Count > 0)
        {
            // Everything submitted was an image and the viewer has it.
            return;
        }

        if (playInputs.Count > 0)
        {
            UrlBox.Text = playInputs[0];
        }
        else if (inputs.Count > 0)
        {
            UrlBox.Text = inputs[0];
        }

        // Auto playlist: keep the current queue, add the new local file(s) and jump to the first new item.
        if (allowAutoPlaylist && playInputs.Count > 0 && _settings.AutoPlaylist && _session.HasMedia &&
            !_session.IsLoadingMedia && !_session.IsEnded)
        {
            try
            {
                if (await _session.AppendAndPlayLocalInputsAsync(playInputs))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or ObjectDisposedException)
            {
                // Fall through to a normal load.
            }
        }

        // Empty input still reaches the session so Play / Enter shows "Enter or paste a link first."
        await _session.LoadAsync(playInputs, headers, PlaylistModeCheck.IsChecked == true, GetSelectedQuality());
    }

    private async Task RetryLastAttemptAsync()
    {
        if (_isClosing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_session.LastAttemptInput))
        {
            await StartFromBarAsync();
            return;
        }

        UrlBox.Text = _session.LastAttemptInput;
        ClosePopups();
        CancelTimelineScrub();
        _pendingMiniDrag = false;
        CancelAuxiliaryOperations();
        await _session.RetryAsync();
    }

    private async Task StopPlaybackAsync()
    {
        if (_isClosing || _editorActive)
        {
            return;
        }

        _pendingMiniDrag = false;
        ClosePopups();
        CancelTimelineScrub();
        HideReplayPopup();
        await _session.StopAsync();
        ResetThumbnailUi();
        OnMediaResetTools();
        UpdateEditorButtonAvailability();
        UpdateCacheReadout();
        UpdateHwdecReadout();
        UpdateTimelineUi();
        UpdateTransportLabels();
        RefreshIdleSurface();
        FocusKeyboardSurface();
    }

    private void ShowBinaryMissingError(BinaryMissingException ex)
    {
        if (string.Equals(ex.BinaryName, BinaryLocator.YtDlpFileName, StringComparison.OrdinalIgnoreCase))
        {
            ShowErrorOverlay("yt-dlp.exe is missing", ex.Message, ErrorAction.LocateYtDlp, "Open settings", ErrorAction.OpenSettings);
        }
        else
        {
            ShowErrorOverlay("mpv.exe is missing", ex.Message, ErrorAction.LocateMpv, "Open settings", ErrorAction.OpenSettings);
        }
    }

    // =====================================================================
    // Session events (the window renders state and forwards input)
    // =====================================================================

    private void Session_StateChanged(object? sender, PlaybackStateChangedEventArgs e)
    {
        if (!_uiReady || _isClosing)
        {
            return;
        }

        // Any path that leaves the held-end state (timeline, storyboard, chapter jump, Replay) owns
        // closing the Replay overlay here, instead of each mouse handler hiding it separately.
        if (!_session.IsEnded)
        {
            HideReplayPopup();
        }

        var changes = e.Changes;
        if (_editorActive)
        {
            HandleEditorSessionChanged(changes);
        }

        RefreshPlaylistNav();

        if (changes.HasFlag(PlaybackStateChange.Transport))
        {
            UpdatePlayPauseVisuals();
            UpdateMuteVisuals();
            UpdateVolumeUi();
            UpdatePlaybackUi();
        }

        if (changes.HasFlag(PlaybackStateChange.Timeline))
        {
            var now = Environment.TickCount64;
            if (now - _lastTimelineUiTick >= 100 || Timeline.IsDragging)
            {
                _lastTimelineUiTick = now;
                UpdateTimelineUi();
                UpdateTransportLabels();
                if (_editorActive)
                {
                    UpdateEditorTimelineUi();
                }
            }
        }

        if (changes.HasFlag(PlaybackStateChange.Cache))
        {
            var now = Environment.TickCount64;
            if (now - _lastCacheUiTick >= 1000)
            {
                _lastCacheUiTick = now;
                UpdateCacheReadout();
            }
        }

        if (changes.HasFlag(PlaybackStateChange.Hwdec))
        {
            UpdateHwdecReadout();
        }

        if (changes.HasFlag(PlaybackStateChange.Tracks))
        {
            UpdateTrackLists();
            UpdatePlayPauseVisuals();
            UpdateMediaSurfaces();
        }

        if (changes.HasFlag(PlaybackStateChange.Delays))
        {
            UpdateDelayUi();
        }

        if (changes.HasFlag(PlaybackStateChange.Loops))
        {
            UpdateLoopMarkers();
        }

        if (changes.HasFlag(PlaybackStateChange.Chapters))
        {
            UpdateChaptersUi();
        }

        if (changes.HasFlag(PlaybackStateChange.SubtitleFile))
        {
            _ = RefreshSubtitleLaneAsync();
        }

        if (changes.HasFlag(PlaybackStateChange.NowPlaying))
        {
            UpdateNowPlayingText();
            UpdatePipeBadge();
            UpdateAudioSurface();
            UpdateMediaSurfaces();
            UpdateResolutionOptionsMode();
            UpdateEditorButtonAvailability();
        }
    }

    private void Session_LoadingStarted(object? sender, PlaybackLoadingEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        _pendingMiniDrag = false;
        CancelTimelineScrub();
        HideReplayPopup();
        UpdateEditorButtonAvailability();
        OnMediaResetTools();
        _loadingTitle = e.Title ?? "";
        PipeBadge.Visibility = Visibility.Collapsed;
        ResetThumbnailUi();
        if (!string.IsNullOrWhiteSpace(e.ThumbnailUrl))
        {
            StartThumbnailLoad(e.ThumbnailUrl);
        }

        UpdateNowPlayingText();
        UpdateAudioSurface();
        UpdateResolutionOptionsMode();
        ShowLoadingOverlay(e.Title ?? "", e.Detail ?? "", e.ThumbnailUrl);
    }

    private void Session_MediaLoaded(object? sender, PlaybackMediaLoadedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        StopLoadingAnimation();
        Overlay.Visibility = Visibility.Collapsed;
        MiniPlaceholder.Visibility = Visibility.Collapsed;
        _pendingMiniDrag = false;
        HideReplayPopup();
        PipeBadge.Visibility = _session.HasMedia && _session.IsPipeFallbackActive ? Visibility.Visible : Visibility.Collapsed;

        UpdatePlayPauseVisuals();
        UpdateNowPlayingText();
        UpdateTransportLabels();
        UpdateTimelineUi();
        UpdateTrackLists();
        UpdateDelayUi();
        UpdateAudioSurface();
        UpdateMediaSurfaces();
        UpdateResolutionOptionsMode();

        _editorLoadTcs?.TrySetResult(true);
        UpdateEditorButtonAvailability();
        UpdateChaptersUi();
        UpdateLoopMarkers();
        SetupPreviewForCurrentMedia();
        OnEditorMediaLoaded();

        if (_isFullscreen)
        {
            ShowFullscreenChrome();
        }
        else
        {
            HideMiniOverlay();
        }
    }

    private void Session_PlaybackFailed(object? sender, PlaybackFailedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        _pendingMiniDrag = false;
        _editorLoadFailed = true;
        _editorLoadTcs?.TrySetResult(false);
        UpdateEditorButtonAvailability();
        if (_editorActive)
        {
            HandleEditorPlaybackFailed();
            ShowToast("The video stopped playing. Exit editor mode to return to the player.", 6);
            return;
        }

        HandlePlaybackStartError(e.Exception);
    }

    private void HandlePlaybackStartError(Exception ex)
    {
        switch (ex)
        {
            case PlaybackInputException input:
                ShowErrorOverlay("That link did not work", input.Message, ErrorAction.Dismiss, "", ErrorAction.None);
                break;
            case DrmProtectedException drm:
                ShowErrorOverlay("This stream is DRM-protected", drm.Message, ErrorAction.Dismiss, "", ErrorAction.None);
                break;
            case BinaryMissingException missing:
                ShowBinaryMissingError(missing);
                break;
            case MediaResolutionException media:
                ShowErrorOverlay("Could not open this link", media.Message, ErrorAction.Retry, "Dismiss", ErrorAction.Dismiss);
                break;
            default:
                ShowErrorOverlay(
                    "Could not open this link",
                    "Something went wrong while opening this link. " + ex.Message,
                    ErrorAction.Retry,
                    "Dismiss",
                    ErrorAction.Dismiss);
                break;
        }

        UpdateAudioSurface();
        UpdateMediaSurfaces();
    }

    private void Session_PlaybackEnded(object? sender, PlaybackEndedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        _pendingMiniDrag = false;
        HideMiniOverlay();

        if (_editorActive)
        {
            HandleEditorPlaybackEnded(e);
            if (e.IsError)
            {
                ShowToast("Playback stopped. Exit editor mode to return to the player.", 6);
            }

            return;
        }

        UpdateEditorButtonAvailability();
        if (e.IsError)
        {
            ResetThumbnailUi();
            UpdateNowPlayingText();
            UpdateTrackLists();
            UpdateTimelineUi();
            UpdateTransportLabels();
            UpdateDelayUi();
            UpdateAudioSurface();
            ShowErrorOverlay(e.Title, e.Message, ErrorAction.Retry, "Dismiss", ErrorAction.Dismiss);
            return;
        }

        // The last item ended: the last frame stays on screen with a Replay button.
        UpdatePlayPauseVisuals();
        UpdateTransportLabels();
        UpdateTimelineUi();
        UpdateAudioSurface();
        UpdateMediaSurfaces();
        if (e.IsReplayAvailable && _session.HasMedia)
        {
            ShowReplayPopup();
        }
        else
        {
            HideReplayPopup();
            ResetThumbnailUi();
            RefreshIdleSurface();
        }
    }

    private void Session_Notice(object? sender, PlaybackNoticeEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        ShowToast(e.Message, e.Seconds);
    }

    private void UpdatePipeBadge()
    {
        if (PipeBadge is null)
        {
            return;
        }

        PipeBadge.Visibility = _session.HasMedia && _session.IsPipeFallbackActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateAudioSurface()
    {
        if (AudioSurfaceTitle is null)
        {
            return;
        }

        AudioSurfaceTitle.Text = string.IsNullOrWhiteSpace(_session.CurrentTitle) ? "Audio" : _session.CurrentTitle;
        AudioSurfaceTitle.ToolTip = _session.CurrentTitle;

        var parts = new List<string>();
        if (_session.HasQueue && _session.QueueIndex >= 0)
        {
            parts.Add($"Item {_session.QueueIndex + 1} of {_session.QueueCount}");
        }

        if (!string.IsNullOrWhiteSpace(_session.CurrentStreamLabel))
        {
            parts.Add(_session.CurrentStreamLabel);
        }

        if (!string.IsNullOrWhiteSpace(_session.CurrentHostLabel))
        {
            parts.Add(_session.CurrentHostLabel);
        }

        AudioSurfaceSubtitle.Text = parts.Count > 0 ? string.Join(" · ", parts) : "Audio only";
    }

    private void UpdateMediaSurfaces()
    {
        if (AudioSurface is null || Overlay is null)
        {
            return;
        }

        var overlayVisible = Overlay.Visibility == Visibility.Visible;
        var hasMedia = _session.HasMedia;
        var editorGap = _editorActive && _editorMainInGap;
        AudioSurface.Visibility = !overlayVisible && hasMedia && _session.IsAudioOnly
            ? Visibility.Visible
            : Visibility.Collapsed;
        VideoHost.SetSurfaceVisible(!overlayVisible && hasMedia && !_session.IsAudioOnly && !editorGap);
        if (MiniOverlayPopup is not null)
        {
            MiniOverlayPopup.PlacementTarget = _session.IsAudioOnly ? ViewportContainer : VideoHost;
        }
    }

    private void UpdateTrackLists()
    {
        if (SubOffCheck is null)
        {
            return;
        }

        SubOffCheck.Visibility = _session.SelectedSid is null ? Visibility.Visible : Visibility.Collapsed;
        NoSubtitleTracksText.Visibility = _session.SubtitleTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoAudioTracksText.Visibility = _session.AudioTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // =====================================================================
    // Overlay panels and status readouts
    // =====================================================================

    private void SetOverlayMode(OverlayMode mode)
    {
        _overlayMode = mode;
        // The Replay button belongs to the held last frame only; idle, loading, error and setup
        // panels cover the viewport and must never have it floating on top.
        HideReplayPopup();
        Overlay.Visibility = Visibility.Visible;
        UpdateMediaSurfaces();

        IdlePanel.Visibility = mode == OverlayMode.Idle ? Visibility.Visible : Visibility.Collapsed;
        SetupPanel.Visibility = mode == OverlayMode.Setup ? Visibility.Visible : Visibility.Collapsed;
        LoadingPanel.Visibility = mode == OverlayMode.Loading ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = mode == OverlayMode.Error ? Visibility.Visible : Visibility.Collapsed;

        if (mode != OverlayMode.Loading)
        {
            StopLoadingAnimation();
        }

        RefreshOverlayForMode();
        HideSurfaceWhenOverlayVisible();
    }

    /// <summary>
    /// WPF's HwndHost shows its hosted window once when the main window is first shown (and again
    /// when restored from minimized). The video host must stay hidden while a WPF overlay is in
    /// front of it, so hide it again after the current layout/shown pass has finished.
    /// </summary>
    private void HideSurfaceWhenOverlayVisible()
    {
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosing && Overlay.Visibility == Visibility.Visible)
            {
                UpdateMediaSurfaces();
            }
        }), DispatcherPriority.ApplicationIdle);
    }

    private void RefreshOverlayForMode()
    {
        if (Overlay.Visibility != Visibility.Visible)
        {
            MiniPlaceholder.Visibility = Visibility.Collapsed;
            return;
        }

        if (_isMini && !_isFullscreen)
        {
            OverlayContent.Visibility = Visibility.Collapsed;
            MiniPlaceholder.Visibility = Visibility.Visible;
            UpdateMiniStatusText();
        }
        else
        {
            OverlayContent.Visibility = Visibility.Visible;
            MiniPlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateMiniStatusText()
    {
        if (MiniStatusText is null)
        {
            return;
        }

        var text = _overlayMode switch
        {
            OverlayMode.Loading => string.IsNullOrWhiteSpace(_loadingTitle) ? "Opening stream…" : Shorten(_loadingTitle, 42),
            OverlayMode.Error => _miniStatusText,
            OverlayMode.Setup => "Setup needed — restore the window",
            _ => "Nothing playing"
        };

        MiniStatusText.Text = text;
    }

    private void ShowIdleOverlay()
    {
        _miniStatusText = "Nothing playing";
        _recentShowAll = false;
        UpdateIdleRecentUi();
        SetOverlayMode(OverlayMode.Idle);
    }

    private void ShowSetupOverlay()
    {
        _miniStatusText = "Setup needed";
        UpdateSetupUi();
        SetOverlayMode(OverlayMode.Setup);
    }

    private void UpdateSetupUi()
    {
        var hasMpv = _binaries.HasMpv;
        var hasYtDlp = _binaries.HasYtDlp;

        if (!hasMpv && !hasYtDlp)
        {
            SetupTitleText.Text = "Two small helpers are missing";
            SetupBodyText.Text = "Spektor needs mpv.exe to play video and yt-dlp.exe to read streaming-site links. Put both in the bin folder next to Spektor.exe, or choose them here. Nothing is bundled with the app.";
        }
        else if (!hasMpv)
        {
            SetupTitleText.Text = "Add the playback engine";
            SetupBodyText.Text = "mpv.exe does the actual playing, and it is missing. Put mpv.exe in the bin folder next to Spektor.exe, or choose it here.";
        }
        else if (!hasYtDlp)
        {
            SetupTitleText.Text = "Add the link grabber";
            SetupBodyText.Text = "Local files and direct .m3u8 / .mpd links already play. Add yt-dlp.exe to open streaming-site links. You can continue without it for now and add it later in Settings.";
        }
        else
        {
            SetupTitleText.Text = "Both helpers are ready";
            SetupBodyText.Text = "mpv.exe and yt-dlp.exe are in place. Paste a link or open a local file to start watching.";
        }

        MpvStatusDot.Fill = hasMpv ? (Brush)FindResource("SignalBrush") : (Brush)FindResource("ErrorBrush");
        MpvStatusText.Text = hasMpv ? "Found · " + _binaries.MpvPath : "Missing · expected at " + Path.Combine(_binaries.BinDirectory, BinaryLocator.MpvFileName);
        MpvLocateButton.Content = hasMpv ? "Change…" : "Locate mpv.exe";

        YtDlpStatusDot.Fill = hasYtDlp ? (Brush)FindResource("SignalBrush") : (Brush)FindResource("ErrorBrush");
        YtDlpStatusText.Text = hasYtDlp ? "Found · " + _binaries.YtDlpPath : "Missing · expected at " + Path.Combine(_binaries.BinDirectory, BinaryLocator.YtDlpFileName);
        YtDlpLocateButton.Content = hasYtDlp ? "Change…" : "Locate yt-dlp.exe";

        SetupBinPathText.Text = "bin folder: " + _binaries.BinDirectory;
        SetupBinPathText.ToolTip = _binaries.BinDirectory;

        SetupContinueButton.Content = hasYtDlp ? "Continue" : "Continue without yt-dlp";
        SetupContinueButton.Visibility = hasMpv ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowLoadingOverlay(string title, string detail, string? thumbnailUrl = null)
    {
        _loadingTitle = title ?? "";
        _miniStatusText = "Opening stream…";
        LoadingTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Opening stream…" : title;
        LoadingTitleText.ToolTip = title;
        LoadingDetailText.Text = detail ?? "";

        var hasThumb = !string.IsNullOrWhiteSpace(thumbnailUrl);
        LoadingThumbBorder.Visibility = hasThumb ? Visibility.Visible : Visibility.Collapsed;
        if (hasThumb)
        {
            if (!string.Equals(LoadingThumbImage.Tag as string, thumbnailUrl, StringComparison.Ordinal))
            {
                LoadingThumbImage.Source = null;
                LoadingThumbImage.Tag = thumbnailUrl;
            }

            if (LoadingThumbImage.Source is null && LoadingThumbFallback is not null)
            {
                LoadingThumbFallback.Visibility = Visibility.Visible;
            }
        }
        else
        {
            LoadingThumbImage.Source = null;
            LoadingThumbImage.Tag = null;
        }

        SetOverlayMode(OverlayMode.Loading);
        StartLoadingAnimation();
    }

    private void ShowErrorOverlay(string title, string detail, ErrorAction primary, string secondaryLabel, ErrorAction secondary)
    {
        _miniStatusText = "Could not open link";
        _errorPrimaryAction = primary;
        _errorSecondaryAction = secondary;

        ErrorTitleText.Text = title;
        ErrorDetailText.Text = detail;

        ErrorPrimaryButton.Content = LabelForAction(primary);
        ErrorPrimaryButton.Visibility = primary == ErrorAction.None ? Visibility.Collapsed : Visibility.Visible;

        ErrorSecondaryButton.Content = secondaryLabel;
        ErrorSecondaryButton.Visibility = secondary == ErrorAction.None || string.IsNullOrWhiteSpace(secondaryLabel)
            ? Visibility.Collapsed
            : Visibility.Visible;

        SetOverlayMode(OverlayMode.Error);
    }

    private static string LabelForAction(ErrorAction action) => action switch
    {
        ErrorAction.Retry => "Try again",
        ErrorAction.Dismiss => "Dismiss",
        ErrorAction.LocateMpv => "Locate mpv.exe",
        ErrorAction.LocateYtDlp => "Locate yt-dlp.exe",
        ErrorAction.OpenSettings => "Open settings",
        _ => ""
    };

    private void StartLoadingAnimation()
    {
        if (LoadingBarTransform is null)
        {
            return;
        }

        StopLoadingAnimation();
        _loadingAnimation = new DoubleAnimation(0, 228, TimeSpan.FromMilliseconds(1150))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        LoadingBarTransform.BeginAnimation(TranslateTransform.XProperty, _loadingAnimation);
    }

    private void StopLoadingAnimation()
    {
        if (LoadingBarTransform is null)
        {
            return;
        }

        LoadingBarTransform.BeginAnimation(TranslateTransform.XProperty, null);
        LoadingBarTransform.X = 0;
        _loadingAnimation = null;
    }

    private void UpdateCacheReadout()
    {
        if (CacheReadout is null)
        {
            return;
        }

        var megabytes = _session.FwBytes / (1024.0 * 1024.0);
        CacheReadout.Text = string.Create(CultureInfo.InvariantCulture, $"RAM {megabytes:0.0} MB");
        CacheReadout.ToolTip = string.Create(
            CultureInfo.InvariantCulture,
            $"Forward cache in RAM: {megabytes:0.0} MB (limit {_settings.ForwardBufferMb} MB). Back cache limit {_settings.BackBufferMb} MB.");
        CachePulse.Opacity = _session.HasMedia ? 0.95 : 0.35;
        CachePulse.Fill = _session.HasMedia ? (Brush)FindResource("SignalBrush") : (Brush)FindResource("AshBrush");
    }

    private void UpdateHwdecReadout()
    {
        if (HwdecReadout is null)
        {
            return;
        }

        var value = (_session.HwdecCurrent ?? "").Trim();
        if (value.Length == 0 || value.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            HwdecReadout.Text = _session.HasMedia ? "HW software" : "HW idle";
            HwdecReadout.ToolTip = _session.HasMedia
                ? "mpv is decoding in software (hwdec-current is empty)."
                : "Hardware decoder readout (hwdec-current).";
            return;
        }

        HwdecReadout.Text = "HW " + value;
        HwdecReadout.ToolTip = "Active hardware decoder reported by mpv: " + value;
    }

    private void UpdateNowPlayingText()
    {
        if (NowPlayingTitle is null)
        {
            return;
        }

        NowPlayingTitle.Text = string.IsNullOrWhiteSpace(_session.CurrentTitle) ? "Nothing playing" : _session.CurrentTitle;
        NowPlayingTitle.ToolTip = _session.CurrentTitle;

        var parts = new List<string>();
        if (_session.HasQueue && _session.QueueIndex >= 0)
        {
            parts.Add($"Item {_session.QueueIndex + 1} of {_session.QueueCount}");
        }

        if (_session.Buffering && _session.HasMedia)
        {
            parts.Add("Buffering…");
        }

        if (!string.IsNullOrWhiteSpace(_session.CurrentStreamLabel))
        {
            parts.Add(_session.CurrentStreamLabel);
        }

        if (!string.IsNullOrWhiteSpace(_session.CurrentHostLabel))
        {
            parts.Add(_session.CurrentHostLabel);
        }

        NowPlayingSubtitle.Text = parts.Count > 0 ? string.Join(" · ", parts) : "Paste a link or drop a file";
        UpdateFileDetailsAction();
    }

    private void UpdateFileDetailsAction()
    {
        if (FileDetailsButton is null)
        {
            return;
        }

        var show = _session.HasMedia && _session.IsLocalPlayback && !_session.IsLoadingMedia;
        FileDetailsButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (DeleteFileButton is not null)
        {
            DeleteFileButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // =====================================================================
    // Thumbnails
    // =====================================================================

    private static HttpClient CreateThumbnailHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Spektor/1.0");
        return client;
    }

    private void ResetThumbnailUi()
    {
        CancelAndDispose(ref _thumbnailCts);
        if (StatusThumbnailImage is null)
        {
            return;
        }

        var fallback = FindName("StatusThumbnailFallback") as FrameworkElement;
        if (fallback is not null && fallback is not Image)
        {
            fallback.Visibility = Visibility.Visible;
        }

        StatusThumbnailImage.Source = null;
        StatusThumbnailImage.Visibility = Visibility.Collapsed;
        LoadingThumbImage.Source = null;
        LoadingThumbImage.Tag = null;
        if (LoadingThumbFallback is not null)
        {
            LoadingThumbFallback.Visibility = Visibility.Visible;
        }
    }

    private async void StartThumbnailLoad(string? url)
    {
        CancelAndDispose(ref _thumbnailCts);
        if (StatusThumbnailImage is null)
        {
            return;
        }

        StatusThumbnailImage.Source = null;
        StatusThumbnailImage.Visibility = Visibility.Collapsed;
        var fallback = FindName("StatusThumbnailFallback") as FrameworkElement;
        if (fallback is not null && fallback is not Image)
        {
            fallback.Visibility = Visibility.Visible;
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;
        try
        {
            var bitmap = await DownloadBitmapAsync(url, cts.Token);
            if (bitmap is null || cts.IsCancellationRequested || _isClosing)
            {
                return;
            }

            if (!string.Equals(_session.CurrentThumbnailUrl, url, StringComparison.Ordinal))
            {
                return;
            }

            StatusThumbnailImage.Source = bitmap;
            StatusThumbnailImage.Visibility = Visibility.Visible;
            if (fallback is not null && fallback is not Image)
            {
                fallback.Visibility = Visibility.Collapsed;
            }

            if (LoadingThumbBorder.Visibility == Visibility.Visible)
            {
                LoadingThumbImage.Source = bitmap;
                LoadingThumbImage.Tag = url;
                if (LoadingThumbFallback is not null)
                {
                    LoadingThumbFallback.Visibility = Visibility.Collapsed;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or NotSupportedException or InvalidOperationException)
        {
            // Thumbnails are optional decoration; ignore failures.
        }
    }

    private static async Task<BitmapImage?> DownloadBitmapAsync(string url, CancellationToken cancellationToken)
    {
        if (!UrlInspector.TryGetHttpUri(url, out var uri))
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await ThumbnailHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (response.Content.Headers.ContentLength is > 8 * 1024 * 1024)
        {
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token);
        if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
        {
            return null;
        }

        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // =====================================================================
    // Transport controls and keyboard
    // =====================================================================

    private QualityOption? SelectedQualityOption => ResolutionBox.SelectedItem as QualityOption;

    private VideoQuality GetSelectedQuality() => SelectedQualityOption?.Value ?? VideoQuality.Best;

    /// <summary>
    /// The single bottom Resolution dropdown changes with the detected video type. Local files and
    /// direct links list Source (live scale); streaming-site links list Best and Audio Only (yt-dlp
    /// reloads at the chosen version). The selected value carries across the switch.
    /// </summary>
    private void UpdateResolutionOptionsMode(bool force = false)
    {
        if (ResolutionBox is null)
        {
            return;
        }

        var streaming = _session.IsStreamingSource;
        if (!force && streaming == _streamingResolutionMode && ResolutionBox.ItemsSource is not null)
        {
            return;
        }

        var selected = GetSelectedQuality();
        _streamingResolutionMode = streaming;
        var options = streaming ? StreamingResolutionOptions : LocalResolutionOptions;
        var match = options.FirstOrDefault(o => o.Value == selected) ?? options[0];
        _suppressQualityEvent = true;
        try
        {
            if (!ReferenceEquals(ResolutionBox.ItemsSource, options))
            {
                ResolutionBox.ItemsSource = options;
            }

            if (!ReferenceEquals(ResolutionBox.SelectedItem, match))
            {
                ResolutionBox.SelectedItem = match;
            }
        }
        finally
        {
            _suppressQualityEvent = false;
        }

        ResolutionBox.ToolTip = streaming
            ? "Quality for streaming links. Best lets yt-dlp choose; other choices reload the link at that version and keep the position."
            : "Preview resolution for local files and direct links. It scales the playing video right away with no reload.";
    }

    private void SelectQuality(VideoQuality quality)
    {
        UpdateResolutionOptionsMode();
        if (ResolutionBox.ItemsSource is not IEnumerable<QualityOption> options)
        {
            return;
        }

        var match = options.FirstOrDefault(o => o.Value == quality) ?? options.First();
        _suppressQualityEvent = true;
        try
        {
            if (!ReferenceEquals(ResolutionBox.SelectedItem, match))
            {
                ResolutionBox.SelectedItem = match;
            }
        }
        finally
        {
            _suppressQualityEvent = false;
        }

        if (_uiReady)
        {
            _ = _session.SetPlaybackQualityAsync(GetSelectedQuality());
        }
    }

    private void ResolutionBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressQualityEvent)
        {
            return;
        }

        var quality = (ResolutionBox.SelectedItem as QualityOption)?.Value ?? VideoQuality.Best;
        SelectQuality(quality);
    }

    private void PlaybackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (PlaybackToggle.IsChecked != true)
        {
            return;
        }

        if (CcToggle.IsChecked == true)
        {
            CcToggle.IsChecked = false;
        }

        if (AudioToggle.IsChecked == true)
        {
            AudioToggle.IsChecked = false;
        }

        UpdatePlaybackUi(forceInputs: true);
        PositionPopupAbove(PlaybackPopup, PlaybackToggle, 324 + 44);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (PlaybackToggle.IsChecked == true)
            {
                PlaybackSpeedInput.Focus();
                PlaybackSpeedInput.SelectAll();
            }
        }), DispatcherPriority.Input);
    }

    private void PlaybackPopup_Closed(object? sender, EventArgs e)
    {
        if (_isFullscreen)
        {
            StartFullscreenChromeTimer();
        }
    }

    private void PlaybackInput_LostFocus(object sender, RoutedEventArgs e) => ApplyPlaybackInputsFromFields();

    private void PlaybackInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ApplyPlaybackInputsFromFields();
            return;
        }

        if (e.Key == Key.Escape)
        {
            // The popup has its own window, so the main window's Esc handler never sees these keys.
            e.Handled = true;
            PlaybackToggle.IsChecked = false;
            UpdatePlaybackUi(forceInputs: true);
            FocusKeyboardSurface();
        }
    }

    private void PlaybackSpeedChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
        {
            PlaybackSpeedInput.Text = text;
            _ = ApplyPlaybackSpeedAsync(speed);
        }
    }

    private void PlaybackFpsChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string text })
        {
            return;
        }

        if (string.Equals(text, "source", StringComparison.OrdinalIgnoreCase))
        {
            PlaybackFpsInput.Text = "";
            _ = ApplyPlaybackFrameRateAsync(null);
        }
        else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps))
        {
            PlaybackFpsInput.Text = text;
            _ = ApplyPlaybackFrameRateAsync(fps);
        }
    }

    /// <summary>Reads both fields when the user finishes typing (Enter or leaving the field). Bad values keep the old setting.</summary>
    private void ApplyPlaybackInputsFromFields()
    {
        if (PlaybackSpeedInput is null || PlaybackFpsInput is null)
        {
            return;
        }

        var speedText = (PlaybackSpeedInput.Text ?? "").Trim().TrimEnd('×', 'x', 'X').Trim();
        if (!double.TryParse(speedText, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) ||
            !double.IsFinite(speed) || speed < 0.25 || speed > 4.0)
        {
            ShowPlaybackError("Speed must be a number from 0.25 to 4.");
            UpdatePlaybackUi(forceInputs: true);
            return;
        }

        int? fps = null;
        var fpsText = (PlaybackFpsInput.Text ?? "").Trim().ToLowerInvariant().Replace("fps", "", StringComparison.Ordinal).Trim();
        if (fpsText.Length > 0 && fpsText != "source" && fpsText != "auto")
        {
            if (!int.TryParse(fpsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFps) || parsedFps < 1 || parsedFps > 240)
            {
                ShowPlaybackError("Frame rate must be a whole number from 1 to 240, or Source.");
                UpdatePlaybackUi(forceInputs: true);
                return;
            }

            fps = parsedFps;
        }

        ShowPlaybackError(null);
        if (Math.Abs(speed - _session.Speed) > 0.001)
        {
            _ = ApplyPlaybackSpeedAsync(speed);
        }

        if (fps != _session.FrameRateOverride)
        {
            _ = ApplyPlaybackFrameRateAsync(fps);
        }

        UpdatePlaybackUi(forceInputs: true);
    }

    private async Task ApplyPlaybackSpeedAsync(double speed)
    {
        var clamped = Math.Clamp(Math.Round(speed, 2), 0.25, 4.0);
        ShowPlaybackError(null);
        await _session.SetSpeedAsync(clamped);
        UpdatePlaybackUi(forceInputs: PlaybackPopup.IsOpen);
    }

    private async Task ApplyPlaybackFrameRateAsync(int? fps)
    {
        var clamped = fps is { } value ? Math.Clamp(value, 1, 240) : (int?)null;
        ShowPlaybackError(null);
        await _session.SetFrameRateAsync(clamped);
        UpdatePlaybackUi(forceInputs: PlaybackPopup.IsOpen);
    }

    private void ShowPlaybackError(string? message)
    {
        if (PlaybackErrorText is null)
        {
            return;
        }

        PlaybackErrorText.Text = message ?? "";
        PlaybackErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdatePlaybackUi(bool forceInputs = false)
    {
        if (PlaybackBadgeText is null || PlaybackToggle is null)
        {
            return;
        }

        var speedText = PlaybackFormatting.FormatSpeed(_session.Speed);
        var sourceFps = _session.SourceFrameRate;
        var sourceKnown = sourceFps > 0.01 && double.IsFinite(sourceFps);
        var fps = PlaybackFormatting.DisplayFrameRate(_session.FrameRateOverride, sourceFps);
        var overridden = _session.FrameRateOverride is not null;
        PlaybackBadgeText.Text = PlaybackFormatting.FormatBadge(_session.Speed, _session.FrameRateOverride, sourceFps);
        PlaybackToggle.ToolTip = overridden
            ? $"Playback {speedText}× with a {fps} fps preview" + (sourceKnown ? $" (source {sourceFps:0.###} fps)" : "")
            : $"Playback {speedText}× at {fps} fps" + (sourceKnown ? " (source rate)" : " (assumed until a video loads)");

        if (PlaybackSourceRateText is not null)
        {
            PlaybackSourceRateText.Text = sourceKnown
                ? $"Source rate: {sourceFps.ToString("0.###", CultureInfo.InvariantCulture)} fps"
                : "Source rate: unknown until a video loads";
        }

        if (PlaybackSpeedInput is not null && (forceInputs || !PlaybackSpeedInput.IsKeyboardFocusWithin))
        {
            if (!string.Equals(PlaybackSpeedInput.Text, speedText, StringComparison.Ordinal))
            {
                PlaybackSpeedInput.Text = speedText;
            }
        }

        if (PlaybackFpsInput is not null && (forceInputs || !PlaybackFpsInput.IsKeyboardFocusWithin))
        {
            var fpsText = _session.FrameRateOverride is { } value ? value.ToString(CultureInfo.InvariantCulture) : "";
            if (!string.Equals(PlaybackFpsInput.Text, fpsText, StringComparison.Ordinal))
            {
                PlaybackFpsInput.Text = fpsText;
            }
        }
    }

    private void UpdateVolumeUi()
    {
        var value = Math.Clamp(Math.Round(_session.Volume), 0, 300);
        _suppressVolumeEvent = true;
        try
        {
            if (Math.Abs(VolumeSlider.Value - value) > 0.01)
            {
                VolumeSlider.Value = value;
            }
        }
        finally
        {
            _suppressVolumeEvent = false;
        }

        VolumePercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{value:0}%");
        VolumePercentText.Foreground = (Brush)FindResource(value > 150 ? "SignalLightBrush" : "FogBrush");
        VolumeSlider.ToolTip = string.Create(CultureInfo.InvariantCulture, $"Volume {value:0}% (0–300%, above 150% boosts)");
        if (_editorActive)
        {
            UpdateEditorVolumeUi();
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _suppressVolumeEvent)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(e.NewValue), 0, 300);
        _ = _session.SetVolumeAsync(value);
    }

    private Task AdjustVolumeAsync(double delta) => _session.ChangeVolumeAsync(delta);

    private Task ToggleMuteAsync() => _session.ToggleMuteAsync();

    private void UpdateMuteVisuals()
    {
        if (VolumeWavesIcon is null)
        {
            return;
        }

        var mutedVisibility = _session.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        var wavesVisibility = _session.IsMuted ? Visibility.Collapsed : Visibility.Visible;
        VolumeWavesIcon.Visibility = wavesVisibility;
        MuteCrossIcon.Visibility = mutedVisibility;
        MiniVolumeWavesIcon.Visibility = wavesVisibility;
        MiniMuteCrossIcon.Visibility = mutedVisibility;

        var fog = (Brush)FindResource("FogBrush");
        var signalLight = (Brush)FindResource("SignalLightBrush");
        var paper = (Brush)FindResource("PaperBrush");
        MuteButton.Foreground = _session.IsMuted ? signalLight : fog;
        MiniMuteButton.Foreground = _session.IsMuted ? signalLight : paper;
        var tip = _session.IsMuted ? "Unmute (M)" : "Mute (M)";
        MuteButton.ToolTip = tip;
        MiniMuteButton.ToolTip = tip;
        if (_editorActive)
        {
            UpdateEditorVolumeUi();
        }
    }

    private void UpdatePlayPauseVisuals()
    {
        if (PlayIcon is null)
        {
            return;
        }

        var showPause = _session.HasMedia && !_session.IsPaused;
        PlayIcon.Visibility = showPause ? Visibility.Collapsed : Visibility.Visible;
        PauseIcon.Visibility = showPause ? Visibility.Visible : Visibility.Collapsed;
        MiniPlayIcon.Visibility = showPause ? Visibility.Collapsed : Visibility.Visible;
        MiniPauseIcon.Visibility = showPause ? Visibility.Visible : Visibility.Collapsed;

        var tip = _session.HasMedia
            ? (_session.IsEnded ? "Replay (Space)" : _session.IsPaused ? "Play (Space)" : "Pause (Space)")
            : "Play (Space)";
        PlayPauseButton.ToolTip = tip;
        MiniPlayButton.ToolTip = _session.IsEnded ? "Replay" : _session.IsPaused ? "Play" : "Pause";
        if (_editorActive)
        {
            UpdateEditorTransportVisuals();
        }
    }

    private async Task TogglePlayPauseAsync()
    {
        if (_editorActive)
        {
            await ToggleEditorPlayPauseAsync();
            return;
        }

        if (!_session.HasMedia)
        {
            if (!_session.IsLoadingMedia && !string.IsNullOrWhiteSpace(UrlBox.Text))
            {
                await StartFromBarAsync();
            }

            return;
        }

        if (_session.IsEnded)
        {
            await ReplayFromEndAsync();
            return;
        }

        await _session.CyclePauseAsync();
    }

    private void UpdateTimelineUi()
    {
        if (Timeline is null)
        {
            return;
        }

        var maximum = _session.Duration > 0.05 ? _session.Duration : 1.0;
        Timeline.Maximum = maximum;
        Timeline.IsActive = _session.HasMedia && _session.Duration > 0.05;

        var clampedPosition = Math.Clamp(_session.Position, 0, maximum);
        Timeline.Value = clampedPosition;
        Timeline.BufferedEnd = Math.Clamp(_session.BufferEnd, 0, maximum);
        Timeline.BufferedRanges = _session.BufferRanges;

        if (BufferBar is not null)
        {
            BufferBar.Maximum = maximum;
            BufferBar.IsActive = _session.HasMedia && _session.Duration > 0.05;
            BufferBar.Ranges = _session.BufferRanges;
        }

        if (!Timeline.IsDragging)
        {
            CurrentTimeText.Text = FormatTime(_session.Position);
        }

        if (_editorActive)
        {
            UpdateEditorTimelineUi();
        }
    }

    private void UpdateTransportLabels()
    {
        if (CurrentTimeText is null)
        {
            return;
        }

        if (!Timeline.IsDragging)
        {
            CurrentTimeText.Text = FormatTime(_session.Position);
        }

        TotalTimeText.Text = _session.Duration > 0.05
            ? FormatTime(_session.Duration)
            : _session.HasMedia ? "LIVE" : "00:00";
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var total = (long)Math.Floor(seconds);
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}");
    }

    private void Timeline_ScrubStarted(object? sender, EventArgs e)
    {
        if (_editorActive || _isClosing || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        HideReplayPopup();
        _timelineScrubGeneration++;
        _timelineScrubActive = true;
        _timelineScrubPausedForDrag = false;
        _timelineScrubSeekPending = false;
        _timelineScrubResumeOnRelease = _session.IsEnded || !_session.IsPaused;
    }

    private void Timeline_ScrubPreview(object? sender, SeekBarEventArgs e)
    {
        CurrentTimeText.Text = FormatTime(e.Seconds);
        if (!_editorActive && _settings.ShowSeekPreview)
        {
            ShowHoverPreview(e.Seconds);
        }

        if (_editorActive || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        _timelineScrubTarget = e.Seconds;
        _timelineScrubSeekPending = true;
        _ = PumpTimelineScrubSeeksAsync();
    }

    private async Task PumpTimelineScrubSeeksAsync()
    {
        if (_editorActive || !_session.HasMedia)
        {
            return;
        }

        if (!await _timelineScrubSeekLock.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (_timelineScrubResumeOnRelease && !_timelineScrubPausedForDrag && !_session.IsEnded && !_session.IsPaused)
            {
                _timelineScrubPausedForDrag = true;
                try
                {
                    // Hold playback for the drag so the picture follows the pointer; release resumes it.
                    await _session.SetPausedAsync(true);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            while (_timelineScrubSeekPending)
            {
                _timelineScrubSeekPending = false;
                var target = _timelineScrubTarget;
                if (_editorActive || _isClosing || !_session.HasMedia)
                {
                    return;
                }

                try
                {
                    // Each new pointer position replaces the last one, so the picture follows the drag.
                    await _session.SeekExactAsync(target);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _timelineScrubSeekLock.Release();
        }
    }

    private void Timeline_ScrubEnded(object? sender, EventArgs e)
    {
        if (_session.HasMedia && !Timeline.IsDragging)
        {
            CurrentTimeText.Text = FormatTime(_session.Position);
        }

        HideHoverPreview();
        if (_editorActive || !_timelineScrubActive)
        {
            return;
        }

        // SeekRequested follows this event on a normal release. If it does not (capture lost), finish with the last preview position.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_timelineScrubActive)
            {
                _ = FinishTimelineScrubAsync(_timelineScrubTarget);
            }
        }), DispatcherPriority.Input);
    }

    private void Timeline_SeekRequested(object? sender, SeekBarEventArgs e)
    {
        if (!_session.HasMedia)
        {
            return;
        }

        if (_editorActive || !_timelineScrubActive)
        {
            _ = _session.SeekAbsoluteAsync(e.Seconds);
            return;
        }

        _timelineScrubTarget = e.Seconds;
        _timelineScrubSeekPending = false;
        _ = FinishTimelineScrubAsync(e.Seconds);
    }

    private async Task FinishTimelineScrubAsync(double seconds)
    {
        if (!_timelineScrubActive)
        {
            return;
        }

        _timelineScrubActive = false;
        _timelineScrubSeekPending = false;
        var generation = _timelineScrubGeneration;
        var resume = _timelineScrubResumeOnRelease;
        _timelineScrubResumeOnRelease = false;
        _timelineScrubPausedForDrag = false;

        await _timelineScrubSeekLock.WaitAsync();
        try
        {
            if (generation == _timelineScrubGeneration && _session.HasMedia && !_editorActive && !_isClosing)
            {
                try
                {
                    await _session.SeekExactAsync(seconds);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _timelineScrubSeekLock.Release();
        }

        if (generation != _timelineScrubGeneration)
        {
            return;
        }

        if (resume && _session.HasMedia && !_editorActive && !_isClosing)
        {
            try
            {
                if (_session.IsPaused || _session.IsEnded)
                {
                    await _session.SetPausedAsync(false);
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        if (!_editorActive)
        {
            UpdateTimelineUi();
            UpdateTransportLabels();
        }
    }

    private void CancelTimelineScrub()
    {
        _timelineScrubGeneration++;
        _timelineScrubActive = false;
        _timelineScrubSeekPending = false;
        _timelineScrubResumeOnRelease = false;
        _timelineScrubPausedForDrag = false;
    }

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await TogglePlayPauseAsync();
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopPlaybackAsync();
    }

    private async void SkipBackButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await SkipAsync(-_skipSeconds, showIndicator: true);
    }

    private async void SkipForwardButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await SkipAsync(_skipSeconds, showIndicator: true);
    }

    private async void FrameBackButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await StepFrameAsync(forward: false);
    }

    private async void FrameForwardButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await StepFrameAsync(forward: true);
    }

    private async Task SkipAsync(double seconds, bool showIndicator = false)
    {
        if (!_session.HasMedia)
        {
            return;
        }

        if (_session.IsEnded)
        {
            if (seconds >= 0)
            {
                return;
            }

            // At the end the last frame is held for Replay: the back arrow and Left key seek
            // back from the end and resume playback.
            HideReplayPopup();
            await _session.SeekBackFromEndAsync(-seconds);
        }
        else
        {
            await _session.SeekRelativeAsync(seconds);
        }

        if (showIndicator)
        {
            var amount = Math.Max(1, (int)Math.Round(Math.Abs(seconds)));
            ShowSkipHud(seconds < 0 ? false : true, isFrames: false, amount);
        }
    }

    private async Task StepFrameAsync(bool forward)
    {
        if (!_session.HasMedia || _session.IsEnded || !_session.HasVideo)
        {
            return;
        }

        await _session.StepFrameAsync(forward);
        ShowSkipHud(forward, isFrames: true, 1);
    }

    private void UpdateSkipUi()
    {
        if (SkipBackLabel is null)
        {
            return;
        }

        var unit = _skipSeconds == 1 ? "second" : "seconds";
        var text = $"{_skipSeconds} s";
        SkipBackLabel.Text = text;
        SkipForwardLabel.Text = text;
        SkipBackButton.ToolTip = $"Back {_skipSeconds} {unit} (Left)";
        SkipForwardButton.ToolTip = $"Forward {_skipSeconds} {unit} (Right)";
    }

    /// <summary>
    /// True only while the held last frame is visible, the player is the active window and the
    /// Replay button belongs over it. An inactive overlay window would sit above the window in use
    /// and take its clicks, so the button shows again only when the player is activated.
    /// </summary>
    private bool CanShowReplayOverlay =>
        !_editorActive && !_isClosing && IsLoaded && IsActive && WindowState != WindowState.Minimized &&
        _session.HasMedia && _session.IsEnded && !_session.IsLoadingMedia &&
        Overlay.Visibility != Visibility.Visible &&
        ViewportContainer.IsVisible && ViewportContainer.ActualWidth >= 4 && ViewportContainer.ActualHeight >= 4;

    private void ShowReplayPopup()
    {
        if (!CanShowReplayOverlay)
        {
            PlaybackDiagnostics.Log("replay", string.Create(CultureInfo.InvariantCulture,
                $"overlay skipped editor={_editorActive} closing={_isClosing} loaded={IsLoaded} state={WindowState} media={_session.HasMedia} ended={_session.IsEnded} loading={_session.IsLoadingMedia} overlayVisible={Overlay.Visibility == Visibility.Visible} viewport={ViewportContainer.IsVisible} size={ViewportContainer.ActualWidth:0}x{ViewportContainer.ActualHeight:0}"));
            HideReplayPopup();
            return;
        }

        if (_replayOverlay is null)
        {
            _replayOverlay = new ReplayOverlayWindow(this);
            _replayOverlay.ReplayRequested += async (_, _) =>
            {
                PlaybackDiagnostics.Log("replay", "end-screen button pressed");
                await ReplayFromEndAsync();
                FocusKeyboardSurface();
                if (IsLoaded && !_isClosing && !IsActive)
                {
                    // The overlay never takes the foreground; give it back to the player after a replay.
                    Activate();
                }
            };
        }

        _replayOverlayVisible = true;
        PositionReplayOverlay();
    }

    private void HideReplayPopup()
    {
        _replayOverlayVisible = false;
        if (_replayOverlay is not null && _replayOverlay.IsVisible)
        {
            _replayOverlay.Hide();
        }
    }

    /// <summary>Centers the Replay overlay window over the video viewport and keeps it with the main window.</summary>
    private void PositionReplayOverlay()
    {
        if (_replayOverlay is null || !_replayOverlayVisible)
        {
            return;
        }

        if (!CanShowReplayOverlay)
        {
            HideReplayPopup();
            return;
        }

        try
        {
            var topLeft = ViewportContainer.PointToScreen(new Point(0, 0));
            var bottomRight = ViewportContainer.PointToScreen(new Point(ViewportContainer.ActualWidth, ViewportContainer.ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(this);
            var centerX = (topLeft.X + bottomRight.X) / 2.0 / dpi.DpiScaleX;
            var centerY = (topLeft.Y + bottomRight.Y) / 2.0 / dpi.DpiScaleY;
            var left = centerX - _replayOverlay.Width / 2.0;
            var top = centerY - _replayOverlay.Height / 2.0;
            if (!_replayOverlay.IsVisible)
            {
                _replayOverlay.ShowAt(left, top, Topmost);
            }
            else
            {
                _replayOverlay.Place(left, top, Topmost);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private async Task ReplayFromEndAsync()
    {
        try
        {
            HideReplayPopup();
        }
        catch (InvalidOperationException)
        {
        }

        await _session.ReplayAsync();
    }

    private void ShowSkipHud(bool forward, bool isFrames, int amount)
    {
        var now = Environment.TickCount64;
        var direction = forward ? 1 : -1;
        if (SkipIndicatorPopup is null || SkipIndicatorText is null)
        {
            return;
        }

        // Combine quick repeated presses in the same direction (YouTube style: "20 seconds").
        if (_skipHudDirection == direction && _skipHudFrames == isFrames && now < _skipHudExpireTick)
        {
            _skipHudAmount += amount;
        }
        else
        {
            _skipHudDirection = direction;
            _skipHudFrames = isFrames;
            _skipHudAmount = amount;
        }

        _skipHudExpireTick = now + 750;
        SkipIndicatorArrow.Data = (Geometry)FindResource(forward ? "IconChevronsRight" : "IconChevronsLeft");
        SkipIndicatorText.Text = isFrames
            ? $"{_skipHudAmount} frame{(_skipHudAmount == 1 ? "" : "s")}"
            : $"{_skipHudAmount} second{(_skipHudAmount == 1 ? "" : "s")}";
        PositionSkipIndicator();
        if (!SkipIndicatorPopup.IsOpen)
        {
            SkipIndicatorPopup.IsOpen = true;
        }

        if (!_skipHudTimer.IsEnabled)
        {
            _skipHudTimer.Start();
        }
    }

    private void SkipHudTick()
    {
        if (Environment.TickCount64 >= _skipHudExpireTick)
        {
            _skipHudTimer.Stop();
            if (SkipIndicatorPopup is not null && SkipIndicatorPopup.IsOpen)
            {
                SkipIndicatorPopup.IsOpen = false;
            }

            _skipHudDirection = 0;
            _skipHudExpireTick = 0;
        }
    }

    private void PositionSkipIndicator()
    {
        if (SkipIndicatorPopup is null)
        {
            return;
        }

        var width = ViewportContainer.ActualWidth > 1 ? ViewportContainer.ActualWidth : ActualWidth;
        var height = ViewportContainer.ActualHeight > 1 ? ViewportContainer.ActualHeight : ActualHeight;
        // The pill is about 170 x 46 plus an 8 px margin on each side.
        const double popupWidth = 192;
        const double popupHeight = 62;
        var edge = Math.Max(18, width * 0.12);
        var x = _skipHudDirection >= 0 ? Math.Max(8, width - popupWidth - edge) : Math.Max(8, edge);
        var y = Math.Max(8, (height - popupHeight) / 2.0);
        SkipIndicatorPopup.HorizontalOffset = x;
        SkipIndicatorPopup.VerticalOffset = y;
    }

    private static void MakePopupClickThrough(Popup popup)
    {
        if (popup.Child is not Visual child || PresentationSource.FromVisual(child) is not HwndSource source || source.Handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var style = GetWindowLongPtr(source.Handle, GwlExStyle).ToInt64();
            SetWindowLongPtr(source.Handle, GwlExStyle, new IntPtr(style | WsExTransparent | WsExNoActivate));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await ToggleMuteAsync();
    }

    private void TransportBar_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isFullscreen)
        {
            _fullscreenTimer.Stop();
        }
    }

    private void TransportBar_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isFullscreen && !_isClosing)
        {
            StartFullscreenChromeTimer();
        }
    }

    private void FocusKeyboardSurface()
    {
        if (!IsLoaded || _isClosing)
        {
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetFocus(hwnd);
            }

            FocusManager.SetFocusedElement(this, this);
            Keyboard.Focus(this);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static bool IsTextInputFocused()
    {
        var focused = Keyboard.FocusedElement;
        return focused is TextBoxBase or PasswordBox or ComboBox;
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        // Cheat sheet: F1, or ? (Shift + /).
        if (!IsTextInputFocused() &&
            ((key == Key.F1 && modifiers == ModifierKeys.None) || (key == Key.OemQuestion && modifiers == ModifierKeys.Shift)))
        {
            e.Handled = true;
            ToggleCheatSheet();
            return;
        }

        if (modifiers == ModifierKeys.Control)
        {
            if (_editorActive)
            {
                if (IsTextInputFocused())
                {
                    return;
                }

                switch (key)
                {
                    case Key.C:
                        e.Handled = true;
                        EditorCopyClipButton_Click(this, new RoutedEventArgs());
                        return;
                    case Key.V:
                        e.Handled = true;
                        _ = EditorPasteClipAtPlayheadAsync();
                        return;
                    case Key.X:
                        e.Handled = true;
                        await EditorCutSelectedClipAsync();
                        return;
                    case Key.Z:
                        e.Handled = true;
                        PerformEditorUndo();
                        return;
                    case Key.Y:
                        e.Handled = true;
                        PerformEditorRedo();
                        return;
                    default:
                        return;
                }
            }

            switch (key)
            {
                case Key.V:
                    if (IsTextInputFocused())
                    {
                        return;
                    }

                    e.Handled = true;
                    await PasteAndPlayFromClipboardAsync();
                    return;
                case Key.M:
                    e.Handled = true;
                    ToggleMiniMode();
                    return;
                case Key.O:
                    e.Handled = true;
                    await PickAndPlayFileAsync();
                    return;
                default:
                    return;
            }
        }

        if (_editorActive && modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Z)
        {
            if (!IsTextInputFocused())
            {
                e.Handled = true;
                PerformEditorRedo();
            }

            return;
        }

        if (modifiers == ModifierKeys.Alt)
        {
            if (_editorActive)
            {
                return;
            }

            if (key == Key.Enter)
            {
                e.Handled = true;
                ToggleFullscreen();
            }

            return;
        }

        if (_editorActive && modifiers == ModifierKeys.Shift && (key == Key.OemPlus || key == Key.Add))
        {
            if (!IsTextInputFocused())
            {
                e.Handled = true;
                EditorTimeline.ZoomStep(1);
            }

            return;
        }

        if (modifiers != ModifierKeys.None)
        {
            return;
        }

        if (key == Key.Escape)
        {
            if (EditorClipToolPopup is not null && IsClipToolPanelOpen)
            {
                HideClipToolPanel(releaseFocus: true);
                e.Handled = true;
                return;
            }

            if (SubtitleLaneControl is not null && SubtitleLaneControl.IsDragging)
            {
                e.Handled = true;
                SubtitleLaneControl.CancelDrag();
                return;
            }

            if (ClosePopoverIfOpen())
            {
                e.Handled = true;
                return;
            }

            // Escape with no popup open releases the selected clip, main-video part or layer.
            if (_editorActive && !IsTextInputFocused() && _editor?.HasSelection == true)
            {
                e.Handled = true;
                EditorClearSelection();
                return;
            }

            if (_isFullscreen)
            {
                e.Handled = true;
                ExitFullscreen();
                return;
            }

            if (_isMini)
            {
                e.Handled = true;
                ExitMiniMode();
            }

            return;
        }

        if (IsTextInputFocused())
        {
            return;
        }

        if (_editorActive)
        {
            e.Handled = await HandleEditorKeyDownAsync(key);
            return;
        }

        // In mini-player the transport is hidden, but VLC-style transport keys stay active.
        IInputElement? focused = _isMini ? null : Keyboard.FocusedElement;
        switch (key)
        {
            case Key.Space:
                if (focused is ButtonBase or Thumb || focused is Slider)
                {
                    return; // Let Space activate a focused button or toggle.
                }

                e.Handled = true;
                await TogglePlayPauseAsync();
                return;

            case Key.Left:
                if (focused is Slider)
                {
                    return;
                }

                e.Handled = true;
                await SkipAsync(-_skipSeconds, showIndicator: true);
                return;

            case Key.Right:
                if (focused is Slider)
                {
                    return;
                }

                e.Handled = true;
                await SkipAsync(_skipSeconds, showIndicator: true);
                return;

            case Key.Up:
                if (focused is Slider)
                {
                    return;
                }

                e.Handled = true;
                await AdjustVolumeAsync(5);
                return;

            case Key.Down:
                if (focused is Slider)
                {
                    return;
                }

                e.Handled = true;
                await AdjustVolumeAsync(-5);
                return;

            case Key.OemComma:
                e.Handled = true;
                await StepFrameAsync(forward: false);
                return;

            case Key.OemPeriod:
                e.Handled = true;
                await StepFrameAsync(forward: true);
                return;

            case Key.S:
                e.Handled = true;
                await SaveScreenshotAsync();
                return;

            case Key.A:
                e.Handled = true;
                await _session.SetLoopAAsync();
                return;

            case Key.B:
                e.Handled = true;
                await _session.SetLoopBAsync();
                return;

            case Key.X:
                e.Handled = true;
                await _session.ClearLoopAsync();
                return;

            case Key.Home:
                if (_session.HasMedia)
                {
                    e.Handled = true;
                    HideReplayPopup();
                    await _session.RestartFromBeginningAsync();
                }

                return;

            case Key.PageUp:
                e.Handled = true;
                if (_session.HasMedia)
                {
                    await _session.PreviousChapterAsync();
                }

                return;

            case Key.PageDown:
                e.Handled = true;
                if (_session.HasMedia)
                {
                    await _session.NextChapterAsync();
                }

                return;

            case Key.F:
            case Key.F11:
                e.Handled = true;
                ToggleFullscreen();
                return;

            case Key.M:
                e.Handled = true;
                await ToggleMuteAsync();
                return;
        }
    }

    private void UrlSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        UrlSourcePopup.IsOpen = !UrlSourcePopup.IsOpen;
    }

    private async void UrlSourceFile_Click(object sender, RoutedEventArgs e)
    {
        UrlSourcePopup.IsOpen = false;
        await PickAndPlayFileAsync();
    }

    private void UrlSourceUrl_Click(object sender, RoutedEventArgs e)
    {
        UrlSourcePopup.IsOpen = false;
        if (_isClosing)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            UrlBox.Focus();
            Keyboard.Focus(UrlBox);
            UrlBox.SelectAll();
        }), DispatcherPriority.Input);
    }

    private async Task PickAndPlayFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open media or images",
            Filter = "Media and images|*.mp4;*.mkv;*.webm;*.m4v;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.m3u;*.m3u8;*.mpd;*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.oga;*.opus;*.aac;*.wma;*.mka;" +
                     ImageFiles.DialogPattern + "|Media files|*.mp4;*.mkv;*.webm;*.m4v;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.m3u;*.m3u8;*.mpd;*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.oga;*.opus;*.aac;*.wma;*.mka|Image files|" +
                     ImageFiles.DialogPattern + "|All files|*.*",
            CheckFileExists = true,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
        {
            return;
        }

        FocusKeyboardSurface();
        await PlayInputsAsync(dialog.FileNames, CurrentHeaders(), resetHeadersAfterSubmit: KeepHeadersCheck.IsChecked != true);
    }

    // =====================================================================
    // Window chrome, drag and drop, fullscreen and mini-player
    // =====================================================================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isClosing || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            await PlayInputsAsync(files, CurrentHeaders(), resetHeadersAfterSubmit: KeepHeadersCheck.IsChecked != true);
        }
    }

    private void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        _ = PickAndPlayFileAsync();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        _ = PickAndPlayFolderAsync();
    }

    /// <summary>Opens a folder picker and plays every media file in that folder as a playlist.</summary>
    private async Task PickAndPlayFolderAsync()
    {
        if (_isClosing)
        {
            return;
        }

        if (_editorActive)
        {
            ShowToast("Exit editor mode to open another file.", 6);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Open a folder of videos",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        FocusKeyboardSurface();
        await PlayInputsAsync(new[] { dialog.FolderName }, CurrentHeaders(), resetHeadersAfterSubmit: KeepHeadersCheck.IsChecked != true, allowAutoPlaylist: false);
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isMini || _isFullscreen)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInsideInteractiveControl(source, TopBar))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private static bool IsInsideInteractiveControl(DependencyObject source, DependencyObject stopAt)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is ButtonBase or TextBoxBase or ComboBox or Slider or Thumb or ScrollBar or PasswordBox)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (_isMini || _isFullscreen)
        {
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (MaximizeIcon is null)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            MaximizeIcon.Data = (Geometry)FindResource("IconRestore");
            MaximizeButton.ToolTip = "Restore";
        }
        else
        {
            MaximizeIcon.Data = (Geometry)FindResource("IconMaximize");
            MaximizeButton.ToolTip = "Maximize";
        }

        if (WindowState == WindowState.Minimized)
        {
            ClosePopups();
            HideReplayPopup();
            HideMiniOverlay();
            _pendingMiniDrag = false;
        }
        else
        {
            PositionReplayOverlay();
            if (Overlay.Visibility == Visibility.Visible)
            {
                // Restoring from minimized lets WPF show the HwndHost again.
                HideSurfaceWhenOverlayVisible();
            }
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded)
        {
            ApplyEditorLayout();
            if (CcPopup.IsOpen)
            {
                PositionPopupAbove(CcPopup, CcToggle, 388 + 44);
            }

            if (AudioPopup.IsOpen)
            {
                PositionPopupAbove(AudioPopup, AudioToggle, 346 + 44);
            }

            if (PlaybackPopup.IsOpen)
            {
                PositionPopupAbove(PlaybackPopup, PlaybackToggle, 324 + 44);
            }

            if (MiniOverlayPopup.IsOpen)
            {
                PositionMiniOverlay();
            }

            if (SkipIndicatorPopup.IsOpen)
            {
                PositionSkipIndicator();
            }

            PositionReplayOverlay();

            if (QueueSidebar is not null && QueueSidebar.Visibility == Visibility.Visible && !_queueSidebarResizing)
            {
                QueueSidebar.Width = EffectiveQueueSidebarWidth();
            }

            OnWindowResizedTools();
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (CcToggle.IsChecked == true || AudioToggle.IsChecked == true || PlaybackToggle?.IsChecked == true)
        {
            ClosePopoverIfOpen();
        }

        if (UrlSourcePopup is not null && UrlSourcePopup.IsOpen)
        {
            UrlSourcePopup.IsOpen = false;
        }

        // The Replay button is a separate top-level window: hide it with the popups so it cannot
        // float over the window the user switched to. The button starts Replay on the mouse press,
        // so a press that deactivates the player cannot cut the click off.
        HideReplayPopup();

        if (SkipIndicatorPopup is not null && SkipIndicatorPopup.IsOpen)
        {
            SkipIndicatorPopup.IsOpen = false;
        }

        if (_isMini)
        {
            _pendingMiniDrag = false;
            HideMiniOverlay();
        }

        // Drop fullscreen topmost while another app is active so Alt-Tab and other windows
        // can come to the front; Window_Activated lifts it again above the taskbar.
        if (_isFullscreen)
        {
            Topmost = false;
        }

        OnWindowDeactivatedTools();
    }

    private void Window_Activated(object sender, EventArgs e)
    {
        if (Overlay.Visibility == Visibility.Visible)
        {
            HideSurfaceWhenOverlayVisible();
        }

        if (_isFullscreen)
        {
            Topmost = true;
            ShowFullscreenChrome();
        }

        if (_session.HasMedia && _session.IsEnded && _session.IsReplayAvailable)
        {
            ShowReplayPopup();
        }

        // Keep the overlay's Topmost flag in step with the player window.
        PositionReplayOverlay();
        OnWindowActivatedTools();
    }

    private void ApplyModeChrome()
    {
        if (_editorActive)
        {
            ApplyEditorChrome();
            return;
        }

        if (EditorTopBar is not null)
        {
            EditorTopBar.Visibility = Visibility.Collapsed;
            EditorTimelineBar.Visibility = Visibility.Collapsed;
            EditorSidePanel.Visibility = Visibility.Collapsed;
            ViewportContainer.Margin = new Thickness(0);
        }

        if (_isFullscreen)
        {
            TopBar.Visibility = Visibility.Collapsed;
            HeadersRow.Visibility = Visibility.Collapsed;
            StatusStrip.Visibility = Visibility.Collapsed;
            // Screenshot and status toasts stay visible in fullscreen (for example the screenshot Open action).
            ToastBar.Visibility = _toastTimer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            TransportBar.Visibility = Visibility.Visible;
            WindowFrame.BorderThickness = new Thickness(0);
        }
        else if (_isMini)
        {
            TopBar.Visibility = Visibility.Collapsed;
            HeadersRow.Visibility = Visibility.Collapsed;
            StatusStrip.Visibility = Visibility.Collapsed;
            ToastBar.Visibility = Visibility.Collapsed;
            TransportBar.Visibility = Visibility.Collapsed;
            WindowFrame.BorderThickness = new Thickness(1);
        }
        else
        {
            TopBar.Visibility = Visibility.Visible;
            HeadersRow.Visibility = HeadersToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            StatusStrip.Visibility = Visibility.Visible;
            TransportBar.Visibility = Visibility.Visible;
            // Only show the toast bar while a message is active; an empty bar is just noise.
            ToastBar.Visibility = _toastTimer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            WindowFrame.BorderThickness = new Thickness(1);
        }

        UpdateQueueSidebar();
        UpdateFullscreenChromeConstraint();
        RefreshOverlayForMode();

        if (Overlay.Visibility == Visibility.Visible)
        {
            // Entering or leaving mini/fullscreen re-lays out the HwndHost, and WPF may re-show
            // the hosted window after our SetSurfaceVisible(false). Hide it again once the layout
            // pass finishes so idle / loading / error overlays stay visible.
            HideSurfaceWhenOverlayVisible();
        }
    }

    private void UpdateFullscreenChromeConstraint()
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
        {
            chrome.ResizeBorderThickness = _isFullscreen ? new Thickness(0) : new Thickness(6);
        }
    }

    private void ToggleFullscreen()
    {
        if (_isClosing)
        {
            return;
        }

        if (_isFullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen || _isClosing || _editorActive)
        {
            return;
        }

        var cameFromMini = _isMini;
        if (_isMini)
        {
            _returnToMiniAfterFullscreen = false;
            ExitMiniMode();
        }

        ClosePopups();
        _returnToMiniAfterFullscreen = cameFromMini;

        _preFullscreenWasMaximized = WindowState == WindowState.Maximized;
        _preFullscreenTopmost = Topmost;
        _preFullscreenBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        if (_preFullscreenBounds.Width < 50 || _preFullscreenBounds.Height < 50)
        {
            _preFullscreenBounds = new Rect(Left, Top, 1280, 790);
        }

        var monitor = GetMonitorBounds(useWorkArea: false);
        _isFullscreen = true;
        _isMini = false;

        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Normal;
        // A normal window stays behind the taskbar even when it covers the monitor rect.
        // Topmost lifts the fullscreen window above the taskbar so the bottom HUD is visible.
        Topmost = true;
        Left = monitor.Left;
        Top = monitor.Top;
        Width = monitor.Width;
        Height = monitor.Height;

        ApplyModeChrome();
        UpdateFullscreenIcon();
        ShowFullscreenChrome();
        Activate();
        PositionReplayOverlay();
        FocusKeyboardSurface();
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        _fullscreenTimer.Stop();
        Mouse.OverrideCursor = null;
        ResizeMode = ResizeMode.CanResize;
        Topmost = _preFullscreenTopmost;

        // Restore the saved normal bounds first so a previous maximized state keeps its RestoreBounds.
        WindowState = WindowState.Normal;
        if (_preFullscreenBounds.Width >= 50 && _preFullscreenBounds.Height >= 50)
        {
            Left = _preFullscreenBounds.Left;
            Top = _preFullscreenBounds.Top;
            Width = _preFullscreenBounds.Width;
            Height = _preFullscreenBounds.Height;
        }

        if (_preFullscreenWasMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        ApplyModeChrome();
        UpdateFullscreenIcon();

        if (_returnToMiniAfterFullscreen)
        {
            _returnToMiniAfterFullscreen = false;
            EnterMiniMode();
        }

        PositionReplayOverlay();
        FocusKeyboardSurface();
    }

    private void UpdateFullscreenIcon()
    {
        if (FullscreenIcon is null)
        {
            return;
        }

        FullscreenIcon.Data = (Geometry)FindResource(_isFullscreen ? "IconExitFullscreen" : "IconFullscreen");
        FullscreenButton.ToolTip = _isFullscreen ? "Exit fullscreen (Esc)" : "Fullscreen (F)";
    }

    private void ShowFullscreenChrome()
    {
        if (!_isFullscreen || _isClosing)
        {
            return;
        }

        Mouse.OverrideCursor = null;
        TransportBar.Visibility = Visibility.Visible;
        StartFullscreenChromeTimer();
    }

    private void StartFullscreenChromeTimer()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _fullscreenTimer.Stop();
        _fullscreenTimer.Interval = TimeSpan.FromSeconds(2.4);
        _fullscreenTimer.Start();
    }

    private void MaybeHideFullscreenChrome()
    {
        if (!_isFullscreen || _isClosing)
        {
            return;
        }

        if (TransportBar.IsMouseOver || Timeline.IsDragging || CcPopup.IsOpen || AudioPopup.IsOpen ||
            CcToggle.IsChecked == true || AudioToggle.IsChecked == true || _cheatSheetOpen || ChaptersPopup.IsOpen)
        {
            StartFullscreenChromeTimer();
            return;
        }

        TransportBar.Visibility = Visibility.Collapsed;
        Mouse.OverrideCursor = Cursors.None;
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void MiniButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        ToggleMiniMode();
    }

    private void ToggleMiniMode()
    {
        if (_isClosing)
        {
            return;
        }

        if (_isMini)
        {
            ExitMiniMode();
        }
        else
        {
            EnterMiniMode();
        }
    }

    private void EnterMiniMode()
    {
        if (_isMini || _isClosing)
        {
            return;
        }

        if (_isFullscreen)
        {
            _returnToMiniAfterFullscreen = false;
            ExitFullscreen();
        }

        ClosePopups();
        _pendingMiniDrag = false;

        _preMiniWindowState = WindowState;
        _preMiniBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        if (_preMiniBounds.Width < 50 || _preMiniBounds.Height < 50)
        {
            _preMiniBounds = new Rect(Left, Top, NormalMinWidth, NormalMinHeight);
        }

        _preMiniTopmost = Topmost;

        var workArea = GetMonitorBounds(useWorkArea: true);
        _isMini = true;

        WindowState = WindowState.Normal;
        MinWidth = MiniMinWidth;
        MinHeight = MiniMinHeight;
        Topmost = true;

        var width = Math.Min(MiniDefaultWidth, Math.Max(MiniMinWidth, workArea.Width - 24));
        var height = Math.Round(width / MiniAspect * 2) / 2.0;
        Left = Math.Max(workArea.Left + 12, workArea.Right - width - 24);
        Top = Math.Max(workArea.Top + 12, workArea.Bottom - height - 24);
        Width = width;
        Height = height;

        ApplyModeChrome();
        UpdatePlayPauseVisuals();
        UpdateMuteVisuals();
        HideMiniOverlay();
        PositionReplayOverlay();
        FocusKeyboardSurface();
    }

    private void ExitMiniMode()
    {
        if (!_isMini)
        {
            return;
        }

        HideMiniOverlay();
        ClosePopups();
        _pendingMiniDrag = false;
        _isMini = false;

        MinWidth = NormalMinWidth;
        MinHeight = NormalMinHeight;
        Topmost = _preMiniTopmost;

        WindowState = WindowState.Normal;
        if (_preMiniBounds.Width >= 50 && _preMiniBounds.Height >= 50)
        {
            Left = _preMiniBounds.Left;
            Top = _preMiniBounds.Top;
            Width = _preMiniBounds.Width;
            Height = _preMiniBounds.Height;
        }

        if (_preMiniWindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        ApplyModeChrome();
        PositionReplayOverlay();
        FocusKeyboardSurface();
    }

    private void HandleSurfacePointerMove()
    {
        if (_isClosing)
        {
            return;
        }

        if (_isFullscreen)
        {
            // mpv's child window covers the WPF viewport, so PreviewMouseMove never fires over the
            // video in fullscreen. Bring the auto-hidden transport bar back from here.
            ShowFullscreenChrome();
            return;
        }

        if (_isMini)
        {
            if (_pendingMiniDrag)
            {
                // The press landed on mpv's child HWND, so WPF's Mouse.LeftButton never sees it.
                // Ask Win32 for the physical button state instead.
                if (IsPhysicalLeftButtonDown())
                {
                    BeginMiniDrag();
                    return;
                }

                _pendingMiniDrag = false;
            }

            ShowMiniOverlay();
        }
    }

    private void HandleSurfaceMouseDown()
    {
        if (_isClosing || !_isMini)
        {
            return;
        }

        // Do not call DragMove yet: a second click must still be able to fire the double-click event.
        // The drag starts on the first mouse move while the button is held (see HandleSurfacePointerMove).
        _pendingMiniDrag = true;
        HideMiniOverlay();
    }

    private void BeginMiniDrag()
    {
        _pendingMiniDrag = false;
        if (!_isMini || _isClosing)
        {
            return;
        }

        _miniOverlayTimer.Stop();
        if (MiniOverlayPopup.IsOpen)
        {
            MiniOverlayPopup.IsOpen = false;
        }

        if (IsPhysicalLeftButtonDown())
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // WPF's DragMove() refuses to start when Mouse.LeftButton reads Released, which is
                // always the case for presses swallowed by the mpv child window. Hand the drag to
                // the native window move loop instead; it works from anywhere on the surface.
                ReleaseCapture();
                SendMessage(hwnd, WmNcLButtonDown, HtCaption, IntPtr.Zero);
            }
        }
    }

    private void ViewportContainer_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isMini)
        {
            HandleSurfacePointerMove();
        }
        else if (_isFullscreen)
        {
            ShowFullscreenChrome();
        }
    }

    private void ViewportContainer_MouseLeave(object sender, MouseEventArgs e)
    {
        _pendingMiniDrag = false;
    }

    private void ShowMiniOverlay()
    {
        if (!_isMini || _isClosing)
        {
            return;
        }

        PositionMiniOverlay();
        if (!MiniOverlayPopup.IsOpen)
        {
            MiniOverlayPopup.IsOpen = true;
        }

        // Video mouse moves keep the pill alive; when the cursor rests on the video it hides after 1.9 s.
        _miniLastPointerActivityTick = Environment.TickCount64;
        if (!_miniOverlayTimer.IsEnabled)
        {
            _miniOverlayTimer.Interval = TimeSpan.FromMilliseconds(80);
            _miniOverlayTimer.Start();
        }
    }

    private void HideMiniOverlay()
    {
        _miniOverlayTimer.Stop();
        if (MiniOverlayPopup is not null && MiniOverlayPopup.IsOpen)
        {
            MiniOverlayPopup.IsOpen = false;
        }
    }

    /// <summary>
    /// The hover controls live in a popup window above mpv's HWND. Popup MouseEnter/MouseLeave
    /// events race with the video window's leave events, which made the pill flicker when hovered.
    /// Poll the real cursor position instead: over the pill the controls stay open, resting on the
    /// video hides them after 1.9 s, and leaving the mini window hides them after a short grace time.
    /// </summary>
    private void MiniOverlayPollTick()
    {
        if (!_isMini || _isClosing || MiniOverlayPopup is null || !MiniOverlayPopup.IsOpen)
        {
            _miniOverlayTimer.Stop();
            return;
        }

        if (!TryGetCursorPosition(out var x, out var y))
        {
            return;
        }

        var now = Environment.TickCount64;
        if (IsCursorOverMiniOverlay(x, y))
        {
            _miniLastPointerActivityTick = now;
            return;
        }

        if (IsCursorInsideMiniWindow(x, y))
        {
            if (now - _miniLastPointerActivityTick > 1900)
            {
                HideMiniOverlay();
            }

            return;
        }

        if (now - _miniLastPointerActivityTick > 280)
        {
            HideMiniOverlay();
        }
    }

    private bool IsCursorOverMiniOverlay(int screenX, int screenY)
    {
        if (MiniOverlayPopup?.Child is not FrameworkElement child || !child.IsVisible)
        {
            return false;
        }

        try
        {
            var topLeft = child.PointToScreen(new Point(0, 0));
            var bottomRight = child.PointToScreen(new Point(child.ActualWidth, child.ActualHeight));
            const double slack = 3;
            return screenX >= topLeft.X - slack && screenX <= bottomRight.X + slack &&
                   screenY >= topLeft.Y - slack && screenY <= bottomRight.Y + slack;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsCursorInsideMiniWindow(int screenX, int screenY)
    {
        try
        {
            var topLeft = PointToScreen(new Point(0, 0));
            var bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
            const double slack = 2;
            return screenX >= topLeft.X - slack && screenX <= bottomRight.X + slack &&
                   screenY >= topLeft.Y - slack && screenY <= bottomRight.Y + slack;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryGetCursorPosition(out int x, out int y)
    {
        if (GetCursorPos(out var point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    private void PositionMiniOverlay()
    {
        if (MiniOverlayPopup is null)
        {
            return;
        }

        var width = ViewportContainer.ActualWidth > 1 ? ViewportContainer.ActualWidth : ActualWidth;
        var height = ViewportContainer.ActualHeight > 1 ? ViewportContainer.ActualHeight : ActualHeight;

        // The popup child is a 124x46 pill plus an 8px margin on each side.
        const double popupExtentWidth = 140;
        const double popupExtentHeight = 62;
        MiniOverlayPopup.HorizontalOffset = Math.Max(4, width - popupExtentWidth - 6);
        MiniOverlayPopup.VerticalOffset = Math.Max(4, height - popupExtentHeight - 8);
    }

    private async void MiniPlayButton_Click(object sender, RoutedEventArgs e)
    {
        await TogglePlayPauseAsync();
        _miniLastPointerActivityTick = Environment.TickCount64;
    }

    private async void MiniMuteButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleMuteAsync();
        _miniLastPointerActivityTick = Environment.TickCount64;
    }

    private void MiniRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        ExitMiniMode();
    }

    private Rect GetMonitorBounds(bool useWorkArea)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                if (monitor != IntPtr.Zero)
                {
                    var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                    if (GetMonitorInfo(monitor, ref info))
                    {
                        var rect = useWorkArea ? info.Work : info.Monitor;
                        var source = PresentationSource.FromVisual(this);
                        if (source?.CompositionTarget is not null)
                        {
                            var transform = source.CompositionTarget.TransformFromDevice;
                            var topLeft = transform.Transform(new Point(rect.Left, rect.Top));
                            var bottomRight = transform.Transform(new Point(rect.Right, rect.Bottom));
                            var result = new Rect(topLeft, bottomRight);
                            if (result.Width > 100 && result.Height > 100)
                            {
                                return result;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ArgumentException)
        {
        }

        return SystemParameters.WorkArea;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSettingChange && _settings is not null &&
            string.Equals(_settings.ThemeMode, ThemeManager.FollowWindowsMode, StringComparison.Ordinal))
        {
            // Windows switched between light and dark app mode: follow it at once.
            _ = Dispatcher.BeginInvoke(new Action(ApplyAccentColor), DispatcherPriority.Background);
        }

        if (msg == WmHotkey)
        {
            handled = true;
            var hotKeyId = wParam.ToInt32();
            _ = Dispatcher.BeginInvoke(new Action(() => _ = HandleGlobalHotKeyAsync(hotKeyId)), DispatcherPriority.Input);
            return IntPtr.Zero;
        }

        if (msg == WmNcHitTest && _isFullscreen)
        {
            handled = true;
            return new IntPtr(1); // HTCLIENT: no resize edges while fullscreen
        }

        if (!_isMini || _isFullscreen)
        {
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WmEnterSizeMove:
                _miniResizeStartRect = GetWindowRectSafe(hwnd);
                break;

            case WmExitSizeMove:
                _miniResizeStartRect = Rect.Empty;
                break;

            case WmSizing:
                if (ApplyMiniAspectToSizing(hwnd, wParam, lParam))
                {
                    handled = true;
                    return new IntPtr(1);
                }

                break;
        }

        return IntPtr.Zero;
    }

    private bool ApplyMiniAspectToSizing(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        var edge = wParam.ToInt32();
        if (edge < 1 || edge > 8 || lParam == IntPtr.Zero)
        {
            return false;
        }

        var rect = Marshal.PtrToStructure<NativeRect>(lParam);
        var proposedWidth = Math.Max(1, rect.Right - rect.Left);
        var proposedHeight = Math.Max(1, rect.Bottom - rect.Top);

        var dpi = VisualTreeHelper.GetDpi(this);
        var minWidthPx = (int)Math.Ceiling(MiniMinWidth * dpi.DpiScaleX);
        var minHeightPx = (int)Math.Ceiling(MiniMinHeight * dpi.DpiScaleY);

        bool widthDriven;
        if (_miniResizeStartRect.IsEmpty || _miniResizeStartRect.Width < 10 || _miniResizeStartRect.Height < 10)
        {
            widthDriven = true;
        }
        else
        {
            var widthDelta = Math.Abs(proposedWidth - _miniResizeStartRect.Width);
            var heightDelta = Math.Abs(proposedHeight - _miniResizeStartRect.Height) * MiniAspect;
            widthDriven = widthDelta >= heightDelta;
        }

        double finalWidth;
        double finalHeight;
        if (widthDriven)
        {
            finalWidth = proposedWidth;
            finalHeight = finalWidth / MiniAspect;
        }
        else
        {
            finalHeight = proposedHeight;
            finalWidth = finalHeight * MiniAspect;
        }

        if (finalWidth < minWidthPx)
        {
            finalWidth = minWidthPx;
            finalHeight = finalWidth / MiniAspect;
        }

        if (finalHeight < minHeightPx)
        {
            finalHeight = minHeightPx;
            finalWidth = finalHeight * MiniAspect;
        }

        var width = (int)Math.Round(finalWidth);
        var height = (int)Math.Round(width / MiniAspect);
        if (height < minHeightPx)
        {
            height = minHeightPx;
            width = (int)Math.Round(height * MiniAspect);
        }

        var isLeft = edge is 1 or 4 or 7;
        var isRight = edge is 2 or 5 or 8;
        var isTop = edge is 3 or 4 or 5;
        var isBottom = edge is 6 or 7 or 8;

        if (isLeft)
        {
            rect.Left = rect.Right - width;
        }
        else if (isRight)
        {
            rect.Right = rect.Left + width;
        }
        else
        {
            var center = (rect.Left + rect.Right) / 2;
            rect.Left = center - width / 2;
            rect.Right = rect.Left + width;
        }

        if (isTop)
        {
            rect.Top = rect.Bottom - height;
        }
        else
        {
            // Dragging the left/right edge or a bottom edge keeps the top anchored.
            rect.Bottom = rect.Top + height;
        }

        _ = isBottom;
        _ = hwnd;
        Marshal.StructureToPtr(rect, lParam, false);
        return true;
    }

    private static Rect GetWindowRectSafe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
        {
            return Rect.Empty;
        }

        return new Rect(rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));
    }

    // =====================================================================
    // Popover positioning and helpers
    // =====================================================================

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        if (PlaybackToggle is not null && PlaybackToggle.IsChecked == true)
        {
            var insidePlayback = e.OriginalSource is DependencyObject playbackSource &&
                                 (IsInsideElement(playbackSource, PlaybackToggle) ||
                                  (PlaybackPopup.Child is DependencyObject playbackChild && IsInsideElement(playbackSource, playbackChild)));
            if (!insidePlayback)
            {
                PlaybackToggle.IsChecked = false;
            }
        }

        if (ChaptersPopup is not null && ChaptersPopup.IsOpen)
        {
            var insideChapters = e.OriginalSource is DependencyObject chapterSource &&
                                 (IsInsideElement(chapterSource, ChaptersButton) ||
                                  (ChaptersPopup.Child is DependencyObject chapterChild && IsInsideElement(chapterSource, chapterChild)));
            if (!insideChapters)
            {
                ChaptersPopup.IsOpen = false;
            }
        }

        if (CcToggle.IsChecked != true && AudioToggle.IsChecked != true)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source)
        {
            // Clicks on the CC / Audio toggles are handled by their own Click handlers.
            if (IsInsideElement(source, CcToggle) || IsInsideElement(source, AudioToggle))
            {
                return;
            }

            // Preview events also tunnel through Popup content. A click on a popup control
            // (track row, delay button, search box...) must never close the popup.
            if (CcPopup.IsOpen && CcPopup.Child is DependencyObject ccChild && IsInsideElement(source, ccChild))
            {
                return;
            }

            if (AudioPopup.IsOpen && AudioPopup.Child is DependencyObject audioChild && IsInsideElement(source, audioChild))
            {
                return;
            }
        }

        ClosePopoverIfOpen();
    }

    private static bool IsInsideElement(DependencyObject source, DependencyObject ancestor)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void ClosePopups()
    {
        if (CcToggle is null)
        {
            return;
        }

        if (CcToggle.IsChecked == true)
        {
            CcToggle.IsChecked = false;
        }

        if (AudioToggle.IsChecked == true)
        {
            AudioToggle.IsChecked = false;
        }

        if (PlaybackToggle is not null && PlaybackToggle.IsChecked == true)
        {
            PlaybackToggle.IsChecked = false;
        }

        if (PlaybackPopup is not null && PlaybackPopup.IsOpen)
        {
            PlaybackPopup.IsOpen = false;
        }

        if (CcPopup is not null && CcPopup.IsOpen)
        {
            CcPopup.IsOpen = false;
        }

        if (AudioPopup is not null && AudioPopup.IsOpen)
        {
            AudioPopup.IsOpen = false;
        }

        if (UrlSourcePopup is not null && UrlSourcePopup.IsOpen)
        {
            UrlSourcePopup.IsOpen = false;
        }

        if (ChaptersPopup is not null && ChaptersPopup.IsOpen)
        {
            ChaptersPopup.IsOpen = false;
        }

        if (ShotPopup is not null && ShotPopup.IsOpen)
        {
            ShotPopup.IsOpen = false;
        }

        if (EditorClipToolPopup is not null && IsClipToolPanelOpen)
        {
            HideClipToolPanel();
        }

        HideHoverPreview();
        CloseCheatSheet();
    }

    private bool ClosePopoverIfOpen()
    {
        if (_cheatSheetOpen)
        {
            CloseCheatSheet();
            return true;
        }

        if (ChaptersPopup is not null && ChaptersPopup.IsOpen)
        {
            ChaptersPopup.IsOpen = false;
            return true;
        }

        if (PlaybackToggle is not null && PlaybackToggle.IsChecked == true)
        {
            PlaybackToggle.IsChecked = false;
            return true;
        }

        if (CcToggle.IsChecked == true)
        {
            CcToggle.IsChecked = false;
            return true;
        }

        if (AudioToggle.IsChecked == true)
        {
            AudioToggle.IsChecked = false;
            return true;
        }

        return false;
    }

    private void PositionPopupAbove(Popup popup, FrameworkElement target, double totalWidth)
    {
        if (!IsLoaded || target is null)
        {
            return;
        }

        try
        {
            var point = target.TranslatePoint(new Point(0, 0), this);
            var desiredLeft = Math.Max(8, ActualWidth - 10 - totalWidth);
            popup.HorizontalOffset = desiredLeft - point.X;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ShowToast(string message, double seconds = 4.5, string? actionLabel = null, Action? action = null)
    {
        // Fullscreen keeps toasts (screenshot feedback and its Open button); the mini-player bar stays hidden.
        if (_isMini || string.IsNullOrWhiteSpace(message) || ToastBar is null)
        {
            return;
        }

        // Another toast replaces the delete toast with its Undo button: that undo window is over.
        if (!_keepDeleteUndoToast)
        {
            FinalizePendingDelete();
        }

        ToastText.Text = (message ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        _toastAction = action;
        if (action is not null && !string.IsNullOrWhiteSpace(actionLabel))
        {
            ToastActionButton.Content = actionLabel;
            ToastActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            ToastActionButton.Visibility = Visibility.Collapsed;
        }

        ToastBar.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 1.0, 30.0));
        _toastTimer.Start();
    }

    private void ToastActionButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        ToastActionButton.Visibility = Visibility.Collapsed;
        _toastTimer.Stop();
        ToastBar.Visibility = Visibility.Collapsed;
        action?.Invoke();
    }

    private static string Shorten(string? value, int maxLength)
    {
        var text = (value ?? "").Trim();
        if (text.Length <= maxLength)
        {
            return text;
        }

        return maxLength <= 1 ? text[..maxLength] : text[..(maxLength - 1)] + "…";
    }

    private static string HostOf(string? url)
    {
        if (UrlInspector.TryGetHttpUri(url, out var uri))
        {
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }

        return "";
    }

    private static string TitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "Stream";
        }

        var lastSegment = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        var name = Path.GetFileNameWithoutExtension(lastSegment);
        name = Regex.Replace(name, @"[._]+", " ").Trim();
        if (name.Length == 0)
        {
            name = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }

        return name;
    }

    private static string CleanQueryFromTitle(string? rawTitle)
    {
        var title = (rawTitle ?? "").Trim();
        if (title.Length == 0)
        {
            return "";
        }

        title = Regex.Replace(title, @"\.(mp4|mkv|webm|m4v|mov|avi|wmv|flv|ts|mp3|m4a|flac|wav|ogg|opus)$", "", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"[._]+", " ");
        title = Regex.Replace(
            title,
            @"[\(\[\{][^\)\]\}]{0,28}(?:\d{3,4}p|4k|2160p|1080p|720p|480p|x264|x265|h\.?264|h\.?265|hevc|web-?dl|webrip|bluray|hdr|10bit)[^\)\]\}]*[\)\]\}]",
            " ",
            RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s+", " ").Trim();
        return title.Length > 90 ? title[..90].Trim() : title;
    }

    private static IReadOnlyList<LanguageOption> CreateLanguageOptions() => LanguageCatalog.SubtitleChoices();

    // =====================================================================
    // Subtitle popover
    // =====================================================================

    private void CcToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = CcToggle.IsChecked == true;
        if (open)
        {
            if (AudioToggle.IsChecked == true)
            {
                AudioToggle.IsChecked = false;
            }

            PrepareSubtitlePopover();
            _ = RefreshSubtitleLaneAsync();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                PositionPopupAbove(CcPopup, CcToggle, 388 + 44);
                if (CcPopup.IsOpen && _searchCts is null && OpenSubtitlesSection.Visibility == Visibility.Visible)
                {
                    SubtitleQueryBox.Focus();
                    SubtitleQueryBox.SelectAll();
                }
            }), DispatcherPriority.Background);
        }
        else
        {
            CancelAndDispose(ref _searchCts);
        }
    }

    private void CloseCcPopup_Click(object sender, RoutedEventArgs e)
    {
        CcToggle.IsChecked = false;
        FocusKeyboardSurface();
    }

    private void CcPopup_Closed(object sender, EventArgs e)
    {
        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _downloadCts);
        if (_isFullscreen)
        {
            StartFullscreenChromeTimer();
        }
    }

    private void PrepareSubtitlePopover()
    {
        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _downloadCts);
        _downloadingSubtitle = false;
        SubtitleSearchButton.IsEnabled = true;

        UpdateTrackLists();
        SetSubtitleStatus("", isError: false);

        // OpenSubtitles is for site links only. Local files use embedded tracks or the
        // opt-in speech-to-text fallback, never the online search.
        var isLocal = _session.IsLocalPlayback;
        OpenSubtitlesSection.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        NoSubtitleTracksText.Text = isLocal
            ? (_settings.SpeechFallbackEnabled
                ? "No subtitle tracks in this file. Local speech captions start automatically when enabled."
                : "No subtitle tracks in this file. OpenSubtitles search is skipped for local files.")
            : "No subtitle tracks in this file.";

        var query = CleanQueryFromTitle(_session.CurrentTitle);
        if (!string.Equals(_lastSubtitleQuerySource, _session.CurrentTitle, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(SubtitleQueryBox.Text))
        {
            SubtitleQueryBox.Text = query;
            _lastSubtitleQuerySource = _session.CurrentTitle;
        }

        if (string.IsNullOrWhiteSpace(_settings.OpenSubtitlesApiKey))
        {
            SetSubtitleStatus("Add your OpenSubtitles API key in Settings to search online.", isError: false);
        }
    }

    private void ClearSubtitleSearchResultsAndStatus()
    {
        if (SubtitleResultsList is null)
        {
            return;
        }

        CancelAndDispose(ref _searchCts);
        CancelAndDispose(ref _downloadCts);
        _downloadingSubtitle = false;
        _subtitleResults.Clear();
        SubtitleQueryBox.Text = "";
        _lastSubtitleQuerySource = "";
        SetSubtitleStatus("", isError: false);
    }

    private void SetSubtitleStatus(string text, bool isError)
    {
        if (SubtitleSearchStatus is null)
        {
            return;
        }

        SubtitleSearchStatus.Text = text ?? "";
        SubtitleSearchStatus.Foreground = isError
            ? (Brush)FindResource("ErrorBrush")
            : (Brush)FindResource("AshBrush");
    }

    private async void SubtitlesOff_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.HasMedia)
        {
            ShowToast("Start a video first, then choose subtitles.");
            return;
        }

        await _session.TurnSubtitlesOffAsync();
    }

    private async void SubtitleTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TrackInfo track })
        {
            return;
        }

        if (!_session.HasMedia)
        {
            ShowToast("Start a video first, then choose subtitles.");
            return;
        }

        await _session.SelectSubtitleTrackAsync(track.Id);
    }

    private async Task ChangeSubDelayAsync(double delta)
    {
        if (!_session.HasMedia)
        {
            SetSubtitleStatus("Start a video first to change subtitle sync.", isError: false);
            return;
        }

        await _session.ChangeSubDelayAsync(delta);
    }

    private async Task ResetSubDelayAsync()
    {
        if (!_session.HasMedia)
        {
            return;
        }

        await _session.ResetSubDelayAsync();
    }

    private async void SubMinus_Click(object sender, RoutedEventArgs e)
    {
        await ChangeSubDelayAsync(-0.1);
    }

    private async void SubPlus_Click(object sender, RoutedEventArgs e)
    {
        await ChangeSubDelayAsync(0.1);
    }

    private async void SubReset_Click(object sender, RoutedEventArgs e)
    {
        await ResetSubDelayAsync();
    }

    private async void SubtitleLocalButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.HasMedia)
        {
            SetSubtitleStatus("Start a video first, then load a subtitle file.", isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Load subtitle file",
            Filter = "Subtitle files|*.srt;*.vtt;*.ass;*.ssa;*.sub|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            await _session.LoadSubtitleFileAsync(dialog.FileName);
            SetSubtitleStatus("Subtitle added.", isError: false);
            CcToggle.IsChecked = false;
            ShowToast("Subtitle added: " + Shorten(Path.GetFileName(dialog.FileName), 64));
        }
        catch (Exception ex) when (ex is MediaResolutionException or InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
        {
            SetSubtitleStatus(ex.Message, isError: true);
        }
    }

    private async void SubtitleQueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await SearchSubtitlesAsync();
        }
    }

    private async void SubtitleSearchButton_Click(object sender, RoutedEventArgs e)
    {
        await SearchSubtitlesAsync();
    }

    private async Task SearchSubtitlesAsync()
    {
        if (_session.IsLocalPlayback)
        {
            SetSubtitleStatus("OpenSubtitles search is skipped for local files.", isError: false);
            return;
        }

        var query = (SubtitleQueryBox.Text ?? "").Trim();
        if (query.Length == 0)
        {
            SetSubtitleStatus("Enter a title or keyword to search OpenSubtitles.", isError: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.OpenSubtitlesApiKey))
        {
            SetSubtitleStatus("Add your OpenSubtitles API key in Settings to search online.", isError: true);
            return;
        }

        CancelAndDispose(ref _searchCts);
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        SubtitleSearchButton.IsEnabled = false;
        _subtitleResults.Clear();
        SetSubtitleStatus("Searching OpenSubtitles…", isError: false);

        try
        {
            var language = (SubtitleLanguageBox.SelectedItem as LanguageOption)?.Code ?? "en";
            var results = await _session.SearchOpenSubtitlesAsync(query, language, token);
            token.ThrowIfCancellationRequested();

            if (!ReferenceEquals(_searchCts, cts))
            {
                return;
            }

            _subtitleResults.Clear();
            foreach (var item in results.Take(30))
            {
                _subtitleResults.Add(item);
            }

            SetSubtitleStatus(
                _subtitleResults.Count == 0
                    ? "No subtitles found. Try a shorter title or another language."
                    : $"{_subtitleResults.Count} results. Pick one to download and attach it.",
                isError: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (OpenSubtitlesException ex)
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                SetSubtitleStatus(ex.Message, isError: true);
            }
        }
        catch (HttpRequestException)
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                SetSubtitleStatus("Could not reach OpenSubtitles. Check your internet connection and try again.", isError: true);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                SetSubtitleStatus("Subtitle search failed: " + ex.Message, isError: true);
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
            }

            // Re-enable after a close/cancel too (CancelAndDispose nulls _searchCts), but leave the
            // button disabled if a newer search is already running.
            if (_searchCts is null)
            {
                SubtitleSearchButton.IsEnabled = true;
            }

            cts.Dispose();
        }
    }

    private async void SubtitleResult_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadingSubtitle || sender is not Button { DataContext: SubtitleSearchResult result })
        {
            return;
        }

        if (!_session.HasMedia)
        {
            SetSubtitleStatus("Start a video first, then download a subtitle.", isError: true);
            return;
        }

        _downloadingSubtitle = true;
        CancelAndDispose(ref _downloadCts);
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        var token = cts.Token;

        SetSubtitleStatus("Downloading and attaching subtitle…", isError: false);

        try
        {
            await _session.AttachOpenSubtitleAsync(result, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            SetSubtitleStatus("Subtitle attached.", isError: false);
            CcToggle.IsChecked = false;
            ShowToast("Subtitle added: " + Shorten(result.DisplayTitle, 64));
        }
        catch (OperationCanceledException)
        {
        }
        catch (OpenSubtitlesException ex)
        {
            SetSubtitleStatus(ex.Message, isError: true);
        }
        catch (Exception ex) when (ex is MediaResolutionException or InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
        {
            SetSubtitleStatus(ex.Message, isError: true);
        }
        catch (HttpRequestException)
        {
            SetSubtitleStatus("Could not reach OpenSubtitles. Check your internet connection and try again.", isError: true);
        }
        finally
        {
            _downloadingSubtitle = false;
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
                cts.Dispose();
            }
        }
    }

    // =====================================================================
    // Audio popover
    // =====================================================================

    private void AudioToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = AudioToggle.IsChecked == true;
        if (open)
        {
            if (CcToggle.IsChecked == true)
            {
                CcToggle.IsChecked = false;
            }

            UpdateTrackLists();
            Dispatcher.BeginInvoke(new Action(() => PositionPopupAbove(AudioPopup, AudioToggle, 346 + 44)), DispatcherPriority.Background);
        }
    }

    private void CloseAudioPopup_Click(object sender, RoutedEventArgs e)
    {
        AudioToggle.IsChecked = false;
        FocusKeyboardSurface();
    }

    private void AudioPopup_Closed(object sender, EventArgs e)
    {
        if (_isFullscreen)
        {
            StartFullscreenChromeTimer();
        }
    }

    private async void AudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TrackInfo track })
        {
            return;
        }

        if (!_session.HasMedia)
        {
            ShowToast("Start a video first, then choose an audio track.");
            return;
        }

        await _session.SelectAudioTrackAsync(track.Id);
    }

    private async Task ChangeAudioDelayAsync(double delta)
    {
        if (!_session.HasMedia)
        {
            ShowToast("Start a video first to change audio sync.");
            return;
        }

        await _session.ChangeAudioDelayAsync(delta);
    }

    private async void AudioMinus_Click(object sender, RoutedEventArgs e)
    {
        await ChangeAudioDelayAsync(-0.05);
    }

    private async void AudioPlus_Click(object sender, RoutedEventArgs e)
    {
        await ChangeAudioDelayAsync(0.05);
    }

    private async void AudioReset_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.HasMedia)
        {
            return;
        }

        await _session.ResetAudioDelayAsync();
    }

    private void UpdateDelayUi()
    {
        if (SubDelayText is null)
        {
            return;
        }

        var sub = Math.Abs(_session.SubDelay) < 0.005 ? 0.0 : _session.SubDelay;
        if (sub == 0)
        {
            SubDelayText.Text = "0.00 s";
        }
        else
        {
            SubDelayText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{(sub > 0 ? "+" : "−")}{Math.Abs(sub):0.00} s");
        }

        if (SubtitleLaneControl is not null)
        {
            SyncSubtitleLaneDelay();
        }

        var audio = Math.Abs(_session.AudioDelay) < 0.0005 ? 0.0 : _session.AudioDelay;
        var ms = (int)Math.Round(audio * 1000.0);
        if (ms == 0)
        {
            AudioDelayText.Text = "0 ms";
        }
        else
        {
            AudioDelayText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{(ms > 0 ? "+" : "−")}{Math.Abs(ms)} ms");
        }
    }

    private async void AddExternalAudioButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.HasMedia)
        {
            AudioToggle.IsChecked = false;
            ShowToast("Start a video first, then add an external audio source.");
            return;
        }

        AudioToggle.IsChecked = false;
        await ShowAddExternalAudioDialogAsync();
    }

    private async Task ShowAddExternalAudioDialogAsync()
    {
        var dialog = new AddAudioWindow { Owner = this };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Result))
        {
            await AddExternalAudioAsync(dialog.Result);
        }
    }

    private async Task AddExternalAudioAsync(string rawInput)
    {
        if (_isClosing)
        {
            return;
        }

        if (!_session.HasMedia)
        {
            ShowToast("Start a video first, then add an external audio source.");
            return;
        }

        try
        {
            await _session.AddExternalAudioAsync(rawInput, CurrentHeaders());
            ShowToast("External audio added. Use Audio to switch tracks, or sync it with ±50 ms steps.", 6);
        }
        catch (OperationCanceledException)
        {
            ShowToast("Adding external audio was cancelled.");
        }
        catch (Exception ex) when (ex is MediaResolutionException or DrmProtectedException or BinaryMissingException or InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
        {
            ShowToast(ex.Message, 8);
        }
        catch (HttpRequestException)
        {
            ShowToast("Could not reach the site for the external audio link. Check your connection.", 7);
        }
    }

    // =====================================================================
    // Binary locate buttons and error panel buttons
    // =====================================================================

    private static string? PickExecutable(string title, string fileName, string? initialPath)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = $"{fileName}|{fileName}|Executable files|*.exe|All files|*.*",
            CheckFileExists = true,
            Multiselect = false,
            FileName = fileName
        };

        try
        {
            if (!string.IsNullOrWhiteSpace(initialPath))
            {
                var directory = File.Exists(initialPath) ? Path.GetDirectoryName(initialPath) : initialPath;
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
            else if (Directory.Exists(BinaryLocator.BinDirectory))
            {
                dialog.InitialDirectory = BinaryLocator.BinDirectory;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private async Task LocateMpvAsync(bool thenRetry)
    {
        var picked = PickExecutable("Choose mpv.exe", BinaryLocator.MpvFileName,
            _binaries.MpvPath ?? Path.Combine(_binaries.BinDirectory, BinaryLocator.MpvFileName));
        if (picked is null)
        {
            return;
        }

        _settings.MpvPath = picked;
        if (string.IsNullOrWhiteSpace(_settings.YtDlpPath))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(picked) ?? "", BinaryLocator.YtDlpFileName);
            if (File.Exists(sibling))
            {
                _settings.YtDlpPath = sibling;
            }
        }

        await SaveBinaryPathsAsync();
        if (thenRetry)
        {
            await RetryLastAttemptAsync();
        }
        else
        {
            RefreshIdleSurface();
        }
    }

    private async Task LocateYtDlpAsync(bool thenRetry)
    {
        var picked = PickExecutable("Choose yt-dlp.exe", BinaryLocator.YtDlpFileName,
            _binaries.YtDlpPath ?? Path.Combine(_binaries.BinDirectory, BinaryLocator.YtDlpFileName));
        if (picked is null)
        {
            return;
        }

        _settings.YtDlpPath = picked;
        if (string.IsNullOrWhiteSpace(_settings.MpvPath))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(picked) ?? "", BinaryLocator.MpvFileName);
            if (File.Exists(sibling))
            {
                _settings.MpvPath = sibling;
            }
        }

        await SaveBinaryPathsAsync();
        if (thenRetry)
        {
            await RetryLastAttemptAsync();
        }
        else
        {
            RefreshIdleSurface();
        }
    }

    private async void MpvLocateButton_Click(object sender, RoutedEventArgs e)
    {
        await LocateMpvAsync(thenRetry: false);
        FocusKeyboardSurface();
    }

    private async void YtDlpLocateButton_Click(object sender, RoutedEventArgs e)
    {
        await LocateYtDlpAsync(thenRetry: false);
        FocusKeyboardSurface();
    }

    private void SetupContinueButton_Click(object sender, RoutedEventArgs e)
    {
        _setupDismissed = true;
        RefreshIdleSurface();
        FocusKeyboardSurface();
    }

    private async void ErrorPrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteErrorActionAsync(_errorPrimaryAction);
    }

    private async void ErrorSecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteErrorActionAsync(_errorSecondaryAction);
    }

    private async Task ExecuteErrorActionAsync(ErrorAction action)
    {
        switch (action)
        {
            case ErrorAction.Retry:
                await RetryLastAttemptAsync();
                break;

            case ErrorAction.Dismiss:
                await DismissErrorAsync();
                break;

            case ErrorAction.LocateMpv:
                await LocateMpvThenResumeAsync();
                break;

            case ErrorAction.LocateYtDlp:
                await LocateYtDlpAsync(thenRetry: !string.IsNullOrWhiteSpace(_session.LastAttemptInput));
                break;

            case ErrorAction.OpenSettings:
                await OpenSettingsAsync();
                break;
        }
    }

    private async Task LocateMpvThenResumeAsync()
    {
        var picked = PickExecutable("Choose mpv.exe", BinaryLocator.MpvFileName,
            _binaries.MpvPath ?? Path.Combine(_binaries.BinDirectory, BinaryLocator.MpvFileName));
        if (picked is null)
        {
            return;
        }

        _settings.MpvPath = picked;
        if (string.IsNullOrWhiteSpace(_settings.YtDlpPath))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(picked) ?? "", BinaryLocator.YtDlpFileName);
            if (File.Exists(sibling))
            {
                _settings.YtDlpPath = sibling;
            }
        }

        await SaveBinaryPathsAsync();

        var resume = !string.IsNullOrWhiteSpace(_session.LastAttemptInput) &&
                     UrlInspector.Classify(_session.LastAttemptInput).IsDirect &&
                     _binaries.HasMpv;
        if (resume)
        {
            await RetryLastAttemptAsync();
        }
        else
        {
            RefreshIdleSurface();
        }
    }

    private async Task DismissErrorAsync()
    {
        if (_session.HasMedia)
        {
            Overlay.Visibility = Visibility.Collapsed;
            MiniPlaceholder.Visibility = Visibility.Collapsed;
            UpdateMediaSurfaces();
            UpdatePlayPauseVisuals();
            UpdateNowPlayingText();
            UpdateTransportLabels();
            UpdateTimelineUi();
        }
        else
        {
            await _session.StopAsync();
            RefreshIdleSurface();
        }

        if (_session.HasMedia && _session.IsEnded && !_editorActive)
        {
            ShowReplayPopup();
        }

        FocusKeyboardSurface();
    }

    // =====================================================================
    // Shell activation and converter window
    // =====================================================================

    public void HandleShellActivation(string[]? args)
    {
        if (_isClosing)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(new Action(() => QueueShellActivation(args)));
    }

    /// <summary>
    /// Explorer launches one process per selected item for classic verbs. Requests that arrive
    /// close together are batched so a multi-file selection becomes one queue instead of the last
    /// file winning. A single request behaves like a normal open.
    /// </summary>
    private void QueueShellActivation(string[]? args)
    {
        if (_isClosing)
        {
            return;
        }

        var inputs = (args ?? Array.Empty<string>())
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .ToList();
        if (inputs.Count == 0)
        {
            ActivateFromShell();
            return;
        }

        _pendingShellInputs.AddRange(inputs);
        if (_shellBatchTimer is null)
        {
            _shellBatchTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(250) };
            _shellBatchTimer.Tick += async (_, _) => await FlushShellBatchAsync();
        }

        _shellBatchTimer.Stop();
        _shellBatchTimer.Start();
    }

    private async Task FlushShellBatchAsync()
    {
        if (_shellBatchTimer is null)
        {
            return;
        }

        if (_isClosing)
        {
            _shellBatchTimer.Stop();
            _pendingShellInputs.Clear();
            return;
        }

        if (!IsLoaded)
        {
            _shellBatchTimer.Start();
            return;
        }

        _shellBatchTimer.Stop();
        if (_pendingShellInputs.Count == 0)
        {
            return;
        }

        var batch = _pendingShellInputs.ToArray();
        _pendingShellInputs.Clear();
        await HandleShellActivationAsync(batch);
    }

    private async Task HandleShellActivationAsync(IReadOnlyList<string> args)
    {
        if (_isClosing)
        {
            return;
        }

        var inputs = (args ?? Array.Empty<string>())
            .Select(value => (value ?? "").Trim())
            .Where(value => value.Length > 0)
            .ToList();
        var editorIntent = inputs.RemoveAll(value => string.Equals(value, "--editor", StringComparison.OrdinalIgnoreCase)) > 0;
        var openFileIntent = inputs.RemoveAll(value => string.Equals(value, JumpListService.OpenFileFlag, StringComparison.OrdinalIgnoreCase)) > 0;
        var openFolderIntent = inputs.RemoveAll(value => string.Equals(value, JumpListService.OpenFolderFlag, StringComparison.OrdinalIgnoreCase)) > 0;
        if (inputs.Count > 0)
        {
            var split = ImageFiles.SplitInputs(inputs);
            if (split.ImageFiles.Count > 0)
            {
                (Application.Current as App)?.ShowImageViewer(split.ImageFiles);
            }

            if (split.OtherInputs.Count == 0)
            {
                // Every input was an image: the image viewer opened it and the player stays as it is.
                return;
            }

            inputs = split.OtherInputs.ToList();
        }

        if (editorIntent)
        {
            await HandleEditorShellRequestAsync(inputs);
            return;
        }

        if (inputs.Count == 0)
        {
            ActivateFromShell();
            if (openFileIntent)
            {
                await PickAndPlayFileAsync();
            }
            else if (openFolderIntent)
            {
                await PickAndPlayFolderAsync();
            }

            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
        FocusKeyboardSurface();
        await PlayInputsAsync(inputs, CurrentHeaders(), resetHeadersAfterSubmit: false, allowAutoPlaylist: !openFolderIntent);
    }

    private void ActivateFromShell()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
        FocusKeyboardSurface();
    }

    private void LibraryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        FocusKeyboardSurface();
        if (_libraryWindow is { IsLoaded: true })
        {
            if (_libraryWindow.WindowState == WindowState.Minimized)
            {
                _libraryWindow.WindowState = WindowState.Normal;
            }

            _libraryWindow.Activate();
            return;
        }

        var window = new LibraryWindow(
            _session,
            _settings.Clone(),
            _binaries,
            inputs => PlayInputsAsync(inputs, CurrentHeaders(), resetHeadersAfterSubmit: false),
            async folder =>
            {
                _settings.CaptureFolder = folder;
                await _settingsService.SaveAsync(_settings);
            },
            async view =>
            {
                _settings.LibraryView = view;
                await _settingsService.SaveAsync(_settings);
            })
        {
            Owner = this
        };
        _libraryWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_libraryWindow, window))
            {
                _libraryWindow = null;
            }
        };
        window.Show();
    }

    private void ConvertButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        FocusKeyboardSurface();
        if (_converterWindow is { IsLoaded: true })
        {
            if (_converterWindow.WindowState == WindowState.Minimized)
            {
                _converterWindow.WindowState = WindowState.Normal;
            }

            _converterWindow.Activate();
            return;
        }

        var initialSource = !string.IsNullOrWhiteSpace(_session.LastAttemptInput) && File.Exists(_session.LastAttemptInput)
            ? _session.LastAttemptInput
            : null;
        var window = new ConverterWindow(_settings.Clone(), initialSource) { Owner = this };
        _converterWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_converterWindow, window))
            {
                _converterWindow = null;
            }
        };
        window.Show();
    }

    // =====================================================================
    // Closing and crash safety
    // =====================================================================

    public void ReportUnexpectedError(Exception ex)
    {
        if (_isClosing)
        {
            return;
        }

        try
        {
            ShowToast("Unexpected error: " + Shorten(ex.Message, 160), 8);
        }
        catch
        {
            // Nothing more can be done from here.
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownComplete)
        {
            return;
        }

        e.Cancel = true;
        if (_isClosing)
        {
            return;
        }

        if (_editorActive && _editor is not null && !_editorCloseConfirmed)
        {
            if (!_editor.HasWork)
            {
                // Nothing to lose: continue straight to shutdown on this same close request.
                _editorCloseConfirmed = true;
            }
            else
            {
                if (_editorClosePending)
                {
                    return;
                }

                _editorClosePending = true;
                _ = ConfirmEditorCloseAsync();
                return;
            }
        }

        _isClosing = true;
        _ = ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        try
        {
            CancelAuxiliaryOperations();
            _toastTimer.Stop();
            _miniOverlayTimer.Stop();
            _fullscreenTimer.Stop();
            _uiHealthTimer.Stop();
            _session.QueueChanged -= Session_QueueChanged;
            ThemeManager.Changed -= OnThemeManagerChanged;
            _pendingMiniDrag = false;
            Mouse.OverrideCursor = null;
            HideMiniOverlay();
            VideoHost.SetSurfaceVisible(false);
            await PrepareEditorForShutdownAsync();
            UnregisterGlobalKeys();
            try
            {
                await _session.FlushStateAsync();
                await _titleState.SaveAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }

            try
            {
                _framePreview.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
            }

            await _session.DisposeAsync();
        }
        catch
        {
            // Shutdown must always finish.
        }
        finally
        {
            try
            {
                // Stop a download that is still running; a finished download is applied now.
                _updateCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                // State is flushed: let a downloaded update replace the app while it closes.
                LaunchReadyUpdatesOnExit();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                PlaybackDiagnostics.Log("update", "could not start the installer: " + ex.Message);
            }

            _shutdownComplete = true;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    Close();
                }
                catch
                {
                }
            }), DispatcherPriority.Background);
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        FinalizePendingDelete();
        _miniOverlayTimer.Stop();
        _fullscreenTimer.Stop();
        Mouse.OverrideCursor = null;
        _replayOverlayVisible = false;
        if (_replayOverlay is not null)
        {
            try
            {
                _replayOverlay.Close();
            }
            catch (InvalidOperationException)
            {
            }

            _replayOverlay = null;
        }
    }

    // =====================================================================
    // Win32 interop
    // =====================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    private const uint WmNcLButtonDown = 0x00A1;
    private static readonly IntPtr HtCaption = new(2);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newValue);

    private static bool IsPhysicalLeftButtonDown() => (GetAsyncKeyState(0x01) & 0x8000) != 0;
}
