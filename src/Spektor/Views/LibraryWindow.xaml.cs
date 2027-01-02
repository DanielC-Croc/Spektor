using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

public sealed class CaptureItem : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;

    public CaptureItem(CaptureClip clip)
    {
        Clip = clip;
    }

    public CaptureClip Clip { get; }
    public string FileName => Clip.FileName;
    public string FilePath => Clip.FilePath;

    public string DetailText
    {
        get
        {
            var size = Clip.SizeBytes >= 1024L * 1024L
                ? $"{Clip.SizeBytes / (1024.0 * 1024.0):0.0} MB"
                : $"{Math.Max(1, Clip.SizeBytes / 1024L)} KB";
            return $"{Clip.ModifiedUtc.ToLocalTime():MMM d, yyyy · HH:mm} · {size}";
        }
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Non-modal Library window: a playlist section for the current playback queue and a grid of
/// captures found in the capture folder with one cached thumbnail each. Hovering a card plays
/// the last 5 seconds of the clip (loaded on the spot, never cached). Cards can be dragged
/// into the playlist, and playlist rows can be dragged to reorder them.
/// </summary>
public partial class LibraryWindow : Window
{
    private const double HoverDelayMs = 220;
    private const double DragThreshold = 6;

    private readonly PlaybackSession _session;
    private readonly AppSettings _settings;
    private readonly BinaryResolution _binaries;
    private readonly Func<IReadOnlyList<string>, Task> _playInputsAsync;
    private readonly Func<string, Task> _captureFolderChangedAsync;
    private readonly Func<string, Task> _libraryViewChangedAsync;
    private readonly ObservableCollection<CaptureItem> _captures = new();
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _hoverTimer = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _thumbGate = new(2, 2);

    private CaptureItem? _hoverItem;
    private FrameworkElement? _hoverCard;
    private VideoHost? _hoverHost;
    private ClipPreviewPlayer? _preview;
    private long _hoverStartTick;
    private bool _hoverPreviewShown;
    private bool _hoverStarting;

    private bool _cardDragArmed;
    private CaptureItem? _cardDragItem;
    private FrameworkElement? _cardDragCard;
    private Point _cardDragStart;

    private double _lastScrollOffset;
    private bool _refreshing;
    private bool _closing;
    private string _viewMode = "Grid";

    public LibraryWindow(
        PlaybackSession session,
        AppSettings settings,
        BinaryResolution binaries,
        Func<IReadOnlyList<string>, Task> playInputsAsync,
        Func<string, Task> captureFolderChangedAsync,
        Func<string, Task> libraryViewChangedAsync)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        _session = session;
        _settings = settings.Clone();
        _binaries = binaries;
        _playInputsAsync = playInputsAsync;
        _captureFolderChangedAsync = captureFolderChangedAsync;
        _libraryViewChangedAsync = libraryViewChangedAsync;

        CapturesList.ItemsSource = _captures;
        CapturesListView.ItemsSource = _captures;
        ApplyViewMode(string.Equals(_settings.LibraryView, "List", StringComparison.OrdinalIgnoreCase) ? "List" : "Grid", persist: false);
        QueueListPanel.Session = _session;
        QueueListPanel.StatusSink = message => StatusText.Text = message;
        QueueListPanel.EmptyMessage = "Nothing queued yet. Drag a capture onto this playlist, or use Add files… / Add folder….";

        _refreshTimer.Interval = TimeSpan.FromSeconds(5);
        _refreshTimer.Tick += (_, _) => _ = RescanAsync();
        _session.QueueChanged += Session_QueueChanged;

        _hoverTimer.Interval = TimeSpan.FromMilliseconds(100);
        _hoverTimer.Tick += HoverTimer_Tick;

        Loaded += async (_, _) =>
        {
            RefreshQueue();
            _refreshTimer.Start();
            await RescanAsync();
        };
    }

    /// <summary>Keeps the open Library window in step with Settings changed in the main window.</summary>
    public void UpdateSettings(AppSettings settings)
    {
        var folder = settings.CaptureFolder;
        if (!string.Equals(_settings.CaptureFolder, folder, StringComparison.OrdinalIgnoreCase))
        {
            _settings.CaptureFolder = folder;
            if (IsLoaded && !_closing)
            {
                _ = RescanAsync();
            }
        }

        var view = string.Equals(settings.LibraryView, "List", StringComparison.OrdinalIgnoreCase) ? "List" : "Grid";
        _settings.LibraryView = view;
        if (!string.Equals(_viewMode, view, StringComparison.Ordinal) && IsLoaded && !_closing)
        {
            ApplyViewMode(view, persist: false);
        }
    }

    private void Session_QueueChanged(object? sender, EventArgs e)
    {
        if (_closing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(RefreshQueue), DispatcherPriority.Background);
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        if (_closing || !IsLoaded)
        {
            return;
        }

        RefreshQueue();
        _ = RescanAsync();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        StopHover();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _closing = true;
        _refreshTimer.Stop();
        _hoverTimer.Stop();
        _session.QueueChanged -= Session_QueueChanged;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        DisposePreview();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _ = RescanAsync();
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the capture folder",
            Multiselect = false
        };

        var current = LibraryService.ResolveCaptureFolder(_settings);
        try
        {
            if (Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
        }

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        _settings.CaptureFolder = dialog.FolderName;
        try
        {
            await _captureFolderChangedAsync(dialog.FolderName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "The capture folder could not be saved: " + ex.Message;
            return;
        }

        StopHover();
        DisposePreview();
        _captures.Clear();
        StatusText.Text = "Capture folder changed to " + dialog.FolderName;
        await RescanAsync();
    }

    private async Task RescanAsync()
    {
        if (_closing || _refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var folder = LibraryService.ResolveCaptureFolder(_settings);
            FolderText.Text = "Capture folder: " + folder;
            FolderText.ToolTip = folder;

            var clips = LibraryService.Scan(folder);
            var wanted = new HashSet<string>(clips.Select(c => c.FilePath), StringComparer.OrdinalIgnoreCase);

            for (var i = _captures.Count - 1; i >= 0; i--)
            {
                if (!wanted.Contains(_captures[i].Clip.FilePath))
                {
                    if (ReferenceEquals(_captures[i], _hoverItem))
                    {
                        StopHover();
                        DisposePreview();
                    }

                    _captures.RemoveAt(i);
                }
            }

            for (var i = 0; i < clips.Count; i++)
            {
                var clip = clips[i];
                var existingIndex = IndexOfPath(clip.FilePath);
                if (existingIndex >= 0)
                {
                    if (!Equals(_captures[existingIndex].Clip, clip))
                    {
                        if (ReferenceEquals(_captures[existingIndex], _hoverItem))
                        {
                            StopHover();
                            DisposePreview();
                        }

                        var replacement = new CaptureItem(clip);
                        _captures[existingIndex] = replacement;
                        if (_viewMode == "Grid")
                        {
                            _ = LoadThumbnailAsync(replacement);
                        }
                    }

                    if (existingIndex != i)
                    {
                        _captures.Move(existingIndex, i);
                    }
                }
                else
                {
                    var item = new CaptureItem(clip);
                    _captures.Insert(i, item);
                    if (_viewMode == "Grid")
                    {
                        _ = LoadThumbnailAsync(item);
                    }
                }
            }

            CapturesSummaryText.Text = clips.Count == 0
                ? "No clips found"
                : $"{clips.Count} clip{(clips.Count == 1 ? "" : "s")} · newest first";
            CapturesEmptyText.Visibility = clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private int IndexOfPath(string path)
    {
        for (var i = 0; i < _captures.Count; i++)
        {
            if (string.Equals(_captures[i].Clip.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private async Task LoadThumbnailAsync(CaptureItem item)
    {
        try
        {
            await _thumbGate.WaitAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            // Thumbnail work runs off the UI thread: ffmpeg and shell COM can be slow.
            var thumbnail = await Task.Run(() => LibraryService.LoadThumbnailAsync(item.Clip, _binaries, _cts.Token), _cts.Token);
            if (!_closing && !_cts.IsCancellationRequested && thumbnail is not null)
            {
                item.Thumbnail = thumbnail;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or COMException)
        {
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    private void RefreshQueue()
    {
        if (QueueListPanel is null)
        {
            return;
        }

        var items = _session.GetQueueItems();
        QueueSummaryText.Text = items.Count == 0
            ? "Queue is empty"
            : $"{items.Count} item{(items.Count == 1 ? "" : "s")}";
        SaveM3uButton.IsEnabled = items.Count > 0;
        QueueListPanel.Refresh();
    }

    // =====================================================================
    // Captures view: grid of thumbnail cards or compact list rows
    // =====================================================================

    private void GridView_Click(object sender, RoutedEventArgs e)
    {
        ApplyViewMode("Grid", persist: true);
    }

    private void ListView_Click(object sender, RoutedEventArgs e)
    {
        ApplyViewMode("List", persist: true);
    }

    private void ApplyViewMode(string mode, bool persist)
    {
        _viewMode = string.Equals(mode, "List", StringComparison.OrdinalIgnoreCase) ? "List" : "Grid";
        var list = _viewMode == "List";
        if (CapturesList is not null)
        {
            CapturesList.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
        }

        if (CapturesListView is not null)
        {
            CapturesListView.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        }

        if (GridViewToggle is not null)
        {
            GridViewToggle.IsChecked = !list;
        }

        if (ListViewToggle is not null)
        {
            ListViewToggle.IsChecked = list;
        }

        if (list)
        {
            StopHover();
            DisposePreview();
        }
        else
        {
            foreach (var item in _captures)
            {
                if (item.Thumbnail is null)
                {
                    _ = LoadThumbnailAsync(item);
                }
            }
        }

        if (persist && !string.Equals(_settings.LibraryView, _viewMode, StringComparison.OrdinalIgnoreCase) && !_closing)
        {
            _settings.LibraryView = _viewMode;
            _ = PersistViewModeAsync(_viewMode);
        }
    }

    private async Task PersistViewModeAsync(string mode)
    {
        try
        {
            await _libraryViewChangedAsync(mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "The view setting could not be saved: " + ex.Message;
        }
    }

    private async void CaptureRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement row || row.DataContext is not CaptureItem item)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is not null)
        {
            return;
        }

        e.Handled = true;
        _cardDragArmed = false;
        _cardDragItem = null;
        _cardDragCard = null;
        StopHover();
        StatusText.Text = "Playing " + item.FileName + " in the main window.";
        await _playInputsAsync(new[] { item.Clip.FilePath });
    }

    // =====================================================================
    // Drop anywhere in the playlist box to add clips
    // =====================================================================

    private bool _playlistDropHighlight;

    private static bool CanAddFromLibraryDrop(IDataObject data) =>
        data.GetDataPresent(QueueListPanel.CaptureDragFormat) || data.GetDataPresent(DataFormats.FileDrop);

    private static List<string> PathsFromDrop(IDataObject data)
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

    private void PlaylistBox_DragOver(object sender, DragEventArgs e)
    {
        if (_closing || PlaylistBox is null || !CanAddFromLibraryDrop(e.Data))
        {
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        SetPlaylistDropHighlight(true);
    }

    private void PlaylistBox_DragLeave(object sender, DragEventArgs e)
    {
        if (PlaylistBox is null)
        {
            return;
        }

        var position = e.GetPosition(PlaylistBox);
        if (position.X < 0 || position.Y < 0 || position.X >= PlaylistBox.ActualWidth || position.Y >= PlaylistBox.ActualHeight)
        {
            SetPlaylistDropHighlight(false);
        }
    }

    private async void PlaylistBox_Drop(object sender, DragEventArgs e)
    {
        SetPlaylistDropHighlight(false);
        if (_closing || !CanAddFromLibraryDrop(e.Data))
        {
            return;
        }

        e.Handled = true;
        var paths = PathsFromDrop(e.Data);
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            var added = await _session.AddLocalInputsAsync(paths);
            StatusText.Text = added > 0
                ? $"Added {added} item{(added == 1 ? "" : "s")} to the queue."
                : "No media files were added.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusText.Text = "The drop could not be added: " + ex.Message;
        }
    }

    private void SetPlaylistDropHighlight(bool highlight)
    {
        if (PlaylistBox is null || _playlistDropHighlight == highlight)
        {
            return;
        }

        _playlistDropHighlight = highlight;
        if (highlight)
        {
            PlaylistBox.BorderBrush = TryFindResource("SignalBrush") as Brush ?? Brushes.Orange;
        }
        else
        {
            PlaylistBox.ClearValue(Border.BorderBrushProperty);
        }
    }

    // =====================================================================
    // Hover preview: last 5 seconds, loaded on the spot, never cached
    // =====================================================================

    private void CaptureCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_cardDragArmed && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            _cardDragArmed = false;
            _cardDragItem = null;
            _cardDragCard = null;
        }

        if (_closing || _cardDragArmed || sender is not FrameworkElement card || card.DataContext is not CaptureItem item)
        {
            return;
        }

        if (ReferenceEquals(_hoverCard, card))
        {
            return;
        }

        StopHover();
        _hoverCard = card;
        _hoverItem = item;
        _hoverStartTick = Environment.TickCount64;
        _hoverPreviewShown = false;
        _hoverStarting = false;
        _hoverTimer.Start();
    }

    private void CaptureCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _hoverCard) && _hoverCard is not null && !IsCursorInside(_hoverCard))
        {
            StopHover();
        }
    }

    private async void HoverTimer_Tick(object? sender, EventArgs e)
    {
        var card = _hoverCard;
        var item = _hoverItem;
        if (_closing || card is null || item is null)
        {
            StopHover();
            return;
        }

        if (!IsCursorInside(card))
        {
            StopHover();
            return;
        }

        if (_hoverPreviewShown || _hoverStarting)
        {
            return;
        }

        if (Environment.TickCount64 - _hoverStartTick < HoverDelayMs)
        {
            return;
        }

        var host = FindVisualChild<VideoHost>(card);
        if (host is null || host.HostHandle == IntPtr.Zero || !File.Exists(item.FilePath))
        {
            return;
        }

        _hoverStarting = true;
        if (_preview is null || !ReferenceEquals(_hoverHost, host))
        {
            if (_preview is not null)
            {
                _ = _preview.DisposeAsync();
            }

            if (_hoverHost is not null)
            {
                _hoverHost.VideoMouseDown -= HoverHost_VideoMouseDown;
            }

            _preview = new ClipPreviewPlayer(host, _binaries.MpvPath ?? "");
            _hoverHost = host;
            host.VideoMouseDown += HoverHost_VideoMouseDown;
        }

        var started = await _preview.StartAsync(item.FilePath);
        _hoverStarting = false;
        if (_closing || !ReferenceEquals(_hoverItem, item))
        {
            _preview.Stop();
            return;
        }

        _hoverPreviewShown = started;
        if (!started)
        {
            StopHover();
        }
    }

    private void StopHover()
    {
        _hoverTimer.Stop();
        _hoverCard = null;
        _hoverItem = null;
        _hoverPreviewShown = false;
        _hoverStarting = false;
        _preview?.Stop();
    }

    private void DisposePreview()
    {
        var preview = _preview;
        _preview = null;
        if (_hoverHost is not null)
        {
            _hoverHost.VideoMouseDown -= HoverHost_VideoMouseDown;
            _hoverHost = null;
        }

        if (preview is not null)
        {
            _ = preview.DisposeAsync();
        }
    }

    private void HoverHost_VideoMouseDown(object? sender, VideoMouseButtonEventArgs e)
    {
        var card = _hoverCard;
        var item = _hoverItem;
        if (_closing || card is null || item is null || sender is not VideoHost host)
        {
            return;
        }

        // The preview surface covers the thumbnail. A press on it stops the preview and arms the
        // card drag, so moving the mouse over the card now drags the capture like any other area.
        Point start;
        try
        {
            start = PointFromScreen(host.PointToScreen(new Point(e.X, e.Y)));
        }
        catch (InvalidOperationException)
        {
            start = new Point(0, 0);
        }

        StopHover();
        _cardDragStart = start;
        _cardDragItem = item;
        _cardDragCard = card;
        _cardDragArmed = true;
    }

    private static bool IsCursorInside(FrameworkElement element)
    {
        if (!GetCursorPos(out var point))
        {
            return false;
        }

        try
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return point.X >= topLeft.X && point.X <= bottomRight.X &&
                   point.Y >= topLeft.Y && point.Y <= bottomRight.Y;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void MainScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalOffset - _lastScrollOffset) > 0.5)
        {
            _lastScrollOffset = e.VerticalOffset;
            StopHover();
        }
    }

    // =====================================================================
    // Drag a capture card into the playlist
    // =====================================================================

    private void CaptureCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || sender is not FrameworkElement card || card.DataContext is not CaptureItem item)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is not null)
        {
            return;
        }

        _cardDragStart = e.GetPosition(this);
        _cardDragItem = item;
        _cardDragCard = card;
        _cardDragArmed = true;
        StopHover();
    }

    private void CaptureCard_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_cardDragArmed || _cardDragItem is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _cardDragArmed = false;
            _cardDragItem = null;
            _cardDragCard = null;
            return;
        }

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _cardDragStart.X) < DragThreshold && Math.Abs(position.Y - _cardDragStart.Y) < DragThreshold)
        {
            return;
        }

        _cardDragArmed = false;
        var item = _cardDragItem;
        var card = _cardDragCard;
        _cardDragItem = null;
        _cardDragCard = null;
        if (item is null || card is null)
        {
            return;
        }

        StopHover();
        var data = new DataObject(QueueListPanel.CaptureDragFormat, item.FilePath);
        DragDrop.DoDragDrop(card, data, DragDropEffects.Copy);
    }

    private void CaptureCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _cardDragArmed = false;
        _cardDragItem = null;
        _cardDragCard = null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private async void LoadM3u_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Load playlist",
            Filter = "M3U playlist|*.m3u|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var path = dialog.FileName;
        StatusText.Text = "Loading playlist…";
        try
        {
            await _playInputsAsync(new[] { path });
            StatusText.Text = "Loaded playlist: " + Path.GetFileName(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusText.Text = "The playlist could not be loaded: " + ex.Message;
        }
    }

    private async void SaveM3u_Click(object sender, RoutedEventArgs e)
    {
        var items = _session.GetQueueItems();
        if (items.Count == 0)
        {
            StatusText.Text = "The queue is empty.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Save playlist",
            Filter = "M3U playlist|*.m3u",
            DefaultExt = ".m3u",
            AddExtension = true,
            FileName = "playlist.m3u"
        };

        var firstLocal = items.FirstOrDefault(i => i.IsLocal && !string.IsNullOrWhiteSpace(i.Location));
        var startFolder = ExportPaths.EnsureExports(_settings.ExportFolder) ?? "";
        if (string.IsNullOrEmpty(startFolder) || !Directory.Exists(startFolder))
        {
            startFolder = firstLocal is not null ? Path.GetDirectoryName(firstLocal.Location) ?? "" : "";
        }

        if (string.IsNullOrEmpty(startFolder) || !Directory.Exists(startFolder))
        {
            startFolder = Directory.Exists(_settings.CaptureFolder)
                ? _settings.CaptureFolder
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        if (!string.IsNullOrEmpty(startFolder) && Directory.Exists(startFolder))
        {
            dialog.InitialDirectory = startFolder;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var target = dialog.FileName;
        var text = M3uPlaylist.Format(items.Select(i => (i.Location, i.Title)));
        var temp = target + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, new System.Text.UTF8Encoding(false));
            File.Move(temp, target, overwrite: true);
            StatusText.Text = $"Saved {items.Count} item{(items.Count == 1 ? "" : "s")} to {target}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusText.Text = "The playlist could not be saved: " + ex.Message;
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
        }
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add media files to the queue",
            Filter = "Media files|*.mp4;*.mkv;*.webm;*.m4v;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.m3u8;*.mpd;*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.oga;*.opus;*.aac;*.wma;*.mka|All files|*.*",
            CheckFileExists = true,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            await AddInputsAsync(dialog.FileNames);
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Add a folder to the queue",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            await AddInputsAsync(new[] { dialog.FolderName });
        }
    }

    private async Task AddInputsAsync(IReadOnlyList<string> inputs)
    {
        var added = await _session.AddLocalInputsAsync(inputs);
        StatusText.Text = added > 0
            ? $"Added {added} item{(added == 1 ? "" : "s")} to the queue."
            : "No media files were added.";
    }

    private async void CapturePlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CaptureItem item })
        {
            return;
        }

        StopHover();
        StatusText.Text = "Playing " + item.FileName + " in the main window.";
        await _playInputsAsync(new[] { item.Clip.FilePath });
    }

    private async void CaptureQueue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CaptureItem item })
        {
            return;
        }

        await AddInputsAsync(new[] { item.Clip.FilePath });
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
}
