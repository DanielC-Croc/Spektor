using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Controls;

/// <summary>
/// Interactive crop box drawn over the video in a transparent popup. Shows a dimmed outside area,
/// an orange border, eight handles and rule-of-thirds lines. Pointer positions map to source pixels.
/// </summary>
public sealed class CropOverlay : FrameworkElement
{
    private static readonly SolidColorBrush DimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00)));
    private static SolidColorBrush SignalBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x18)));
    private static readonly SolidColorBrush PaperBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)));
    private static readonly SolidColorBrush InkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)));
    private static Pen BorderPen = FreezePen(new Pen(SignalBrush, 1.6));
    private static readonly Pen ThirdsPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), 1));
    private static Pen HandlePen = FreezePen(new Pen(SignalBrush, 1.2));

    /// <summary>Recolors the crop border and handles to the global accent color.</summary>
    public void ApplyAccent(Color accent)
    {
        SignalBrush = Freeze(new SolidColorBrush(accent));
        BorderPen = FreezePen(new Pen(SignalBrush, 1.6));
        HandlePen = FreezePen(new Pen(SignalBrush, 1.2));
        InvalidateVisual();
    }

    private CropSettings _crop = new(CropAspect.Free, CropFraming.Crop, default);
    private int _sourceWidth;
    private int _sourceHeight;

    private CropHandle _dragHandle = CropHandle.None;
    private CropBox _startBox;
    private Point _startPointer;

    public CropOverlay()
    {
        Focusable = false;
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public event EventHandler<(CropBox Box, bool Final)>? BoxChangeRequested;

    public CropSettings Crop
    {
        get => _crop;
        set
        {
            _crop = value;
            InvalidateVisual();
        }
    }

    public int SourceWidth
    {
        get => _sourceWidth;
        set
        {
            _sourceWidth = Math.Max(2, value);
            InvalidateVisual();
        }
    }

    public int SourceHeight
    {
        get => _sourceHeight;
        set
        {
            _sourceHeight = Math.Max(2, value);
            InvalidateVisual();
        }
    }

    public bool IsDragging => _dragHandle != CropHandle.None;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 1 || height <= 1 || _sourceWidth <= 1 || _sourceHeight <= 1)
        {
            return;
        }

        // A transparent fill makes the whole overlay hit-testable.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var box = _crop.Box;
        var rx = width / _sourceWidth;
        var ry = height / _sourceHeight;
        var left = Math.Clamp(box.X * rx, 0, width);
        var top = Math.Clamp(box.Y * ry, 0, height);
        var right = Math.Clamp(box.Right * rx, 0, width);
        var bottom = Math.Clamp(box.Bottom * ry, 0, height);
        if (right - left < 2 || bottom - top < 2)
        {
            return;
        }

        // Dim outside the box.
        dc.DrawRectangle(DimBrush, null, new Rect(0, 0, width, Math.Max(0, top)));
        dc.DrawRectangle(DimBrush, null, new Rect(0, bottom, width, Math.Max(0, height - bottom)));
        dc.DrawRectangle(DimBrush, null, new Rect(0, top, Math.Max(0, left), Math.Max(0, bottom - top)));
        dc.DrawRectangle(DimBrush, null, new Rect(right, top, Math.Max(0, width - right), Math.Max(0, bottom - top)));

        // Rule of thirds.
        var boxWidth = right - left;
        var boxHeight = bottom - top;
        for (var i = 1; i <= 2; i++)
        {
            var x = left + boxWidth * i / 3.0;
            var y = top + boxHeight * i / 3.0;
            dc.DrawLine(ThirdsPen, new Point(x, top), new Point(x, bottom));
            dc.DrawLine(ThirdsPen, new Point(left, y), new Point(right, y));
        }

        dc.DrawRectangle(null, BorderPen, new Rect(left, top, boxWidth, boxHeight));

        // Eight handles.
        const double handle = 8;
        var midX = left + boxWidth / 2.0;
        var midY = top + boxHeight / 2.0;
        DrawHandle(dc, left, top, handle);
        DrawHandle(dc, midX, top, handle);
        DrawHandle(dc, right, top, handle);
        DrawHandle(dc, right, midY, handle);
        DrawHandle(dc, right, bottom, handle);
        DrawHandle(dc, midX, bottom, handle);
        DrawHandle(dc, left, bottom, handle);
        DrawHandle(dc, left, midY, handle);
    }

    private static void DrawHandle(DrawingContext dc, double x, double y, double size)
    {
        var rect = new Rect(x - size / 2, y - size / 2, size, size);
        dc.DrawRoundedRectangle(PaperBrush, HandlePen, rect, 1.5, 1.5);
    }

    private bool TryToSource(Point point, out double sx, out double sy)
    {
        sx = 0;
        sy = 0;
        if (ActualWidth <= 1 || ActualHeight <= 1 || _sourceWidth <= 1 || _sourceHeight <= 1)
        {
            return false;
        }

        sx = Math.Clamp(point.X / ActualWidth * _sourceWidth, 0, _sourceWidth);
        sy = Math.Clamp(point.Y / ActualHeight * _sourceHeight, 0, _sourceHeight);
        return true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!TryToSource(e.GetPosition(this), out var sx, out var sy))
        {
            return;
        }

        var tolerance = Math.Max(8.0, 8.0 * _sourceWidth / Math.Max(1, ActualWidth));
        var handle = EditorMath.HitTest(_crop.Box, sx, sy, _sourceWidth, _sourceHeight, tolerance);
        if (handle == CropHandle.None)
        {
            return;
        }

        _dragHandle = handle;
        _startBox = _crop.Box;
        _startPointer = new Point(sx, sy);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragHandle == CropHandle.None)
        {
            // Change the cursor over handles so resize targets are easy to find.
            if (TryToSource(e.GetPosition(this), out var hx, out var hy))
            {
                var tolerance = Math.Max(8.0, 8.0 * _sourceWidth / Math.Max(1, ActualWidth));
                var hoverHandle = EditorMath.HitTest(_crop.Box, hx, hy, _sourceWidth, _sourceHeight, tolerance);
                Cursor = CursorForHandle(hoverHandle);
            }

            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(final: true);
            return;
        }

        if (!TryToSource(e.GetPosition(this), out var sx, out var sy))
        {
            return;
        }

        CropBox newBox;
        if (_dragHandle == CropHandle.Move)
        {
            var centerX = _startBox.X + _startBox.Width / 2.0 + (sx - _startPointer.X);
            var centerY = _startBox.Y + _startBox.Height / 2.0 + (sy - _startPointer.Y);
            newBox = EditorMath.ConstrainBox(_startBox, _crop.Aspect, CropHandle.Move, centerX, centerY, _sourceWidth, _sourceHeight);
        }
        else
        {
            newBox = EditorMath.ConstrainBox(_startBox, _crop.Aspect, _dragHandle, sx, sy, _sourceWidth, _sourceHeight);
        }

        if (newBox != _crop.Box)
        {
            _crop = _crop with { Box = newBox };
            InvalidateVisual();
            BoxChangeRequested?.Invoke(this, (newBox, false));
        }

        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragHandle != CropHandle.None)
        {
            EndDrag(final: true);
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragHandle != CropHandle.None)
        {
            EndDrag(final: true);
        }
    }

    private void EndDrag(bool final)
    {
        _dragHandle = CropHandle.None;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        BoxChangeRequested?.Invoke(this, (_crop.Box, final));
    }

    private static Cursor CursorForHandle(CropHandle handle) => handle switch
    {
        CropHandle.TopLeft or CropHandle.BottomRight => Cursors.SizeNWSE,
        CropHandle.TopRight or CropHandle.BottomLeft => Cursors.SizeNESW,
        CropHandle.Top or CropHandle.Bottom => Cursors.SizeNS,
        CropHandle.Left or CropHandle.Right => Cursors.SizeWE,
        CropHandle.Move => Cursors.SizeAll,
        _ => Cursors.Cross
    };

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}
