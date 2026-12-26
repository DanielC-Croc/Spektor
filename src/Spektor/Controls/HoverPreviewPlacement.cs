namespace Spektor.Controls;

/// <summary>
/// Placement math for the seek-bar hover preview popup. The popup is positioned with explicit
/// screen coordinates (PlacementMode.Absolute), so the Windows handedness (menu drop) setting
/// and the WPF placement modes cannot move it away from the pointer.
/// </summary>
public static class HoverPreviewPlacement
{
    /// <summary>Vertical gap between the bottom of the preview box and the top of the seek bar, in DIPs.</summary>
    public const double Gap = 8.0;

    /// <summary>
    /// Returns the preview box's left edge and top, relative to the timeline's top-left corner, in DIPs.
    /// The box is centered on the pointer and clamped to the timeline width.
    /// </summary>
    public static (double Left, double Top) ComputeBoxOffset(double pointerX, double timelineWidth, double boxWidth, double boxHeight)
    {
        var maxLeft = Math.Max(0, timelineWidth - boxWidth);
        var left = Math.Clamp(pointerX - boxWidth / 2.0, 0, maxLeft);
        return (left, -(boxHeight + Gap));
    }

    /// <summary>
    /// Converts a timeline-relative offset to screen DIPs for Popup.HorizontalOffset and VerticalOffset
    /// with PlacementMode.Absolute. PointToScreen gives physical pixels, and the popup scales its
    /// offsets by the monitor DPI, so divide by the same scale first.
    /// </summary>
    public static (double X, double Y) ToScreenDip(double timelineScreenX, double timelineScreenY, double dpiScaleX, double dpiScaleY, double left, double top)
    {
        return (timelineScreenX / dpiScaleX + left, timelineScreenY / dpiScaleY + top);
    }
}
