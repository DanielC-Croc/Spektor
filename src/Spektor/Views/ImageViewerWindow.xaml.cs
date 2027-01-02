using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using Microsoft.Win32;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>
/// Image viewer window with a queue. There is no editor and no playback surface: Previous and Next
/// (and the Left and Right keys) scroll through the queue, the mouse wheel zooms around the pointer,
/// dragging or the overlay scrollbars move a zoomed image, and double-click toggles Fit / 1:1.
/// Raster formats decode with Windows imaging; SVG files are drawn as vector shapes so zoom stays sharp.
/// </summary>
public partial class ImageViewerWindow : Window
{
    private const double MaxZoom = 16.0;
    private const double VectorMaxZoom = 32.0;
    private const double ZoomStep = 1.15;
    private const double FitMargin = 24.0;

    private readonly List<string> _files = new();
    private readonly DispatcherTimer _statusTimer = new();
    private BitmapSource? _bitmap;
    private SvgImage? _svg;
    private bool _syncingScrollBars;
    private int _index = -1;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _fitMode = true;
    private bool _dragging;
    private Point _dragStart;
    private double _dragStartPanX;
    private double _dragStartPanY;
    private bool _isFullscreen;
    private WindowState _preFullscreenState = WindowState.Normal;
    private Rect _preFullscreenBounds;
    private bool _queueWasVisibleBeforeFullscreen;
    private bool _suppressQueueToggle;
    private readonly AppSettings _settings;

    private bool HasImage => _bitmap is not null || _svg is not null;

    private double ImageWidth => _svg?.Width ?? _bitmap?.PixelWidth ?? 0;

    private double ImageHeight => _svg?.Height ?? _bitmap?.PixelHeight ?? 0;

    private double MaxZoomForImage => _svg is not null ? Math.Max(VectorMaxZoom, ComputeFitZoom()) : MaxZoom;

    public ImageViewerWindow(IEnumerable<string> files)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);
        SourceInitialized += (_, _) => WindowAppearance.ApplyRoundedCorners(this);

        _statusTimer.Interval = TimeSpan.FromSeconds(3.5);
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusBar.Visibility = Visibility.Collapsed;
        };

        _settings = LoadViewerSettings();
        AddFiles(files ?? Array.Empty<string>(), showFirstAdded: false);
        if (_index < 0)
        {
            ShowEmptyState();
        }
    }

    private static AppSettings LoadViewerSettings()
    {
        try
        {
            return SettingsService.LoadForStartup();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Text.Json.JsonException)
        {
            return new AppSettings();
        }
    }

    // =====================================================================
    // Details and image editor
    // =====================================================================

    private void BatchButton_Click(object sender, RoutedEventArgs e)
    {
        var files = _files.Where(file => File.Exists(file) && !ImageFiles.IsSvg(file)).ToList();
        var window = new BatchImageWindow(_settings, files) { Owner = this };
        window.ShowDialog();
    }

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_index < 0 || _index >= _files.Count)
        {
            return;
        }

        var saved = MediaDetailsWindow.ShowDetails(this, _files[_index], _settings);
        if (saved)
        {
            ShowImage(_index);
            ShowStatus("Details saved.");
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_index < 0 || _index >= _files.Count)
        {
            return;
        }

        var path = _files[_index];
        if (!File.Exists(path))
        {
            ShowStatus("This file is no longer on disk.");
            return;
        }

        if (ImageFiles.IsSvg(path))
        {
            ShowStatus("SVG images can be viewed only; editing SVG files is not supported.");
            return;
        }

        string? replacedPath = null;
        string? copyPath = null;
        var editor = new ImageEditorWindow(path, _settings) { Owner = this };
        editor.ImageReplaced += replaced => replacedPath = replaced;
        editor.ImageCopySaved += copy => copyPath = copy;
        editor.ShowDialog();

        if (!string.IsNullOrEmpty(replacedPath))
        {
            var replacedIndex = _files.FindIndex(f => string.Equals(f, replacedPath, StringComparison.OrdinalIgnoreCase));
            ShowImage(replacedIndex >= 0 ? replacedIndex : _index);
            ShowStatus("Changes saved to the original image.");
        }

        if (!string.IsNullOrEmpty(copyPath) && File.Exists(copyPath))
        {
            // A copy can overwrite a path that is already in the queue: reload that entry instead of
            // leaving the old bitmap on screen.
            var existingIndex = _files.FindIndex(f => string.Equals(f, copyPath, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                ShowImage(existingIndex);
            }
            else
            {
                AddFiles(new[] { copyPath }, showFirstAdded: true);
            }

            ShowStatus("New copy saved: " + Path.GetFileName(copyPath));
        }
    }

    /// <summary>Adds image files (or folders) to the end of the queue. Returns how many were added.</summary>
    public int AddFiles(IEnumerable<string> rawPaths, bool showFirstAdded = true)
    {
        var split = ImageFiles.SplitInputs(rawPaths);
        return AddResolvedFiles(split.ImageFiles, split.OtherInputs.Count, showFirstAdded);
    }

    private int AddResolvedFiles(IReadOnlyList<string> imageFiles, int skippedCount, bool showFirstAdded)
    {
        var known = new HashSet<string>(_files, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var file in imageFiles)
        {
            if (File.Exists(file) && known.Add(file))
            {
                _files.Add(file);
                added.Add(file);
            }
        }

        var wasEmpty = _index < 0;
        if (added.Count > 0)
        {
            RebuildQueueList();
            if (wasEmpty)
            {
                ShowImage(0);
            }
            else if (showFirstAdded)
            {
                ShowImage(_files.IndexOf(added[0]));
            }
            else
            {
                UpdateNavigationState();
                UpdateQueueSelection();
            }
        }

        if (added.Count == 0 && skippedCount > 0)
        {
            ShowStatus("Only image files can be shown here: PNG, JPEG, GIF, BMP, TIFF, ICO, WebP and SVG.");
        }

        return added.Count;
    }

    // =====================================================================
    // Showing images
    // =====================================================================

    private void ShowImage(int index)
    {
        if (index < 0 || index >= _files.Count)
        {
            ShowEmptyState();
            return;
        }

        _index = index;
        var path = _files[index];
        EmptyPanel.Visibility = Visibility.Collapsed;
        StatusBar.Visibility = Visibility.Collapsed;

        try
        {
            if (ImageFiles.IsSvg(path))
            {
                var svg = SvgRenderer.Load(path);
                _bitmap = null;
                _svg = svg;
                ViewImage.Source = svg.Source;
                ViewImage.Width = svg.Width;
                ViewImage.Height = svg.Height;
            }
            else
            {
                var bitmap = LoadBitmap(path);
                _bitmap = bitmap;
                _svg = null;
                ViewImage.Source = bitmap;
                ViewImage.Width = bitmap.PixelWidth;
                ViewImage.Height = bitmap.PixelHeight;
            }

            ErrorPanel.Visibility = Visibility.Collapsed;
            _fitMode = true;
            _panX = 0;
            _panY = 0;
            _zoom = ComputeFitZoom();
            UpdateImageTransform();
        }
        catch (Exception ex) when (IsImageLoadError(ex))
        {
            _bitmap = null;
            _svg = null;
            ViewImage.Source = null;
            HideScrollBars();
            ErrorTitleText.Text = "This image could not be opened";
            ErrorDetailText.Text = DescribeLoadError(path, ex);
            ErrorPanel.Visibility = Visibility.Visible;
        }

        UpdateFileInfo(path);
        UpdateNavigationState();
        UpdateZoomUi();
        UpdateQueueSelection();
        if (_svg is { SkippedParts.Count: > 0 })
        {
            ShowStatus("This SVG uses parts that are not shown: " + string.Join(", ", _svg.SkippedParts) + ".");
        }
    }

    private void ShowEmptyState()
    {
        _index = -1;
        _bitmap = null;
        _svg = null;
        ViewImage.Source = null;
        HideScrollBars();
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Visible;
        TopFileNameText.Text = "No image";
        TopFileNameText.ToolTip = null;
        TopFileMetaText.Text = string.Empty;
        Title = "Spektor Images";
        UpdateNavigationState();
        UpdateZoomUi();
        UpdateQueueSelection();
    }

    private static BitmapSource LoadBitmap(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static bool IsImageLoadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or FormatException
            or ArgumentException or InvalidOperationException or OutOfMemoryException or XmlException or InvalidDataException;

    private static string DescribeLoadError(string path, Exception ex)
    {
        var name = Path.GetFileName(path);
        if (!File.Exists(path))
        {
            return $"{name} is no longer at this location.";
        }

        if (string.Equals(Path.GetExtension(path), ".webp", StringComparison.OrdinalIgnoreCase))
        {
            return $"{name} is a WebP image. Windows on this PC has no WebP codec that the viewer can read. " +
                   "Convert it to PNG or JPEG, or install the WebP Image Extensions from the Microsoft Store.";
        }

        if (ImageFiles.IsSvg(path))
        {
            return $"{name} is not a valid SVG image, or it uses SVG parts that the viewer cannot read. {ex.Message}";
        }

        return $"{name}: {ex.Message}";
    }

    private void UpdateFileInfo(string path)
    {
        var name = Path.GetFileName(path);
        TopFileNameText.Text = name;
        TopFileNameText.ToolTip = path;

        if (HasImage)
        {
            long length = 0;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            var width = ImageWidth.ToString("0.##", CultureInfo.InvariantCulture);
            var height = ImageHeight.ToString("0.##", CultureInfo.InvariantCulture);
            var kind = _svg is not null ? "  ·  SVG" : "";
            TopFileMetaText.Text = $"{width} × {height}{kind}  ·  {FormatSize(length)}";
        }
        else
        {
            TopFileMetaText.Text = "Not shown";
        }

        Title = $"{name} — Spektor Images";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "unknown size";
        }

        if (bytes >= 1024 * 1024)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        return Math.Max(1, (int)Math.Round(bytes / 1024.0)).ToString(CultureInfo.InvariantCulture) + " KB";
    }

    private void UpdateNavigationState()
    {
        PreviousButton.IsEnabled = _index > 0;
        NextButton.IsEnabled = _index >= 0 && _index < _files.Count - 1;
        if (DetailsButton is not null)
        {
            DetailsButton.IsEnabled = _index >= 0;
        }

        if (EditButton is not null)
        {
            var viewOnly = _index >= 0 && _index < _files.Count && ImageFiles.IsSvg(_files[_index]);
            EditButton.IsEnabled = _index >= 0 && !viewOnly;
            EditButton.ToolTip = viewOnly
                ? "SVG images can be viewed only"
                : "Edit this image: crop, rotate, color, annotate, watermark and export (local images)";
        }

        QueueCountText.Text = _files.Count switch
        {
            0 => "No images",
            1 => "1 image",
            _ => $"{_files.Count} images"
        };
        PositionText.Text = _index >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"{_index + 1} / {_files.Count}")
            : string.Create(CultureInfo.InvariantCulture, $"0 / {_files.Count}");
    }

    private void UpdateQueueSelection()
    {
        if (QueueItemsPanel is null)
        {
            return;
        }

        var activeBackground = TryFindResource("SelectionWashBrush") as Brush ?? Brushes.Transparent;
        var activeForeground = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;
        var idleForeground = TryFindResource("FogBrush") as Brush ?? Brushes.LightGray;
        foreach (var child in QueueItemsPanel.Children)
        {
            if (child is not Button row)
            {
                continue;
            }

            var isActive = row.Tag is int index && index == _index;
            row.Background = isActive ? activeBackground : Brushes.Transparent;
            row.Foreground = isActive ? activeForeground : idleForeground;
            row.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
            if (isActive)
            {
                row.BringIntoView();
            }
        }
    }

    private void RebuildQueueList()
    {
        if (QueueItemsPanel is null)
        {
            return;
        }

        QueueItemsPanel.Children.Clear();
        var rowStyle = (Style)FindResource("ViewerQueueRow");
        var monoFont = (FontFamily)FindResource("MonoFont");
        var ash = (Brush)FindResource("AshBrush");
        for (var i = 0; i < _files.Count; i++)
        {
            var index = i;
            var path = _files[i];
            var row = new Button
            {
                Style = rowStyle,
                Tag = index,
                ToolTip = path
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var number = new TextBlock
            {
                Text = (i + 1).ToString(CultureInfo.InvariantCulture),
                FontFamily = monoFont,
                FontSize = 11,
                Foreground = ash,
                VerticalAlignment = VerticalAlignment.Center
            };
            var name = new TextBlock
            {
                Text = Path.GetFileName(path),
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(number);
            grid.Children.Add(name);
            row.Content = grid;
            row.Click += QueueRow_Click;
            QueueItemsPanel.Children.Add(row);
        }

        UpdateQueueSelection();
    }

    private void QueueRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            GoTo(index);
        }
    }

    private void GoTo(int index)
    {
        if (index >= 0 && index < _files.Count && index != _index)
        {
            ShowImage(index);
        }
    }

    private void ShowRelative(int delta)
    {
        if (_files.Count == 0)
        {
            return;
        }

        var target = Math.Clamp(_index + delta, 0, _files.Count - 1);
        if (target != _index)
        {
            ShowImage(target);
        }
    }

    private void RemoveCurrent()
    {
        if (_index < 0 || _index >= _files.Count)
        {
            return;
        }

        _files.RemoveAt(_index);
        RebuildQueueList();
        if (_files.Count == 0)
        {
            ShowEmptyState();
            ShowStatus("The queue is empty. Open images or drop them on the window.");
        }
        else
        {
            ShowImage(Math.Min(_index, _files.Count - 1));
        }
    }

    // =====================================================================
    // Zoom and pan
    // =====================================================================

    private double ComputeFitZoom() => !HasImage
        ? 1.0
        : ImageZoomMath.FitZoom(Viewport.ActualWidth, Viewport.ActualHeight, ImageWidth, ImageHeight, FitMargin, allowUpscale: _svg is not null);

    private double MinZoom() => !HasImage ? 0.05 : ImageZoomMath.MinZoom(ComputeFitZoom());

    private void UpdateImageTransform()
    {
        if (!HasImage)
        {
            return;
        }

        var viewWidth = Viewport.ActualWidth;
        var viewHeight = Viewport.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0)
        {
            return;
        }

        var imageWidth = ImageWidth;
        var imageHeight = ImageHeight;
        if (_fitMode)
        {
            _zoom = ComputeFitZoom();
            _panX = 0;
            _panY = 0;
        }

        _zoom = Math.Clamp(_zoom, MinZoom(), MaxZoomForImage);
        var scaledWidth = imageWidth * _zoom;
        var scaledHeight = imageHeight * _zoom;
        var maxPanX = Math.Max(0, (scaledWidth - viewWidth) / 2);
        var maxPanY = Math.Max(0, (scaledHeight - viewHeight) / 2);
        _panX = Math.Clamp(_panX, -maxPanX, maxPanX);
        _panY = Math.Clamp(_panY, -maxPanY, maxPanY);

        ImageScale.ScaleX = _zoom;
        ImageScale.ScaleY = _zoom;
        ImageTranslate.X = (viewWidth - scaledWidth) / 2 + _panX;
        ImageTranslate.Y = (viewHeight - scaledHeight) / 2 + _panY;
        UpdateScrollBars(viewWidth, viewHeight, scaledWidth, scaledHeight, maxPanX, maxPanY);
        UpdateZoomUi();
    }

    private void UpdateScrollBars(double viewWidth, double viewHeight, double scaledWidth, double scaledHeight, double maxPanX, double maxPanY)
    {
        var horizontalExtent = Math.Max(0, scaledWidth - viewWidth);
        var verticalExtent = Math.Max(0, scaledHeight - viewHeight);
        _syncingScrollBars = true;
        try
        {
            SyncScrollBar(HorizontalScrollBar, horizontalExtent, viewWidth, ImageZoomMath.ScrollFromPan(maxPanX, _panX));
            SyncScrollBar(VerticalScrollBar, verticalExtent, viewHeight, ImageZoomMath.ScrollFromPan(maxPanY, _panY));
        }
        finally
        {
            _syncingScrollBars = false;
        }
    }

    private static void SyncScrollBar(ScrollBar bar, double extent, double viewLength, double value)
    {
        if (extent <= 0.5 || viewLength <= 0)
        {
            bar.Value = 0;
            bar.Maximum = 0;
            bar.Visibility = Visibility.Collapsed;
            return;
        }

        bar.Minimum = 0;
        bar.Maximum = extent;
        bar.ViewportSize = viewLength;
        bar.LargeChange = Math.Max(1, viewLength * 0.85);
        bar.SmallChange = Math.Max(1, Math.Min(48, viewLength / 8));
        bar.Value = Math.Clamp(value, 0, extent);
        bar.Visibility = Visibility.Visible;
    }

    private void HideScrollBars()
    {
        _syncingScrollBars = true;
        try
        {
            foreach (var bar in new[] { HorizontalScrollBar, VerticalScrollBar })
            {
                if (bar is null)
                {
                    continue;
                }

                bar.Value = 0;
                bar.Maximum = 0;
                bar.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _syncingScrollBars = false;
        }
    }

    private void ViewerScrollBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingScrollBars || !HasImage || _fitMode)
        {
            return;
        }

        var viewWidth = Viewport.ActualWidth;
        var viewHeight = Viewport.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0)
        {
            return;
        }

        var maxPanX = Math.Max(0, (ImageWidth * _zoom - viewWidth) / 2);
        var maxPanY = Math.Max(0, (ImageHeight * _zoom - viewHeight) / 2);
        _panX = ImageZoomMath.PanFromScroll(maxPanX, HorizontalScrollBar.Value);
        _panY = ImageZoomMath.PanFromScroll(maxPanY, VerticalScrollBar.Value);
        UpdateImageTransform();
    }

    private bool CanPan()
    {
        if (!HasImage)
        {
            return false;
        }

        return ImageWidth * _zoom > Viewport.ActualWidth + 0.5 ||
               ImageHeight * _zoom > Viewport.ActualHeight + 0.5;
    }

    private void UpdateZoomUi()
    {
        var hasImage = HasImage;
        ZoomOutButton.IsEnabled = hasImage;
        ZoomInButton.IsEnabled = hasImage;
        ZoomFitButton.IsEnabled = hasImage;
        ZoomActualButton.IsEnabled = hasImage;
        if (!hasImage)
        {
            HideScrollBars();
            ZoomFitText.Text = "Fit";
            UpdatePanCursor();
            return;
        }

        var percent = Math.Round(_zoom * 100);
        var text = percent.ToString("0", CultureInfo.InvariantCulture) + "%";
        ZoomFitText.Text = _fitMode ? "Fit · " + text : text;
        ZoomFitButton.ToolTip = _fitMode ? "The image fits the window (0)" : "Fit the image to the window (0)";
        UpdatePanCursor();
    }

    private void UpdatePanCursor()
    {
        if (Viewport is null)
        {
            return;
        }

        Viewport.Cursor = _dragging ? Cursors.SizeAll : CanPan() ? Cursors.Hand : Cursors.Arrow;
    }

    /// <summary>Zooms by a factor while keeping the image point under the pointer in place.</summary>
    private void ZoomAt(Point cursor, double factor)
    {
        if (!HasImage)
        {
            return;
        }

        var viewWidth = Viewport.ActualWidth;
        var viewHeight = Viewport.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0)
        {
            return;
        }

        if (_fitMode)
        {
            _zoom = ComputeFitZoom();
            _panX = 0;
            _panY = 0;
            _fitMode = false;
        }

        var result = ImageZoomMath.ZoomAround(
            viewWidth,
            viewHeight,
            ImageWidth,
            ImageHeight,
            _zoom,
            _panX,
            _panY,
            cursor.X,
            cursor.Y,
            factor,
            MinZoom(),
            MaxZoomForImage);
        if (Math.Abs(result.Zoom - _zoom) < 1e-9)
        {
            return;
        }

        _zoom = result.Zoom;
        _panX = result.PanX;
        _panY = result.PanY;
        UpdateImageTransform();
    }

    private void ZoomBy(double factor)
    {
        if (!HasImage)
        {
            return;
        }

        ZoomAt(new Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2), factor);
    }

    private void FitToWindow()
    {
        if (!HasImage)
        {
            return;
        }

        _fitMode = true;
        _panX = 0;
        _panY = 0;
        UpdateImageTransform();
    }

    private void ActualSize()
    {
        if (!HasImage)
        {
            return;
        }

        _fitMode = false;
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        UpdateImageTransform();
    }

    private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (HasImage)
        {
            UpdateImageTransform();
        }
    }

    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (e.OriginalSource is DependencyObject source && IsInsideInteractiveControl(source, Viewport))
        {
            // Scrollbar clicks and drags scroll the image; they are not pan gestures.
            return;
        }

        if (!HasImage)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            if (_fitMode)
            {
                ActualSize();
            }
            else
            {
                FitToWindow();
            }

            return;
        }

        if (!CanPan())
        {
            return;
        }

        _dragging = true;
        _dragStart = e.GetPosition(Viewport);
        _dragStartPanX = _panX;
        _dragStartPanY = _panY;
        Viewport.CaptureMouse();
        UpdatePanCursor();
        e.Handled = true;
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var point = e.GetPosition(Viewport);
        _panX = _dragStartPanX + (point.X - _dragStart.X);
        _panY = _dragStartPanY + (point.Y - _dragStart.Y);
        UpdateImageTransform();
    }

    private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndPan();

    private void Viewport_LostMouseCapture(object sender, MouseEventArgs e) => EndPan();

    private void EndPan()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        if (Viewport.IsMouseCaptured)
        {
            Viewport.ReleaseMouseCapture();
        }

        UpdatePanCursor();
    }

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!HasImage)
        {
            return;
        }

        e.Handled = true;
        ZoomAt(e.GetPosition(Viewport), e.Delta > 0 ? ZoomStep : 1.0 / ZoomStep);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(ZoomStep);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(1.0 / ZoomStep);

    private void ZoomFit_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private void ZoomActual_Click(object sender, RoutedEventArgs e) => ActualSize();

    // =====================================================================
    // Queue navigation, open dialog and drops
    // =====================================================================

    private void PreviousButton_Click(object sender, RoutedEventArgs e) => ShowRelative(-1);

    private void NextButton_Click(object sender, RoutedEventArgs e) => ShowRelative(1);

    private void OpenButton_Click(object sender, RoutedEventArgs e) => OpenImagesDialog();

    private void OpenImagesDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open images",
            Filter = ImageFiles.DialogFilter,
            CheckFileExists = true,
            Multiselect = true
        };

        if (_index >= 0 && _index < _files.Count)
        {
            try
            {
                var directory = Path.GetDirectoryName(_files[_index]);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
        {
            return;
        }

        var added = AddFiles(dialog.FileNames);
        if (added == 0)
        {
            ShowStatus("No new image files were added. This viewer shows PNG, JPEG, GIF, BMP, TIFF, ICO, WebP and SVG files.");
        }
        else
        {
            ShowStatus(added == 1 ? "Added 1 image to the queue." : $"Added {added} images to the queue.");
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            e.Handled = true;
            var added = AddFiles(files);
            if (added > 0)
            {
                ShowStatus(added == 1 ? "Added 1 image to the queue." : $"Added {added} images to the queue.");
            }
            else
            {
                var split = ImageFiles.SplitInputs(files);
                if (split.ImageFiles.Count == 0)
                {
                    ShowStatus("No image files were found in the drop. This viewer shows PNG, JPEG, GIF, BMP, TIFF, ICO, WebP and SVG files.");
                }
            }

            return;
        }

        e.Handled = true;
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusBar.Visibility = Visibility.Visible;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    // =====================================================================
    // Window chrome, queue sidebar and fullscreen
    // =====================================================================

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (HasImage)
        {
            UpdateImageTransform();
        }

        UpdateNavigationState();
        UpdateZoomUi();
        Focus();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        ViewImage.Source = null;
        HideScrollBars();
        _bitmap = null;
        _svg = null;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        if (_isFullscreen)
        {
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (MaximizeIcon is null)
        {
            return;
        }

        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry)FindResource(maximized ? "IconRestore" : "IconMaximize");
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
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
            if (current is ButtonBase or Thumb or ScrollBar)
            {
                return true;
            }

            current = current is Visual
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void QueueToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressQueueToggle)
        {
            return;
        }

        SetQueueVisible(QueueToggle.IsChecked == true);
    }

    private void QueueClose_Click(object sender, RoutedEventArgs e) => SetQueueVisible(false);

    private void SetQueueVisible(bool visible)
    {
        QueueSidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _suppressQueueToggle = true;
        QueueToggle.IsChecked = visible;
        _suppressQueueToggle = false;
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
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
        if (_isFullscreen)
        {
            return;
        }

        _isFullscreen = true;
        _preFullscreenState = WindowState;
        _preFullscreenBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        _queueWasVisibleBeforeFullscreen = QueueSidebar.Visibility == Visibility.Visible;
        TopBar.Visibility = Visibility.Collapsed;
        BottomBar.Visibility = Visibility.Collapsed;
        QueueSidebar.Visibility = Visibility.Collapsed;
        ResizeMode = ResizeMode.NoResize;

        // Cover the whole monitor, including the taskbar, instead of only maximizing to the work area.
        var monitor = GetMonitorBounds();
        WindowState = WindowState.Normal;
        Left = monitor.Left;
        Top = monitor.Top;
        Width = monitor.Width;
        Height = monitor.Height;
        Focus();
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        TopBar.Visibility = Visibility.Visible;
        BottomBar.Visibility = Visibility.Visible;
        ResizeMode = ResizeMode.CanResize;
        if (_preFullscreenState == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            Left = _preFullscreenBounds.Left;
            Top = _preFullscreenBounds.Top;
            Width = _preFullscreenBounds.Width;
            Height = _preFullscreenBounds.Height;
        }

        SetQueueVisible(_queueWasVisibleBeforeFullscreen);
        Focus();
    }

    private Rect GetMonitorBounds()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                return new Rect(
                    info.Monitor.Left,
                    info.Monitor.Top,
                    info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top);
            }
        }

        return new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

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

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // =====================================================================
    // Keyboard: Left/Right scroll the queue, zoom keys, F11 fullscreen
    // =====================================================================

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            OpenImagesDialog();
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
            case Key.PageUp:
                e.Handled = true;
                ShowRelative(-1);
                return;

            case Key.Right:
            case Key.PageDown:
                e.Handled = true;
                ShowRelative(1);
                return;

            case Key.Home:
                e.Handled = true;
                GoTo(0);
                return;

            case Key.End:
                e.Handled = true;
                GoTo(_files.Count - 1);
                return;

            case Key.Delete:
                e.Handled = true;
                RemoveCurrent();
                return;

            case Key.F11:
            case Key.F:
                e.Handled = true;
                ToggleFullscreen();
                return;

            case Key.Escape:
                if (_isFullscreen)
                {
                    e.Handled = true;
                    ExitFullscreen();
                }

                return;

            case Key.OemPlus:
            case Key.Add:
                e.Handled = true;
                ZoomBy(ZoomStep);
                return;

            case Key.OemMinus:
            case Key.Subtract:
                e.Handled = true;
                ZoomBy(1.0 / ZoomStep);
                return;

            case Key.D0:
            case Key.NumPad0:
                e.Handled = true;
                FitToWindow();
                return;

            case Key.D1:
            case Key.NumPad1:
                e.Handled = true;
                ActualSize();
                return;
        }
    }
}
