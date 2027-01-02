using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>One saved clip bar drawn on the clip lane of the main track.</summary>
public sealed record EditorTimelineClip(int Id, int Number, double StartSeconds, double EndSeconds);

/// <summary>One piece of the source video drawn on the main-video lane.</summary>
public sealed record EditorTimelineMain(int Id, int Number, double StartSeconds, double EndSeconds);

/// <summary>One layer bar drawn on a layer track.</summary>
public sealed record EditorTimelineLayer(
    int Id,
    double StartSeconds,
    double EndSeconds,
    LayerKind Kind,
    string Name,
    bool Muted,
    bool Hidden,
    bool HasSource = true);

/// <summary>
/// The editor timeline: adaptive ruler, layer tracks, the main clip track, In/Out handles, chapter ticks,
/// playhead, hover time label, horizontal scrolling and zoom. Drawn in the same visual language as SeekBar.
/// Track headers are drawn by the window above this control; the row heights here match them.
/// </summary>
public sealed class EditorTimeline : FrameworkElement
{
    public const double RulerHeight = 22.0;
    public const double LayerTrackHeight = 32.0;
    public const double LayerTrackGap = 4.0;

    // The main track has two lanes: the source video on top and saved clips below. Both stay inside one track
    // header row so the left labels and the drawn lanes share the same heights and scroll together.
    public const double MainTrackHeight = 64.0;
    public const double MainLaneTopOffset = 4.0;
    public const double MainLaneHeight = 28.0;
    public const double ClipLaneTopOffset = 36.0;
    public const double ClipLaneHeight = 24.0;
    public const double BottomPad = 6.0;
    private const double HandleHitRadius = 8.0;
    private const double EdgeHitRadius = 6.0;
    private const double MinDragLength = 0.02;
    private const double EdgeScrollIntervalMs = 30.0;

    /// <summary>Width in viewport pixels near each side where a drag starts auto-scrolling the timeline.</summary>
    public const double EdgeScrollHotZone = 30.0;

    /// <summary>Auto-scroll speed at the inner edge of the hot zone, in pixels per second.</summary>
    public const double MinEdgeScrollSpeed = 80.0;

    /// <summary>Auto-scroll speed at or beyond the viewport edge, in pixels per second.</summary>
    public const double MaxEdgeScrollSpeed = 520.0;

    private enum DragMode
    {
        None,
        Scrub,
        InHandle,
        OutHandle,
        ClipPending,
        ClipMove,
        ClipTrimStart,
        ClipTrimEnd,
        MainPending,
        MainMove,
        MainTrimStart,
        MainTrimEnd,
        LayerMove,
        LayerTrimStart,
        LayerTrimEnd
    }

    private static readonly double[] NiceIntervals =
    {
        0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600
    };

    private SolidColorBrush RailBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x20)));
    private SolidColorBrush RailEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x33)));
    private SolidColorBrush TrackBackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x18)));
    private SolidColorBrush ClipBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x3C)));
    private SolidColorBrush ClipEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x44, 0x4E, 0x5E)));
    private SolidColorBrush MainLaneBackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x13, 0x1A, 0x21)));
    private static readonly SolidColorBrush MainFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x26, 0x40, 0x4B)));
    private static readonly SolidColorBrush MainEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0xB6, 0xC9)));
    private SolidColorBrush SignalBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x18)));
    private SolidColorBrush SignalLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9B, 0x4F)));
    private SolidColorBrush SignalWashBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0x7A, 0x18)));
    private SolidColorBrush SelectionTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x7A, 0x18)));
    private SolidColorBrush PaperBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)));
    private SolidColorBrush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA1)));
    private SolidColorBrush LabelStrongBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xD6, 0xD9, 0xDE)));
    private SolidColorBrush ChapterBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0x87, 0x97)));
    private SolidColorBrush LabelBackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, 0x10, 0x12, 0x16)));

    // Layer type colors: video steel blue, audio mint, text sand. Muted so the purple accent stays strongest.
    private static readonly SolidColorBrush VideoFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3A, 0x5B, 0x9B, 0xD5)));
    private static readonly SolidColorBrush VideoEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7F, 0xAF, 0xE0)));
    private static readonly SolidColorBrush AudioFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3A, 0x45, 0xB5, 0x8A)));
    private static readonly SolidColorBrush AudioEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6F, 0xD0, 0xA8)));
    private static readonly SolidColorBrush TextFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3A, 0xD9, 0xA8, 0x5C)));
    private static readonly SolidColorBrush TextEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0xC0, 0x7C)));
    private SolidColorBrush LaneBackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)));
    private SolidColorBrush LaneSelectedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x7A, 0x18)));

    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface StrongTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private ScrollViewer? _scroll;
    private DispatcherTimer? _scrubTimer;
    private DispatcherTimer? _edgeScrollTimer;
    private double _dragViewportX;
    private long _edgeScrollLastTicks;
    private double? _lastEdgeDragX;

    private double _duration;
    private double _position;
    private double _pixelsPerSecond = 10;
    private double _maxZoom = 120;
    private double? _inPoint;
    private double? _outPoint;
    private int? _selectedClipId;
    private int? _selectedMainId;
    private int? _selectedLayerId;
    private IReadOnlyList<EditorTimelineMain> _mainSegments = Array.Empty<EditorTimelineMain>();
    private IReadOnlyList<EditorTimelineClip> _clips = Array.Empty<EditorTimelineClip>();
    private IReadOnlyList<EditorTimelineLayer> _layers = Array.Empty<EditorTimelineLayer>();
    private IReadOnlyList<MediaChapter> _chapters = Array.Empty<MediaChapter>();
    private bool _isPlaying;

    private DragMode _dragMode;
    private int _dragId;
    private double _dragOriginalStart;
    private double _dragOriginalEnd;
    private double _pressX;
    private bool _moved;
    private double _scrubSeconds;
    private double _pendingScrubSeconds;
    private bool _hasPendingScrub;
    private double? _hoverSeconds;

    public EditorTimeline()
    {
        Focusable = false;
        Cursor = Cursors.Hand;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Height = TimelineHeight;
        Loaded += (_, _) =>
        {
            EnsureScroll();
            ApplyZoomLimits();
            UpdateExtent();
            InvalidateVisual();
        };
        Unloaded += (_, _) =>
        {
            _edgeScrollTimer?.Stop();
            _scrubTimer?.Stop();
        };
    }

    // Events: scrubbing, In/Out handles, clips, layers.
    public event EventHandler<double>? ScrubTimeChanged;
    public event EventHandler<double>? ScrubCommitted;
    public event EventHandler<(double Seconds, bool Final)>? InDragChanged;
    public event EventHandler<(double Seconds, bool Final)>? OutDragChanged;
    public event EventHandler<(int ClipId, bool DoubleClick)>? ClipClicked;
    public event EventHandler<(int ClipId, double NewStart, bool Final)>? ClipMoveChanged;
    public event EventHandler<(int ClipId, double NewStart, bool Final)>? ClipTrimStartChanged;
    public event EventHandler<(int ClipId, double NewEnd, bool Final)>? ClipTrimEndChanged;
    public event EventHandler<(int MainId, bool DoubleClick)>? MainClicked;
    public event EventHandler<(int MainId, double NewStart, bool Final)>? MainMoveChanged;
    public event EventHandler<(int MainId, double NewStart, bool Final)>? MainTrimStartChanged;
    public event EventHandler<(int MainId, double NewEnd, bool Final)>? MainTrimEndChanged;
    public event EventHandler<int>? MainRightClicked;

    /// <summary>Raised when the user presses the left button on empty timeline space. The window clears the selection.</summary>
    public event EventHandler? EmptyClicked;
    public event EventHandler<(int LayerId, bool DoubleClick)>? LayerClicked;
    public event EventHandler<(int LayerId, double NewStart, bool Final)>? LayerMoveChanged;
    public event EventHandler<(int LayerId, double NewStart, bool Final)>? LayerTrimStartChanged;
    public event EventHandler<(int LayerId, double NewEnd, bool Final)>? LayerTrimEndChanged;
    public event EventHandler<int>? LayerRightClicked;
    public event EventHandler<int>? ClipRightClicked;
    public event EventHandler<double>? EmptyRightClicked;

    /// <summary>Updates the accent brushes (selection, playhead, handles) to the global accent color.</summary>
    public void SetAccent(Color accent)
    {
        var dark = ThemeManager.IsDark;
        var palette = ThemeManager.Palette;
        RailBrush = Freeze(new SolidColorBrush(palette.Carbon));
        RailEdgeBrush = Freeze(new SolidColorBrush(palette.Slate));
        TrackBackBrush = Freeze(new SolidColorBrush(palette.Obsidian));
        ClipBrush = Freeze(new SolidColorBrush(palette.Graphite));
        ClipEdgeBrush = Freeze(new SolidColorBrush(palette.SlateBright));
        MainLaneBackBrush = Freeze(new SolidColorBrush(palette.Graphite));
        LaneBackBrush = Freeze(new SolidColorBrush(palette.Carbon));
        PaperBrush = Freeze(new SolidColorBrush(palette.Paper));
        LabelBrush = Freeze(new SolidColorBrush(palette.Ash));
        LabelStrongBrush = Freeze(new SolidColorBrush(palette.Fog));
        ChapterBrush = Freeze(new SolidColorBrush(palette.Ash));
        LabelBackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, palette.Carbon.R, palette.Carbon.G, palette.Carbon.B)));
        var light = dark ? ThemeAccent.Lighten(accent, 0.22) : ThemeAccent.Darken(accent, 0.10);
        SignalBrush = Freeze(new SolidColorBrush(accent));
        SignalLightBrush = Freeze(new SolidColorBrush(light));
        SignalWashBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x40, accent.R, accent.G, accent.B)));
        SelectionTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x22, accent.R, accent.G, accent.B)));
        LaneSelectedBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x26, accent.R, accent.G, accent.B)));
        InvalidateVisual();
    }

    /// <summary>Layer row under a point inside this control, or null. Used for drag and drop of media files.</summary>
    public int? FindLayerAt(double x, double y)
    {
        if (x < 0 || y < 0 || x > ActualWidth || y > ActualHeight)
        {
            return null;
        }

        for (var i = 0; i < _layers.Count; i++)
        {
            var top = LayerRowTop(i);
            if (y >= top && y <= top + LayerTrackHeight)
            {
                return _layers[i].Id;
            }
        }

        return null;
    }

    public double Duration
    {
        get => _duration;
        set
        {
            if (Math.Abs(_duration - value) < 0.0001)
            {
                return;
            }

            _duration = Math.Max(0, value);
            ApplyZoomLimits();
            UpdateExtent();
            InvalidateVisual();
        }
    }

    public double Position
    {
        get => _position;
        set
        {
            var clamped = _duration > 0 ? Math.Clamp(value, 0, _duration) : 0;
            if (Math.Abs(_position - clamped) < 0.0001)
            {
                return;
            }

            _position = clamped;
            FollowPlayhead();
            InvalidateVisual();
        }
    }

    public double PixelsPerSecond => _pixelsPerSecond;

    public bool IsScrubbing => _dragMode == DragMode.Scrub;

    public double TimelineHeight => TimelineHeightFor(_layers.Count);

    /// <summary>True when a press in empty timeline space (not the ruler) should clear the selection.</summary>
    public static bool PressClearsSelection(double y) => y > RulerHeight;

    /// <summary>Total height of a timeline with the given layer count. Shared with the track header column.</summary>
    public static double TimelineHeightFor(int layerCount) =>
        MainTrackTopFor(layerCount) + MainTrackHeight + BottomPad;

    /// <summary>Top of the layer row for a layer at <paramref name="index"/> in the document order.</summary>
    public static double LayerRowTopFor(int index, int layerCount) =>
        RulerHeight + (layerCount - 1 - index) * (LayerTrackHeight + LayerTrackGap);

    /// <summary>Top of the main track row for the given layer count.</summary>
    public static double MainTrackTopFor(int layerCount) =>
        RulerHeight + Math.Max(0, layerCount) * (LayerTrackHeight + LayerTrackGap);

    public double? InPoint
    {
        get => _inPoint;
        set
        {
            _inPoint = value;
            InvalidateVisual();
        }
    }

    public double? OutPoint
    {
        get => _outPoint;
        set
        {
            _outPoint = value;
            InvalidateVisual();
        }
    }

    public int? SelectedClipId
    {
        get => _selectedClipId;
        set
        {
            _selectedClipId = value;
            InvalidateVisual();
        }
    }

    public int? SelectedLayerId
    {
        get => _selectedLayerId;
        set
        {
            _selectedLayerId = value;
            InvalidateVisual();
        }
    }

    public int? SelectedMainSegmentId
    {
        get => _selectedMainId;
        set
        {
            _selectedMainId = value;
            InvalidateVisual();
        }
    }

    public IReadOnlyList<EditorTimelineMain> MainSegments
    {
        get => _mainSegments;
        set
        {
            _mainSegments = value ?? Array.Empty<EditorTimelineMain>();
            InvalidateVisual();
        }
    }

    public IReadOnlyList<EditorTimelineClip> Clips
    {
        get => _clips;
        set
        {
            _clips = value ?? Array.Empty<EditorTimelineClip>();
            InvalidateVisual();
        }
    }

    public IReadOnlyList<EditorTimelineLayer> Layers
    {
        get => _layers;
        set
        {
            _layers = value ?? Array.Empty<EditorTimelineLayer>();
            var height = TimelineHeight;
            if (Math.Abs(Height - height) > 0.01)
            {
                Height = height;
            }

            InvalidateVisual();
        }
    }

    public IReadOnlyList<MediaChapter> Chapters
    {
        get => _chapters;
        set
        {
            _chapters = value ?? Array.Empty<MediaChapter>();
            InvalidateVisual();
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set => _isPlaying = value;
    }

    public void SetFps(double fps)
    {
        var value = double.IsFinite(fps) && fps > 0 ? fps : 25;
        _maxZoom = Math.Clamp(value * 4.0, 120.0, 320.0);
        ApplyZoomLimits();
    }

    public void ZoomStep(int direction)
    {
        if (direction == 0)
        {
            return;
        }

        var sv = EnsureScroll();
        var viewWidth = sv?.ViewportWidth ?? ActualWidth;
        var anchorViewportX = Position * _pixelsPerSecond - (sv?.HorizontalOffset ?? 0);
        if (anchorViewportX < 0 || anchorViewportX > viewWidth)
        {
            anchorViewportX = viewWidth * 0.15;
        }

        ZoomBy(direction > 0 ? 1.5 : 1.0 / 1.5, Position, anchorViewportX);
    }

    public void ZoomToFit()
    {
        var sv = EnsureScroll();
        var viewWidth = sv?.ViewportWidth ?? ActualWidth;
        if (viewWidth <= 1 || _duration <= 0.01)
        {
            return;
        }

        _pixelsPerSecond = Math.Max(0.001, viewWidth / _duration);
        UpdateExtent();
        sv?.ScrollToHorizontalOffset(0);
        InvalidateVisual();
    }

    public void ZoomBy(double factor, double? anchorSeconds, double? anchorViewportX)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            return;
        }

        var sv = EnsureScroll();
        var viewWidth = sv?.ViewportWidth ?? ActualWidth;
        if (viewWidth <= 1 || _duration <= 0.01)
        {
            return;
        }

        var minZoom = viewWidth / _duration;
        var maxZoom = Math.Max(minZoom, _maxZoom);
        var next = Math.Clamp(_pixelsPerSecond * factor, minZoom, maxZoom);
        if (Math.Abs(next - _pixelsPerSecond) < 0.0001)
        {
            return;
        }

        var anchor = anchorSeconds ?? Position;
        var viewportAnchor = anchorViewportX ?? (anchor * _pixelsPerSecond - (sv?.HorizontalOffset ?? 0));
        _pixelsPerSecond = next;
        UpdateExtent();
        if (sv is not null)
        {
            // ScrollableWidth still holds the old extent here; clamp against the new zoomed content width.
            var offset = anchor * _pixelsPerSecond - viewportAnchor;
            sv.ScrollToHorizontalOffset(ClampScrollOffset(offset, _duration, _pixelsPerSecond, viewWidth));
        }

        InvalidateVisual();
    }

    public void NotifyViewportChanged()
    {
        ApplyZoomLimits();
        UpdateExtent();
        InvalidateVisual();
    }

    /// <summary>
    /// Signed timeline auto-scroll speed in pixels per second for a pointer at viewportX inside a
    /// viewport of viewportWidth. Negative scrolls left, positive scrolls right, zero does nothing.
    /// Speed starts low at the inner edge of the hot zone and grows toward the edge, staying at its
    /// maximum when the pointer is outside the viewport.
    /// </summary>
    public static double EdgeScrollSpeed(double viewportX, double viewportWidth)
    {
        if (!double.IsFinite(viewportX) || !double.IsFinite(viewportWidth) || viewportWidth <= 1)
        {
            return 0;
        }

        var zone = Math.Min(EdgeScrollHotZone, Math.Max(8.0, viewportWidth * 0.2));
        double depth;
        int direction;
        if (viewportX <= zone)
        {
            direction = -1;
            depth = zone - viewportX;
        }
        else if (viewportX >= viewportWidth - zone)
        {
            direction = 1;
            depth = viewportX - (viewportWidth - zone);
        }
        else
        {
            return 0;
        }

        var ratio = Math.Clamp(depth / zone, 0.0, 1.0);
        return direction * (MinEdgeScrollSpeed + (MaxEdgeScrollSpeed - MinEdgeScrollSpeed) * ratio);
    }

    /// <summary>Keeps a dragged pointer at the visible timeline edge instead of letting it leave the viewport.</summary>
    public static double ClampDragContentX(double contentPointerX, double horizontalOffset, double viewportWidth)
    {
        if (!double.IsFinite(contentPointerX) || !double.IsFinite(horizontalOffset) || !double.IsFinite(viewportWidth) || viewportWidth <= 0)
        {
            return contentPointerX;
        }

        return horizontalOffset + Math.Clamp(contentPointerX - horizontalOffset, 0, viewportWidth);
    }

    /// <summary>Clamps a horizontal timeline offset against the content width for the current zoom.</summary>
    public static double ClampScrollOffset(double offset, double durationSeconds, double pixelsPerSecond, double viewportWidth)
    {
        if (!double.IsFinite(offset))
        {
            return 0;
        }

        var viewWidth = Math.Max(0, double.IsFinite(viewportWidth) ? viewportWidth : 0);
        var contentWidth = Math.Max(viewWidth, Math.Max(0, durationSeconds) * Math.Max(0, pixelsPerSecond));
        return Math.Clamp(offset, 0, Math.Max(0, contentWidth - viewWidth));
    }

    public static string FormatTimecode(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var totalMs = (long)Math.Round(seconds * 1000.0);
        var hours = totalMs / 3_600_000;
        var minutes = totalMs % 3_600_000 / 60_000;
        var secs = totalMs % 60_000 / 1000;
        var ms = totalMs % 1000;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}.{ms:000}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{ms:000}");
    }

    private static string FormatRulerLabel(double seconds, double interval)
    {
        if (interval < 1)
        {
            var totalTenths = (long)Math.Round(seconds * 10.0);
            var minutes = totalTenths / 600;
            var secs = totalTenths % 600 / 10;
            var tenths = totalTenths % 10;
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}:{secs:00}.{tenths}");
        }

        var total = (long)Math.Round(seconds);
        var hours = total / 3600;
        var mins = total % 3600 / 60;
        var sec = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{mins:00}:{sec:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{mins}:{sec:00}");
    }

    private ScrollViewer? EnsureScroll()
    {
        if (_scroll is not null)
        {
            return _scroll;
        }

        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is ScrollViewer sv)
            {
                _scroll = sv;
                sv.SizeChanged += (_, _) => NotifyViewportChanged();
                sv.ScrollChanged += (_, _) => InvalidateVisual();
                return _scroll;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private double ViewportWidth()
    {
        var sv = EnsureScroll();
        var width = sv?.ViewportWidth ?? 0;
        if (width <= 1)
        {
            width = ActualWidth;
        }

        if (width <= 1 && sv is not null)
        {
            width = sv.ActualWidth;
        }

        return Math.Max(1, width);
    }

    private void ApplyZoomLimits()
    {
        var viewWidth = ViewportWidth();
        if (_duration <= 0.01 || viewWidth <= 1)
        {
            return;
        }

        var minZoom = viewWidth / _duration;
        var maxZoom = Math.Max(minZoom, _maxZoom);
        _pixelsPerSecond = Math.Clamp(_pixelsPerSecond, minZoom, maxZoom);
    }

    private void UpdateExtent()
    {
        var sv = EnsureScroll();
        var viewWidth = ViewportWidth();
        var contentWidth = Math.Max(viewWidth, _duration * _pixelsPerSecond);
        // Width is NaN until it is set once, and Math.Abs(NaN - contentWidth) is never greater than 0.5.
        if (double.IsFinite(contentWidth) && contentWidth > 0 && (double.IsNaN(Width) || Math.Abs(Width - contentWidth) > 0.5))
        {
            Width = contentWidth;
        }

        if (sv is not null && sv.HorizontalOffset > Math.Max(0, contentWidth - viewWidth))
        {
            sv.ScrollToHorizontalOffset(Math.Max(0, contentWidth - viewWidth));
        }
    }

    private void FollowPlayhead()
    {
        if (!_isPlaying || _dragMode != DragMode.None || !IsLoaded)
        {
            return;
        }

        var sv = _scroll;
        if (sv is null || sv.ViewportWidth <= 1)
        {
            return;
        }

        if (Mouse.Captured is Thumb or ScrollBar)
        {
            return;
        }

        var x = _position * _pixelsPerSecond;
        var left = sv.HorizontalOffset;
        var right = left + sv.ViewportWidth;
        if (x >= left + 4 && x <= right - 8)
        {
            return;
        }

        var target = Math.Max(0, x - sv.ViewportWidth * 0.15);
        sv.ScrollToHorizontalOffset(Math.Clamp(target, 0, Math.Max(0, sv.ScrollableWidth)));
    }

    private void EnsureScrubTimer()
    {
        if (_scrubTimer is not null)
        {
            return;
        }

        _scrubTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _scrubTimer.Tick += (_, _) =>
        {
            if (_dragMode != DragMode.Scrub)
            {
                _scrubTimer!.Stop();
                return;
            }

            // Keep ticking for the whole drag and emit only when the pointer moved. A brief mouse pause must not
            // stop future frame updates while the button stays down.
            if (!_hasPendingScrub)
            {
                return;
            }

            _hasPendingScrub = false;
            ScrubTimeChanged?.Invoke(this, _pendingScrubSeconds);
        };
    }

    private double SecondsFromX(double x)
    {
        if (_pixelsPerSecond <= 0.0001)
        {
            return 0;
        }

        var seconds = x / _pixelsPerSecond;
        return _duration > 0 ? Math.Clamp(seconds, 0, _duration) : Math.Max(0, seconds);
    }

    private double MainTrackTop => MainTrackTopFor(_layers.Count);

    private double LayerRowTop(int layerIndex) => LayerRowTopFor(layerIndex, _layers.Count);

    private Rect MainBarRect(EditorTimelineMain segment)
    {
        var top = MainTrackTop + MainLaneTopOffset;
        var bar = ClipRect(segment.StartSeconds, segment.EndSeconds, _pixelsPerSecond, top + 2, MainLaneHeight - 4);
        return bar;
    }

    private Rect ClipBarRect(EditorTimelineClip clip)
    {
        var top = MainTrackTop + ClipLaneTopOffset;
        return ClipRect(clip.StartSeconds, clip.EndSeconds, _pixelsPerSecond, top + 2, ClipLaneHeight - 4);
    }

    private Rect LayerBarRect(EditorTimelineLayer layer, int index)
    {
        var top = LayerRowTop(index);
        return ClipRect(layer.StartSeconds, layer.EndSeconds, _pixelsPerSecond, top + 4, LayerTrackHeight - 8);
    }

    private double ClipLaneTop => MainTrackTop + ClipLaneTopOffset;

    private double ClipLaneBottom => ClipLaneTop + ClipLaneHeight;

    private static Rect ClipRect(double start, double end, double pixelsPerSecond, double top, double height)
    {
        var x1 = start * pixelsPerSecond;
        var x2 = Math.Max(x1 + 2, end * pixelsPerSecond);
        return new Rect(x1, top, x2 - x1, height);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var sv = EnsureScroll();
        if (sv is null)
        {
            return;
        }

        // Shift + wheel scrolls sideways; every other wheel scroll zooms around the pointer position.
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var step = Math.Sign(e.Delta) * 144.0;
            sv.ScrollToHorizontalOffset(Math.Clamp(sv.HorizontalOffset + step, 0, Math.Max(0, sv.ScrollableWidth)));
            e.Handled = true;
            return;
        }

        var contentX = e.GetPosition(this).X;
        var anchorSeconds = SecondsFromX(contentX);
        var viewportX = contentX - sv.HorizontalOffset;
        var notches = e.Delta / 120.0;
        ZoomBy(Math.Pow(1.2, notches), anchorSeconds, viewportX);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_duration <= 0.01)
        {
            return;
        }

        var point = e.GetPosition(this);
        var x = point.X;
        var y = point.Y;
        for (var i = 0; i < _layers.Count; i++)
        {
            var layer = _layers[i];
            var top = LayerRowTop(i);
            if (y < top || y > top + LayerTrackHeight)
            {
                continue;
            }

            var bar = LayerBarRect(layer, i);
            if (x >= bar.Left - 2 && x <= bar.Right + 2)
            {
                LayerRightClicked?.Invoke(this, layer.Id);
                e.Handled = true;
                return;
            }
        }

        var mainTop = MainTrackTop;
        if (y >= mainTop + MainLaneTopOffset && y <= mainTop + MainLaneTopOffset + MainLaneHeight)
        {
            for (var i = _mainSegments.Count - 1; i >= 0; i--)
            {
                var segment = _mainSegments[i];
                var bar = MainBarRect(segment);
                if (x >= bar.Left - 2 && x <= bar.Right + 2)
                {
                    MainRightClicked?.Invoke(this, segment.Id);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (y >= ClipLaneTop && y <= ClipLaneBottom)
        {
            for (var i = _clips.Count - 1; i >= 0; i--)
            {
                var clip = _clips[i];
                var bar = ClipBarRect(clip);
                if (x >= bar.Left - 2 && x <= bar.Right + 2)
                {
                    ClipRightClicked?.Invoke(this, clip.Id);
                    e.Handled = true;
                    return;
                }
            }
        }

        EmptyRightClicked?.Invoke(this, SecondsFromX(x));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_duration <= 0.01)
        {
            return;
        }

        var point = e.GetPosition(this);
        var x = point.X;
        var y = point.Y;
        var seconds = SecondsFromX(x);
        var mainTop = MainTrackTop;

        // Clip In/Out handles are hit only on the ruler and clip lane, so they never block layer or main-video bars.
        var onHandleLane = (y >= RulerHeight - 2 && y <= RulerHeight + 2) || (y >= ClipLaneTop - 2 && y <= ClipLaneBottom + 2);
        if (onHandleLane)
        {
            if (_inPoint is { } inPoint && Math.Abs(x - inPoint * _pixelsPerSecond) <= HandleHitRadius)
            {
                _dragMode = DragMode.InHandle;
                _pressX = x;
                CaptureMouse();
                e.Handled = true;
                return;
            }

            if (_outPoint is { } outPoint && Math.Abs(x - outPoint * _pixelsPerSecond) <= HandleHitRadius)
            {
                _dragMode = DragMode.OutHandle;
                _pressX = x;
                CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // Layer tracks live above the main track. A click selects; a drag moves or trims the item.
        for (var i = 0; i < _layers.Count; i++)
        {
            var layer = _layers[i];
            var top = LayerRowTop(i);
            if (y < top || y > top + LayerTrackHeight)
            {
                continue;
            }

            var bar = LayerBarRect(layer, i);
            if (x < bar.Left - 2 || x > bar.Right + 2)
            {
                continue;
            }

            _dragId = layer.Id;
            _dragOriginalStart = layer.StartSeconds;
            _dragOriginalEnd = layer.EndSeconds;
            _pressX = x;
            _moved = false;
            LayerClicked?.Invoke(this, (layer.Id, e.ClickCount >= 2));

            if (Math.Abs(x - bar.Left) <= EdgeHitRadius)
            {
                _dragMode = DragMode.LayerTrimStart;
            }
            else if (Math.Abs(x - bar.Right) <= EdgeHitRadius)
            {
                _dragMode = DragMode.LayerTrimEnd;
            }
            else
            {
                _dragMode = DragMode.LayerMove;
            }

            CaptureMouse();
            e.Handled = true;
            return;
        }

        // Main-video lane: the source video parts. Click selects; drag slides or trims.
        if (y >= mainTop + MainLaneTopOffset && y <= mainTop + MainLaneTopOffset + MainLaneHeight)
        {
            for (var i = _mainSegments.Count - 1; i >= 0; i--)
            {
                var segment = _mainSegments[i];
                var bar = MainBarRect(segment);
                if (x < bar.Left - 2 || x > bar.Right + 2)
                {
                    continue;
                }

                _dragId = segment.Id;
                _dragOriginalStart = segment.StartSeconds;
                _dragOriginalEnd = segment.EndSeconds;
                _pressX = x;
                _moved = false;

                if (e.ClickCount >= 2)
                {
                    _dragMode = DragMode.None;
                    MainClicked?.Invoke(this, (segment.Id, true));
                    e.Handled = true;
                    return;
                }

                if (Math.Abs(x - bar.Left) <= EdgeHitRadius)
                {
                    _dragMode = DragMode.MainTrimStart;
                }
                else if (Math.Abs(x - bar.Right) <= EdgeHitRadius)
                {
                    _dragMode = DragMode.MainTrimEnd;
                }
                else
                {
                    _dragMode = DragMode.MainPending;
                }

                CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // Clip lane: saved clips first, then empty space for scrubbing.
        if (y >= ClipLaneTop && y <= ClipLaneBottom)
        {
            for (var i = _clips.Count - 1; i >= 0; i--)
            {
                var clip = _clips[i];
                var bar = ClipBarRect(clip);
                if (x < bar.Left - 2 || x > bar.Right + 2)
                {
                    continue;
                }

                _dragId = clip.Id;
                _dragOriginalStart = clip.StartSeconds;
                _dragOriginalEnd = clip.EndSeconds;
                _pressX = x;
                _moved = false;

                if (e.ClickCount >= 2)
                {
                    _dragMode = DragMode.None;
                    ClipClicked?.Invoke(this, (clip.Id, true));
                    e.Handled = true;
                    return;
                }

                if (Math.Abs(x - bar.Left) <= EdgeHitRadius)
                {
                    _dragMode = DragMode.ClipTrimStart;
                }
                else if (Math.Abs(x - bar.Right) <= EdgeHitRadius)
                {
                    _dragMode = DragMode.ClipTrimEnd;
                }
                else
                {
                    _dragMode = DragMode.ClipPending;
                }

                CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // The ruler only moves the playhead, so scrubbing there keeps the current clip, main-video or layer
        // selection. Only empty track-lane space clears the selection before the scrub starts.
        if (PressClearsSelection(y))
        {
            EmptyClicked?.Invoke(this, EventArgs.Empty);
        }

        BeginScrub(seconds, x);
        e.Handled = true;
    }

    private void BeginScrub(double seconds, double x)
    {
        _dragMode = DragMode.Scrub;
        _pressX = x;
        _scrubSeconds = seconds;
        _pendingScrubSeconds = seconds;
        _hasPendingScrub = true;
        _moved = false;
        _lastEdgeDragX = x;
        var sv = EnsureScroll();
        _dragViewportX = sv is null ? x : x - sv.HorizontalOffset;
        CaptureMouse();
        EnsureScrubTimer();
        _scrubTimer!.Start();
        ScrubTimeChanged?.Invoke(this, seconds);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        var x = point.X;
        var y = point.Y;
        if (_dragMode != DragMode.None)
        {
            // Pointer position is kept viewport-relative so auto-scroll moves the dragged item with the content.
            var sv = EnsureScroll();
            var offset = sv?.HorizontalOffset ?? 0;
            var viewportWidth = sv is { ViewportWidth: > 1 } ? sv.ViewportWidth : ActualWidth;
            _dragViewportX = x - offset;
            ApplyDragAt(ClampDragContentX(x, offset, viewportWidth));
            e.Handled = true;
            return;
        }

        // Hover time label and cursor feedback.
        var seconds = SecondsFromX(x);
        if (point.Y >= 0 && point.Y <= ActualHeight)
        {
            _hoverSeconds = seconds;
            Cursor = CursorForPoint(x, y);
            InvalidateVisual();
        }
    }

    /// <summary>Applies the active drag at a content X that has been clamped to the visible timeline edge.</summary>
    private void ApplyDragAt(double x)
    {
        var seconds = SecondsFromX(x);
        if (_dragMode == DragMode.InHandle || _dragMode == DragMode.OutHandle)
        {
            if (_dragMode == DragMode.InHandle)
            {
                InDragChanged?.Invoke(this, (seconds, false));
            }
            else
            {
                OutDragChanged?.Invoke(this, (seconds, false));
            }
        }
        else if (_dragMode is DragMode.ClipPending or DragMode.ClipMove)
        {
            if (_dragMode == DragMode.ClipPending)
            {
                if (Math.Abs(x - _pressX) <= 3)
                {
                    return;
                }

                _dragMode = DragMode.ClipMove;
            }

            var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
            var delta = (x - _pressX) / _pixelsPerSecond;
            var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _duration - length));
            ClipMoveChanged?.Invoke(this, (_dragId, newStart, false));
        }
        else if (_dragMode is DragMode.ClipTrimStart or DragMode.ClipTrimEnd)
        {
            var delta = (x - _pressX) / _pixelsPerSecond;
            if (_dragMode == DragMode.ClipTrimStart)
            {
                var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                ClipTrimStartChanged?.Invoke(this, (_dragId, newStart, false));
            }
            else
            {
                var newEnd = Math.Clamp(_dragOriginalEnd + delta, _dragOriginalStart + MinDragLength, _duration);
                ClipTrimEndChanged?.Invoke(this, (_dragId, newEnd, false));
            }
        }
        else if (_dragMode is DragMode.MainPending or DragMode.MainMove)
        {
            if (_dragMode == DragMode.MainPending)
            {
                if (Math.Abs(x - _pressX) <= 3)
                {
                    return;
                }

                _dragMode = DragMode.MainMove;
            }

            var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
            var delta = (x - _pressX) / _pixelsPerSecond;
            var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _duration - length));
            MainMoveChanged?.Invoke(this, (_dragId, newStart, false));
        }
        else if (_dragMode is DragMode.MainTrimStart or DragMode.MainTrimEnd)
        {
            var delta = (x - _pressX) / _pixelsPerSecond;
            if (_dragMode == DragMode.MainTrimStart)
            {
                var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                MainTrimStartChanged?.Invoke(this, (_dragId, newStart, false));
            }
            else
            {
                var newEnd = Math.Clamp(_dragOriginalEnd + delta, _dragOriginalStart + MinDragLength, _duration);
                MainTrimEndChanged?.Invoke(this, (_dragId, newEnd, false));
            }
        }
        else if (_dragMode is DragMode.LayerMove or DragMode.LayerTrimStart or DragMode.LayerTrimEnd)
        {
            if (_dragMode == DragMode.LayerMove && !_moved)
            {
                if (Math.Abs(x - _pressX) <= 3)
                {
                    return;
                }

                _moved = true;
            }

            var delta = (x - _pressX) / _pixelsPerSecond;
            if (_dragMode == DragMode.LayerMove)
            {
                var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
                var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _duration - length));
                LayerMoveChanged?.Invoke(this, (_dragId, newStart, false));
            }
            else if (_dragMode == DragMode.LayerTrimStart)
            {
                var newStart = Math.Clamp(_dragOriginalStart + delta, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                LayerTrimStartChanged?.Invoke(this, (_dragId, newStart, false));
            }
            else
            {
                var newEnd = Math.Clamp(_dragOriginalEnd + delta, _dragOriginalStart + MinDragLength, _duration);
                LayerTrimEndChanged?.Invoke(this, (_dragId, newEnd, false));
            }
        }
        else if (_dragMode == DragMode.Scrub)
        {
            _scrubSeconds = seconds;
            _pendingScrubSeconds = seconds;
            _hasPendingScrub = true;
            _moved = true;
            if (_scrubTimer is not null && !_scrubTimer.IsEnabled)
            {
                _scrubTimer.Start();
            }

            InvalidateVisual();
        }
        else
        {
            return;
        }

        _lastEdgeDragX = x;
        StartOrStopEdgeScroll();
    }

    private void StartOrStopEdgeScroll()
    {
        if (_dragMode == DragMode.None)
        {
            _edgeScrollTimer?.Stop();
            return;
        }

        var sv = EnsureScroll();
        if (sv is null || sv.ViewportWidth <= 1 || EdgeScrollSpeed(_dragViewportX, sv.ViewportWidth) == 0)
        {
            _edgeScrollTimer?.Stop();
            return;
        }

        EnsureEdgeScrollTimer();
        if (!_edgeScrollTimer!.IsEnabled)
        {
            _edgeScrollLastTicks = Environment.TickCount64;
            _edgeScrollTimer.Start();
        }
    }

    private void EnsureEdgeScrollTimer()
    {
        if (_edgeScrollTimer is not null)
        {
            return;
        }

        _edgeScrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(EdgeScrollIntervalMs) };
        _edgeScrollTimer.Tick += (_, _) => EdgeScrollTick();
    }

    private void EdgeScrollTick()
    {
        if (_dragMode == DragMode.None)
        {
            _edgeScrollTimer?.Stop();
            return;
        }

        var sv = EnsureScroll();
        if (sv is null || sv.ViewportWidth <= 1)
        {
            _edgeScrollTimer?.Stop();
            return;
        }

        var speed = EdgeScrollSpeed(_dragViewportX, sv.ViewportWidth);
        if (speed == 0)
        {
            _edgeScrollTimer?.Stop();
            return;
        }

        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - _edgeScrollLastTicks) / 1000.0, 0.0, 0.05);
        _edgeScrollLastTicks = now;
        var offset = sv.HorizontalOffset;
        var maxOffset = Math.Max(0, sv.ScrollableWidth);
        var next = Math.Clamp(offset + speed * dt, 0, maxOffset);
        if (Math.Abs(next - offset) > 0.01)
        {
            sv.ScrollToHorizontalOffset(next);
            offset = Math.Abs(sv.HorizontalOffset - next) > 0.5 ? next : sv.HorizontalOffset;
        }

        // A pointer held at the window edge stays pinned to the timeline edge while the content scrolls under it.
        var edgeX = ClampDragContentX(offset + _dragViewportX, offset, sv.ViewportWidth);
        if (_lastEdgeDragX is null || Math.Abs(edgeX - _lastEdgeDragX.Value) > 0.01)
        {
            ApplyDragAt(edgeX);
        }
    }

    private Cursor CursorForPoint(double x, double y)
    {
        var mainTop = MainTrackTop;
        var onHandleLane = (y >= RulerHeight - 2 && y <= RulerHeight + 2) || (y >= ClipLaneTop - 2 && y <= ClipLaneBottom + 2);
        if (onHandleLane)
        {
            if (_inPoint is { } inPoint && Math.Abs(x - inPoint * _pixelsPerSecond) <= HandleHitRadius)
            {
                return Cursors.SizeWE;
            }

            if (_outPoint is { } outPoint && Math.Abs(x - outPoint * _pixelsPerSecond) <= HandleHitRadius)
            {
                return Cursors.SizeWE;
            }
        }

        for (var i = 0; i < _layers.Count; i++)
        {
            var layer = _layers[i];
            var top = LayerRowTop(i);
            if (y < top || y > top + LayerTrackHeight)
            {
                continue;
            }

            var bar = LayerBarRect(layer, i);
            if (x >= bar.Left - 2 && x <= bar.Right + 2)
            {
                if (Math.Abs(x - bar.Left) <= EdgeHitRadius || Math.Abs(x - bar.Right) <= EdgeHitRadius)
                {
                    return Cursors.SizeWE;
                }

                return Cursors.SizeAll;
            }
        }

        if (y >= mainTop + MainLaneTopOffset && y <= mainTop + MainLaneTopOffset + MainLaneHeight)
        {
            for (var i = _mainSegments.Count - 1; i >= 0; i--)
            {
                var bar = MainBarRect(_mainSegments[i]);
                if (x >= bar.Left - 2 && x <= bar.Right + 2)
                {
                    if (Math.Abs(x - bar.Left) <= EdgeHitRadius || Math.Abs(x - bar.Right) <= EdgeHitRadius)
                    {
                        return Cursors.SizeWE;
                    }

                    return Cursors.SizeAll;
                }
            }
        }

        if (y >= ClipLaneTop && y <= ClipLaneBottom)
        {
            for (var i = _clips.Count - 1; i >= 0; i--)
            {
                var bar = ClipBarRect(_clips[i]);
                if (x >= bar.Left - 2 && x <= bar.Right + 2)
                {
                    if (Math.Abs(x - bar.Left) <= EdgeHitRadius || Math.Abs(x - bar.Right) <= EdgeHitRadius)
                    {
                        return Cursors.SizeWE;
                    }

                    return Cursors.SizeAll;
                }
            }
        }

        return Cursors.Hand;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverSeconds = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var rawX = e.GetPosition(this).X;
        var scroll = EnsureScroll();
        var scrollOffset = scroll?.HorizontalOffset ?? 0;
        var scrollViewport = scroll is { ViewportWidth: > 1 } ? scroll.ViewportWidth : ActualWidth;
        var x = ClampDragContentX(rawX, scrollOffset, scrollViewport);
        var seconds = SecondsFromX(x);

        switch (_dragMode)
        {
            case DragMode.InHandle:
                EndCapture();
                InDragChanged?.Invoke(this, (seconds, true));
                break;
            case DragMode.OutHandle:
                EndCapture();
                OutDragChanged?.Invoke(this, (seconds, true));
                break;
            case DragMode.ClipPending:
            {
                var id = _dragId;
                EndCapture();
                ClipClicked?.Invoke(this, (id, false));
                break;
            }
            case DragMode.ClipMove:
            {
                var id = _dragId;
                var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _duration - length));
                EndCapture();
                ClipMoveChanged?.Invoke(this, (id, newStart, true));
                break;
            }
            case DragMode.ClipTrimStart:
            {
                var id = _dragId;
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                EndCapture();
                ClipTrimStartChanged?.Invoke(this, (id, newStart, true));
                break;
            }
            case DragMode.ClipTrimEnd:
            {
                var id = _dragId;
                var newEnd = Math.Clamp(_dragOriginalEnd + (x - _pressX) / _pixelsPerSecond, _dragOriginalStart + MinDragLength, _duration);
                EndCapture();
                ClipTrimEndChanged?.Invoke(this, (id, newEnd, true));
                break;
            }
            case DragMode.MainPending:
            {
                var id = _dragId;
                EndCapture();
                MainClicked?.Invoke(this, (id, false));
                break;
            }
            case DragMode.MainMove:
            {
                var id = _dragId;
                var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _duration - length));
                EndCapture();
                MainMoveChanged?.Invoke(this, (id, newStart, true));
                break;
            }
            case DragMode.MainTrimStart:
            {
                var id = _dragId;
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                EndCapture();
                MainTrimStartChanged?.Invoke(this, (id, newStart, true));
                break;
            }
            case DragMode.MainTrimEnd:
            {
                var id = _dragId;
                var newEnd = Math.Clamp(_dragOriginalEnd + (x - _pressX) / _pixelsPerSecond, _dragOriginalStart + MinDragLength, _duration);
                EndCapture();
                MainTrimEndChanged?.Invoke(this, (id, newEnd, true));
                break;
            }
            case DragMode.LayerMove:
            {
                var id = _dragId;
                var moved = _moved;
                var length = Math.Max(MinDragLength, _dragOriginalEnd - _dragOriginalStart);
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _duration - length));
                EndCapture();
                if (moved)
                {
                    LayerMoveChanged?.Invoke(this, (id, newStart, true));
                }

                break;
            }
            case DragMode.LayerTrimStart:
            {
                var id = _dragId;
                var newStart = Math.Clamp(_dragOriginalStart + (x - _pressX) / _pixelsPerSecond, 0, Math.Max(0, _dragOriginalEnd - MinDragLength));
                EndCapture();
                LayerTrimStartChanged?.Invoke(this, (id, newStart, true));
                break;
            }
            case DragMode.LayerTrimEnd:
            {
                var id = _dragId;
                var newEnd = Math.Clamp(_dragOriginalEnd + (x - _pressX) / _pixelsPerSecond, _dragOriginalStart + MinDragLength, _duration);
                EndCapture();
                LayerTrimEndChanged?.Invoke(this, (id, newEnd, true));
                break;
            }
            case DragMode.Scrub:
                _scrubSeconds = seconds;
                EndCapture();
                ScrubCommitted?.Invoke(this, seconds);
                break;
        }

        if (_dragMode == DragMode.None)
        {
            e.Handled = true;
        }
    }

    private void EndCapture()
    {
        _dragMode = DragMode.None;
        _dragId = 0;
        _moved = false;
        _hasPendingScrub = false;
        _scrubTimer?.Stop();
        _edgeScrollTimer?.Stop();
        _lastEdgeDragX = null;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragMode == DragMode.None)
        {
            return;
        }

        var mode = _dragMode;
        if (mode == DragMode.Scrub)
        {
            // A quick capture loss ends the scrub where the pointer was last seen.
            var seconds = _scrubSeconds;
            EndCapture();
            ScrubCommitted?.Invoke(this, seconds);
            return;
        }

        if (mode is DragMode.ClipPending or DragMode.MainPending)
        {
            EndCapture();
            return;
        }

        EndCapture();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var sv = EnsureScroll();
        var viewLeft = sv?.HorizontalOffset ?? 0;
        var viewWidth = sv?.ViewportWidth ?? width;
        if (viewWidth <= 1)
        {
            viewWidth = width;
        }

        var viewRight = viewLeft + viewWidth;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(TrackBackBrush, null, new Rect(0, 0, width, height));

        // Ruler baseline.
        dc.DrawLine(new Pen(RailEdgeBrush, 1), new Point(0, RulerHeight - 0.5), new Point(width, RulerHeight - 0.5));

        // Ruler ticks and labels.
        var firstTime = sv is null ? 0 : Math.Max(0, (viewLeft / _pixelsPerSecond) - 1);
        var lastTime = _duration > 0 ? Math.Min(_duration, viewRight / _pixelsPerSecond + 1) : viewRight / _pixelsPerSecond;
        var interval = NiceIntervals[^1];
        foreach (var candidate in NiceIntervals)
        {
            if (candidate * _pixelsPerSecond >= 72)
            {
                interval = candidate;
                break;
            }
        }

        var tick = Math.Floor(firstTime / interval) * interval;
        var guard = 0;
        while (tick <= lastTime + interval && guard++ < 2000)
        {
            var x = tick * _pixelsPerSecond;
            if (x >= viewLeft - 40 && x <= viewRight + 40 && tick >= -0.0001)
            {
                dc.DrawLine(new Pen(LabelBrush, 1), new Point(x, RulerHeight - 6), new Point(x, RulerHeight - 1));
                var label = new FormattedText(FormatRulerLabel(Math.Max(0, tick), interval), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, LabelTypeface, 10.0, LabelBrush, pixelsPerDip);
                if (x + label.Width + 6 <= viewRight + 1)
                {
                    dc.DrawText(label, new Point(x + 3, 2));
                }
            }

            tick += interval;
        }

        // Chapter ticks.
        foreach (var chapter in _chapters)
        {
            if (!double.IsFinite(chapter.StartSeconds) || chapter.StartSeconds < 0 || (_duration > 0 && chapter.StartSeconds > _duration))
            {
                continue;
            }

            var x = chapter.StartSeconds * _pixelsPerSecond;
            if (x < viewLeft - 2 || x > viewRight + 2)
            {
                continue;
            }

            dc.DrawRectangle(ChapterBrush, null, new Rect(x - 0.75, RulerHeight - 4, 1.5, 5));
            dc.DrawRectangle(ChapterBrush, null, new Rect(x - 0.5, ClipLaneBottom - 2, 1, 2));
        }

        // Layer lanes, topmost layer first (the list draws bottom to top).
        for (var i = 0; i < _layers.Count; i++)
        {
            var layer = _layers[i];
            var top = LayerRowTop(i);
            var selected = _selectedLayerId == layer.Id;
            var lane = new Rect(0, top, width, LayerTrackHeight);
            dc.DrawRectangle(selected ? LaneSelectedBrush : LaneBackBrush, null, lane);
            dc.DrawLine(new Pen(RailEdgeBrush, 0.7), new Point(0, top + LayerTrackHeight + 1.5), new Point(width, top + LayerTrackHeight + 1.5));

            var bar = LayerBarRect(layer, i);
            if (bar.Right < viewLeft - 4 || bar.Left > viewRight + 4)
            {
                continue;
            }

            var (fill, edge) = layer.Kind switch
            {
                LayerKind.Video => (VideoFillBrush, VideoEdgeBrush),
                LayerKind.Audio => (AudioFillBrush, AudioEdgeBrush),
                _ => (TextFillBrush, TextEdgeBrush)
            };
            var disabled = layer.Kind == LayerKind.Audio ? layer.Muted : layer.Hidden;
            var empty = layer.Kind != LayerKind.Text && !layer.HasSource;
            dc.PushOpacity(disabled || empty ? 0.45 : 1.0);
            dc.DrawRoundedRectangle(fill, new Pen(selected ? SignalBrush : edge, selected ? 1.8 : 1.0), bar, 5, 5);

            // Trim grips.
            var gripPen = new Pen(selected ? PaperBrush : edge, 1.3);
            if (bar.Width >= 14)
            {
                dc.DrawLine(gripPen, new Point(bar.Left + 4, bar.Top + 6), new Point(bar.Left + 4, bar.Bottom - 6));
                dc.DrawLine(gripPen, new Point(bar.Right - 4, bar.Top + 6), new Point(bar.Right - 4, bar.Bottom - 6));
            }

            var textX = bar.Left + 9;
            var maxTextX = bar.Right - 8;
            if (maxTextX - textX > 20)
            {
                var suffix = empty ? " · empty" : disabled ? (layer.Kind == LayerKind.Audio ? " · muted" : " · hidden") : "";
                var nameText = new FormattedText(layer.Name + suffix, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    StrongTypeface, 10.5, PaperBrush, pixelsPerDip);
                dc.PushClip(new RectangleGeometry(new Rect(Math.Max(viewLeft, bar.Left), bar.Top, Math.Min(bar.Right, viewRight) - Math.Max(viewLeft, bar.Left), bar.Height)));
                dc.DrawText(nameText, new Point(textX, bar.Top + (bar.Height - nameText.Height) / 2.0));
                dc.Pop();
            }

            dc.Pop();
        }

        // Main track, top lane: the source video object. It is present from the start and can be trimmed,
        // moved and split like a layer bar.
        var mainTop = MainTrackTop;
        var mainLaneTop = mainTop + MainLaneTopOffset;
        var clipLaneTop = mainTop + ClipLaneTopOffset;
        dc.DrawRoundedRectangle(MainLaneBackBrush, new Pen(RailEdgeBrush, 1), new Rect(0, mainLaneTop, width, MainLaneHeight), 6, 6);

        if (_mainSegments.Count == 0)
        {
            var emptyMain = new FormattedText("Main video removed. Right-click the track to restore it.", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, LabelTypeface, 10.0, LabelBrush, pixelsPerDip);
            dc.PushClip(new RectangleGeometry(new Rect(0, mainLaneTop, width, MainLaneHeight)));
            dc.DrawText(emptyMain, new Point(Math.Max(viewLeft + 10, 10), mainLaneTop + (MainLaneHeight - emptyMain.Height) / 2.0));
            dc.Pop();
        }

        foreach (var segment in _mainSegments)
        {
            var selected = _selectedMainId == segment.Id;
            var bar = MainBarRect(segment);
            if (bar.Right < viewLeft - 4 || bar.Left > viewRight + 4)
            {
                continue;
            }

            dc.DrawRoundedRectangle(selected ? SignalWashBrush : MainFillBrush, new Pen(selected ? SignalBrush : MainEdgeBrush, selected ? 1.8 : 1.0), bar, 5, 5);
            var gripPen = new Pen(selected ? PaperBrush : MainEdgeBrush, 1.3);
            if (bar.Width >= 14)
            {
                dc.DrawLine(gripPen, new Point(bar.Left + 4, bar.Top + 5), new Point(bar.Left + 4, bar.Bottom - 5));
                dc.DrawLine(gripPen, new Point(bar.Right - 4, bar.Top + 5), new Point(bar.Right - 4, bar.Bottom - 5));
            }

            var maxTextX = bar.Right - 7;
            var textX = bar.Left + 8;
            if (maxTextX - textX > 16)
            {
                var name = _mainSegments.Count > 1
                    ? "Main video " + segment.Number.ToString(CultureInfo.InvariantCulture)
                    : "Main video";
                var label = new FormattedText(name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    StrongTypeface, 10.0, selected ? PaperBrush : PaperBrush, pixelsPerDip);
                dc.PushClip(new RectangleGeometry(new Rect(Math.Max(viewLeft, bar.Left), bar.Top, Math.Min(bar.Right, viewRight) - Math.Max(viewLeft, bar.Left), bar.Height)));
                dc.DrawText(label, new Point(textX, bar.Top + (bar.Height - label.Height) / 2.0));
                dc.Pop();
            }
        }

        // Main track, lower lane: saved clips made with the clip tool.
        dc.DrawRoundedRectangle(RailBrush, new Pen(RailEdgeBrush, 1), new Rect(0, clipLaneTop, width, ClipLaneHeight), 6, 6);

        // Working In/Out tint, only while a clip is selected.
        if (_inPoint is { } inP && _outPoint is { } outP && outP > inP)
        {
            var x1 = Math.Max(viewLeft - 4, inP * _pixelsPerSecond);
            var x2 = Math.Min(viewRight + 4, outP * _pixelsPerSecond);
            if (x2 > x1)
            {
                dc.DrawRectangle(SelectionTintBrush, null, new Rect(x1, clipLaneTop + 1, x2 - x1, ClipLaneHeight - 2));
            }
        }

        // Clip bars.
        foreach (var clip in _clips)
        {
            var selected = _selectedClipId == clip.Id;
            var bar = ClipBarRect(clip);
            if (bar.Right < viewLeft - 4 || bar.Left > viewRight + 4)
            {
                continue;
            }

            dc.DrawRoundedRectangle(selected ? SignalWashBrush : ClipBrush, new Pen(selected ? SignalBrush : ClipEdgeBrush, selected ? 1.8 : 1.0), bar, 5, 5);
            var maxTextX = bar.Right - 6;
            var textX = bar.Left + 8;
            if (maxTextX - textX > 16)
            {
                var text = new FormattedText("Clip " + clip.Number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, StrongTypeface, 9.8, selected ? PaperBrush : LabelStrongBrush, pixelsPerDip);
                dc.PushClip(new RectangleGeometry(new Rect(Math.Max(viewLeft, bar.Left), bar.Top, Math.Min(bar.Right, viewRight) - Math.Max(viewLeft, bar.Left), bar.Height)));
                dc.DrawText(text, new Point(textX, bar.Top + (bar.Height - text.Height) / 2.0));
                dc.Pop();
            }
        }

        // Empty clip lane invitation.
        if (_clips.Count == 0 && _dragMode != DragMode.Scrub)
        {
            var empty = new FormattedText("No clips — open the clip tool and press New clip.", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, LabelTypeface, 10.0, LabelBrush, pixelsPerDip);
            dc.PushClip(new RectangleGeometry(new Rect(0, clipLaneTop, width, ClipLaneHeight)));
            dc.DrawText(empty, new Point(Math.Max(viewLeft + 10, 10), clipLaneTop + (ClipLaneHeight - empty.Height) / 2.0));
            dc.Pop();
        }

        // In/Out boundary handles for the selected clip.
        DrawRangeHandle(dc, _inPoint, clipLaneTop, ClipLaneHeight);
        DrawRangeHandle(dc, _outPoint, clipLaneTop, ClipLaneHeight);

        // Playhead spans the ruler and every track.
        var position = _dragMode == DragMode.Scrub ? _scrubSeconds : _position;
        var px = position * _pixelsPerSecond;
        if (px >= viewLeft - 6 && px <= viewRight + 6)
        {
            var pen = new Pen(SignalBrush, 1.6);
            dc.DrawLine(pen, new Point(px, 0), new Point(px, height - 1));
            var grip = new StreamGeometry();
            using (var ctx = grip.Open())
            {
                ctx.BeginFigure(new Point(px - 5, 0), true, true);
                ctx.LineTo(new Point(px + 5, 0), true, false);
                ctx.LineTo(new Point(px + 5, 6), true, false);
                ctx.LineTo(new Point(px, 11), true, false);
                ctx.LineTo(new Point(px - 5, 6), true, false);
            }

            grip.Freeze();
            dc.DrawGeometry(SignalBrush, null, grip);
        }

        // Hover / scrub time label.
        double? labelSeconds = null;
        double labelX = 0;
        if (_dragMode == DragMode.Scrub)
        {
            labelSeconds = _scrubSeconds;
            labelX = _scrubSeconds * _pixelsPerSecond;
        }
        else if (_hoverSeconds is { } hover && _dragMode == DragMode.None)
        {
            labelSeconds = hover;
            labelX = hover * _pixelsPerSecond;
        }

        if (labelSeconds is { } time)
        {
            var text = new FormattedText(FormatTimecode(time), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                LabelTypeface, 10.5, PaperBrush, pixelsPerDip);
            var boxWidth = text.Width + 12;
            var boxX = Math.Clamp(labelX + 10, viewLeft + 4, Math.Max(viewLeft + 4, viewRight - boxWidth - 4));
            var boxY = RulerHeight + 12;
            dc.DrawRoundedRectangle(LabelBackBrush, new Pen(RailEdgeBrush, 1), new Rect(boxX, boxY, boxWidth, text.Height + 8), 4, 4);
            dc.DrawText(text, new Point(boxX + 6, boxY + 4));
        }
    }

    private void DrawRangeHandle(DrawingContext dc, double? seconds, double laneTop, double laneHeight)
    {
        if (seconds is not { } value || !double.IsFinite(value) || _pixelsPerSecond <= 0)
        {
            return;
        }

        var x = value * _pixelsPerSecond;
        var pen = new Pen(PaperBrush, 1.5);
        // Handles sit on the ruler tick and inside the clip lane only, so they never draw over layer or main-video bars.
        dc.DrawLine(pen, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
        dc.DrawLine(pen, new Point(x, laneTop), new Point(x, laneTop + laneHeight + 2));
        dc.DrawRoundedRectangle(PaperBrush, new Pen(SignalBrush, 1.2), new Rect(x - 3.5, laneTop + 2, 7, laneHeight - 4), 3, 3);
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
