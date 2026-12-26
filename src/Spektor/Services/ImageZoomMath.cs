namespace Spektor.Services;

/// <summary>Pure zoom and pan math for the image viewer.</summary>
public static class ImageZoomMath
{
    /// <summary>
    /// Scale that fits an image in the viewport with a margin. Large images shrink; small images stay at
    /// 100% (Fit never upscales). Returns 1.0 while the viewport has no usable size.
    /// </summary>
    public static double FitZoom(double viewWidth, double viewHeight, double imageWidth, double imageHeight, double margin, double minZoom = 0.01)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || viewWidth <= margin * 2 || viewHeight <= margin * 2)
        {
            return 1.0;
        }

        var scaleX = (viewWidth - margin) / imageWidth;
        var scaleY = (viewHeight - margin) / imageHeight;
        return Math.Clamp(Math.Min(1.0, Math.Min(scaleX, scaleY)), minZoom, 1.0);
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
}
