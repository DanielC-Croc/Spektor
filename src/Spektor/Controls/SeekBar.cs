using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Controls;

public sealed class SeekBarEventArgs : EventArgs
{
    public SeekBarEventArgs(double seconds)
    {
        Seconds = seconds;
    }

    public double Seconds { get; }
}

/// <summary>
/// A custom-drawn seek bar. It paints the whole rail, the buffered-ahead range in cool grey,
/// the played range in the purple signal color, and a warm thumb. Drag preview is local; a seek commits on release.
/// </summary>
public sealed class SeekBar : FrameworkElement
{
    private const double SidePadding = 7.0;
    private const double RailHeight = 4.0;

    // How close (in pixels) the pointer must be to a chapter tick to show that chapter's name.
    private const double ChapterHitTolerance = 6.0;

    private static SolidColorBrush RailBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x33)));
    private static SolidColorBrush RailInactiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x1F, 0x26)));
    private static SolidColorBrush BufferedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x48, 0x52, 0x62)));
    private static SolidColorBrush PlayedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA7, 0x7B, 0xFF)));
    private static SolidColorBrush ThumbBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)));
    private static SolidColorBrush SignalBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA7, 0x7B, 0xFF)));

    static SeekBar()
    {
        ApplyPalette();
        ThemeManager.Changed += ApplyPalette;
    }

    /// <summary>Reads the active theme colors for the rail, buffered track and thumb.</summary>
    public static void ApplyPalette()
    {
        var palette = ThemeManager.Palette;
        RailBrush = Freeze(new SolidColorBrush(palette.Slate));
        RailInactiveBrush = Freeze(new SolidColorBrush(palette.Graphite));
        BufferedBrush = Freeze(new SolidColorBrush(palette.SlateBright));
        ThumbBrush = Freeze(new SolidColorBrush(palette.Paper));
        HoverRailBrush = Freeze(new SolidColorBrush(palette.SlateBright));
        ChapterTickBrush = Freeze(new SolidColorBrush(palette.Ash));
        PaperBrush = Freeze(new SolidColorBrush(palette.Paper));
        // ThemeManager.Apply updates the accent before it raises Changed, so live previews recolor the fill too.
        var accent = ThemeAccent.Current;
        PlayedBrush = Freeze(new SolidColorBrush(accent));
        SignalBrush = Freeze(new SolidColorBrush(accent));
        LoopFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, accent.R, accent.G, accent.B)));
    }

    /// <summary>Recolors the progress fill, thumb ring and loop range to the global accent color.</summary>
    public void ApplyAccent(Color accent)
    {
        PlayedBrush = Freeze(new SolidColorBrush(accent));
        SignalBrush = Freeze(new SolidColorBrush(accent));
        LoopFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, accent.R, accent.G, accent.B)));
        InvalidateVisual();
    }
    private static SolidColorBrush HoverRailBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x30, 0x37, 0x43)));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, OnValueChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(SeekBar),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, OnMaximumChanged));

    public static readonly DependencyProperty BufferedEndProperty = DependencyProperty.Register(
        nameof(BufferedEnd), typeof(double), typeof(SeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BufferedRangesProperty = DependencyProperty.Register(
        nameof(BufferedRanges), typeof(IReadOnlyList<BufferRange>), typeof(SeekBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(SeekBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LoopAProperty = DependencyProperty.Register(
        nameof(LoopA), typeof(double?), typeof(SeekBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LoopBProperty = DependencyProperty.Register(
        nameof(LoopB), typeof(double?), typeof(SeekBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ChaptersProperty = DependencyProperty.Register(
        nameof(Chapters), typeof(IReadOnlyList<MediaChapter>), typeof(SeekBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowHoverTimeTooltipProperty = DependencyProperty.Register(
        nameof(ShowHoverTimeTooltip), typeof(bool), typeof(SeekBar),
        new FrameworkPropertyMetadata(true));

    private static SolidColorBrush ChapterTickBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0x87, 0x97)));
    private static SolidColorBrush LoopFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0x7A, 0x18)));
    private static SolidColorBrush PaperBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)));

    private bool _isDragging;
    private bool _isHovering;
    private double _dragValue;
    private MediaChapter? _hoverChapter;

    public SeekBar()
    {
        Focusable = true;
        Cursor = Cursors.Hand;
        MinHeight = 28;
        Height = 28;
        SnapsToDevicePixels = false;
        ToolTipService.SetInitialShowDelay(this, 120);
        ToolTipService.SetShowDuration(this, 60000);
        ToolTipService.SetBetweenShowDelay(this, 0);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double BufferedEnd
    {
        get => (double)GetValue(BufferedEndProperty);
        set => SetValue(BufferedEndProperty, value);
    }

    /// <summary>Loaded-in-RAM time ranges. Each range gets its own grey segment, with gaps left dark.</summary>
    public IReadOnlyList<BufferRange>? BufferedRanges
    {
        get => (IReadOnlyList<BufferRange>?)GetValue(BufferedRangesProperty);
        set => SetValue(BufferedRangesProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public double? LoopA
    {
        get => (double?)GetValue(LoopAProperty);
        set => SetValue(LoopAProperty, value);
    }

    public double? LoopB
    {
        get => (double?)GetValue(LoopBProperty);
        set => SetValue(LoopBProperty, value);
    }

    public IReadOnlyList<MediaChapter>? Chapters
    {
        get => (IReadOnlyList<MediaChapter>?)GetValue(ChaptersProperty);
        set => SetValue(ChaptersProperty, value);
    }

    public bool ShowHoverTimeTooltip
    {
        get => (bool)GetValue(ShowHoverTimeTooltipProperty);
        set => SetValue(ShowHoverTimeTooltipProperty, value);
    }

    public bool IsDragging => _isDragging;

    public double DisplayValue => _isDragging ? _dragValue : Value;

    public event EventHandler<SeekBarEventArgs>? ScrubPreview;
    public event EventHandler<SeekBarEventArgs>? SeekRequested;
    public event EventHandler? ScrubStarted;
    public event EventHandler? ScrubEnded;
    public event EventHandler<SeekBarEventArgs?>? HoverTimeChanged;

    /// <summary>Raised with the chapter whose tick is under the pointer, or null when none is near.</summary>
    public event EventHandler<MediaChapter?>? HoverChapterChanged;

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= SidePadding * 2 || height <= 0)
        {
            return;
        }

        var railLeft = SidePadding;
        var railWidth = width - SidePadding * 2;
        var centerY = Math.Round(height / 2.0);
        var railTop = centerY - RailHeight / 2.0;

        // Base rail.
        DrawRoundedSegment(drawingContext, IsActive ? RailBrush : RailInactiveBrush, railLeft, railTop, railWidth, RailHeight, RailHeight / 2.0);
        if (!IsActive)
        {
            return;
        }

        var maximum = Math.Max(1e-6, Maximum);
        var current = Math.Clamp(DisplayValue, 0, maximum);

        // Cached ranges: the cool-grey rail behind the played range. A big seek leaves an empty gap.
        var bufferedRanges = BufferedRanges;
        if (bufferedRanges is { Count: > 0 })
        {
            foreach (var range in bufferedRanges)
            {
                var start = Math.Clamp(range.Start, 0, maximum);
                var end = Math.Clamp(range.End, 0, maximum);
                if (end <= start)
                {
                    continue;
                }

                var rangeLeft = railLeft + railWidth * (start / maximum);
                var rangeWidth = railWidth * ((end - start) / maximum);
                if (rangeWidth > 0.5)
                {
                    DrawRoundedSegment(drawingContext, BufferedBrush, rangeLeft, railTop, rangeWidth, RailHeight, RailHeight / 2.0);
                }
            }
        }
        else
        {
            var buffered = Math.Clamp(Math.Max(BufferedEnd, current), 0, maximum);
            var bufferedWidth = railWidth * (buffered / maximum);
            if (bufferedWidth > 0.5)
            {
                DrawRoundedSegment(drawingContext, BufferedBrush, railLeft, railTop, bufferedWidth, RailHeight, RailHeight / 2.0);
            }
        }

        // Played range in the signal color.
        var playedWidth = railWidth * (current / maximum);
        if (playedWidth > 0.5)
        {
            DrawRoundedSegment(drawingContext, PlayedBrush, railLeft, railTop, playedWidth, RailHeight, RailHeight / 2.0);
        }

        DrawChapters(drawingContext, railLeft, railWidth, centerY, maximum);
        DrawLoop(drawingContext, railLeft, railWidth, centerY, railTop, maximum);

        // Thumb.
        var thumbX = railLeft + railWidth * (current / maximum);
        var active = _isDragging || _isHovering;
        if (active)
        {
            drawingContext.DrawEllipse(null, new Pen(SignalBrush, 1.5), new Point(thumbX, centerY), 7.5, 7.5);
        }

        drawingContext.DrawEllipse(ThumbBrush, null, new Point(thumbX, centerY), active ? 5.2 : 4.0, active ? 5.2 : 4.0);
    }

    private void DrawChapters(DrawingContext dc, double railLeft, double railWidth, double centerY, double maximum)
    {
        var chapters = Chapters;
        if (chapters is null || chapters.Count == 0)
        {
            return;
        }

        foreach (var chapter in chapters)
        {
            if (!double.IsFinite(chapter.StartSeconds) || chapter.StartSeconds <= 0 || chapter.StartSeconds >= maximum)
            {
                continue;
            }

            var x = railLeft + railWidth * (chapter.StartSeconds / maximum);
            dc.DrawRectangle(ChapterTickBrush, null, new Rect(x - 0.75, centerY - 7, 1.5, 14));
        }
    }

    private void DrawLoop(DrawingContext dc, double railLeft, double railWidth, double centerY, double railTop, double maximum)
    {
        var a = LoopA;
        var b = LoopB;
        if (a is null && b is null)
        {
            return;
        }

        if (a is { } startA && b is { } endB && endB > startA)
        {
            var x1 = railLeft + railWidth * (Math.Clamp(startA, 0, maximum) / maximum);
            var x2 = railLeft + railWidth * (Math.Clamp(endB, 0, maximum) / maximum);
            if (x2 - x1 > 0.5)
            {
                dc.DrawRectangle(LoopFillBrush, null, new Rect(x1, railTop, x2 - x1, RailHeight));
            }
        }

        var pen = new Pen(PaperBrush, 1.6);
        var typeface = new Typeface("Segoe UI, Segoe UI Variable Text");
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawMarker(dc, pen, typeface, pixelsPerDip, railLeft, railWidth, centerY, maximum, a, "A");
        DrawMarker(dc, pen, typeface, pixelsPerDip, railLeft, railWidth, centerY, maximum, b, "B");
    }

    private static void DrawMarker(DrawingContext dc, Pen pen, Typeface typeface, double pixelsPerDip, double railLeft, double railWidth, double centerY, double maximum, double? value, string label)
    {
        if (value is not { } time || !double.IsFinite(time))
        {
            return;
        }

        var x = railLeft + railWidth * (Math.Clamp(time, 0, maximum) / maximum);
        dc.DrawLine(pen, new Point(x, centerY - 8), new Point(x, centerY + 8));
        var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.0, PaperBrush, pixelsPerDip);
        var textX = Math.Clamp(x - text.Width / 2.0, 0, Math.Max(0, railLeft * 2 + railWidth - text.Width));
        dc.DrawText(text, new Point(textX, Math.Max(0, centerY - 20)));
    }

    private static void DrawRoundedSegment(DrawingContext dc, Brush brush, double x, double y, double width, double height, double radius)
    {
        var geometry = new RectangleGeometry(new Rect(x, y, Math.Max(0.1, width), height), radius, radius);
        dc.DrawGeometry(brush, null, geometry);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovering = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovering = false;
        if (!_isDragging)
        {
            ToolTip = null;
        }

        ClearHoverChapter();
        InvalidateVisual();
        HoverTimeChanged?.Invoke(this, null);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsActive)
        {
            return;
        }

        var position = e.GetPosition(this);
        var seconds = SecondsFromX(position.X);

        if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
        {
            _dragValue = seconds;
            ClearHoverChapter();
            if (ShowHoverTimeTooltip)
            {
                ToolTip = FormatTooltip(seconds);
            }

            ScrubPreview?.Invoke(this, new SeekBarEventArgs(seconds));
            InvalidateVisual();
        }
        else
        {
            var hoverSeconds = SecondsFromX(position.X);
            var railWidth = Math.Max(1, ActualWidth - SidePadding * 2);
            var chapter = ChapterHitTest.FindNear(Chapters, position.X, SidePadding, railWidth, Math.Max(0, Maximum), ChapterHitTolerance);
            if (!Equals(_hoverChapter, chapter))
            {
                _hoverChapter = chapter;
                HoverChapterChanged?.Invoke(this, chapter);
            }

            // Near a chapter tick the native tooltip names the chapter; elsewhere it shows the time.
            ToolTip = ShowHoverTimeTooltip
                ? (chapter is not null && !string.IsNullOrWhiteSpace(chapter.Title) ? chapter.Title : FormatTooltip(hoverSeconds))
                : null;
            HoverTimeChanged?.Invoke(this, new SeekBarEventArgs(hoverSeconds));
        }
    }

    /// <summary>Clears the hovered chapter without moving the pointer, so the next hover reports it again.</summary>
    public void ResetHoverChapter() => ClearHoverChapter();

    private void ClearHoverChapter()
    {
        if (_hoverChapter is not null)
        {
            _hoverChapter = null;
            HoverChapterChanged?.Invoke(this, null);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsActive)
        {
            return;
        }

        Focus();
        CaptureMouse();
        _isDragging = true;
        _dragValue = SecondsFromX(e.GetPosition(this).X);
        ClearHoverChapter();
        ToolTip = FormatTooltip(_dragValue);
        ScrubStarted?.Invoke(this, EventArgs.Empty);
        ScrubPreview?.Invoke(this, new SeekBarEventArgs(_dragValue));
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging)
        {
            return;
        }

        var finalSeconds = SecondsFromX(e.GetPosition(this).X);
        _isDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();
        ScrubPreview?.Invoke(this, new SeekBarEventArgs(finalSeconds));
        ScrubEnded?.Invoke(this, EventArgs.Empty);
        SeekRequested?.Invoke(this, new SeekBarEventArgs(finalSeconds));
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isDragging)
        {
            _isDragging = false;
            InvalidateVisual();
            ScrubEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private double SecondsFromX(double x)
    {
        var railWidth = Math.Max(1, ActualWidth - SidePadding * 2);
        var ratio = Math.Clamp((x - SidePadding) / railWidth, 0.0, 1.0);
        return ratio * Math.Max(0, Maximum);
    }

    private string FormatTooltip(double seconds)
    {
        var total = Math.Max(0, (long)Math.Floor(seconds));
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}");
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((SeekBar)d).InvalidateVisual();
    }

    private static void OnMaximumChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((SeekBar)d).InvalidateVisual();
    }

    private static void OnChaptersChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((SeekBar)d).InvalidateVisual();
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
