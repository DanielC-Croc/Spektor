using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>
/// Subtitle timing lane under the seek bar. Shows the active subtitle file as cue blocks and lets
/// the user drag them to change the subtitle delay (80 px per second, 0.05 s steps, ±600 s).
/// </summary>
public sealed class SubtitleLane : FrameworkElement
{
    public const double PreferredHeight = 18.0;

    private static SolidColorBrush RailBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2A, 0x33)));
    private static SolidColorBrush CueBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0x57, 0x6A)));
    private static SolidColorBrush CueDraggingBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6C, 0x7A, 0x8E)));
    private static SolidColorBrush SignalLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xBA, 0x98, 0xFF)));
    private static SolidColorBrush LabelBackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, 0x10, 0x12, 0x16)));

    static SubtitleLane()
    {
        ApplyPalette();
        ThemeManager.Changed += ApplyPalette;
    }

    /// <summary>Reads the active theme colors for the subtitle lane.</summary>
    public static void ApplyPalette()
    {
        var palette = ThemeManager.Palette;
        RailBrush = Freeze(new SolidColorBrush(palette.Slate));
        CueBrush = Freeze(new SolidColorBrush(palette.SlateBright));
        CueDraggingBrush = Freeze(new SolidColorBrush(palette.Ash));
        SignalLightBrush = Freeze(new SolidColorBrush(ThemeAccent.Current));
        // The label pill follows the panel color: dark pill with bright accent text in dark mode, light pill with dark accent text in light mode.
        LabelBackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF2, palette.Carbon.R, palette.Carbon.G, palette.Carbon.B)));
    }
    private static readonly Typeface LabelTypeface = new(new FontFamily("Consolas, Cascadia Mono"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private IReadOnlyList<SubtitleCue> _cues = Array.Empty<SubtitleCue>();
    private double _delaySeconds;
    private double _duration;

    private bool _dragging;
    private double _startX;
    private double _baseDelay;
    private double _currentDelay;
    private bool _changed;

    public SubtitleLane()
    {
        Focusable = false;
        Cursor = Cursors.SizeWE;
        Height = PreferredHeight;
        SnapsToDevicePixels = true;
    }

    public event EventHandler<(double Delay, bool Final)>? DelayChangeRequested;
    public event EventHandler? DelayResetRequested;

    public bool IsDragging => _dragging;

    public IReadOnlyList<SubtitleCue> Cues
    {
        get => _cues;
        set
        {
            _cues = value ?? Array.Empty<SubtitleCue>();
            InvalidateVisual();
        }
    }

    public double DelaySeconds
    {
        get => _delaySeconds;
        set
        {
            _delaySeconds = value;
            UpdateTooltip();
            InvalidateVisual();
        }
    }

    public double Duration
    {
        get => _duration;
        set
        {
            _duration = Math.Max(0, value);
            InvalidateVisual();
        }
    }

    /// <summary>Esc during a drag: restore the starting delay with one request and release the mouse.</summary>
    public bool CancelDrag()
    {
        if (!_dragging)
        {
            return false;
        }

        _dragging = false;
        _changed = false;
        _currentDelay = _baseDelay;
        DelaySeconds = _baseDelay;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();
        DelayChangeRequested?.Invoke(this, (_baseDelay, true));
        return true;
    }

    private void UpdateTooltip()
    {
        var value = Math.Abs(DelaySeconds) < 0.005 ? 0.0 : DelaySeconds;
        var text = value == 0
            ? "Subtitle delay 0.00 s. Drag to change, double-click to reset."
            : string.Create(CultureInfo.InvariantCulture, $"Subtitle delay {(value > 0 ? "+" : "−")}{Math.Abs(value):0.00} s. Drag to change, double-click to reset.");
        ToolTip = text;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 2 || height <= 1)
        {
            return;
        }

        // A transparent fill makes the whole lane hit-testable.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var railTop = height - 4;
        dc.DrawRoundedRectangle(RailBrush, null, new Rect(0, railTop, width, 2.5), 1.25, 1.25);

        if (_cues.Count > 0 && _duration > 0.05)
        {
            var brush = _dragging || _changed ? CueDraggingBrush : CueBrush;
            var blockTop = 3;
            var blockHeight = Math.Max(4, height - 8);
            foreach (var cue in _cues)
            {
                var start = cue.StartSeconds + DelaySeconds;
                var end = cue.EndSeconds + DelaySeconds;
                if (end <= 0 || start >= _duration)
                {
                    continue;
                }

                start = Math.Max(0, start);
                end = Math.Min(_duration, end);
                if (end <= start)
                {
                    continue;
                }

                var x1 = start / _duration * width;
                var x2 = end / _duration * width;
                var blockWidth = Math.Max(1.5, x2 - x1);
                if (x1 > width || x1 + blockWidth < 0)
                {
                    continue;
                }

                dc.DrawRoundedRectangle(brush, null, new Rect(x1, blockTop, blockWidth, blockHeight), 2, 2);
            }
        }

        if (_dragging || Math.Abs(DelaySeconds) >= 0.005)
        {
            var value = _dragging && Math.Abs(DelaySeconds) < 0.005 ? 0.0 : DelaySeconds;
            var text = Math.Abs(value) < 0.005
                ? "CC 0.00 s"
                : string.Create(CultureInfo.InvariantCulture, $"CC {(value > 0 ? "+" : "−")}{Math.Abs(value):0.00} s");
            var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, 10.0, SignalLightBrush, pixelsPerDip);
            var boxWidth = formatted.Width + 10;
            var boxX = Math.Max(0, width - boxWidth);
            dc.DrawRoundedRectangle(LabelBackBrush, null, new Rect(boxX, 0, boxWidth, height - 2), 3, 3);
            dc.DrawText(formatted, new Point(boxX + 5, Math.Max(0, (height - 2 - formatted.Height) / 2.0)));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount >= 2)
        {
            _dragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            DelayResetRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        _dragging = true;
        _changed = false;
        _startX = e.GetPosition(this).X;
        _baseDelay = DelaySeconds;
        _currentDelay = DelaySeconds;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }

        var dx = e.GetPosition(this).X - _startX;
        var next = SubtitleLaneMath.RoundDelay(_baseDelay, dx);
        if (Math.Abs(next - _currentDelay) < 0.0001)
        {
            return;
        }

        _currentDelay = next;
        _changed = true;
        DelaySeconds = next;
        DelayChangeRequested?.Invoke(this, (next, false));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging)
        {
            FinishDrag();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragging)
        {
            _dragging = false;
            _changed = false;
            InvalidateVisual();
        }
    }

    private void FinishDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        var final = _currentDelay;
        var changed = _changed;
        _changed = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();
        if (changed || Math.Abs(final - _baseDelay) > 0.0001)
        {
            DelayChangeRequested?.Invoke(this, (final, true));
        }
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
