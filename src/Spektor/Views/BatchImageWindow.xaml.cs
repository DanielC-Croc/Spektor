using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>One row in the batch image list.</summary>
public sealed class BatchImageItem : INotifyPropertyChanged
{
    private string _status = "Waiting";
    private string _statusDetail = "";
    private Brush _statusBrush;
    private bool _canRemove = true;

    public BatchImageItem(string fullPath, Brush waitingBrush)
    {
        FullPath = fullPath;
        Name = Path.GetFileName(fullPath);
        _statusBrush = waitingBrush;
    }

    public string FullPath { get; }
    public string Name { get; }

    public string Status
    {
        get => _status;
        private set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set
        {
            if (_statusDetail != value)
            {
                _statusDetail = value;
                OnPropertyChanged();
            }
        }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set
        {
            if (!ReferenceEquals(_statusBrush, value))
            {
                _statusBrush = value;
                OnPropertyChanged();
            }
        }
    }

    public bool CanRemove
    {
        get => _canRemove;
        set
        {
            if (_canRemove != value)
            {
                _canRemove = value;
                OnPropertyChanged();
            }
        }
    }

    public void SetStatus(string status, Brush brush, string? detail = null)
    {
        Status = status;
        StatusBrush = brush;
        if (detail is not null)
        {
            StatusDetail = detail;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Batch image convert and resize window, opened from the image viewer.</summary>
public partial class BatchImageWindow : Window
{
    private enum RunState
    {
        Idle,
        Running
    }

    private static readonly string[] Formats = { ImageEditFormats.Png, ImageEditFormats.Jpeg, ImageEditFormats.WebP };

    private readonly AppSettings _settings;
    private readonly string _ffmpegPath;
    private readonly ObservableCollection<BatchImageItem> _items = new();
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _closeRequested;
    private bool _loaded;

    public BatchImageWindow(AppSettings settings, IEnumerable<string>? initialFiles = null)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        _settings = (settings ?? new AppSettings()).Clone();
        _ffmpegPath = BinaryLocator.Resolve(_settings).FfmpegPath ?? "";
        ImageList.ItemsSource = _items;
        FormatBox.ItemsSource = Formats;
        FormatBox.SelectedIndex = 0;
        OutputFolderBox.Text = ExportPaths.ExportsDirectory(_settings.ExportFolder);
        _loaded = true;
        if (initialFiles is not null)
        {
            AddPaths(initialFiles);
        }

        UpdateUi();
    }

    private static string FormatFor(string? raw) => ImageEditFormats.Normalize(raw);

    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || FormatHintText is null)
        {
            return;
        }

        var format = FormatFor(FormatBox.SelectedItem as string);
        FormatHintText.Text = format switch
        {
            ImageEditFormats.Jpeg => "JPEG fills transparent areas with white and uses quality 92.",
            ImageEditFormats.WebP => "WebP uses ffmpeg (libwebp). If ffmpeg.exe is missing, choose PNG or JPEG.",
            _ => "PNG keeps transparency and is lossless."
        };
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Add images to the batch",
            Filter = ImageFiles.DialogFilter,
            CheckFileExists = true,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            AddPaths(dialog.FileNames);
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Add a folder of images to the batch",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        try
        {
            var files = Directory.EnumerateFiles(dialog.FolderName, "*", SearchOption.TopDirectoryOnly)
                .Where(ImageFiles.IsSupportedImage)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                ShowError("That folder has no images.");
                return;
            }

            AddPaths(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowError("The folder could not be read: " + ex.Message);
        }
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var skippedSvg = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!File.Exists(full) || !ImageFiles.IsSupportedImage(full))
            {
                continue;
            }

            if (ImageFiles.IsSvg(full))
            {
                skippedSvg++;
                continue;
            }

            if (_items.Any(item => string.Equals(item.FullPath, full, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _items.Add(new BatchImageItem(full, Res("AshBrush")));
            added++;
        }

        if (added > 0)
        {
            StatusText.Foreground = Res("PaperBrush");
            StatusText.Text = skippedSvg > 0
                ? $"Added {added} image{(added == 1 ? "" : "s")}. Skipped {skippedSvg} SVG file{(skippedSvg == 1 ? "" : "s")} (vector images cannot be converted here)."
                : $"Added {added} image{(added == 1 ? "" : "s")}.";
        }
        else if (skippedSvg > 0)
        {
            StatusText.Foreground = Res("PaperBrush");
            StatusText.Text = "SVG files are vector images and are skipped.";
        }

        UpdateUi();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        if (sender is Button { Tag: BatchImageItem item } && _items.Contains(item))
        {
            if (string.Equals(item.Status, "Running", StringComparison.Ordinal))
            {
                return;
            }

            _items.Remove(item);
            UpdateUi();
        }
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        foreach (var item in _items.Where(IsFinished).ToList())
        {
            _items.Remove(item);
        }

        UpdateUi();
    }

    private static bool IsFinished(BatchImageItem item) =>
        item.Status == "Done" || item.Status == "Cancelled" || item.Status.StartsWith("Failed", StringComparison.Ordinal);

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Choose the output folder",
            Multiselect = false
        };
        var current = (OutputFolderBox.Text ?? "").Trim().Trim('"');
        if (current.Length > 0 && Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            OutputFolderBox.Text = dialog.FolderName;
        }
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _items.Count == 0)
        {
            return;
        }

        var folder = (OutputFolderBox.Text ?? "").Trim().Trim('"');
        if (folder.Length == 0)
        {
            ShowError("Choose an output folder.");
            return;
        }

        try
        {
            folder = Path.GetFullPath(Environment.ExpandEnvironmentVariables(folder));
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowError("The output folder could not be created: " + ex.Message);
            return;
        }

        if (!TryParseMax(MaxWidthBox.Text, out var maxWidth) || !TryParseMax(MaxHeightBox.Text, out var maxHeight))
        {
            ShowError("Max width and max height must be whole numbers of pixels (or empty / 0 to keep the original size).");
            return;
        }

        var format = FormatFor(FormatBox.SelectedItem as string);
        if (format == ImageEditFormats.WebP && (string.IsNullOrWhiteSpace(_ffmpegPath) || !File.Exists(_ffmpegPath)))
        {
            ShowError("WebP export needs ffmpeg.exe. Put ffmpeg.exe in the bin folder next to Spektor.exe or set its path in Settings, or choose PNG or JPEG.");
            return;
        }

        var items = _items.ToList();
        foreach (var item in items)
        {
            item.SetStatus("Waiting", Res("AshBrush"));
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        StatusText.Foreground = Res("PaperBrush");
        _running = true;
        ProgressBar.Value = 0;
        UpdateUi();

        var done = 0;
        var failed = 0;
        var cancelled = false;
        string? lastError = null;

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                item.SetStatus("Running", Res("SignalLightBrush"));
                UpdateRowStates();
                StatusText.Text = $"Converting image {i + 1} of {items.Count}: {item.Name}…";
                await Dispatcher.Yield(DispatcherPriority.Background);
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Decode and encode on a dedicated STA thread so the window, Cancel and Close stay responsive.
                    var target = await ConvertOnStaThreadAsync(() => ConvertOne(item.FullPath, folder, format, maxWidth, maxHeight), token).ConfigureAwait(true);
                    item.SetStatus("Done", Res("PaperBrush"), target);
                    done++;
                }
                catch (OperationCanceledException)
                {
                    item.SetStatus("Cancelled", Res("AshBrush"));
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException
                    or ArgumentException or System.Runtime.InteropServices.COMException or OutOfMemoryException or FormatException or TimeoutException)
                {
                    item.SetStatus("Failed", Res("ErrorBrush"), ex.Message);
                    failed++;
                    lastError = ex.Message;
                }
                finally
                {
                    ProgressBar.Value = (i + 1) * 100.0 / items.Count;
                    UpdateRowStates();
                }
            }

            if (cancelled)
            {
                StatusText.Text = "Batch cancelled. Later images were not converted.";
            }
            else
            {
                StatusText.Foreground = failed > 0 && done == 0 ? Res("ErrorBrush") : Res("PaperBrush");
                var text = $"Batch finished: {done} converted, {failed} failed.";
                if (failed > 0 && lastError is not null)
                {
                    text += " Last error: " + ShortStatus(lastError);
                }

                StatusText.Text = text + $" Saved in {folder}.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Batch cancelled. Later images were not converted.";
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _running = false;
            UpdateUi();
            if (_closeRequested)
            {
                _closeRequested = false;
                Close();
            }
        }
    }

    /// <summary>Runs one image conversion on a background STA thread; WPF imaging needs STA.</summary>
    private static Task<string> ConvertOnStaThreadAsync(Func<string> work, CancellationToken token)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                completion.TrySetResult(work());
            }
            catch (OperationCanceledException ex)
            {
                completion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return completion.Task;
    }

    /// <summary>Converts one image and returns the output path.</summary>
    private string ConvertOne(string sourcePath, string folder, string format, int maxWidth, int maxHeight)
    {
        BitmapSource source;
        using (var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                throw new InvalidOperationException("The image has no frames.");
            }

            var frame = decoder.Frames[0];
            frame.Freeze();
            source = frame;
        }

        if (source.PixelWidth <= 0 || source.PixelHeight <= 0)
        {
            throw new InvalidOperationException("The image has no size.");
        }

        var scale = 1.0;
        if (maxWidth > 0 && source.PixelWidth > maxWidth)
        {
            scale = Math.Min(scale, maxWidth / (double)source.PixelWidth);
        }

        if (maxHeight > 0 && source.PixelHeight > maxHeight)
        {
            scale = Math.Min(scale, maxHeight / (double)source.PixelHeight);
        }

        BitmapSource output = source;
        if (scale < 1.0)
        {
            var width = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
            var height = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
                dc.DrawImage(source, new Rect(0, 0, width, height));
            }

            var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            rendered.Freeze();
            output = rendered;
        }

        var extension = ImageEditFormats.Extension(format);
        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "image";
        }

        if (baseName.EndsWith("_EXP", StringComparison.OrdinalIgnoreCase))
        {
            baseName = baseName[..^4];
        }

        var target = AllocateOutputPath(folder, baseName + "_EXP", extension);
        ImageEditEngine.ExportToFile(output, target, format, _ffmpegPath);
        return target;
    }

    private static string AllocateOutputPath(string folder, string exportBase, string extension)
    {
        for (var index = 0; index <= 9999; index++)
        {
            var fileName = index == 0 ? exportBase + extension : $"{exportBase} ({index}){extension}";
            var candidate = Path.Combine(folder, fileName);
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("No free output name was found in that folder.");
    }

    private static bool TryParseMax(string? text, out int value)
    {
        value = 0;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0 || parsed > 32768)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static string ShortStatus(string message)
    {
        var text = (message ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (text.Length == 0)
        {
            return "conversion failed";
        }

        return text.Length <= 90 ? text : text[..89] + "…";
    }

    private void ShowError(string message)
    {
        StatusText.Foreground = Res("ErrorBrush");
        StatusText.Text = message;
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private void UpdateRowStates()
    {
        foreach (var item in _items)
        {
            item.CanRemove = !_running && !string.Equals(item.Status, "Running", StringComparison.Ordinal);
        }
    }

    private void UpdateUi()
    {
        if (EmptyPanel is null || ListScroller is null)
        {
            return;
        }

        var idle = !_running;
        EmptyPanel.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListScroller.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = _items.Count == 1 ? "1 file" : $"{_items.Count} files";
        AddFilesButton.IsEnabled = idle;
        AddFolderButton.IsEnabled = idle;
        ClearFinishedButton.IsEnabled = idle && _items.Any(IsFinished);
        ConvertButton.IsEnabled = idle && _items.Count > 0;
        ConvertButton.Content = _running ? "Converting…" : "Convert all";
        CancelButton.Content = _running ? "Cancel" : "Close";
        CancelButton.IsEnabled = true;
        FormatBox.IsEnabled = idle;
        OutputFolderBox.IsEnabled = idle;
        MaxWidthBox.IsEnabled = idle;
        MaxHeightBox.IsEnabled = idle;
        UpdateRowStates();
    }

    private void CancelClose_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            if (_cts is not null)
            {
                CancelButton.IsEnabled = false;
                StatusText.Text = "Cancelling…";
                _cts.Cancel();
            }

            return;
        }

        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_running)
        {
            return;
        }

        _closeRequested = true;
        e.Cancel = true;
        CancelButton.IsEnabled = false;
        StatusText.Text = "Cancelling…";
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
