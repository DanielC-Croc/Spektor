using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor;

// Layers, the clip tool, the properties panel and the timeline track headers.
public partial class MainWindow
{
    private static readonly Brush LayerVideoAccentBrush = FreezeEditorBrush(0xFF, 0x7F, 0xAF, 0xE0);
    private static readonly Brush LayerAudioAccentBrush = FreezeEditorBrush(0xFF, 0x6F, 0xD0, 0xA8);
    private static readonly Brush LayerTextAccentBrush = FreezeEditorBrush(0xFF, 0xE6, 0xC0, 0x7C);

    private readonly Dictionary<int, LayerPreviewPlayer> _layerPreviewPlayers = new();
    private DispatcherTimer? _layerPreviewTimer;
    private bool _layerSyncBusy;
    private bool _layerSyncDirty;
    private bool _layerSyncForceSeek;
    private double? _editorScrubPreviewSeconds;
    private bool _editorScrubActive;
    private bool _editorScrubWasPlaying;
    private string _textOverlayKey = "";
    private bool _updatingTextLayerUi;
    private bool _updatingLayerUi;
    private bool _textOverlayInteractive;
    private bool _textOverlayStyleApplied;
    private int? _textOverlayDragLayerId;
    private Border? _textOverlayDragBlock;
    private Point _textOverlayDragStart;
    private double _textOverlayDragStartLeft;
    private double _textOverlayDragStartTop;
    private double _textOverlayDragScaleX = 1;
    private double _textOverlayDragScaleY = 1;
    private bool _editorAttachBusy;

    private sealed record AudioFilterOption(LayerAudioFilter Value, string Label);

    private static readonly AudioFilterOption[] AudioFilterOptions =
    {
        new(LayerAudioFilter.Off, "Off"),
        new(LayerAudioFilter.BassBoost, "Bass boost"),
        new(LayerAudioFilter.Voice, "Voice clarity"),
        new(LayerAudioFilter.TrebleBoost, "Treble boost"),
        new(LayerAudioFilter.LowPass, "Low pass"),
        new(LayerAudioFilter.HighPass, "High pass"),
        new(LayerAudioFilter.Normalize, "Normalize loudness")
    };

    // =====================================================================
    // Layer preview sync pump
    // =====================================================================

    private void StartLayerPreviewSync()
    {
        if (_layerPreviewTimer is null)
        {
            _layerPreviewTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(50)
            };
            _layerPreviewTimer.Tick += (_, _) => _ = PumpLayerPreviewSyncAsync();
        }

        _layerPreviewTimer.Start();
    }

    private void StopLayerPreviewSync()
    {
        _layerPreviewTimer?.Stop();
    }

    private async Task DisposeEditorLayerPreviewsAsync()
    {
        StopLayerPreviewSync();
        _editorScrubPreviewSeconds = null;
        _editorScrubActive = false;
        _editorScrubWasPlaying = false;
        _textOverlayKey = "";
        if (EditorTextOverlayPopup is not null && EditorTextOverlayPopup.IsOpen)
        {
            EditorTextOverlayPopup.IsOpen = false;
        }

        if (EditorClipToolPopup is not null && EditorClipToolPopup.IsOpen)
        {
            EditorClipToolPopup.IsOpen = false;
        }

        var players = _layerPreviewPlayers.Values.ToList();
        _layerPreviewPlayers.Clear();
        foreach (var player in players)
        {
            try
            {
                await player.DisposeAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task PumpLayerPreviewSyncAsync(bool forceSeek = false)
    {
        if (!_editorActive || _editor is null || _editorClosing || _editorLoadFailed)
        {
            return;
        }

        await SyncEditorMainPlaybackAsync();
        if (_layerSyncBusy)
        {
            _layerSyncDirty = true;
            _layerSyncForceSeek |= forceSeek;
            return;
        }

        _layerSyncBusy = true;
        try
        {
            var first = true;
            while ((first || _layerSyncDirty) && _editorActive && _editor is not null && !_editorClosing)
            {
                first = false;
                _layerSyncDirty = false;
                var forced = forceSeek || _layerSyncForceSeek;
                _layerSyncForceSeek = false;
                forceSeek = false;

                var doc = _editor;
                if (doc is null)
                {
                    break;
                }

                var desired = doc.Layers
                    .Where(l => l.Kind is LayerKind.Video or LayerKind.Audio && !string.IsNullOrWhiteSpace(l.SourcePath))
                    .ToList();

                // Removed layers and layers that switched to another file: close their player and overlay window.
                foreach (var id in _layerPreviewPlayers.Keys.ToList())
                {
                    if (desired.All(l => l.Id != id) || _layerPreviewPlayers[id].NeedsRestart)
                    {
                        var removed = _layerPreviewPlayers[id];
                        _layerPreviewPlayers.Remove(id);
                        try
                        {
                            await removed.DisposeAsync();
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
                        {
                        }
                    }
                }

                var mpvPath = _binaries.MpvPath ?? "";
                foreach (var layer in desired)
                {
                    if (!_layerPreviewPlayers.ContainsKey(layer.Id))
                    {
                        _layerPreviewPlayers[layer.Id] = new LayerPreviewPlayer(this, layer, mpvPath);
                    }
                }

                var mediaOk = _session.HasMedia && !_session.IsLoadingMedia;
                if (mediaOk && _layerPreviewPlayers.Count > 0)
                {
                    var scrubbing = _editorScrubPreviewSeconds is not null;
                    var position = _editorScrubPreviewSeconds ?? EditorMainTimelineSeconds();
                    var playing = !scrubbing && !_session.IsLoadingMedia &&
                        ((!_session.IsPaused && !_session.IsEnded) || (_editorMainInGap && _editorMainGapPlaying));
                    var volume = _session.Volume;
                    var muted = _session.IsMuted;
                    var hasDisplay = doc.HasVideo && TryGetEditorVideoRect(out var display, out var dpi);

                    foreach (var layer in desired)
                    {
                        if (!_editorActive || _editor is null)
                        {
                            break;
                        }

                        if (!_layerPreviewPlayers.TryGetValue(layer.Id, out var player))
                        {
                            continue;
                        }

                        var pipRect = default(Rect);
                        if (layer.Kind == LayerKind.Video && hasDisplay)
                        {
                            var local = ComputePipRectInDisplay(layer, display.Width, display.Height);
                            var screen = ViewportContainer.PointToScreen(new Point(display.X + local.X, display.Y + local.Y));
                            pipRect = new Rect(
                                screen.X / dpi.DpiScaleX,
                                screen.Y / dpi.DpiScaleY,
                                local.Width,
                                local.Height);
                        }

                        try
                        {
                            await player.SyncAsync(position, playing, forced, volume, muted, pipRect, Topmost);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or ObjectDisposedException)
                        {
                        }
                    }
                }

                UpdateEditorTextOverlay();
            }
        }
        finally
        {
            _layerSyncBusy = false;
        }
    }

    /// <summary>Video display rectangle inside ViewportContainer, in device-independent pixels.</summary>
    private bool TryGetEditorVideoRect(out Rect rect, out DpiScale dpi)
    {
        rect = default;
        dpi = VisualTreeHelper.GetDpi(this);
        var doc = _editor;
        if (doc is null || doc.SourceWidth < 2 || doc.SourceHeight < 2)
        {
            return false;
        }

        var viewportWidth = ViewportContainer.ActualWidth;
        var viewportHeight = ViewportContainer.ActualHeight;
        if (viewportWidth < 40 || viewportHeight < 40)
        {
            return false;
        }

        var scale = Math.Min(viewportWidth / doc.SourceWidth, viewportHeight / doc.SourceHeight);
        var displayWidth = Math.Max(2, doc.SourceWidth * scale);
        var displayHeight = Math.Max(2, doc.SourceHeight * scale);
        rect = new Rect((viewportWidth - displayWidth) / 2.0, (viewportHeight - displayHeight) / 2.0, displayWidth, displayHeight);
        return true;
    }

    private static Rect ComputePipRectInDisplay(EditorLayer layer, double displayWidth, double displayHeight)
    {
        var (x, y, w, h) = VideoConverter.PipRect(
            Math.Max(2, (int)Math.Round(displayWidth)),
            Math.Max(2, (int)Math.Round(displayHeight)),
            layer.SourceWidth,
            layer.SourceHeight,
            layer.PipCorner,
            layer.PipWidthPercent);
        return new Rect(x, y, w, h);
    }

    // =====================================================================
    // Track headers (the fixed gutter beside the timeline)
    // =====================================================================

    private void RebuildEditorTrackHeaders()
    {
        if (EditorTrackHeaders is null)
        {
            return;
        }

        EditorTrackHeaders.Children.Clear();
        var doc = _editor;
        var ash = (Brush)FindResource("AshBrush");
        var slate = (Brush)FindResource("SlateBrush");

        // Every row here is added as its own element with the same height as the matching timeline row. No bottom
        // margins are folded into a row, so the header stack cannot drift away from the drawn lanes or the scroll.
        EditorTrackHeaders.Children.Add(new Border
        {
            Height = EditorTimeline.RulerHeight,
            BorderBrush = slate,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new TextBlock
            {
                Text = "Layers",
                FontSize = 10,
                Foreground = ash,
                Margin = new Thickness(10, 0, 0, 2),
                VerticalAlignment = VerticalAlignment.Bottom
            }
        });

        if (doc is not null)
        {
            for (var i = doc.Layers.Count - 1; i >= 0; i--)
            {
                EditorTrackHeaders.Children.Add(BuildLayerHeader(doc, doc.Layers[i]));
                EditorTrackHeaders.Children.Add(new Border { Height = EditorTimeline.LayerTrackGap, Background = Brushes.Transparent });
            }
        }

        EditorTrackHeaders.Children.Add(BuildMainTrackHeader(doc));
        EditorTrackHeaders.Children.Add(new Border { Height = EditorTimeline.BottomPad, Background = Brushes.Transparent });
        EditorTrackHeaders.MinHeight = EditorTimeline.TimelineHeightFor(doc?.Layers.Count ?? 0);
    }

    /// <summary>Header for the main track: one title row for the source video lane and one count row for the clip lane.</summary>
    private FrameworkElement BuildMainTrackHeader(EditorDocument? doc)
    {
        var paper = (Brush)FindResource("PaperBrush");
        var fog = (Brush)FindResource("FogBrush");
        var ash = (Brush)FindResource("AshBrush");
        var signal = (Brush)FindResource("SignalLightBrush");
        var slateBright = (Brush)FindResource("SlateBrightBrush");
        var mainSelected = doc?.SelectedMainSegment is not null;
        var clipSelected = doc?.SelectedClip is not null;
        var clipCount = doc?.Clips.Count ?? 0;

        var main = new Grid { Height = EditorTimeline.MainTrackHeight, Background = Brushes.Transparent };
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(EditorTimeline.MainLaneTopOffset) });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(EditorTimeline.MainLaneHeight) });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(EditorTimeline.ClipLaneTopOffset - EditorTimeline.MainLaneTopOffset - EditorTimeline.MainLaneHeight) });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(EditorTimeline.ClipLaneHeight) });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(EditorTimeline.MainTrackHeight - EditorTimeline.ClipLaneTopOffset - EditorTimeline.ClipLaneHeight) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var strip = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            Background = mainSelected || clipSelected ? signal : slateBright,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(6, 8, 5, 8),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        Grid.SetColumn(strip, 0);
        Grid.SetRow(strip, 1);
        Grid.SetRowSpan(strip, 3);
        main.Children.Add(strip);

        var icon = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("IconFilm"),
            Stroke = mainSelected ? paper : fog,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 0)
        };
        Grid.SetColumn(icon, 1);
        Grid.SetRow(icon, 1);
        main.Children.Add(icon);

        var title = new TextBlock
        {
            Text = "Main video",
            FontSize = 11,
            FontWeight = mainSelected ? FontWeights.Bold : FontWeights.SemiBold,
            Foreground = mainSelected ? paper : fog,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 4, 0)
        };
        Grid.SetColumn(title, 2);
        Grid.SetRow(title, 1);
        main.Children.Add(title);

        var clipMark = new Border
        {
            Width = 12,
            Height = 7,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1),
            BorderBrush = clipSelected ? (Brush)FindResource("SignalBrush") : (Brush)FindResource("SlateBrightBrush"),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(clipMark, 1);
        Grid.SetRow(clipMark, 3);
        main.Children.Add(clipMark);

        var clipText = new TextBlock
        {
            Text = clipCount == 0 ? "Clips · none" : clipCount == 1 ? "Clips · 1" : string.Create(CultureInfo.InvariantCulture, $"Clips · {clipCount}"),
            FontSize = 9.8,
            Foreground = clipSelected ? signal : ash,
            FontWeight = clipSelected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 4, 0)
        };
        Grid.SetColumn(clipText, 2);
        Grid.SetRow(clipText, 3);
        main.Children.Add(clipText);

        main.ToolTip = doc is null
            ? "Main video and clips"
            : string.Create(CultureInfo.InvariantCulture, $"Main video ({doc.MainSegments.Count} part{(doc.MainSegments.Count == 1 ? "" : "s")}) on top; saved clips below. Drag bars to move them, drag edges to trim, right-click for actions.");
        return main;
    }

    private FrameworkElement BuildLayerHeader(EditorDocument doc, EditorLayer layer)
    {
        var selected = doc.SelectedLayerId == layer.Id;
        var paper = (Brush)FindResource("PaperBrush");
        var fog = (Brush)FindResource("FogBrush");
        var ash = (Brush)FindResource("AshBrush");
        var signal = (Brush)FindResource("SignalBrush");
        var (accent, glyphKey) = layer.Kind switch
        {
            LayerKind.Video => (LayerVideoAccentBrush, "IconFilm"),
            LayerKind.Audio => (LayerAudioAccentBrush, "IconWaveform"),
            _ => (LayerTextAccentBrush, "IconText")
        };

        var isEmpty = layer.IsEmptyMedia;
        var root = new Border
        {
            Tag = layer.Id,
            Height = EditorTimeline.LayerTrackHeight,
            Background = selected ? (Brush)FindResource("SelectionWashBrush") : Brushes.Transparent,
            BorderBrush = selected ? signal : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Cursor = Cursors.Hand,
            AllowDrop = true,
            ToolTip = isEmpty
                ? string.Create(CultureInfo.InvariantCulture, $"{layer.Name} · empty layer. Click to select. Add media with +, right-click → Add object…, or drop a file on it.")
                : string.Create(CultureInfo.InvariantCulture, $"{layer.Name} · {EditorTimeline.FormatTimecode(layer.StartSeconds)} – {EditorTimeline.FormatTimecode(layer.EndSeconds)}. Click to edit; drag its bar to move it or its edges to trim. Right-click for object actions.")
        };
        root.MouseLeftButtonDown += LayerHeader_MouseLeftButtonDown;
        root.MouseRightButtonDown += LayerHeader_MouseRightButtonDown;
        var headerLayerId = layer.Id;
        root.DragOver += (_, e) =>
        {
            if (CanAttachMediaDrop(e.Data))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        root.Drop += (_, e) =>
        {
            e.Handled = true;
            if (TryGetDroppedFile(e.Data, out var file))
            {
                _ = AttachMediaToLayerAsync(headerLayerId, file);
            }
        };

        var grid = new Grid { Margin = new Thickness(3, 0, 2, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var strip = new Border
        {
            Width = 3,
            Height = 16,
            CornerRadius = new CornerRadius(2),
            Background = accent,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(strip, 0);
        grid.Children.Add(strip);

        var glyph = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(glyphKey),
            Stroke = accent,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        Grid.SetColumn(glyph, 1);
        grid.Children.Add(glyph);

        var name = new TextBlock
        {
            Text = layer.Name,
            FontSize = 10.8,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = selected ? paper : fog,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 2, 0)
        };
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);

        var layerId = layer.Id;
        if (isEmpty)
        {
            // Empty media layer: the + button adds the first object (video or sound file).
            var addObject = new Button
            {
                Style = (Style)FindResource("TransportButton"),
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                MinWidth = 0,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Add media to this layer…",
                Content = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource("IconPlus"),
                    Style = (Style)FindResource("IconStroke"),
                    StrokeThickness = 1.5,
                    Width = 11,
                    Height = 11
                }
            };
            addObject.Click += (_, _) => _ = PickMediaForLayerAsync(layerId);
            Grid.SetColumn(addObject, 3);
            grid.Children.Add(addObject);
        }
        else
        {
            // Visibility (video/text) or mute (audio) toggle.
            var isAudio = layer.Kind == LayerKind.Audio;
            var flagged = isAudio ? layer.Muted : layer.Hidden;
            var toggle = new ToggleButton
            {
                Style = (Style)FindResource("TransportToggle"),
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                MinWidth = 0,
                IsChecked = flagged,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = isAudio
                    ? (flagged ? "Unmute this layer" : "Mute this layer")
                    : (flagged ? "Show this layer" : "Hide this layer"),
                Content = new System.Windows.Shapes.Path
                {
                    Data = (Geometry)FindResource(flagged ? (isAudio ? "IconMuteCross" : "IconEyeOff") : (isAudio ? "IconVolumeWaves" : "IconEye")),
                    Style = (Style)FindResource("IconStroke"),
                    StrokeThickness = 1.4,
                    Width = 13,
                    Height = 13
                }
            };
            var layerKind = layer.Kind;
            toggle.Click += (_, _) => LayerHeaderToggle_Click(layerId, layerKind, toggle.IsChecked == true);
            Grid.SetColumn(toggle, 3);
            grid.Children.Add(toggle);
        }

        var remove = new Button
        {
            Style = (Style)FindResource("TransportButton"),
            Width = 19,
            Height = 19,
            Padding = new Thickness(0),
            MinWidth = 0,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 0, 0),
            ToolTip = "Remove this layer",
            Content = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("IconClose"),
                Style = (Style)FindResource("IconStroke"),
                StrokeThickness = 1.4,
                Width = 9,
                Height = 9
            }
        };
        remove.Click += (_, _) => RemoveLayerById(layerId);
        Grid.SetColumn(remove, 4);
        grid.Children.Add(remove);

        root.Child = grid;
        return root;
    }

    private void LayerHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_editor is null || sender is not FrameworkElement { Tag: int layerId } element)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsInsideInteractiveControl(source, element))
        {
            return;
        }

        if (_editor.SelectLayer(layerId))
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }

        e.Handled = true;
    }

    private void LayerHeader_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_editor is null || _editorUpdatingUi || sender is not FrameworkElement { Tag: int layerId })
        {
            return;
        }

        e.Handled = true;
        ShowLayerContextMenu(layerId);
    }

    private void LayerHeaderToggle_Click(int layerId, LayerKind kind, bool flagged)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        if (kind == LayerKind.Audio)
        {
            _editor.SetLayerMuted(layerId, flagged);
        }
        else
        {
            _editor.SetLayerHidden(layerId, flagged);
        }

        RefreshEditorUi();
        _ = PumpLayerPreviewSyncAsync(true);
    }

    private void RemoveLayerById(int layerId)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.RemoveLayer(layerId))
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            _ = PumpLayerPreviewSyncAsync(true);
        }

        FocusKeyboardSurface();
    }

    // =====================================================================
    // Timeline drag and trim events for clips and layers
    // =====================================================================

    private void UpdatePropertiesAfterTimelineDrag()
    {
        UpdateEditorTimelineUi();
        UpdateEditorPropertiesUi();
    }

    private void EditorClipDragged(int clipId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedClipId != clipId)
        {
            doc.SelectClip(clipId);
        }

        doc.BeginHistoryGesture("clip-move:" + clipId);
        var moved = doc.MoveClipTo(clipId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!moved)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    private void EditorClipTrimStartDragged(int clipId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedClipId != clipId)
        {
            doc.SelectClip(clipId);
        }

        doc.BeginHistoryGesture("clip-trim-start:" + clipId);
        var trimmed = doc.TrimClipStart(clipId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    private void EditorClipTrimEndDragged(int clipId, double newEnd, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedClipId != clipId)
        {
            doc.SelectClip(clipId);
        }

        doc.BeginHistoryGesture("clip-trim-end:" + clipId);
        var trimmed = doc.TrimClipEnd(clipId, newEnd, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    private void EditorLayerClicked(int layerId, bool doubleClick)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi)
        {
            return;
        }

        if (doc.SelectLayer(layerId))
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }
    }

    // =====================================================================
    // Main video object: click, slide, trim and unselect
    // =====================================================================

    private async Task EditorMainClickedAsync(int mainId, bool doubleClick)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !doc.MainSegments.Any(s => s.Id == mainId))
        {
            return;
        }

        if (!doc.SelectMainSegment(mainId))
        {
            return;
        }

        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        var segment = doc.SelectedMainSegment;
        if (segment is not null && _session.HasMedia)
        {
            try
            {
                await SeekEditorTimelineAsync(segment.StartSeconds);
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

        EditorTimeText.Text = EditorTimeline.FormatTimecode(segment?.StartSeconds ?? EditorMainTimelineSeconds());
        FocusKeyboardSurface();
    }

    private void EditorMainDragged(int mainId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedMainSegmentId != mainId)
        {
            doc.SelectMainSegment(mainId);
        }

        doc.BeginHistoryGesture("main-move:" + mainId);
        var moved = doc.MoveMainSegmentTo(mainId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!moved)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            _ = SyncEditorMainPreviewAfterEditAsync();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    private void EditorMainTrimStartDragged(int mainId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedMainSegmentId != mainId)
        {
            doc.SelectMainSegment(mainId);
        }

        doc.BeginHistoryGesture("main-trim-start:" + mainId);
        var trimmed = doc.TrimMainSegmentStart(mainId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            _ = SyncEditorMainPreviewAfterEditAsync();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    private void EditorMainTrimEndDragged(int mainId, double newEnd, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        if (doc.SelectedMainSegmentId != mainId)
        {
            doc.SelectMainSegment(mainId);
        }

        doc.BeginHistoryGesture("main-trim-end:" + mainId);
        var trimmed = doc.TrimMainSegmentEnd(mainId, newEnd, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        if (final)
        {
            RefreshEditorUi();
            _ = SyncEditorMainPreviewAfterEditAsync();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            FocusKeyboardSurface();
        }
    }

    /// <summary>Clears the clip, main-video or layer selection and its handles so another object can be clicked.</summary>
    private void EditorClearSelection()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !doc.HasSelection)
        {
            return;
        }

        doc.ClearSelection();
        RefreshEditorUi();
        ScheduleEditorPreviewRefresh();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        FocusKeyboardSurface();
    }

    private void EditorDeselectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi)
        {
            return;
        }

        EditorClearSelection();
    }

    private void EditorLayerDragged(int layerId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        doc.BeginHistoryGesture("layer-move:" + layerId);
        var moved = doc.MoveLayerTo(layerId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!moved)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        _ = PumpLayerPreviewSyncAsync();
        if (final)
        {
            RefreshEditorUi();
            FocusKeyboardSurface();
        }
    }

    private void EditorLayerTrimStartDragged(int layerId, double newStart, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        doc.BeginHistoryGesture("layer-trim-start:" + layerId);
        var trimmed = doc.TrimLayerStart(layerId, newStart, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        _ = PumpLayerPreviewSyncAsync();
        if (final)
        {
            RefreshEditorUi();
            FocusKeyboardSurface();
        }
    }

    private void EditorLayerTrimEndDragged(int layerId, double newEnd, bool final)
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        doc.BeginHistoryGesture("layer-trim-end:" + layerId);
        var trimmed = doc.TrimLayerEnd(layerId, newEnd, coalesce: true);
        if (final)
        {
            doc.EndHistoryGesture();
        }

        if (!trimmed)
        {
            return;
        }

        UpdatePropertiesAfterTimelineDrag();
        _ = PumpLayerPreviewSyncAsync();
        if (final)
        {
            RefreshEditorUi();
            FocusKeyboardSurface();
        }
    }

    // =====================================================================
    // Clip tool: split, copy, paste, delete, popup
    // =====================================================================

    private async Task<double> GetEditorPlayheadSecondsAsync()
    {
        if (_editorScrubPreviewSeconds is { } scrub)
        {
            return scrub;
        }

        if (_editorMainInGap && _editor is { HasMainEdits: true } && !EditorClipLoopSourceMode())
        {
            return EditorMainTimelineSeconds();
        }

        if (_session.HasMedia && !_session.IsLoadingMedia)
        {
            double source;
            try
            {
                source = await _session.GetExactPositionAsync();
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or ObjectDisposedException)
            {
                source = _session.Position;
            }

            if (_editor is { SelectedClip: not null, HasMainEdits: true } doc && !EditorClipLoopSourceMode())
            {
                // Clips keep their own source-timeline bounds, so clip marks and splits read raw source seconds.
                return Math.Clamp(source, 0, doc.Duration);
            }

            return EditorMainTimelineFromSource(source);
        }

        if (_editor is { SelectedClip: not null, HasMainEdits: true } clipDoc && !EditorClipLoopSourceMode())
        {
            return Math.Clamp(_session.Position, 0, clipDoc.Duration);
        }

        return EditorMainTimelineFromSource(_session.Position);
    }

    private async Task EditorSplitSelectedAtPlayheadAsync()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        var selectedMain = doc.SelectedMainSegment;
        if (doc.SelectedClip is null && selectedMain is null)
        {
            ShowToast("Select a clip or the main video first, then split it at the playhead.", 5);
            return;
        }

        var position = await GetEditorPlayheadSecondsAsync();
        if (_editor is null || !ReferenceEquals(_editor, doc))
        {
            return;
        }

        if (selectedMain is not null && doc.SelectedMainSegmentId == selectedMain.Id)
        {
            var leftNumber = selectedMain.Number;
            var rightMain = doc.SplitSelectedMainAt(position);
            RefreshEditorUi();
            if (rightMain is not null)
            {
                _ = SyncEditorMainPreviewAfterEditAsync();
                ScheduleEditorPreviewRefresh();
                _ = UpdateEditorPreviewLoopBoundsAsync();
                ShowToast(string.Create(CultureInfo.InvariantCulture, $"Split the main video at the playhead: part {leftNumber} and part {rightMain.Number}."), 4);
            }
            else
            {
                ShowToast("Move the playhead inside the selected main video part to split it.", 4);
            }

            FocusKeyboardSurface();
            return;
        }

        var right = doc.SplitSelectedClipAt(position);
        RefreshEditorUi();
        if (right is not null)
        {
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
            ShowToast(string.Create(CultureInfo.InvariantCulture, $"Split at the playhead: Clip {doc.SelectedClip?.Number} and Clip {right.Number}."), 4);
        }
        else
        {
            ShowToast("Move the playhead inside the selected clip to split it.", 4);
        }

        FocusKeyboardSurface();
    }

    private async Task EditorPasteClipAtPlayheadAsync()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        var position = await GetEditorPlayheadSecondsAsync();
        if (_editor is null || !ReferenceEquals(_editor, doc))
        {
            return;
        }

        // Layer objects (text, video, audio) paste from the layer clipboard; clips paste from the clip clipboard.
        if (doc.ClipboardLayer is not null)
        {
            var pastedLayer = doc.PasteLayerAt(position);
            RefreshEditorUi();
            _ = PumpLayerPreviewSyncAsync(true);
            if (pastedLayer is not null)
            {
                ShowToast(string.Create(CultureInfo.InvariantCulture, $"Pasted {pastedLayer.Name} at the playhead."), 3);
            }

            FocusKeyboardSurface();
            return;
        }

        var clip = doc.PasteClipAt(position);
        RefreshEditorUi();
        if (clip is not null)
        {
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }

        FocusKeyboardSurface();
    }

    private async Task DeleteEditorSelectionAsync()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        if (doc.SelectedClip is not null)
        {
            await EditorDeleteSelectedClipAsync();
            return;
        }

        if (doc.SelectedMainSegment is { } selectedMain)
        {
            var partNumber = selectedMain.Number;
            if (doc.DeleteSelectedMainSegment())
            {
                RefreshEditorUi();
                _ = SyncEditorMainPreviewAfterEditAsync();
                ScheduleEditorPreviewRefresh();
                _ = UpdateEditorPreviewLoopBoundsAsync();
                ShowToast(doc.MainSegments.Count == 0
                    ? "Main video removed. Right-click the main track to restore the full video."
                    : string.Create(CultureInfo.InvariantCulture, $"Deleted main video part {partNumber}."), 4);
                FocusKeyboardSurface();
            }

            return;
        }

        if (doc.SelectedLayer is not null)
        {
            RemoveLayerById(doc.SelectedLayer.Id);
            return;
        }

        ShowToast("Select a clip, main video part or layer to delete.", 5);
    }

    private async Task EditorCutSelectedClipAsync()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy)
        {
            return;
        }

        if (doc.SelectedLayer is { } selectedLayer)
        {
            var name = selectedLayer.Name;
            if (doc.CutSelectedLayer())
            {
                RefreshEditorUi();
                _ = PumpLayerPreviewSyncAsync(true);
                ShowToast(string.Create(CultureInfo.InvariantCulture, $"Layer \"{name}\" cut. Move the playhead and paste it."), 4);
            }

            FocusKeyboardSurface();
            return;
        }

        if (doc.SelectedMainSegment is not null)
        {
            ShowToast("Select a clip or layer to cut.", 4);
            FocusKeyboardSurface();
            return;
        }

        if (doc.SelectedClip is null || !doc.CopySelectedClip())
        {
            RefreshEditorUi();
            return;
        }

        await EditorDeleteSelectedClipAsync();
        ShowToast("Clip cut. Move the playhead and paste it.", 4);
    }

    private void EditorClipToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editor is null || _editorUpdatingUi)
        {
            EditorClipToolButton.IsChecked = false;
            return;
        }

        if (EditorClipToolButton.IsChecked == true)
        {
            ShowClipToolPanel();
        }
        else
        {
            HideClipToolPanel(releaseFocus: true);
        }
    }

    private void EditorOpenClipToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editor is null)
        {
            return;
        }

        ShowClipToolPanel();
    }

    private void EditorClipToolClose_Click(object sender, RoutedEventArgs e)
    {
        HideClipToolPanel(releaseFocus: true);
    }

    private bool IsClipToolPanelOpen => EditorClipToolPopup.IsOpen;

    // The clip tool floats above the toolbar as a non-activating popover. Clicking the
    // timeline, pressing Esc or focusing another surface closes it; the toggle reopens it.
    private void ShowClipToolPanel()
    {
        EditorClipToolButton.IsChecked = true;
        EditorClipToolPopup.IsOpen = true;
    }

    private void HideClipToolPanel(bool releaseFocus = false)
    {
        EditorClipToolPopup.IsOpen = false;
        EditorClipToolButton.IsChecked = false;
        if (releaseFocus)
        {
            FocusKeyboardSurface();
        }
    }

    private void EditorClipToolPopup_Closed(object? sender, EventArgs e)
    {
        EditorClipToolButton.IsChecked = false;
    }

    private void EditorCopyClipButton_Click(object sender, RoutedEventArgs e)
    {
        EditorCopySelectedObject();
    }

    /// <summary>Copy acts on the selected layer (text object included) when there is one, else on the selected clip.</summary>
    private void EditorCopySelectedObject()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi)
        {
            return;
        }

        if (doc.SelectedLayer is { } selectedLayer)
        {
            var name = selectedLayer.Name;
            if (doc.CopySelectedLayer())
            {
                RefreshEditorUi();
                ShowToast(string.Create(CultureInfo.InvariantCulture, $"Layer \"{name}\" copied. Move the playhead and paste it."), 4);
            }

            FocusKeyboardSurface();
            return;
        }

        if (doc.SelectedMainSegment is not null)
        {
            ShowToast("Select a clip or layer to copy.", 4);
            FocusKeyboardSurface();
            return;
        }

        var copied = doc.CopySelectedClip();
        RefreshEditorUi();
        if (copied)
        {
            ShowToast("Clip copied. Move the playhead and paste it.", 4);
        }

        FocusKeyboardSurface();
    }

    private void EditorPasteClipButton_Click(object sender, RoutedEventArgs e)
    {
        _ = EditorPasteClipAtPlayheadAsync();
    }

    private void EditorSplitButton_Click(object sender, RoutedEventArgs e)
    {
        _ = EditorSplitSelectedAtPlayheadAsync();
    }

    private void EditorDeleteClipButton_Click(object sender, RoutedEventArgs e)
    {
        _ = DeleteEditorSelectionAsync();
    }

    private void EditorPropsDeleteClipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editorUpdatingUi || _editor is null)
        {
            return;
        }

        _ = EditorDeleteSelectedClipAsync();
    }

    // =====================================================================
    // Adding and removing layers
    // =====================================================================

    private void EditorAddVideoLayerButton_Click(object sender, RoutedEventArgs e)
    {
        AddEmptyMediaLayer(LayerKind.Video);
    }

    private void EditorAddAudioLayerButton_Click(object sender, RoutedEventArgs e)
    {
        AddEmptyMediaLayer(LayerKind.Audio);
    }

    /// <summary>Add layer buttons make an empty layer right away; media comes later from +, right-click or drop.</summary>
    private void AddEmptyMediaLayer(LayerKind kind)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy || !_editorActive)
        {
            return;
        }

        if (kind == LayerKind.Video && !doc.HasVideo)
        {
            ShowToast("Video layers need a video source. This file has no video.", 5);
            return;
        }

        var start = _editorScrubPreviewSeconds ?? EditorMainTimelineSeconds();
        var layer = doc.AddEmptyLayer(kind, start);
        if (layer is null)
        {
            ShowToast("The layer could not start here. Move the playhead earlier.", 5);
            return;
        }

        RefreshEditorUi();
        ShowToast(string.Create(CultureInfo.InvariantCulture,
            $"Added empty {layer.Name}. Use + on the layer, right-click → Add object…, or drop a file on it."), 5);
        FocusKeyboardSurface();
    }

    private bool CanAttachMediaDrop(IDataObject data) =>
        _editorActive && _editor is not null && data.GetDataPresent(DataFormats.FileDrop);

    private bool TryGetDroppedFile(IDataObject data, out string path)
    {
        path = "";
        if (!data.GetDataPresent(DataFormats.FileDrop) || data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return false;
        }

        var first = files.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f));
        if (string.IsNullOrEmpty(first))
        {
            return false;
        }

        path = first;
        return true;
    }

    private void EditorTimeline_DragOver(object sender, DragEventArgs e)
    {
        if (!CanAttachMediaDrop(e.Data))
        {
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void EditorTimeline_Drop(object sender, DragEventArgs e)
    {
        if (!_editorActive || _editor is null || !TryGetDroppedFile(e.Data, out var file))
        {
            return;
        }

        e.Handled = true;
        var point = e.GetPosition(EditorTimeline);
        var layerId = EditorTimeline.FindLayerAt(point.X, point.Y);
        if (layerId is { } id)
        {
            _ = AttachMediaToLayerAsync(id, file);
        }
        else
        {
            ShowToast("Drop a file on a video or audio layer row to add it to that layer.", 4);
            FocusKeyboardSurface();
        }
    }

    /// <summary>Asks for a media file and gives it to a video or audio layer (from +, right-click → Add object…).</summary>
    private async Task PickMediaForLayerAsync(int layerId)
    {
        var doc = _editor;
        var layer = doc?.Layers.FirstOrDefault(l => l.Id == layerId);
        if (doc is null || layer is null || layer.Kind == LayerKind.Text || _editorBusy || !_editorActive)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = layer.Kind == LayerKind.Video ? "Add a video object to this layer" : "Add a sound object to this layer",
            Filter = layer.Kind == LayerKind.Video
                ? "Video files|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.m4v;*.wmv;*.ts;*.mts|All files|*.*"
                : "Audio and video files|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma;*.mp4;*.mov;*.mkv;*.webm;*.avi|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            FocusKeyboardSurface();
            return;
        }

        await AttachMediaToLayerAsync(layerId, dialog.FileName);
    }

    /// <summary>Probes a file and attaches it to a video or audio layer (empty or not).</summary>
    private async Task AttachMediaToLayerAsync(int layerId, string path)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy || !_editorActive || _editorAttachBusy)
        {
            return;
        }

        var layer = doc.Layers.FirstOrDefault(l => l.Id == layerId);
        if (layer is null || layer.Kind == LayerKind.Text)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ShowToast("That file was not found.", 5);
            FocusKeyboardSurface();
            return;
        }

        _editorAttachBusy = true;
        try
        {
            MediaProbeInfo? probe;
            try
            {
                probe = await VideoConverter.ProbeBestAvailableAsync(_binaries, path, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                probe = null;
            }

            if (_editor is null || !ReferenceEquals(_editor, doc) || !_editorActive)
            {
                return;
            }

            if (probe is null)
            {
                ShowToast("That file could not be read as media.", 6);
                FocusKeyboardSurface();
                return;
            }

            if (layer.Kind == LayerKind.Video && !probe.HasVideo)
            {
                ShowToast("That file has no video track. Use an audio layer for sound files.", 6);
                FocusKeyboardSurface();
                return;
            }

            if (layer.Kind == LayerKind.Audio && !probe.HasAudio)
            {
                ShowToast("That file has no sound track.", 6);
                FocusKeyboardSurface();
                return;
            }

            if (!doc.SetLayerSource(layer.Id, path, Path.GetFileName(path), probe.DurationSeconds ?? 0, probe.HasVideo, probe.HasAudio, layer.StartSeconds, probe.VideoWidth ?? 0, probe.VideoHeight ?? 0))
            {
                ShowToast("The layer could not take that file here. Move the layer earlier on the timeline.", 5);
                FocusKeyboardSurface();
                return;
            }

            doc.SelectLayer(layer.Id);
            RefreshEditorUi();
            _ = PumpLayerPreviewSyncAsync(true);
            ShowToast(string.Create(CultureInfo.InvariantCulture, $"Added {Path.GetFileName(path)} to {layer.Name}."), 4);
        }
        finally
        {
            _editorAttachBusy = false;
        }

        FocusKeyboardSurface();
    }

    private void EditorAddTextLayerButton_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _editorBusy || !_editorActive)
        {
            return;
        }

        if (!doc.HasVideo)
        {
            ShowToast("Text layers sit over video. This file has no video.", 5);
            return;
        }

        var start = _editorScrubPreviewSeconds ?? EditorMainTimelineSeconds();
        var layer = doc.AddLayer(LayerKind.Text, "", "", 0, false, false, start);
        if (layer is null)
        {
            ShowToast("The text layer could not start here. Move the playhead earlier.", 5);
            return;
        }

        RefreshEditorUi();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_editorActive && _editor?.SelectedLayer?.Kind == LayerKind.Text)
            {
                EditorLayerTextBox.Focus();
                EditorLayerTextBox.SelectAll();
            }
        }), DispatcherPriority.Input);
    }

    private void EditorRemoveLayerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_editor is null || _editorUpdatingUi)
        {
            return;
        }

        if (_editor.SelectedLayer is null)
        {
            ShowToast("Select a layer on the timeline to remove it.", 5);
            return;
        }

        RemoveLayerById(_editor.SelectedLayer.Id);
    }

    // =====================================================================
    // Properties panel
    // =====================================================================

    private void UpdateEditorVolumeUi()
    {
        if (EditorVolumeSlider is null)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(_session.Volume), 0, 300);
        var wasUpdating = _editorUpdatingUi;
        _editorUpdatingUi = true;
        try
        {
            if (Math.Abs(EditorVolumeSlider.Value - value) > 0.01)
            {
                EditorVolumeSlider.Value = value;
            }

            if (EditorMasterVolumeSlider is not null && Math.Abs(EditorMasterVolumeSlider.Value - value) > 0.01)
            {
                EditorMasterVolumeSlider.Value = value;
            }
        }
        finally
        {
            _editorUpdatingUi = wasUpdating;
        }

        EditorVolumeText.Text = string.Create(CultureInfo.InvariantCulture, $"{value:0}%");
        EditorVolumeText.Foreground = (Brush)FindResource(value > 150 ? "SignalLightBrush" : "FogBrush");
        EditorVolumeSlider.ToolTip = string.Create(CultureInfo.InvariantCulture, $"Volume {value:0}% (0–300%)");
        var muted = _session.IsMuted;
        if (EditorMasterVolumeText is not null)
        {
            EditorMasterVolumeText.Text = EditorVolumeText.Text;
            EditorMasterVolumeText.Foreground = EditorVolumeText.Foreground;
            EditorMasterVolumeSlider!.ToolTip = EditorVolumeSlider.ToolTip;
            EditorMasterVolumeWavesIcon.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
            EditorMasterMuteCrossIcon.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
            EditorMasterMuteButton.Foreground = (Brush)FindResource(muted ? "SignalLightBrush" : "FogBrush");
            EditorMasterMuteButton.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
        }

        EditorVolumeWavesIcon.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        EditorMuteCrossIcon.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        EditorMuteButton.Foreground = (Brush)FindResource(muted ? "SignalLightBrush" : "FogBrush");
        EditorMuteButton.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
    }

    private void EditorMasterMuteButton_Click(object sender, RoutedEventArgs e)
    {
        FocusKeyboardSurface();
        _ = ToggleMuteAsync();
    }

    private void EditorMasterVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_editorActive || _editorUpdatingUi || _editor is null)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(e.NewValue), 0, 300);
        _ = _session.SetVolumeAsync(value);
    }

    private bool _editorPropertyControlsReady;
    private readonly ObservableCollection<string> _editorTextFontItems = new();

    private void EnsureEditorPropertyControlsReady()
    {
        if (_editorPropertyControlsReady)
        {
            return;
        }

        _editorPropertyControlsReady = true;
        _editorTextFontItems.Clear();
        foreach (var family in TextFonts.Families)
        {
            _editorTextFontItems.Add(family);
        }

        EditorTextFontBox.ItemsSource = _editorTextFontItems;
        EditorLayerFilterBox.ItemsSource = AudioFilterOptions;
    }

    private static bool TryParseDouble(string? text, out double value)
    {
        var cleaned = (text ?? "").Trim().Replace(',', '.');
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static bool TryParseInt(string? text, out int value)
    {
        var cleaned = (text ?? "").Trim();
        return int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Pixel size and pixel position boxes take whole numbers only.</summary>
    private void EditorTextIntegerBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        foreach (var ch in e.Text)
        {
            if (!char.IsDigit(ch))
            {
                e.Handled = true;
                return;
            }
        }
    }

    private static bool TryParseHexColor(string? hex, out Color color)
    {
        var cleaned = (hex ?? "").Trim();
        if (cleaned.StartsWith('#'))
        {
            cleaned = cleaned[1..];
        }

        if (cleaned.Length == 6 && int.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            color = Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            return true;
        }

        color = Color.FromRgb(0xF4, 0xF1, 0xEA);
        return false;
    }

    private static void SetBoxText(TextBox box, string text)
    {
        if (box is not null && !box.IsKeyboardFocusWithin && box.Text != text)
        {
            box.Text = text;
        }
    }

    private void UpdateEditorPropertiesUi()
    {
        var doc = _editor;
        if (doc is null)
        {
            return;
        }

        EnsureEditorPropertyControlsReady();

        var selectedClip = doc.SelectedClip;
        var selectedMain = doc.SelectedMainSegment;
        var selectedLayer = doc.SelectedLayer;
        EditorPropertiesContextText.Text = selectedLayer is not null
            ? selectedLayer.Name
            : selectedClip is not null
                ? "Clip " + selectedClip.Number.ToString(CultureInfo.InvariantCulture)
                : selectedMain is not null
                    ? (doc.MainSegments.Count > 1 ? "Main video " + selectedMain.Number.ToString(CultureInfo.InvariantCulture) : "Main video")
                    : "Nothing selected";
        if (EditorDeselectButton is not null)
        {
            EditorDeselectButton.Visibility = doc.HasSelection ? Visibility.Visible : Visibility.Collapsed;
        }

        var isTextLayer = selectedLayer is { Kind: LayerKind.Text };
        var isVideoLayer = selectedLayer is { Kind: LayerKind.Video };
        var isAudioLayer = selectedLayer is { Kind: LayerKind.Audio };
        var showAudioPanel = isAudioLayer || (isVideoLayer && selectedLayer!.SourceHasAudio);
        var showNothing = selectedClip is null && selectedLayer is null && selectedMain is null;

        EditorNothingSelectedPanel.Visibility = showNothing ? Visibility.Visible : Visibility.Collapsed;
        EditorMainPanel.Visibility = selectedMain is not null ? Visibility.Visible : Visibility.Collapsed;
        EditorClipPanel.Visibility = selectedClip is not null ? Visibility.Visible : Visibility.Collapsed;
        EditorVideoPanel.Visibility = isVideoLayer ? Visibility.Visible : Visibility.Collapsed;
        EditorAudioPanel.Visibility = showAudioPanel ? Visibility.Visible : Visibility.Collapsed;
        EditorTextPanel.Visibility = isTextLayer ? Visibility.Visible : Visibility.Collapsed;

        // Main video part: the source object on the top lane of the main track.
        if (selectedMain is not null)
        {
            var partIndex = doc.MainSegments.IndexOf(selectedMain);
            var multiple = doc.MainSegments.Count > 1;
            EditorMainPanelTitleText.Text = multiple
                ? "Main video " + selectedMain.Number.ToString(CultureInfo.InvariantCulture)
                : "Main video";
            EditorMainNameText.Text = System.IO.Path.GetFileName(doc.SourcePath);
            EditorMainNameText.ToolTip = doc.SourcePath;
            EditorMainRangeText.Text = EditorTimeline.FormatTimecode(selectedMain.StartSeconds) + " – " + EditorTimeline.FormatTimecode(selectedMain.EndSeconds);
            SetBoxText(EditorMainStartBox, selectedMain.StartSeconds.ToString("0.000", CultureInfo.InvariantCulture));
            SetBoxText(EditorMainEndBox, selectedMain.EndSeconds.ToString("0.000", CultureInfo.InvariantCulture));
            var partInfo = multiple
                ? string.Create(CultureInfo.InvariantCulture, $" · part {partIndex + 1} of {doc.MainSegments.Count}")
                : " · full source";
            EditorMainDurationText.Text = selectedMain.Duration.ToString("0.000", CultureInfo.InvariantCulture) is var lengthText
                ? "Length " + lengthText + " s" + partInfo
                : "";
            EditorMainHintText.Text = multiple
                ? "Drag the bar to slide this part, drag its edges to trim it, or split it at the playhead."
                : "Drag the edges to cut off the start or end, or split it at the playhead. After trimming, drag the bar to slide it.";
        }

        // Clip: only real properties of the clip that exists.
        if (selectedClip is not null)
        {
            EditorClipPanelTitleText.Text = "Clip " + selectedClip.Number.ToString(CultureInfo.InvariantCulture);
            SetBoxText(EditorClipStartBox, selectedClip.StartSeconds.ToString("0.000", CultureInfo.InvariantCulture));
            SetBoxText(EditorClipEndBox, selectedClip.EndSeconds.ToString("0.000", CultureInfo.InvariantCulture));
            EditorClipDurationText.Text = string.Create(CultureInfo.InvariantCulture,
                $"Length {selectedClip.Duration:0.000} s · {DescribeCrop(selectedClip.Crop)}");
        }

        // Video layer: PIP placement and size.
        var videoLayer = isVideoLayer ? selectedLayer : null;
        if (videoLayer is not null)
        {
            EditorPipLayerNameText.Text = videoLayer.Name;
            EditorVideoSourceText.Text = videoLayer.IsEmptyMedia
                ? "Empty layer — add media with + on the layer, right-click → Add object…, or drop a file on it."
                : string.Create(CultureInfo.InvariantCulture, $"Source: {videoLayer.SourceFileName} · {videoLayer.SourceWidth}×{videoLayer.SourceHeight} · {videoLayer.SourceDurationSeconds:0.00} s");
            EditorPipTopLeft.IsChecked = videoLayer.PipCorner == PipCorner.TopLeft;
            EditorPipTopRight.IsChecked = videoLayer.PipCorner == PipCorner.TopRight;
            EditorPipCenter.IsChecked = videoLayer.PipCorner == PipCorner.Center;
            EditorPipBottomLeft.IsChecked = videoLayer.PipCorner == PipCorner.BottomLeft;
            EditorPipBottomRight.IsChecked = videoLayer.PipCorner == PipCorner.BottomRight;
            EditorPipSmall.IsChecked = videoLayer.PipWidthPercent <= 24;
            EditorPipMedium.IsChecked = videoLayer.PipWidthPercent is > 24 and < 36;
            EditorPipLarge.IsChecked = videoLayer.PipWidthPercent >= 36;
            EditorPipHiddenToggle.IsChecked = videoLayer.Hidden;
            EditorPipHiddenToggle.Content = videoLayer.Hidden ? "Picture hidden · sound stays" : "Hide picture";
        }

        // Audio: master controls live in UpdateEditorVolumeUi; layer sound and effects here.
        var audioLayer = showAudioPanel ? selectedLayer : null;
        if (audioLayer is not null)
        {
            var hasSound = audioLayer.SourceHasAudio && !string.IsNullOrWhiteSpace(audioLayer.SourcePath);
            EditorLayerAudioNameText.Text = audioLayer.Kind == LayerKind.Video ? audioLayer.Name + " · sound" : audioLayer.Name;
            EditorAudioSourceText.Text = audioLayer.IsEmptyMedia
                ? "Empty layer — add a media file with sound first (+ on the layer, right-click → Add object…, or drop a file)."
                : string.Create(CultureInfo.InvariantCulture, $"Source: {audioLayer.SourceFileName} · {audioLayer.SourceDurationSeconds:0.00} s");
            EditorLayerAudioSection.IsEnabled = hasSound;
            EditorLayerAudioSection.Opacity = hasSound ? 1.0 : 0.55;
            _updatingLayerUi = true;
            try
            {
                var volume = Math.Clamp(audioLayer.Volume, 0, 200);
                if (Math.Abs(EditorLayerVolumeSlider.Value - volume) > 0.01)
                {
                    EditorLayerVolumeSlider.Value = volume;
                }

                EditorLayerMuteToggle.IsChecked = audioLayer.Muted;
                EditorLayerMuteToggle.Content = audioLayer.Muted ? "Layer muted" : "Mute layer";
                SetBoxText(EditorLayerSpeedBox, audioLayer.AudioSpeed.ToString("0.00", CultureInfo.InvariantCulture));
                SetBoxText(EditorLayerPitchBox, audioLayer.AudioPitchSemitones.ToString("0.#", CultureInfo.InvariantCulture));
                var filterOption = AudioFilterOptions.FirstOrDefault(o => o.Value == audioLayer.AudioFilter) ?? AudioFilterOptions[0];
                if (!ReferenceEquals(EditorLayerFilterBox.SelectedItem, filterOption))
                {
                    EditorLayerFilterBox.SelectedItem = filterOption;
                }
            }
            finally
            {
                _updatingLayerUi = false;
            }

            EditorLayerVolumeText.Text = string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(audioLayer.Volume, 0, 200):0}%");
        }

        // Text object: pixel-precise controls.
        var textLayer = isTextLayer ? selectedLayer : null;
        if (textLayer is not null)
        {
            _updatingTextLayerUi = true;
            try
            {
                EditorTextLayerNameText.Text = textLayer.Name;
                if (EditorLayerTextBox.Text != textLayer.Text)
                {
                    EditorLayerTextBox.Text = textLayer.Text;
                }

                var font = TextFonts.Normalize(textLayer.TextFont);
                if (!_editorTextFontItems.Contains(font))
                {
                    _editorTextFontItems.Add(font);
                }

                if (!Equals(EditorTextFontBox.SelectedItem, font))
                {
                    EditorTextFontBox.SelectedItem = font;
                }

                var pixelSize = TextFonts.PixelSize(textLayer, doc.SourceHeight);
                SetBoxText(EditorTextSizeBox, pixelSize.ToString(CultureInfo.InvariantCulture));
                EditorTextBoldToggle.IsChecked = textLayer.TextBold;
                TryParseHexColor(LayerTextColors.Hex(textLayer.TextColor), out var textColor);
                if (EditorTextColorPicker.SelectedColor != textColor)
                {
                    EditorTextColorPicker.SelectedColor = textColor;
                }

                TryParseHexColor(LayerTextColors.Hex(textLayer.TextBackgroundColor), out var backgroundColor);
                if (EditorTextBackgroundPicker.SelectedColor != backgroundColor)
                {
                    EditorTextBackgroundPicker.SelectedColor = backgroundColor;
                }

                var opacity = Math.Clamp(textLayer.TextBackgroundOpacity, 0, 100);
                if (Math.Abs(EditorTextBgOpacitySlider.Value - opacity) > 0.01)
                {
                    EditorTextBgOpacitySlider.Value = opacity;
                }

                EditorTextBgOpacityText.Text = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(opacity):0}%");

                double x;
                double y;
                if (textLayer.TextX >= 0 && textLayer.TextY >= 0)
                {
                    x = textLayer.TextX;
                    y = textLayer.TextY;
                }
                else
                {
                    var fallback = EditorDocument.DefaultTextBox(doc.SourceWidth, doc.SourceHeight, textLayer.Text, pixelSize);
                    x = fallback.X;
                    y = fallback.Y;
                }

                SetBoxText(EditorTextXBox, Math.Round(x).ToString(CultureInfo.InvariantCulture));
                SetBoxText(EditorTextYBox, Math.Round(y).ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                _updatingTextLayerUi = false;
            }
        }

        EditorCropSection.Visibility = selectedClip is not null && doc.HasVideo ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EditorPipChip_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedLayer is not { Kind: LayerKind.Video } layer)
        {
            return;
        }

        var corner = layer.PipCorner;
        var width = layer.PipWidthPercent;
        if (sender == EditorPipTopLeft) corner = PipCorner.TopLeft;
        else if (sender == EditorPipTopRight) corner = PipCorner.TopRight;
        else if (sender == EditorPipCenter) corner = PipCorner.Center;
        else if (sender == EditorPipBottomLeft) corner = PipCorner.BottomLeft;
        else if (sender == EditorPipBottomRight) corner = PipCorner.BottomRight;
        else if (sender == EditorPipSmall) width = 20;
        else if (sender == EditorPipMedium) width = 30;
        else if (sender == EditorPipLarge) width = 40;

        doc.SetLayerPip(layer.Id, corner, width);
        RefreshEditorUi();
        _ = PumpLayerPreviewSyncAsync(true);
    }

    private void EditorPipHiddenToggle_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedLayer is not { Kind: LayerKind.Video } layer)
        {
            return;
        }

        doc.SetLayerHidden(layer.Id, EditorPipHiddenToggle.IsChecked == true);
        RefreshEditorUi();
        _ = PumpLayerPreviewSyncAsync(true);
    }

    private void EditorLayerMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedLayer is not { } layer)
        {
            return;
        }

        doc.SetLayerMuted(layer.Id, EditorLayerMuteToggle.IsChecked == true);
        RefreshEditorUi();
        _ = PumpLayerPreviewSyncAsync(true);
    }

    private void EditorLayerVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingLayerUi || doc.SelectedLayer is not { } layer || EditorLayerVolumeText is null)
        {
            return;
        }

        var value = Math.Clamp(Math.Round(e.NewValue), 0, 200);
        doc.BeginHistoryGesture("layer-volume:" + layer.Id);
        if (doc.SetLayerVolume(layer.Id, value, coalesce: true))
        {
            EditorLayerVolumeText.Text = string.Create(CultureInfo.InvariantCulture, $"{value:0}%");
        }
    }

    private void EditorLayerVolumeSlider_GestureEnd(object sender, RoutedEventArgs e) => _editor?.EndHistoryGesture();

    // ----- Audio effects handlers -----

    private void EditorLayerSpeedBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorLayerFxBoxes();

    private void EditorLayerPitchBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorLayerFxBoxes();

    private void EditorLayerFxBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        ApplyEditorLayerFxBoxes();
        FocusKeyboardSurface();
    }

    private void ApplyEditorLayerFxBoxes()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingLayerUi || doc.SelectedLayer is not { } layer || layer.Kind == LayerKind.Text)
        {
            return;
        }

        var speed = layer.AudioSpeed;
        var pitch = layer.AudioPitchSemitones;
        var speedValid = TryParseDouble(EditorLayerSpeedBox.Text, out var parsedSpeed);
        if (speedValid)
        {
            speed = parsedSpeed;
        }

        var pitchValid = TryParseDouble(EditorLayerPitchBox.Text, out var parsedPitch);
        if (pitchValid)
        {
            pitch = parsedPitch;
        }

        var changed = (speedValid && Math.Abs(LayerAudioFx.ClampSpeed(speed) - layer.AudioSpeed) > 0.0005) ||
                      (pitchValid && Math.Abs(LayerAudioFx.ClampPitch(pitch) - layer.AudioPitchSemitones) > 0.0005);
        if (changed)
        {
            doc.SetLayerAudioFx(layer.Id, speed, pitch, layer.AudioFilter);
            RefreshEditorUi();
            _ = PumpLayerPreviewSyncAsync(true);
        }
        else
        {
            // Bad input or no change: put the stored values back.
            UpdateEditorPropertiesUi();
        }
    }

    private void EditorLayerFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingLayerUi || doc.SelectedLayer is not { } layer || layer.Kind == LayerKind.Text)
        {
            return;
        }

        if (EditorLayerFilterBox.SelectedItem is not AudioFilterOption option || option.Value == layer.AudioFilter)
        {
            return;
        }

        doc.SetLayerAudioFx(layer.Id, layer.AudioSpeed, layer.AudioPitchSemitones, option.Value);
        _ = PumpLayerPreviewSyncAsync(true);
    }

    // ----- Text handlers -----

    private void EditorLayerTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || !_editorActive || _editorUpdatingUi || _updatingTextLayerUi)
        {
            return;
        }

        if (doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        if (layer.Text == EditorLayerTextBox.Text)
        {
            return;
        }

        doc.BeginHistoryGesture("layer-text:" + layer.Id);
        doc.SetLayerTextContent(layer.Id, EditorLayerTextBox.Text, coalesce: true);
        UpdateEditorTextOverlay();
    }

    private void EditorLayerTextBox_LostFocus(object sender, RoutedEventArgs e) => _editor?.EndHistoryGesture();

    private void EditorTextFontBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        if (EditorTextFontBox.SelectedItem is not string font || string.Equals(layer.TextFont, font, StringComparison.Ordinal))
        {
            return;
        }

        doc.SetLayerTextFont(layer.Id, font, layer.TextBold);
        UpdateEditorTextOverlay();
    }

    private void EditorTextBoldToggle_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        var bold = EditorTextBoldToggle.IsChecked == true;
        if (layer.TextBold == bold)
        {
            return;
        }

        doc.SetLayerTextFont(layer.Id, layer.TextFont, bold);
        UpdateEditorTextOverlay();
        FocusKeyboardSurface();
    }

    private void EditorTextSizeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorTextSizeEdit();

    private void EditorTextPositionBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorTextPositionEdit();

    private void EditorTextPixelBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        ApplyEditorTextSizeEdit();
        ApplyEditorTextPositionEdit();
        UpdateEditorPropertiesUi();
        FocusKeyboardSurface();
    }

    private void ApplyEditorTextSizeEdit()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        if (!TryParseInt(EditorTextSizeBox.Text, out var pixels))
        {
            UpdateEditorPropertiesUi();
            return;
        }

        pixels = Math.Clamp(pixels, 4, 2000);
        if (pixels == layer.TextPixelSize)
        {
            EditorTextSizeBox.Text = pixels.ToString(CultureInfo.InvariantCulture);
            return;
        }

        doc.SetLayerTextPixels(layer.Id, pixels);
        UpdateEditorTextOverlay();
        EditorTextSizeBox.Text = pixels.ToString(CultureInfo.InvariantCulture);
    }

    private void ApplyEditorTextPositionEdit()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        var size = TextFonts.PixelSize(layer, doc.SourceHeight);
        double currentX;
        double currentY;
        var explicitPosition = layer.TextX >= 0 && layer.TextY >= 0;
        if (explicitPosition)
        {
            currentX = layer.TextX;
            currentY = layer.TextY;
        }
        else
        {
            var fallback = EditorDocument.DefaultTextBox(doc.SourceWidth, doc.SourceHeight, layer.Text, size);
            currentX = fallback.X;
            currentY = fallback.Y;
        }

        var xOk = TryParseDouble(EditorTextXBox.Text, out var x);
        var yOk = TryParseDouble(EditorTextYBox.Text, out var y);
        var newX = xOk ? x : currentX;
        var newY = yOk ? y : currentY;
        if (explicitPosition && Math.Abs(newX - currentX) < 0.5 && Math.Abs(newY - currentY) < 0.5)
        {
            EditorTextXBox.Text = Math.Round(layer.TextX).ToString(CultureInfo.InvariantCulture);
            EditorTextYBox.Text = Math.Round(layer.TextY).ToString(CultureInfo.InvariantCulture);
            return;
        }

        doc.SetLayerTextPosition(layer.Id, newX, newY);
        UpdateEditorTextOverlay();
        if (layer.TextX >= 0 && layer.TextY >= 0)
        {
            EditorTextXBox.Text = Math.Round(layer.TextX).ToString(CultureInfo.InvariantCulture);
            EditorTextYBox.Text = Math.Round(layer.TextY).ToString(CultureInfo.InvariantCulture);
        }
    }

    private void EditorTextColorPicker_ColorChanged(object? sender, EventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        var hex = ColorPickerButton.ToHex(EditorTextColorPicker.SelectedColor);
        if (string.Equals(LayerTextColors.NormalizeHex(layer.TextColor), hex, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        doc.BeginHistoryGesture("layer-text-color:" + layer.Id);
        doc.SetLayerTextColor(layer.Id, hex, coalesce: true);
        UpdateEditorTextOverlay();
    }

    private void EditorTextColorPicker_LostFocus(object sender, RoutedEventArgs e) => _editor?.EndHistoryGesture();

    private void EditorTextBackgroundPicker_ColorChanged(object? sender, EventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        var hex = ColorPickerButton.ToHex(EditorTextBackgroundPicker.SelectedColor);
        if (string.Equals(LayerTextColors.NormalizeHex(layer.TextBackgroundColor, LayerTextColors.DefaultBackground), hex, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        doc.BeginHistoryGesture("layer-text-background:" + layer.Id);
        doc.SetLayerTextBackground(layer.Id, hex, layer.TextBackgroundOpacity, coalesce: true);
        UpdateEditorTextOverlay();
    }

    private void EditorTextBackgroundPicker_LostFocus(object sender, RoutedEventArgs e) => _editor?.EndHistoryGesture();

    private void EditorTextBgOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (EditorTextBgOpacityText is null)
        {
            return;
        }

        EditorTextBgOpacityText.Text = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(e.NewValue):0}%");
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || _updatingTextLayerUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        var value = Math.Round(Math.Clamp(e.NewValue, 0, 100), 1);
        if (Math.Abs(layer.TextBackgroundOpacity - value) < 0.05)
        {
            return;
        }

        doc.BeginHistoryGesture("layer-text-opacity:" + layer.Id);
        doc.SetLayerTextBackground(layer.Id, layer.TextBackgroundColor, value, coalesce: true);
        UpdateEditorTextOverlay();
    }

    private void EditorTextBgOpacitySlider_GestureEnd(object sender, RoutedEventArgs e) => _editor?.EndHistoryGesture();

    private void EditorTextResetPositionButton_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedLayer is not { Kind: LayerKind.Text } layer)
        {
            return;
        }

        doc.ResetLayerTextPosition(layer.Id);
        UpdateEditorPropertiesUi();
        UpdateEditorTextOverlay();
        FocusKeyboardSurface();
    }

    // ----- Clip property handlers -----

    private void EditorClipTimeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorClipTimeEdits();

    private void EditorClipTimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        ApplyEditorClipTimeEdits();
        FocusKeyboardSurface();
    }

    private void ApplyEditorClipTimeEdits()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedClip is not { } clip)
        {
            return;
        }

        var changed = false;
        doc.BeginHistoryGesture("clip-time:" + clip.Id);
        if (TryParseDouble(EditorClipStartBox.Text, out var start) && Math.Abs(start - clip.StartSeconds) > 0.0005)
        {
            changed |= doc.TrimClipStart(clip.Id, start, coalesce: true);
        }

        if (TryParseDouble(EditorClipEndBox.Text, out var end) && Math.Abs(end - clip.EndSeconds) > 0.0005)
        {
            changed |= doc.TrimClipEnd(clip.Id, end, coalesce: true);
        }

        doc.EndHistoryGesture();
        if (changed)
        {
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }
        else
        {
            UpdateEditorPropertiesUi();
        }
    }

    private void EditorMainTimeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyEditorMainTimeEdits();

    private void EditorMainTimeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        ApplyEditorMainTimeEdits();
        FocusKeyboardSurface();
    }

    private void ApplyEditorMainTimeEdits()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || doc.SelectedMainSegment is not { } segment)
        {
            return;
        }

        var changed = false;
        doc.BeginHistoryGesture("main-time:" + segment.Id);
        if (TryParseDouble(EditorMainStartBox.Text, out var start) && Math.Abs(start - segment.StartSeconds) > 0.0005)
        {
            changed |= doc.TrimMainSegmentStart(segment.Id, start, coalesce: true);
        }

        if (TryParseDouble(EditorMainEndBox.Text, out var end) && Math.Abs(end - segment.EndSeconds) > 0.0005)
        {
            changed |= doc.TrimMainSegmentEnd(segment.Id, end, coalesce: true);
        }

        doc.EndHistoryGesture();
        if (changed)
        {
            RefreshEditorUi();
            _ = SyncEditorMainPreviewAfterEditAsync();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }
        else
        {
            UpdateEditorPropertiesUi();
        }
    }

    // =====================================================================
    // Text layer overlay over the video: live, and draggable when selected
    // =====================================================================

    private void EditorTextOverlayPopup_Opened(object? sender, EventArgs e)
    {
        _textOverlayStyleApplied = false;
        ApplyEditorTextOverlayPopupStyle();
    }

    private void ApplyEditorTextOverlayPopupStyle()
    {
        if (EditorTextOverlayPopup.Child is not Visual child ||
            PresentationSource.FromVisual(child) is not System.Windows.Interop.HwndSource source ||
            source.Handle == IntPtr.Zero)
        {
            _textOverlayStyleApplied = false;
            return;
        }

        try
        {
            const int wsExToolWindow = 0x80;
            var style = GetWindowLongPtr(source.Handle, GwlExStyle).ToInt64();
            style |= WsExNoActivate | wsExToolWindow;
            if (_textOverlayInteractive)
            {
                style &= ~(long)WsExTransparent;
            }
            else
            {
                style |= WsExTransparent;
            }

            SetWindowLongPtr(source.Handle, GwlExStyle, new IntPtr(style));
            _textOverlayStyleApplied = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void SetEditorTextOverlayInteractive(bool interactive)
    {
        if (_textOverlayStyleApplied && _textOverlayInteractive == interactive)
        {
            return;
        }

        _textOverlayInteractive = interactive;
        _textOverlayStyleApplied = false;
        if (EditorTextOverlayPopup.IsOpen)
        {
            ApplyEditorTextOverlayPopupStyle();
        }
    }

    private void UpdateEditorTextOverlay()
    {
        if (EditorTextOverlayPopup is null || EditorTextOverlayCanvas is null)
        {
            return;
        }

        var doc = _editor;
        if (!_editorActive || doc is null || !doc.HasVideo || _editorClosing || _isClosing || _cheatSheetOpen ||
            _isMini || _isFullscreen || !IsActive || !_session.HasMedia || _session.IsLoadingMedia || _session.IsEnded ||
            !TryGetEditorVideoRect(out var display, out _))
        {
            HideEditorTextOverlay();
            return;
        }

        var time = _editorScrubPreviewSeconds ?? EditorMainTimelineSeconds();
        var layers = ClipLayerComposer.TextLayersAt(doc.Layers, time);
        if (layers.Count == 0 || !_session.HasVideo)
        {
            HideEditorTextOverlay();
            return;
        }

        var selectedTextId = doc.SelectedLayer is { Kind: LayerKind.Text } selectedText ? selectedText.Id : (int?)null;
        var selectedVisible = selectedTextId is { } sid && layers.Any(l => l.Id == sid);
        var interactive = selectedVisible || _textOverlayDragLayerId is not null;

        var key = string.Join("|", layers.Select(l => string.Create(CultureInfo.InvariantCulture,
                      $"{l.Id}:{l.Text}:{TextFonts.PixelSize(l, doc.SourceHeight)}:{(int)Math.Round(l.TextX)}:{(int)Math.Round(l.TextY)}:{l.TextFont}:{l.TextBold}:{LayerTextColors.Hex(l.TextColor)}:{LayerTextColors.Hex(l.TextBackgroundColor)}:{l.TextBackgroundOpacity:0.#}")))
                  + string.Create(CultureInfo.InvariantCulture, $"|{display.Width:0.0}:{display.Height:0.0}|{selectedTextId}|{interactive}");
        EditorTextOverlayCanvas.Width = display.Width;
        EditorTextOverlayCanvas.Height = display.Height;
        EditorTextOverlayCanvas.ClipToBounds = true;
        EditorTextOverlayPopup.PlacementTarget = ViewportContainer;
        EditorTextOverlayPopup.Placement = PlacementMode.Relative;
        EditorTextOverlayPopup.HorizontalOffset = display.X;
        EditorTextOverlayPopup.VerticalOffset = display.Y;
        EditorTextOverlayCanvas.IsHitTestVisible = interactive;
        SetEditorTextOverlayInteractive(interactive);

        if (key != _textOverlayKey && _textOverlayDragLayerId is null)
        {
            _textOverlayKey = key;
            EditorTextOverlayCanvas.Children.Clear();
            foreach (var layer in layers)
            {
                AddTextOverlayBlock(layer, layer.Id == selectedTextId, interactive, doc, display);
            }
        }

        if (!EditorTextOverlayPopup.IsOpen)
        {
            EditorTextOverlayPopup.IsOpen = true;
        }
    }

    private void HideEditorTextOverlay()
    {
        if (EditorTextOverlayPopup is not null && EditorTextOverlayPopup.IsOpen)
        {
            EditorTextOverlayPopup.IsOpen = false;
        }

        _textOverlayKey = "";
        _textOverlayInteractive = false;
        _textOverlayStyleApplied = false;
        _textOverlayDragLayerId = null;
        _textOverlayDragBlock = null;
        if (EditorTextOverlayCanvas is not null)
        {
            EditorTextOverlayCanvas.IsHitTestVisible = false;
        }
    }

    private void AddTextOverlayBlock(EditorLayer layer, bool selected, bool interactive, EditorDocument doc, Rect display)
    {
        var width = display.Width;
        var height = display.Height;
        var sourceWidth = Math.Max(2, doc.SourceWidth);
        var sourceHeight = Math.Max(2, doc.SourceHeight);
        var scaleX = width / sourceWidth;
        var scaleY = height / sourceHeight;
        var sourcePixelSize = Math.Max(4, TextFonts.PixelSize(layer, sourceHeight));
        var fontSize = Math.Max(4.0, sourcePixelSize * scaleY);

        TryParseHexColor(LayerTextColors.Hex(layer.TextColor), out var color);
        var background = Colors.Black;
        TryParseHexColor(layer.TextBackgroundColor, out background);
        var backgroundOpacity = Math.Clamp(layer.TextBackgroundOpacity, 0, 100);
        Brush? backgroundBrush = backgroundOpacity <= 0.01
            ? null
            : new SolidColorBrush(Color.FromArgb((byte)Math.Round(backgroundOpacity / 100.0 * 255), background.R, background.G, background.B));

        FontFamily family;
        try
        {
            family = new FontFamily(TextFonts.Normalize(layer.TextFont));
        }
        catch (ArgumentException)
        {
            family = new FontFamily(TextFonts.DefaultFamily);
        }

        var pad = new Thickness(fontSize * 0.32, fontSize * 0.16, fontSize * 0.32, fontSize * 0.22);
        var text = new TextBlock
        {
            Text = string.IsNullOrEmpty(layer.Text) ? " " : layer.Text,
            FontFamily = family,
            FontWeight = layer.TextBold ? FontWeights.Bold : FontWeights.Normal,
            FontSize = fontSize,
            Foreground = new SolidColorBrush(color),
            TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Left
        };
        var block = new Border
        {
            Child = text,
            Background = backgroundBrush,
            Padding = pad,
            IsHitTestVisible = interactive && selected,
            Cursor = interactive && selected ? Cursors.SizeAll : null,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = Math.Max(3.0, fontSize * 0.14),
                ShadowDepth = Math.Max(1.0, fontSize * 0.06),
                Direction = 270,
                Opacity = 0.6
            }
        };
        if (interactive && selected)
        {
            block.BorderBrush = (Brush)FindResource("SignalBrush");
            block.BorderThickness = new Thickness(1);
            block.ToolTip = "Drag to move this text anywhere on the video. Right-click for copy, cut, paste and delete.";
        }

        TextOptions.SetTextFormattingMode(block, TextFormattingMode.Display);
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = block.DesiredSize;
        double left;
        double top;
        if (layer.TextX >= 0 && layer.TextY >= 0)
        {
            left = layer.TextX * scaleX - pad.Left;
            top = layer.TextY * scaleY - pad.Top;
        }
        else
        {
            left = (width - size.Width) / 2.0;
            top = layer.TextPlacement switch
            {
                TextPlacement.Top => height * 0.07,
                TextPlacement.Center => (height - size.Height) / 2.0,
                _ => height * 0.93 - size.Height
            };
        }

        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);

        if (interactive && selected)
        {
            var layerId = layer.Id;
            block.MouseLeftButtonDown += (_, e) => BeginTextOverlayDrag(layerId, block, e, scaleX, scaleY);
            block.MouseMove += (_, e) => MoveTextOverlayDrag(e);
            block.MouseLeftButtonUp += (_, e) => EndTextOverlayDrag(block, e);
            block.LostMouseCapture += (_, _) => EndTextOverlayDrag(block, null);
            block.MouseRightButtonDown += (_, e) =>
            {
                e.Handled = true;
                EndTextOverlayDrag(block, null);
                ShowLayerContextMenu(layerId);
            };
        }

        EditorTextOverlayCanvas.Children.Add(block);
    }

    private void BeginTextOverlayDrag(int layerId, Border block, MouseButtonEventArgs e, double scaleX, double scaleY)
    {
        var doc = _editor;
        if (doc is null || _textOverlayDragLayerId is not null)
        {
            return;
        }

        _textOverlayDragLayerId = layerId;
        _textOverlayDragBlock = block;
        _textOverlayDragStart = e.GetPosition(EditorTextOverlayCanvas);
        _textOverlayDragStartLeft = Canvas.GetLeft(block);
        _textOverlayDragStartTop = Canvas.GetTop(block);
        _textOverlayDragScaleX = scaleX > 0.0001 ? scaleX : 1;
        _textOverlayDragScaleY = scaleY > 0.0001 ? scaleY : 1;
        doc.BeginHistoryGesture("layer-text-position:" + layerId);
        block.CaptureMouse();
        e.Handled = true;
    }

    private void MoveTextOverlayDrag(MouseEventArgs e)
    {
        var doc = _editor;
        if (_textOverlayDragLayerId is not { } layerId || _textOverlayDragBlock is null || doc is null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTextOverlayDrag(_textOverlayDragBlock, null);
            return;
        }

        var layer = doc.Layers.FirstOrDefault(l => l.Id == layerId);
        if (layer is null)
        {
            EndTextOverlayDrag(_textOverlayDragBlock, null);
            return;
        }

        var point = e.GetPosition(EditorTextOverlayCanvas);
        var block = _textOverlayDragBlock;
        var padLeft = block.Padding.Left;
        var padTop = block.Padding.Top;
        var left = _textOverlayDragStartLeft + (point.X - _textOverlayDragStart.X);
        var top = _textOverlayDragStartTop + (point.Y - _textOverlayDragStart.Y);
        var sourceX = Math.Clamp((left + padLeft) / _textOverlayDragScaleX, 0, doc.SourceWidth);
        var sourceY = Math.Clamp((top + padTop) / _textOverlayDragScaleY, 0, doc.SourceHeight);
        if (doc.SetLayerTextPosition(layerId, sourceX, sourceY, coalesce: true))
        {
            Canvas.SetLeft(block, layer.TextX * _textOverlayDragScaleX - padLeft);
            Canvas.SetTop(block, layer.TextY * _textOverlayDragScaleY - padTop);
            _updatingTextLayerUi = true;
            try
            {
                EditorTextXBox.Text = Math.Round(layer.TextX).ToString(CultureInfo.InvariantCulture);
                EditorTextYBox.Text = Math.Round(layer.TextY).ToString(CultureInfo.InvariantCulture);
            }
            finally
            {
                _updatingTextLayerUi = false;
            }
        }

        e.Handled = true;
    }

    private void EndTextOverlayDrag(Border block, MouseButtonEventArgs? e)
    {
        if (_textOverlayDragLayerId is null)
        {
            return;
        }

        _textOverlayDragLayerId = null;
        _textOverlayDragBlock = null;
        _editor?.EndHistoryGesture();
        if (block.IsMouseCaptured)
        {
            block.ReleaseMouseCapture();
        }

        if (e is not null)
        {
            e.Handled = true;
        }

        _textOverlayKey = "";
        UpdateEditorTextOverlay();
    }

    // =====================================================================
    // Right-click context menus: layers, text objects, clips and timeline
    // =====================================================================

    private ContextMenu CreateEditorContextMenu() => new()
    {
        Style = (Style)FindResource("DarkContextMenu"),
        PlacementTarget = this
    };

    private void AddEditorMenuItem(ContextMenu menu, string header, string? gesture, Action action, bool enabled = true)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = gesture ?? "",
            IsEnabled = enabled,
            Style = (Style)FindResource("DarkMenuItem")
        };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void AddEditorMenuSeparator(ContextMenu menu)
    {
        menu.Items.Add(new Border
        {
            Height = 1,
            Background = (Brush)FindResource("SlateBrush"),
            Margin = new Thickness(5, 3, 5, 3)
        });
    }

    private void OpenEditorContextMenu(ContextMenu menu)
    {
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void ShowLayerContextMenu(int layerId)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !_editorActive)
        {
            return;
        }

        if (doc.SelectedLayerId != layerId)
        {
            if (!doc.SelectLayer(layerId))
            {
                return;
            }

            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }

        var layer = doc.Layers.FirstOrDefault(l => l.Id == layerId);
        if (layer is null)
        {
            return;
        }

        if (EditorClipToolPopup is not null && EditorClipToolPopup.IsOpen)
        {
            HideClipToolPanel();
        }

        var menu = CreateEditorContextMenu();
        if (layer.Kind != LayerKind.Text)
        {
            var id = layerId;
            AddEditorMenuItem(menu, "Add object…", null, () => _ = PickMediaForLayerAsync(id));
            AddEditorMenuSeparator(menu);
        }

        AddEditorMenuItem(menu, "Copy", "Ctrl+C", EditorCopySelectedObject);
        AddEditorMenuItem(menu, "Cut", "Ctrl+X", () => _ = EditorCutSelectedClipAsync());
        AddEditorMenuItem(menu, "Paste at playhead", "Ctrl+V", () => _ = EditorPasteClipAtPlayheadAsync(), enabled: doc.ClipboardLayer is not null);
        AddEditorMenuSeparator(menu);
        AddEditorMenuItem(menu, "Delete", "Del", () => RemoveLayerById(layerId));
        if (layer.Kind == LayerKind.Text)
        {
            var id = layerId;
            AddEditorMenuSeparator(menu);
            AddEditorMenuItem(menu, "Edit words", null, () => FocusTextLayerEditor(id));
        }

        OpenEditorContextMenu(menu);
    }

    private void FocusTextLayerEditor(int layerId)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_editorActive && _editor?.SelectedLayer is { Kind: LayerKind.Text } layer && layer.Id == layerId)
            {
                EditorLayerTextBox.Focus();
                EditorLayerTextBox.SelectAll();
            }
        }), DispatcherPriority.Input);
    }

    private void ShowClipContextMenu(int clipId)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !_editorActive || !doc.Clips.Any(c => c.Id == clipId))
        {
            return;
        }

        if (doc.SelectedClipId != clipId)
        {
            doc.SelectClip(clipId);
            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }

        if (EditorClipToolPopup is not null && EditorClipToolPopup.IsOpen)
        {
            HideClipToolPanel();
        }

        var menu = CreateEditorContextMenu();
        AddEditorMenuItem(menu, "Copy clip", "Ctrl+C", EditorCopySelectedObject);
        AddEditorMenuItem(menu, "Cut clip", "Ctrl+X", () => _ = EditorCutSelectedClipAsync());
        AddEditorMenuItem(menu, "Paste clip at playhead", "Ctrl+V", () => _ = EditorPasteClipAtPlayheadAsync(), enabled: doc.Clipboard is not null);
        AddEditorMenuItem(menu, "Split at playhead", "S", () => _ = EditorSplitSelectedAtPlayheadAsync());
        AddEditorMenuSeparator(menu);
        AddEditorMenuItem(menu, "Delete clip", "Del", () => _ = EditorDeleteSelectedClipAsync());
        OpenEditorContextMenu(menu);
    }

    private void ShowMainSegmentContextMenu(int mainId)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !_editorActive || !doc.MainSegments.Any(s => s.Id == mainId))
        {
            return;
        }

        if (doc.SelectedMainSegmentId != mainId)
        {
            if (!doc.SelectMainSegment(mainId))
            {
                return;
            }

            RefreshEditorUi();
            ScheduleEditorPreviewRefresh();
            _ = UpdateEditorPreviewLoopBoundsAsync();
        }

        if (EditorClipToolPopup is not null && EditorClipToolPopup.IsOpen)
        {
            HideClipToolPanel();
        }

        var menu = CreateEditorContextMenu();
        AddEditorMenuItem(menu, "Split at playhead", "S", () => _ = EditorSplitSelectedAtPlayheadAsync());
        AddEditorMenuItem(menu, "Restore full main video", null, RestoreEditorMainVideo, enabled: doc.HasMainEdits);
        AddEditorMenuSeparator(menu);
        AddEditorMenuItem(menu, "Delete main video part", "Del", () => _ = DeleteEditorSelectionAsync());
        AddEditorMenuItem(menu, "Deselect", "Esc", EditorClearSelection);
        OpenEditorContextMenu(menu);
    }

    private void RestoreEditorMainVideo()
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi)
        {
            return;
        }

        doc.RestoreMainVideo();
        RefreshEditorUi();
        _ = SyncEditorMainPreviewAfterEditAsync();
        ScheduleEditorPreviewRefresh();
        _ = UpdateEditorPreviewLoopBoundsAsync();
        ShowToast("Main video restored to the full source.", 4);
        FocusKeyboardSurface();
    }

    private void ShowTimelineContextMenu(double seconds)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !_editorActive)
        {
            return;
        }

        if (EditorClipToolPopup is not null && EditorClipToolPopup.IsOpen)
        {
            HideClipToolPanel();
        }

        var menu = CreateEditorContextMenu();
        AddEditorMenuItem(menu, "New clip around playhead", "N", () => _ = EditorNewClipAsync());
        AddEditorMenuItem(menu, "Paste at playhead", "Ctrl+V", () => _ = EditorPasteClipAtPlayheadAsync(), enabled: doc.Clipboard is not null || doc.ClipboardLayer is not null);
        AddEditorMenuItem(menu, "Restore full main video", null, RestoreEditorMainVideo, enabled: doc.HasMainEdits);
        AddEditorMenuItem(menu, "Deselect", "Esc", EditorClearSelection, enabled: doc.HasSelection);
        AddEditorMenuSeparator(menu);
        AddEditorMenuItem(menu, "Add video layer", null, () => AddEmptyMediaLayer(LayerKind.Video), enabled: doc.HasVideo);
        AddEditorMenuItem(menu, "Add audio layer", null, () => AddEmptyMediaLayer(LayerKind.Audio));
        AddEditorMenuItem(menu, "Add text layer", null, () => EditorAddTextLayerButton_Click(this, new RoutedEventArgs()), enabled: doc.HasVideo);
        OpenEditorContextMenu(menu);
    }

    // =====================================================================
    // Startup check of saved editor projects
    // =====================================================================

    /// <summary>
    /// Runs at app start: saved projects whose video still exists stay; projects for a moved or renamed video are moved
    /// to the new path when found by content fingerprint; the rest are deleted. Runs off the UI thread.
    /// </summary>
    private void StartEditorProjectCleanup()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var result = EditorProjectStore.CleanupOnStartup();
                if (result.Total > 0)
                {
                    PlaybackDiagnostics.Log("editor-cache", string.Create(CultureInfo.InvariantCulture,
                        $"startup check: kept {result.Kept}, relocated {result.Relocated}, missing {result.Missing}, deleted {result.Removed} of {result.Total} saved project(s)."));
                }
            }
            catch (Exception ex)
            {
                PlaybackDiagnostics.Log("editor-cache", "startup check failed: " + ex.GetType().Name);
            }
        });
    }

    // =====================================================================
    // Save video: stores clips and layers in the app cache for this video
    // =====================================================================

    private void EditorSaveVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var doc = _editor;
        if (doc is null || _editorUpdatingUi || !_editorActive)
        {
            return;
        }

        var fingerprint = _editorProjectFingerprint;
        if (fingerprint.Length == 0)
        {
            fingerprint = EditorProjectStore.ComputeFingerprint(doc.SourcePath);
        }

        if (fingerprint.Length == 0)
        {
            ShowToast("Save failed: the video file could not be read for its content ID.", 6);
            FocusKeyboardSurface();
            return;
        }

        _editorProjectFingerprint = fingerprint;
        long length = 0;
        try
        {
            if (File.Exists(doc.SourcePath))
            {
                length = new FileInfo(doc.SourcePath).Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var entry = new EditorProjectFile
        {
            Fingerprint = fingerprint,
            SourcePath = doc.SourcePath,
            SourceLength = length,
            SavedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            WorkingCrop = doc.WorkingCrop,
            Clips = doc.CaptureClips(),
            MainSegments = doc.CaptureMainSegments(),
            Layers = doc.Layers.Select(l => l.Clone()).ToList()
        };
        if (EditorProjectStore.Save(entry))
        {
            ShowToast(string.Create(CultureInfo.InvariantCulture, $"Saved {doc.MainSegments.Count} main-video part(s), {doc.Clips.Count} clip(s) and {doc.Layers.Count} layer(s) for this video in the Spektor cache. The video file itself is not changed."), 5);
        }
        else
        {
            ShowToast("Save failed: the Spektor cache folder could not be written.", 6);
        }

        FocusKeyboardSurface();
    }
}
