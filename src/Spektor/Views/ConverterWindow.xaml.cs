using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Views;

/// <summary>One row in the batch list.</summary>
public sealed class BatchFileItem : INotifyPropertyChanged
{
    private string _status = "Waiting";
    private string _statusDetail = "";
    private Brush _statusBrush;
    private bool _canRemove = true;

    public BatchFileItem(string fullPath, Brush waitingBrush)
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
            if (_status == value)
            {
                return;
            }

            _status = value;
            OnPropertyChanged();
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set
        {
            if (_statusDetail == value)
            {
                return;
            }

            _statusDetail = value;
            OnPropertyChanged();
        }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set
        {
            if (ReferenceEquals(_statusBrush, value))
            {
                return;
            }

            _statusBrush = value;
            OnPropertyChanged();
        }
    }

    public bool CanRemove
    {
        get => _canRemove;
        set
        {
            if (_canRemove == value)
            {
                return;
            }

            _canRemove = value;
            OnPropertyChanged();
        }
    }

    public void SetStatus(string status, Brush brush, string detail = "")
    {
        Status = status;
        StatusBrush = brush;
        StatusDetail = detail;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class ConverterWindow : Window
{
    private const string MediaFileFilter =
        "Media files|*.mp4;*.mkv;*.webm;*.m4v;*.mov;*.avi;*.wmv;*.flv;*.ts;*.m2ts;*.mpg;*.mpeg;*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.oga;*.opus;*.aac;*.wma;*.mka|All files|*.*";

    private enum RunKind
    {
        None,
        Single,
        Batch,
        Clip
    }

    private sealed record ExportJob(
        string SourcePath,
        ClipExportOptions? Clip,
        int ClipNumber,
        string Folder,
        ExportOptions Options,
        bool IsBatch,
        string StatusPrefix,
        string ExportingStatus,
        bool Replace = false);

    private AppSettings _settings;
    private CancellationTokenSource? _runCts;
    private RunKind _runKind = RunKind.None;
    private bool _running;
    private bool _closeRequested;
    private bool _statusIsError;
    private bool _loaded;
    private bool _refreshingCodecs;
    private bool _applyingOptions;
    private bool _copyLockActive;
    private int? _resolutionBeforeCopy;
    private int? _frameRateBeforeCopy;
    private string _progressLinePrefix = "";

    private readonly DispatcherTimer _probeTimer = new();
    private CancellationTokenSource? _probeCts;
    private MediaProbeInfo? _probe;
    private string _probePath = "";
    private string _probeError = "";
    private bool _probing;

    private readonly ClipExportRequest? _clipRequest;
    private readonly bool _isClipMode;
    private int _clipCount => _clipRequest?.Clips.Count ?? 0;

    private readonly ExportPresetsService _presets;
    private bool _presetUpdating;
    private bool _presetsLoaded;

    private readonly ObservableCollection<BatchFileItem> _batch = new();

    private bool _replaceOriginalActive;
    private string? _compareOriginal;
    private string? _compareExport;
    private CompareWindow? _compareWindow;

    /// <summary>True when the last clip export replaced the original source file.</summary>
    public bool OriginalReplaced { get; private set; }

    /// <summary>Path of the original file that was replaced, when OriginalReplaced is true.</summary>
    public string? ReplacedPath { get; private set; }

    /// <summary>Called before a replace-original export starts. Return false to cancel the replace. The owner
    /// uses it to stop playback so the source file is not locked.</summary>
    public Func<Task<bool>>? BeforeReplaceAsync { get; set; }

    public ConverterWindow(AppSettings settings, string? initialSourcePath = null, ClipExportRequest? clipRequest = null)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        _settings = settings.Clone();
        ContainerBox.ItemsSource = ConversionContainerOption.All;
        ContainerBox.SelectedIndex = 0;
        ResolutionBox.ItemsSource = ResolutionOption.All;
        ResolutionBox.SelectedIndex = 0;
        FrameRateBox.ItemsSource = FrameRateOption.All;
        FrameRateBox.SelectedIndex = 0;
        CompressionSlider.Value = ExportOptions.Default.Compression;
        CompressionValueText.Text = ExportOptions.Default.Compression.ToString(CultureInfo.InvariantCulture);

        BatchList.ItemsSource = _batch;
        _presets = new ExportPresetsService();
        PresetBox.ItemsSource = new[] { "Custom" };
        PresetBox.SelectedIndex = 0;

        if (clipRequest is not null)
        {
            _isClipMode = true;
            _clipRequest = clipRequest;
            var many = clipRequest.Clips.Count > 1;
            Title = many ? "Export clips — Spektor" : "Export clip — Spektor";
            HeadingText.Text = many ? "Export clips" : "Export clip";
            SubtitleText.Text = many
                ? $"Export {clipRequest.Clips.Count} clips from this video with ffmpeg. Playback keeps running while the export runs."
                : "Export this clip with ffmpeg. Playback keeps running while the export runs.";
            SourceFilePanel.Visibility = Visibility.Collapsed;
            ClipSourcePanel.Visibility = Visibility.Visible;
            BatchPanel.Visibility = Visibility.Collapsed;
            OutputHintText.Text = "Clip files are named <name>_CLIP<N>_EXP (for example beach_CLIP1_EXP.mp4). Existing files are never overwritten; if a name is taken, Spektor adds (1), (2), and so on.";
            FooterHintText.Text = many
                ? "Clip export uses ffmpeg. The original video is not changed."
                : "Clip export uses ffmpeg. Turn on Replace original to update the video file in place.";
            ExportButton.Content = many ? "Export all" : "Export clip";
            PopulateClipSummary(clipRequest);
            SourceBox.Text = clipRequest.SourcePath;
            OutputFolderBox.Text = ExportPaths.ClipsDirectory(_settings.ExportFolder);
        }
        else if (!string.IsNullOrWhiteSpace(initialSourcePath) && File.Exists(initialSourcePath))
        {
            SourceBox.Text = initialSourcePath;
            OutputFolderBox.Text = ExportPaths.ExportsDirectory(_settings.ExportFolder);
        }
        else
        {
            OutputFolderBox.Text = ExportPaths.ExportsDirectory(_settings.ExportFolder);
        }

        _probeTimer.Interval = TimeSpan.FromMilliseconds(350);
        _probeTimer.Tick += async (_, _) =>
        {
            _probeTimer.Stop();
            await ProbeSourceAsync();
        };

        RefreshCodecLists();
        ConfigureReplacePanel();
        _loaded = true;

        ContainerBox.SelectionChanged += (_, _) => OnContainerChanged();
        VideoCodecBox.SelectionChanged += (_, _) => OnOptionsChanged();
        AudioCodecBox.SelectionChanged += (_, _) => OnOptionsChanged();
        ResolutionBox.SelectionChanged += (_, _) => OnOptionsChanged();
        FrameRateBox.SelectionChanged += (_, _) => OnOptionsChanged();
        PresetBox.SelectionChanged += (_, _) => OnPresetSelected();
        if (!_isClipMode)
        {
            SourceBox.TextChanged += (_, _) => OnSourceChanged();
        }

        UpdateBatchUi();

        if (CurrentSourcePath().Length > 0)
        {
            _ = ProbeSourceAsync();
        }
        else
        {
            UpdateEstimate();
        }

        Loaded += async (_, _) => await InitializePresetsAsync();
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private ConversionContainer SelectedContainer =>
        (ContainerBox.SelectedItem as ConversionContainerOption)?.Container ?? ConversionContainer.Mp4;

    private string CurrentSourcePath()
    {
        if (_isClipMode)
        {
            return _clipRequest?.SourcePath ?? "";
        }

        return (SourceBox.Text ?? "").Trim().Trim('"');
    }

    private ExportOptions CurrentOptions()
    {
        var container = SelectedContainer;
        var video = (VideoCodecBox.SelectedItem as VideoCodecOption)?.Value ?? VideoCodecChoice.Auto;
        var audio = (AudioCodecBox.SelectedItem as AudioCodecOption)?.Value ?? AudioCodecChoice.Auto;
        var maxHeight = (ResolutionBox.SelectedItem as ResolutionOption)?.MaxHeight;
        var frameRate = (FrameRateBox.SelectedItem as FrameRateOption)?.Value;
        var compression = (int)Math.Round(CompressionSlider.Value);
        return new ExportOptions(container, video, audio, maxHeight, compression, frameRate).Normalize();
    }

    private string? SelectedPresetName =>
        PresetBox.SelectedIndex > 0 ? PresetBox.SelectedItem as string : null;

    // =====================================================================
    // Replace original (single clip export)
    // =====================================================================

    private static ConversionContainer? ReplaceContainerFor(string sourcePath) =>
        Path.GetExtension(sourcePath).ToLowerInvariant() switch
        {
            ".mp4" => ConversionContainer.Mp4,
            ".mkv" => ConversionContainer.Mkv,
            ".webm" => ConversionContainer.WebM,
            ".mov" => ConversionContainer.Mov,
            _ => null
        };

    private void ConfigureReplacePanel()
    {
        if (!_isClipMode || _clipRequest is null)
        {
            ReplaceOriginalPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ReplaceOriginalPanel.Visibility = Visibility.Visible;
        var single = _clipRequest.Clips.Count == 1;
        var target = ReplaceContainerFor(_clipRequest.SourcePath);
        if (!single)
        {
            ReplaceOriginalCheck.IsEnabled = false;
            ReplaceOriginalCheck.IsChecked = false;
            ReplaceOriginalHint.Text = "Replace original works with one clip at a time. Select a single clip to replace the source video, or export all clips as new files.";
        }
        else if (target is null)
        {
            ReplaceOriginalCheck.IsEnabled = false;
            ReplaceOriginalCheck.IsChecked = false;
            ReplaceOriginalHint.Text = "Replace original works with MP4, MKV, WebM and MOV source files. This file is exported as a new copy in the clips folder.";
        }
        else
        {
            ReplaceOriginalCheck.IsEnabled = true;
            ReplaceOriginalHint.Text = "When on, Spektor stops playback, writes a temporary file and swaps it over the original when the export finishes. No backup is kept. Editor Mode reopens the new file after the swap.";
        }
    }

    private void ReplaceOriginalCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_clipRequest is null || ReplaceOriginalCheck is null || ReplaceOriginalPanel is null)
        {
            return;
        }

        var on = ReplaceOriginalCheck.IsChecked == true && ReplaceOriginalCheck.IsEnabled;
        _replaceOriginalActive = on;
        if (on)
        {
            var target = ReplaceContainerFor(_clipRequest.SourcePath);
            if (target is { } container)
            {
                var match = ConversionContainerOption.All.FirstOrDefault(c => c.Container == container);
                if (match is not null && !ReferenceEquals(ContainerBox.SelectedItem, match))
                {
                    // The replaced file must keep the source file type.
                    ContainerBox.SelectedItem = match;
                }
            }

            OutputHintText.Text = "Replace original is on: the clip replaces the source file in its own folder. Export writes a temp file, then swaps it in. No backup is kept.";
            FooterHintText.Text = "Clip export uses ffmpeg. Replace original updates the source video file when the export finishes.";
        }
        else
        {
            OutputHintText.Text = "Clip files are named <name>_CLIP<N>_EXP (for example beach_CLIP1_EXP.mp4). Existing files are never overwritten; if a name is taken, Spektor adds (1), (2), and so on.";
            FooterHintText.Text = "Clip export uses ffmpeg. Turn on Replace original to update the video file in place.";
        }

        UpdateControlStates();
        UpdateEstimate();
    }

    /// <summary>Prompts to open the side-by-side compare window after a finished export.</summary>
    private void QueueComparePrompt(string originalPath, string exportPath)
    {
        if (string.Equals(originalPath, exportPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _compareOriginal = originalPath;
        _compareExport = exportPath;
    }

    private void ShowComparePromptIfReady()
    {
        if (_compareOriginal is null || _compareExport is null)
        {
            return;
        }

        var original = _compareOriginal;
        var exported = _compareExport;
        _compareOriginal = null;
        _compareExport = null;
        if (!File.Exists(original) || !File.Exists(exported))
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            "Export finished.\n\nCompare the original and the exported video side by side?",
            "Compare export",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            if (_compareWindow is { IsLoaded: true })
            {
                _compareWindow.LoadPair(original, exported);
                if (_compareWindow.WindowState == WindowState.Minimized)
                {
                    _compareWindow.WindowState = WindowState.Normal;
                }

                _compareWindow.Activate();
                return;
            }

            var window = new CompareWindow(_settings.Clone(), original, exported, this);
            _compareWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_compareWindow, window))
                {
                    _compareWindow = null;
                }
            };
            window.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            ShowError("The compare window could not open: " + ex.Message);
        }
    }

    // =====================================================================
    // Clip summary (clip export mode)
    // =====================================================================

    private void PopulateClipSummary(ClipExportRequest request)
    {
        var source = request.SourcePath;
        ClipSourceNameText.Text = Path.GetFileName(source);
        ClipSourceNameText.ToolTip = source;
        ClipSourcePathText.Text = Path.GetDirectoryName(source) ?? source;
        ClipSourcePathText.ToolTip = source;
        ClipSourceCountText.Text = request.Clips.Count > 1 ? $"All {request.Clips.Count} clips" : "1 clip";

        ClipSourceList.Children.Clear();
        var mono = (FontFamily)FindResource("MonoFont");
        foreach (var clip in request.Clips)
        {
            var range = new TextBlock
            {
                Text = $"Clip {clip.ClipNumber}  ·  {FormatClipTime(clip.StartSeconds)} – {FormatClipTime(clip.EndSeconds)}",
                Foreground = Res("PaperBrush"),
                FontFamily = mono,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            var detail = new TextBlock
            {
                Text = $"{FormatClipDuration(Math.Max(0, clip.EndSeconds - clip.StartSeconds))} · {ClipFramingText(clip.Crop)}",
                Foreground = Res("AshBrush"),
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 0)
            };
            var stack = new StackPanel();
            stack.Children.Add(range);
            stack.Children.Add(detail);
            ClipSourceList.Children.Add(new Border
            {
                Background = Res("GraphiteBrush"),
                BorderBrush = Res("SlateBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Child = stack
            });
        }
    }

    private static string FormatClipTime(double seconds)
    {
        var ms = (long)Math.Round(Math.Max(0, seconds) * 1000.0);
        var hours = ms / 3_600_000;
        ms %= 3_600_000;
        var minutes = ms / 60_000;
        ms %= 60_000;
        var secs = ms / 1000;
        var millis = ms % 1000;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}.{millis:000}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{millis:000}");
    }

    private static string FormatClipDuration(double seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, seconds):0.00} s");

    private static string ClipFramingText(CropSettings? crop)
    {
        crop ??= new CropSettings(CropAspect.Original, CropFraming.Crop, default);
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

    // =====================================================================
    // Settings controls and presets
    // =====================================================================

    private void RefreshCodecLists()
    {
        if (VideoCodecBox is null || AudioCodecBox is null)
        {
            return;
        }

        _refreshingCodecs = true;
        try
        {
            var container = SelectedContainer;
            var previousVideo = (VideoCodecBox.SelectedItem as VideoCodecOption)?.Value ?? VideoCodecChoice.Auto;
            var previousAudio = (AudioCodecBox.SelectedItem as AudioCodecOption)?.Value ?? AudioCodecChoice.Auto;
            var videoOptions = VideoCodecOption.All.Where(o => ExportOptions.AllowedVideoCodecs(container).Contains(o.Value)).ToList();
            var audioOptions = AudioCodecOption.All.Where(o => ExportOptions.AllowedAudioCodecs(container).Contains(o.Value)).ToList();
            VideoCodecBox.ItemsSource = videoOptions;
            AudioCodecBox.ItemsSource = audioOptions;
            VideoCodecBox.SelectedItem = videoOptions.FirstOrDefault(o => o.Value == previousVideo) ?? videoOptions[0];
            AudioCodecBox.SelectedItem = audioOptions.FirstOrDefault(o => o.Value == previousAudio) ?? audioOptions[0];
        }
        finally
        {
            _refreshingCodecs = false;
        }

        UpdateCompressionHint();
    }

    private void OnContainerChanged()
    {
        if (_running || _applyingOptions)
        {
            return;
        }

        RefreshCodecLists();
        OnOptionsChanged();
    }

    private void UpdateCompressionHint()
    {
        if (CompressionHintText is null || VideoCodecBox is null || AudioCodecBox is null || !_loaded)
        {
            return;
        }

        CompressionHintText.Text = "Current: " + VideoConverter.DescribeCompression(CurrentOptions());
    }

    private void CompressionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CompressionValueText is null)
        {
            return;
        }

        CompressionValueText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        if (!_loaded || _running || _applyingOptions)
        {
            return;
        }

        MarkCustomPreset();
        UpdateCompressionHint();
        UpdateEstimate();
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings.Clone();
    }

    private void OnSourceChanged()
    {
        if (_running || _isClipMode)
        {
            return;
        }

        ProgressDetailText.Text = "Ready.";
        StatusText.Text = "Choose the export settings, then press Export.";

        _probe = null;
        _probePath = "";
        _probeError = "";
        _probing = false;
        CancelProbe();
        UpdateEstimate();
        _probeTimer.Stop();
        _probeTimer.Start();
    }

    private void OnOptionsChanged()
    {
        if (_running || _refreshingCodecs || _applyingOptions || !_loaded)
        {
            return;
        }

        UpdateCopyLock();
        MarkCustomPreset();
        UpdateCompressionHint();
        UpdateEstimate();
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        StatusText.Text = _isClipMode
            ? "Choose the export settings, then press Export."
            : "Choose an output folder, then press Export.";
    }

    /// <summary>
    /// In clip export mode, Video codec Copy cannot scale or compress: Resolution is locked to Keep source
    /// and Compression is off. Regular Export keeps its existing behaviour.
    /// </summary>
    private void UpdateCopyLock()
    {
        var isCopy = _isClipMode && (VideoCodecBox.SelectedItem as VideoCodecOption)?.Value == VideoCodecChoice.Copy;
        if (isCopy && !_copyLockActive)
        {
            _copyLockActive = true;
            _resolutionBeforeCopy = ResolutionBox.SelectedIndex;
            _frameRateBeforeCopy = (FrameRateBox.SelectedItem as FrameRateOption)?.Value;
            var outer = _applyingOptions;
            _applyingOptions = true;
            try
            {
                ResolutionBox.SelectedIndex = 0;
                FrameRateBox.SelectedIndex = 0;
            }
            finally
            {
                _applyingOptions = outer;
            }
        }
        else if (!isCopy && _copyLockActive)
        {
            _copyLockActive = false;
            var restore = _resolutionBeforeCopy ?? 0;
            _resolutionBeforeCopy = null;
            var restoreFps = _frameRateBeforeCopy;
            _frameRateBeforeCopy = null;
            var outer = _applyingOptions;
            _applyingOptions = true;
            try
            {
                if (restore >= 0 && restore < ResolutionBox.Items.Count)
                {
                    ResolutionBox.SelectedIndex = restore;
                }

                FrameRateBox.SelectedItem = FrameRateOption.All.FirstOrDefault(f => f.Value == restoreFps) ?? FrameRateOption.All[0];
            }
            finally
            {
                _applyingOptions = outer;
            }
        }

        if (ResolutionBox is not null)
        {
            ResolutionBox.IsEnabled = !_running && !isCopy;
        }

        if (FrameRateBox is not null)
        {
            FrameRateBox.IsEnabled = !_running && !isCopy;
        }

        if (CompressionSlider is not null)
        {
            CompressionSlider.IsEnabled = !_running && !isCopy;
        }
    }

    private async Task InitializePresetsAsync()
    {
        if (_presetsLoaded)
        {
            return;
        }

        _presetsLoaded = true;
        try
        {
            await _presets.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        RefreshPresetList(null);
    }

    private void RefreshPresetList(string? selectName)
    {
        _presetUpdating = true;
        try
        {
            var names = new List<string> { "Custom" };
            names.AddRange(_presets.Presets.Select(p => p.Name));
            PresetBox.ItemsSource = names;
            var index = 0;
            if (!string.IsNullOrEmpty(selectName))
            {
                var found = names.FindIndex(n => string.Equals(n, selectName, StringComparison.OrdinalIgnoreCase));
                if (found >= 0)
                {
                    index = found;
                }
            }

            PresetBox.SelectedIndex = index;
        }
        finally
        {
            _presetUpdating = false;
        }

        UpdatePresetButtons();
    }

    private void UpdatePresetButtons()
    {
        if (DeletePresetButton is null || SavePresetButton is null || PresetBox is null)
        {
            return;
        }

        SavePresetButton.IsEnabled = !_running;
        PresetBox.IsEnabled = !_running;
        DeletePresetButton.IsEnabled = !_running && PresetBox.SelectedIndex > 0;
    }

    private void MarkCustomPreset()
    {
        if (_presetUpdating || PresetBox is null || PresetBox.SelectedIndex <= 0)
        {
            return;
        }

        _presetUpdating = true;
        try
        {
            PresetBox.SelectedIndex = 0;
        }
        finally
        {
            _presetUpdating = false;
        }

        UpdatePresetButtons();
    }

    private void OnPresetSelected()
    {
        if (_presetUpdating || _applyingOptions || _running || !_loaded)
        {
            return;
        }

        UpdatePresetButtons();
        var name = SelectedPresetName;
        if (name is null)
        {
            return;
        }

        var preset = _presets.Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            return;
        }

        ApplyOptions(preset.Options);
        UpdateCompressionHint();
        UpdateEstimate();
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        StatusText.Text = $"Preset applied: {preset.Name}.";
    }

    private void ApplyOptions(ExportOptions options)
    {
        var normalized = (options ?? ExportOptions.Default).Normalize();
        var outer = _applyingOptions;
        _applyingOptions = true;
        try
        {
            ContainerBox.SelectedItem = ConversionContainerOption.All.FirstOrDefault(c => c.Container == normalized.Container) ?? ConversionContainerOption.All[0];
            RefreshCodecLists();
            SelectVideoCodec(normalized.VideoCodec);
            SelectAudioCodec(normalized.AudioCodec);
            _applyingOptions = true;
            ResolutionBox.SelectedItem = ResolutionOption.All.FirstOrDefault(r => r.MaxHeight == normalized.MaxHeight) ?? ResolutionOption.All[0];
            FrameRateBox.SelectedItem = FrameRateOption.All.FirstOrDefault(f => f.Value == normalized.FrameRate) ?? FrameRateOption.All[0];
            CompressionSlider.Value = normalized.Compression;
            CompressionValueText.Text = normalized.Compression.ToString(CultureInfo.InvariantCulture);
            _copyLockActive = false;
            _resolutionBeforeCopy = null;
            _frameRateBeforeCopy = null;
            UpdateCopyLock();
        }
        finally
        {
            _applyingOptions = outer;
        }
    }

    private void SelectVideoCodec(VideoCodecChoice value)
    {
        if (VideoCodecBox.ItemsSource is IEnumerable<VideoCodecOption> items)
        {
            var match = items.FirstOrDefault(o => o.Value == value);
            if (match is not null)
            {
                VideoCodecBox.SelectedItem = match;
            }
        }
    }

    private void SelectAudioCodec(AudioCodecChoice value)
    {
        if (AudioCodecBox.ItemsSource is IEnumerable<AudioCodecOption> items)
        {
            var match = items.FirstOrDefault(o => o.Value == value);
            if (match is not null)
            {
                AudioCodecBox.SelectedItem = match;
            }
        }
    }

    private async void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new NamePromptDialog(
            "Save preset",
            SelectedPresetName ?? "",
            _presets.Presets.Select(p => p.Name).ToList())
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var name = dialog.PresetName;
        if (name.Length == 0)
        {
            return;
        }

        _presets.AddOrReplace(name, CurrentOptions());
        await _presets.SaveAsync().ConfigureAwait(true);
        var saved = _presets.Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? name;
        RefreshPresetList(saved);
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        StatusText.Text = $"Preset saved: {saved}.";
    }

    private async void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var name = SelectedPresetName;
        if (name is null)
        {
            return;
        }

        _presets.Delete(name);
        await _presets.SaveAsync().ConfigureAwait(true);
        RefreshPresetList(null);
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        StatusText.Text = $"Preset deleted: {name}.";
    }

    // =====================================================================
    // Probe and estimate
    // =====================================================================

    private void CancelProbe()
    {
        var cts = _probeCts;
        _probeCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task ProbeSourceAsync()
    {
        CancelProbe();
        var source = CurrentSourcePath();
        if (source.Length == 0)
        {
            _probe = null;
            _probePath = "";
            _probeError = "";
            _probing = false;
            UpdateEstimate();
            return;
        }

        if (!File.Exists(source))
        {
            _probe = null;
            _probePath = source;
            _probeError = "Estimated size is not available. This file was not found.";
            _probing = false;
            UpdateEstimate();
            return;
        }

        var binaries = BinaryLocator.Resolve(_settings);
        if (!binaries.HasFfprobe && !binaries.HasMpv)
        {
            _probe = null;
            _probePath = source;
            _probeError = "mpv.exe or ffprobe.exe is needed to estimate the file size. Set its path in Settings.";
            _probing = false;
            UpdateEstimate();
            return;
        }

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _probing = true;
        _probeError = "";
        UpdateEstimate();
        try
        {
            var probe = await VideoConverter.ProbeBestAvailableAsync(binaries, source, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
            {
                return;
            }

            _probe = probe;
            _probePath = source;
            _probing = false;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ConversionException ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
            {
                return;
            }

            _probe = null;
            _probePath = source;
            _probeError = "Estimated size is not available. " + ex.Message;
            _probing = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
            {
                return;
            }

            _probe = null;
            _probePath = source;
            _probeError = "Estimated size is not available: " + ex.Message;
            _probing = false;
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
            }

            cts.Dispose();
        }

        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        UpdateClipNotice();
        if (EstimateValueText is null || EstimateHintText is null || !_loaded)
        {
            return;
        }

        var source = CurrentSourcePath();
        if (source.Length == 0)
        {
            EstimateValueText.Text = "—";
            EstimateHintText.Text = _isClipMode
                ? "There are no clips to export."
                : "Choose a source file to see the estimated export size.";
            return;
        }

        if (_probe is null || !string.Equals(_probePath, source, StringComparison.OrdinalIgnoreCase))
        {
            EstimateValueText.Text = "—";
            EstimateHintText.Text = !_probing && _probeError.Length > 0
                ? _probeError
                : "Reading the source file to estimate the size…";
            return;
        }

        if (_isClipMode)
        {
            UpdateClipEstimate();
            return;
        }

        var currentOptions = CurrentOptions();
        var estimate = VideoConverter.EstimateSize(currentOptions, _probe);
        if (estimate is null)
        {
            EstimateValueText.Text = "—";
            EstimateHintText.Text = VideoConverter.IsAnimatedImage(currentOptions.Container)
                ? "GIF and animated WebP are re-encoded frame by frame, so there is no size estimate."
                : "This file has no duration, so the export size cannot be estimated.";
            return;
        }

        EstimateValueText.Text = "~" + VideoConverter.FormatEstimatedSize(estimate.TotalBytes);
        var videoText = !_probe.HasVideo
            ? "no video"
            : estimate.VideoCopied
                ? "video copied"
                : "video re-encoded";
        var audioText = !_probe.HasAudio
            ? "no audio"
            : estimate.AudioCopied
                ? "audio copied"
                : "audio re-encoded";
        var durationText = estimate.DurationSeconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{estimate.DurationSeconds / 60.0:0.0} min")
            : string.Create(CultureInfo.InvariantCulture, $"{estimate.DurationSeconds:0} s");
        EstimateHintText.Text =
            $"~{VideoConverter.FormatEstimatedSize(estimate.VideoBytes)} {videoText} · ~{VideoConverter.FormatEstimatedSize(estimate.AudioBytes)} {audioText} · {durationText}. Actual size depends on the video content.";
    }

    private void UpdateClipEstimate()
    {
        if (_clipRequest is null || _probe is null || _clipRequest.Clips.Count == 0)
        {
            EstimateValueText.Text = "—";
            EstimateHintText.Text = "There are no clips to export.";
            return;
        }

        var options = CurrentOptions();
        if (VideoConverter.IsAnimatedImage(options.Container))
        {
            EstimateValueText.Text = "—";
            EstimateHintText.Text = "GIF and animated WebP are re-encoded frame by frame, so there is no size estimate. The sound track is not included.";
            return;
        }

        long totalBytes = 0;
        long videoBytes = 0;
        long audioBytes = 0;
        var duration = 0.0;
        var allVideoCopied = true;
        var allAudioCopied = true;
        var anyLayers = false;
        foreach (var clip in _clipRequest.Clips)
        {
            var timelineStart = clip.TimelineStartSeconds ?? clip.StartSeconds;
            var clipHasLayers = ClipLayerComposer.ClipHasLayers(_clipRequest.Layers, timelineStart, timelineStart + (clip.EndSeconds - clip.StartSeconds), _probe.HasVideo);
            anyLayers |= clipHasLayers;
            var clipOptions = new ClipExportOptions(options, clip.StartSeconds, clip.EndSeconds, clip.Crop, _probe.VideoWidth ?? 0, _probe.VideoHeight ?? 0, _clipRequest.Layers, clip.TimelineStartSeconds);
            var estimate = VideoConverter.EstimateClipSize(clipOptions, _probe);
            if (estimate is null)
            {
                EstimateValueText.Text = "—";
                EstimateHintText.Text = "The export size could not be estimated. Check the clip range.";
                return;
            }

            totalBytes += estimate.TotalBytes;
            videoBytes += estimate.VideoBytes;
            audioBytes += estimate.AudioBytes;
            duration += estimate.DurationSeconds;
            allVideoCopied &= estimate.VideoCopied && !clipHasLayers;
            allAudioCopied &= estimate.AudioCopied && !clipHasLayers;
        }

        EstimateValueText.Text = "~" + VideoConverter.FormatEstimatedSize(totalBytes);
        var videoText = !_probe.HasVideo ? "no video" : allVideoCopied ? "video copied" : anyLayers ? "video re-encoded with layers" : "video re-encoded";
        var audioText = !_probe.HasAudio ? "no audio" : allAudioCopied ? "audio copied" : anyLayers ? "audio re-encoded or mixed" : "audio re-encoded";
        var durationText = duration >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{duration / 60.0:0.0} min")
            : string.Create(CultureInfo.InvariantCulture, $"{duration:0} s");
        var totalText = _clipRequest.Clips.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"{_clipRequest.Clips.Count} clips total · ")
            : "";
        EstimateHintText.Text =
            $"{totalText}~{VideoConverter.FormatEstimatedSize(videoBytes)} {videoText} · ~{VideoConverter.FormatEstimatedSize(audioBytes)} {audioText} · {durationText}. Actual size depends on the video content.";
    }

    private void UpdateClipNotice()
    {
        if (ClipNoticeText is null)
        {
            return;
        }

        if (!_isClipMode || _clipRequest is null || _clipRequest.Clips.Count == 0 || _probe is null ||
            !string.Equals(_probePath, CurrentSourcePath(), StringComparison.OrdinalIgnoreCase))
        {
            ClipNoticeText.Visibility = Visibility.Collapsed;
            return;
        }

        var options = CurrentOptions();
        var notices = _clipRequest.Clips.Select(c => VideoConverter.ClipNotice(options, c.Crop, _probe)).ToList();
        var notice = notices[0];
        if (notices.Count > 1)
        {
            if (notices.Any(n => n == VideoConverter.CropCopyFallbackNotice))
            {
                notice = VideoConverter.CropCopyFallbackNotice;
            }
            else if (notices.Any(n => n == VideoConverter.CodecCopyFallbackNotice))
            {
                notice = VideoConverter.CodecCopyFallbackNotice;
            }
        }

        var layersUsed = _clipRequest.Clips.Any(c =>
        {
            var start = c.TimelineStartSeconds ?? c.StartSeconds;
            return ClipLayerComposer.ClipHasLayers(_clipRequest.Layers, start, start + (c.EndSeconds - c.StartSeconds), _probe.HasVideo);
        });
        if (layersUsed)
        {
            notice = VideoConverter.IsAnimatedImage(options.Container)
                ? VideoConverter.AnimationLayersError
                : VideoConverter.LayersNotice;
        }

        ClipNoticeText.Text = notice;
        ClipNoticeText.Visibility = Visibility.Visible;
    }

    // =====================================================================
    // File pickers
    // =====================================================================

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Choose a media file",
            Filter = MediaFileFilter,
            CheckFileExists = true,
            Multiselect = false
        };

        var current = (SourceBox.Text ?? "").Trim().Trim('"');
        try
        {
            if (File.Exists(current))
            {
                var directory = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SourceBox.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(OutputFolderBox.Text))
        {
            OutputFolderBox.Text = Path.GetDirectoryName(dialog.FileName) ?? "";
        }

        StatusText.Text = "Choose the export settings, then press Export.";
    }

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
        try
        {
            if (current.Length > 0 && Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }
            else
            {
                var source = CurrentSourcePath();
                var directory = File.Exists(source) ? Path.GetDirectoryName(source) : null;
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            OutputFolderBox.Text = dialog.FolderName;
            StatusText.Text = _isClipMode ? "Choose the export settings, then press Export." : "Choose the export settings, then press Export.";
        }
    }

    // =====================================================================
    // Export: single file, clips and batch
    // =====================================================================

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        if (_isClipMode)
        {
            await RunClipExportAsync();
            return;
        }

        var source = CurrentSourcePath();
        if (source.Length == 0 || !File.Exists(source))
        {
            ShowError("Choose an existing source file.");
            return;
        }

        var folder = (OutputFolderBox.Text ?? "").Trim().Trim('"');
        if (folder.Length == 0)
        {
            ShowError("Choose an output folder.");
            return;
        }

        var options = CurrentOptions();
        var container = ConversionContainerOption.For(options.Container);
        var binaries = BinaryLocator.Resolve(_settings);
        if (!binaries.HasFfprobe || !binaries.HasFfmpeg)
        {
            ShowError("ffmpeg.exe and ffprobe.exe are needed for export. Put both in the bin folder next to Spektor.exe, or set their paths in Settings.");
            return;
        }

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        _runKind = RunKind.Single;
        SetRunning(true);
        ProgressBar.Value = 0;
        PercentText.Text = "0%";
        ProgressDetailText.Text = "Reading source file…";
        StatusText.Text = "Reading source file with ffprobe…";
        _progressLinePrefix = "";

        try
        {
            var job = new ExportJob(source, null, 0, folder, options, false, "", $"Exporting to {container.Label}…");
            var plan = await RunJobAsync(job, binaries, token).ConfigureAwait(true);

            ProgressBar.Value = 100;
            PercentText.Text = "100%";
            ProgressDetailText.Text = "Output: " + plan.OutputPath;
            StatusText.Text = "Export finished. " + (plan.VideoCopied && plan.AudioCopied
                ? "Streams were copied without re-encoding."
                : "The file was saved in the chosen folder.") + " The file name ends in _EXP. Existing files were not changed.";
            QueueComparePrompt(source, plan.OutputPath);
        }
        catch (OperationCanceledException)
        {
            ProgressDetailText.Text = "Cancelled. The partial file was removed.";
            StatusText.Text = "Export cancelled.";
            _statusIsError = false;
            StatusText.Foreground = Res("PaperBrush");
        }
        catch (ConversionException ex)
        {
            ShowError(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ShowError("File error: " + ex.Message);
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            SetRunning(false);
            if (_closeRequested)
            {
                _closeRequested = false;
                Close();
            }
            else
            {
                ShowComparePromptIfReady();
            }
        }
    }

    private async Task RunClipExportAsync()
    {
        var request = _clipRequest;
        if (request is null || request.Clips.Count == 0)
        {
            ShowError("There are no clips to export.");
            return;
        }

        var source = request.SourcePath;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            ShowError("The source file was not found.");
            return;
        }

        var folder = (OutputFolderBox.Text ?? "").Trim().Trim('"');
        if (folder.Length == 0)
        {
            ShowError("Choose an output folder.");
            return;
        }

        var binaries = BinaryLocator.Resolve(_settings);
        if (!binaries.HasFfprobe || !binaries.HasFfmpeg)
        {
            ShowError("ffmpeg.exe and ffprobe.exe are needed for export. Put both in the bin folder next to Spektor.exe, or set their paths in Settings.");
            return;
        }

        var options = CurrentOptions();
        var total = request.Clips.Count;
        var replace = _replaceOriginalActive && total == 1;
        if (replace)
        {
            var target = ReplaceContainerFor(source);
            if (target is null)
            {
                ShowError("Replace original works with MP4, MKV, WebM and MOV source files.");
                return;
            }

            if (options.Container != target.Value)
            {
                var match = ConversionContainerOption.All.FirstOrDefault(c => c.Container == target.Value);
                if (match is not null)
                {
                    ContainerBox.SelectedItem = match;
                    options = CurrentOptions();
                }
            }

            if (options.Container != target.Value)
            {
                ShowError("Replacing the original needs the same file type as the source file.");
                return;
            }
        }

        if (replace && BeforeReplaceAsync is not null)
        {
            bool proceed;
            try
            {
                proceed = await BeforeReplaceAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
                ShowError("Playback could not be stopped for the replace: " + ex.Message);
                return;
            }

            if (!proceed)
            {
                ShowError("Replace original was cancelled. No file was changed.");
                return;
            }
        }

        var sourceWidth = _probe?.VideoWidth is > 0 ? _probe.VideoWidth.Value : 0;
        var sourceHeight = _probe?.VideoHeight is > 0 ? _probe.VideoHeight.Value : 0;

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        _runKind = RunKind.Clip;
        SetRunning(true);

        var done = 0;
        var failed = 0;
        var cancelled = false;
        string? lastError = null;
        string? lastOutput = null;

        try
        {
            for (var i = 0; i < total; i++)
            {
                token.ThrowIfCancellationRequested();
                var clip = request.Clips[i];
                ProgressBar.Value = 0;
                PercentText.Text = "0%";
                var clipOptions = new ClipExportOptions(options, clip.StartSeconds, clip.EndSeconds, clip.Crop, sourceWidth, sourceHeight, request.Layers, clip.TimelineStartSeconds);
                var container = ConversionContainerOption.For(options.Container);
                var prefix = total > 1 ? $"Clip {i + 1} of {total} · " : "";
                var exporting = total > 1
                    ? $"Exporting clip {i + 1} of {total} to {container.Label}…"
                    : $"Exporting to {container.Label}…";
                var job = new ExportJob(source, clipOptions, clip.ClipNumber, folder, options, false, prefix, exporting, replace);
                try
                {
                    var plan = await RunJobAsync(job, binaries, token).ConfigureAwait(true);
                    lastOutput = plan.OutputPath;
                    if (plan.ReplaceOutput)
                    {
                        OriginalReplaced = true;
                        ReplacedPath = plan.OutputPath;
                    }

                    done++;
                    ProgressBar.Value = 100;
                    PercentText.Text = "100%";
                    ProgressDetailText.Text = prefix + "Output: " + plan.OutputPath;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (ConversionException ex)
                {
                    failed++;
                    lastError = ex.Message;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    failed++;
                    lastError = ex.Message;
                }
            }

            if (cancelled)
            {
                ProgressDetailText.Text = "Cancelled. The partial file was removed.";
                StatusText.Text = "Export cancelled.";
            }
            else if (total == 1 && done == 1)
            {
                if (replace)
                {
                    StatusText.Text = $"Export finished. The original video was replaced with the edited clip ({Path.GetFileName(lastOutput)}).";
                }
                else
                {
                    StatusText.Text = $"Export finished. Clip saved as {Path.GetFileName(lastOutput)}. The original video was not changed.";
                    if (lastOutput is not null)
                    {
                        QueueComparePrompt(source, lastOutput);
                    }
                }
            }
            else
            {
                var where = string.IsNullOrWhiteSpace(lastOutput) ? folder : Path.GetDirectoryName(lastOutput) ?? folder;
                var text = $"{done} of {total} clip{(total == 1 ? "" : "s")} finished. Saved in {where}.";
                if (failed > 0)
                {
                    text += $" {failed} failed: {ShortStatus(lastError)}";
                }

                StatusText.Text = text;
            }
        }
        catch (OperationCanceledException)
        {
            ProgressDetailText.Text = "Cancelled. The partial file was removed.";
            StatusText.Text = "Export cancelled.";
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            SetRunning(false);
            if (_closeRequested)
            {
                _closeRequested = false;
                Close();
            }
            else
            {
                ShowComparePromptIfReady();
            }
        }
    }

    private async void ExportBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _isClipMode || _batch.Count == 0)
        {
            return;
        }

        var folder = (OutputFolderBox.Text ?? "").Trim().Trim('"');
        if (folder.Length == 0)
        {
            ShowError("Choose an output folder.");
            return;
        }

        var binaries = BinaryLocator.Resolve(_settings);
        if (!binaries.HasFfprobe || !binaries.HasFfmpeg)
        {
            ShowError("ffmpeg.exe and ffprobe.exe are needed for export. Put both in the bin folder next to Spektor.exe, or set their paths in Settings.");
            return;
        }

        var options = CurrentOptions();
        var total = _batch.Count;
        var items = _batch.ToList();
        foreach (var item in items)
        {
            item.SetStatus("Waiting", Res("AshBrush"));
        }

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        _statusIsError = false;
        StatusText.Foreground = Res("PaperBrush");
        _runKind = RunKind.Batch;
        SetRunning(true);
        ProgressBar.Value = 0;
        PercentText.Text = "0%";
        ProgressDetailText.Text = "Ready.";

        var done = 0;
        var failed = 0;
        var cancelled = false;
        string? lastError = null;

        try
        {
            for (var i = 0; i < total; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                item.SetStatus("Running", Res("SignalLightBrush"));
                UpdateBatchRowStates();
                _progressLinePrefix = $"File {i + 1} of {total} · ";
                ProgressBar.Value = 0;
                PercentText.Text = "0%";
                ProgressDetailText.Text = $"{_progressLinePrefix}{item.Name}";
                StatusText.Foreground = Res("PaperBrush");
                StatusText.Text = $"Exporting file {i + 1} of {total}: {item.Name}…";
                var job = new ExportJob(item.FullPath, null, 0, folder, options, true, _progressLinePrefix, $"Exporting file {i + 1} of {total}: {item.Name}…");
                try
                {
                    var plan = await RunJobAsync(job, binaries, token).ConfigureAwait(true);
                    item.SetStatus("Done", Res("PaperBrush"), plan.OutputPath);
                    done++;
                }
                catch (OperationCanceledException)
                {
                    item.SetStatus("Cancelled", Res("AshBrush"));
                    cancelled = true;
                    break;
                }
                catch (ConversionException ex)
                {
                    item.SetStatus("Failed: " + ShortStatus(ex.Message), Res("ErrorBrush"), ex.Message);
                    failed++;
                    lastError = ex.Message;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    item.SetStatus("Failed: " + ShortStatus(ex.Message), Res("ErrorBrush"), ex.Message);
                    failed++;
                    lastError = ex.Message;
                }
                finally
                {
                    UpdateBatchRowStates();
                }
            }

            if (cancelled)
            {
                ProgressDetailText.Text = "Cancelled. The partial file was removed.";
                StatusText.Text = "Batch cancelled. Later files were not started.";
            }
            else
            {
                var text = $"Batch finished: {done} done, {failed} failed.";
                if (failed > 0 && lastError is not null)
                {
                    text += " Last error: " + ShortStatus(lastError);
                }

                StatusText.Text = text;
            }
        }
        catch (OperationCanceledException)
        {
            ProgressDetailText.Text = "Cancelled. The partial file was removed.";
            StatusText.Text = "Batch cancelled. Later files were not started.";
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            SetRunning(false);
            if (_closeRequested)
            {
                _closeRequested = false;
                Close();
            }
        }
    }

    /// <summary>Shared job runner: probe, plan, show plan text, run ffmpeg with progress.</summary>
    private async Task<ConversionPlan> RunJobAsync(ExportJob job, BinaryResolution binaries, CancellationToken token)
    {
        _progressLinePrefix = job.StatusPrefix;
        ProgressDetailText.Text = job.StatusPrefix + "Reading source file…";
        StatusText.Text = job.StatusPrefix + "Reading source file with ffprobe…";

        var probe = await VideoConverter.ProbeAsync(binaries.FfprobePath!, job.SourcePath, token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        ConversionPlan plan;
        if (job.Clip is not null)
        {
            plan = VideoConverter.CreateClipPlan(job.Clip, probe, job.SourcePath, job.Folder, job.ClipNumber, job.Replace);
            PlanText.Text = VideoConverter.DescribeClipPlan(plan);
        }
        else if (VideoConverter.IsAnimatedImage(job.Options.Container))
        {
            plan = VideoConverter.CreatePlan(job.Options, probe, job.SourcePath, job.Folder);
            var fps = job.Options.FrameRate ?? 15;
            var label = job.Options.Container == ConversionContainer.Gif ? "GIF" : "animated WebP";
            var animText = $"{label} re-encoded at {fps.ToString(CultureInfo.InvariantCulture)} fps · no sound";
            PlanText.Text = job.IsBatch ? $"{Path.GetFileName(job.SourcePath)}: {animText}" : animText;
        }
        else
        {
            plan = VideoConverter.CreatePlan(job.Options, probe, job.SourcePath, job.Folder);
            var videoText = !probe.HasVideo
                ? "no video stream"
                : plan.VideoCopied ? "video copied unchanged"
                : plan.VideoScaled && job.Options.MaxHeight is { } cap ? $"video re-encoded at {cap}p"
                : "video re-encoded";
            var audioText = !probe.HasAudio
                ? "no audio stream"
                : plan.AudioCopied ? "audio copied unchanged" : "audio re-encoded";
            var text = $"{videoText} · {audioText}";
            if (job.Options.VideoCodec == VideoCodecChoice.Copy && !plan.VideoCopied && probe.HasVideo)
            {
                text += " · Copy cannot scale or does not fit this file type, so the video was re-encoded";
            }

            PlanText.Text = job.IsBatch ? $"{Path.GetFileName(job.SourcePath)}: {text}" : text;
        }

        ProgressDetailText.Text = job.StatusPrefix + "Output: " + plan.OutputPath;
        StatusText.Text = job.ExportingStatus;

        var progress = new Progress<ConversionProgress>(UpdateProgress);
        await VideoConverter.RunAsync(plan, binaries.FfmpegPath!, progress, token).ConfigureAwait(true);
        return plan;
    }

    private void UpdateProgress(ConversionProgress update)
    {
        if (!_running)
        {
            return;
        }

        ProgressBar.Value = Math.Clamp(update.Fraction * 100.0, 0, 100);
        PercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{update.Fraction * 100.0:0}%");

        var parts = new List<string>();
        if (update.OutTime is { } outTime)
        {
            parts.Add("Encoded " + FormatDuration(outTime));
        }

        if (update.Speed is { } speed)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{speed:0.0}× speed"));
        }

        if (parts.Count > 0)
        {
            ProgressDetailText.Text = _progressLinePrefix + string.Join(" · ", parts);
        }
    }

    private static string FormatDuration(TimeSpan time)
    {
        var total = (long)Math.Max(0, Math.Floor(time.TotalSeconds));
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var seconds = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{seconds:00}");
    }

    private static string ShortStatus(string? message)
    {
        var text = (message ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (text.Length == 0)
        {
            return "export failed";
        }

        return text.Length <= 72 ? text : text[..71] + "…";
    }

    // =====================================================================
    // Batch list
    // =====================================================================

    private static bool IsFinished(BatchFileItem item) =>
        item.Status == "Done" || item.Status == "Cancelled" || item.Status.StartsWith("Failed", StringComparison.Ordinal);

    private void UpdateBatchUi()
    {
        if (BatchEmptyPanel is null)
        {
            return;
        }

        BatchEmptyPanel.Visibility = _batch.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchListScroller.Visibility = _batch.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BatchCountText.Text = _batch.Count == 1 ? "1 file" : $"{_batch.Count} files";
        UpdateControlStates();
    }

    private void UpdateBatchRowStates()
    {
        foreach (var item in _batch)
        {
            item.CanRemove = !_running && !string.Equals(item.Status, "Running", StringComparison.Ordinal);
        }
    }

    private void AddBatchPaths(IEnumerable<string> paths)
    {
        var added = 0;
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

            if (!File.Exists(full))
            {
                continue;
            }

            if (_batch.Any(b => string.Equals(b.FullPath, full, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _batch.Add(new BatchFileItem(full, Res("AshBrush")));
            added++;
        }

        if (added > 0)
        {
            UpdateBatchUi();
        }
    }

    private void BatchAddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Add files to the batch",
            Filter = MediaFileFilter,
            CheckFileExists = true,
            Multiselect = true
        };

        try
        {
            var current = CurrentSourcePath();
            if (File.Exists(current))
            {
                var directory = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }
            }
        }
        catch (ArgumentException)
        {
        }

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            AddBatchPaths(dialog.FileNames);
        }
    }

    private void BatchAddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Add a folder of media files to the batch",
            Multiselect = false
        };

        try
        {
            var current = (OutputFolderBox.Text ?? "").Trim().Trim('"');
            if (current.Length > 0 && Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }
        }
        catch (ArgumentException)
        {
        }

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        try
        {
            var files = Directory.EnumerateFiles(dialog.FolderName, "*", SearchOption.TopDirectoryOnly)
                .Where(UrlInspector.IsKnownMediaExtension)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                ShowError("That folder has no media files.");
                return;
            }

            AddBatchPaths(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowError("The folder could not be read: " + ex.Message);
        }
    }

    private void BatchRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        if (sender is Button { Tag: BatchFileItem item } && _batch.Contains(item))
        {
            if (string.Equals(item.Status, "Running", StringComparison.Ordinal))
            {
                return;
            }

            _batch.Remove(item);
            UpdateBatchUi();
        }
    }

    private void BatchClearFinished_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        foreach (var item in _batch.Where(IsFinished).ToList())
        {
            _batch.Remove(item);
        }

        UpdateBatchUi();
    }

    // =====================================================================
    // Running state and window lifecycle
    // =====================================================================

    private void ShowError(string message)
    {
        _statusIsError = true;
        StatusText.Text = message;
        StatusText.Foreground = Res("ErrorBrush");
    }

    private void SetRunning(bool running)
    {
        _running = running;
        if (!running)
        {
            _runKind = RunKind.None;
        }

        UpdateControlStates();
        if (!running && !_statusIsError)
        {
            StatusText.Foreground = Res("PaperBrush");
        }
    }

    private void UpdateControlStates()
    {
        if (SourceBox is null || ExportButton is null)
        {
            return;
        }

        var idle = !_running;
        SourceBox.IsEnabled = idle;
        BrowseSourceButton.IsEnabled = idle;
        OutputFolderBox.IsEnabled = idle;
        BrowseFolderButton.IsEnabled = idle;
        ContainerBox.IsEnabled = idle && !_replaceOriginalActive;
        VideoCodecBox.IsEnabled = idle;
        AudioCodecBox.IsEnabled = idle;
        ResolutionBox.IsEnabled = idle && !_copyLockActive;
        FrameRateBox.IsEnabled = idle && !_copyLockActive;
        CompressionSlider.IsEnabled = idle && !_copyLockActive;

        SavePresetButton.IsEnabled = idle;
        PresetBox.IsEnabled = idle;
        DeletePresetButton.IsEnabled = idle && PresetBox.SelectedIndex > 0;

        ExportButton.IsEnabled = idle;
        ExportButton.Content = _running && (_runKind == RunKind.Single || _runKind == RunKind.Clip)
            ? "Exporting…"
            : _isClipMode ? (_clipCount > 1 ? "Export all" : "Export clip") : "Export";
        CancelButton.Content = _running ? "Cancel" : "Close";
        CancelButton.IsEnabled = true;

        BatchAddFilesButton.IsEnabled = idle;
        BatchAddFolderButton.IsEnabled = idle;
        BatchClearFinishedButton.IsEnabled = idle && _batch.Any(IsFinished);
        ExportBatchButton.IsEnabled = idle && _batch.Count > 0;
        ExportBatchButton.Content = _running && _runKind == RunKind.Batch ? "Exporting…" : $"Export batch ({_batch.Count})";
        UpdateBatchRowStates();
    }

    private void CancelClose_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            if (_runCts is not null)
            {
                CancelButton.IsEnabled = false;
                StatusText.Text = "Cancelling…";
                _runCts.Cancel();
            }

            return;
        }

        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _probeTimer.Stop();
        CancelProbe();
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
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
