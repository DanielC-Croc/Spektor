using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Models;
using Spektor.Services;
using Shapes = System.Windows.Shapes;

namespace Spektor.Views;

/// <summary>
/// Non-destructive image editor for photos, screenshots and any single-frame image the viewer can open.
/// Save stores the edit project inside Spektor; Export applies the edits and asks whether to replace the
/// original file or save a new copy. The source file is never changed until Export chooses Replace original.
/// </summary>
public partial class ImageEditorWindow : Window
{
    public sealed record PresetOption(string Name, string Label);
    public sealed record FormatOption(string Format, string Label);
    public sealed record CornerOption(WatermarkCorner Corner, string Label);

    private const double PreviewPadding = 40;
    private const double DragThresholdPx = 4;

    private readonly AppSettings _settings;
    private readonly string _sourcePath;
    private readonly string _ffmpegPath;
    private readonly PresetOption[] _presetOptions;
    private readonly FormatOption[] _formatOptions;
    private readonly CornerOption[] _cornerOptions;
    private readonly DispatcherTimer _previewTimer = new();
    private readonly DispatcherTimer _colorSettleTimer = new();

    private readonly List<ImageEditState> _undo = new();
    private readonly List<ImageEditState> _redo = new();

    private BitmapSource? _sourceBitmap;
    private BitmapSource? _previewBitmap;
    private int _sourceWidth;
    private int _sourceHeight;
    private string _sourceFormat = "";
    private string _projectKey = "";
    private ImageEditState _state = new();
    private string _savedSignature = "";
    private ImageEditTool _activeTool = ImageEditTool.Arrow;
    private ImageAnnotation? _selectedAnnotation;
    private ImageEditState? _pointerBefore;
    private ImageExportChoice _lastExportChoice;

    private double _displayWidth;
    private double _displayHeight;
    private bool _uiReady;
    private bool _loadingUi;
    private bool _loadedOnce;
    private bool _exporting;
    private bool _forceClose;

    private bool _pointerDown;
    private bool _pointerDragging;
    private Point _dragStartPreview;
    private Point _dragCurrentPreview;

    // Defaults for new annotations when nothing is selected.
    private string _annotationColorHex = ImageEditColors.DefaultAnnotation;
    private double _newThicknessPercent = 0.7;
    private double _newTextSizePercent = 5;
    private string? _pickedColorHex;

    // Undo coalescing: one slider drag, one colour picker session or one text edit = one undo step.
    private Slider? _activeUndoSlider;
    private ImageEditState? _sliderUndoSnapshot;
    private ImageEditState? _colorUndoSnapshot;
    private ImageEditState? _textUndoSnapshot;

    public ImageEditorWindow(string filePath, AppSettings settings)
    {
        _settings = settings ?? new AppSettings();
        try
        {
            _sourcePath = Path.GetFullPath(filePath ?? "");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _sourcePath = filePath ?? "";
        }

        _ffmpegPath = BinaryLocator.Resolve(_settings).FfmpegPath ?? "";
        _presetOptions = new[]
        {
            new PresetOption(ImageEditPresets.None, "None"),
            new PresetOption(ImageEditPresets.Vivid, "Vivid"),
            new PresetOption(ImageEditPresets.Mono, "Mono"),
            new PresetOption(ImageEditPresets.Warm, "Warm"),
            new PresetOption(ImageEditPresets.Cool, "Cool"),
            new PresetOption(ImageEditPresets.Fade, "Fade"),
            new PresetOption(ImageEditPresets.Custom, "Custom")
        };
        _formatOptions = new[]
        {
            new FormatOption(ImageEditFormats.Png, ImageEditFormats.DisplayName(ImageEditFormats.Png)),
            new FormatOption(ImageEditFormats.Jpeg, ImageEditFormats.DisplayName(ImageEditFormats.Jpeg)),
            new FormatOption(ImageEditFormats.WebP, ImageEditFormats.DisplayName(ImageEditFormats.WebP))
        };
        _cornerOptions = new[]
        {
            new CornerOption(WatermarkCorner.BottomRight, "Bottom right"),
            new CornerOption(WatermarkCorner.BottomLeft, "Bottom left"),
            new CornerOption(WatermarkCorner.TopRight, "Top right"),
            new CornerOption(WatermarkCorner.TopLeft, "Top left"),
            new CornerOption(WatermarkCorner.Center, "Center")
        };

        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);

        PresetBox.ItemsSource = _presetOptions;
        ExportFormatBox.ItemsSource = _formatOptions;
        WatermarkCornerBox.ItemsSource = _cornerOptions;
        PresetBox.SelectionChanged += PresetBox_SelectionChanged;

        AnnotationColorPicker.ColorChanged += AnnotationColorPicker_ColorChanged;
        WatermarkColorPicker.ColorChanged += WatermarkColorPicker_ColorChanged;

        foreach (var slider in new[]
                 {
                     BrightnessSlider, ContrastSlider, SaturationSlider, TemperatureSlider,
                     ToleranceSlider, ThicknessSlider, TextSizeSlider, WatermarkOpacitySlider, WatermarkSizeSlider
                 })
        {
            CoalesceSlider(slider);
        }

        _previewTimer.Interval = TimeSpan.FromMilliseconds(35);
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            RefreshPreviewNow();
        };
        _colorSettleTimer.Interval = TimeSpan.FromMilliseconds(400);
        _colorSettleTimer.Tick += (_, _) => CommitColorUndo();

        _uiReady = true;
        Loaded += (_, _) => LoadSource();
    }

    /// <summary>Full path of the image being edited.</summary>
    public string SourcePath => _sourcePath;

    /// <summary>Raised after the original file was replaced with the edited result.</summary>
    public event Action<string>? ImageReplaced;

    /// <summary>Raised after a new edited copy was written.</summary>
    public event Action<string>? ImageCopySaved;

    // =====================================================================
    // Loading
    // =====================================================================

    private void LoadSource()
    {
        if (string.IsNullOrWhiteSpace(_sourcePath) || !File.Exists(_sourcePath))
        {
            ShowLoadError("The image could not be opened: the file is no longer at this location.");
            return;
        }

        try
        {
            using var stream = new FileStream(_sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            _sourceBitmap = ImageEditEngine.ToBgra32(bitmap);
            _sourceWidth = _sourceBitmap.PixelWidth;
            _sourceHeight = _sourceBitmap.PixelHeight;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException
            or ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            ShowLoadError(DescribeLoadError(ex));
            return;
        }

        _sourceFormat = ImageEditFormats.FromExtension(_sourcePath);
        _projectKey = ComputeProjectKey();
        var defaultState = new ImageEditState
        {
            ExportFormat = _sourceFormat.Length > 0 ? _sourceFormat : ImageEditFormats.Png
        };
        ImageEditMath.Normalize(defaultState, _sourceWidth, _sourceHeight);

        var saved = ImageEditProjectStore.Load(_projectKey, _sourceWidth, _sourceHeight);
        string initialStatus;
        if (saved?.State is not null)
        {
            _state = saved.State.Clone();
            ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
            _savedSignature = SerializeState(_state);
            initialStatus = "Loaded the saved project for this image.";
        }
        else
        {
            _state = defaultState;
            _savedSignature = SerializeState(_state);
            initialStatus = "The original image is not changed until you export and choose Replace original.";
        }

        var fileName = Path.GetFileName(_sourcePath);
        TopFileNameText.Text = fileName;
        TopFileNameText.ToolTip = _sourcePath;
        LoadingPanel.Visibility = Visibility.Collapsed;
        _activeTool = ImageEditTool.Arrow;
        SyncToolButtons();
        _loadedOnce = true;
        SyncUiFromState();
        RefreshPreviewNow();
        UpdateUndoButtons();
        UpdateDirtyState();
        SetStatus(initialStatus);
    }

    private string ComputeProjectKey()
    {
        var fingerprint = ImageEditProjectStore.ComputeFingerprint(_sourcePath);
        if (fingerprint.Length > 0)
        {
            return fingerprint;
        }

        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(_sourcePath);
            return "path-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()[..24];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return "path-unknown";
        }
    }

    private static string DescribeLoadError(Exception ex)
    {
        if (ex is OutOfMemoryException)
        {
            return "The image is too large to open in the editor.";
        }

        var message = string.IsNullOrWhiteSpace(ex.Message) ? "The file format is not supported on this PC." : ex.Message;
        return "This image could not be opened. " + message;
    }

    private void ShowLoadError(string message)
    {
        LoadingPanel.Visibility = Visibility.Visible;
        LoadingText.Text = message;
        LoadingText.TextWrapping = TextWrapping.Wrap;
        LoadingText.TextAlignment = TextAlignment.Center;
        LoadingText.MaxWidth = 430;
        PropertiesPanel.IsEnabled = false;
        ExportButton.IsEnabled = false;
        SaveProjectButton.IsEnabled = false;
        ResetButton.IsEnabled = false;
        UndoButton.IsEnabled = false;
        RedoButton.IsEnabled = false;
        SetStatus(message, isError: true);
    }

    // =====================================================================
    // UI <-> state
    // =====================================================================

    private static string SerializeState(ImageEditState state) => JsonSerializer.Serialize(state);

    private static bool StateEquals(ImageEditState a, ImageEditState b) =>
        string.Equals(SerializeState(a), SerializeState(b), StringComparison.Ordinal);

    private bool IsDirty => _sourceBitmap is not null && !string.Equals(SerializeState(_state), _savedSignature, StringComparison.Ordinal);

    private void UpdateDirtyState()
    {
        if (_sourceBitmap is null)
        {
            return;
        }

        var name = Path.GetFileName(_sourcePath);
        Title = (IsDirty ? "● " : "") + $"{name} — Spektor Image Editor";
    }

    private void SyncUiFromState()
    {
        if (!_uiReady || _sourceBitmap is null)
        {
            return;
        }

        _loadingUi = true;
        try
        {
            ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
            if (_selectedAnnotation is not null && !_state.Annotations.Contains(_selectedAnnotation))
            {
                _selectedAnnotation = null;
            }

            PresetBox.SelectedItem = _presetOptions.FirstOrDefault(p => p.Name == _state.Preset) ?? _presetOptions[0];

            BrightnessSlider.Value = _state.Brightness;
            ContrastSlider.Value = _state.Contrast;
            SaturationSlider.Value = _state.Saturation;
            TemperatureSlider.Value = _state.Temperature;
            BrightnessValueText.Text = FormatSigned(_state.Brightness);
            ContrastValueText.Text = FormatSigned(_state.Contrast);
            SaturationValueText.Text = FormatSigned(_state.Saturation);
            TemperatureValueText.Text = FormatSigned(_state.Temperature);
            LockAspectCheck.IsChecked = _state.LockAspect;

            var output = ImageEditMath.OutputSize(_sourceWidth, _sourceHeight, _state);
            ResizeWidthBox.Text = output.Width.ToString(CultureInfo.InvariantCulture);
            ResizeHeightBox.Text = output.Height.ToString(CultureInfo.InvariantCulture);
            OutputSizeText.Text = $"Output: {output.Width} × {output.Height} px";

            var crop = ImageEditMath.CropPixels(_sourceWidth, _sourceHeight, _state);
            CropXBox.Text = crop.X.ToString(CultureInfo.InvariantCulture);
            CropYBox.Text = crop.Y.ToString(CultureInfo.InvariantCulture);
            CropWidthBox.Text = crop.Width.ToString(CultureInfo.InvariantCulture);
            CropHeightBox.Text = crop.Height.ToString(CultureInfo.InvariantCulture);

            RemoveBackgroundCheck.IsChecked = _state.RemoveBackground;
            ToleranceSlider.Value = _state.BackgroundTolerance;
            ToleranceValueText.Text = ((int)Math.Round(_state.BackgroundTolerance)).ToString(CultureInfo.InvariantCulture);

            WatermarkCheck.IsChecked = _state.Watermark.Enabled;
            WatermarkTextBox.Text = _state.Watermark.Text ?? "";
            WatermarkCornerBox.SelectedItem = _cornerOptions.FirstOrDefault(c => c.Corner == _state.Watermark.Corner) ?? _cornerOptions[0];
            WatermarkOpacitySlider.Value = _state.Watermark.Opacity;
            WatermarkOpacityValueText.Text = ((int)Math.Round(_state.Watermark.Opacity)).ToString(CultureInfo.InvariantCulture) + "%";
            WatermarkSizeSlider.Value = _state.Watermark.SizePercent;
            WatermarkSizeValueText.Text = FormatPercent(_state.Watermark.SizePercent);
            WatermarkColorPicker.SelectedColor = HexToColor(_state.Watermark.Color, Colors.White);

            var format = ImageEditFormats.Normalize(_state.ExportFormat);
            ExportFormatBox.SelectedItem = _formatOptions.FirstOrDefault(f => f.Format == format) ?? _formatOptions[0];

            TopFileMetaText.Text = $"{_sourceWidth} × {_sourceHeight} source  ·  output {output.Width} × {output.Height}  ·  {format}";

            UpdateAnnotationSelectionUi();
            RebuildAnnotationList();
            UpdateExportHint();
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void UpdateAnnotationSelectionUi()
    {
        if (!_uiReady)
        {
            return;
        }

        var wasLoading = _loadingUi;
        _loadingUi = true;
        try
        {
            var selected = _selectedAnnotation;
            SelectedAnnotationText.Text = selected is null
                ? "No annotation selected."
                : DescribeAnnotation(selected, _state.Annotations.IndexOf(selected) + 1);
            SelectedAnnotationControls.IsEnabled = selected is not null;
            SelectedTextAnnotationBox.IsEnabled = selected?.Kind == ImageAnnotationKind.Text;
            SelectedTextAnnotationBox.Text = selected?.Kind == ImageAnnotationKind.Text ? selected.Text : "";

            var thickness = selected?.ThicknessPercent ?? _newThicknessPercent;
            var textSize = selected?.TextSizePercent ?? _newTextSizePercent;
            ThicknessSlider.Value = thickness;
            ThicknessValueText.Text = thickness.ToString("0.0", CultureInfo.InvariantCulture) + "%";
            TextSizeSlider.Value = textSize;
            TextSizeValueText.Text = FormatPercent(textSize);
            DeleteAnnotationButton.IsEnabled = selected is not null;
            AnnotationColorPicker.SelectedColor = HexToColor(selected?.Color ?? _annotationColorHex, HexToColor(ImageEditColors.DefaultAnnotation, Colors.Orange));
        }
        finally
        {
            _loadingUi = wasLoading;
        }
    }

    private void RebuildAnnotationList()
    {
        if (AnnotationListPanel is null)
        {
            return;
        }

        AnnotationListPanel.Children.Clear();
        var style = (Style)FindResource("PanelRowButton");
        var wash = TryFindResource("SelectionWashBrush") as Brush ?? Brushes.Transparent;
        var accent = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;
        var fog = TryFindResource("FogBrush") as Brush ?? Brushes.LightGray;
        for (var i = 0; i < _state.Annotations.Count; i++)
        {
            var annotation = _state.Annotations[i];
            var isSelected = ReferenceEquals(annotation, _selectedAnnotation);
            var row = new Button
            {
                Style = style,
                Tag = annotation,
                Background = isSelected ? wash : Brushes.Transparent,
                Foreground = isSelected ? accent : fog,
                ToolTip = "Click to select this annotation"
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var swatch = new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(HexToColor(annotation.Color, Colors.Orange)),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };
            var label = new TextBlock
            {
                Text = DescribeAnnotation(annotation, i + 1),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected ? accent : fog
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(swatch);
            grid.Children.Add(label);
            row.Content = grid;
            row.Click += AnnotationRow_Click;
            AnnotationListPanel.Children.Add(row);
        }
    }

    private static string DescribeAnnotation(ImageAnnotation annotation, int number)
    {
        if (number <= 0)
        {
            number = 1;
        }

        return annotation.Kind switch
        {
            ImageAnnotationKind.Arrow => $"Arrow {number}",
            ImageAnnotationKind.Box => $"Box {number}",
            _ => $"Text {number}: {OneLinePreview(annotation.Text, 22)}"
        };
    }

    private static string OneLinePreview(string? text, int maxLength)
    {
        var clean = (text ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (clean.Length == 0)
        {
            return "(empty)";
        }

        return clean.Length <= maxLength ? clean : clean[..(maxLength - 1)] + "…";
    }

    private static string FormatSigned(double value)
    {
        var rounded = (int)Math.Round(value);
        return rounded > 0 ? "+" + rounded.ToString(CultureInfo.InvariantCulture) : rounded.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatPercent(double value) => value.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static Color HexToColor(string? hex, Color fallback) =>
        ImageEditColors.TryParse(hex, out var r, out var g, out var b) ? Color.FromRgb(r, g, b) : fallback;

    private static string ColorToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void UpdateExportHint()
    {
        if (ExportHintText is null)
        {
            return;
        }

        var format = ImageEditFormats.Normalize(_state.ExportFormat);
        var sourceFormat = ImageEditFormats.FromExtension(_sourcePath);
        string text;
        if (sourceFormat.Length == 0)
        {
            text = "This image type cannot be replaced in place. Export will save a new copy.";
        }
        else if (sourceFormat == format)
        {
            text = "Export lets you replace the original file or save a new copy.";
        }
        else
        {
            text = $"This format differs from the original file, so Export will save a new copy. Switch to {ImageEditFormats.DisplayName(sourceFormat)} to replace the original.";
        }

        if (format == ImageEditFormats.WebP && string.IsNullOrEmpty(_ffmpegPath))
        {
            text += " WebP needs ffmpeg.exe (Settings → Media tool paths).";
        }

        ExportHintText.Text = text;
    }

    private void SetStatus(string message, bool isError = false)
    {
        if (StatusText is null)
        {
            return;
        }

        StatusText.Text = message ?? "";
        StatusText.Foreground = (Brush)FindResource(isError ? "ErrorBrush" : "FogBrush");
        StatusText.ToolTip = string.IsNullOrEmpty(message) ? null : message;
    }

    private void UpdateUndoButtons()
    {
        if (UndoButton is null)
        {
            return;
        }

        UndoButton.IsEnabled = _undo.Count > 0 && !_exporting;
        RedoButton.IsEnabled = _redo.Count > 0 && !_exporting;
    }

    private void RecordUndo(ImageEditState before)
    {
        if (StateEquals(before, _state))
        {
            return;
        }

        _undo.Add(before.Clone());
        if (_undo.Count > 80)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
        UpdateUndoButtons();
        UpdateDirtyState();
    }

    // =====================================================================
    // Undo coalescing
    // =====================================================================

    private void CoalesceSlider(Slider slider)
    {
        slider.PreviewMouseLeftButtonDown += (_, _) => BeginSliderEdit(slider);
        slider.PreviewMouseLeftButtonUp += (_, _) => EndSliderEdit(slider);
        slider.LostMouseCapture += (_, _) => EndSliderEdit(slider);
    }

    private void BeginSliderEdit(Slider slider)
    {
        if (_activeUndoSlider is not null)
        {
            EndSliderEdit(_activeUndoSlider);
        }

        _activeUndoSlider = slider;
        _sliderUndoSnapshot = _state.Clone();
    }

    private void EndSliderEdit(Slider slider)
    {
        if (!ReferenceEquals(_activeUndoSlider, slider) || _sliderUndoSnapshot is null)
        {
            return;
        }

        var snapshot = _sliderUndoSnapshot;
        _activeUndoSlider = null;
        _sliderUndoSnapshot = null;
        RecordUndo(snapshot);
        UpdateDirtyState();
    }

    /// <summary>For keyboard and wheel changes on a slider: returns a snapshot only when no mouse drag is coalescing.</summary>
    private ImageEditState? BeginDiscreteSliderMutation(Slider slider)
    {
        if (ReferenceEquals(_activeUndoSlider, slider))
        {
            return null;
        }

        return _state.Clone();
    }

    private void FlushPendingEdits()
    {
        if (_activeUndoSlider is not null)
        {
            EndSliderEdit(_activeUndoSlider);
        }

        if (_colorUndoSnapshot is not null)
        {
            CommitColorUndo();
        }

        if (_textUndoSnapshot is not null)
        {
            CommitTextUndo();
        }

        _previewTimer.Stop();
    }

    private void BeginColorUndo()
    {
        if (_colorUndoSnapshot is null)
        {
            _colorUndoSnapshot = _state.Clone();
        }

        _colorSettleTimer.Stop();
        _colorSettleTimer.Start();
    }

    private void CommitColorUndo()
    {
        _colorSettleTimer.Stop();
        var snapshot = _colorUndoSnapshot;
        _colorUndoSnapshot = null;
        if (snapshot is not null)
        {
            RecordUndo(snapshot);
            UpdateDirtyState();
        }
    }

    private void CommitTextUndo()
    {
        var snapshot = _textUndoSnapshot;
        _textUndoSnapshot = null;
        if (snapshot is not null)
        {
            RecordUndo(snapshot);
            UpdateDirtyState();
        }
    }

    // =====================================================================
    // Preview rendering and overlay
    // =====================================================================

    private void SchedulePreview()
    {
        if (!_uiReady || _sourceBitmap is null)
        {
            return;
        }

        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void RefreshPreviewNow()
    {
        if (!_uiReady || _sourceBitmap is null)
        {
            return;
        }

        _previewTimer.Stop();
        try
        {
            ImageEditState renderState;
            if (_activeTool == ImageEditTool.Crop)
            {
                // Crop mode shows the whole (rotated/flipped) image so the current crop can be
                // seen and a new crop can be dragged; adjustments stay live, overlays hide.
                renderState = _state.Clone();
                ImageEditMath.ResetCrop(renderState);
                renderState.ResizeWidth = null;
                renderState.ResizeHeight = null;
                renderState.Annotations.Clear();
                renderState.Watermark.Enabled = false;
                renderState.RemoveBackground = false;
            }
            else
            {
                renderState = _state;
            }

            var preview = ImageEditEngine.RenderPreview(_sourceBitmap, renderState);
            _previewBitmap = preview;
            PreviewImage.Source = preview;
            LoadingPanel.Visibility = Visibility.Collapsed;
            LayoutPreview();
        }
        catch (Exception ex) when (ex is OutOfMemoryException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            SetStatus("The preview could not be drawn: " + ex.Message, isError: true);
        }
    }

    private void LayoutPreview()
    {
        if (_previewBitmap is null || PreviewStage is null)
        {
            return;
        }

        var availableWidth = PreviewArea.ActualWidth - PreviewPadding;
        var availableHeight = PreviewArea.ActualHeight - PreviewPadding;
        if (double.IsNaN(availableWidth) || availableWidth <= 20)
        {
            availableWidth = 780;
        }

        if (double.IsNaN(availableHeight) || availableHeight <= 20)
        {
            availableHeight = 560;
        }

        var scale = Math.Min(availableWidth / _previewBitmap.PixelWidth, availableHeight / _previewBitmap.PixelHeight);
        scale = Math.Clamp(scale, 0.02, 4.0);
        _displayWidth = Math.Max(1, Math.Round(_previewBitmap.PixelWidth * scale));
        _displayHeight = Math.Max(1, Math.Round(_previewBitmap.PixelHeight * scale));

        PreviewStage.Width = _displayWidth + 2;
        PreviewStage.Height = _displayHeight + 2;
        PreviewImage.Width = _displayWidth;
        PreviewImage.Height = _displayHeight;
        PreviewOverlay.Width = _displayWidth;
        PreviewOverlay.Height = _displayHeight;
        RedrawOverlay();
    }

    private void PreviewArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_previewBitmap is not null)
        {
            LayoutPreview();
        }
    }

    private Point ToNormalized(Point previewPoint) => new(
        Math.Clamp(previewPoint.X / Math.Max(1.0, _displayWidth), 0, 1),
        Math.Clamp(previewPoint.Y / Math.Max(1.0, _displayHeight), 0, 1));

    private void AddOverlayRect(double x, double y, double width, double height, Brush? fill, Brush? stroke, double thickness, bool dashed = false)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var rect = new Shapes.Rectangle
        {
            Width = width,
            Height = height,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = thickness,
            SnapsToDevicePixels = true
        };
        if (dashed && stroke is not null)
        {
            rect.StrokeDashArray = new DoubleCollection { 4, 3 };
        }

        if (stroke is not null)
        {
            rect.RadiusX = 2;
            rect.RadiusY = 2;
        }

        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        PreviewOverlay.Children.Add(rect);
    }

    private void RedrawOverlay()
    {
        if (PreviewOverlay is null)
        {
            return;
        }

        PreviewOverlay.Children.Clear();
        var width = _displayWidth;
        var height = _displayHeight;
        if (_previewBitmap is null || width <= 2 || height <= 2)
        {
            return;
        }

        var accent = TryFindResource("SignalBrush") as Brush ?? Brushes.Orange;
        var accentLight = TryFindResource("SignalLightBrush") as Brush ?? Brushes.Orange;

        if (_activeTool == ImageEditTool.Crop)
        {
            var full = _state.Clone();
            ImageEditMath.ResetCrop(full);
            var (ax, ay) = ImageEditMath.MapSourceToOutputNormalized(full, _state.CropX, _state.CropY);
            var (bx, by) = ImageEditMath.MapSourceToOutputNormalized(full, _state.CropX + _state.CropWidth, _state.CropY + _state.CropHeight);
            var rx = Math.Round(Math.Clamp(Math.Min(ax, bx), 0, 1) * width);
            var ry = Math.Round(Math.Clamp(Math.Min(ay, by), 0, 1) * height);
            var rw = Math.Max(1, Math.Round(Math.Abs(bx - ax) * width));
            var rh = Math.Max(1, Math.Round(Math.Abs(by - ay) * height));

            var dim = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
            dim.Freeze();
            AddOverlayRect(0, 0, width, ry, dim, null, 0);
            AddOverlayRect(0, ry + rh, width, height - ry - rh, dim, null, 0);
            AddOverlayRect(0, ry, rx, rh, dim, null, 0);
            AddOverlayRect(rx + rw, ry, width - rx - rw, rh, dim, null, 0);
            AddOverlayRect(rx, ry, rw, rh, null, accent, 2);

            foreach (var (hx, hy) in new[] { (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh) })
            {
                var handle = new Shapes.Rectangle
                {
                    Width = 9,
                    Height = 9,
                    Fill = Brushes.White,
                    Stroke = accent,
                    StrokeThickness = 1.5,
                    RadiusX = 1.5,
                    RadiusY = 1.5
                };
                Canvas.SetLeft(handle, Math.Clamp(hx - 4.5, 0, width - 9));
                Canvas.SetTop(handle, Math.Clamp(hy - 4.5, 0, height - 9));
                PreviewOverlay.Children.Add(handle);
            }

            if (_pointerDown && _pointerDragging)
            {
                var p1 = ClampToFrame(_dragStartPreview);
                var p2 = ClampToFrame(_dragCurrentPreview);
                var draftFill = new SolidColorBrush(Color.FromArgb(40, 255, 155, 79));
                draftFill.Freeze();
                AddOverlayRect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y), draftFill, accentLight, 1.6, dashed: true);
            }

            return;
        }

        // Selected annotation marker.
        var selected = _selectedAnnotation;
        if (selected is not null && _state.Annotations.Contains(selected))
        {
            if (selected.Kind == ImageAnnotationKind.Text)
            {
                var marker = new Shapes.Ellipse
                {
                    Width = 12,
                    Height = 12,
                    Stroke = accentLight,
                    StrokeThickness = 1.6
                };
                Canvas.SetLeft(marker, Math.Clamp(selected.X * width - 6, 0, Math.Max(0, width - 12)));
                Canvas.SetTop(marker, Math.Clamp(selected.Y * height - 6, 0, Math.Max(0, height - 12)));
                PreviewOverlay.Children.Add(marker);
            }
            else
            {
                double x1;
                double y1;
                double x2;
                double y2;
                if (selected.Kind == ImageAnnotationKind.Arrow)
                {
                    x1 = Math.Min(selected.X, selected.X2) * width;
                    y1 = Math.Min(selected.Y, selected.Y2) * height;
                    x2 = Math.Max(selected.X, selected.X2) * width;
                    y2 = Math.Max(selected.Y, selected.Y2) * height;
                }
                else
                {
                    x1 = selected.X * width;
                    y1 = selected.Y * height;
                    x2 = (selected.X + selected.Width) * width;
                    y2 = (selected.Y + selected.Height) * height;
                }

                var pad = 8 + Math.Max(1, selected.ThicknessPercent / 100.0 * Math.Min(width, height));
                AddOverlayRect(
                    Math.Max(0, x1 - pad),
                    Math.Max(0, y1 - pad),
                    Math.Max(2, x2 - x1 + pad * 2),
                    Math.Max(2, y2 - y1 + pad * 2),
                    null,
                    accentLight,
                    1.4,
                    dashed: true);
            }
        }

        // Draft arrow or box while dragging.
        if (_pointerDown && _pointerDragging && _activeTool is ImageEditTool.Arrow or ImageEditTool.Box)
        {
            var p1 = ClampToFrame(_dragStartPreview);
            var p2 = ClampToFrame(_dragCurrentPreview);
            if (_activeTool == ImageEditTool.Box)
            {
                AddOverlayRect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y), null, accentLight, 2, dashed: true);
            }
            else
            {
                PreviewOverlay.Children.Add(new Shapes.Line
                {
                    X1 = p1.X,
                    Y1 = p1.Y,
                    X2 = p2.X,
                    Y2 = p2.Y,
                    Stroke = accentLight,
                    StrokeThickness = 2.4,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
                var dot = new Shapes.Ellipse { Width = 8, Height = 8, Fill = accentLight };
                Canvas.SetLeft(dot, p1.X - 4);
                Canvas.SetTop(dot, p1.Y - 4);
                PreviewOverlay.Children.Add(dot);
            }
        }
    }

    private Point ClampToFrame(Point point) => new(
        Math.Clamp(point.X, 0, _displayWidth),
        Math.Clamp(point.Y, 0, _displayHeight));

    // =====================================================================
    // Pointer tools: crop, arrows, boxes, text and colour picker
    // =====================================================================

    private void Preview_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_sourceBitmap is null || _exporting || _pointerDown)
        {
            return;
        }

        _pointerDown = true;
        _pointerDragging = false;
        _pointerBefore = _state.Clone();
        _dragStartPreview = ClampToFrame(e.GetPosition(ImageFrame));
        _dragCurrentPreview = _dragStartPreview;
        ImageFrame.CaptureMouse();
        e.Handled = true;
    }

    private void Preview_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerDown)
        {
            return;
        }

        var current = ClampToFrame(e.GetPosition(ImageFrame));
        if (!_pointerDragging &&
            Math.Abs(current.X - _dragStartPreview.X) + Math.Abs(current.Y - _dragStartPreview.Y) > DragThresholdPx)
        {
            _pointerDragging = true;
        }

        _dragCurrentPreview = current;
        if (_pointerDragging && _activeTool is ImageEditTool.Crop or ImageEditTool.Arrow or ImageEditTool.Box)
        {
            RedrawOverlay();
        }
    }

    private void Preview_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown)
        {
            return;
        }

        _dragCurrentPreview = ClampToFrame(e.GetPosition(ImageFrame));
        var startNormalized = ToNormalized(_dragStartPreview);
        var endNormalized = ToNormalized(_dragCurrentPreview);
        var wasDragging = _pointerDragging;
        var wasClick = !_pointerDragging;
        var before = _pointerBefore;
        _pointerDown = false;
        _pointerDragging = false;
        _pointerBefore = null;
        if (ImageFrame.IsMouseCaptured)
        {
            ImageFrame.ReleaseMouseCapture();
        }

        if (before is null || _sourceBitmap is null)
        {
            RedrawOverlay();
            return;
        }

        switch (_activeTool)
        {
            case ImageEditTool.Crop:
                if (wasDragging && ImageEditMath.Distance(startNormalized.X, startNormalized.Y, endNormalized.X, endNormalized.Y) > ImageEditMath.MinimumDragDistance)
                {
                    var full = _state.Clone();
                    ImageEditMath.ResetCrop(full);
                    var (ax, ay) = ImageEditMath.MapOutputToSourceNormalized(full, startNormalized.X, startNormalized.Y);
                    var (bx, by) = ImageEditMath.MapOutputToSourceNormalized(full, endNormalized.X, endNormalized.Y);
                    ImageEditMath.SetCropFromSourcePoints(_state, ax, ay, bx, by);
                    ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
                    _selectedAnnotation = null;
                    RecordUndo(before);
                    SyncUiFromState();
                    RefreshPreviewNow();
                    var crop = ImageEditMath.CropPixels(_sourceWidth, _sourceHeight, _state);
                    SetStatus($"Crop set to {crop.Width} × {crop.Height} px at {crop.X}, {crop.Y}.");
                }
                else
                {
                    RedrawOverlay();
                }

                break;

            case ImageEditTool.Arrow:
            case ImageEditTool.Box:
                if (wasDragging)
                {
                    var kind = _activeTool == ImageEditTool.Arrow ? ImageAnnotationKind.Arrow : ImageAnnotationKind.Box;
                    var annotation = ImageEditMath.CreateAnnotation(kind, startNormalized.X, startNormalized.Y, endNormalized.X, endNormalized.Y, ColorToHex(AnnotationColorPicker.SelectedColor));
                    annotation.ThicknessPercent = CurrentThicknessPercent();
                    annotation.TextSizePercent = CurrentTextSizePercent();
                    if (ImageEditMath.IsUsableAnnotation(annotation))
                    {
                        _state.Annotations.Add(annotation);
                        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
                        _selectedAnnotation = annotation;
                        RecordUndo(before);
                        SyncUiFromState();
                        RefreshPreviewNow();
                        SetStatus(kind == ImageAnnotationKind.Arrow ? "Arrow added." : "Box added.");
                        break;
                    }
                }

                RedrawOverlay();
                break;

            case ImageEditTool.Text:
                if (wasClick || wasDragging)
                {
                    var annotation = ImageEditMath.CreateAnnotation(ImageAnnotationKind.Text, startNormalized.X, startNormalized.Y, startNormalized.X, startNormalized.Y, ColorToHex(AnnotationColorPicker.SelectedColor));
                    var label = (NextTextAnnotationBox.Text ?? "").Trim();
                    annotation.Text = label.Length > 0 ? label : "Text";
                    annotation.TextSizePercent = CurrentTextSizePercent();
                    annotation.ThicknessPercent = CurrentThicknessPercent();
                    _state.Annotations.Add(annotation);
                    ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
                    _selectedAnnotation = annotation;
                    RecordUndo(before);
                    SyncUiFromState();
                    RefreshPreviewNow();
                    SetStatus("Text added. Change its label in the Annotations panel.");
                }

                break;

            case ImageEditTool.PickColor:
                PickColorAt(startNormalized);
                RedrawOverlay();
                break;
        }
    }

    private void Preview_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_pointerDown)
        {
            return;
        }

        _pointerDown = false;
        _pointerDragging = false;
        _pointerBefore = null;
        RedrawOverlay();
    }

    private double CurrentThicknessPercent() => Math.Clamp(ThicknessSlider.Value, 0.1, 5);

    private double CurrentTextSizePercent() => Math.Clamp(TextSizeSlider.Value, 1, 30);

    private void PickColorAt(Point normalized)
    {
        if (_previewBitmap is null)
        {
            return;
        }

        var (r, g, b, a) = ImageEditEngine.SampleBitmapPixel(_previewBitmap, normalized.X, normalized.Y);
        var hex = $"#{r:X2}{g:X2}{b:X2}";
        _pickedColorHex = hex;
        PickedColorSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        PickedColorText.Text = $"{hex}  ·  alpha {(int)Math.Round(a / 255.0 * 100)}%";
        SetStatus($"Picked {hex}. Use it for annotations or the watermark.");
    }

    private void CopyPickedColor_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_pickedColorHex))
        {
            SetStatus("Pick a color on the preview first.", isError: true);
            return;
        }

        try
        {
            Clipboard.SetText(_pickedColorHex);
            SetStatus($"Copied {_pickedColorHex} to the clipboard.");
        }
        catch (COMException)
        {
            SetStatus("The clipboard is busy. Try again.", isError: true);
        }
    }

    private void UsePickedColor_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_pickedColorHex) || _sourceBitmap is null)
        {
            SetStatus("Pick a color on the preview first.", isError: true);
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _annotationColorHex = _pickedColorHex;
        if (_selectedAnnotation is not null)
        {
            _selectedAnnotation.Color = _pickedColorHex;
        }

        _state.Watermark.Color = _pickedColorHex;
        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus($"Color {_pickedColorHex} applied to annotations and the watermark.");
    }

    // =====================================================================
    // Tools
    // =====================================================================

    private void SyncToolButtons()
    {
        CropToolButton.IsChecked = _activeTool == ImageEditTool.Crop;
        ArrowToolButton.IsChecked = _activeTool == ImageEditTool.Arrow;
        BoxToolButton.IsChecked = _activeTool == ImageEditTool.Box;
        TextToolButton.IsChecked = _activeTool == ImageEditTool.Text;
        PickColorToolButton.IsChecked = _activeTool == ImageEditTool.PickColor;
        ImageFrame.Cursor = Cursors.Cross;
    }

    private void SetTool(ImageEditTool tool, bool announce)
    {
        if (_activeTool == tool && _loadedOnce)
        {
            SyncToolButtons();
            return;
        }

        var previous = _activeTool;
        _activeTool = tool;
        SyncToolButtons();
        if (_loadedOnce && previous != tool)
        {
            RefreshPreviewNow();
        }

        RedrawOverlay();
        if (!announce)
        {
            return;
        }

        SetStatus(tool switch
        {
            ImageEditTool.Crop => "Crop: drag a rectangle on the preview to choose the new crop. Values in the Crop panel stay in sync.",
            ImageEditTool.Arrow => "Arrow: drag from the tail to the tip on the preview.",
            ImageEditTool.Box => "Box: drag a rectangle around the area to highlight.",
            ImageEditTool.Text => "Text: click the preview to place the text from the Annotations panel.",
            _ => "Pick color: click the preview to read a pixel color."
        });
    }

    private void CropTool_Click(object sender, RoutedEventArgs e) => SetTool(ImageEditTool.Crop, true);

    private void ArrowTool_Click(object sender, RoutedEventArgs e) => SetTool(ImageEditTool.Arrow, true);

    private void BoxTool_Click(object sender, RoutedEventArgs e) => SetTool(ImageEditTool.Box, true);

    private void TextTool_Click(object sender, RoutedEventArgs e) => SetTool(ImageEditTool.Text, true);

    private void PickColorTool_Click(object sender, RoutedEventArgs e) => SetTool(ImageEditTool.PickColor, true);

    // =====================================================================
    // Transform: rotate, flip, resize, crop
    // =====================================================================

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => RotateBy(-1);

    private void RotateRight_Click(object sender, RoutedEventArgs e) => RotateBy(1);

    private void RotateRight() => RotateBy(1);

    private void RotateBy(int quarterTurns)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.RotationQuarterTurns = ((_state.RotationQuarterTurns + quarterTurns) % 4 + 4) % 4;
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        _selectedAnnotation = null;
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus(quarterTurns > 0 ? "Rotated 90° right." : "Rotated 90° left.");
    }

    private void FlipHorizontal_Click(object sender, RoutedEventArgs e) => ToggleFlip(horizontal: true);

    private void FlipVertical_Click(object sender, RoutedEventArgs e) => ToggleFlip(horizontal: false);

    private void ToggleFlip(bool horizontal)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        if (horizontal)
        {
            _state.FlipHorizontal = !_state.FlipHorizontal;
        }
        else
        {
            _state.FlipVertical = !_state.FlipVertical;
        }

        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        RecordUndo(before);
        _selectedAnnotation = null;
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus(horizontal ? "Flipped left to right." : "Flipped top to bottom.");
    }

    private void ResizeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (sender is TextBox box)
            {
                CommitResizeEdit(box);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SyncUiFromState();
        }
    }

    private void ResizeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            CommitResizeEdit(box);
        }
    }

    private void CommitResizeEdit(TextBox box)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null)
        {
            return;
        }

        if (!int.TryParse((box.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value < 1 || value > ImageEditMath.MaxOutputDimension)
        {
            SetStatus($"Enter a whole number from 1 to {ImageEditMath.MaxOutputDimension} pixels for the size.", isError: true);
            SyncUiFromState();
            return;
        }

        var current = ImageEditMath.OutputSize(_sourceWidth, _sourceHeight, _state);
        var editWidth = ReferenceEquals(box, ResizeWidthBox);
        if ((editWidth && value == current.Width) || (!editWidth && value == current.Height))
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        ImageEditMath.ApplyResizeEdit(_state, _sourceWidth, _sourceHeight, editWidth, value);
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            SyncUiFromState();
            return;
        }

        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        var output = ImageEditMath.OutputSize(_sourceWidth, _sourceHeight, _state);
        SetStatus($"Output size set to {output.Width} × {output.Height} px.");
    }

    private void LockAspectCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _sourceBitmap is null)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.LockAspect = LockAspectCheck.IsChecked == true;
        RecordUndo(before);
    }

    private void ResetResize_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.ResizeWidth = null;
        _state.ResizeHeight = null;
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus("Output size reset to the natural size after crop and rotation.");
    }

    private void CropBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitCropEdit();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SyncUiFromState();
        }
    }

    private void CropBox_LostFocus(object sender, RoutedEventArgs e) => CommitCropEdit();

    private void CommitCropEdit()
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null)
        {
            return;
        }

        if (!TryParseInt(CropXBox.Text, out var x) || !TryParseInt(CropYBox.Text, out var y) ||
            !TryParseInt(CropWidthBox.Text, out var w) || !TryParseInt(CropHeightBox.Text, out var h))
        {
            SetStatus("Crop X, Y, W and H must be whole pixel numbers.", isError: true);
            SyncUiFromState();
            return;
        }

        x = Math.Clamp(x, 0, _sourceWidth - 1);
        y = Math.Clamp(y, 0, _sourceHeight - 1);
        w = Math.Clamp(w, 1, _sourceWidth - x);
        h = Math.Clamp(h, 1, _sourceHeight - y);

        FlushPendingEdits();
        var before = _state.Clone();
        _state.CropX = x / (double)_sourceWidth;
        _state.CropY = y / (double)_sourceHeight;
        _state.CropWidth = w / (double)_sourceWidth;
        _state.CropHeight = h / (double)_sourceHeight;
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            SyncUiFromState();
            return;
        }

        RecordUndo(before);
        _selectedAnnotation = null;
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus($"Crop set to {w} × {h} px at {x}, {y}.");
    }

    private static bool TryParseInt(string? text, out int value) =>
        int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private void ResetCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        ImageEditMath.ResetCrop(_state);
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus("Crop reset to the whole image.");
    }

    // =====================================================================
    // Presets, colour and background
    // =====================================================================

    private void PresetBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || PresetBox.SelectedItem is not PresetOption option)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        if (option.Name == ImageEditPresets.Custom)
        {
            if (_state.Preset == ImageEditPresets.Custom)
            {
                return;
            }

            _state.Preset = ImageEditPresets.Custom;
            RecordUndo(before);
            return;
        }

        ImageEditPresets.Apply(_state, option.Name);
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus(option.Name == ImageEditPresets.None ? "Color adjustments reset." : $"Preset applied: {option.Name}.");
    }

    private void SelectPresetInUi(string name)
    {
        var wasLoading = _loadingUi;
        _loadingUi = true;
        try
        {
            PresetBox.SelectedItem = _presetOptions.FirstOrDefault(p => p.Name == name) ?? _presetOptions[0];
        }
        finally
        {
            _loadingUi = wasLoading;
        }
    }

    private void AdjustmentSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || sender is not Slider slider)
        {
            return;
        }

        var snapshot = BeginDiscreteSliderMutation(slider);
        _state.Brightness = BrightnessSlider.Value;
        _state.Contrast = ContrastSlider.Value;
        _state.Saturation = SaturationSlider.Value;
        _state.Temperature = TemperatureSlider.Value;
        _state.Preset = ImageEditPresets.Custom;
        BrightnessValueText.Text = FormatSigned(_state.Brightness);
        ContrastValueText.Text = FormatSigned(_state.Contrast);
        SaturationValueText.Text = FormatSigned(_state.Saturation);
        TemperatureValueText.Text = FormatSigned(_state.Temperature);
        SelectPresetInUi(ImageEditPresets.Custom);
        SchedulePreview();
        if (snapshot is not null)
        {
            RecordUndo(snapshot);
        }
    }

    private void ResetAdjustments_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        ImageEditPresets.Apply(_state, ImageEditPresets.None);
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus("Color adjustments reset.");
    }

    private void RemoveBackgroundCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.RemoveBackground = RemoveBackgroundCheck.IsChecked == true;
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        RefreshPreviewNow();
        SetStatus(_state.RemoveBackground
            ? "Background removal is on. Raise the tolerance if parts of the background stay."
            : "Background removal is off.");
    }

    private void ToleranceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || sender is not Slider slider)
        {
            return;
        }

        var snapshot = BeginDiscreteSliderMutation(slider);
        _state.BackgroundTolerance = Math.Clamp(ToleranceSlider.Value, 0, 100);
        ToleranceValueText.Text = ((int)Math.Round(_state.BackgroundTolerance)).ToString(CultureInfo.InvariantCulture);
        SchedulePreview();
        if (snapshot is not null)
        {
            RecordUndo(snapshot);
        }
    }

    // =====================================================================
    // Annotations
    // =====================================================================

    private void NextTextAnnotationBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SetTool(ImageEditTool.Text, true);
            ImageFrame.Focus();
        }
    }

    private void AnnotationRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ImageAnnotation annotation })
        {
            SelectAnnotation(annotation);
        }
    }

    private void SelectAnnotation(ImageAnnotation? annotation)
    {
        _selectedAnnotation = annotation;
        UpdateAnnotationSelectionUi();
        RebuildAnnotationList();
        RedrawOverlay();
    }

    private void AnnotationColorPicker_ColorChanged(object? sender, EventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting)
        {
            return;
        }

        var hex = ColorToHex(AnnotationColorPicker.SelectedColor);
        _annotationColorHex = hex;
        if (_selectedAnnotation is null || !_state.Annotations.Contains(_selectedAnnotation))
        {
            RebuildAnnotationList();
            return;
        }

        BeginColorUndo();
        _selectedAnnotation.Color = hex;
        SchedulePreview();
        RebuildAnnotationList();
    }

    private void SelectedTextAnnotationBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _textUndoSnapshot = _state.Clone();
    }

    private void SelectedTextAnnotationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _selectedAnnotation?.Kind != ImageAnnotationKind.Text)
        {
            return;
        }

        _selectedAnnotation.Text = SelectedTextAnnotationBox.Text ?? "";
        SchedulePreview();
        RebuildAnnotationList();
    }

    private void SelectedTextAnnotationBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_selectedAnnotation?.Kind == ImageAnnotationKind.Text)
        {
            if (string.IsNullOrEmpty(_selectedAnnotation.Text))
            {
                _selectedAnnotation.Text = "Text";
            }

            var wasLoading = _loadingUi;
            _loadingUi = true;
            try
            {
                SelectedTextAnnotationBox.Text = _selectedAnnotation.Text;
            }
            finally
            {
                _loadingUi = wasLoading;
            }

            RebuildAnnotationList();
            SchedulePreview();
        }

        CommitTextUndo();
    }

    private void AnnotationStyleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || sender is not Slider slider)
        {
            return;
        }

        var snapshot = BeginDiscreteSliderMutation(slider);
        var isThickness = ReferenceEquals(slider, ThicknessSlider);
        if (isThickness)
        {
            ThicknessValueText.Text = ThicknessSlider.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }
        else
        {
            TextSizeValueText.Text = FormatPercent(TextSizeSlider.Value);
        }

        if (_selectedAnnotation is not null)
        {
            if (isThickness)
            {
                _selectedAnnotation.ThicknessPercent = ThicknessSlider.Value;
            }
            else
            {
                _selectedAnnotation.TextSizePercent = TextSizeSlider.Value;
            }

            ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
            SchedulePreview();
        }
        else if (isThickness)
        {
            _newThicknessPercent = Math.Clamp(ThicknessSlider.Value, 0.1, 5);
        }
        else
        {
            _newTextSizePercent = Math.Clamp(TextSizeSlider.Value, 1, 20);
        }

        if (snapshot is not null)
        {
            RecordUndo(snapshot);
        }
    }

    private void DeleteAnnotation_Click(object sender, RoutedEventArgs e) => DeleteSelectedAnnotation();

    private void DeleteSelectedAnnotation()
    {
        if (_sourceBitmap is null || _exporting || _selectedAnnotation is null)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.Annotations.Remove(_selectedAnnotation);
        _selectedAnnotation = null;
        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus("Annotation removed.");
    }

    private void ClearAnnotations_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBitmap is null || _exporting || _state.Annotations.Count == 0)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.Annotations.Clear();
        _selectedAnnotation = null;
        RecordUndo(before);
        SyncUiFromState();
        RefreshPreviewNow();
        SetStatus("All annotations cleared.");
    }

    // =====================================================================
    // Watermark
    // =====================================================================

    private void WatermarkCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.Watermark.Enabled = WatermarkCheck.IsChecked == true;
        if (StateEquals(before, _state))
        {
            return;
        }

        RecordUndo(before);
        RefreshPreviewNow();
        SetStatus(_state.Watermark.Enabled ? "Watermark on." : "Watermark off.");
    }

    private void WatermarkTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _textUndoSnapshot = _state.Clone();
    }

    private void WatermarkTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting)
        {
            return;
        }

        _state.Watermark.Text = WatermarkTextBox.Text ?? "";
        SchedulePreview();
    }

    private void WatermarkTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitTextUndo();
    }

    private void WatermarkCornerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || WatermarkCornerBox.SelectedItem is not CornerOption option)
        {
            return;
        }

        if (_state.Watermark.Corner == option.Corner)
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.Watermark.Corner = option.Corner;
        RecordUndo(before);
        RefreshPreviewNow();
    }

    private void WatermarkSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || sender is not Slider slider)
        {
            return;
        }

        var snapshot = BeginDiscreteSliderMutation(slider);
        if (ReferenceEquals(slider, WatermarkOpacitySlider))
        {
            _state.Watermark.Opacity = Math.Clamp(WatermarkOpacitySlider.Value, 0, 100);
            WatermarkOpacityValueText.Text = ((int)Math.Round(_state.Watermark.Opacity)).ToString(CultureInfo.InvariantCulture) + "%";
        }
        else
        {
            _state.Watermark.SizePercent = Math.Clamp(WatermarkSizeSlider.Value, 1, 30);
            WatermarkSizeValueText.Text = FormatPercent(_state.Watermark.SizePercent);
        }

        SchedulePreview();
        if (snapshot is not null)
        {
            RecordUndo(snapshot);
        }
    }

    private void WatermarkColorPicker_ColorChanged(object? sender, EventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting)
        {
            return;
        }

        var hex = ColorToHex(WatermarkColorPicker.SelectedColor);
        if (string.Equals(_state.Watermark.Color, hex, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        BeginColorUndo();
        _state.Watermark.Color = hex;
        SchedulePreview();
    }

    private void ExportFormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _loadingUi || _exporting || _sourceBitmap is null || ExportFormatBox.SelectedItem is not FormatOption option)
        {
            return;
        }

        var format = ImageEditFormats.Normalize(option.Format);
        if (string.Equals(_state.ExportFormat, format, StringComparison.Ordinal))
        {
            return;
        }

        FlushPendingEdits();
        var before = _state.Clone();
        _state.ExportFormat = format;
        RecordUndo(before);
        UpdateExportHint();
        TopFileMetaText.Text = $"{_sourceWidth} × {_sourceHeight} source  ·  output {ImageEditMath.OutputSize(_sourceWidth, _sourceHeight, _state).Width} × {ImageEditMath.OutputSize(_sourceWidth, _sourceHeight, _state).Height}  ·  {format}";
    }

    // =====================================================================
    // Undo, redo, save project, reset
    // =====================================================================

    private void Undo_Click(object sender, RoutedEventArgs e) => PerformUndo();

    private void Redo_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        if (_undo.Count == 0)
        {
            SetStatus("Nothing to undo.");
            return;
        }

        _redo.Add(_state.Clone());
        _state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        AfterHistoryRestore("Undone.");
    }

    private void PerformRedo()
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        if (_redo.Count == 0)
        {
            SetStatus("Nothing to redo.");
            return;
        }

        _undo.Add(_state.Clone());
        _state = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        AfterHistoryRestore("Redone.");
    }

    private void AfterHistoryRestore(string status)
    {
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        if (_selectedAnnotation is not null && !_state.Annotations.Contains(_selectedAnnotation))
        {
            _selectedAnnotation = null;
        }

        SyncUiFromState();
        RefreshPreviewNow();
        UpdateUndoButtons();
        UpdateDirtyState();
        SetStatus(status);
    }

    private void SaveProject_Click(object sender, RoutedEventArgs e) => SaveProject();

    private void SaveProject()
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        try
        {
            ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
            ImageEditProjectStore.Save(_sourcePath, _projectKey, _sourceWidth, _sourceHeight, _state);
            _savedSignature = SerializeState(_state);
            UpdateDirtyState();
            SetStatus("Project saved. Reopen this image to continue where you left off.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            SetStatus("The project could not be saved: " + ex.Message, isError: true);
            MessageBox.Show(this, "The project could not be saved.\n\n" + ex.Message, "Save project failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "Reset every edit and remove the saved project for this image?\n\nThe original file is not changed.",
            "Reset image edits",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        FlushPendingEdits();
        ImageEditProjectStore.Delete(_projectKey);
        _undo.Clear();
        _redo.Clear();
        _selectedAnnotation = null;
        _annotationColorHex = ImageEditColors.DefaultAnnotation;
        _newThicknessPercent = 0.7;
        _newTextSizePercent = 5;
        _pickedColorHex = null;
        PickedColorSwatch.Background = (Brush)FindResource("SlateBrush");
        PickedColorText.Text = "Pick color, then click the preview.";
        _state = new ImageEditState
        {
            ExportFormat = _sourceFormat.Length > 0 ? _sourceFormat : ImageEditFormats.Png
        };
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);
        _savedSignature = SerializeState(_state);
        SyncUiFromState();
        RefreshPreviewNow();
        UpdateUndoButtons();
        UpdateDirtyState();
        SetStatus("All edits were reset. The saved project was removed.");
    }

    // =====================================================================
    // Export
    // =====================================================================

    private void Export_Click(object sender, RoutedEventArgs e) => _ = ExportAsync();

    private async Task ExportAsync()
    {
        if (_sourceBitmap is null || _exporting)
        {
            return;
        }

        FlushPendingEdits();
        ImageEditMath.Normalize(_state, _sourceWidth, _sourceHeight);

        var format = ImageEditFormats.Normalize(_state.ExportFormat);
        var sourceFormat = _sourceFormat;
        var canReplace = sourceFormat.Length > 0 && string.Equals(sourceFormat, format, StringComparison.Ordinal);
        var blockReason = sourceFormat.Length == 0
            ? "This image type cannot be replaced in place safely. Use Save a copy instead."
            : $"Replacing the original needs {ImageEditFormats.DisplayName(sourceFormat)}. Switch the export format, or save a copy instead.";

        var choiceWindow = new ImageExportChoiceWindow(_sourcePath, format, canReplace, blockReason) { Owner = this };
        if (choiceWindow.ShowDialog() != true || choiceWindow.Choice == ImageExportChoice.None)
        {
            return;
        }

        _lastExportChoice = choiceWindow.Choice;
        var replace = _lastExportChoice == ImageExportChoice.Replace;
        string destination;
        if (replace)
        {
            destination = _sourcePath;
        }
        else
        {
            var extension = ImageEditFormats.Extension(format);
            var originalName = Path.GetFileNameWithoutExtension(_sourcePath);
            var dialog = new SaveFileDialog
            {
                Title = "Save edited image copy",
                Filter = FilterForFormat(format),
                DefaultExt = extension.TrimStart('.'),
                AddExtension = true,
                OverwritePrompt = true,
                FileName = originalName + "_edited" + extension,
                InitialDirectory = ExportPaths.ExportsDirectory(_settings.ExportFolder)
            };
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            {
                return;
            }

            destination = Path.GetFullPath(dialog.FileName);
            var destExt = Path.GetExtension(destination).ToLowerInvariant();
            var keep = format == ImageEditFormats.Jpeg ? destExt is ".jpg" or ".jpeg" : destExt == extension;
            if (!keep)
            {
                destination = Path.ChangeExtension(destination, extension);
            }

            if (string.Equals(destination, _sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(
                    this,
                    "That is the original file. Choose a different name for the copy, or press Export again and choose Replace original.",
                    "Choose another file name",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // Changing the extension after the Save dialog bypasses its overwrite prompt, so check again.
            if (!keep && File.Exists(destination))
            {
                MessageBox.Show(
                    this,
                    $"A file named \"{Path.GetFileName(destination)}\" already exists. Choose another name for the copy, or delete that file first.",
                    "File already exists",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
        }

        _exporting = true;
        ExportButton.IsEnabled = false;
        CloseButton.IsEnabled = false;
        SaveProjectButton.IsEnabled = false;
        UndoButton.IsEnabled = false;
        RedoButton.IsEnabled = false;
        SetStatus(replace ? "Exporting and replacing the original…" : "Exporting a new copy…");
        await Dispatcher.Yield(DispatcherPriority.Background);

        try
        {
            var full = ImageEditEngine.RenderFull(_sourceBitmap, _state);
            ImageEditEngine.ExportToFile(full, destination, format, _ffmpegPath);
            _forceClose = true;
            if (replace)
            {
                ImageEditProjectStore.Delete(_projectKey);
                _savedSignature = SerializeState(_state);
                UpdateDirtyState();
                SetStatus("Original replaced: " + destination);
                try
                {
                    ImageReplaced?.Invoke(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
                {
                    // The file was written; the viewer will refresh from disk when it is activated again.
                }
            }
            else
            {
                SetStatus("Copy saved: " + destination);
                try
                {
                    ImageCopySaved?.Invoke(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
                {
                }
            }

            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException
            or NotSupportedException or ArgumentException or System.ComponentModel.Win32Exception or OutOfMemoryException)
        {
            _exporting = false;
            ExportButton.IsEnabled = true;
            CloseButton.IsEnabled = true;
            SaveProjectButton.IsEnabled = true;
            UpdateUndoButtons();
            SetStatus("Export failed: " + ex.Message, isError: true);
            MessageBox.Show(this, "The image could not be exported.\n\n" + ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string FilterForFormat(string format) => ImageEditFormats.Normalize(format) switch
    {
        ImageEditFormats.Jpeg => "JPEG image (*.jpg;*.jpeg)|*.jpg;*.jpeg",
        ImageEditFormats.WebP => "WebP image (*.webp)|*.webp",
        _ => "PNG image (*.png)|*.png"
    };

    // =====================================================================
    // Window lifecycle and keyboard
    // =====================================================================

    private void UndoButtonState()
    {
        UpdateUndoButtons();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose || _sourceBitmap is null)
        {
            return;
        }

        if (!IsDirty)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            "Close the image editor without saving the project?\n\nEdits that were not saved as a project will be lost. The original image is not changed.",
            "Close image editor",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        _colorSettleTimer.Stop();
        PreviewImage.Source = null;
        _previewBitmap = null;
        _sourceBitmap = null;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_uiReady)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var inTextBox = Keyboard.FocusedElement is TextBoxBase;

        if (ctrl)
        {
            if (key == Key.Z && !shift)
            {
                if (inTextBox)
                {
                    return; // let the text box undo its own typing
                }

                e.Handled = true;
                PerformUndo();
                return;
            }

            if (key == Key.Y || (key == Key.Z && shift))
            {
                if (inTextBox)
                {
                    return;
                }

                e.Handled = true;
                PerformRedo();
                return;
            }

            if (key == Key.S)
            {
                e.Handled = true;
                SaveProject();
                return;
            }

            if (key == Key.E)
            {
                e.Handled = true;
                _ = ExportAsync();
                return;
            }

            if (key == Key.R)
            {
                e.Handled = true;
                RotateRight();
                return;
            }

            return;
        }

        if (inTextBox || Keyboard.FocusedElement is ComboBox)
        {
            return;
        }

        switch (key)
        {
            case Key.C:
                e.Handled = true;
                SetTool(ImageEditTool.Crop, true);
                break;
            case Key.A:
                e.Handled = true;
                SetTool(ImageEditTool.Arrow, true);
                break;
            case Key.B:
                e.Handled = true;
                SetTool(ImageEditTool.Box, true);
                break;
            case Key.T:
                e.Handled = true;
                SetTool(ImageEditTool.Text, true);
                break;
            case Key.I:
                e.Handled = true;
                SetTool(ImageEditTool.PickColor, true);
                break;
            case Key.Delete:
                if (_selectedAnnotation is not null && !ReferenceEquals(Keyboard.FocusedElement, SelectedTextAnnotationBox))
                {
                    e.Handled = true;
                    DeleteSelectedAnnotation();
                }

                break;
        }
    }
}
