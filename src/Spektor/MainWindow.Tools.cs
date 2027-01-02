using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;
using Spektor.Views;

namespace Spektor;

public partial class MainWindow
{
    private const int WmHotkey = 0x0312;
    private const int WmSettingChange = 0x001A;
    private const uint ModNoRepeat = 0x4000;
    private const int HotKeyPlayPause = 0x4E00;
    private const int HotKeyStop = 0x4E01;
    private const int HotKeyNext = 0x4E02;
    private const int HotKeyPrevious = 0x4E03;
    private const uint VkPlayPause = 0xB3;
    private const uint VkStop = 0xB2;
    private const uint VkNext = 0xB0;
    private const uint VkPrevious = 0xB1;
    private const double DeleteUndoSeconds = 8.0;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private sealed record AudioEqOption(string Value, string Label);

    private readonly TitleStateService _titleState = new();
    private readonly FramePreviewService _framePreview = new();

    // A deleted local file waits in the app trash folder while its Undo toast is up (see LocalFileTrash).
    private PendingFileDelete? _pendingDelete;
    private TitleStateEntry? _pendingDeleteEntry;
    private bool _keepDeleteUndoToast;
    private readonly List<AudioEqOption> _audioEqOptions = new()
    {
        new("Off", AudioFilters.PresetLabel(AudioEqPreset.Off)),
        new("BassBoost", AudioFilters.PresetLabel(AudioEqPreset.BassBoost)),
        new("Voice", AudioFilters.PresetLabel(AudioEqPreset.Voice)),
        new("TrebleBoost", AudioFilters.PresetLabel(AudioEqPreset.TrebleBoost))
    };

    // Cheat sheet.
    private bool _cheatSheetOpen;

    // Recent / Continue page.
    private bool _recentShowAll;
    private int _recentGeneration;
    private CancellationTokenSource? _recentCts;

    // Hover frame preview.
    private int _hoverGeneration;
    private CancellationTokenSource? _hoverCts;
    private double _hoverBucketSeconds = -1;

    // Storyboard strip.
    private int _storyboardGeneration;
    private CancellationTokenSource? _storyboardCts;
    private DispatcherTimer? _storyboardResizeTimer;

    // Subtitle lane and synced SRT export.
    private int _laneGeneration;
    private CancellationTokenSource? _laneParseCts;
    private IReadOnlyList<SubtitleCue> _laneCues = Array.Empty<SubtitleCue>();

    // Audio popover sound tools.
    private bool _audioToolsSyncing;

    // Global media keys.
    private bool _globalKeysRegistered;
    private IntPtr _globalKeysHwnd;

    private void InitializeTools()
    {
        Timeline.HoverTimeChanged += Timeline_HoverTimeChanged;
        Timeline.HoverChapterChanged += Timeline_HoverChapterChanged;
        SubtitleLaneControl.DelayChangeRequested += SubtitleLane_DelayChangeRequested;
        SubtitleLaneControl.DelayResetRequested += SubtitleLane_DelayResetRequested;
        SubtitleLaneControl.MouseEnter += (_, _) =>
        {
            if (!SubtitleLaneControl.IsDragging && !_editorActive)
            {
                _ = RefreshSubtitleLaneAsync();
            }
        };
        StoryboardStrip.SeekRequested += (_, seconds) =>
        {
            if (_session.HasMedia && !_editorActive)
            {
                _ = _session.SeekAbsoluteAsync(seconds);
            }
        };

        AudioEqBox.ItemsSource = _audioEqOptions;
        AudioEqBox.SelectionChanged += AudioEqBox_SelectionChanged;

        VideoHost.VideoMouseWheel += (_, delta) => OnVideoMouseWheel(delta);
        PreviewMouseWheel += Window_PreviewMouseWheel;

        _session.QueueModeChanged += Session_QueueModeChanged;
        _session.QueueChanged += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateQueueModeUi), DispatcherPriority.Background);
        _titleState.Changed += (_, _) => Dispatcher.BeginInvoke(new Action(OnTitleStateChanged), DispatcherPriority.Background);

        SeekPreviewPopup.Opened += (_, _) => MakePopupClickThrough(SeekPreviewPopup);
        CheatSheetPopup.Opened += (_, _) => MakePopupNoActivate(CheatSheetPopup);
        CropOverlayPopup.Opened += (_, _) => MakePopupNoActivate(CropOverlayPopup);

        _storyboardResizeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _storyboardResizeTimer.Tick += (_, _) =>
        {
            _storyboardResizeTimer?.Stop();
            if (_uiReady && IsLoaded && !_editorActive)
            {
                RefreshStoryboardAsync();
            }
        };
    }

    /// <summary>Applies settings that belong to the player tools. Called after settings load and on every settings change.</summary>
    private void ApplyToolSettings()
    {
        if (!_uiReady || _settings is null)
        {
            return;
        }

        UpdatePinVisuals();
        ApplyGlobalMediaKeys();

        _framePreview.FfmpegPath = _binaries.HasFfmpeg ? _binaries.FfmpegPath : null;

        _audioToolsSyncing = true;
        try
        {
            var preset = AudioFilters.ParsePreset(_settings.AudioEqPreset);
            var key = AudioFilters.PresetToSetting(preset);
            AudioEqBox.SelectedItem = _audioEqOptions.FirstOrDefault(o => o.Value == key) ?? _audioEqOptions[0];
            AudioNormalizeCheck.IsChecked = _settings.AudioNormalize;
        }
        finally
        {
            _audioToolsSyncing = false;
        }

        _session.ApplyQueueMode(RepeatModeExtensions.ParseRepeatMode(_settings.RepeatMode), _settings.ShuffleQueue);
        UpdateQueueModeUi();
        RefreshPlaylistNav();

        if (!_settings.ShowSeekPreview)
        {
            HideHoverPreview();
        }

        if (!_settings.ShowStoryboard)
        {
            CancelStoryboard();
            StoryboardStrip.Clear();
            StoryboardStrip.Visibility = Visibility.Collapsed;
        }
        else if (!_editorActive)
        {
            RefreshStoryboardAsync();
        }

        UpdateIdleRecentUi();
        UpdateEditorButtonAvailability();
    }

    private static void MakePopupNoActivate(Popup popup)
    {
        if (popup.Child is not Visual child || PresentationSource.FromVisual(child) is not HwndSource source || source.Handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var style = GetWindowLongPtr(source.Handle, GwlExStyle).ToInt64();
            SetWindowLongPtr(source.Handle, GwlExStyle, new IntPtr(style | WsExNoActivate));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>Opens the Details window for the local file that is open. Links and pipe fallback have no local metadata.</summary>
    private void FileDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        var path = CurrentLocalSourcePath();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            ShowToast("Details works with local files only.", 3.5);
            return;
        }

        var saved = MediaDetailsWindow.ShowDetails(this, path, _settings);
        if (saved)
        {
            ShowToast("Details saved", 3.0);
        }
    }

    /// <summary>Deletes the open local file from disk with a short Undo toast.</summary>
    private async void DeleteFileButton_Click(object sender, RoutedEventArgs e)
    {
        await DeleteLocalFileAsync(CurrentLocalSourcePath());
    }

    /// <summary>
    /// Moves a local file into the app trash folder and shows the Undo toast. The file leaves its
    /// folder at once; if the toast ends without an Undo, FinalizePendingDelete deletes the copy for
    /// good. The open video is stopped first so mpv releases the file.
    /// </summary>
    private async Task DeleteLocalFileAsync(string? path)
    {
        if (_isClosing || _editorActive || _isMini || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowToast("The file could not be deleted.", 5);
            return;
        }

        if (_session.HasMedia && string.Equals(CurrentLocalSourcePath(), fullPath, StringComparison.OrdinalIgnoreCase))
        {
            await StopPlaybackAsync();
        }

        FinalizePendingDelete();

        PendingFileDelete pending;
        try
        {
            pending = LocalFileTrash.Stage(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ShowToast("The file could not be deleted: " + Shorten(ex.Message, 120), 7);
            return;
        }

        _pendingDelete = pending;
        _pendingDeleteEntry = _titleState.Find(fullPath, true);
        if (_pendingDeleteEntry is not null)
        {
            // Keep the card and its saved position out of the start page until Undo puts them back.
            _titleState.RemoveRecent(TitleStateService.MakeKey(fullPath, true));
            _ = SaveTitleStateSafeAsync();
        }

        PlaybackDiagnostics.Log("delete", $"staged \"{pending.DisplayName}\" for undo in {LocalFileTrash.TrashRoot}");
        _keepDeleteUndoToast = true;
        try
        {
            ShowToast($"Deleted \"{pending.DisplayName}\"", DeleteUndoSeconds, "Undo", RestorePendingDelete);
        }
        finally
        {
            _keepDeleteUndoToast = false;
        }
    }

    /// <summary>Undo of the last delete: puts the file back and restores its recent card and saved position.</summary>
    private void RestorePendingDelete()
    {
        var pending = _pendingDelete;
        var entry = _pendingDeleteEntry;
        _pendingDelete = null;
        _pendingDeleteEntry = null;
        if (pending is null)
        {
            return;
        }

        string restoredPath;
        try
        {
            restoredPath = LocalFileTrash.Restore(pending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            PlaybackDiagnostics.Log("delete", $"restore failed for \"{pending.DisplayName}\": {ex.GetType().Name}: {ex.Message}");
            ShowToast("The file could not be restored: " + Shorten(ex.Message, 120), 7);
            return;
        }

        if (entry is not null)
        {
            _titleState.RecordStart(restoredPath, true, entry.Title, entry.ThumbnailUrl, entry.DurationSeconds);
            if (TitleStateService.ResumableSeconds(entry) is { } resume && entry.DurationSeconds is { } duration)
            {
                _titleState.SaveResume(restoredPath, true, resume, duration);
            }

            _ = SaveTitleStateSafeAsync();
        }

        var renamed = !string.Equals(restoredPath, pending.OriginalPath, StringComparison.OrdinalIgnoreCase);
        PlaybackDiagnostics.Log("delete", $"restored \"{pending.DisplayName}\" as {restoredPath}");
        ShowToast(renamed ? $"Restored as \"{Path.GetFileName(restoredPath)}\"" : $"Restored \"{pending.DisplayName}\"", 3.5);
    }

    /// <summary>Ends the delete undo window: the staged copy is deleted for good.</summary>
    private void FinalizePendingDelete()
    {
        var pending = _pendingDelete;
        if (pending is null)
        {
            return;
        }

        _pendingDelete = null;
        _pendingDeleteEntry = null;
        LocalFileTrash.Discard(pending);
        PlaybackDiagnostics.Log("delete", $"undo window ended for \"{pending.DisplayName}\"; the staged copy is removed");
    }

    /// <summary>Full path of the local file that is playing now, or null for links and pipe fallback.</summary>
    private string? CurrentLocalSourcePath()
    {
        if (!_session.IsLocalPlayback)
        {
            return null;
        }

        if (_session.QueueIndex >= 0)
        {
            var items = _session.GetQueueItems();
            if (_session.QueueIndex < items.Count)
            {
                var current = items[_session.QueueIndex];
                if (current.IsLocal && !string.IsNullOrWhiteSpace(current.Location) && File.Exists(current.Location))
                {
                    return Path.GetFullPath(current.Location);
                }
            }
        }

        var last = _session.LastAttemptInput;
        if (!string.IsNullOrWhiteSpace(last) && Path.IsPathRooted(last) && File.Exists(last))
        {
            return Path.GetFullPath(last);
        }

        return null;
    }

    private string? CurrentLocalVideoFolder()
    {
        var source = CurrentLocalSourcePath();
        if (source is null)
        {
            return null;
        }

        var folder = Path.GetDirectoryName(source);
        return !string.IsNullOrEmpty(folder) && Directory.Exists(folder) ? folder : null;
    }

    // =====================================================================
    // Always-on-top pin
    // =====================================================================

    private void PinToggle_Click(object sender, RoutedEventArgs e)
    {
        _ = TogglePinAsync();
    }

    private void EditorPinToggle_Click(object sender, RoutedEventArgs e)
    {
        _ = TogglePinAsync();
    }

    private async Task TogglePinAsync()
    {
        FocusKeyboardSurface();
        _settings.AlwaysOnTop = !_settings.AlwaysOnTop;
        UpdatePinVisuals();
        await SaveSettingsQuietlyAsync();
    }

    private void UpdatePinVisuals()
    {
        if (PinToggle is null)
        {
            return;
        }

        var pinned = _settings.AlwaysOnTop;
        PinToggle.IsChecked = pinned;
        EditorPinToggle.IsChecked = pinned;
        var tip = pinned ? "Stop keeping the window on top" : "Always on top";
        PinToggle.ToolTip = tip;
        EditorPinToggle.ToolTip = tip;
        if (!_isMini && !_isFullscreen)
        {
            Topmost = pinned;
        }

        PositionReplayOverlay();
    }

    // =====================================================================
    // Screenshot
    // =====================================================================

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosing || _editorActive)
        {
            return;
        }

        ShotPopup.PlacementTarget = ScreenshotButton;
        ShotPopup.IsOpen = !ShotPopup.IsOpen;
    }

    private async void ScreenshotSave_Click(object sender, RoutedEventArgs e)
    {
        ShotPopup.IsOpen = false;
        FocusKeyboardSurface();
        await SaveScreenshotAsync();
    }

    private async void ScreenshotCopy_Click(object sender, RoutedEventArgs e)
    {
        ShotPopup.IsOpen = false;
        FocusKeyboardSurface();
        await CopyScreenshotAsync();
    }

    private static string UniqueFilePath(string folder, string baseName, string extension)
    {
        var candidate = Path.Combine(folder, baseName + extension);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        for (var i = 1; i < 10000; i++)
        {
            candidate = Path.Combine(folder, $"{baseName} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(folder, baseName + "_" + Guid.NewGuid().ToString("N")[..8] + extension);
    }

    private async Task SaveScreenshotAsync()
    {
        if (_isClosing)
        {
            return;
        }

        if (!_session.HasMedia || !_session.HasVideo)
        {
            ShowToast("There is no video frame to capture.");
            return;
        }

        var source = CurrentLocalSourcePath();
        var baseName = source is not null ? Path.GetFileNameWithoutExtension(source) : "spektor";
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "spektor";
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var fileBase = $"{baseName}_shot_{stamp}";
        var pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Spektor");

        var targets = new List<string>();
        var localFolder = CurrentLocalVideoFolder();
        if (localFolder is not null)
        {
            targets.Add(Path.Combine(localFolder, fileBase + ".png"));
        }

        targets.Add(Path.Combine(pictures, fileBase + ".png"));

        string? lastError = null;
        foreach (var preferred in targets)
        {
            var folder = Path.GetDirectoryName(preferred);
            if (string.IsNullOrEmpty(folder))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(folder);
                var target = UniqueFilePath(folder, fileBase, ".png");
                await _session.TakeScreenshotAsync(target);
                var savedPath = target;
                ShowToast("Screenshot taken", _settings.ScreenshotToastSeconds, "Open", () => _ = OpenScreenshotInViewerAsync(savedPath));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                lastError = ex.Message;
            }
        }

        ShowToast("The screenshot could not be saved." + (string.IsNullOrWhiteSpace(lastError) ? "" : " " + Shorten(lastError, 100)), 7);
    }

    /// <summary>Opens the saved screenshot in the image viewer window; video playback pauses so sound does not run under it.</summary>
    private async Task OpenScreenshotInViewerAsync(string path)
    {
        if (_isClosing)
        {
            return;
        }

        if (!File.Exists(path))
        {
            ShowToast("The screenshot is no longer at that location.");
            return;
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

        (Application.Current as App)?.ShowImageViewer(new[] { path }, activate: true);
    }

    private static BitmapSource? LoadFrozenBitmap(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
            {
                return null;
            }

            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private async Task CopyScreenshotAsync()
    {
        if (_isClosing)
        {
            return;
        }

        if (!_session.HasMedia || !_session.HasVideo)
        {
            ShowToast("There is no video frame to capture.");
            return;
        }

        string? tempFile = null;
        try
        {
            var folder = Path.Combine(Path.GetTempPath(), "Spektor");
            Directory.CreateDirectory(folder);
            tempFile = UniqueFilePath(folder, "shot_" + Guid.NewGuid().ToString("N")[..10], ".png");
            await _session.TakeScreenshotAsync(tempFile);
            var bitmap = LoadFrozenBitmap(tempFile);
            if (bitmap is null)
            {
                ShowToast("The screenshot could not be read.");
                return;
            }

            try
            {
                Clipboard.SetImage(bitmap);
            }
            catch (COMException)
            {
                ShowToast("The clipboard is busy. Try again.");
                return;
            }

            ShowToast("Screenshot copied to the clipboard.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or ExternalException)
        {
            ShowToast("The screenshot could not be copied: " + Shorten(ex.Message, 100), 7);
        }
        finally
        {
            if (tempFile is not null)
            {
                try
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    // =====================================================================
    // A–B loop markers (keys are handled in Window_PreviewKeyDown)
    // =====================================================================

    private void UpdateLoopMarkers()
    {
        if (Timeline is null)
        {
            return;
        }

        Timeline.LoopA = _session.LoopA;
        Timeline.LoopB = _session.LoopB;
    }

    // =====================================================================
    // Chapters
    // =====================================================================

    private void UpdateChaptersUi()
    {
        if (Timeline is null || ChaptersButton is null)
        {
            return;
        }

        var chapters = _session.Chapters;
        Timeline.Chapters = chapters;
        EditorTimeline.Chapters = chapters;
        ChaptersButton.Visibility = chapters.Count > 0 && !_editorActive ? Visibility.Visible : Visibility.Collapsed;
        if (chapters.Count == 0 && ChaptersPopup.IsOpen)
        {
            ChaptersPopup.IsOpen = false;
        }
    }

    private void ChaptersButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorActive || _session.Chapters.Count == 0)
        {
            return;
        }

        if (ChaptersPopup.IsOpen)
        {
            ChaptersPopup.IsOpen = false;
            FocusKeyboardSurface();
            return;
        }

        BuildChaptersList();
        PositionPopupAbove(ChaptersPopup, ChaptersButton, 330 + 44);
        ChaptersPopup.IsOpen = true;
    }

    private void BuildChaptersList()
    {
        ChaptersList.Children.Clear();
        var chapters = _session.Chapters.ToList();
        if (chapters.Count == 0)
        {
            return;
        }

        var currentIndex = -1;
        for (var i = 0; i < chapters.Count; i++)
        {
            if (chapters[i].StartSeconds <= _session.Position + 0.25)
            {
                currentIndex = i;
            }
        }

        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            var isCurrent = i == currentIndex;
            var title = string.IsNullOrWhiteSpace(chapter.Title)
                ? "Chapter " + (i + 1).ToString(CultureInfo.InvariantCulture)
                : chapter.Title.Trim();

            var row = new Button
            {
                Style = (Style)FindResource("PopoverRowButton"),
                Tag = chapter.StartSeconds,
                ToolTip = "Jump to " + title
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource(isCurrent ? "SignalLightBrush" : "PaperBrush"),
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal
            };
            Grid.SetColumn(titleText, 0);
            grid.Children.Add(titleText);

            var timeText = new TextBlock
            {
                Text = FormatTime(chapter.StartSeconds),
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5,
                Foreground = (Brush)FindResource("AshBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            Grid.SetColumn(timeText, 1);
            grid.Children.Add(timeText);

            row.Content = grid;
            row.Click += ChapterRow_Click;
            ChaptersList.Children.Add(row);
        }
    }

    private async void ChapterRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: double seconds } || !_session.HasMedia)
        {
            return;
        }

        ChaptersPopup.IsOpen = false;
        FocusKeyboardSurface();
        await _session.SeekAbsoluteAsync(seconds);
    }

    // =====================================================================
    // Repeat and shuffle
    // =====================================================================

    private void UpdateQueueModeUi()
    {
        if (QueueRepeatText is null || QueueShuffleButton is null)
        {
            return;
        }

        QueueRepeatText.Text = _session.RepeatMode switch
        {
            RepeatMode.All => "Repeat: all",
            RepeatMode.One => "Repeat: one",
            _ => "Repeat: off"
        };
        QueueShuffleButton.IsChecked = _session.Shuffle;
        var hasQueue = _session.QueueCount > 0;
        QueueRepeatButton.IsEnabled = hasQueue;
        QueueShuffleButton.IsEnabled = _session.QueueCount > 1;
        QueueRepeatButton.ToolTip = "Repeat the queue: off → all → one" + (hasQueue ? "" : " (add items to the queue first)");
        QueueShuffleButton.ToolTip = "Play queue items in random order (automatic advance only)";
    }

    private void Session_QueueModeChanged(object? sender, EventArgs e)
    {
        UpdateQueueModeUi();
        _ = PersistQueueModeAsync();
    }

    private async Task PersistQueueModeAsync()
    {
        var repeat = _session.RepeatMode.ToSettingValue();
        if (string.Equals(_settings.RepeatMode, repeat, StringComparison.Ordinal) && _settings.ShuffleQueue == _session.Shuffle)
        {
            return;
        }

        _settings.RepeatMode = repeat;
        _settings.ShuffleQueue = _session.Shuffle;
        await SaveSettingsQuietlyAsync();
    }

    private void QueueRepeatButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        if (_session.QueueCount == 0 || _editorActive)
        {
            return;
        }

        _session.CycleRepeatMode();
    }

    private void QueueShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        if (_session.QueueCount < 2 || _editorActive)
        {
            return;
        }

        _session.ToggleShuffle();
    }

    // =====================================================================
    // Audio popover sound tools
    // =====================================================================

    private void UpdateAudioToolsUi()
    {
        _audioToolsSyncing = true;
        try
        {
            var preset = AudioFilters.ParsePreset(_settings.AudioEqPreset);
            var key = AudioFilters.PresetToSetting(preset);
            AudioEqBox.SelectedItem = _audioEqOptions.FirstOrDefault(o => o.Value == key) ?? _audioEqOptions[0];
            AudioNormalizeCheck.IsChecked = _settings.AudioNormalize;
        }
        finally
        {
            _audioToolsSyncing = false;
        }
    }

    private async void AudioEqBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _audioToolsSyncing || _settings is null)
        {
            return;
        }

        if (AudioEqBox.SelectedItem is not AudioEqOption option)
        {
            return;
        }

        var preset = AudioFilters.PresetToSetting(AudioFilters.ParsePreset(option.Value));
        if (string.Equals(_settings.AudioEqPreset, preset, StringComparison.Ordinal))
        {
            return;
        }

        _settings.AudioEqPreset = preset;
        await _session.SetAudioEqAsync(preset);
        await SaveSettingsQuietlyAsync();
    }

    private async void AudioNormalizeCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _audioToolsSyncing || _settings is null)
        {
            return;
        }

        var normalize = AudioNormalizeCheck.IsChecked == true;
        if (_settings.AudioNormalize == normalize)
        {
            return;
        }

        _settings.AudioNormalize = normalize;
        await _session.SetAudioNormalizeAsync(normalize);
        await SaveSettingsQuietlyAsync();
    }

    // =====================================================================
    // Subtitle timing lane and synced SRT export
    // =====================================================================

    private void HideSubtitleLane()
    {
        _laneGeneration++;
        CancelAndDispose(ref _laneParseCts);
        _laneCues = Array.Empty<SubtitleCue>();
        if (SubtitleLaneControl is null)
        {
            return;
        }

        SubtitleLaneControl.Cues = Array.Empty<SubtitleCue>();
        SubtitleLaneControl.Visibility = Visibility.Collapsed;
        UpdateSubtitleExportButton();
    }

    private async Task RefreshSubtitleLaneAsync()
    {
        if (SubtitleLaneControl is null)
        {
            return;
        }

        var generation = ++_laneGeneration;
        CancelAndDispose(ref _laneParseCts);

        var path = _session.ActiveSubtitlePath;
        if (_editorActive || string.IsNullOrWhiteSpace(path) || !_session.HasMedia)
        {
            _laneCues = Array.Empty<SubtitleCue>();
            SubtitleLaneControl.Cues = Array.Empty<SubtitleCue>();
            SubtitleLaneControl.Visibility = Visibility.Collapsed;
            UpdateSubtitleExportButton();
            return;
        }

        var cts = new CancellationTokenSource();
        _laneParseCts = cts;
        IReadOnlyList<SubtitleCue> cues;
        try
        {
            cues = await SubtitleCueService.ParseFileAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            cues = Array.Empty<SubtitleCue>();
        }

        if (cts.IsCancellationRequested || generation != _laneGeneration || _isClosing)
        {
            return;
        }

        if (!SubtitleCueService.IsSamePath(path, _session.ActiveSubtitlePath))
        {
            return;
        }

        _laneCues = cues;
        SubtitleLaneControl.Cues = cues;
        SubtitleLaneControl.Duration = _session.Duration;
        SubtitleLaneControl.DelaySeconds = _session.SubDelay;
        var show = cues.Count > 0 && _session.Duration > 0.05 && !_editorActive && !_isMini && _session.HasMedia;
        SubtitleLaneControl.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateSubtitleExportButton();
    }

    private void SyncSubtitleLaneDelay()
    {
        if (SubtitleLaneControl is null)
        {
            return;
        }

        SubtitleLaneControl.DelaySeconds = _session.SubDelay;
        SubtitleLaneControl.Duration = _session.Duration;
    }

    private void UpdateSubtitleExportButton()
    {
        if (SubtitleExportButton is null)
        {
            return;
        }

        var ready = _session.ActiveSubtitlePath is not null && _laneCues.Count > 0 && !_editorActive;
        SubtitleExportButton.IsEnabled = ready;
        SubtitleExportButton.ToolTip = ready
            ? "Save this subtitle file as a new .srt with the current delay applied. The original subtitle file is not changed."
            : "Available for .srt and .vtt subtitle files only.";
    }

    private void SubtitleLane_DelayChangeRequested(object? sender, (double Delay, bool Final) e)
    {
        if (_editorActive)
        {
            return;
        }

        _ = ApplySubtitleLaneDelayAsync(e.Delay, e.Final);
    }

    private async Task ApplySubtitleLaneDelayAsync(double delay, bool final)
    {
        if (!_session.HasMedia)
        {
            return;
        }

        await _session.SetSubDelayAsync(delay);
        if (final)
        {
            SyncSubtitleLaneDelay();
        }
    }

    private async void SubtitleLane_DelayResetRequested(object? sender, EventArgs e)
    {
        if (!_session.HasMedia || _editorActive)
        {
            return;
        }

        await _session.SetSubDelayAsync(0);
        SyncSubtitleLaneDelay();
    }

    private async void SubtitleExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorActive || !_session.HasMedia)
        {
            return;
        }

        var sourcePath = _session.ActiveSubtitlePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            ShowToast("The subtitle file could not be read.");
            return;
        }

        IReadOnlyList<SubtitleCue> fresh;
        try
        {
            fresh = await SubtitleCueService.ParseFileAsync(sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            fresh = Array.Empty<SubtitleCue>();
        }

        if (fresh.Count == 0)
        {
            ShowToast("The subtitle file could not be read.");
            return;
        }

        var shifted = SubtitleCueService.Shift(fresh, _session.SubDelay);
        if (shifted.Count == 0)
        {
            ShowToast("No subtitle cues remain after the delay.");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export synced subtitles",
            Filter = "SubRip subtitle (*.srt)|*.srt",
            DefaultExt = ".srt",
            AddExtension = true,
            FileName = SubtitleCueService.DefaultExportFileName(sourcePath)
        };

        var startFolder = ExportPaths.EnsureExports(_settings.ExportFolder);
        if (string.IsNullOrEmpty(startFolder) || !Directory.Exists(startFolder))
        {
            startFolder = CurrentLocalVideoFolder();
        }

        if (string.IsNullOrEmpty(startFolder) || !Directory.Exists(startFolder))
        {
            startFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        if (!string.IsNullOrEmpty(startFolder) && Directory.Exists(startFolder))
        {
            dialog.InitialDirectory = startFolder;
        }

        if (dialog.ShowDialog(this) != true)
        {
            FocusKeyboardSurface();
            return;
        }

        var target = dialog.FileName;
        if (SubtitleCueService.IsSamePath(target, sourcePath))
        {
            ShowToast("Choose a different file name. The original subtitle file is not changed.", 6);
            FocusKeyboardSurface();
            return;
        }

        var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var bytes = SubtitleCueService.FormatSrtUtf8(shifted);
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, target, overwrite: true);
            ShowToast("Synced subtitles saved: " + target, 6);
            CcToggle.IsChecked = false;
            FocusKeyboardSurface();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
            }

            ShowToast("The subtitle file could not be saved: " + Shorten(ex.Message, 110), 8);
            FocusKeyboardSurface();
        }
    }

    // =====================================================================
    // Hover frame preview and storyboard strip
    // =====================================================================

    private bool CanShowHoverPreview =>
        _settings.ShowSeekPreview &&
        !_editorActive &&
        _session.HasMedia &&
        _session.HasVideo &&
        _session.Duration > 0.05 &&
        !_isMini;

    private void SetupPreviewForCurrentMedia()
    {
        if (_framePreview is null)
        {
            return;
        }

        _framePreview.FfmpegPath = _binaries.HasFfmpeg ? _binaries.FfmpegPath : null;
        var source = _session.GetPreviewSource();
        if (!_session.HasMedia || !_session.HasVideo || source is null || _editorActive)
        {
            _framePreview.Clear();
        }
        else
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{source.InputPath}|{source.IsRemote}|{_session.Duration:0.###}");
            _framePreview.SetMedia(key, source.InputPath, source.Headers, source.IsRemote, _session.Duration, available: true);
        }

        HideHoverPreview();
        RefreshStoryboardAsync();
        _ = RefreshSubtitleLaneAsync();
    }

    private void OnMediaResetTools()
    {
        HideHoverPreview();
        CancelStoryboard();
        StoryboardStrip.Clear();
        StoryboardStrip.Visibility = Visibility.Collapsed;
        if (!_session.HasMedia)
        {
            _framePreview.Clear();
            HideSubtitleLane();
        }
    }

    private void Timeline_HoverChapterChanged(object? sender, MediaChapter? chapter)
    {
        SetHoverChapterLabel(chapter);
    }

    /// <summary>Shows the hovered chapter name in the seek preview popup, or hides the line.</summary>
    private void SetHoverChapterLabel(MediaChapter? chapter)
    {
        if (SeekPreviewChapter is null)
        {
            return;
        }

        var title = (chapter?.Title ?? "").Trim();
        if (title.Length == 0)
        {
            SeekPreviewChapter.Text = "";
            SeekPreviewChapter.Visibility = Visibility.Collapsed;
            return;
        }

        SeekPreviewChapter.Text = title;
        SeekPreviewChapter.Visibility = Visibility.Visible;
    }

    private void Timeline_HoverTimeChanged(object? sender, SeekBarEventArgs? e)
    {
        if (e is null || _editorActive || !CanShowHoverPreview)
        {
            HideHoverPreview();
            return;
        }

        ShowHoverPreview(e.Seconds);
    }

    private void ShowHoverPreview(double seconds)
    {
        if (!CanShowHoverPreview || SeekPreviewPopup is null)
        {
            return;
        }

        var duration = _session.Duration;
        var clamped = Math.Clamp(seconds, 0, duration);
        var bucket = StoryboardPlan.QuantizeTime(clamped, duration);
        SeekPreviewTime.Text = FormatHoverTime(clamped);
        Timeline.ShowHoverTimeTooltip = false;

        var pointerX = Mouse.GetPosition(Timeline).X;
        var boxWidth = 182.0;
        var boxHeight = 129.0;
        if (SeekPreviewPopup.Child is FrameworkElement box)
        {
            // Measure so the box follows the chapter line, then drop the transparent margin around it.
            box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            boxWidth = Math.Max(1, box.DesiredSize.Width - box.Margin.Left - box.Margin.Right);
            boxHeight = Math.Max(1, box.DesiredSize.Height - box.Margin.Top - box.Margin.Bottom);
        }

        var (left, top) = HoverPreviewPlacement.ComputeBoxOffset(pointerX, Timeline.ActualWidth, boxWidth, boxHeight);
        var dpi = VisualTreeHelper.GetDpi(Timeline);
        var origin = Timeline.PointToScreen(new Point(0, 0));
        var (screenX, screenY) = HoverPreviewPlacement.ToScreenDip(origin.X, origin.Y, dpi.DpiScaleX, dpi.DpiScaleY, left, top);
        // Absolute placement puts the popup box at these screen points, so the Windows handedness
        // setting (menu drop alignment) and the monitor scale cannot shift it away from the pointer.
        SeekPreviewPopup.PlacementTarget = Timeline;
        SeekPreviewPopup.Placement = PlacementMode.Absolute;
        SeekPreviewPopup.HorizontalOffset = screenX;
        SeekPreviewPopup.VerticalOffset = screenY;
        if (!SeekPreviewPopup.IsOpen)
        {
            SeekPreviewPopup.IsOpen = true;
        }

        if (Math.Abs(bucket - _hoverBucketSeconds) < 0.001 && SeekPreviewImage.Source is not null)
        {
            return;
        }

        _hoverBucketSeconds = bucket;
        var generation = ++_hoverGeneration;
        CancelAndDispose(ref _hoverCts);

        SeekPreviewImage.Source = null;
        SeekPreviewImage.Visibility = Visibility.Collapsed;
        if (!_framePreview.CanExtract)
        {
            SeekPreviewPlaceholder.Text = "Preview needs ffmpeg";
            SeekPreviewPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        SeekPreviewPlaceholder.Text = "…";
        SeekPreviewPlaceholder.Visibility = Visibility.Visible;
        _ = LoadHoverFrameAsync(bucket, generation, cts);
    }

    private async Task LoadHoverFrameAsync(double bucket, int generation, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(80, cts.Token);
            if (cts.IsCancellationRequested || generation != _hoverGeneration || _editorActive)
            {
                return;
            }

            var frame = await _framePreview.GetFrameAsync(bucket, 168, cts.Token);
            if (cts.IsCancellationRequested || generation != _hoverGeneration || _isClosing)
            {
                return;
            }

            if (frame is not null)
            {
                SeekPreviewImage.Source = frame;
                SeekPreviewImage.Visibility = Visibility.Visible;
                SeekPreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
            else
            {
                SeekPreviewPlaceholder.Text = "No preview";
                SeekPreviewPlaceholder.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            if (generation == _hoverGeneration)
            {
                SeekPreviewPlaceholder.Text = "No preview";
                SeekPreviewPlaceholder.Visibility = Visibility.Visible;
            }
        }
    }

    private static string FormatHoverTime(double seconds)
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

    private void HideHoverPreview()
    {
        _hoverGeneration++;
        _hoverBucketSeconds = -1;
        Timeline?.ResetHoverChapter();
        SetHoverChapterLabel(null);
        CancelAndDispose(ref _hoverCts);
        if (SeekPreviewPopup is not null && SeekPreviewPopup.IsOpen)
        {
            SeekPreviewPopup.IsOpen = false;
        }

        if (Timeline is not null)
        {
            Timeline.ShowHoverTimeTooltip = true;
        }
    }

    private void CancelStoryboard()
    {
        _storyboardGeneration++;
        CancelAndDispose(ref _storyboardCts);
    }

    private void RefreshStoryboardAsync()
    {
        if (StoryboardStrip is null)
        {
            return;
        }

        CancelStoryboard();
        var show = _settings.ShowStoryboard &&
                   !_editorActive &&
                   _session.HasMedia &&
                   _session.HasVideo &&
                   _session.IsLocalPlayback &&
                   _session.Duration > 1.0 &&
                   _framePreview.CanExtract &&
                   !_isMini;

        if (!show)
        {
            StoryboardStrip.Clear();
            StoryboardStrip.Visibility = Visibility.Collapsed;
            return;
        }

        var width = Timeline.ActualWidth > 100 ? Timeline.ActualWidth : 600;
        var tiles = StoryboardPlan.Compute(_session.Duration, width);
        if (tiles.Count == 0)
        {
            StoryboardStrip.Clear();
            StoryboardStrip.Visibility = Visibility.Collapsed;
            return;
        }

        StoryboardStrip.SetTiles(tiles, _session.Duration);
        StoryboardStrip.Visibility = Visibility.Visible;

        var generation = _storyboardGeneration;
        var cts = new CancellationTokenSource();
        _storyboardCts = cts;
        _ = LoadStoryboardTilesAsync(tiles, generation, cts.Token);
    }

    private async Task LoadStoryboardTilesAsync(IReadOnlyList<StoryboardTile> tiles, int generation, CancellationToken token)
    {
        using var gate = new SemaphoreSlim(2, 2);
        var tasks = new List<Task>(tiles.Count);
        foreach (var tile in tiles)
        {
            var localTile = tile;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    if (token.IsCancellationRequested || generation != _storyboardGeneration)
                    {
                        return;
                    }

                    var frame = await _framePreview.GetFrameExactAsync(localTile.TimeSeconds, 160, token).ConfigureAwait(false);
                    if (frame is null || token.IsCancellationRequested || generation != _storyboardGeneration)
                    {
                        return;
                    }

                    await Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation == _storyboardGeneration && !_isClosing)
                        {
                            StoryboardStrip.SetFrame(localTile.Index, frame);
                        }
                    }), DispatcherPriority.Background);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or ObjectDisposedException)
                {
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnWindowResizedTools()
    {
        if (!IsLoaded)
        {
            return;
        }

        if (ChaptersPopup.IsOpen)
        {
            PositionPopupAbove(ChaptersPopup, ChaptersButton, 330 + 44);
        }

        if (_cheatSheetOpen)
        {
            RepositionCheatSheet();
        }

        if (_editorActive)
        {
            UpdateCropOverlay();
        }

        if (_storyboardResizeTimer is not null)
        {
            _storyboardResizeTimer.Stop();
            _storyboardResizeTimer.Start();
        }
    }

    private void OnWindowDeactivatedTools()
    {
        HideHoverPreview();
        if (ChaptersPopup is not null && ChaptersPopup.IsOpen)
        {
            ChaptersPopup.IsOpen = false;
        }

        if (_cheatSheetOpen)
        {
            CloseCheatSheet();
        }

        if (_editorActive)
        {
            // Keep the crop box until the window is active again so keyboard focus stays clear.
            if (CropOverlayPopup is not null && CropOverlayPopup.IsOpen)
            {
                CropOverlayPopup.IsOpen = false;
            }
        }
    }

    private void OnWindowActivatedTools()
    {
        if (_editorActive)
        {
            UpdateCropOverlay();
        }
    }

    // =====================================================================
    // Recent / Continue page
    // =====================================================================

    private void OnTitleStateChanged()
    {
        if (_isClosing || !_uiReady)
        {
            return;
        }

        UpdateJumpList();
        if (_overlayMode == OverlayMode.Idle && IdlePanel.Visibility == Visibility.Visible)
        {
            UpdateIdleRecentUi();
        }
    }

    private void UpdateIdleRecentUi()
    {
        if (IdleEmptyPanel is null || IdleRecentPanel is null)
        {
            return;
        }

        var recent = _settings.RememberPlaybackState ? _titleState.GetRecent() : Array.Empty<TitleStateEntry>();
        if (recent.Count == 0)
        {
            IdleEmptyPanel.Visibility = Visibility.Visible;
            IdleRecentPanel.Visibility = Visibility.Collapsed;
            RecentCardsPanel.Children.Clear();
            return;
        }

        IdleEmptyPanel.Visibility = Visibility.Collapsed;
        IdleRecentPanel.Visibility = Visibility.Visible;

        var hasResumable = recent.Any(entry => TitleStateService.ResumableSeconds(entry) is not null);
        IdleRecentHeading.Text = hasResumable ? "Continue watching" : "Recent";
        RecentShowAllButton.Visibility = recent.Count > 8 && !_recentShowAll ? Visibility.Visible : Visibility.Collapsed;

        var limit = _recentShowAll ? TitleStateService.MaxRecentOnPage : 8;
        var items = recent.Take(limit).ToList();

        _recentGeneration++;
        var generation = _recentGeneration;
        CancelAndDispose(ref _recentCts);
        var cts = new CancellationTokenSource();
        _recentCts = cts;

        RecentCardsPanel.Children.Clear();
        foreach (var entry in items)
        {
            RecentCardsPanel.Children.Add(BuildRecentCard(entry, generation, cts.Token));
        }
    }

    private FrameworkElement BuildRecentCard(TitleStateEntry entry, int generation, CancellationToken token)
    {
        var isLocal = entry.IsLocal;
        var fullPath = entry.Location;
        var missing = isLocal && (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath));
        var paper = (Brush)FindResource("PaperBrush");
        var fog = (Brush)FindResource("FogBrush");
        var ash = (Brush)FindResource("AshBrush");
        var signal = (Brush)FindResource("SignalBrush");
        var slate = (Brush)FindResource("SlateBrush");
        var graphite = (Brush)FindResource("GraphiteBrush");

        var card = new Border
        {
            Width = 208,
            Margin = new Thickness(6),
            Background = graphite,
            BorderBrush = slate,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Cursor = Cursors.Hand,
            Tag = entry,
            ToolTip = string.IsNullOrWhiteSpace(entry.Location) ? entry.Title : entry.Location,
            Opacity = missing ? 0.55 : 1.0
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(117) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.Child = grid;

        // Thumbnail with the brand mark as the fallback.
        var imageFrame = new Border
        {
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x15, 0x1A)),
            ClipToBounds = true
        };
        var imageGrid = new Grid();
        var fallback = new Image
        {
            Source = (ImageSource)FindResource("BrandMarkImage"),
            Width = 42,
            Height = 42,
            Opacity = 0.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var thumb = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        imageGrid.Children.Add(fallback);
        imageGrid.Children.Add(thumb);
        imageFrame.Child = imageGrid;
        Grid.SetRow(imageFrame, 0);
        grid.Children.Add(imageFrame);

        // Remove button in the top-right corner.
        var remove = new Button
        {
            Content = "×",
            Width = 22,
            Height = 22,
            FontSize = 13,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 5, 0),
            Style = (Style)FindResource("TransportButton"),
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x10, 0x12, 0x16)),
            ToolTip = "Remove from recent",
            Tag = entry.Key,
            Visibility = Visibility.Collapsed
        };
        remove.Click += RecentRemove_Click;
        Grid.SetRow(remove, 0);
        grid.Children.Add(remove);

        // Trash button next to it deletes the local file from disk (Undo toast). Links have no file.
        Button? deleteFile = null;
        if (isLocal && !missing)
        {
            deleteFile = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 31, 0),
                Style = (Style)FindResource("TransportButton"),
                Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x10, 0x12, 0x16)),
                ToolTip = "Delete this file from disk (Undo is offered for a few seconds)",
                Tag = entry,
                Visibility = Visibility.Collapsed,
                Content = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource("IconTrash"),
                    Style = (Style)FindResource("IconStroke"),
                    StrokeThickness = 1.4,
                    Width = 13,
                    Height = 13
                }
            };
            deleteFile.Click += RecentDelete_Click;
            Grid.SetRow(deleteFile, 0);
            grid.Children.Add(deleteFile);
        }

        var hoverButtons = deleteFile is null ? new[] { remove } : new[] { remove, deleteFile };
        card.MouseEnter += (_, _) =>
        {
            foreach (var button in hoverButtons)
            {
                button.Visibility = Visibility.Visible;
            }
        };
        card.MouseLeave += (_, _) =>
        {
            foreach (var button in hoverButtons)
            {
                button.Visibility = Visibility.Collapsed;
            }
        };

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Title) ? (isLocal ? Path.GetFileName(entry.Location) : entry.Location) : entry.Title,
            Foreground = paper,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 8, 10, 0),
            ToolTip = entry.Title
        };
        Grid.SetRow(title, 1);
        grid.Children.Add(title);

        string sourceLabel;
        if (isLocal)
        {
            sourceLabel = "Local file";
        }
        else
        {
            var host = HostOf(entry.Location);
            sourceLabel = string.IsNullOrWhiteSpace(host) ? "Link" : host;
        }

        var source = new TextBlock
        {
            Text = missing ? "File not found · " + sourceLabel : sourceLabel,
            Foreground = missing ? (Brush)FindResource("ErrorBrush") : ash,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 2, 10, 8)
        };
        Grid.SetRow(source, 2);
        grid.Children.Add(source);

        var resume = TitleStateService.ResumableSeconds(entry);
        if (resume is not null && entry.DurationSeconds is > 0)
        {
            var duration = entry.DurationSeconds.Value;
            var fraction = Math.Clamp(resume.Value / duration, 0, 1);
            var progressRow = new Grid { Margin = new Thickness(10, 0, 10, 9) };
            progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bar = new ProgressBar
            {
                Height = 4,
                Minimum = 0,
                Maximum = 100,
                Value = fraction * 100.0,
                Foreground = signal,
                Background = slate,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(bar, 0);
            progressRow.Children.Add(bar);

            var remaining = TimeSpan.FromSeconds(Math.Max(0, duration - resume.Value));
            var remainingText = new TextBlock
            {
                Text = string.Create(CultureInfo.InvariantCulture, $"{(remaining.TotalHours >= 1 ? $"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}" : $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}")} left"),
                Foreground = fog,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(remainingText, 1);
            progressRow.Children.Add(remainingText);
            Grid.SetRow(progressRow, 3);
            grid.Children.Add(progressRow);
        }
        else
        {
            var finished = new TextBlock
            {
                Text = "Finished",
                Foreground = ash,
                FontSize = 10.5,
                Margin = new Thickness(10, 0, 10, 9)
            };
            Grid.SetRow(finished, 3);
            grid.Children.Add(finished);
        }

        card.MouseLeftButtonDown += RecentCard_MouseLeftButtonDown;

        if (isLocal && !missing)
        {
            _ = LoadRecentCardThumbnailAsync(entry, thumb, fallback, generation, token);
        }
        else if (!isLocal && !string.IsNullOrWhiteSpace(entry.ThumbnailUrl))
        {
            _ = LoadRecentCardLinkThumbnailAsync(entry.ThumbnailUrl!, thumb, fallback, generation, token);
        }

        return card;
    }

    private async Task LoadRecentCardThumbnailAsync(TitleStateEntry entry, Image thumb, Image fallback, int generation, CancellationToken token)
    {
        try
        {
            var info = new FileInfo(entry.Location);
            var clip = new CaptureClip(info.FullName, info.Name, info.LastWriteTimeUtc, info.Length);
            var bitmap = await LibraryService.LoadThumbnailAsync(clip, _binaries, token);
            if (bitmap is null || token.IsCancellationRequested || generation != _recentGeneration || _isClosing)
            {
                return;
            }

            thumb.Source = bitmap;
            thumb.Visibility = Visibility.Visible;
            fallback.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
        }
    }

    private async Task LoadRecentCardLinkThumbnailAsync(string url, Image thumb, Image fallback, int generation, CancellationToken token)
    {
        try
        {
            var bitmap = await DownloadBitmapAsync(url, token);
            if (bitmap is null || token.IsCancellationRequested || generation != _recentGeneration || _isClosing)
            {
                return;
            }

            thumb.Source = bitmap;
            thumb.Visibility = Visibility.Visible;
            fallback.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or NotSupportedException or InvalidOperationException)
        {
        }
    }

    private async void RecentCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || sender is not FrameworkElement { Tag: TitleStateEntry entry })
        {
            return;
        }

        if (entry.IsLocal && (string.IsNullOrWhiteSpace(entry.Location) || !File.Exists(entry.Location)))
        {
            ShowToast("File not found");
            return;
        }

        if (_editorActive)
        {
            return;
        }

        FocusKeyboardSurface();
        await PlayInputsAsync(new[] { entry.Location }, CurrentHeaders(), resetHeadersAfterSubmit: true);
    }

    private async void RecentDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TitleStateEntry entry })
        {
            e.Handled = true;
            await DeleteLocalFileAsync(entry.Location);
        }
    }

    private void RecentRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        _titleState.RemoveRecent(key);
        _ = SaveTitleStateSafeAsync();
        FocusKeyboardSurface();
    }

    private async void RecentShowAllButton_Click(object sender, RoutedEventArgs e)
    {
        _recentShowAll = true;
        UpdateIdleRecentUi();
        await Task.CompletedTask;
    }

    private async void ClearRecentButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        var confirm = MessageBox.Show(
            this,
            "This removes every item from the recent list and clears all saved playback positions. Files on disk are not changed.",
            "Clear recent?",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        _titleState.ClearRecent();
        _recentShowAll = false;
        UpdateIdleRecentUi();
        ShowToast("Recent list cleared.");
        await SaveTitleStateSafeAsync();
    }

    private async Task SaveTitleStateSafeAsync()
    {
        try
        {
            await _titleState.SaveAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // =====================================================================
    // Mouse wheel actions
    // =====================================================================

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_editorActive || _isClosing || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (IsInsideElement(source, SubtitleLaneControl))
        {
            // The subtitle lane is for horizontal dragging only; the wheel does nothing there.
            e.Handled = true;
            return;
        }

        if (IsInsideElement(source, Timeline) || IsInsideElement(source, StoryboardStrip))
        {
            ApplyWheelAction(_settings.WheelOnTimeline, e.Delta);
            e.Handled = true;
        }
    }

    private void OnVideoMouseWheel(int delta)
    {
        if (_isClosing || _editorActive || delta == 0)
        {
            return;
        }

        ApplyWheelAction(_settings.WheelOnVideo, delta);
    }

    private void ApplyWheelAction(string setting, int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var direction = delta > 0 ? 1 : -1;
        if (string.Equals(setting, "Volume", StringComparison.OrdinalIgnoreCase))
        {
            if (_session.HasMedia || _session.Volume > 0)
            {
                _ = _session.ChangeVolumeAsync(direction * 5);
            }
        }
        else if (string.Equals(setting, "Seek", StringComparison.OrdinalIgnoreCase))
        {
            if (_session.HasMedia && !_session.IsLoadingMedia)
            {
                _ = SkipAsync(direction * _skipSeconds, showIndicator: true);
            }
        }
    }

    // =====================================================================
    // Global media keys
    // =====================================================================

    private void ApplyGlobalMediaKeys()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (_globalKeysRegistered && _globalKeysHwnd == hwnd && _settings.GlobalMediaKeys)
        {
            return;
        }

        UnregisterGlobalKeys();
        if (!_settings.GlobalMediaKeys)
        {
            return;
        }

        _globalKeysHwnd = hwnd;
        _globalKeysRegistered = true;
        TryRegisterHotKey(hwnd, HotKeyPlayPause, VkPlayPause);
        TryRegisterHotKey(hwnd, HotKeyStop, VkStop);
        TryRegisterHotKey(hwnd, HotKeyNext, VkNext);
        TryRegisterHotKey(hwnd, HotKeyPrevious, VkPrevious);
    }

    private static void TryRegisterHotKey(IntPtr hwnd, int id, uint vk)
    {
        try
        {
            // Best effort: another app or Windows may already own the key.
            _ = RegisterHotKey(hwnd, id, ModNoRepeat, vk);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void UnregisterGlobalKeys()
    {
        if (!_globalKeysRegistered)
        {
            return;
        }

        var hwnd = _globalKeysHwnd;
        _globalKeysRegistered = false;
        _globalKeysHwnd = IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        foreach (var id in new[] { HotKeyPlayPause, HotKeyStop, HotKeyNext, HotKeyPrevious })
        {
            try
            {
                _ = UnregisterHotKey(hwnd, id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private async Task HandleGlobalHotKeyAsync(int id)
    {
        if (_isClosing)
        {
            return;
        }

        if (id == HotKeyPlayPause)
        {
            if (_editorActive)
            {
                await ToggleEditorPlayPauseAsync();
                return;
            }

            if (_session.HasMedia)
            {
                if (_session.IsEnded)
                {
                    await ReplayFromEndAsync();
                }
                else
                {
                    await _session.CyclePauseAsync();
                }
            }

            return;
        }

        if (_editorActive)
        {
            return;
        }

        switch (id)
        {
            case HotKeyStop:
                if (_session.HasMedia)
                {
                    await StopPlaybackAsync();
                }

                break;

            case HotKeyNext:
                await _session.PlayNextAsync();
                break;

            case HotKeyPrevious:
                await _session.PlayPreviousAsync();
                break;
        }
    }

    // =====================================================================
    // Keyboard cheat sheet
    // =====================================================================

    private void CheatSheetOpen_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        OpenCheatSheet();
    }

    private void CheatSheetClose_Click(object sender, RoutedEventArgs e)
    {
        CloseCheatSheet();
        FocusKeyboardSurface();
    }

    private void ToggleCheatSheet()
    {
        if (_cheatSheetOpen)
        {
            CloseCheatSheet();
        }
        else
        {
            OpenCheatSheet();
        }
    }

    private void OpenCheatSheet()
    {
        if (_cheatSheetOpen || _isClosing || _isMini || CheatSheetPopup is null)
        {
            return;
        }

        BuildCheatSheetContent();
        _cheatSheetOpen = true;
        if (_editorActive)
        {
            UpdateCropOverlay();
        }

        CheatSheetPopup.PlacementTarget = ViewportContainer;
        CheatSheetPopup.Placement = PlacementMode.Center;
        CheatSheetPopup.HorizontalOffset = 0;
        CheatSheetPopup.VerticalOffset = 0;
        CheatSheetPopup.IsOpen = true;
    }

    private void CloseCheatSheet()
    {
        var wasOpen = _cheatSheetOpen;
        _cheatSheetOpen = false;
        if (CheatSheetPopup is not null && CheatSheetPopup.IsOpen)
        {
            CheatSheetPopup.IsOpen = false;
        }

        if (wasOpen && _editorActive)
        {
            UpdateCropOverlay();
        }
    }

    private void RepositionCheatSheet()
    {
        if (!_cheatSheetOpen || CheatSheetPopup is null)
        {
            return;
        }

        // Reset the placement target so WPF centers the open popup again on the viewport.
        CheatSheetPopup.PlacementTarget = null;
        CheatSheetPopup.PlacementTarget = ViewportContainer;
        CheatSheetPopup.Placement = PlacementMode.Center;
        CheatSheetPopup.HorizontalOffset = 0;
        CheatSheetPopup.VerticalOffset = 0;
    }

    private void BuildCheatSheetContent()
    {
        CheatSheetContent.Children.Clear();
        CheatSheetTitle.Text = _editorActive ? "Editor shortcuts" : "Keyboard shortcuts";

        if (_editorActive)
        {
            AddCheatGroup("Playback", new[]
            {
                ("Space", "Play / Pause"),
                ("← / →", "Skip back / forward"),
                (", / .", "Frame back / forward"),
                ("↑ / ↓", "Volume ±5%"),
                ("M", "Mute"),
                ("Home / End", "Start / End"),
                ("? / F1", "This cheat sheet")
            });
            AddCheatGroup("Editor mode", new[]
            {
                ("I", "Set the selected clip's start at the playhead"),
                ("O", "Set the selected clip's end at the playhead"),
                ("N", "New clip around the playhead"),
                ("S", "Split the selected clip or main-video part"),
                ("P", "Preview loop on / off"),
                ("Delete", "Delete the selected clip, main-video part or layer"),
                ("Ctrl+C / Ctrl+V / Ctrl+X", "Copy, paste or cut the selected clip or layer"),
                ("Ctrl+Z / Ctrl+Y", "Undo / redo the last editor change"),
                ("+ / -", "Zoom the timeline"),
                ("0", "Fit the whole video"),
                ("Ctrl+wheel", "Zoom at the cursor"),
                ("Wheel", "Scroll the timeline"),
                ("Esc", "Close the clip tool or popups, then clear the selection"),
                ("Alt+F4", "Exit or close (asks first if there is work)")
            });
            return;
        }

        AddCheatGroup("Playback", new[]
        {
            ("Space", "Play / Pause"),
            ("← / →", "Skip back / forward"),
            (", / .", "Frame back / forward"),
            ("↑ / ↓", "Volume ±5%"),
            ("M", "Mute"),
            ("Home", "Start from 0")
        });
        AddCheatGroup("Markers", new[]
        {
            ("A", "Set loop start A"),
            ("B", "Set loop end B"),
            ("X", "Clear A–B loop"),
            ("PageUp / PageDown", "Previous / next chapter"),
            ("S", "Save a PNG screenshot")
        });
        AddCheatGroup("Window", new[]
        {
            ("F", "Fullscreen on / off"),
            ("Esc", "Leave fullscreen or close a popup"),
            ("Ctrl+M", "Mini-player"),
            ("? / F1", "This cheat sheet")
        });
        AddCheatGroup("Using Spektor", new[]
        {
            ("Ctrl+O", "Open a file"),
            ("Ctrl+V", "Paste a link and play"),
            ("Wheel", "Volume or seek on the video and timeline (see Settings)")
        });
    }

    private void AddCheatGroup(string title, IReadOnlyList<(string Key, string Description)> rows)
    {
        var header = new TextBlock
        {
            Text = title,
            Foreground = (Brush)FindResource("SignalLightBrush"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, CheatSheetContent.Children.Count == 0 ? 0 : 12, 0, 5)
        };
        CheatSheetContent.Children.Add(header);

        foreach (var (key, description) in rows)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var keyBorder = new Border
            {
                Background = (Brush)FindResource("GraphiteBrush"),
                BorderBrush = (Brush)FindResource("SlateBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 3, 7, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            keyBorder.Child = new TextBlock
            {
                Text = key,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11,
                Foreground = (Brush)FindResource("PaperBrush")
            };
            Grid.SetColumn(keyBorder, 0);
            row.Children.Add(keyBorder);

            var label = new TextBlock
            {
                Text = description,
                Foreground = (Brush)FindResource("FogBrush"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            CheatSheetContent.Children.Add(row);
        }
    }
}
