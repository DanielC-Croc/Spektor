namespace Spektor.Services;

/// <summary>Pure zoom and pan math for the image viewer.</summary>
public static class ImageZoomMath
{
    /// <summary>
    /// Scale that fits an image in the viewport with a margin. Large images shrink; small images stay at
    /// 100% unless allowUpscale is true (vector images, which stay sharp when enlarged). Returns 1.0 while
    /// the viewport has no usable size.
    /// </summary>
    public static double FitZoom(double viewWidth, double viewHeight, double imageWidth, double imageHeight, double margin, double minZoom = 0.01, bool allowUpscale = false)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || viewWidth <= margin * 2 || viewHeight <= margin * 2)
        {
            return 1.0;
        }

        var scaleX = (viewWidth - margin) / imageWidth;
        var scaleY = (viewHeight - margin) / imageHeight;
        var scale = Math.Min(scaleX, scaleY);
        return allowUpscale ? Math.Max(scale, minZoom) : Math.Clamp(Math.Min(1.0, scale), minZoom, 1.0);
    }

    /// <summary>Lowest zoom allowed: a quarter of the fit zoom, never below the floor and never above 100%.</summary>
    public static double MinZoom(double fitZoom, double floor = 0.02) => Math.Clamp(fitZoom * 0.25, floor, 1.0);

    /// <summary>
    /// Zooms around a viewport point so the image pixel under the pointer stays under the pointer.
    /// Pan is the offset from the centered position. Returns the input unchanged when nothing can change.
    /// </summary>
    public static (double Zoom, double PanX, double PanY) ZoomAround(
        double viewWidth, double viewHeight, double imageWidth, double imageHeight,
        double oldZoom, double panX, double panY, double cursorX, double cursorY,
        double factor, double minZoom, double maxZoom)
    {
        if (viewWidth <= 0 || viewHeight <= 0 || imageWidth <= 0 || imageHeight <= 0 || oldZoom <= 0 || factor <= 0)
        {
            return (oldZoom, panX, panY);
        }

        var newZoom = Math.Clamp(oldZoom * factor, minZoom, maxZoom);
        if (Math.Abs(newZoom - oldZoom) < 1e-9)
        {
            return (oldZoom, panX, panY);
        }

        var oldTranslateX = (viewWidth - imageWidth * oldZoom) / 2 + panX;
        var oldTranslateY = (viewHeight - imageHeight * oldZoom) / 2 + panY;
        var imageX = (cursorX - oldTranslateX) / oldZoom;
        var imageY = (cursorY - oldTranslateY) / oldZoom;
        var newPanX = cursorX - imageX * newZoom - (viewWidth - imageWidth * newZoom) / 2;
        var newPanY = cursorY - imageY * newZoom - (viewHeight - imageHeight * newZoom) / 2;
        return (newZoom, newPanX, newPanY);
    }

    /// <summary>
    /// Scrollbar value (0 = start of the image, 2 * maxPan = end) for a pan offset. MaxPan is half of
    /// the image size that sticks out of the viewport. Returns 0 when the image fits in the viewport.
    /// </summary>
    public static double ScrollFromPan(double maxPan, double pan)
    {
        var limit = Math.Max(0, maxPan);
        return Math.Clamp(limit - pan, 0, limit * 2);
    }

    /// <summary>Pan offset for a scrollbar value. Inverse of ScrollFromPan.</summary>
    public static double PanFromScroll(double maxPan, double scroll)
    {
        var limit = Math.Max(0, maxPan);
        return limit - Math.Clamp(scroll, 0, limit * 2);
    }
}
