using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    // =====================================================================
    // SVG viewing and image viewer scrolling
    // =====================================================================

    private static Task SvgChecks()
    {
        // Path data: absolute, relative, implicit line repeats, curves, packed arc flags, fill rule.
        var triangle = (PathGeometry)SvgRenderer.ParsePathGeometry("M0 0 L10 0 L10 10 Z");
        Equal(1, triangle.Figures.Count, "triangle figure count");
        Check(triangle.Figures[0].IsClosed, "Z closes the path figure");
        Check(Math.Abs(triangle.Bounds.X) < 1e-9 && Math.Abs(triangle.Bounds.Y) < 1e-9 &&
              Math.Abs(triangle.Bounds.Width - 10) < 1e-9 && Math.Abs(triangle.Bounds.Height - 10) < 1e-9,
            "absolute path bounds: " + triangle.Bounds);

        var relative = (PathGeometry)SvgRenderer.ParsePathGeometry("m10 10 l5 0 v5 h-5 z");
        Check(Math.Abs(relative.Bounds.X - 10) < 1e-9 && Math.Abs(relative.Bounds.Y - 10) < 1e-9 &&
              Math.Abs(relative.Bounds.Width - 5) < 1e-9 && Math.Abs(relative.Bounds.Height - 5) < 1e-9,
            "relative path bounds: " + relative.Bounds);

        var implicitLine = (PathGeometry)SvgRenderer.ParsePathGeometry("M0 0 10 0 10 10");
        Equal(1, implicitLine.Figures.Count, "implicit move repeats stay in one figure");
        Equal(2, implicitLine.Figures[0].Segments.Count, "coordinate pairs after M are line segments");

        var multi = (PathGeometry)SvgRenderer.ParsePathGeometry("M0 0 h10 v10 h-10 z M20 20 h5 v5 h-5 z");
        Equal(2, multi.Figures.Count, "two closed subpaths");

        var arc = (PathGeometry)SvgRenderer.ParsePathGeometry("M10 10 a5 5 0 0110 0");
        Check(arc.Figures[0].Segments.Count == 1 && arc.Figures[0].Segments[0] is ArcSegment arcSegment &&
              arcSegment.SweepDirection == SweepDirection.Clockwise && Math.Abs(arcSegment.Size.Width - 5) < 1e-9 &&
              Math.Abs(arcSegment.Point.X - 20) < 1e-9,
            "packed arc flags parse as an arc");

        var curves = (PathGeometry)SvgRenderer.ParsePathGeometry("M0 0 C 0 10 10 10 10 0 S 20 -10 20 0 Q 25 5 30 0 T 40 0");
        Equal(1, curves.Figures.Count, "curve figure count");
        Equal(4, curves.Figures[0].Segments.Count, "cubic, smooth cubic, quadratic and smooth quadratic segments");

        var evenOdd = (PathGeometry)SvgRenderer.ParsePathGeometry("M0 0 h10 v10 h-10 z", evenOdd: true);
        Equal(FillRule.EvenOdd, evenOdd.FillRule, "even-odd fill rule is kept");

        var pathError = false;
        try
        {
            SvgRenderer.ParsePathGeometry("M0 0 L");
        }
        catch (FormatException)
        {
            pathError = true;
        }

        Check(pathError, "incomplete path data throws FormatException");

        // Width, height, viewBox and the drawing bounds that the viewer lays out.
        var simple = SvgRenderer.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"200\" height=\"100\" viewBox=\"0 0 100 50\">" +
            "<rect x=\"10\" y=\"10\" width=\"20\" height=\"10\" fill=\"#ff0000\"/></svg>");
        Equal(200.0, simple.Width, "svg width comes from the width attribute");
        Equal(100.0, simple.Height, "svg height comes from the height attribute");
        Check(Math.Abs(simple.Source.Width - 200) < 0.001 && Math.Abs(simple.Source.Height - 100) < 0.001,
            "drawing bounds match the logical size: " + simple.Source.Width + " x " + simple.Source.Height);
        var simplePixels = RenderSvg(simple, 200, 100);
        Check(SvgPixelIs(simplePixels, 200, 40, 30, 255, 0, 0, 255), "viewBox scales the red rect to 2x: " + SvgPixelText(simplePixels, 200, 40, 30));
        Check(SvgPixelAlpha(simplePixels, 200, 5, 5) == 0, "background stays transparent");
        Check(SvgPixelAlpha(simplePixels, 200, 70, 30) == 0, "outside the rect stays transparent");

        var viewBoxOnly = SvgRenderer.Parse(
            "<svg viewBox=\"0 0 24 24\"><path d=\"M0 0h24v24H0z\" fill=\"#0000ff\"/></svg>");
        Check(viewBoxOnly.Width == 24 && viewBoxOnly.Height == 24, "viewBox alone sets a 24 x 24 size");
        var viewBoxPixels = RenderSvg(viewBoxOnly, 24, 24);
        Check(SvgPixelIs(viewBoxPixels, 24, 12, 12, 0, 0, 255, 255), "path fills the viewBox image");

        var widthOnly = SvgRenderer.Parse("<svg width=\"48\" viewBox=\"0 0 24 12\"><rect width=\"24\" height=\"12\" fill=\"#00ff00\"/></svg>");
        Check(widthOnly.Width == 48 && Math.Abs(widthOnly.Height - 24) < 1e-9, "height follows the viewBox aspect ratio");

        var overflow = SvgRenderer.Parse(
            "<svg width=\"40\" height=\"20\" viewBox=\"0 0 40 20\"><rect x=\"500\" y=\"500\" width=\"10\" height=\"10\" fill=\"#ffffff\"/></svg>");
        Check(Math.Abs(overflow.Source.Width - 40) < 0.001 && Math.Abs(overflow.Source.Height - 20) < 0.001,
            "content outside the viewBox does not change the drawing bounds: " + overflow.Source.Width + " x " + overflow.Source.Height);
        var overflowPixels = RenderSvg(overflow, 40, 20);
        Check(overflowPixels.All(value => value == 0), "content outside the viewBox is clipped away");

        // Transforms: the list is applied right to left (scale first, then translate).
        var moved = SvgRenderer.Parse(
            "<svg width=\"100\" height=\"100\" viewBox=\"0 0 100 100\">" +
            "<rect x=\"0\" y=\"0\" width=\"10\" height=\"10\" fill=\"#0000ff\" transform=\"translate(20,30) scale(2)\"/></svg>");
        var movedPixels = RenderSvg(moved, 100, 100);
        Check(SvgPixelIs(movedPixels, 100, 30, 40, 0, 0, 255, 255), "transform scales the rect 2x and moves it: " + SvgPixelText(movedPixels, 100, 30, 40));
        Check(SvgPixelAlpha(movedPixels, 100, 5, 5) == 0, "the untransformed corner is empty");

        var rotated = SvgRenderer.Parse(
            "<svg width=\"100\" height=\"100\" viewBox=\"0 0 100 100\">" +
            "<rect x=\"40\" y=\"10\" width=\"20\" height=\"20\" fill=\"#ff0000\" transform=\"rotate(90 50 50)\"/></svg>");
        var rotatedPixels = RenderSvg(rotated, 100, 100);
        Check(SvgPixelIs(rotatedPixels, 100, 80, 50, 255, 0, 0, 255), "rotate around a center moves the top rect to the right (clockwise): " + SvgPixelText(rotatedPixels, 100, 80, 50));
        Check(SvgPixelAlpha(rotatedPixels, 100, 50, 20) == 0, "the old rect spot is empty after rotation");

        // Styles: CSS class rules, inline style priority and named colors.
        var css = SvgRenderer.Parse(
            "<svg width=\"20\" height=\"20\"><style>.a { fill: #00ff00; }</style><rect class=\"a\" width=\"20\" height=\"20\" fill=\"#ff0000\"/></svg>");
        Check(SvgPixelIs(RenderSvg(css, 20, 20), 20, 10, 10, 0, 255, 0, 255), "CSS class rule overrides the fill attribute");

        var inline = SvgRenderer.Parse(
            "<svg width=\"20\" height=\"20\"><rect width=\"20\" height=\"20\" fill=\"#ff0000\" style=\"fill: rgb(0, 0, 255); opacity: 1\"/></svg>");
        Check(SvgPixelIs(RenderSvg(inline, 20, 20), 20, 10, 10, 0, 0, 255, 255), "inline style overrides the fill attribute");

        var named = SvgRenderer.Parse("<svg width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\" fill=\"rebeccapurple\"/></svg>");
        var namedPixels = RenderSvg(named, 10, 10);
        Check(SvgPixelAlpha(namedPixels, 10, 5, 5) == 255, "named color fill draws");
        Check(!SvgPixelIs(namedPixels, 10, 5, 5, 0, 0, 0, 255), "named color is not black");

        // Gradients (objectBoundingBox default) and opacity.
        var gradient = SvgRenderer.Parse(
            "<svg width=\"100\" height=\"20\" viewBox=\"0 0 100 20\"><defs>" +
            "<linearGradient id=\"g\"><stop offset=\"0\" stop-color=\"#ff0000\"/><stop offset=\"1\" stop-color=\"#0000ff\"/></linearGradient>" +
            "</defs><rect width=\"100\" height=\"20\" fill=\"url(#g)\"/></svg>");
        var gradientPixels = RenderSvg(gradient, 100, 20);
        Check(SvgPixelIsClose(gradientPixels, 100, 2, 10, 255, 0, 0, 255, 12), "gradient starts red: " + SvgPixelText(gradientPixels, 100, 2, 10));
        Check(SvgPixelIsClose(gradientPixels, 100, 97, 10, 0, 0, 255, 255, 12), "gradient ends blue: " + SvgPixelText(gradientPixels, 100, 97, 10));

        var half = SvgRenderer.Parse("<svg width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\" fill=\"#ffffff\" fill-opacity=\"0.5\"/></svg>");
        var halfAlpha = SvgPixelAlpha(RenderSvg(half, 10, 10), 10, 5, 5);
        Check(halfAlpha is >= 120 and <= 136, "fill opacity 0.5 gives about half alpha: " + halfAlpha);

        var groupOpacity = SvgRenderer.Parse(
            "<svg width=\"10\" height=\"10\"><g opacity=\"0.5\"><rect width=\"10\" height=\"10\" fill=\"#ffffff\"/></g></svg>");
        var groupAlpha = SvgPixelAlpha(RenderSvg(groupOpacity, 10, 10), 10, 5, 5);
        Check(groupAlpha is >= 120 and <= 136, "group opacity 0.5 gives about half alpha: " + groupAlpha);

        // Stroke, line cap and dashes.
        var stroke = SvgRenderer.Parse(
            "<svg width=\"40\" height=\"40\"><line x1=\"5\" y1=\"20\" x2=\"35\" y2=\"20\" stroke=\"#ffff00\" stroke-width=\"8\" fill=\"#ff0000\"/></svg>");
        var strokePixels = RenderSvg(stroke, 40, 40);
        Check(SvgPixelIs(strokePixels, 40, 20, 20, 255, 255, 0, 255), "stroke color draws the line: " + SvgPixelText(strokePixels, 40, 20, 20));
        Check(SvgPixelAlpha(strokePixels, 40, 20, 5) == 0, "lines have no fill");

        // use / defs, xlink:href and a reference cycle (must not hang).
        var use = SvgRenderer.Parse(
            "<svg width=\"40\" height=\"40\" xmlns:xlink=\"http://www.w3.org/1999/xlink\"><defs>" +
            "<circle id=\"dot\" cx=\"0\" cy=\"0\" r=\"6\" fill=\"#ff0000\"/></defs>" +
            "<use xlink:href=\"#dot\" x=\"20\" y=\"20\"/></svg>");
        var usePixels = RenderSvg(use, 40, 40);
        Check(SvgPixelIs(usePixels, 40, 20, 20, 255, 0, 0, 255), "use draws the referenced circle at x/y: " + SvgPixelText(usePixels, 40, 20, 20));
        Check(SvgPixelAlpha(usePixels, 40, 2, 2) == 0, "use leaves the corner empty");

        var cycle = SvgRenderer.Parse(
            "<svg width=\"10\" height=\"10\"><defs><g id=\"a\"><use href=\"#b\"/></g><g id=\"b\"><use href=\"#a\"/></g></defs>" +
            "<rect width=\"10\" height=\"10\" fill=\"#00ff00\"/></svg>");
        Check(SvgPixelIs(RenderSvg(cycle, 10, 10), 10, 5, 5, 0, 255, 0, 255), "use reference cycles do not hang or break the drawing");

        // Clip path.
        var clip = SvgRenderer.Parse(
            "<svg width=\"40\" height=\"40\"><defs><clipPath id=\"c\"><rect x=\"0\" y=\"0\" width=\"20\" height=\"40\"/></clipPath></defs>" +
            "<rect width=\"40\" height=\"40\" fill=\"#00ff00\" clip-path=\"url(#c)\"/></svg>");
        var clipPixels = RenderSvg(clip, 40, 40);
        Check(SvgPixelIs(clipPixels, 40, 10, 20, 0, 255, 0, 255), "clip path keeps the covered half");
        Check(SvgPixelAlpha(clipPixels, 40, 30, 20) == 0, "clip path hides the other half");

        // Background removal through fill-rule and a broken path that must not hide its siblings.
        var evenOddRing = SvgRenderer.Parse(
            "<svg width=\"30\" height=\"30\" viewBox=\"0 0 30 30\"><path fill-rule=\"evenodd\" fill=\"#ffffff\" " +
            "d=\"M0 0 H30 V30 H0 Z M10 10 H20 V20 H10 Z\"/></svg>");
        var ringPixels = RenderSvg(evenOddRing, 30, 30);
        Check(SvgPixelIs(ringPixels, 30, 5, 15, 255, 255, 255, 255), "even-odd outer area is filled");
        Check(SvgPixelAlpha(ringPixels, 30, 15, 15) == 0, "even-odd hole stays empty");

        var brokenPath = SvgRenderer.Parse(
            "<svg width=\"20\" height=\"20\"><path d=\"M0 0 L\" fill=\"#ff0000\"/><rect width=\"20\" height=\"20\" fill=\"#0000ff\"/></svg>");
        Check(SvgPixelIs(RenderSvg(brokenPath, 20, 20), 20, 10, 10, 0, 0, 255, 255), "a broken path is skipped and the other shapes draw");

        // Simple text becomes vector geometry.
        var text = SvgRenderer.Parse(
            "<svg width=\"140\" height=\"40\"><text x=\"6\" y=\"30\" font-family=\"Segoe UI, sans-serif\" font-size=\"24\" fill=\"#ffffff\">Hi</text></svg>");
        var textPixels = RenderSvg(text, 140, 40);
        Check(textPixels.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 0), "text draws visible pixels");

        // 8-digit and 4-digit hex colors use CSS byte order (#RRGGBBAA / #RGBA). RenderTargetBitmap stores
        // premultiplied colors, so the color channels are scaled by alpha.
        var hexAlpha = SvgRenderer.Parse("<svg width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\" fill=\"#ff000080\"/></svg>");
        var hexAlphaPixels = RenderSvg(hexAlpha, 10, 10);
        Check(SvgPixelIsClose(hexAlphaPixels, 10, 5, 5, 128, 0, 0, 128, 2), "8-digit hex is red with half alpha: " + SvgPixelText(hexAlphaPixels, 10, 5, 5));
        var shortHex = SvgRenderer.Parse("<svg width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\" fill=\"#0f08\"/></svg>");
        var shortHexPixels = RenderSvg(shortHex, 10, 10);
        Check(SvgPixelIsClose(shortHexPixels, 10, 5, 5, 0, 136, 0, 136, 2), "4-digit hex is green with 53% alpha: " + SvgPixelText(shortHexPixels, 10, 5, 5));

        // Percentages resolve against the SVG user viewport (the viewBox size), not the pixel size.
        var percent = SvgRenderer.Parse(
            "<svg width=\"100\" height=\"50\" viewBox=\"0 0 10 5\">" +
            "<rect width=\"100%\" height=\"100%\" fill=\"#00ffff\"/>" +
            "<rect x=\"50%\" y=\"50%\" width=\"50%\" height=\"50%\" fill=\"#ff00ff\"/></svg>");
        var percentPixels = RenderSvg(percent, 100, 50);
        Check(SvgPixelIs(percentPixels, 100, 5, 5, 0, 255, 255, 255), "100% rect fills the viewport: " + SvgPixelText(percentPixels, 100, 5, 5));
        Check(SvgPixelIs(percentPixels, 100, 75, 37, 255, 0, 255, 255), "50% x/y/width/height rect lands in the bottom right quarter: " + SvgPixelText(percentPixels, 100, 75, 37));
        Check(SvgPixelIs(percentPixels, 100, 20, 40, 0, 255, 255, 255), "the bottom left quarter stays cyan");

        var userGradient = SvgRenderer.Parse(
            "<svg width=\"200\" height=\"20\" viewBox=\"0 0 100 10\"><defs>" +
            "<linearGradient id=\"ug\" gradientUnits=\"userSpaceOnUse\" x1=\"0%\" y1=\"0\" x2=\"100%\" y2=\"0\">" +
            "<stop offset=\"0\" stop-color=\"#ff0000\"/><stop offset=\"1\" stop-color=\"#0000ff\"/></linearGradient>" +
            "</defs><rect width=\"100\" height=\"10\" fill=\"url(#ug)\"/></svg>");
        var userGradientPixels = RenderSvg(userGradient, 200, 20);
        Check(SvgPixelIsClose(userGradientPixels, 200, 2, 10, 255, 0, 0, 255, 14), "userSpaceOnUse gradient 0% starts red: " + SvgPixelText(userGradientPixels, 200, 2, 10));
        Check(SvgPixelIsClose(userGradientPixels, 200, 197, 10, 0, 0, 255, 255, 14), "userSpaceOnUse gradient 100% ends blue in user units: " + SvgPixelText(userGradientPixels, 200, 197, 10));

        // symbol with a viewBox placed through use with width/height.
        var symbol = SvgRenderer.Parse(
            "<svg width=\"40\" height=\"40\" viewBox=\"0 0 40 40\"><defs>" +
            "<symbol id=\"s\" viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\" fill=\"#00ffff\"/></symbol>" +
            "</defs><use href=\"#s\" x=\"10\" y=\"10\" width=\"20\" height=\"20\"/></svg>");
        var symbolPixels = RenderSvg(symbol, 40, 40);
        Check(SvgPixelIs(symbolPixels, 40, 20, 20, 0, 255, 255, 255), "symbol viewBox maps into the use width/height: " + SvgPixelText(symbolPixels, 40, 20, 20));
        Check(SvgPixelIs(symbolPixels, 40, 11, 11, 0, 255, 255, 255), "symbol starts at the use x/y");
        Check(SvgPixelAlpha(symbolPixels, 40, 5, 5) == 0 && SvgPixelAlpha(symbolPixels, 40, 31, 31) == 0, "symbol stays inside the use box");

        // Skipped SVG parts are reported so the viewer can show a note.
        var withSkipped = SvgRenderer.Parse(
            "<svg width=\"10\" height=\"10\"><defs><filter id=\"f\"><feGaussianBlur stdDeviation=\"2\"/></filter>" +
            "<mask id=\"m\"><rect width=\"10\" height=\"10\" fill=\"#ffffff\"/></mask></defs>" +
            "<rect width=\"10\" height=\"10\" fill=\"#00ff00\"/></svg>");
        Check(withSkipped.SkippedParts.Contains("filters") && withSkipped.SkippedParts.Contains("masks"),
            "skipped parts list filters and masks: " + string.Join(", ", withSkipped.SkippedParts));
        Check(simple.SkippedParts.Count == 0, "a plain SVG has no skipped parts");
        var externalImage = SvgRenderer.Parse("<svg width=\"10\" height=\"10\"><image href=\"photo.png\" width=\"10\" height=\"10\"/></svg>");
        Check(externalImage.SkippedParts.Contains("external images"), "external image references are reported");

        // Invalid input fails with a normal exception type that the viewer shows in its error panel.
        var xmlError = false;
        try
        {
            SvgRenderer.Parse("<svg><rect");
        }
        catch (XmlException)
        {
            xmlError = true;
        }

        Check(xmlError, "broken XML throws XmlException");
        var rootError = false;
        try
        {
            SvgRenderer.Parse("<html><body/></html>");
        }
        catch (InvalidDataException)
        {
            rootError = true;
        }

        Check(rootError, "a file without an svg root throws InvalidDataException");

        // Image routing, SVG edit lock and the Details window data.
        Check(ImageFiles.IsSupportedImage("C:/pics/logo.svg") && ImageFiles.IsSupportedImage("C:/pics/LOGO.SVG"), "SVG files route to the image viewer");
        Check(ImageFiles.DialogPattern.Contains("*.svg"), "image picker patterns include SVG");
        Check(ImageFiles.IsSvg("C:/pics/logo.svg") && !ImageFiles.IsSvg("C:/pics/logo.png") && !ImageFiles.IsSvg(null), "IsSvg helper");

        using var dir = new TempDir("svg");
        var svgPath = Path.Combine(dir.Path, "logo.svg");
        File.WriteAllText(svgPath,
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"120\" height=\"60\" viewBox=\"0 0 12 6\">" +
            "<title>Logo</title><desc>Test mark</desc><rect width=\"12\" height=\"6\" fill=\"#f00\"/></svg>");
        var split = ImageFiles.SplitInputs(new[] { svgPath });
        Check(split.ImageFiles.Count == 1 && split.OtherInputs.Count == 0, "a dropped SVG file opens in the image viewer");

        var folder = Path.Combine(dir.Path, "icons");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "b.svg"), "<svg/>");
        File.WriteAllText(Path.Combine(folder, "a.svg"), "<svg/>");
        var folderSplit = ImageFiles.SplitInputs(new[] { folder });
        Equal(2, folderSplit.ImageFiles.Count, "an SVG-only folder opens in the image viewer");
        Equal("a.svg", Path.GetFileName(folderSplit.ImageFiles[0]), "folder SVGs use natural order");

        var snapshot = MediaMetadataService.Read(svgPath, new AppSettings());
        Check(snapshot.IsImage, "SVG is an image for the Details window");
        Equal("SVG vector image", snapshot.FormatLabel, "SVG format label");
        Check(!snapshot.CanEditTags && !snapshot.CanAddTags, "SVG details are read-only");
        Check(snapshot.Info.Any(tag => tag.Key == "Dimensions" && tag.Value == "120 x 60"), "SVG dimensions row");
        Check(snapshot.Info.Any(tag => tag.Key == "ViewBox" && tag.Value == "0 0 12 6"), "SVG viewBox row");
        Check(snapshot.ExtraTags.Any(tag => tag.Key == "Title" && tag.Value == "Logo"), "SVG title row");
        Check(snapshot.ExtraTags.Any(tag => tag.Key == "Description" && tag.Value == "Test mark"), "SVG description row");

        var viewBoxPath = Path.Combine(dir.Path, "icon.svg");
        File.WriteAllText(viewBoxPath, "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"><circle cx=\"12\" cy=\"12\" r=\"10\" fill=\"#123456\"/></svg>");
        var viewBoxSnapshot = MediaMetadataService.Read(viewBoxPath, new AppSettings());
        Check(viewBoxSnapshot.Info.Any(tag => tag.Key == "Dimensions" && tag.Value == "24 x 24 (from viewBox)"),
            "viewBox-only SVG details show sizes from the viewBox");

        var brokenPath2 = Path.Combine(dir.Path, "broken.svg");
        File.WriteAllText(brokenPath2, "<svg><rect");
        var brokenSnapshot = MediaMetadataService.Read(brokenPath2, new AppSettings());
        Check(brokenSnapshot.IsImage && brokenSnapshot.FormatLabel == "SVG vector image", "a broken SVG still shows as an image in Details");
        Check(brokenSnapshot.Info.Any(tag => tag.Key == "SVG" && tag.Value.StartsWith("The SVG file could not be read", StringComparison.Ordinal)), "broken SVG details show a read error row");

        return Task.CompletedTask;
    }

    private static byte[] RenderSvg(SvgImage svg, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(svg.Source, new Rect(0, 0, width, height));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static byte SvgPixelAlpha(byte[] pixels, int width, int x, int y)
    {
        var index = (y * width + x) * 4;
        return pixels[index + 3];
    }

    private static bool SvgPixelIs(byte[] pixels, int width, int x, int y, byte red, byte green, byte blue, byte alpha)
    {
        var index = (y * width + x) * 4;
        return pixels[index] == blue && pixels[index + 1] == green && pixels[index + 2] == red && pixels[index + 3] == alpha;
    }

    private static bool SvgPixelIsClose(byte[] pixels, int width, int x, int y, byte red, byte green, byte blue, byte alpha, int tolerance)
    {
        var index = (y * width + x) * 4;
        return Math.Abs(pixels[index] - blue) <= tolerance
            && Math.Abs(pixels[index + 1] - green) <= tolerance
            && Math.Abs(pixels[index + 2] - red) <= tolerance
            && Math.Abs(pixels[index + 3] - alpha) <= tolerance;
    }

    private static string SvgPixelText(byte[] pixels, int width, int x, int y)
    {
        var index = (y * width + x) * 4;
        return $"B={pixels[index]} G={pixels[index + 1]} R={pixels[index + 2]} A={pixels[index + 3]}";
    }
}
