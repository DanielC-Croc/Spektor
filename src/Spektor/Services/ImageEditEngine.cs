using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Spektor.Services;

/// <summary>Raw 32-bit BGRA pixel buffer used by the image edit pipeline.</summary>
public sealed class PixelBuffer
{
    public PixelBuffer(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Pixels = new byte[Width * Height * 4];
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
}

/// <summary>
/// Non-destructive image edit renderer. The pipeline is:
/// crop -> rotate quarter turns -> flip -> resize -> remove background -> colour adjustments -> annotations -> watermark.
/// Preview and export share the same code, so what the editor shows is what Export writes.
/// </summary>
public static class ImageEditEngine
{
    public const int PreviewMaxDimension = 1280;

    // =====================================================================
    // Pixels in and out
    // =====================================================================

    /// <summary>Converts any decoded bitmap to Bgra32 so pixel indexing is always four bytes (B, G, R, A).</summary>
    public static BitmapSource ToBgra32(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Format == PixelFormats.Bgra32)
        {
            return source;
        }

        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    public static PixelBuffer ReadPixels(BitmapSource source)
    {
        var bgra = ToBgra32(source);
        var buffer = new PixelBuffer(bgra.PixelWidth, bgra.PixelHeight);
        var stride = buffer.Width * 4;
        bgra.CopyPixels(buffer.Pixels, stride, 0);
        return buffer;
    }

    public static BitmapSource ToBitmap(PixelBuffer buffer)
    {
        var bitmap = BitmapSource.Create(
            buffer.Width,
            buffer.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            buffer.Pixels,
            buffer.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    // =====================================================================
    // Public render entry points
    // =====================================================================

    /// <summary>Renders the full edit at its computed output size.</summary>
    public static BitmapSource RenderFull(BitmapSource source, ImageEditState state)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = state.Clone();
        ImageEditMath.Normalize(normalized, source.PixelWidth, source.PixelHeight);
        var size = ImageEditMath.OutputSize(source.PixelWidth, source.PixelHeight, normalized);
        return RenderAtSize(source, normalized, size.Width, size.Height);
    }

    /// <summary>Renders a downscaled copy for the editor preview (longest side at most maxDimension).</summary>
    public static BitmapSource RenderPreview(BitmapSource source, ImageEditState state, int maxDimension = PreviewMaxDimension)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = state.Clone();
        ImageEditMath.Normalize(normalized, source.PixelWidth, source.PixelHeight);
        var size = ImageEditMath.OutputSize(source.PixelWidth, source.PixelHeight, normalized);
        var limit = Math.Max(64, maxDimension);
        var scale = Math.Min(1.0, limit / (double)Math.Max(size.Width, size.Height));
        var width = Math.Max(1, (int)Math.Round(size.Width * scale));
        var height = Math.Max(1, (int)Math.Round(size.Height * scale));
        return RenderAtSize(source, normalized, width, height);
    }

    /// <summary>Renders the edit pipeline at an explicit pixel size (used for preview, export and tests).</summary>
    public static BitmapSource RenderAtSize(BitmapSource source, ImageEditState state, int width, int height, bool drawOverlays = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = state.Clone();
        ImageEditMath.Normalize(normalized, source.PixelWidth, source.PixelHeight);
        width = Math.Clamp(width, 1, ImageEditMath.MaxOutputDimension);
        height = Math.Clamp(height, 1, ImageEditMath.MaxOutputDimension);

        var sourceBuffer = ReadPixels(source);
        var output = SampleAndAdjust(sourceBuffer, normalized, width, height);
        var baseBitmap = ToBitmap(output);
        return drawOverlays ? DrawOverlays(baseBitmap, normalized) : baseBitmap;
    }

    /// <summary>Crop, rotate, flip, resize, background removal and colour adjustments without vector overlays.</summary>
    public static PixelBuffer SampleAndAdjust(PixelBuffer source, ImageEditState state, int width, int height)
    {
        var output = new PixelBuffer(width, height);
        var sw = source.Width;
        var sh = source.Height;

        var cropX = state.CropX;
        var cropY = state.CropY;
        var cropW = Math.Max(0.0001, state.CropWidth);
        var cropH = Math.Max(0.0001, state.CropHeight);
        var turns = ((state.RotationQuarterTurns % 4) + 4) % 4;
        var flipH = state.FlipHorizontal;
        var flipV = state.FlipVertical;

        var natural = ImageEditMath.NaturalSize(sw, sh, state);
        var supersample = width < natural.Width * 0.75 || height < natural.Height * 0.75;
        var samples = supersample ? 2 : 1;
        var src = source.Pixels;
        var dst = output.Pixels;

        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var nx = (x + (sx + 0.5) / samples) / width;
                        var ny = (y + (sy + 0.5) / samples) / height;

                        // Undo flips.
                        if (flipH)
                        {
                            nx = 1 - nx;
                        }

                        if (flipV)
                        {
                            ny = 1 - ny;
                        }

                        // Undo clockwise quarter turns (see ImageEditMath.MapOutputToSourceNormalized).
                        double u;
                        double v;
                        switch (turns)
                        {
                            case 1:
                                u = ny;
                                v = 1 - nx;
                                break;
                            case 2:
                                u = 1 - nx;
                                v = 1 - ny;
                                break;
                            case 3:
                                u = 1 - ny;
                                v = nx;
                                break;
                            default:
                                u = nx;
                                v = ny;
                                break;
                        }

                        var sourceX = (cropX + u * cropW) * sw - 0.5;
                        var sourceY = (cropY + v * cropH) * sh - 0.5;
                        SampleBilinear(src, sw, sh, sourceX, sourceY, out var pb, out var pg, out var pr, out var pa);
                        b += pb;
                        g += pg;
                        r += pr;
                        a += pa;
                    }
                }

                var total = samples * samples;
                var index = (y * width + x) * 4;
                dst[index] = (byte)Math.Clamp(Math.Round(b / total), 0, 255);
                dst[index + 1] = (byte)Math.Clamp(Math.Round(g / total), 0, 255);
                dst[index + 2] = (byte)Math.Clamp(Math.Round(r / total), 0, 255);
                dst[index + 3] = (byte)Math.Clamp(Math.Round(a / total), 0, 255);
            }
        });

        if (state.RemoveBackground)
        {
            RemoveBackground(output, state.BackgroundTolerance);
        }

        if (Math.Abs(state.Brightness) > 0.0001 || Math.Abs(state.Contrast) > 0.0001 ||
            Math.Abs(state.Saturation) > 0.0001 || Math.Abs(state.Temperature) > 0.0001)
        {
            var brightness = state.Brightness;
            var contrast = state.Contrast;
            var saturation = state.Saturation;
            var temperature = state.Temperature;
            Parallel.For(0, height, y =>
            {
                var offset = y * width * 4;
                for (var i = offset; i < offset + width * 4; i += 4)
                {
                    var adjusted = AdjustPixel(dst[i], dst[i + 1], dst[i + 2], dst[i + 3], brightness, contrast, saturation, temperature);
                    dst[i] = adjusted.B;
                    dst[i + 1] = adjusted.G;
                    dst[i + 2] = adjusted.R;
                    dst[i + 3] = adjusted.A;
                }
            });
        }

        return output;
    }

    private static void SampleBilinear(byte[] pixels, int width, int height, double x, double y, out byte b, out byte g, out byte r, out byte a)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var x1 = Math.Min(width - 1, x0 + 1);
        var y1 = Math.Min(height - 1, y0 + 1);
        var fx = x - x0;
        var fy = y - y0;
        var w00 = (1 - fx) * (1 - fy);
        var w10 = fx * (1 - fy);
        var w01 = (1 - fx) * fy;
        var w11 = fx * fy;

        var i00 = (y0 * width + x0) * 4;
        var i10 = (y0 * width + x1) * 4;
        var i01 = (y1 * width + x0) * 4;
        var i11 = (y1 * width + x1) * 4;

        b = (byte)Math.Clamp(Math.Round(pixels[i00] * w00 + pixels[i10] * w10 + pixels[i01] * w01 + pixels[i11] * w11), 0, 255);
        g = (byte)Math.Clamp(Math.Round(pixels[i00 + 1] * w00 + pixels[i10 + 1] * w10 + pixels[i01 + 1] * w01 + pixels[i11 + 1] * w11), 0, 255);
        r = (byte)Math.Clamp(Math.Round(pixels[i00 + 2] * w00 + pixels[i10 + 2] * w10 + pixels[i01 + 2] * w01 + pixels[i11 + 2] * w11), 0, 255);
        a = (byte)Math.Clamp(Math.Round(pixels[i00 + 3] * w00 + pixels[i10 + 3] * w10 + pixels[i01 + 3] * w01 + pixels[i11 + 3] * w11), 0, 255);
    }

    // =====================================================================
    // Colour adjustments
    // =====================================================================

    /// <summary>Largest per-channel difference (0..255) that still counts as background for a tolerance of 0..100.</summary>
    public static double BackgroundThreshold(double tolerance) => Math.Clamp(tolerance, 0, 100) / 100.0 * 128.0;

    /// <summary>
    /// Applies the four colour adjustments to one pixel. Brightness adds up to ±100 per channel, contrast
    /// scales around mid-grey (1 + contrast/100), temperature shifts red up and blue down (±40), and
    /// saturation moves each channel away from or toward luma (1 + saturation/100). Alpha is preserved.
    /// </summary>
    public static (byte B, byte G, byte R, byte A) AdjustPixel(
        byte b, byte g, byte r, byte a, double brightness, double contrast, double saturation, double temperature)
    {
        if (!double.IsFinite(brightness)) brightness = 0;
        if (!double.IsFinite(contrast)) contrast = 0;
        if (!double.IsFinite(saturation)) saturation = 0;
        if (!double.IsFinite(temperature)) temperature = 0;

        var rr = r + brightness;
        var gg = g + brightness;
        var bb = b + brightness;

        var contrastFactor = 1 + contrast / 100.0;
        rr = (rr - 128) * contrastFactor + 128;
        gg = (gg - 128) * contrastFactor + 128;
        bb = (bb - 128) * contrastFactor + 128;

        var tempShift = temperature * 0.4;
        rr += tempShift;
        bb -= tempShift;

        var luma = 0.299 * rr + 0.587 * gg + 0.114 * bb;
        var satFactor = 1 + saturation / 100.0;
        rr = luma + (rr - luma) * satFactor;
        gg = luma + (gg - luma) * satFactor;
        bb = luma + (bb - luma) * satFactor;

        return (ClampByte(bb), ClampByte(gg), ClampByte(rr), a);
    }

    private static byte ClampByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    // =====================================================================
    // Background removal
    // =====================================================================

    /// <summary>
    /// Flood-fills from all four edges through pixels close to the sampled edge colours and makes them
    /// transparent. Works best on plain or gently varying backgrounds; transparent pixels are left alone.
    /// </summary>
    public static void RemoveBackground(PixelBuffer buffer, double tolerance)
    {
        var width = buffer.Width;
        var height = buffer.Height;
        var pixels = buffer.Pixels;
        var threshold = BackgroundThreshold(tolerance);

        // Reference colours: the four corners and the four edge midpoints, skipping transparent pixels.
        var references = new List<(byte B, byte G, byte R)>(8);
        void AddReference(int x, int y)
        {
            var i = (Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)) * 4;
            if (pixels[i + 3] > 0)
            {
                references.Add((pixels[i], pixels[i + 1], pixels[i + 2]));
            }
        }

        AddReference(0, 0);
        AddReference(width - 1, 0);
        AddReference(0, height - 1);
        AddReference(width - 1, height - 1);
        AddReference(width / 2, 0);
        AddReference(width / 2, height - 1);
        AddReference(0, height / 2);
        AddReference(width - 1, height / 2);
        if (references.Count == 0)
        {
            return;
        }

        bool Matches(int index)
        {
            if (pixels[index + 3] == 0)
            {
                return false;
            }

            var b = pixels[index];
            var g = pixels[index + 1];
            var r = pixels[index + 2];
            foreach (var reference in references)
            {
                if (Math.Abs(b - reference.B) <= threshold && Math.Abs(g - reference.G) <= threshold && Math.Abs(r - reference.R) <= threshold)
                {
                    return true;
                }
            }

            return false;
        }

        var visited = new bool[width * height];
        var queue = new Queue<int>(Math.Max(64, width + height));
        void TryEnqueue(int x, int y)
        {
            var p = y * width + x;
            if (visited[p])
            {
                return;
            }

            if (!Matches(p * 4))
            {
                return;
            }

            visited[p] = true;
            queue.Enqueue(p);
        }

        for (var x = 0; x < width; x++)
        {
            TryEnqueue(x, 0);
            TryEnqueue(x, height - 1);
        }

        for (var y = 0; y < height; y++)
        {
            TryEnqueue(0, y);
            TryEnqueue(width - 1, y);
        }

        while (queue.Count > 0)
        {
            var p = queue.Dequeue();
            pixels[p * 4 + 3] = 0;
            var x = p % width;
            var y = p / width;
            if (x > 0)
            {
                TryEnqueue(x - 1, y);
            }

            if (x < width - 1)
            {
                TryEnqueue(x + 1, y);
            }

            if (y > 0)
            {
                TryEnqueue(x, y - 1);
            }

            if (y < height - 1)
            {
                TryEnqueue(x, y + 1);
            }
        }
    }

    // =====================================================================
    // Overlays: annotations and watermark
    // =====================================================================

    /// <summary>Draws the base bitmap plus annotations and the watermark into a new Pbgra32 bitmap.</summary>
    public static BitmapSource DrawOverlays(BitmapSource baseImage, ImageEditState state)
    {
        var width = baseImage.PixelWidth;
        var height = baseImage.PixelHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(baseImage, new Rect(0, 0, width, height));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
            foreach (var annotation in state.Annotations ?? new List<ImageAnnotation>())
            {
                DrawAnnotation(dc, annotation, width, height);
            }

            if (state.Watermark is { Enabled: true } watermark && !string.IsNullOrWhiteSpace(watermark.Text))
            {
                DrawWatermark(dc, watermark, width, height);
            }

            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static readonly Typeface OverlayTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static void DrawAnnotation(DrawingContext dc, ImageAnnotation annotation, int width, int height)
    {
        if (!ImageEditColors.TryParse(annotation.Color, out var r, out var g, out var b))
        {
            return;
        }

        var color = Color.FromArgb(255, r, g, b);
        var minDim = Math.Min(width, height);
        var thickness = Math.Max(1.0, annotation.ThicknessPercent / 100.0 * minDim);

        switch (annotation.Kind)
        {
            case ImageAnnotationKind.Arrow:
                DrawArrow(dc, annotation, width, height, color, thickness);
                break;
            case ImageAnnotationKind.Box:
                DrawBox(dc, annotation, width, height, color, thickness);
                break;
            case ImageAnnotationKind.Text:
                DrawText(dc, annotation, width, height, color);
                break;
        }
    }

    private static void DrawArrow(DrawingContext dc, ImageAnnotation annotation, int width, int height, Color color, double thickness)
    {
        var a = new Point(annotation.X * width, annotation.Y * height);
        var b = new Point(annotation.X2 * width, annotation.Y2 * height);
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1)
        {
            return;
        }

        var dir = new Vector(dx / length, dy / length);
        var perp = new Vector(-dir.Y, dir.X);
        var headLength = Math.Max(thickness * 4, Math.Min(length * 0.45, thickness * 6));
        var halfWidth = headLength * 0.48;
        var baseCenter = new Point(b.X - dir.X * headLength, b.Y - dir.Y * headLength);
        var lineEnd = new Point(b.X - dir.X * headLength * 0.8, b.Y - dir.Y * headLength * 0.8);
        var left = new Point(baseCenter.X + perp.X * halfWidth, baseCenter.Y + perp.Y * halfWidth);
        var right = new Point(baseCenter.X - perp.X * halfWidth, baseCenter.Y - perp.Y * halfWidth);

        var head = new StreamGeometry();
        using (var ctx = head.Open())
        {
            ctx.BeginFigure(b, true, true);
            ctx.LineTo(left, true, false);
            ctx.LineTo(right, true, false);
        }

        head.Freeze();

        void Draw(Point offset, Brush brush, Pen pen, Brush headBrush)
        {
            var a1 = new Point(a.X + offset.X, a.Y + offset.Y);
            var e1 = new Point(lineEnd.X + offset.X, lineEnd.Y + offset.Y);
            dc.DrawLine(pen, a1, e1);
            dc.PushTransform(new TranslateTransform(offset.X, offset.Y));
            dc.DrawGeometry(headBrush, null, head);
            dc.Pop();
        }

        var shadowOffset = new Point(Math.Max(1, thickness * 0.35), Math.Max(1, thickness * 0.35));
        var shadowBrush = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
        shadowBrush.Freeze();
        var shadowPen = new Pen(shadowBrush, thickness + Math.Max(1, thickness * 0.3))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        shadowPen.Freeze();
        Draw(shadowOffset, shadowBrush, shadowPen, shadowBrush);

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        Draw(new Point(0, 0), brush, pen, brush);
    }

    private static void DrawBox(DrawingContext dc, ImageAnnotation annotation, int width, int height, Color color, double thickness)
    {
        var rect = new Rect(annotation.X * width, annotation.Y * height, annotation.Width * width, annotation.Height * height);
        if (rect.Width < 1 || rect.Height < 1)
        {
            return;
        }

        var shadowBrush = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0));
        shadowBrush.Freeze();
        var shadowPen = new Pen(shadowBrush, thickness + Math.Max(1, thickness * 0.3)) { LineJoin = PenLineJoin.Round };
        shadowPen.Freeze();
        var shadowRect = new Rect(rect.X + Math.Max(1, thickness * 0.35), rect.Y + Math.Max(1, thickness * 0.35), rect.Width, rect.Height);
        dc.DrawRoundedRectangle(null, shadowPen, shadowRect, thickness, thickness);

        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawRoundedRectangle(null, pen, rect, thickness, thickness);
    }

    private static void DrawText(DrawingContext dc, ImageAnnotation annotation, int width, int height, Color color)
    {
        var text = annotation.Text ?? "";
        if (text.Length == 0)
        {
            return;
        }

        var fontSize = Math.Max(6.0, annotation.TextSizePercent / 100.0 * height);
        var origin = new Point(annotation.X * width, annotation.Y * height);
        var maxWidth = Math.Max(fontSize * 2, width - origin.X - width * 0.01);
        DrawTextWithShadow(dc, text, fontSize, origin, color, 255, maxWidth);
    }

    private static void DrawTextWithShadow(DrawingContext dc, string text, double fontSize, Point origin, Color color, byte alpha, double maxWidth)
    {
        if (alpha == 0)
        {
            return;
        }

        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            OverlayTypeface,
            fontSize,
            Brushes.White,
            1.0);

        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
        }

        var shadowBrush = new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.65), 0, 0, 0));
        shadowBrush.Freeze();
        var mainBrush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        mainBrush.Freeze();
        var offset = Math.Max(1.0, fontSize * 0.06);

        formatted.SetForegroundBrush(shadowBrush);
        dc.DrawText(formatted, new Point(origin.X + offset, origin.Y + offset));
        formatted.SetForegroundBrush(mainBrush);
        dc.DrawText(formatted, origin);
    }

    private static void DrawWatermark(DrawingContext dc, ImageWatermark watermark, int width, int height)
    {
        if (!ImageEditColors.TryParse(watermark.Color, out var r, out var g, out var b))
        {
            return;
        }

        var alpha = (byte)Math.Clamp(Math.Round(watermark.Opacity / 100.0 * 255.0), 0, 255);
        if (alpha == 0)
        {
            return;
        }

        var fontSize = Math.Max(6.0, watermark.SizePercent / 100.0 * height);
        var formatted = new FormattedText(
            watermark.Text ?? "",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            OverlayTypeface,
            fontSize,
            Brushes.White,
            1.0);
        var margin = Math.Max(4, Math.Min(width, height) * 0.03);
        var textWidth = formatted.Width;
        var textHeight = formatted.Height;
        double x;
        double y;
        switch (watermark.Corner)
        {
            case WatermarkCorner.TopLeft:
                x = margin;
                y = margin;
                break;
            case WatermarkCorner.TopRight:
                x = width - margin - textWidth;
                y = margin;
                break;
            case WatermarkCorner.BottomLeft:
                x = margin;
                y = height - margin - textHeight;
                break;
            case WatermarkCorner.Center:
                x = (width - textWidth) / 2;
                y = (height - textHeight) / 2;
                break;
            default:
                x = width - margin - textWidth;
                y = height - margin - textHeight;
                break;
        }

        DrawTextWithShadow(dc, watermark.Text ?? "", fontSize, new Point(Math.Max(0, x), Math.Max(0, y)), Color.FromRgb(r, g, b), alpha, 0);
    }

    // =====================================================================
    // Export encoding
    // =====================================================================

    /// <summary>Draws the image over an opaque white background (used for JPEG export with transparency).</summary>
    public static BitmapSource FlattenOnWhite(BitmapSource image)
    {
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawImage(image, new Rect(0, 0, width, height));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Encodes a bitmap to a stream as PNG (alpha kept), JPEG (white background, quality 92) or WebP (via ffmpeg).</summary>
    public static void EncodeToStream(BitmapSource image, string format, Stream stream, string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(stream);
        var normalizedFormat = ImageEditFormats.Normalize(format);
        if (normalizedFormat == ImageEditFormats.Png)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            encoder.Save(stream);
            return;
        }

        if (normalizedFormat == ImageEditFormats.Jpeg)
        {
            var flattened = FlattenOnWhite(image);
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(flattened));
            encoder.Save(stream);
            return;
        }

        throw new InvalidOperationException("WebP encoding needs a file path so ffmpeg can run.");
    }

    /// <summary>
    /// Writes an edited image to finalPath. The file is encoded into a hidden temp file in the same folder and
    /// then moved over finalPath, so a failed export never damages an existing file. WebP uses ffmpeg (libwebp).
    /// </summary>
    public static void ExportToFile(BitmapSource image, string finalPath, string format, string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(finalPath))
        {
            throw new ArgumentException("Choose a destination file.", nameof(finalPath));
        }

        finalPath = Path.GetFullPath(finalPath);
        var folder = Path.GetDirectoryName(finalPath);
        if (string.IsNullOrEmpty(folder))
        {
            throw new IOException("The destination folder is not valid.");
        }

        Directory.CreateDirectory(folder);
        var normalizedFormat = ImageEditFormats.Normalize(format);
        var extension = ImageEditFormats.Extension(normalizedFormat);
        var tempName = "." + Path.GetFileNameWithoutExtension(finalPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp" + extension;
        var tempPath = Path.Combine(folder, tempName);
        string? tempPng = null;
        string? tempWebp = null;
        try
        {
            if (normalizedFormat == ImageEditFormats.WebP)
            {
                if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                {
                    throw new InvalidOperationException(
                        "WebP export needs ffmpeg.exe. Install it in the bin folder or choose it in Settings, or export PNG or JPEG instead.");
                }

                tempPng = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(finalPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.png");
                tempWebp = Path.Combine(folder, "." + Path.GetFileNameWithoutExtension(finalPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.webp");
                using (var pngStream = new FileStream(tempPng, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    EncodeToStream(image, ImageEditFormats.Png, pngStream);
                }

                RunFfmpegWebP(ffmpegPath!, tempPng, tempWebp);
                File.Move(tempWebp, tempPath, overwrite: true);
                tempWebp = null;
            }
            else
            {
                using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                EncodeToStream(image, normalizedFormat, stream);
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
            if (tempPng is not null)
            {
                TryDelete(tempPng);
            }

            if (tempWebp is not null)
            {
                TryDelete(tempWebp);
            }
        }
    }

    private static void RunFfmpegWebP(string ffmpegPath, string inputPng, string outputWebp)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(inputPng);
        startInfo.ArgumentList.Add("-frames:v");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("libwebp");
        startInfo.ArgumentList.Add("-quality");
        startInfo.ArgumentList.Add("90");
        startInfo.ArgumentList.Add(outputWebp);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("ffmpeg.exe could not be started.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException("ffmpeg.exe could not be started: " + ex.Message, ex);
        }

        var errorTask = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(180_000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw new TimeoutException("ffmpeg timed out while writing the WebP file.");
        }

        var error = errorTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || !File.Exists(outputWebp))
        {
            var detail = (error ?? "").Trim();
            if (detail.Length > 240)
            {
                detail = detail[..240] + "…";
            }

            throw new InvalidOperationException(
                "The WebP file could not be written." + (detail.Length > 0 ? " " + detail : " Check that ffmpeg has the libwebp encoder."));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Samples the colour of the rendered preview at a normalized point (0..1) for the colour picker.</summary>
    public static (byte R, byte G, byte B, byte A) SampleBitmapPixel(BitmapSource bitmap, double normalizedX, double normalizedY)
    {
        var bgra = ReadPixels(bitmap);
        var x = Math.Clamp((int)(normalizedX * bgra.Width), 0, bgra.Width - 1);
        var y = Math.Clamp((int)(normalizedY * bgra.Height), 0, bgra.Height - 1);
        var i = (y * bgra.Width + x) * 4;
        return (bgra.Pixels[i + 2], bgra.Pixels[i + 1], bgra.Pixels[i], bgra.Pixels[i + 3]);
    }
}
