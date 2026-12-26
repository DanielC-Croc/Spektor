using System.Globalization;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Video filter plan for one export: simple -vf chain or a -filter_complex graph with an [outv] label.</summary>
public sealed record VideoFilterPlan(string? Vf, string? FilterComplex, int OutputWidth, int OutputHeight, bool HasTransform);

/// <summary>
/// Pure crop and framing math for the editor: boxes, aspect rules, canvas sizes and the ffmpeg/mpv
/// filter strings. No WPF types and no I/O, so the checks can cover every rule.
/// </summary>
public static class EditorMath
{
    public const int MinBoxSize = 16;
    public const int PreviewMaxLongSide = 1280;

    public static int EvenFloor(int value)
    {
        if (value <= 0)
        {
            return 0;
        }

        return value & ~1;
    }

    /// <summary>Largest even integer not above the value (0 for negatives).</summary>
    public static int EvenFloor(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        if (value >= int.MaxValue)
        {
            return int.MaxValue & ~1;
        }

        return ((int)Math.Floor(value)) & ~1;
    }

    public static int EvenRound(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        var rounded = (int)Math.Round(value / 2.0, MidpointRounding.AwayFromZero) * 2;
        return Math.Max(0, rounded);
    }

    public static bool IsFixedAspect(CropAspect aspect) =>
        aspect is CropAspect.Widescreen16x9 or CropAspect.Vertical9x16 or CropAspect.Square1x1;

    public static (int W, int H) AspectRatio(CropAspect aspect) => aspect switch
    {
        CropAspect.Widescreen16x9 => (16, 9),
        CropAspect.Vertical9x16 => (9, 16),
        CropAspect.Square1x1 => (1, 1),
        _ => (0, 0)
    };

    /// <summary>True when the box width/height match the fixed aspect within even rounding and both sides are even.</summary>
    public static bool RateMatches(CropBox box, CropAspect aspect)
    {
        if (!IsFixedAspect(aspect) || box.Width <= 0 || box.Height <= 0)
        {
            return false;
        }

        if ((box.Width & 1) != 0 || (box.Height & 1) != 0)
        {
            return false;
        }

        var (aw, ah) = AspectRatio(aspect);
        var difference = Math.Abs((long)box.Width * ah - (long)box.Height * aw);
        return difference <= Math.Max(aw, ah);
    }

    public static CropBox FullBox(int width, int height) =>
        new(0, 0, Math.Max(2, width & ~1), Math.Max(2, height & ~1));

    private static (int W, int H) SafeSource(int width, int height) =>
        (Math.Max(2, width & ~1), Math.Max(2, height & ~1));

    private static int MinW(int sourceWidth, int sourceHeight) =>
        Math.Max(2, Math.Min(MinBoxSize, Math.Min(EvenFloor(sourceWidth), EvenFloor(sourceHeight))));

    private static (int W, int H) MinDims(CropAspect aspect, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        var min = Math.Max(2, Math.Min(MinBoxSize, Math.Min(sw, sh)));
        if (!IsFixedAspect(aspect))
        {
            return (min, min);
        }

        var (aw, ah) = AspectRatio(aspect);
        int w;
        int h;
        if (aw < ah)
        {
            w = min;
            h = Math.Max(2, EvenRound(min * (double)ah / aw));
        }
        else if (aw > ah)
        {
            h = min;
            w = Math.Max(2, EvenRound(min * (double)aw / ah));
        }
        else
        {
            w = min;
            h = min;
        }

        w = Math.Min(w, sw);
        h = Math.Min(h, sh);
        return (Math.Max(2, w & ~1), Math.Max(2, h & ~1));
    }

    public static CropBox LargestAspectBox(int width, int height, CropAspect aspect)
    {
        var (sw, sh) = SafeSource(width, height);
        if (!IsFixedAspect(aspect))
        {
            return FullBox(sw, sh);
        }

        var (aw, ah) = AspectRatio(aspect);
        var boxW = sw;
        var boxH = EvenRound((double)sw * ah / aw);
        if (boxH > sh || boxH < 2)
        {
            boxH = sh;
            boxW = EvenRound((double)sh * aw / ah);
        }

        boxW = Math.Clamp(boxW, 2, sw);
        boxH = Math.Clamp(boxH, 2, sh);
        if ((boxW & 1) != 0)
        {
            boxW = Math.Max(2, boxW & ~1);
        }

        if ((boxH & 1) != 0)
        {
            boxH = Math.Max(2, boxH & ~1);
        }

        var x = Math.Clamp(EvenFloor((sw - boxW) / 2), 0, Math.Max(0, sw - boxW));
        var y = Math.Clamp(EvenFloor((sh - boxH) / 2), 0, Math.Max(0, sh - boxH));
        return new CropBox(x, y, boxW, boxH);
    }

    public static CropBox ClampToSource(CropBox box, int width, int height)
    {
        var (sw, sh) = SafeSource(width, height);
        var minW = MinW(width, height);
        var minH = minW;
        var boxW = Math.Clamp(EvenFloor(box.Width), Math.Min(minW, sw), sw);
        var boxH = Math.Clamp(EvenFloor(box.Height), Math.Min(minH, sh), sh);
        if (boxW < 2)
        {
            boxW = Math.Min(2, sw);
        }

        if (boxH < 2)
        {
            boxH = Math.Min(2, sh);
        }

        var x = Math.Clamp(EvenFloor(box.X), 0, Math.Max(0, sw - boxW));
        var y = Math.Clamp(EvenFloor(box.Y), 0, Math.Max(0, sh - boxH));
        return new CropBox(x, y, boxW, boxH);
    }

    public static bool AspectChipEnabled(CropAspect current, CropFraming framing, CropAspect chip)
    {
        if (framing is CropFraming.BlurFill or CropFraming.BlackBars)
        {
            return IsFixedAspect(chip);
        }

        return true;
    }

    public static bool FramingChipEnabled(CropAspect aspect, CropFraming framing, CropFraming chip)
    {
        if (chip == CropFraming.Crop)
        {
            return true;
        }

        return IsFixedAspect(aspect);
    }

    public static CropSettings ApplyAspect(CropSettings current, CropAspect aspect, int sourceWidth, int sourceHeight)
    {
        current ??= CropSettings.Default(sourceWidth, sourceHeight);
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        switch (aspect)
        {
            case CropAspect.Original:
                return new CropSettings(CropAspect.Original, CropFraming.Crop, FullBox(sw, sh));

            case CropAspect.Free:
            {
                var box = current.Aspect == CropAspect.Original
                    ? FullBox(sw, sh)
                    : ClampToSource(current.Box, sw, sh);
                return new CropSettings(CropAspect.Free, CropFraming.Crop, box);
            }

            default:
            {
                var keep = RateMatches(current.Box, aspect) &&
                           current.Box.X >= 0 && current.Box.Y >= 0 &&
                           current.Box.Right <= sw && current.Box.Bottom <= sh;
                var box = keep ? ClampToSource(current.Box, sw, sh) : LargestAspectBox(sw, sh, aspect);
                var framing = IsFixedAspect(current.Aspect) ? current.Framing : CropFraming.Crop;
                return new CropSettings(aspect, framing, box);
            }
        }
    }

    public static CropSettings ApplyFraming(CropSettings current, CropFraming framing, int sourceWidth, int sourceHeight)
    {
        current ??= CropSettings.Default(sourceWidth, sourceHeight);
        if (framing == CropFraming.Crop)
        {
            return current with { Framing = CropFraming.Crop };
        }

        if (!IsFixedAspect(current.Aspect))
        {
            return current;
        }

        return current with { Framing = framing };
    }

    public static CropSettings NormalizeCrop(CropSettings crop, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        crop ??= CropSettings.Default(sw, sh);
        if (crop.Aspect == CropAspect.Original)
        {
            return new CropSettings(CropAspect.Original, CropFraming.Crop, FullBox(sw, sh));
        }

        if (crop.Aspect == CropAspect.Free)
        {
            var free = crop.Box.Width <= 0 || crop.Box.Height <= 0 ? FullBox(sw, sh) : crop.Box;
            return new CropSettings(CropAspect.Free, CropFraming.Crop, ClampToSource(free, sw, sh));
        }

        var inside = crop.Box.X >= 0 && crop.Box.Y >= 0 && crop.Box.Right <= sw && crop.Box.Bottom <= sh;
        var box = RateMatches(crop.Box, crop.Aspect) && inside
            ? ClampToSource(crop.Box, sw, sh)
            : LargestAspectBox(sw, sh, crop.Aspect);
        return new CropSettings(crop.Aspect, crop.Framing, box);
    }

    public static CropBox EffectiveCropBox(CropSettings crop, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        crop = NormalizeCrop(crop, sw, sh);
        if (crop.Aspect == CropAspect.Original)
        {
            return FullBox(sw, sh);
        }

        return ClampToSource(crop.Box, sw, sh);
    }

    public static CropHandle HitTest(CropBox box, double x, double y, int sourceWidth, int sourceHeight, double tolerance)
    {
        var tol = Math.Max(4.0, tolerance);
        if (x < box.X - tol || x > box.Right + tol || y < box.Y - tol || y > box.Bottom + tol)
        {
            return CropHandle.None;
        }

        var nearLeft = Math.Abs(x - box.X) <= tol;
        var nearRight = Math.Abs(x - box.Right) <= tol;
        var nearTop = Math.Abs(y - box.Y) <= tol;
        var nearBottom = Math.Abs(y - box.Bottom) <= tol;
        var withinX = x >= box.X - tol && x <= box.Right + tol;
        var withinY = y >= box.Y - tol && y <= box.Bottom + tol;

        if (nearLeft && nearTop)
        {
            return CropHandle.TopLeft;
        }

        if (nearRight && nearTop)
        {
            return CropHandle.TopRight;
        }

        if (nearRight && nearBottom)
        {
            return CropHandle.BottomRight;
        }

        if (nearLeft && nearBottom)
        {
            return CropHandle.BottomLeft;
        }

        if (nearTop && withinX)
        {
            return CropHandle.Top;
        }

        if (nearBottom && withinX)
        {
            return CropHandle.Bottom;
        }

        if (nearLeft && withinY)
        {
            return CropHandle.Left;
        }

        if (nearRight && withinY)
        {
            return CropHandle.Right;
        }

        var inside = x >= box.X && x <= box.Right && y >= box.Y && y <= box.Bottom;
        return inside ? CropHandle.Move : CropHandle.None;
    }

    /// <summary>
    /// Applies a drag to the box in source pixels. For <see cref="CropHandle.Move"/> the pointer is the
    /// desired center of the box. For edge/corner handles the opposite edge/corner stays fixed and the
    /// dragged edges follow the pointer. Fixed aspects keep their ratio; single-edge drags stay centered
    /// on the other axis.
    /// </summary>
    public static CropBox ConstrainBox(CropBox box, CropAspect aspect, CropHandle handle, double pointerX, double pointerY, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        if (handle == CropHandle.None || aspect == CropAspect.Original)
        {
            return ClampToSource(box, sw, sh);
        }

        if (double.IsNaN(pointerX))
        {
            pointerX = box.X + box.Width / 2.0;
        }

        if (double.IsNaN(pointerY))
        {
            pointerY = box.Y + box.Height / 2.0;
        }

        if (handle == CropHandle.Move)
        {
            var moveW = Math.Clamp(EvenFloor(box.Width), Math.Min(MinBoxSize, sw), sw);
            var moveH = Math.Clamp(EvenFloor(box.Height), Math.Min(MinBoxSize, sh), sh);
            var moveX = Math.Clamp(EvenFloor(pointerX - moveW / 2.0), 0, Math.Max(0, sw - moveW));
            var moveY = Math.Clamp(EvenFloor(pointerY - moveH / 2.0), 0, Math.Max(0, sh - moveH));
            return new CropBox(moveX, moveY, moveW, moveH);
        }

        box = FitBoxInSource(box, sw, sh);
        if (IsFixedAspect(aspect))
        {
            return ResizeFixed(box, aspect, handle, pointerX, pointerY, sw, sh);
        }

        return ResizeFree(box, handle, pointerX, pointerY, sw, sh);
    }

    private static CropBox FitBoxInSource(CropBox box, int sw, int sh)
    {
        var w = Math.Clamp(EvenFloor(box.Width), Math.Min(MinBoxSize, sw), sw);
        var h = Math.Clamp(EvenFloor(box.Height), Math.Min(MinBoxSize, sh), sh);
        var x = Math.Clamp(EvenFloor(box.X), 0, Math.Max(0, sw - w));
        var y = Math.Clamp(EvenFloor(box.Y), 0, Math.Max(0, sh - h));
        return new CropBox(x, y, w, h);
    }

    private static CropBox ResizeFree(CropBox box, CropHandle handle, double pointerX, double pointerY, int sw, int sh)
    {
        var minW = Math.Min(MinBoxSize, sw);
        var minH = Math.Min(MinBoxSize, sh);
        var left = box.X;
        var top = box.Y;
        var right = box.Right;
        var bottom = box.Bottom;

        var movesLeft = handle is CropHandle.Left or CropHandle.TopLeft or CropHandle.BottomLeft;
        var movesRight = handle is CropHandle.Right or CropHandle.TopRight or CropHandle.BottomRight;
        var movesTop = handle is CropHandle.Top or CropHandle.TopLeft or CropHandle.TopRight;
        var movesBottom = handle is CropHandle.Bottom or CropHandle.BottomLeft or CropHandle.BottomRight;

        if (movesLeft)
        {
            left = Math.Clamp(EvenFloor(pointerX), 0, right - minW);
        }

        if (movesRight)
        {
            right = Math.Clamp(EvenRound(pointerX), left + minW, sw);
        }

        if (movesTop)
        {
            top = Math.Clamp(EvenFloor(pointerY), 0, bottom - minH);
        }

        if (movesBottom)
        {
            bottom = Math.Clamp(EvenRound(pointerY), top + minH, sh);
        }

        var w = Math.Max(2, right - left);
        var h = Math.Max(2, bottom - top);
        return new CropBox(left, top, w, h);
    }

    private static CropBox ResizeFixed(CropBox box, CropAspect aspect, CropHandle handle, double pointerX, double pointerY, int sw, int sh)
    {
        var (aw, ah) = AspectRatio(aspect);
        var (minW, minH) = MinDims(aspect, sw, sh);

        if (handle is CropHandle.Left or CropHandle.Right)
        {
            var anchorX = handle == CropHandle.Left ? box.Right : box.X;
            var desired = handle == CropHandle.Left ? anchorX - pointerX : pointerX - anchorX;
            var availableX = handle == CropHandle.Left ? anchorX : sw - anchorX;
            var maxW = MaxDriverWidth(availableX, sh, aw, ah);
            var w = ClampEven(desired, minW, maxW);
            var h = Math.Clamp(EvenRound(w * (double)ah / aw), 2, sh);
            var x = handle == CropHandle.Left ? anchorX - w : anchorX;
            var y = EvenFloor(box.Y + (box.Height - h) / 2.0);
            y = Math.Clamp(y, 0, Math.Max(0, sh - h));
            return new CropBox(x, y, w, h);
        }

        if (handle is CropHandle.Top or CropHandle.Bottom)
        {
            var anchorY = handle == CropHandle.Top ? box.Bottom : box.Y;
            var desired = handle == CropHandle.Top ? anchorY - pointerY : pointerY - anchorY;
            var availableY = handle == CropHandle.Top ? anchorY : sh - anchorY;
            var maxH = MaxDriverHeight(sw, availableY, aw, ah);
            var h = ClampEven(desired, minH, maxH);
            var w = Math.Clamp(EvenRound(h * (double)aw / ah), 2, sw);
            var y = handle == CropHandle.Top ? anchorY - h : anchorY;
            var x = EvenFloor(box.X + (box.Width - w) / 2.0);
            x = Math.Clamp(x, 0, Math.Max(0, sw - w));
            return new CropBox(x, y, w, h);
        }

        // Corners: the opposite corner is the anchor. The box fits inside the pointer rectangle.
        var leftSide = handle is CropHandle.TopLeft or CropHandle.BottomLeft;
        var topSide = handle is CropHandle.TopLeft or CropHandle.TopRight;
        var anchorCornerX = leftSide ? box.Right : box.X;
        var anchorCornerY = topSide ? box.Bottom : box.Y;
        var availCornerX = Math.Max(0, leftSide ? anchorCornerX : sw - anchorCornerX);
        var availCornerY = Math.Max(0, topSide ? anchorCornerY : sh - anchorCornerY);
        if (availCornerX < 2 || availCornerY < 2)
        {
            return FitBoxInSource(box, sw, sh);
        }

        var dx = Math.Max(0, leftSide ? anchorCornerX - pointerX : pointerX - anchorCornerX);
        var dy = Math.Max(0, topSide ? anchorCornerY - pointerY : pointerY - anchorCornerY);
        var desiredW = Math.Min(dx, dy * aw / ah);
        var maxCornerW = MaxDriverWidth(availCornerX, availCornerY, aw, ah);
        var minCornerW = Math.Max(minW, EvenRound(minH * (double)aw / ah));
        var cornerUpper = Math.Max(2, EvenFloor(maxCornerW));
        var cornerLower = Math.Min(minCornerW, cornerUpper);
        var cw = Math.Clamp(EvenRound(desiredW), cornerLower, cornerUpper);
        var ch = Math.Clamp(EvenRound(cw * (double)ah / aw), 2, Math.Max(2, EvenFloor(availCornerY)));
        if (cw > availCornerX)
        {
            cw = Math.Max(2, EvenFloor(availCornerX));
            ch = Math.Clamp(EvenRound(cw * (double)ah / aw), 2, Math.Max(2, EvenFloor(availCornerY)));
        }

        var cx = leftSide ? anchorCornerX - cw : anchorCornerX;
        var cy = topSide ? anchorCornerY - ch : anchorCornerY;
        cx = Math.Clamp(cx, 0, Math.Max(0, sw - cw));
        cy = Math.Clamp(cy, 0, Math.Max(0, sh - ch));
        return new CropBox(cx, cy, cw, ch);
    }

    private static int ClampEven(double desired, int min, int max)
    {
        var upper = Math.Max(2, EvenFloor(max));
        var lower = Math.Min(Math.Max(2, min), upper);
        var value = EvenRound(desired);
        return Math.Clamp(value, lower, upper);
    }

    private static int MaxDriverWidth(int availableX, int availableHeight, int aw, int ah)
    {
        var widthLimited = Math.Max(2, EvenFloor(availableX));
        var heightLimited = Math.Max(2, EvenRound(availableHeight * (double)aw / ah));
        return Math.Max(2, Math.Min(widthLimited, heightLimited));
    }

    private static int MaxDriverHeight(int availableWidth, int availableHeight, int aw, int ah)
    {
        var heightLimited = Math.Max(2, EvenFloor(availableHeight));
        var widthLimited = Math.Max(2, EvenRound(availableWidth * (double)ah / aw));
        return Math.Max(2, Math.Min(heightLimited, widthLimited));
    }

    public static (int Width, int Height) ComputeCropOutput(int sourceWidth, int sourceHeight, CropSettings crop, int? capShortSide)
    {
        var box = EffectiveCropBox(crop, sourceWidth, sourceHeight);
        var bw = Math.Max(2, box.Width);
        var bh = Math.Max(2, box.Height);
        if (capShortSide is { } cap && cap > 0)
        {
            var capEven = Math.Max(2, EvenFloor(cap));
            var shortSide = Math.Min(bw, bh);
            if (capEven < shortSide)
            {
                var scale = capEven / (double)shortSide;
                var nw = Math.Max(2, EvenRound(bw * scale));
                var nh = Math.Max(2, EvenRound(bh * scale));
                return (nw, nh);
            }
        }

        return (bw, bh);
    }

    public static (int Width, int Height) ComputeCanvasOutput(int sourceWidth, int sourceHeight, CropSettings crop, int? capShortSide)
    {
        crop ??= CropSettings.Default(sourceWidth, sourceHeight);
        if (!IsFixedAspect(crop.Aspect))
        {
            return ComputeCropOutput(sourceWidth, sourceHeight, crop, capShortSide);
        }

        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        var (aw, ah) = AspectRatio(crop.Aspect);
        var shortSide = Math.Max(2, EvenFloor(Math.Min(sw, sh)));
        if (capShortSide is { } cap && cap > 0)
        {
            shortSide = Math.Min(shortSide, Math.Max(2, EvenFloor(cap)));
        }

        int canvasW;
        int canvasH;
        if (aw <= ah)
        {
            canvasW = shortSide;
            canvasH = Math.Max(2, EvenRound(shortSide * (double)ah / aw));
        }
        else
        {
            canvasH = shortSide;
            canvasW = Math.Max(2, EvenRound(shortSide * (double)aw / ah));
        }

        // Never upscale the canvas above the source frame's long side.
        var sourceLong = Math.Max(sw, sh);
        var canvasLong = Math.Max(canvasW, canvasH);
        if (canvasLong > sourceLong)
        {
            if (canvasW >= canvasH)
            {
                canvasW = Math.Max(2, EvenFloor(sourceLong));
                canvasH = Math.Max(2, EvenRound(canvasW * (double)ah / aw));
            }
            else
            {
                canvasH = Math.Max(2, EvenFloor(sourceLong));
                canvasW = Math.Max(2, EvenRound(canvasH * (double)aw / ah));
            }
        }

        return (Math.Max(2, canvasW & ~1), Math.Max(2, canvasH & ~1));
    }

    public static VideoFilterPlan BuildVideoFilter(CropSettings crop, int sourceWidth, int sourceHeight, int? capShortSide)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        crop = NormalizeCrop(crop ?? CropSettings.Default(sw, sh), sw, sh);
        if (crop.Framing == CropFraming.Crop)
        {
            var box = EffectiveCropBox(crop, sw, sh);
            var full = FullBox(sw, sh);
            var hasCrop = box != full;
            var output = ComputeCropOutput(sw, sh, crop, capShortSide);
            var parts = new List<string>(2);
            if (hasCrop)
            {
                parts.Add(FormattableString.Invariant($"crop={box.Width}:{box.Height}:{box.X}:{box.Y}"));
            }

            if (output.Width != box.Width || output.Height != box.Height)
            {
                parts.Add(FormattableString.Invariant($"scale={output.Width}:{output.Height}"));
            }

            var vf = parts.Count > 0 ? string.Join(",", parts) : null;
            var changed = hasCrop || output.Width != sw || output.Height != sh;
            return new VideoFilterPlan(vf, null, output.Width, output.Height, changed);
        }

        var (cw, ch) = ComputeCanvasOutput(sw, sh, crop, capShortSide);
        if (crop.Framing == CropFraming.BlurFill)
        {
            var radius = Math.Max(8, (int)Math.Round(Math.Min(cw, ch) * 0.03, MidpointRounding.AwayFromZero));
            var graph = string.Create(
                CultureInfo.InvariantCulture,
                $"[0:v]split=2[bgsrc][fgsrc];[bgsrc]scale={cw}:{ch}:force_original_aspect_ratio=increase:force_divisible_by=2,crop={cw}:{ch},boxblur={radius}:2[bg];[fgsrc]scale={cw}:{ch}:force_original_aspect_ratio=decrease:force_divisible_by=2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuv420p[outv]");
            return new VideoFilterPlan(null, graph, cw, ch, true);
        }
        else
        {
            var graph = string.Create(
                CultureInfo.InvariantCulture,
                $"[0:v]scale={cw}:{ch}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={cw}:{ch}:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p[outv]");
            return new VideoFilterPlan(null, graph, cw, ch, true);
        }
    }

    public static string? BuildMpvVideoCrop(CropSettings crop, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        crop = NormalizeCrop(crop ?? CropSettings.Default(sw, sh), sw, sh);
        if (crop.Framing != CropFraming.Crop)
        {
            return null;
        }

        var box = EffectiveCropBox(crop, sw, sh);
        if (box == FullBox(sw, sh))
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{box.Width}x{box.Height}+{box.X}+{box.Y}");
    }

    public static (int Width, int Height) PreviewCanvas(int sourceWidth, int sourceHeight, CropSettings crop)
    {
        var (cw, ch) = ComputeCanvasOutput(sourceWidth, sourceHeight, crop, null);
        var longSide = Math.Max(cw, ch);
        if (longSide <= PreviewMaxLongSide)
        {
            return (cw, ch);
        }

        if (cw >= ch)
        {
            var w = PreviewMaxLongSide;
            var h = Math.Max(2, EvenRound(w * (double)ch / cw));
            return (w, h);
        }
        else
        {
            var h = PreviewMaxLongSide;
            var w = Math.Max(2, EvenRound(h * (double)cw / ch));
            return (w, h);
        }
    }

    public static string? BuildPreviewGraph(CropSettings crop, int sourceWidth, int sourceHeight)
    {
        var (sw, sh) = SafeSource(sourceWidth, sourceHeight);
        crop = NormalizeCrop(crop ?? CropSettings.Default(sw, sh), sw, sh);
        if (crop.Framing == CropFraming.Crop)
        {
            return null;
        }

        var (cw, ch) = PreviewCanvas(sw, sh, crop);
        if (crop.Framing == CropFraming.BlurFill)
        {
            var radius = Math.Max(8, (int)Math.Round(Math.Min(cw, ch) * 0.03, MidpointRounding.AwayFromZero));
            return string.Create(
                CultureInfo.InvariantCulture,
                $"split=2[bgsrc][fgsrc];[bgsrc]scale={cw}:{ch}:force_original_aspect_ratio=increase:force_divisible_by=2,crop={cw}:{ch},boxblur={radius}:2[bg];[fgsrc]scale={cw}:{ch}:force_original_aspect_ratio=decrease:force_divisible_by=2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuv420p");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"scale={cw}:{ch}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={cw}:{ch}:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p");
    }

    public static string? BuildPreviewVf(CropSettings crop, int sourceWidth, int sourceHeight)
    {
        var graph = BuildPreviewGraph(crop, sourceWidth, sourceHeight);
        return graph is null ? null : "lavfi=[" + graph + "]";
    }
}
