using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>
/// A thin read-only bar that shows which parts of the timeline are held in the RAM cache.
/// The track is dark grey and each cached range is drawn in white, with gaps left empty.
/// </summary>
public sealed class BufferBar : FrameworkElement
{
    private const double SidePadding = 7.0;
    private const double BarHeight = 3.0;

    private static SolidColorBrush TrackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x22, 0x2A)));
    private static SolidColorBrush FillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)));

    static BufferBar()
    {
        ApplyPalette();
        ThemeManager.Changed += ApplyPalette;
    }

    /// <summary>Reads the active theme colors for the track and the loaded fill.</summary>
    public static void ApplyPalette()
    {
        var palette = ThemeManager.Palette;
        TrackBrush = Freeze(new SolidColorBrush(palette.Graphite));
        FillBrush = Freeze(new SolidColorBrush(palette.Fog));
    }

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BufferBar),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RangesProperty = DependencyProperty.Register(
        nameof(Ranges), typeof(IReadOnlyList<BufferRange>), typeof(BufferBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(BufferBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public BufferBar()
    {
        IsHitTestVisible = false;
        Focusable = false;
        Height = 5;
        MinHeight = 5;
        SnapsToDevicePixels = true;
        ToolTip = "Loaded in RAM";
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public IReadOnlyList<BufferRange>? Ranges
    {
        get => (IReadOnlyList<BufferRange>?)GetValue(RangesProperty);
        set => SetValue(RangesProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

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
        var top = centerY - BarHeight / 2.0;

        drawingContext.DrawRoundedRectangle(TrackBrush, null, new Rect(railLeft, top, railWidth, BarHeight), BarHeight / 2.0, BarHeight / 2.0);
        if (!IsActive)
        {
            return;
        }

        var ranges = Ranges;
        if (ranges is null || ranges.Count == 0)
        {
            return;
        }

        var maximum = Math.Max(1e-6, Maximum);
        foreach (var range in ranges)
        {
            var start = Math.Clamp(range.Start, 0, maximum);
            var end = Math.Clamp(range.End, 0, maximum);
            if (end <= start)
            {
                continue;
            }

            var left = railLeft + railWidth * (start / maximum);
            var fillWidth = railWidth * ((end - start) / maximum);
            if (fillWidth > 0.5)
            {
                drawingContext.DrawRoundedRectangle(FillBrush, null, new Rect(left, top, fillWidth, BarHeight), BarHeight / 2.0, BarHeight / 2.0);
            }
        }
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
