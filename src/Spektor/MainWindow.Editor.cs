using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;
using Spektor.Views;

namespace Spektor;

public partial class MainWindow
{
    private const double EditorSidebarMinWidth = 240;
    private const double EditorSidebarMaxWidth = 560;
    private const double EditorTimelineMinHeight = 120;
    private const double EditorTimelineMaxHeight = 460;

    private sealed record EditorPlaybackSnapshot(
        string Location,
        int QueueIndex,
        double Position,
        bool WasPlaying,
        bool WasEnded,
        double Volume,
        bool Muted,
        double Speed,
        int? SelectedAid,
        int? SelectedSid,
        bool SubtitlesOff,
        bool SpeechCaptionsActive,
        double SubDelay,
        double AudioDelay,
        double? LoopA,
        double? LoopB,
        VideoQuality RequestedQuality,
        int? LocalTargetHeight,
        bool FromLoadedItem);

    private EditorDocument? _editor;
    private EditorPlaybackSnapshot? _editorSnapshot;
    private bool _editorActive;
    private bool _editorPreviewLoop;
    private bool _editorBusy;
    private bool _editorClosing;
    private bool _editorClosePending;
    private bool _editorCloseConfirmed;
    private bool _editorUpdatingUi;
    private bool _editorLoadFailed;
    private int _editorPreviewGeneration;
    private CancellationTokenSource? _editorPreviewDebounceCts;
    private TaskCompletionSource<bool>? _editorLoadTcs;
    private readonly SemaphoreSlim _editorScrubSeekLock = new(1, 1);
    private double _editorScrubSeekTarget;
    private bool _editorScrubSeekPending;
    private readonly Dictionary<ToggleButton, object?> _chipTooltips = new();
    private string _editorProjectFingerprint = "";
    private bool _editorSidebarResizing;
    private double _editorSidebarResizeStartWidth;
    private double _editorSidebarResizeStartX;
    private bool _editorTimelineResizing;
    private double _editorTimelineResizeStartHeight;
    private double _editorTimelineResizeStartY;

    // Main-track preview mapping: the timeline follows edited main parts while mpv plays source time.
    // Gaps have no source: the surface is hidden (black) and a clock moves the playhead through them.
    private int? _editorMainPreviewSegmentId;
    private double _editorMainTimelinePosition;
    private bool _editorMainSyncBusy;
    private bool _editorMainInGap;
    private bool _editorMainGapPlaying;
    private long _editorMainGapTick;
    private const double MainPlaybackCutAheadSeconds = 0.06;

    private static Brush FreezeEditorBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // =====================================================================
    // Setup
    // =====================================================================

    private void InitializeEditorControls()
    {
        EditorTimeline.ScrubTimeChanged += (_, seconds) => _ = EditorScrubPreviewAsync(seconds);
        EditorTimeline.ScrubCommitted += (_, seconds) => _ = EditorScrubCommitAsync(seconds);
        EditorTimeline.InDragChanged += (_, e) => EditorInOutDragged(inPoint: true, e.Seconds, e.Final);
        EditorTimeline.OutDragChanged += (_, e) => EditorInOutDragged(inPoint: false, e.Seconds, e.Final);
        EditorTimeline.ClipClicked += (_, e) => _ = EditorClipClickedAsync(e.ClipId, e.DoubleClick);
        EditorTimeline.ClipMoveChanged += (_, e) => EditorClipDragged(e.ClipId, e.NewStart, e.Final);
        EditorTimeline.ClipTrimStartChanged += (_, e) => EditorClipTrimStartDragged(e.ClipId, e.NewStart, e.Final);
        EditorTimeline.ClipTrimEndChanged += (_, e) => EditorClipTrimEndDragged(e.ClipId, e.NewEnd, e.Final);
        EditorTimeline.MainClicked += (_, e) => _ = EditorMainClickedAsync(e.MainId, e.DoubleClick);
        EditorTimeline.MainMoveChanged += (_, e) => EditorMainDragged(e.MainId, e.NewStart, e.Final);
        EditorTimeline.MainTrimStartChanged += (_, e) => EditorMainTrimStartDragged(e.MainId, e.NewStart, e.Final);
        EditorTimeline.MainTrimEndChanged += (_, e) => EditorMainTrimEndDragged(e.MainId, e.NewEnd, e.Final);
        EditorTimeline.MainRightClicked += (_, mainId) => ShowMainSegmentContextMenu(mainId);
        EditorTimeline.EmptyClicked += (_, _) => EditorClearSelection();
        EditorTimeline.LayerClicked += (_, e) => EditorLayerClicked(e.LayerId, e.DoubleClick);
        EditorTimeline.LayerMoveChanged += (_, e) => EditorLayerDragged(e.LayerId, e.NewStart, e.Final);
        EditorTimeline.LayerTrimStartChanged += (_, e) => EditorLayerTrimStartDragged(e.LayerId, e.NewStart, e.Final);
        EditorTimeline.LayerTrimEndChanged += (_, e) => EditorLayerTrimEndDragged(e.LayerId, e.NewEnd, e.Final);
        EditorTimeline.LayerRightClicked += (_, layerId) => ShowLayerContextMenu(layerId);
        EditorTimeline.ClipRightClicked += (_, clipId) => ShowClipContextMenu(clipId);
        EditorTimeline.EmptyRightClicked += (_, seconds) => ShowTimelineContextMenu(seconds);
        EditorTimeline.AllowDrop = true;
        EditorTimeline.DragOver += EditorTimeline_DragOver;
        EditorTimeline.Drop += EditorTimeline_Drop;
        EditorTimeline.SetAccent(ThemeAccent.Current);
        CropOverlayControl.BoxChangeRequested += (_, e) => EditorCropBoxChanged(e.Box, e.Final);
        EditorTextColorPicker.PickerClosed += (_, _) => _editor?.EndHistoryGesture();
        EditorTextBackgroundPicker.PickerClosed += (_, _) => _editor?.EndHistoryGesture();
        EditorClipToolPopup.Opened += (_, _) => MakePopupNoActivate(EditorClipToolPopup);
        Deactivated += (_, _) =>
        {
            _editor?.EndHistoryGesture();
            if (EditorClipToolPopup.IsOpen)
            {
                HideClipToolPanel();
            }

            // Do not leave the click-through text popup floating over other windows.
            HideEditorTextOverlay();
        };
        Activated += (_, _) => UpdateEditorTextOverlay();

        foreach (var chip in new ToggleButton[]
                 {
                     EditorAspectOriginal, EditorAspect16x9, EditorAspect9x16, EditorAspect1x1, EditorAspectFree,
                     EditorFramingCrop, EditorFramingBlur, EditorFramingBlack
                 })
        {
            _chipTooltips[chip] = chip.ToolTip;
            ToolTipService.SetShowOnDisabled(chip, true);
        }

        foreach (var control in new UIElement[]
                 {
                     EditorDeleteClipButton,
                     EditorSaveVideoButton, EditorExportClipButton, EditorExportAllButton, EditorSetInButton, EditorSetOutButton,
                     EditorTransportPreviewButton, EditorPlayPauseButton, EditorTimeline,
                     EditorClipToolButton, EditorSplitButton, EditorCopyClipButton, EditorPasteClipButton,
                     EditorUndoButton, EditorRedoButton,
                     EditorAddVideoLayerButton, EditorAddAudioLayerButton, EditorAddTextLayerButton, EditorRemoveLayerButton,
                     EditorZoomInButton, EditorZoomOutButton, EditorZoomFitButton, EditorMuteButton,
                     EditorClipToolNewButton, EditorClipToolSplitButton, EditorClipToolPreviewButton,
                     EditorClipToolCopyButton, EditorClipToolPasteButton, EditorClipToolDeleteButton,
                     EditorMasterMuteButton, EditorPipHiddenToggle,
                     EditorPipTopLeft, EditorPipTopRight, EditorPipCenter, EditorPipBottomLeft, EditorPipBottomRight,
                     EditorPipSmall, EditorPipMedium, EditorPipLarge,
                     EditorTextBoldToggle, EditorTextResetPositionButton
                 })
        {
            ToolTipService.SetShowOnDisabled(control, true);
        }
    }

    // =====================================================================
    // Entry points
    // =====================================================================

    private async void EditorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing || _editorActive || _editorBusy)
        {
            return;
        }

        FocusKeyboardSurface();
        await TryEnterEditorFromButtonAsync();
    }

    private async void ExitEditorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing || !_editorActive || _editorClosing)
        {
            return;
        }

        await ExitEditorAsync(restorePlayer: true);
    }

    private void EditorTopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideInteractiveControl(source, EditorTopBar))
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

    private void UpdateEditorButtonAvailability()
    {
        if (EditorButton is null)
        {
            return;
        }

        bool enabled;
        string tip;
        if (_editorActive)
        {
            enabled = false;
            tip = "Editor Mode is active";
        }
        else if (_session.IsLoadingMedia)
        {
            enabled = false;
            tip = "Wait for the video to finish loading";
        }
        else if (_session.HasMedia && _session.IsLocalPlayback)
        {
            enabled = true;
            tip = "Editor Mode: cut clips, crop and export without changing the original. Local files only.";
        }
        else if (_session.HasMedia)
        {
            enabled = false;
            tip = "Editor Mode works with local files only";
        }
        else
        {
            enabled = true;
            tip = "Editor Mode: open a local file to cut clips, crop and export. Local files only.";
        }

        EditorButton.IsEnabled = enabled;
        EditorButton.ToolTip = tip;
    }

    private string? PickEditorSourceFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open a file for Editor Mode",
            Filter = "Media files|*.mp4;*.mkv;*.webm;*.m4v;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.m3u;*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.oga;*.opus;*.aac;*.wma;*.mka|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private async Task TryEnterEditorFromButtonAsync()
    {
        if (_editorBusy || _editorActive)
        {
            return;
        }

        if (_session.IsLoadingMedia)
        {
            return;
        }

        var current = CurrentLocalSourcePath();
        if (current is not null && _session.HasMedia)
        {
            _editorBusy = true;
            try
            {
                await EnterEditorAsync(current, fromLoadedItem: true);
            }
            finally
            {
                _editorBusy = false;
            }

            return;
        }

        if (!_session.HasMedia)
        {
            var picked = PickEditorSourceFile();
            if (picked is null)
            {
                FocusKeyboardSurface();
                return;
            }

            await EnterEditorOnNewFileAsync(picked);
            return;
        }

        ShowToast("Editor Mode works with local files only.");
    }

    /// <summary>Loads local input(s) with resume and recent recording suppressed, then enters Editor Mode on the current item.</summary>
    private async Task EnterEditorOnNewFileAsync(string path, IReadOnlyList<string>? allInputs = null)
    {
        if (_editorBusy || _isClosing)
        {
            return;
        }

        if (!File.Exists(path))
        {
            ShowToast("Editor Mode works with local files only.");
            return;
        }

        if (ImageFiles.IsSupportedImage(path))
        {
            // Images open in the image viewer; reject them here instead of waiting for a video load that never comes.
            ShowToast("Editor Mode does not edit images. Images open in the image viewer.", 6);
            return;
        }

        if (_editorActive)
        {
            var left = await ExitEditorAsync(restorePlayer: true);
            if (!left)
            {
                return;
            }
        }

        if (_isFullscreen)
        {
            ExitFullscreen();
        }

        if (_isMini)
        {
            ExitMiniMode();
        }

        ClosePopups();
        HideReplayPopup();
        HideHoverPreview();
        FocusKeyboardSurface();

        _editorBusy = true;
        TaskCompletionSource<bool>? tcs = null;
        try
        {
            if (_session.HasMedia && !_session.IsPaused)
            {
                await _session.SetPausedAsync(true);
            }

            await _session.SetEditorHoldAsync(true);
            _editorLoadFailed = false;
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _editorLoadTcs = tcs;

            var inputs = allInputs is { Count: > 0 } ? allInputs : new[] { path };
            await PlayInputsAsync(inputs, CurrentHeaders(), resetHeadersAfterSubmit: true);

            var winner = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            if (_editorLoadTcs == tcs)
            {
                _editorLoadTcs = null;
            }

            if (winner != tcs.Task || !tcs.Task.IsCompletedSuccessfully || !tcs.Task.Result || _editorLoadFailed ||
                !_session.HasMedia || !_session.IsLocalPlayback)
            {
                await _session.SetEditorHoldAsync(false);
                ShowToast("Editor Mode could not open this file.", 6);
                return;
            }

            await _session.SetPausedAsync(true);
            await _session.SeekExactAsync(0);

            var source = CurrentLocalSourcePath();
            if (source is null)
            {
                await _session.SetEditorHoldAsync(false);
                ShowToast("Editor Mode works with local files only.");
                return;
            }

            await EnterEditorCoreAsync(source, BuildDefaultSnapshot(source));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or MediaResolutionException or PlaybackInputException or BinaryMissingException or DrmProtectedException)
        {
            try
            {
                await _session.SetEditorHoldAsync(false);
            }
            catch (Exception inner) when (inner is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }

            ShowToast("Editor Mode could not open this file.", 6);
        }
        finally
        {
            if (_editorLoadTcs == tcs)
            {
                _editorLoadTcs = null;
            }

            _editorBusy = false;
        }
    }

    private async Task<bool> EnterEditorAsync(string sourcePath, bool fromLoadedItem)
    {
        if (_editorActive && _editor is not null)
        {
            return true;
        }

        if (!_session.HasMedia || !_session.IsLocalPlayback || _session.IsLoadingMedia)
        {
            return false;
        }

        EditorPlaybackSnapshot snapshot;
        if (fromLoadedItem)
        {
            snapshot = BuildSnapshotFromSession(sourcePath);
            if (snapshot.WasPlaying)
            {
                await _session.SetPausedAsync(true);
            }
        }
        else
        {
            snapshot = BuildDefaultSnapshot(sourcePath);
        }

        MediaProbeInfo? probe;
        try
        {
            probe = await VideoConverter.ProbeBestAvailableAsync(_binaries, sourcePath, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            probe = null;
        }

        var duration = _session.Duration > 0.05 ? _session.Duration : (probe?.DurationSeconds ?? 0);
        var hasVideo = probe?.HasVideo == true;
        var width = hasVideo ? (probe!.VideoWidth ?? 0) : 2;
        var height = hasVideo ? (probe!.VideoHeight ?? 0) : 2;
        var fps = probe?.Fps is double f && double.IsFinite(f) && f > 0 ? f : 25.0;

        if (probe is null || !double.IsFinite(duration) || duration <= 0.05 || (hasVideo && (width < 2 || height < 2)))
        {
            if (fromLoadedItem && snapshot.WasPlaying && !snapshot.WasEnded)
            {
                await _session.SetPausedAsync(false);
            }

            ShowToast("Editor Mode could not read this file.", 6);
            FocusKeyboardSurface();
            return false;
        }

        await EnterEditorCoreAsync(sourcePath, snapshot, width, height, fps, duration, hasVideo);
        return true;
    }

    private async Task EnterEditorCoreAsync(string sourcePath, EditorPlaybackSnapshot snapshot)
    {
        // Probe again here for the picker/shell path; the caller already has the session paused at 0.
        MediaProbeInfo? probe;
        try
        {
            probe = await VideoConverter.ProbeBestAvailableAsync(_binaries, sourcePath, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            probe = null;
        }

        var duration = _session.Duration > 0.05 ? _session.Duration : (probe?.DurationSeconds ?? 0);
        var hasVideo = probe?.HasVideo == true;
        var width = hasVideo ? (probe!.VideoWidth ?? 0) : 2;
        var height = hasVideo ? (probe!.VideoHeight ?? 0) : 2;
        var fps = probe?.Fps is double f && double.IsFinite(f) && f > 0 ? f : 25.0;
        if (probe is null || !double.IsFinite(duration) || duration <= 0.05 || (hasVideo && (width < 2 || height < 2)))
        {
            if (snapshot.FromLoadedItem && snapshot.WasPlaying && !snapshot.WasEnded)
            {
                await _session.SetPausedAsync(false);
            }

            if (!snapshot.FromLoadedItem)
            {
                await _session.SetEditorHoldAsync(false);
            }

            ShowToast("Editor Mode could not read this file.", 6);
            FocusKeyboardSurface();
            return;
        }

        await EnterEditorCoreAsync(sourcePath, snapshot, width, height, fps, duration, hasVideo);
    }

    private async Task EnterEditorCoreAsync(string sourcePath, EditorPlaybackSnapshot snapshot, int width, int height, double fps, double duration, bool hasVideo)
    {
        var doc = new EditorDocument(sourcePath, width, height, fps, duration, hasVideo)
        {
            HistoryLimit = _settings.EditorUndoSteps
        };

        await _session.SetEditorHoldAsync(true);
        await _session.SetPreviewLoopAsync(null, null);
        await _session.SetEditorPreviewAsync(null, null, false);
        await _session.SetLocalResolutionAsync(null);

        if (snapshot.FromLoadedItem && snapshot.WasEnded)
        {
            await _session.SeekExactAsync(0);
        }

        if (doc.Duration > 0.05)
        {
            await _session.SetPausedAsync(true);
        }

        // A saved project for this video (same file content, even after a move or rename) brings its clips and layers back.
        _editorProjectFingerprint = EditorProjectStore.ComputeFingerprint(sourcePath);
        var restoredProject = false;
        if (_editorProjectFingerprint.Length > 0)
        {
            var saved = EditorProjectStore.Load(_editorProjectFingerprint);
            if (EditorProjectStore.HasRestorableProject(saved, doc.Duration))
            {
                doc.RestoreProject(saved!.Clips, saved.Layers, workingCrop: saved.WorkingCrop, mainSegments: saved.MainSegments);
                restoredProject = true;
            }
        }

        _editorSnapshot = snapshot;
        _editor = doc;
        doc.HistoryChanged += EditorDocument_HistoryChanged;
        _editorActive = true;
        _editorScrubPreviewSeconds = null;
        _editorScrubActive = false;
        _editorScrubWasPlaying = false;
        _editorPreviewLoop = false;
        _editorMainPreviewSegmentId = null;
        _editorMainTimelinePosition = 0;
        _editorMainInGap = false;
        _editorMainGapPlaying = false;
        _editorMainGapTick = 0;
        _editorMainSyncBusy = false;
        _editorPreviewGeneration++;
        CancelEditorPreviewDebounce();
        _editorUpdatingUi = false;

        EditorSourceText.Text = Path.GetFileName(sourcePath);
        EditorSourceText.ToolTip = sourcePath;
        EditorSourceHintText.Text = "Local file · unchanged";
        EditorStatusText.Text = "";
        EditorStatusText.Visibility = Visibility.Collapsed;

        ClosePopups();
        HideReplayPopup();
        HideHoverPreview();
        CancelStoryboard();
        StoryboardStrip.Clear();
        StoryboardStrip.Visibility = Visibility.Collapsed;
        HideSubtitleLane();
        _framePreview.Clear();
        if (CropOverlayPopup.IsOpen)
        {
            CropOverlayPopup.IsOpen = false;
        }

        ApplyQueueSidebarLayout();
        ApplyModeChrome();

        EditorTimeline.SetFps(doc.Fps);
        EditorTimeline.ZoomToFit();
        RefreshEditorUi();
        if (doc.HasMainEdits)
        {
            await SeekEditorTimelineAsync(0);
            UpdateEditorTimelineUi();
        }

        if (restoredProject)
        {
            ShowToast(string.Create(CultureInfo.InvariantCulture, $"Restored the saved project: {doc.MainSegments.Count} main-video part(s), {doc.Clips.Count} clip(s) and {doc.Layers.Count} layer(s)."), 5);
        }

        await ApplyEditorPreviewNowAsync();
        StartLayerPreviewSync();
        _ = PumpLayerPreviewSyncAsync(true);
        FocusKeyboardSurface();
    }

    private EditorPlaybackSnapshot BuildSnapshotFromSession(string sourcePath)
    {
        var wasEnded = _session.IsEnded;
        var wasPlaying = _session.HasMedia && !_session.IsPaused && !wasEnded;
        var quality = GetSelectedQuality();
        var subtitlesOff = _session.SubtitleTracks.Count > 0 && _session.SelectedSid is null && !_session.IsSpeechRunning;
        return new EditorPlaybackSnapshot(
            sourcePath,
            _session.QueueIndex,
            _session.Position,
            wasPlaying,
            wasEnded,
            _session.Volume,
            _session.IsMuted,
            _session.Speed,
            _session.SelectedAid,
            _session.SelectedSid,
            subtitlesOff,
            _session.IsSpeechRunning,
            _session.SubDelay,
            _session.AudioDelay,
            _session.LoopA,
            _session.LoopB,
            quality,
            quality.TargetHeight(),
            FromLoadedItem: true);
    }

    private EditorPlaybackSnapshot BuildDefaultSnapshot(string sourcePath) => new(
        sourcePath,
        _session.QueueIndex,
        0,
        false,
        false,
        100,
        false,
        1.0,
        null,
        null,
        false,
        false,
        0,
        0,
        null,
        null,
        VideoQuality.Best,
        null,
        FromLoadedItem: false);

    // =====================================================================
    // Shell "--editor" requests
    // =====================================================================

    private async Task HandleEditorShellRequestAsync(IReadOnlyList<string> inputs)
    {
        if (_isClosing)
        {
            return;
        }

        if (_isFullscreen)
        {
            ExitFullscreen();
        }

        if (_isMini)
        {
            ExitMiniMode();
        }

        if (inputs.Count == 0)
        {
            if (_session.HasMedia && _session.IsLocalPlayback && !_session.IsLoadingMedia)
            {
                var current = CurrentLocalSourcePath();
                if (current is not null)
                {
                    _editorBusy = true;
                    try
                    {
                        await EnterEditorAsync(current, fromLoadedItem: true);
                    }
                    finally
                    {
                        _editorBusy = false;
                    }

                    return;
                }
            }

            ActivateFromShell();
            await TryEnterEditorFromButtonAsync();
            return;
        }

        var localInputs = new List<string>();
        foreach (var raw in inputs)
        {
            var text = (raw ?? "").Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (File.Exists(text))
            {
                localInputs.Add(Path.GetFullPath(text));
            }
            else
            {
                ActivateFromShell();
                ShowToast("Editor Mode works with local files only.", 6);
                return;
            }
        }

        if (localInputs.Count == 0)
        {
            ActivateFromShell();
            ShowToast("Editor Mode works with local files only.", 6);
            return;
        }

        ActivateFromShell();
        if (_editorActive && _editor is not null)
        {
            if (!await ExitEditorAsync(restorePlayer: true))
            {
                return;
            }
        }

        await EnterEditorOnNewFileAsync(localInputs[0], localInputs);
    }

    // =====================================================================
    // Exit and shutdown
    // =====================================================================

    private string? BuildEditorWorkSummary()
    {
        var doc = _editor;
        if (doc is null)
        {
            return null;
        }

        var clipText = doc.Clips.Count switch
        {
            0 => "",
            1 => "1 clip",
            _ => string.Create(CultureInfo.InvariantCulture, $"{doc.Clips.Count} clips")
        };
        var layerText = doc.Layers.Count switch
        {
            0 => "",
            1 => "1 layer",
            _ => string.Create(CultureInfo.InvariantCulture, $"{doc.Layers.Count} layers")
        };
        var mainText = doc.HasMainEdits
            ? doc.MainSegments.Count switch
            {
                0 => "main video removal",
                1 => "main video edit",
                _ => string.Create(CultureInfo.InvariantCulture, $"{doc.MainSegments.Count} main video parts")
            }
            : "";
        var what = string.Join(", ", new[] { mainText, clipText, layerText }.Where(t => t.Length > 0));
        return what.Length > 0
            ? $"{what} and your unsaved editor changes will be cleared."
            : "Your unsaved editor changes will be cleared.";
    }

    private bool AskExitEditorConfirmation()
    {
        HideHoverPreview();
        if (CropOverlayPopup.IsOpen)
        {
            CropOverlayPopup.IsOpen = false;
        }

        var dialog = new ExitEditorDialog(BuildEditorWorkSummary()) { Owner = this };
        var confirmed = dialog.ShowDialog() == true;
        if (_editorActive)
        {
            UpdateCropOverlay();
        }

        return confirmed;
    }

    private async Task<bool> ExitEditorAsync(bool restorePlayer)
    {
        if (_editor is null || _editorClosing)
        {
            return false;
        }

        if (_editor.HasWork && !AskExitEditorConfirmation())
        {
            FocusKeyboardSurface();
            return false;
        }

        _editorClosing = true;
        try
        {
            await DisposeEditorLayerPreviewsAsync();
            _editorPreviewGeneration++;
            CancelEditorPreviewDebounce();
            _editorPreviewLoop = false;
            try
            {
                await _session.SetPreviewLoopAsync(null, null);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }

            var snapshot = _editorSnapshot;
            if (restorePlayer && snapshot is not null)
            {
                await RestorePlayerAfterEditorAsync(snapshot);
            }
            else if (!restorePlayer && snapshot is not null)
            {
                try
                {
                    await _session.SetEditorPreviewAsync(null, null, false);
                    await _session.SetEditorHoldAsync(false);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            _editor = null;
            _editorSnapshot = null;
            _editorActive = false;
            _editorUpdatingUi = false;
            _editorScrubPreviewSeconds = null;
            _editorScrubActive = false;
            _editorScrubWasPlaying = false;
            _editorMainPreviewSegmentId = null;
            _editorMainTimelinePosition = 0;
            _editorMainInGap = false;
            _editorMainGapPlaying = false;
            _editorMainGapTick = 0;
            if (CropOverlayPopup.IsOpen)
            {
                CropOverlayPopup.IsOpen = false;
            }

            if (EditorClipToolPopup.IsOpen)
            {
                EditorClipToolPopup.IsOpen = false;
            }

            EditorClipToolButton.IsChecked = false;

            EditorTimeline.MainSegments = Array.Empty<EditorTimelineMain>();
            EditorTimeline.Clips = Array.Empty<EditorTimelineClip>();
            EditorTimeline.Layers = Array.Empty<EditorTimelineLayer>();
            EditorTimeline.SelectedLayerId = null;
            EditorTimeline.SelectedMainSegmentId = null;
            EditorTimeline.InPoint = null;
            EditorTimeline.OutPoint = null;
            EditorTimeline.SelectedClipId = null;
            EditorTimeline.Position = 0;
            EditorTimeline.IsPlaying = false;
            EditorTrackHeaders.Children.Clear();
            EditorClipRows.Children.Clear();
            EditorStatusText.Text = "";
            EditorStatusText.Visibility = Visibility.Collapsed;
            EditorSourceText.Text = "";
            EditorSourceHintText.Text = "Local file · unchanged";

            ApplyQueueSidebarLayout();
            ApplyModeChrome();

            UpdateEditorButtonAvailability();
            UpdateTimelineUi();
            UpdateTransportLabels();
            UpdatePlayPauseVisuals();
            UpdateVolumeUi();
            UpdatePlaybackUi();
            UpdateMuteVisuals();
            UpdateDelayUi();
            UpdateTrackLists();
            UpdateNowPlayingText();
            UpdateMediaSurfaces();
            UpdateChaptersUi();
            UpdateLoopMarkers();
            SetupPreviewForCurrentMedia();
            if (!_session.HasMedia)
            {
                RefreshIdleSurface();
            }

            FocusKeyboardSurface();
            return true;
        }
        finally
        {
            _editorClosing = false;
        }
    }

    private async Task RestorePlayerAfterEditorAsync(EditorPlaybackSnapshot snapshot)
    {
        try
        {
            if (!_session.HasMedia || !_session.IsLocalPlayback)
            {
                await _session.SetEditorHoldAsync(false);
                return;
            }

            await _session.SetEditorPreviewAsync(null, null, false);
            await _session.SetEditorHoldAsync(false);

            await _session.SetVolumeAsync(snapshot.Volume);
            if (_session.IsMuted != snapshot.Muted)
            {
                await _session.ToggleMuteAsync();
            }

            await _session.SetSpeedAsync(snapshot.Speed);
            await _session.SetSubDelayAsync(snapshot.SubDelay);
            await _session.SetAudioDelayAsync(snapshot.AudioDelay);

            if (snapshot.SubtitlesOff)
            {
                await _session.TurnSubtitlesOffAsync();
            }
            else if (snapshot.SelectedSid is int sid && _session.SelectedSid != sid && _session.SubtitleTracks.Any(t => t.Id == sid))
            {
                await _session.SelectSubtitleTrackAsync(sid);
            }

            if (snapshot.SelectedAid is int aid && _session.SelectedAid != aid && _session.AudioTracks.Any(t => t.Id == aid))
            {
                await _session.SelectAudioTrackAsync(aid);
            }

            await _session.RestoreLoopAsync(snapshot.LoopA, snapshot.LoopB);

            if (snapshot.FromLoadedItem && !snapshot.WasEnded)
            {
                var duration = _session.Duration;
                var target = duration > 0.05 ? Math.Clamp(snapshot.Position, 0, duration) : Math.Max(0, snapshot.Position);
                await _session.SeekExactAsync(target);
                await _session.SetPausedAsync(!snapshot.WasPlaying);
            }
            else
            {
                await _session.SeekExactAsync(0);
                await _session.SetPausedAsync(true);
            }

            SelectQuality(snapshot.RequestedQuality);

            if (snapshot.SpeechCaptionsActive)
            {
                await _session.RestartSpeechCaptionsAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or MediaResolutionException)
        {
            ShowToast("The player state could not be fully restored.", 6);
        }
    }

    private async Task ConfirmEditorCloseAsync()
    {
        var confirmed = true;
        try
        {
            if (_editorActive && _editor is not null && _editor.HasWork && !_editorCloseConfirmed)
            {
                confirmed = AskExitEditorConfirmation();
            }
        }
        catch (Exception ex)
        {
            ReportUnexpectedError(ex);
            confirmed = false;
        }

        _editorClosePending = false;
        if (!confirmed)
        {
            FocusKeyboardSurface();
            return;
        }

        _editorCloseConfirmed = true;
        // This method can run inside the window's Closing handler (or a dialog shown from it).
        // Calling Close() there re-enters a close that is already in progress and is ignored,
        // so queue the real close for after the current handler returns.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosing && !_shutdownComplete)
            {
                Close();
            }
        }));
    }

    private async Task PrepareEditorForShutdownAsync()
    {
        try
        {
            CancelEditorPreviewDebounce();
            _editorPreviewGeneration++;
            if (_editorActive)
            {
                _editorPreviewLoop = false;
                await _session.SetPreviewLoopAsync(null, null);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        await DisposeEditorLayerPreviewsAsync();
        _editor = null;
        _editorSnapshot = null;
        _editorActive = false;
        _editorProjectFingerprint = "";
        _editorMainPreviewSegmentId = null;
        _editorMainTimelinePosition = 0;
        _editorMainInGap = false;
        _editorMainGapPlaying = false;
        _editorMainGapTick = 0;
    }

    // =====================================================================
    // Editor chrome and UI refresh
    // =====================================================================

    private void ApplyEditorChrome()
    {
        TopBar.Visibility = Visibility.Collapsed;
        HeadersRow.Visibility = Visibility.Collapsed;
        StatusStrip.Visibility = Visibility.Collapsed;
        TransportBar.Visibility = Visibility.Collapsed;
        EditorTopBar.Visibility = Visibility.Visible;
        EditorTimelineBar.Visibility = Visibility.Visible;
        EditorSidePanel.Visibility = Visibility.Visible;
        ApplyEditorLayout();
        WindowFrame.BorderThickness = new Thickness(1);
        ToastBar.Visibility = _toastTimer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;

        UpdateQueueSidebar();
        UpdateFullscreenChromeConstraint();
        UpdateMediaSurfaces();

        var _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_editorActive)
            {
                UpdateCropOverlay();
                if (_editor is not null)
                {
                    EditorTimeline.NotifyViewportChanged();
                    EditorTimeline.ZoomToFit();
                }
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RefreshEditorUi()
    {
        if (!_editorActive || _editor is null)
        {
            return;
        }

        _editorUpdatingUi = true;
        try
        {
            var doc = _editor;
            var notice = doc.ConsumeNotice();
            if (!string.IsNullOrWhiteSpace(notice))
            {
                ShowToast(notice);
            }

            RebuildClipList();
            RebuildEditorTrackHeaders();
            UpdateEditorCropUi();
            UpdateEditorTimelineUi();
            UpdateEditorTransportVisuals();
            UpdateEditorButtons();
            UpdateEditorPropertiesUi();
            UpdateCropOverlay();
            UpdateEditorTextOverlay();
        }
        finally
        {
            _editorUpdatingUi = false;
        }
    }

    private void RebuildClipList()
    {
        EditorClipRows.Children.Clear();
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        foreach (var clip in doc.Clips)
        {
            EditorClipRows.Children.Add(BuildClipRow(doc, clip));
        }

        var count = doc.Clips.Count;
        var countText = count == 0 ? "No clips" : count == 1 ? "1 clip" : string.Create(CultureInfo.InvariantCulture, $"{count} clips");
        EditorClipCountText.Text = countText;

        if (doc.SelectedClip is { } selected)
        {
            EditorClipHintText.Text = string.Create(CultureInfo.InvariantCulture, $"Editing Clip {selected.Number} — use Set clip start or Set clip end, or press New clip to make another.");
            EditorClipPropsHintText.Text = string.Create(CultureInfo.InvariantCulture, $"Editing Clip {selected.Number}. Drag its bar to move it, drag its edges to trim it, or use the start and end buttons.");
        }
        else if (count > 0)
        {
            EditorClipHintText.Text = "Click a clip on the timeline to edit it, or press New clip to make another around the playhead.";
            EditorClipPropsHintText.Text = "Click a clip bar to edit it, or press New clip to make another.";
        }
        else
        {
            EditorClipHintText.Text = "Press New clip to make a clip around the playhead.";
            EditorClipPropsHintText.Text = "Press New clip to make a clip around the playhead.";
        }
    }

    private FrameworkElement BuildClipRow(EditorDocument doc, EditorClip clip)
    {
        var selected = doc.SelectedClipId == clip.Id;
        var paper = (Brush)FindResource("PaperBrush");
        var fog = (Brush)FindResource("FogBrush");
        var ash = (Brush)FindResource("AshBrush");
        var signal = (Brush)FindResource("SignalBrush");
        var signalLight = (Brush)FindResource("SignalLightBrush");
        var slate = (Brush)FindResource("SlateBrush");
        var mono = (FontFamily)FindResource("MonoFont");
        var looping = _editorPreviewLoop && selected && doc.RangeStart is not null;

        var row = new Border
        {
            Tag = clip.Id,
            Cursor = Cursors.Hand,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 5),
            Padding = new Thickness(8, 6, 8, 7),
            Background = selected ? (Brush)FindResource("SelectionWashBrush") : Brushes.Transparent,
            BorderBrush = selected ? signal : slate,
            BorderThickness = new Thickness(selected ? 3 : 1, 1, 1, 1),
            ToolTip = string.Create(CultureInfo.InvariantCulture, $"Clip {clip.Number}: {EditorTimeline.FormatTimecode(clip.StartSeconds)} – {EditorTimeline.FormatTimecode(clip.EndSeconds)}. Click to edit, double-click to preview loop.")
        };

        var stack = new StackPanel();

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"Clip {clip.Number}"),
            Foreground = paper,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        Grid.SetColumn(title, 0);
        top.Children.Add(title);
        var length = new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"{clip.Duration:0.00} s"),
            Foreground = fog,
            FontFamily = mono,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(length, 1);
        top.Children.Add(length);
        stack.Children.Add(top);

        stack.Children.Add(new TextBlock
        {
            Text = EditorTimeline.FormatTimecode(clip.StartSeconds) + " – " + EditorTimeline.FormatTimecode(clip.EndSeconds),
            Foreground = fog,
            FontFamily = mono,
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        bottom.Children.Add(new TextBlock
        {
            Text = DescribeCrop(clip.Crop),
            Foreground = ash,
            FontSize = 10.5
        });
        if (looping)
        {
            bottom.Children.Add(new TextBlock
            {
                Text = "Preview loop",
                Foreground = signalLight,
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0)
            });
        }

        stack.Children.Add(bottom);
        row.Child = stack;
        row.MouseLeftButtonDown += EditorClipRow_MouseLeftButtonDown;
        return row;
    }

    private static string DescribeCrop(CropSettings crop)
    {
        if (crop.Aspect == CropAspect.Original)
        {
            return "Original";
        }

        var aspect = crop.Aspect switch
        {
            CropAspect.Widescreen16x9 => "16:9",
            CropAspect.Vertical9x16 => "9:16",
            CropAspect.Square1x1 => "1:1",
            CropAspect.Free => "Free",
            _ => "Original"
        };
        var framing = crop.Framing switch
        {
            CropFraming.BlurFill => "Blur fill",
            CropFraming.BlackBars => "Black bars",
            _ => "Crop"
        };
        return aspect + " · " + framing;
    }

    private void EditorClipRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null || sender is not FrameworkElement { Tag: int clipId })
        {
            return;
        }

        e.Handled = true;
        _ = EditorClipClickedAsync(clipId, e.ClickCount >= 2);
    }

    private void UpdateEditorCropUi()
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        var crop = doc.WorkingCrop;
        EditorCropSection.Visibility = doc.HasVideo ? Visibility.Visible : Visibility.Collapsed;
        if (!doc.HasVideo)
        {
            return;
        }

        SetChip(EditorAspectOriginal, crop.Aspect == CropAspect.Original, EditorMath.AspectChipEnabled(crop.Aspect, crop.Framing, CropAspect.Original), AspectDisabledTip(crop.Framing));
        SetChip(EditorAspect16x9, crop.Aspect == CropAspect.Widescreen16x9, EditorMath.AspectChipEnabled(crop.Aspect, crop.Framing, CropAspect.Widescreen16x9), AspectDisabledTip(crop.Framing));
        SetChip(EditorAspect9x16, crop.Aspect == CropAspect.Vertical9x16, EditorMath.AspectChipEnabled(crop.Aspect, crop.Framing, CropAspect.Vertical9x16), AspectDisabledTip(crop.Framing));
        SetChip(EditorAspect1x1, crop.Aspect == CropAspect.Square1x1, EditorMath.AspectChipEnabled(crop.Aspect, crop.Framing, CropAspect.Square1x1), AspectDisabledTip(crop.Framing));
        SetChip(EditorAspectFree, crop.Aspect == CropAspect.Free, EditorMath.AspectChipEnabled(crop.Aspect, crop.Framing, CropAspect.Free), AspectDisabledTip(crop.Framing));

        const string framingTip = "Choose 16:9, 9:16 or 1:1 for blur fill or black bars";
        SetChip(EditorFramingCrop, crop.Framing == CropFraming.Crop, EditorMath.FramingChipEnabled(crop.Aspect, crop.Framing, CropFraming.Crop), framingTip);
        SetChip(EditorFramingBlur, crop.Framing == CropFraming.BlurFill, EditorMath.FramingChipEnabled(crop.Aspect, crop.Framing, CropFraming.BlurFill), framingTip);
        SetChip(EditorFramingBlack, crop.Framing == CropFraming.BlackBars, EditorMath.FramingChipEnabled(crop.Aspect, crop.Framing, CropFraming.BlackBars), framingTip);

        var showSwitch = crop.Framing == CropFraming.Crop && crop.Aspect != CropAspect.Original;
        EditorCropViewSwitch.Visibility = showSwitch ? Visibility.Visible : Visibility.Collapsed;
        EditorAdjustButton.IsChecked = !doc.IsCropPreview;
        EditorPreviewViewButton.IsChecked = doc.IsCropPreview;

        if (crop.Framing == CropFraming.Crop)
        {
            EditorBoxText.Text = crop.Aspect == CropAspect.Original
                ? string.Create(CultureInfo.InvariantCulture, $"Full frame {crop.Box.Width} × {crop.Box.Height}")
                : string.Create(CultureInfo.InvariantCulture, $"Crop {crop.Box.Width} × {crop.Box.Height} at {crop.Box.X}, {crop.Box.Y}");
        }
        else
        {
            var canvas = EditorMath.ComputeCanvasOutput(doc.SourceWidth, doc.SourceHeight, crop, null);
            var name = crop.Framing == CropFraming.BlurFill ? "blur fill" : "black bars";
            EditorBoxText.Text = string.Create(CultureInfo.InvariantCulture, $"Canvas {canvas.Width} × {canvas.Height} · {name}");
        }

        EditorCropHintText.Text = crop.Framing != CropFraming.Crop
            ? "Blur fill and black bars use the whole frame. Choose Crop to drag a crop box."
            : crop.Aspect == CropAspect.Original
                ? "Choose 16:9, 9:16, 1:1 or Free to crop this video."
                : "Drag the box on the video. Adjust box edits it; Preview shows the result.";

        CropOverlayControl.Crop = crop;
        CropOverlayControl.SourceWidth = doc.SourceWidth;
        CropOverlayControl.SourceHeight = doc.SourceHeight;
    }

    private static string AspectDisabledTip(CropFraming framing) =>
        framing != CropFraming.Crop ? "Choose Crop to use Original or Free" : "";

    private void SetChip(ToggleButton chip, bool isChecked, bool enabled, string disabledTip)
    {
        chip.IsChecked = isChecked;
        chip.IsEnabled = enabled;
        if (enabled)
        {
            chip.ToolTip = _chipTooltips.TryGetValue(chip, out var original) ? original : null;
        }
        else
        {
            chip.ToolTip = disabledTip;
        }
    }

    private void UpdateEditorTimelineUi()
    {
        var doc = _editor;
        if (doc is null || EditorTimeline is null)
        {
            return;
        }

        var duration = doc.Duration;
        EditorTimeline.Duration = duration;
        EditorTimeline.Chapters = _session.Chapters;
        EditorTimeline.MainSegments = doc.MainSegments.Select(s => new EditorTimelineMain(s.Id, s.Number, s.StartSeconds, s.EndSeconds)).ToList();
        EditorTimeline.Clips = doc.Clips.Select(c => new EditorTimelineClip(c.Id, c.Number, c.StartSeconds, c.EndSeconds)).ToList();
        EditorTimeline.Layers = doc.Layers.Select(l => new EditorTimelineLayer(l.Id, l.StartSeconds, l.EndSeconds, l.Kind, l.Name, l.Muted, l.Hidden, l.Kind == LayerKind.Text || !string.IsNullOrWhiteSpace(l.SourcePath))).ToList();
        EditorTimeline.SelectedMainSegmentId = doc.SelectedMainSegmentId;
        EditorTimeline.SelectedClipId = doc.SelectedClipId;
        EditorTimeline.SelectedLayerId = doc.SelectedLayerId;
        EditorTimeline.InPoint = doc.InPoint;
        EditorTimeline.OutPoint = doc.OutPoint;

        var active = _session.HasMedia && !_session.IsLoadingMedia;
        var pos = active ? Math.Clamp(EditorMainTimelineSeconds(), 0, duration > 0 ? duration : 0) : 0;
        var playing = (!_session.IsPaused && !_session.IsEnded) || (_editorMainInGap && _editorMainGapPlaying);
        EditorTimeline.Position = pos;
        EditorTimeline.IsPlaying = active && playing;
        EditorTimeline.IsEnabled = active;
        EditorTimeline.Opacity = active ? 1.0 : 0.55;
        if (!EditorTimeline.IsScrubbing)
        {
            EditorTimeText.Text = EditorTimeline.FormatTimecode(pos);
        }

        EditorDurationText.Text = EditorTimeline.FormatTimecode(duration);
        UpdateEditorSplitAvailability();
    }

    private void UpdateEditorSplitAvailability()
    {
        var doc = _editor;
        if (doc is null || EditorSplitButton is null)
        {
            return;
        }

        // Splitting works while the playhead is inside the selected clip or main-video part, a frame from each edge.
        var mediaOk = _session.HasMedia && !_session.IsLoadingMedia;
        var selectedClip = doc.SelectedClip;
        var selectedMain = doc.SelectedMainSegment;
        var selectedStart = selectedClip?.StartSeconds ?? selectedMain?.StartSeconds;
        var selectedEnd = selectedClip?.EndSeconds ?? selectedMain?.EndSeconds;
        var playhead = _editorScrubPreviewSeconds ?? EditorTimeline.Position;
        var inside = selectedStart is double start && selectedEnd is double end &&
                     playhead - start >= doc.MinClipLength - 1e-9 &&
                     end - playhead >= doc.MinClipLength - 1e-9;
        var canSplit = mediaOk && inside;
        var splitTip = mediaOk && selectedStart is null
            ? "Select a clip or the main video, then split it at the playhead (S)"
            : canSplit
                ? (selectedMain is not null ? "Split the main video at the playhead (S)" : "Split the selected clip at the playhead (S)")
                : "Move the playhead inside the selected clip or main video to split it (S)";
        foreach (var button in new[] { EditorSplitButton, EditorClipToolSplitButton })
        {
            button.IsEnabled = canSplit;
            button.ToolTip = splitTip;
        }
    }

    private void UpdateEditorTransportVisuals()
    {
        if (EditorPlayIcon is null)
        {
            return;
        }

        var active = _session.HasMedia && !_session.IsLoadingMedia;
        var atEnd = active && EditorAtEnd();
        var transportPlaying = (!_session.IsPaused && !_session.IsEnded) || (_editorMainInGap && _editorMainGapPlaying);
        var playing = active && transportPlaying && !atEnd;
        EditorPlayIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        EditorPauseIcon.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        EditorPlayPauseButton.IsEnabled = active;
        EditorPlayPauseButton.ToolTip = atEnd ? "Replay from the start (Space)" : playing ? "Pause (Space)" : "Play (Space)";
        UpdateEditorVolumeUi();
    }

    private void UpdateEditorButtons()
    {
        var doc = _editor;
        if (doc is null || EditorSetInButton is null)
        {
            return;
        }

        var mediaOk = _session.HasMedia && !_session.IsLoadingMedia;
        var selectedClip = doc.SelectedClip;
        var selectedMain = doc.SelectedMainSegment;
        var selectedLayer = doc.SelectedLayer;

        var canUndo = mediaOk && doc.CanUndo;
        EditorUndoButton.IsEnabled = canUndo;
        EditorUndoButton.ToolTip = canUndo
            ? string.Create(CultureInfo.InvariantCulture, $"Undo the last change (Ctrl+Z) — {doc.UndoCount} step{(doc.UndoCount == 1 ? "" : "s")} saved")
            : "Nothing to undo";
        var canRedo = mediaOk && doc.CanRedo;
        EditorRedoButton.IsEnabled = canRedo;
        EditorRedoButton.ToolTip = canRedo
            ? string.Create(CultureInfo.InvariantCulture, $"Redo the last undone change (Ctrl+Y or Ctrl+Shift+Z) — {doc.RedoCount} step{(doc.RedoCount == 1 ? "" : "s")} ready")
            : "Nothing to redo";

        if (EditorDeselectButton is not null)
        {
            EditorDeselectButton.Visibility = doc.HasSelection ? Visibility.Visible : Visibility.Collapsed;
        }

        var newClipSide = Math.Clamp(_settings.EditorNewClipSeconds, 1, 120);
        EditorClipToolNewButton.IsEnabled = mediaOk;
        EditorClipToolNewButton.ToolTip = string.Create(CultureInfo.InvariantCulture, $"New clip: create a clip starting {newClipSide} s before the playhead and ending {newClipSide} s after it (N)");

        EditorSaveVideoButton.IsEnabled = mediaOk;
        EditorSaveVideoButton.ToolTip = mediaOk
            ? "Save video — store the main video edits, clips and layers in the Spektor cache for this video (the video file itself is not changed)"
            : "Load a video first";

        var canDeleteClip = mediaOk && selectedClip is not null;
        EditorClipToolDeleteButton.IsEnabled = canDeleteClip;
        var canDeleteAny = mediaOk && (selectedClip is not null || selectedLayer is not null || selectedMain is not null);
        EditorDeleteClipButton.IsEnabled = canDeleteAny;
        EditorDeleteClipButton.ToolTip = selectedClip is not null
            ? "Delete the selected clip (Delete)"
            : selectedLayer is not null
                ? string.Create(CultureInfo.InvariantCulture, $"Delete the selected layer \"{selectedLayer.Name}\" (Delete)")
                : selectedMain is not null
                    ? "Delete the selected main video part (Delete)"
                    : "Delete the selected clip, main video part or layer (Delete)";

        var canPreview = mediaOk && (selectedClip is not null || selectedMain is not null);
        EditorTransportPreviewButton.IsEnabled = canPreview;
        EditorClipToolPreviewButton.IsEnabled = canPreview;
        EditorTransportPreviewButton.IsChecked = _editorPreviewLoop;
        var previewTip = _editorPreviewLoop
            ? "Stop the preview loop (P)"
            : canPreview
                ? "Loop the selected clip or main video part (P)"
                : "Select a clip or the main video first.";
        EditorClipToolPreviewButton.ToolTip = previewTip;
        EditorTransportPreviewButton.ToolTip = previewTip;

        var canCopy = mediaOk && (selectedClip is not null || selectedLayer is not null);
        var copyTip = selectedLayer is not null
            ? string.Create(CultureInfo.InvariantCulture, $"Copy the selected layer \"{selectedLayer.Name}\" (Ctrl+C)")
            : selectedClip is not null
                ? "Copy the selected clip (Ctrl+C)"
                : selectedMain is not null
                    ? "Select a clip or layer to copy it"
                    : "Select a clip or layer first to copy it";
        foreach (var button in new[] { EditorCopyClipButton, EditorClipToolCopyButton })
        {
            button.IsEnabled = canCopy;
            button.ToolTip = copyTip;
        }

        var canPaste = mediaOk && (doc.Clipboard is not null || doc.ClipboardLayer is not null);
        var pasteTip = canPaste
            ? doc.ClipboardLayer is not null ? "Paste the copied layer at the playhead (Ctrl+V)" : "Paste the copied clip at the playhead (Ctrl+V)"
            : "Copy a clip or layer first";
        foreach (var button in new[] { EditorPasteClipButton, EditorClipToolPasteButton })
        {
            button.IsEnabled = canPaste;
            button.ToolTip = pasteTip;
        }

        // Set clip start/end belong to a selected clip only. Create clips with the clip tool first.
        var canSetClipMark = mediaOk && selectedClip is not null;
        var markTip = mediaOk && selectedClip is null
            ? "Select a clip first — use the clip tool to make one."
            : string.Create(CultureInfo.InvariantCulture, $"Set Clip {selectedClip?.Number} start at the playhead (I)");
        EditorSetInButton.IsEnabled = canSetClipMark;
        EditorSetInButton.ToolTip = markTip;
        EditorSetOutButton.IsEnabled = canSetClipMark;
        EditorSetOutButton.ToolTip = mediaOk && selectedClip is null
            ? "Select a clip first — use the clip tool to make one."
            : string.Create(CultureInfo.InvariantCulture, $"Set Clip {selectedClip?.Number} end at the playhead (O)");
        EditorPlayPauseButton.IsEnabled = mediaOk;
        EditorMuteButton.IsEnabled = mediaOk || _session.HasMedia;
        EditorVolumeSlider.IsEnabled = mediaOk || _session.HasMedia;
        EditorMasterMuteButton.IsEnabled = EditorMuteButton.IsEnabled;
        EditorMasterVolumeSlider.IsEnabled = EditorVolumeSlider.IsEnabled;

        var canVideoLayer = mediaOk && doc.HasVideo;
        EditorAddVideoLayerButton.IsEnabled = canVideoLayer;
        EditorAddVideoLayerButton.ToolTip = canVideoLayer
            ? "Add video layer — an empty picture-in-picture layer at the playhead. Add media with +, right-click, or drop a file on it."
            : "Video layers need a video source";
        EditorAddTextLayerButton.IsEnabled = canVideoLayer;
        EditorAddTextLayerButton.ToolTip = canVideoLayer
            ? "Add text layer — a text object over the video at the playhead"
            : "Text layers need a video source";
        EditorAddAudioLayerButton.IsEnabled = mediaOk;
        EditorAddAudioLayerButton.ToolTip = mediaOk
            ? "Add audio layer — an empty sound layer at the playhead. Add media with +, right-click, or drop a file on it."
            : "Load a video first";
        EditorRemoveLayerButton.IsEnabled = mediaOk && selectedLayer is not null;
        EditorRemoveLayerButton.ToolTip = selectedLayer is null
            ? "Select a layer on the timeline to remove it"
            : string.Create(CultureInfo.InvariantCulture, $"Remove the selected layer \"{selectedLayer.Name}\" (Delete)");

        var hasLayers = doc.Layers.Any(l => ClipLayerComposer.IsEffective(l, doc.HasVideo));
        var canExportClip = mediaOk && (selectedClip is not null || selectedMain is not null);
        EditorExportClipButton.IsEnabled = canExportClip;
        EditorExportClipButton.ToolTip = canExportClip
            ? hasLayers
                ? "Export clip… — layers that overlap this selection are composited into a new file"
                : "Export clip… — choose file type, resolution, codec, quality and audio"
            : "Select a clip or the main video first.";
        var exportAllCount = doc.BuildAllExportItems().Count;
        var canExportAll = mediaOk && exportAllCount > 0;
        EditorExportAllButton.IsEnabled = canExportAll;
        EditorExportAllButton.ToolTip = canExportAll
            ? string.Create(CultureInfo.InvariantCulture, $"Export all ({exportAllCount}) — main-video parts you edited and every clip. Layers that overlap are composited into each one.")
            : "Make a clip or edit the main video first.";
    }

    private void UpdateCropOverlay()
    {
        if (CropOverlayPopup is null || CropOverlayControl is null)
        {
            return;
        }

        var doc = _editor;
        var show = _editorActive &&
                   doc is not null &&
                   doc.HasVideo &&
                   _session.HasMedia &&
                   !_session.IsLoadingMedia &&
                   !_session.IsEnded &&
                   IsActive &&
                   !_isMini &&
                   !_isFullscreen &&
                   !_cheatSheetOpen &&
                   doc.WorkingCrop.Framing == CropFraming.Crop &&
                   doc.WorkingCrop.Aspect != CropAspect.Original &&
                   !doc.IsCropPreview;

        if (!show)
        {
            if (CropOverlayPopup.IsOpen)
            {
                CropOverlayPopup.IsOpen = false;
            }

            return;
        }

        var viewportWidth = ViewportContainer.ActualWidth;
        var viewportHeight = ViewportContainer.ActualHeight;
        if (viewportWidth < 40 || viewportHeight < 40)
        {
            if (CropOverlayPopup.IsOpen)
            {
                CropOverlayPopup.IsOpen = false;
            }

            return;
        }

        var sourceWidth = doc!.SourceWidth;
        var sourceHeight = doc.SourceHeight;
        var scale = Math.Min(viewportWidth / sourceWidth, viewportHeight / sourceHeight);
        var displayWidth = Math.Max(2, sourceWidth * scale);
        var displayHeight = Math.Max(2, sourceHeight * scale);

        CropOverlayControl.Width = displayWidth;
        CropOverlayControl.Height = displayHeight;
        CropOverlayControl.SourceWidth = sourceWidth;
        CropOverlayControl.SourceHeight = sourceHeight;
        CropOverlayControl.Crop = doc.WorkingCrop;

        CropOverlayPopup.PlacementTarget = ViewportContainer;
        CropOverlayPopup.Placement = PlacementMode.Relative;
        CropOverlayPopup.HorizontalOffset = (viewportWidth - displayWidth) / 2.0;
        CropOverlayPopup.VerticalOffset = (viewportHeight - displayHeight) / 2.0;
        if (!CropOverlayPopup.IsOpen)
        {
            CropOverlayPopup.IsOpen = true;
        }
    }

    // =====================================================================
    // Preview filter and loop
    // =====================================================================

    private void CancelEditorPreviewDebounce()
    {
        var cts = _editorPreviewDebounceCts;
        _editorPreviewDebounceCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    private void ScheduleEditorPreviewRefresh(bool immediate = false)
    {
        if (!_editorActive || _editor is null)
        {
            return;
        }

        CancelEditorPreviewDebounce();
        if (immediate)
        {
            _ = ApplyEditorPreviewNowAsync();
            return;
        }

        var cts = new CancellationTokenSource();
        _editorPreviewDebounceCts = cts;
        _ = DebouncedEditorPreviewAsync(cts);
    }

    private async Task DebouncedEditorPreviewAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(120, cts.Token);
            if (cts.IsCancellationRequested || !_editorActive)
            {
                return;
            }

            await ApplyEditorPreviewNowAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ApplyEditorPreviewNowAsync()
    {
        if (!_editorActive || _editor is null)
        {
            return;
        }

        var doc = _editor;
        var generation = ++_editorPreviewGeneration;
        string? videoCrop = null;
        string? videoFilter = null;
        var software = false;

        var mediaOk = _session.HasMedia && !_session.IsLoadingMedia;
        var crop = doc.WorkingCrop;
        var live = mediaOk && doc.HasVideo &&
                   (crop.Framing != CropFraming.Crop || (doc.IsCropPreview && crop.Aspect != CropAspect.Original));
        if (live)
        {
            if (crop.Framing == CropFraming.Crop)
            {
                videoCrop = EditorMath.BuildMpvVideoCrop(crop, doc.SourceWidth, doc.SourceHeight);
            }
            else
            {
                videoFilter = EditorMath.BuildPreviewVf(crop, doc.SourceWidth, doc.SourceHeight);
            }

            software = videoCrop is not null || videoFilter is not null;
        }

        try
        {
            await _session.SetEditorPreviewAsync(videoCrop, videoFilter, software);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
            if (generation == _editorPreviewGeneration)
            {
                ShowToast("Live preview could not start. Export still works.", 5);
            }
        }
    }

    private EditorMainSegment? ActiveMainPreviewSegment()
    {
        var doc = _editor;
        if (doc is null || _editorMainPreviewSegmentId is not int id)
        {
            return null;
        }

        return doc.MainSegments.FirstOrDefault(s => s.Id == id);
    }

    private bool EditorClipLoopSourceMode() => _editorPreviewLoop && _editor?.SelectedClip is not null;

    /// <summary>The playhead time in the edited timeline. The main-track parts define the order and source content.</summary>
    private double EditorMainTimelineSeconds()
    {
        var doc = _editor;
        if (doc is null)
        {
            return _session.Position;
        }

        if (_editorScrubPreviewSeconds is { } scrub)
        {
            return Math.Clamp(scrub, 0, doc.Duration);
        }

        if (!doc.HasMainEdits || EditorClipLoopSourceMode())
        {
            return Math.Clamp(_session.Position, 0, doc.Duration);
        }

        if (_editorMainInGap)
        {
            return Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
        }

        if (ActiveMainPreviewSegment() is { } segment)
        {
            var pos = Math.Clamp(segment.StartSeconds + (_session.Position - segment.SourceStartSeconds), segment.StartSeconds, segment.EndSeconds);
            _editorMainTimelinePosition = pos;
            return pos;
        }

        return Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
    }

    /// <summary>True when the editor transport is playing, including a black gap driven by its own clock.</summary>
    private bool EditorMainTransportPlaying()
    {
        if (_editorScrubActive || _editorScrubPreviewSeconds is not null)
        {
            return false;
        }

        var mainPlayback = _editor is { HasMainEdits: true } && !EditorClipLoopSourceMode();
        if (mainPlayback && _editorMainInGap)
        {
            return _editorMainGapPlaying;
        }

        return _session.HasMedia && !_session.IsLoadingMedia && !_session.IsPaused && !_session.IsEnded;
    }

    /// <summary>Maps a source second to the edited timeline through the active or matching main-video part.</summary>
    private double EditorMainTimelineFromSource(double sourceSeconds)
    {
        var doc = _editor;
        if (doc is null)
        {
            return sourceSeconds;
        }

        var source = Math.Clamp(double.IsFinite(sourceSeconds) ? sourceSeconds : 0, 0, doc.Duration);
        if (!doc.HasMainEdits || EditorClipLoopSourceMode())
        {
            return source;
        }

        if (_editorMainInGap)
        {
            return Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
        }

        var active = ActiveMainPreviewSegment();
        var segment = active is not null && source >= active.SourceStartSeconds - 0.05 && source <= active.SourceEndSeconds + 0.05
            ? active
            : doc.MainSegmentAtSource(source, _editorMainPreviewSegmentId);
        if (segment is not null)
        {
            _editorMainPreviewSegmentId = segment.Id;
            var pos = Math.Clamp(segment.StartSeconds + (source - segment.SourceStartSeconds), segment.StartSeconds, segment.EndSeconds);
            _editorMainTimelinePosition = pos;
            return pos;
        }

        return Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
    }

    /// <summary>True when playback has reached the end of the edited main track (or the source end).</summary>
    private bool EditorAtEnd()
    {
        if (_session.IsEnded)
        {
            return true;
        }

        var doc = _editor;
        if (doc is null || !doc.HasMainEdits || EditorClipLoopSourceMode())
        {
            return false;
        }

        var ordered = doc.OrderedMainSegments();
        if (ordered.Count == 0)
        {
            return true;
        }

        return EditorMainTimelineSeconds() >= doc.Duration - 0.05;
    }

    /// <summary>
    /// Seeks the preview to an edited-timeline time. Gaps keep the playhead on the gap and show black;
    /// the end holds the last part's frame, or black after a trailing gap.
    /// </summary>
    private async Task SeekEditorTimelineAsync(double timelineSeconds, bool keepPreviewLoop = false)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        var target = Math.Clamp(double.IsFinite(timelineSeconds) ? timelineSeconds : 0, 0, doc.Duration);
        _editorMainTimelinePosition = target;
        if (!keepPreviewLoop && _editorPreviewLoop && doc.HasMainEdits && doc.SourceTimeAtTimeline(target) is null)
        {
            // A gap has no source for the preview loop: leave the loop so the gap shows black and moves in real time.
            _editorPreviewLoop = false;
            try
            {
                await _session.SetPreviewLoopAsync(null, null);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }

            RefreshEditorUi();
        }

        if (!doc.HasMainEdits || EditorClipLoopSourceMode())
        {
            var wasGap = _editorMainInGap;
            ClearEditorMainGap();
            _editorMainPreviewSegmentId = null;
            if (wasGap)
            {
                UpdateMediaSurfaces();
            }

            await _session.SeekExactAsync(target);
            return;
        }

        var wasPlaying = EditorMainTransportPlaying();
        var ordered = doc.OrderedMainSegments();
        if (ordered.Count == 0)
        {
            _editorMainPreviewSegmentId = null;
            await EnterEditorMainGapAsync(doc, target, wasPlaying: false);
            return;
        }

        if (target >= doc.Duration - 1e-4)
        {
            var last = ordered[^1];
            if (last.EndSeconds >= doc.Duration - 0.05)
            {
                var wasGap = _editorMainInGap;
                ClearEditorMainGap();
                _editorMainPreviewSegmentId = last.Id;
                _editorMainTimelinePosition = last.EndSeconds;
                if (!_session.IsPaused)
                {
                    await _session.SetPausedAsync(true);
                }

                var hold = Math.Max(last.SourceStartSeconds, last.SourceEndSeconds - 0.02);
                await _session.SeekExactAsync(hold);
                if (!_session.IsPaused)
                {
                    await _session.SetPausedAsync(true);
                }

                if (wasGap)
                {
                    UpdateMediaSurfaces();
                }

                return;
            }

            await EnterEditorMainGapAsync(doc, doc.Duration, wasPlaying: false);
            return;
        }

        var hit = doc.MainSegmentAtTimeline(target);
        if (hit is not null)
        {
            var wasGap = _editorMainInGap;
            var source = Math.Clamp(hit.SourceStartSeconds + (target - hit.StartSeconds), hit.SourceStartSeconds, hit.SourceEndSeconds);
            ClearEditorMainGap();
            _editorMainPreviewSegmentId = hit.Id;
            _editorMainTimelinePosition = target;
            await _session.SeekExactAsync(source);
            if (wasGap)
            {
                UpdateMediaSurfaces();
            }

            if (wasPlaying && _session.IsPaused)
            {
                await _session.SetPausedAsync(false);
            }

            return;
        }

        await EnterEditorMainGapAsync(doc, target, wasPlaying);
    }

    private void ClearEditorMainGap()
    {
        _editorMainInGap = false;
        _editorMainGapPlaying = false;
        _editorMainGapTick = 0;
    }

    /// <summary>Shows black for a gap, pauses the hidden source, and optionally keeps the gap clock playing.</summary>
    private async Task EnterEditorMainGapAsync(EditorDocument doc, double timelinePosition, bool wasPlaying)
    {
        var gap = doc.MainGapAtTimeline(timelinePosition);
        var position = Math.Clamp(timelinePosition, gap?.StartSeconds ?? 0, gap?.EndSeconds ?? doc.Duration);
        _editorMainTimelinePosition = position;
        _editorMainInGap = true;
        _editorMainGapPlaying = wasPlaying && !_editorScrubActive && _editorScrubPreviewSeconds is null;
        _editorMainGapTick = Environment.TickCount64;
        UpdateMediaSurfaces();

        if (_session.IsEnded)
        {
            // Clear the held-end state without showing a frame: the gap stays black.
            await _session.SeekExactAsync(GapParkSourceSeconds(doc, position));
        }

        if (!_session.IsPaused)
        {
            await _session.SetPausedAsync(true);
        }
    }

    private static double GapParkSourceSeconds(EditorDocument doc, double timelineSeconds)
    {
        var ordered = doc.OrderedMainSegments();
        if (ordered.Count == 0)
        {
            return 0;
        }

        var previous = ordered.LastOrDefault(s => s.EndSeconds <= timelineSeconds + 1e-6);
        if (previous is not null)
        {
            return Math.Clamp(previous.SourceEndSeconds - 0.02, previous.SourceStartSeconds, previous.SourceEndSeconds);
        }

        var next = ordered.FirstOrDefault(s => s.StartSeconds >= timelineSeconds - 1e-6);
        return next is not null ? next.SourceStartSeconds : 0;
    }

    /// <summary>Moves the preview across main-track parts and gaps while playing, and stops at the edited end.</summary>
    private async Task SyncEditorMainPlaybackAsync()
    {
        var doc = _editor;
        if (doc is null || !_editorActive || _editorClosing || _editorPreviewLoop || _editorScrubActive ||
            _editorScrubPreviewSeconds is not null || !_session.HasMedia || _session.IsLoadingMedia || _editorMainSyncBusy)
        {
            return;
        }

        if (!doc.HasMainEdits || EditorClipLoopSourceMode())
        {
            return;
        }

        if (!_editorMainInGap && (_session.IsPaused || _session.IsEnded))
        {
            return;
        }

        _editorMainSyncBusy = true;
        try
        {
            if (_editorMainInGap)
            {
                await AdvanceEditorMainGapAsync(doc);
                return;
            }

            var active = ActiveMainPreviewSegment();
            var source = await _session.GetExactPositionAsync();
            if (active is null || source < active.SourceStartSeconds - 0.25 || source > active.SourceEndSeconds + 0.25)
            {
                if (doc.MainSegments.Count == 0)
                {
                    await EnterEditorMainGapAsync(doc, EditorMainTimelineSeconds(), wasPlaying: false);
                    return;
                }

                await SeekEditorTimelineAsync(EditorMainTimelineSeconds());
                return;
            }

            var ahead = Math.Min(MainPlaybackCutAheadSeconds, Math.Max(0, active.Duration * 0.5));
            if (source < active.SourceEndSeconds - ahead)
            {
                return;
            }

            var next = doc.NextMainSegmentAfter(active);
            if (next is not null && next.StartSeconds <= active.EndSeconds + 0.05)
            {
                _editorMainPreviewSegmentId = next.Id;
                _editorMainTimelinePosition = next.StartSeconds;
                await _session.SeekExactAsync(next.SourceStartSeconds + 0.002);
                return;
            }

            if (active.EndSeconds >= doc.Duration - 0.05)
            {
                // The edited main track ends here: hold the last frame and pause.
                _editorMainPreviewSegmentId = active.Id;
                _editorMainTimelinePosition = active.EndSeconds;
                var hold = Math.Max(active.SourceStartSeconds, active.SourceEndSeconds - 0.02);
                await _session.SeekExactAsync(hold);
                await _session.SetPausedAsync(true);
                UpdateEditorTimelineUi();
                UpdateEditorTransportVisuals();
                UpdateEditorButtons();
                return;
            }

            // A gap follows this part: keep the transport playing, pause the hidden source and show black.
            _editorMainPreviewSegmentId = active.Id;
            _editorMainTimelinePosition = active.EndSeconds;
            _editorMainInGap = true;
            _editorMainGapPlaying = true;
            _editorMainGapTick = Environment.TickCount64;
            UpdateMediaSurfaces();
            await _session.SetPausedAsync(true);
            UpdateEditorTimelineUi();
            UpdateEditorTransportVisuals();
            UpdateEditorButtons();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
        finally
        {
            _editorMainSyncBusy = false;
        }
    }

    /// <summary>Advances black gap time while the transport is playing and starts the next part when reached.</summary>
    private async Task AdvanceEditorMainGapAsync(EditorDocument doc)
    {
        if (!_editorMainGapPlaying || !_session.IsPaused)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (_editorMainGapTick <= 0)
        {
            _editorMainGapTick = now;
        }
        else
        {
            var elapsed = (now - _editorMainGapTick) / 1000.0;
            if (elapsed > 0)
            {
                _editorMainGapTick = now;
                var speed = double.IsFinite(_session.Speed) && _session.Speed > 0 ? Math.Clamp(_session.Speed, 0.25, 4.0) : 1.0;
                _editorMainTimelinePosition = Math.Clamp(_editorMainTimelinePosition + elapsed * speed, 0, doc.Duration);
            }
        }

        var position = Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
        if (position >= doc.Duration - 1e-4)
        {
            _editorMainTimelinePosition = doc.Duration;
            _editorMainGapPlaying = false;
            UpdateEditorTimelineUi();
            UpdateEditorTransportVisuals();
            UpdateEditorButtons();
            return;
        }

        var hit = doc.MainSegmentAtTimeline(position);
        if (hit is null)
        {
            UpdateEditorTimelineUi();
            return;
        }

        // The gap clock reached the next part: start it at the matching source position.
        var source = Math.Clamp(hit.SourceStartSeconds + (position - hit.StartSeconds), hit.SourceStartSeconds, hit.SourceEndSeconds);
        ClearEditorMainGap();
        _editorMainPreviewSegmentId = hit.Id;
        _editorMainTimelinePosition = Math.Clamp(position, hit.StartSeconds, hit.EndSeconds);
        await _session.SeekExactAsync(Math.Min(hit.SourceEndSeconds, source + 0.002));
        UpdateMediaSurfaces();
        await _session.SetPausedAsync(false);
        UpdateEditorTimelineUi();
        UpdateEditorTransportVisuals();
        UpdateEditorButtons();
    }

    /// <summary>Realigns the preview after a main-track edit, undo or redo.</summary>
    private async Task SyncEditorMainPreviewAfterEditAsync()
    {
        var doc = _editor;
        if (doc is null || !_editorActive || _editorClosing || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        var mainPlayback = doc.HasMainEdits && !EditorClipLoopSourceMode();
        if (!mainPlayback)
        {
            if (!doc.HasMainEdits)
            {
                _editorMainPreviewSegmentId = null;
                if (_editorMainInGap)
                {
                    // The full source is back: keep the playhead time and show the matching source frame.
                    var restorePosition = Math.Clamp(_editorMainTimelinePosition, 0, doc.Duration);
                    ClearEditorMainGap();
                    UpdateMediaSurfaces();
                    try
                    {
                        await SeekEditorTimelineAsync(restorePosition);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                    {
                    }
                }
            }

            return;
        }

        if (doc.MainSegments.Count == 0)
        {
            _editorMainPreviewSegmentId = null;
        }
        else if (!_editorMainInGap)
        {
            var active = ActiveMainPreviewSegment();
            var source = _session.Position;
            var aligned = active is not null && source >= active.SourceStartSeconds - 0.05 && source <= active.SourceEndSeconds + 0.05;
            if (aligned && !(_session.IsEnded && active!.SourceEndSeconds < doc.Duration - 0.05))
            {
                return;
            }
        }

        try
        {
            await SeekEditorTimelineAsync(EditorMainTimelineSeconds());
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private (double Start, double End)? EditorPreviewLoopSourceBounds()
    {
        var doc = _editor;
        if (doc is null)
        {
            return null;
        }

        if (doc.SelectedClip is { } clip)
        {
            return clip.Duration >= doc.MinClipLength - 1e-6 ? (clip.StartSeconds, clip.EndSeconds) : null;
        }

        if (doc.SelectedMainSegment is { } main)
        {
            return main.Duration >= doc.MinClipLength - 1e-6 ? (main.SourceStartSeconds, main.SourceEndSeconds) : null;
        }

        return null;
    }

    private (double Start, double End)? EditorLoopRange()
    {
        var doc = _editor;
        if (doc is null || doc.RangeStart is not double start || doc.RangeEnd is not double end)
        {
            return null;
        }

        if (!(end > start) || end - start < doc.MinClipLength - 1e-6)
        {
            return null;
        }

        return (start, end);
    }

    private async Task ToggleEditorPreviewLoopAsync()
    {
        if (_editor is null)
        {
            return;
        }

        if (_editorPreviewLoop)
        {
            await StopEditorPreviewLoopAsync();
        }
        else
        {
            await StartEditorPreviewLoopAsync();
        }

        FocusKeyboardSurface();
    }

    private async Task StartEditorPreviewLoopAsync()
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        var range = EditorLoopRange();
        if (range is null)
        {
            RefreshEditorUi();
            return;
        }

        var bounds = EditorPreviewLoopSourceBounds();
        if (bounds is null)
        {
            RefreshEditorUi();
            return;
        }

        await EnterEditorPreviewViewIfNeededAsync();
        _editorPreviewLoop = true;
        try
        {
            await _session.SetPreviewLoopAsync(bounds.Value.Start, bounds.Value.End);
            await SeekEditorTimelineAsync(range.Value.Start, keepPreviewLoop: true);
            await _session.SetPausedAsync(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        RefreshEditorUi();
        UpdateEditorTimelineUi();
    }

    private async Task StopEditorPreviewLoopAsync()
    {
        if (!_editorPreviewLoop)
        {
            return;
        }

        _editorPreviewLoop = false;
        try
        {
            await _session.SetPreviewLoopAsync(null, null);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        RefreshEditorUi();
    }

    private async Task UpdateEditorPreviewLoopBoundsAsync()
    {
        if (!_editorPreviewLoop || _editor is null)
        {
            return;
        }

        var range = EditorLoopRange();
        var bounds = EditorPreviewLoopSourceBounds();
        try
        {
            if (range is null || bounds is null)
            {
                _editorPreviewLoop = false;
                await _session.SetPreviewLoopAsync(null, null);
                RefreshEditorUi();
            }
            else
            {
                await _session.SetPreviewLoopAsync(bounds.Value.Start, bounds.Value.End);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task EnterEditorPreviewViewIfNeededAsync()
    {
        var doc = _editor;
        if (doc is null || !doc.HasVideo)
        {
            return;
        }

        var crop = doc.WorkingCrop;
        if (crop.Framing == CropFraming.Crop && crop.Aspect != CropAspect.Original && !doc.IsCropPreview)
        {
            doc.IsCropPreview = true;
            RefreshEditorUi();
            await ApplyEditorPreviewNowAsync();
        }
    }

    // =====================================================================
    // Playback and editing actions
    // =====================================================================

    private async Task ToggleEditorPlayPauseAsync()
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        var mainPlayback = doc.HasMainEdits && !EditorClipLoopSourceMode();
        if (mainPlayback && doc.MainSegments.Count == 0)
        {
            ShowToast("The main video track is empty. Right-click the main track to restore the full video.", 4);
            FocusKeyboardSurface();
            return;
        }

        try
        {
            if (_session.IsEnded || (mainPlayback && EditorAtEnd()))
            {
                var restart = 0.0;
                if (_editorPreviewLoop && EditorLoopRange() is { } loop)
                {
                    restart = loop.Start;
                }

                await SeekEditorTimelineAsync(restart, keepPreviewLoop: _editorPreviewLoop);
                if (_editorPreviewLoop && EditorPreviewLoopSourceBounds() is { } bounds)
                {
                    await _session.SetPreviewLoopAsync(bounds.Start, bounds.End);
                }

                if (mainPlayback && _editorMainInGap)
                {
                    StartEditorMainGapPlayback();
                }
                else if (_session.IsPaused)
                {
                    await _session.SetPausedAsync(false);
                }
            }
            else if (mainPlayback && _editorMainInGap)
            {
                if (_editorMainGapPlaying)
                {
                    _editorMainGapPlaying = false;
                }
                else
                {
                    StartEditorMainGapPlayback();
                }
            }
            else if (_session.IsPaused)
            {
                await EnterEditorPreviewViewIfNeededAsync();
                if (mainPlayback)
                {
                    var active = ActiveMainPreviewSegment();
                    var source = await _session.GetExactPositionAsync();
                    var needsSeek = active is null || source < active.SourceStartSeconds - 0.05 || source > active.SourceEndSeconds + 0.05;
                    var ahead = active is null ? 0 : Math.Min(MainPlaybackCutAheadSeconds, Math.Max(0, active.Duration * 0.5));
                    if (!needsSeek && active is not null && source >= active.SourceEndSeconds - ahead)
                    {
                        var next = doc.NextMainSegmentAfter(active);
                        if (next is not null && next.StartSeconds <= active.EndSeconds + 0.05)
                        {
                            _editorMainPreviewSegmentId = next.Id;
                            _editorMainTimelinePosition = next.StartSeconds;
                            await _session.SeekExactAsync(next.SourceStartSeconds + 0.002);
                        }
                        else
                        {
                            await SeekEditorTimelineAsync(active.EndSeconds);
                        }
                    }
                    else if (needsSeek)
                    {
                        await SeekEditorTimelineAsync(EditorMainTimelineSeconds());
                    }
                }

                if (mainPlayback && _editorMainInGap)
                {
                    if (!EditorAtEnd())
                    {
                        StartEditorMainGapPlayback();
                    }
                }
                else
                {
                    await _session.SetPausedAsync(false);
                }
            }
            else
            {
                await _session.SetPausedAsync(true);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        UpdateEditorTransportVisuals();
        UpdateEditorButtons();
        UpdateEditorTimelineUi();
        FocusKeyboardSurface();
    }

    private void StartEditorMainGapPlayback()
    {
        if (!_editorMainInGap)
        {
            return;
        }

        _editorMainGapPlaying = true;
        _editorMainGapTick = Environment.TickCount64;
    }

    private async Task SkipEditorAsync(double seconds)
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia || _session.IsLoadingMedia)
        {
            return;
        }

        try
        {
            var current = Math.Clamp(EditorMainTimelineSeconds(), 0, doc.Duration);
            if (EditorAtEnd())
            {
                if (seconds < 0)
                {
                    await SeekEditorTimelineAsync(Math.Max(0, current - Math.Abs(seconds)));
                }

                return;
            }

            await SeekEditorTimelineAsync(Math.Clamp(current + seconds, 0, doc.Duration));
            if (EditorAtEnd())
            {
                if (_editorMainInGap)
                {
                    _editorMainGapPlaying = false;
                }
                else if (!_session.IsPaused)
                {
                    await _session.SetPausedAsync(true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        UpdateEditorTransportVisuals();
        UpdateEditorTimelineUi();
    }

    private async Task SetEditorInAsync()
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia)
        {
            return;
        }

        if (doc.SelectedClip is null)
        {
            ShowToast("Select a clip first. Use the clip tool to make one.", 4);
            FocusKeyboardSurface();
            return;
        }

        var position = await GetEditorPlayheadSecondsAsync();
        if (_editor is null)
        {
            return;
        }

        _editor.SetIn(position);
        RefreshEditorUi();
        await UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private async Task SetEditorOutAsync()
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia)
        {
            return;
        }

        if (doc.SelectedClip is null)
        {
            ShowToast("Select a clip first. Use the clip tool to make one.", 4);
            FocusKeyboardSurface();
            return;
        }

        var position = await GetEditorPlayheadSecondsAsync();
        if (_editor is null)
        {
            return;
        }

        _editor.SetOut(position);
        RefreshEditorUi();
        await UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private void EditorInOutDragged(bool inPoint, double seconds, bool final)
    {
        var doc = _editor;
        if (doc is null || doc.SelectedClip is not { } clip)
        {
            return;
        }

        doc.BeginHistoryGesture((inPoint ? "clip-in:" : "clip-out:") + clip.Id);
        if (inPoint)
        {
            doc.NudgeIn(seconds, coalesce: true);
        }
        else
        {
            doc.NudgeOut(seconds, coalesce: true);
        }

        if (final)
        {
            doc.EndHistoryGesture();
        }

        RefreshEditorUi();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        if (final)
        {
            FocusKeyboardSurface();
        }
    }

    private async Task EditorScrubPreviewAsync(double seconds)
    {
        if (_editor is null || !_session.HasMedia)
        {
            return;
        }

        if (!_editorScrubActive)
        {
            // Hold playback for the drag so the frame always matches the pointer; resume on release.
            var wasTransportPlaying = EditorMainTransportPlaying();
            _editorScrubActive = true;
            _editorScrubWasPlaying = !_session.IsLoadingMedia && wasTransportPlaying;
            if (_editorScrubWasPlaying)
            {
                try
                {
                    await _session.SetPausedAsync(true);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }

                if (!_editorScrubActive)
                {
                    // A quick click committed while the pause finished; the commit already sought and resumed.
                    return;
                }
            }
        }

        EditorTimeText.Text = EditorTimeline.FormatTimecode(seconds);
        _editorScrubSeekTarget = seconds;
        _editorScrubSeekPending = true;
        _editorScrubPreviewSeconds = seconds;
        UpdateEditorTextOverlay();
        UpdateEditorSplitAvailability();
        if (!await _editorScrubSeekLock.WaitAsync(0))
        {
            _ = PumpLayerPreviewSyncAsync(forceSeek: true);
            return;
        }

        try
        {
            while (_editorScrubSeekPending)
            {
                _editorScrubSeekPending = false;
                var target = _editorScrubSeekTarget;
                if (_editor is null || !_session.HasMedia)
                {
                    return;
                }

                try
                {
                    // Each new pointer position replaces the last one, so the picture follows the drag as fast as mpv can seek.
                    await SeekEditorTimelineAsync(target);
                    _editorScrubPreviewSeconds = target;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }

                _ = PumpLayerPreviewSyncAsync(forceSeek: true);
                UpdateEditorTextOverlay();
            }
        }
        finally
        {
            _editorScrubSeekLock.Release();
        }
    }

    private async Task EditorScrubCommitAsync(double seconds)
    {
        if (_editor is null)
        {
            return;
        }

        EditorTimeText.Text = EditorTimeline.FormatTimecode(seconds);
        _editorScrubSeekTarget = seconds;
        _editorScrubSeekPending = false;
        _editorScrubPreviewSeconds = seconds;
        await _editorScrubSeekLock.WaitAsync();
        try
        {
            if (_session.HasMedia)
            {
                try
                {
                    await SeekEditorTimelineAsync(seconds);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _editorScrubSeekLock.Release();
        }

        _editorScrubPreviewSeconds = null;
        var resume = _editorScrubWasPlaying;
        _editorScrubActive = false;
        _editorScrubWasPlaying = false;
        _ = PumpLayerPreviewSyncAsync(forceSeek: true);
        UpdateEditorTimelineUi();
        UpdateEditorTextOverlay();
        UpdateEditorSplitAvailability();
        UpdateEditorTransportVisuals();
        UpdateEditorButtons();
        if (resume && _editorActive && _editor is not null && _session.HasMedia && _session.IsPaused && !_session.IsEnded && !EditorAtEnd())
        {
            try
            {
                if (_editor is { HasMainEdits: true } && !EditorClipLoopSourceMode() && _editorMainInGap)
                {
                    StartEditorMainGapPlayback();
                }
                else
                {
                    await EnterEditorPreviewViewIfNeededAsync();
                    await _session.SetPausedAsync(false);
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }

            UpdateEditorTransportVisuals();
            UpdateEditorButtons();
            UpdateEditorTimelineUi();
        }

        FocusKeyboardSurface();
    }

    private async Task EditorClipClickedAsync(int clipId, bool doubleClick)
    {
        var doc = _editor;
        if (doc is null || !doc.Clips.Any(c => c.Id == clipId))
        {
            return;
        }

        doc.SelectClip(clipId);
        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        var clip = doc.SelectedClip;
        if (clip is not null && _session.HasMedia)
        {
            try
            {
                var wasGap = _editorMainInGap;
                ClearEditorMainGap();
                await _session.SeekExactAsync(clip.StartSeconds);
                _editorMainPreviewSegmentId = null;
                _editorMainTimelinePosition = clip.StartSeconds;
                if (wasGap)
                {
                    UpdateMediaSurfaces();
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }

        if (doubleClick)
        {
            if (_editorPreviewLoop)
            {
                await UpdateEditorPreviewLoopBoundsAsync();
            }
            else
            {
                await StartEditorPreviewLoopAsync();
            }
        }
        else if (_editorPreviewLoop)
        {
            await UpdateEditorPreviewLoopBoundsAsync();
        }

        EditorTimeText.Text = EditorTimeline.FormatTimecode(clip?.StartSeconds ?? EditorMainTimelineSeconds());
        FocusKeyboardSurface();
    }

    private async Task EditorNewClipAsync()
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        var position = await GetEditorPlayheadSecondsAsync();
        if (_editor is null || !ReferenceEquals(_editor, doc))
        {
            return;
        }

        // New clip: a clip that starts N seconds behind the playhead and ends N seconds ahead of it.
        var halfWindow = Math.Clamp(_settings.EditorNewClipSeconds, 1, 120);
        var clip = doc.NewClipAround(position, halfWindow);
        RefreshEditorUi();
        if (clip is null)
        {
            ShowToast("A new clip could not be created here.", 4);
        }
        else
        {
            ShowToast(string.Create(CultureInfo.InvariantCulture, $"New clip {clip.Number}: {EditorTimeline.FormatTimecode(clip.StartSeconds)} – {EditorTimeline.FormatTimecode(clip.EndSeconds)}."), 4);
        }

        ScheduleEditorPreviewRefresh();
        await UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private async Task EditorDeleteSelectedClipAsync()
    {
        if (_editor is null || _editor.SelectedClip is null)
        {
            return;
        }

        var wasLooping = _editorPreviewLoop;
        if (!_editor.DeleteSelectedClip())
        {
            return;
        }

        if (wasLooping)
        {
            if (EditorLoopRange() is null)
            {
                _editorPreviewLoop = false;
                try
                {
                    await _session.SetPreviewLoopAsync(null, null);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }
            else
            {
                await UpdateEditorPreviewLoopBoundsAsync();
            }
        }

        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        FocusKeyboardSurface();
    }

    private void EditorCropBoxChanged(CropBox box, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.WorkingCrop.Box == box)
        {
            if (final)
            {
                doc.EndHistoryGesture();
                RefreshEditorUi();
            }

            return;
        }

        doc.BeginHistoryGesture("crop-box");
        doc.SetCrop(doc.WorkingCrop with { Box = box }, coalesce: true);
        _editorUpdatingUi = true;
        try
        {
            UpdateEditorCropUi();
        }
        finally
        {
            _editorUpdatingUi = false;
        }

        if (final)
        {
            doc.EndHistoryGesture();
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
        }
    }

    private void EditorDocument_HistoryChanged(object? sender, EventArgs e)
    {
        if (_editorActive && ReferenceEquals(sender, _editor))
        {
            UpdateEditorButtons();
        }
    }

    private void EditorUndoButton_Click(object sender, RoutedEventArgs e) => PerformEditorUndo();

    private void EditorRedoButton_Click(object sender, RoutedEventArgs e) => PerformEditorRedo();

    private void PerformEditorUndo()
    {
        if (_editor is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        if (!_editor.Undo())
        {
            UpdateEditorButtons();
            return;
        }

        RefreshAfterEditorHistoryChange();
    }

    private void PerformEditorRedo()
    {
        if (_editor is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        if (!_editor.Redo())
        {
            UpdateEditorButtons();
            return;
        }

        RefreshAfterEditorHistoryChange();
    }

    private void RefreshAfterEditorHistoryChange()
    {
        RefreshEditorUi();
        _ = SyncEditorMainPreviewAfterEditAsync();
        ScheduleEditorPreviewRefresh();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        _ = PumpLayerPreviewSyncAsync(true);
        FocusKeyboardSurface();
    }

    // =====================================================================
    // Control event handlers
    // =====================================================================

    private void EditorAspectChip_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        var doc = _editor;
        if (!doc.HasVideo)
        {
            RefreshEditorUi();
            return;
        }

        var chip = sender == EditorAspectOriginal
            ? CropAspect.Original
            : sender == EditorAspect16x9
                ? CropAspect.Widescreen16x9
                : sender == EditorAspect9x16
                    ? CropAspect.Vertical9x16
                    : sender == EditorAspect1x1
                        ? CropAspect.Square1x1
                        : CropAspect.Free;

        if (!EditorMath.AspectChipEnabled(doc.WorkingCrop.Aspect, doc.WorkingCrop.Framing, chip))
        {
            RefreshEditorUi();
            return;
        }

        var next = EditorMath.ApplyAspect(doc.WorkingCrop, chip, doc.SourceWidth, doc.SourceHeight);
        doc.SetCrop(next);
        if (next.Framing == CropFraming.Crop && next.Aspect == CropAspect.Original)
        {
            doc.IsCropPreview = false;
        }

        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private void EditorFramingChip_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        var doc = _editor;
        if (!doc.HasVideo)
        {
            RefreshEditorUi();
            return;
        }

        var framing = sender == EditorFramingCrop
            ? CropFraming.Crop
            : sender == EditorFramingBlur
                ? CropFraming.BlurFill
                : CropFraming.BlackBars;

        if (!EditorMath.FramingChipEnabled(doc.WorkingCrop.Aspect, doc.WorkingCrop.Framing, framing))
        {
            RefreshEditorUi();
            return;
        }

        var next = EditorMath.ApplyFraming(doc.WorkingCrop, framing, doc.SourceWidth, doc.SourceHeight);
        doc.SetCrop(next);
        if (next.Framing == CropFraming.Crop && next.Aspect == CropAspect.Original)
        {
            doc.IsCropPreview = false;
        }

        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private void EditorAdjustButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        _editor.IsCropPreview = false;
        RefreshEditorUi();
        ScheduleEditorPreviewRefresh(immediate: true);
        FocusKeyboardSurface();
    }

    private void EditorPreviewViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        _editor.IsCropPreview = true;
        RefreshEditorUi();
        ScheduleEditorPreviewRefresh(immediate: true);
        FocusKeyboardSurface();
    }

    private void EditorNewClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        _ = EditorNewClipAsync();
    }

    private void EditorPreviewClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        _ = ToggleEditorPreviewLoopAsync();
    }

    private void EditorExportClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        var doc = _editor;
        var item = doc.BuildSelectionExportItem();
        RefreshEditorUi();
        if (item is null)
        {
            ShowToast("Select a clip or the main video first.");
            return;
        }

        var request = new ClipExportRequest(doc.SourcePath, new[] { item }, doc.ExportLayers());
        OpenClipExportDialog(request);
    }

    private void EditorExportAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        var doc = _editor;
        var items = doc.BuildAllExportItems();
        if (items.Count == 0)
        {
            ShowToast("Make a clip or edit the main video first.");
            return;
        }

        OpenClipExportDialog(new ClipExportRequest(doc.SourcePath, items, doc.ExportLayers()));
    }

    private void OpenClipExportDialog(ClipExportRequest request)
    {
        if (CropOverlayPopup.IsOpen)
        {
            CropOverlayPopup.IsOpen = false;
        }

        ClosePopups();
        FocusKeyboardSurface();
        var wasEditorActive = _editorActive;
        var dialog = new ConverterWindow(_settings.Clone(), request.SourcePath, request) { Owner = this };
        dialog.BeforeReplaceAsync = async () =>
        {
            // Replace original needs the source file unlocked: leave Editor Mode first, then stop mpv.
            if (_editorActive || _editor is not null)
            {
                var left = await ExitEditorAsync(restorePlayer: true);
                if (!left)
                {
                    return false;
                }
            }

            if (_session.HasMedia || _session.IsLoadingMedia)
            {
                await _session.StopAsync();
            }

            return true;
        };
        dialog.ShowDialog();
        if (dialog.OriginalReplaced && dialog.ReplacedPath is { } replacedPath &&
            string.Equals(replacedPath, request.SourcePath, StringComparison.OrdinalIgnoreCase))
        {
            _ = ReopenAfterReplaceAsync(replacedPath, wasEditorActive);
        }
        else if (_editorActive)
        {
            RefreshEditorUi();
            if (_editor is not null)
            {
                ScheduleEditorPreviewRefresh();
            }
        }

        FocusKeyboardSurface();
    }

    /// <summary>Opens the freshly replaced original file again after a replace-original clip export.</summary>
    private async Task ReopenAfterReplaceAsync(string path, bool enterEditor)
    {
        try
        {
            if (!File.Exists(path) || _isClosing || _editorBusy)
            {
                return;
            }

            if (enterEditor)
            {
                await EnterEditorOnNewFileAsync(path);
            }
            else
            {
                await PlayInputsAsync(new[] { path }, CurrentHeaders(), resetHeadersAfterSubmit: true);
            }

            ShowToast("Original replaced: " + Path.GetFileName(path), 6);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException or MediaResolutionException or PlaybackInputException or BinaryMissingException or DrmProtectedException)
        {
            ShowToast("The replaced file could not be reopened: " + Shorten(ex.Message, 120), 8);
        }
    }

    private async void EditorPlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await ToggleEditorPlayPauseAsync();
    }

    private void EditorSetInButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SetEditorInAsync();
    }

    private void EditorSetOutButton_Click(object sender, RoutedEventArgs e)
    {
        _ = SetEditorOutAsync();
    }

    private async void EditorSkipBack_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await SkipEditorAsync(-_skipSeconds);
    }

    private async void EditorSkipForward_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await SkipEditorAsync(_skipSeconds);
    }

    private async void EditorFrameBack_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await StepEditorFrameAsync(false);
    }

    private async void EditorFrameForward_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        await StepEditorFrameAsync(true);
    }

    private async Task StepEditorFrameAsync(bool forward)
    {
        var doc = _editor;
        if (doc is null || !_session.HasMedia || _session.IsLoadingMedia || _session.IsEnded || !_session.HasVideo || !doc.HasVideo)
        {
            return;
        }

        try
        {
            if (!doc.HasMainEdits || EditorClipLoopSourceMode())
            {
                await _session.StepFrameAsync(forward);
                UpdateEditorTimelineUi();
                return;
            }

            if (!_session.IsPaused)
            {
                await _session.SetPausedAsync(true);
            }

            var frame = doc.Fps > 0 ? 1.0 / doc.Fps : 1.0 / 30.0;
            var current = Math.Clamp(EditorMainTimelineSeconds(), 0, doc.Duration);
            var target = Math.Clamp(current + (forward ? frame : -frame), 0, doc.Duration);
            await SeekEditorTimelineAsync(target);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
        {
        }

        UpdateEditorTransportVisuals();
        UpdateEditorTimelineUi();
    }

    private void EditorZoomIn_Click(object sender, RoutedEventArgs e)
    {
        EditorTimeline.ZoomStep(1);
        FocusKeyboardSurface();
    }

    private void EditorZoomOut_Click(object sender, RoutedEventArgs e)
    {
        EditorTimeline.ZoomStep(-1);
        FocusKeyboardSurface();
    }

    private void EditorZoomFit_Click(object sender, RoutedEventArgs e)
    {
        EditorTimeline.ZoomToFit();
        FocusKeyboardSurface();
    }

    private void EditorTimelineScroll_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || _editor is null)
        {
            return;
        }

        // The timeline zooms around the pointer; this path only runs when the wheel lands beside the control.
        var point = e.GetPosition(EditorTimeline);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var max = Math.Max(0, EditorTimelineScroll.ScrollableWidth);
            EditorTimelineScroll.ScrollToHorizontalOffset(Math.Clamp(EditorTimelineScroll.HorizontalOffset - Math.Sign(e.Delta) * 144.0, 0, max));
        }
        else
        {
            var anchorSeconds = Math.Clamp(point.X / Math.Max(0.0001, EditorTimeline.PixelsPerSecond), 0, Math.Max(0, _editor.Duration));
            var viewportX = point.X - EditorTimelineScroll.HorizontalOffset;
            EditorTimeline.ZoomBy(Math.Pow(1.2, e.Delta / 120.0), anchorSeconds, viewportX);
        }

        e.Handled = true;
    }

    private void EditorTimelineScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        EditorTimeline?.NotifyViewportChanged();
    }

    private void EditorTimelineOuterScroll_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || _editor is null || EditorTimelineOuterScroll is null)
        {
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            EditorTimeline.ZoomStep(e.Delta > 0 ? 1 : -1);
        }
        else if (EditorTimelineOuterScroll.ScrollableHeight > 0.5 && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            var max = Math.Max(0, EditorTimelineOuterScroll.ScrollableHeight);
            EditorTimelineOuterScroll.ScrollToVerticalOffset(Math.Clamp(EditorTimelineOuterScroll.VerticalOffset - Math.Sign(e.Delta) * 48.0, 0, max));
        }
        else
        {
            var max = Math.Max(0, EditorTimelineScroll.ScrollableWidth);
            EditorTimelineScroll.ScrollToHorizontalOffset(Math.Clamp(EditorTimelineScroll.HorizontalOffset - Math.Sign(e.Delta) * 144.0, 0, max));
        }

        e.Handled = true;
    }

    // =====================================================================
    // Resizable editor layout (properties sidebar width, timeline height)
    // =====================================================================

    private double EffectiveEditorSidebarWidth()
    {
        var preferred = double.IsFinite(_settings.EditorSidebarWidth)
            ? Math.Clamp(_settings.EditorSidebarWidth, EditorSidebarMinWidth, EditorSidebarMaxWidth)
            : 300;
        var available = ActualWidth > 0 ? ActualWidth : Width;
        var maxByWindow = Math.Max(EditorSidebarMinWidth, available - 640);
        return Math.Min(preferred, Math.Min(EditorSidebarMaxWidth, maxByWindow));
    }

    private void ApplyEditorLayout()
    {
        if (EditorSidePanel is null || EditorTimelineOuterScroll is null)
        {
            return;
        }

        var width = EffectiveEditorSidebarWidth();
        if (!double.IsFinite(EditorSidePanel.Width) || Math.Abs(EditorSidePanel.Width - width) > 0.1)
        {
            EditorSidePanel.Width = width;
        }

        if (_editorActive)
        {
            ViewportContainer.Margin = new Thickness(0, 0, width, 0);
        }

        var height = double.IsFinite(_settings.EditorTimelineHeight)
            ? Math.Clamp(_settings.EditorTimelineHeight, EditorTimelineMinHeight, EditorTimelineMaxHeight)
            : 198;
        if (!double.IsFinite(EditorTimelineOuterScroll.Height) || Math.Abs(EditorTimelineOuterScroll.Height - height) > 0.1)
        {
            EditorTimelineOuterScroll.Height = height;
        }
    }

    private void ApplyAccentColor()
    {
        // ThemeManager.Apply raises Changed, which calls OnThemeManagerChanged -> RefreshThemePaint.
        ThemeManager.Apply(_settings.ThemePreset, _settings.ThemeMode, _settings.AccentColor);
    }

    private void OnThemeManagerChanged()
    {
        if (_isClosing)
        {
            return;
        }

        RefreshThemePaint();
    }

    /// <summary>Pushes the active palette and accent into custom-drawn controls and the native title bar.
    /// Runs on every theme change, including the live preview in Settings.</summary>
    private void RefreshThemePaint()
    {
        EditorTimeline?.SetAccent(ThemeAccent.Current);
        Timeline?.ApplyAccent(ThemeAccent.Current);
        CropOverlayControl?.ApplyAccent(ThemeAccent.Current);
        RefreshCustomPaint();
        WindowAppearance.ApplyTitleBar(this);
    }

    /// <summary>Custom-drawn controls keep their own brushes; invalidate them after a theme or accent change.</summary>
    private void RefreshCustomPaint()
    {
        Timeline?.InvalidateVisual();
        BufferBar?.InvalidateVisual();
        SubtitleLaneControl?.InvalidateVisual();
        StoryboardStrip?.InvalidateVisual();
        CropOverlayControl?.InvalidateVisual();
        EditorTimeline?.InvalidateVisual();
        QueueSidebarList?.InvalidateVisual();
    }

    private void EditorSidePanelResizeGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || EditorSidePanel is null || !EditorSidePanel.IsVisible)
        {
            return;
        }

        _editorSidebarResizing = true;
        _editorSidebarResizeStartWidth = EditorSidePanel.ActualWidth > 0 ? EditorSidePanel.ActualWidth : _settings.EditorSidebarWidth;
        _editorSidebarResizeStartX = e.GetPosition(this).X;
        EditorSidePanelResizeGrip.CaptureMouse();
        e.Handled = true;
    }

    private void EditorSidePanelResizeGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_editorSidebarResizing)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishEditorSidebarResize();
            return;
        }

        var delta = e.GetPosition(this).X - _editorSidebarResizeStartX;
        var maxWidth = Math.Min(EditorSidebarMaxWidth, Math.Max(EditorSidebarMinWidth, ActualWidth - 640));
        var width = Math.Clamp(_editorSidebarResizeStartWidth - delta, EditorSidebarMinWidth, maxWidth);
        _settings.EditorSidebarWidth = width;
        EditorSidePanel.Width = width;
        ViewportContainer.Margin = new Thickness(0, 0, width, 0);
    }

    private async void EditorSidePanelResizeGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_editorSidebarResizing)
        {
            return;
        }

        e.Handled = true;
        FinishEditorSidebarResize();
        await SaveSettingsQuietlyAsync();
    }

    private async void EditorSidePanelResizeGrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_editorSidebarResizing)
        {
            return;
        }

        FinishEditorSidebarResize();
        await SaveSettingsQuietlyAsync();
    }

    private void FinishEditorSidebarResize()
    {
        if (!_editorSidebarResizing)
        {
            return;
        }

        _editorSidebarResizing = false;
        if (EditorSidePanelResizeGrip is not null && EditorSidePanelResizeGrip.IsMouseCaptured)
        {
            EditorSidePanelResizeGrip.ReleaseMouseCapture();
        }
    }

    private void EditorTimelineResizeGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || EditorTimelineOuterScroll is null || EditorTimelineBar is null || !EditorTimelineBar.IsVisible)
        {
            return;
        }

        _editorTimelineResizing = true;
        _editorTimelineResizeStartHeight = EditorTimelineOuterScroll.ActualHeight > 0 ? EditorTimelineOuterScroll.ActualHeight : _settings.EditorTimelineHeight;
        _editorTimelineResizeStartY = e.GetPosition(this).Y;
        EditorTimelineResizeGrip.CaptureMouse();
        e.Handled = true;
    }

    private void EditorTimelineResizeGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_editorTimelineResizing)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishEditorTimelineResize();
            return;
        }

        var delta = _editorTimelineResizeStartY - e.GetPosition(this).Y;
        var height = Math.Clamp(_editorTimelineResizeStartHeight + delta, EditorTimelineMinHeight, EditorTimelineMaxHeight);
        _settings.EditorTimelineHeight = height;
        EditorTimelineOuterScroll.Height = height;
    }

    private async void EditorTimelineResizeGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_editorTimelineResizing)
        {
            return;
        }

        e.Handled = true;
        FinishEditorTimelineResize();
        await SaveSettingsQuietlyAsync();
    }

    private async void EditorTimelineResizeGrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_editorTimelineResizing)
        {
            return;
        }

        FinishEditorTimelineResize();
        await SaveSettingsQuietlyAsync();
    }

    private void FinishEditorTimelineResize()
    {
        if (!_editorTimelineResizing)
        {
            return;
        }

        _editorTimelineResizing = false;
        if (EditorTimelineResizeGrip is not null && EditorTimelineResizeGrip.IsMouseCaptured)
        {
            EditorTimelineResizeGrip.ReleaseMouseCapture();
        }
    }

    private void EditorMuteButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        _ = ToggleMuteAsync();
    }

    private void EditorVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_editorActive || _editorUpdatingUi || _editor is null)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(e.NewValue), 0, 300);
        _ = _session.SetVolumeAsync(value);
    }

    // =====================================================================
    // Editor keyboard handling
    // =====================================================================

    private async Task<bool> HandleEditorKeyDownAsync(Key key)
    {
        if (_editor is null)
        {
            return false;
        }

        var mediaOk = _session.HasMedia && !_session.IsLoadingMedia;
        switch (key)
        {
            case Key.Space:
                if (mediaOk)
                {
                    await ToggleEditorPlayPauseAsync();
                }

                return true;

            case Key.Left:
                if (mediaOk)
                {
                    await SkipEditorAsync(-_skipSeconds);
                }

                return true;

            case Key.Right:
                if (mediaOk)
                {
                    await SkipEditorAsync(_skipSeconds);
                }

                return true;

            case Key.OemComma:
                if (mediaOk && !_session.IsEnded && _session.HasVideo && _editor.HasVideo)
                {
                    await StepEditorFrameAsync(false);
                }

                return true;

            case Key.OemPeriod:
                if (mediaOk && !_session.IsEnded && _session.HasVideo && _editor.HasVideo)
                {
                    await StepEditorFrameAsync(true);
                }

                return true;

            case Key.OemMinus:
            case Key.Subtract:
                EditorTimeline.ZoomStep(-1);
                return true;

            case Key.OemPlus:
            case Key.Add:
                EditorTimeline.ZoomStep(1);
                return true;

            case Key.D0:
            case Key.NumPad0:
                EditorTimeline.ZoomToFit();
                return true;

            case Key.I:
                if (mediaOk)
                {
                    await SetEditorInAsync();
                }

                return true;

            case Key.O:
                if (mediaOk)
                {
                    await SetEditorOutAsync();
                }

                return true;

            case Key.N:
                if (mediaOk)
                {
                    await EditorNewClipAsync();
                }

                return true;

            case Key.S:
                if (mediaOk)
                {
                    await EditorSplitSelectedAtPlayheadAsync();
                }

                return true;

            case Key.P:
                if (mediaOk)
                {
                    await ToggleEditorPreviewLoopAsync();
                }

                return true;

            case Key.Delete:
                if (mediaOk)
                {
                    await DeleteEditorSelectionAsync();
                }

                return true;

            case Key.Home:
                if (mediaOk)
                {
                    HideReplayPopup();
                    try
                    {
                        await SeekEditorTimelineAsync(0);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                    {
                    }

                    RefreshEditorUi();
                }

                return true;

            case Key.End:
                if (mediaOk)
                {
                    try
                    {
                        await SeekEditorTimelineAsync(_editor.Duration);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
                    {
                    }

                    RefreshEditorUi();
                }

                return true;

            case Key.Up:
                await AdjustVolumeAsync(5);
                return true;

            case Key.Down:
                await AdjustVolumeAsync(-5);
                return true;

            case Key.M:
                await ToggleMuteAsync();
                return true;

            default:
                return false;
        }
    }

    // =====================================================================
    // Session hooks used by MainWindow.xaml.cs
    // =====================================================================

    private void HandleEditorSessionChanged(PlaybackStateChange changes)
    {
        if (!_editorActive || _editor is null)
        {
            return;
        }

        if (changes.HasFlag(PlaybackStateChange.Transport))
        {
            UpdateEditorTransportVisuals();
            UpdateEditorButtons();
            UpdateEditorTimelineUi();
        }

        if (changes.HasFlag(PlaybackStateChange.Chapters))
        {
            EditorTimeline.Chapters = _session.Chapters;
        }

        if (changes.HasFlag(PlaybackStateChange.NowPlaying))
        {
            var source = CurrentLocalSourcePath();
            if (source is not null && _editorActive)
            {
                EditorSourceHintText.Text = "Local file · unchanged";
            }
        }
    }

    private void OnEditorMediaLoaded()
    {
        if (!_editorActive || _editor is null)
        {
            return;
        }

        RefreshEditorUi();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        _ = ApplyEditorPreviewNowAsync();
    }

    private void HandleEditorPlaybackEnded(PlaybackEndedEventArgs e)
    {
        if (!_editorActive)
        {
            return;
        }

        HideReplayPopup();
        UpdateEditorTimelineUi();
        UpdateEditorTransportVisuals();
        UpdateEditorButtons();
        UpdateCropOverlay();
    }

    private void HandleEditorPlaybackFailed()
    {
        if (!_editorActive)
        {
            return;
        }

        CancelEditorPreviewDebounce();
        _editorPreviewGeneration++;
        if (CropOverlayPopup.IsOpen)
        {
            CropOverlayPopup.IsOpen = false;
        }

        EditorStatusText.Text = "The video stopped playing. Exit editor mode to return to the player.";
        EditorStatusText.Visibility = Visibility.Visible;
        UpdateEditorTimelineUi();
        UpdateEditorTransportVisuals();
        UpdateEditorButtons();
        UpdateCropOverlay();
    }
}
