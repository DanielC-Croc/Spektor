using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;

namespace Spektor.Services;

/// <summary>An SVG file parsed into a WPF drawing that stays sharp at every zoom level.</summary>
public sealed class SvgImage
{
    public SvgImage(DrawingImage source, double width, double height, IReadOnlyList<string>? skippedParts = null)
    {
        Source = source;
        Width = width;
        Height = height;
        SkippedParts = skippedParts ?? Array.Empty<string>();
    }

    /// <summary>Vector image source for the viewer. Its bounds are exactly (0, 0, Width, Height).</summary>
    public DrawingImage Source { get; }

    public double Width { get; }

    public double Height { get; }

    /// <summary>Names of SVG parts that were skipped (for example "filters" or "external images").</summary>
    public IReadOnlyList<string> SkippedParts { get; }
}

/// <summary>
/// Built-in SVG reader for the image viewer. It uses only the .NET XML reader and WPF drawing types,
/// with no extra packages. Supported: svg, g, a, switch, use, defs, symbol, shapes (rect, circle,
/// ellipse, line, polyline, polygon and path with lines, curves and arcs), fill/stroke with opacity
/// and dashes, fill-rule, transforms, linear and radial gradients, clip paths, CSS style elements and
/// simple text. Unsupported parts (filters, masks, patterns, markers, scripts, animations, external
/// images) are skipped. Scripts never run and no external file or network resource is loaded.
/// </summary>
public static class SvgRenderer
{
    public const long MaxFileBytes = 20L * 1024 * 1024;
    private const int MaxElements = 100_000;
    private const int MaxDepth = 64;

    private static readonly Regex NumberRegex = new(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CssCommentRegex = new(@"/\*.*?\*/", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex TransformRegex = new(@"([a-zA-Z]+)\s*\(([^)]*)\)", RegexOptions.Compiled);
    private static readonly Regex UrlRegex = new(@"^url\(\s*(['""]?)#([^'"")\s]+)\1\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> StyleProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "fill", "fill-opacity", "fill-rule", "stroke", "stroke-opacity", "stroke-width", "stroke-linecap",
        "stroke-linejoin", "stroke-miterlimit", "stroke-dasharray", "stroke-dashoffset", "color",
        "font-family", "font-size", "font-weight", "font-style", "text-anchor", "visibility",
        "opacity", "display", "clip-path", "stop-color", "stop-opacity"
    };

    // =====================================================================
    // Loading and parsing
    // =====================================================================

    public static SvgImage Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("The SVG file is no longer at this location.", path);
        }

        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The SVG file is too large to open (limit 20 MB).");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = XmlReader.Create(stream, ReaderSettings());
        return ParseDocument(XDocument.Load(reader, LoadOptions.None));
    }

    public static SvgImage Parse(string svgText)
    {
        if (string.IsNullOrWhiteSpace(svgText))
        {
            throw new InvalidDataException("The SVG file is empty.");
        }

        using var text = new StringReader(svgText);
        using var reader = XmlReader.Create(text, ReaderSettings());
        return ParseDocument(XDocument.Load(reader, LoadOptions.None));
    }

    private static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = MaxFileBytes * 4,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };

    private static SvgImage ParseDocument(XDocument document)
    {
        var root = document.Root;
        if (root is null || !NameIs(root, "svg"))
        {
            throw new InvalidDataException("The file does not contain an SVG root element.");
        }

        var context = new SvgContext();
        foreach (var element in document.Descendants())
        {
            var id = element.Attribute("id")?.Value;
            if (!string.IsNullOrEmpty(id))
            {
                context.Ids.TryAdd(id, element);
            }
        }

        LoadStyles(document, context);

        // Logical size: width/height when given in pixels (or other absolute units), else the viewBox size.
        var viewBox = TryParseViewBox(Attr(root, "viewBox"));
        var widthText = Attr(root, "width");
        var heightText = Attr(root, "height");
        double width = 0;
        double height = 0;
        var widthKnown = TryParseRootLength(widthText, out width);
        var heightKnown = TryParseRootLength(heightText, out height);
        double logicalWidth;
        double logicalHeight;
        if (widthKnown && heightKnown)
        {
            logicalWidth = width;
            logicalHeight = height;
        }
        else if (widthKnown && viewBox is not null)
        {
            logicalWidth = width;
            logicalHeight = width * viewBox.Value.Height / viewBox.Value.Width;
        }
        else if (heightKnown && viewBox is not null)
        {
            logicalHeight = height;
            logicalWidth = height * viewBox.Value.Width / viewBox.Value.Height;
        }
        else if (viewBox is not null)
        {
            logicalWidth = viewBox.Value.Width;
            logicalHeight = viewBox.Value.Height;
        }
        else
        {
            logicalWidth = 300;
            logicalHeight = 150;
        }

        logicalWidth = Math.Clamp(logicalWidth, 1, 100_000);
        logicalHeight = Math.Clamp(logicalHeight, 1, 100_000);
        context.Width = logicalWidth;
        context.Height = logicalHeight;
        context.UserWidth = viewBox?.Width ?? logicalWidth;
        context.UserHeight = viewBox?.Height ?? logicalHeight;
        var skippedParts = FindSkippedParts(document);

        var rootState = ResolveStyle(root, new SvgState(), context).State;
        var content = new DrawingGroup();
        foreach (var child in root.Elements())
        {
            var drawing = Build(child, rootState, context, 0, new HashSet<string>(StringComparer.Ordinal));
            if (drawing is not null)
            {
                content.Children.Add(drawing);
            }
        }

        // The viewBox maps SVG user units into the logical (0, 0, width, height) box. Everything outside
        // that box is clipped, and an invisible rectangle pins the drawing bounds to the box so the
        // viewer can size the image exactly.
        var mapped = new DrawingGroup();
        if (viewBox is not null)
        {
            mapped.Transform = new MatrixTransform(ViewBoxMatrix(viewBox.Value, logicalWidth, logicalHeight, Attr(root, "preserveAspectRatio")));
        }

        mapped.Children.Add(content);

        var viewport = new DrawingGroup
        {
            ClipGeometry = new RectangleGeometry(new Rect(0, 0, logicalWidth, logicalHeight))
        };
        viewport.Children.Add(mapped);

        var rootGroup = new DrawingGroup();
        rootGroup.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, logicalWidth, logicalHeight))));
        rootGroup.Children.Add(viewport);

        return new SvgImage(new DrawingImage(rootGroup), logicalWidth, logicalHeight, skippedParts);
    }

    private static List<string> FindSkippedParts(XDocument document)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in document.Descendants())
        {
            switch (element.Name.LocalName)
            {
                case "filter":
                    found.Add("filters");
                    break;
                case "mask":
                    found.Add("masks");
                    break;
                case "pattern":
                    found.Add("patterns");
                    break;
                case "marker":
                    found.Add("markers");
                    break;
                case "script":
                    found.Add("scripts");
                    break;
                case "animate":
                case "animateTransform":
                case "animateMotion":
                case "set":
                    found.Add("animations");
                    break;
                case "foreignObject":
                    found.Add("embedded HTML");
                    break;
                case "image":
                    var href = Href(element);
                    if (!string.IsNullOrEmpty(href) && !href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add("external images");
                    }

                    break;
            }
        }

        var ordered = new List<string>();
        foreach (var name in new[] { "filters", "masks", "patterns", "markers", "animations", "scripts", "embedded HTML", "external images" })
        {
            if (found.Contains(name))
            {
                ordered.Add(name);
            }
        }

        return ordered;
    }

    private static Rect? TryParseViewBox(string? text)
    {
        var numbers = ParseNumberList(text);
        if (numbers.Count < 4 || numbers[2] <= 0 || numbers[3] <= 0)
        {
            return null;
        }

        return new Rect(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    private static Matrix ViewBoxMatrix(Rect viewBox, double width, double height, string? preserveAspectRatio)
    {
        var align = "xMidYMid";
        var meet = true;
        var value = (preserveAspectRatio ?? "").Trim();
        if (value.Length > 0)
        {
            var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count > 0 && parts[0].Equals("defer", StringComparison.OrdinalIgnoreCase))
            {
                parts.RemoveAt(0);
            }

            if (parts.Count > 0)
            {
                align = parts[0];
            }

            if (parts.Count > 1 && parts[1].Equals("slice", StringComparison.OrdinalIgnoreCase))
            {
                meet = false;
            }
        }

        var scaleX = width / viewBox.Width;
        var scaleY = height / viewBox.Height;
        double sx;
        double sy;
        if (align.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            sx = scaleX;
            sy = scaleY;
        }
        else
        {
            var uniform = meet ? Math.Min(scaleX, scaleY) : Math.Max(scaleX, scaleY);
            sx = uniform;
            sy = uniform;
        }

        var fx = 0.5;
        var fy = 0.5;
        if (align.Length >= 8)
        {
            fx = align.StartsWith("xMin", StringComparison.OrdinalIgnoreCase) ? 0
                : align.StartsWith("xMax", StringComparison.OrdinalIgnoreCase) ? 1
                : 0.5;
            fy = align.EndsWith("YMin", StringComparison.OrdinalIgnoreCase) ? 0
                : align.EndsWith("YMax", StringComparison.OrdinalIgnoreCase) ? 1
                : 0.5;
        }

        var tx = (width - viewBox.Width * sx) * fx - viewBox.X * sx;
        var ty = (height - viewBox.Height * sy) * fy - viewBox.Y * sy;
        return new Matrix(sx, 0, 0, sy, tx, ty);
    }

    // =====================================================================
    // Style, CSS and transforms
    // =====================================================================

    private static (SvgState State, Dictionary<string, string> Own) ResolveStyle(XElement element, SvgState parent, SvgContext context)
    {
        var state = parent.Clone();
        var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration || attribute.Name.Namespace != XNamespace.None)
            {
                continue;
            }

            if (StyleProperties.Contains(attribute.Name.LocalName))
            {
                ApplyDeclaration(state, own, attribute.Name.LocalName, attribute.Value);
            }
        }

        if (context.Rules.Count > 0)
        {
            List<(int Specificity, int Order, CssRule Rule)>? matched = null;
            foreach (var rule in context.Rules)
            {
                if (!Matches(rule, element))
                {
                    continue;
                }

                matched ??= new List<(int, int, CssRule)>();
                matched.Add((rule.Specificity, rule.Order, rule));
            }

            if (matched is not null)
            {
                matched.Sort((a, b) => a.Specificity != b.Specificity ? a.Specificity.CompareTo(b.Specificity) : a.Order.CompareTo(b.Order));
                foreach (var item in matched)
                {
                    ApplyDeclarations(state, own, item.Rule.Declarations);
                }
            }
        }

        var inline = Attr(element, "style");
        if (!string.IsNullOrWhiteSpace(inline))
        {
            ApplyDeclarations(state, own, ParseDeclarations(inline));
        }

        return (state, own);
    }

    private static bool Matches(CssRule rule, XElement element)
    {
        if (rule.Tag is not null && !string.Equals(element.Name.LocalName, rule.Tag, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (rule.Id is not null && !string.Equals(Attr(element, "id"), rule.Id, StringComparison.Ordinal))
        {
            return false;
        }

        if (rule.Classes.Length > 0)
        {
            var classText = Attr(element, "class");
            if (string.IsNullOrWhiteSpace(classText))
            {
                return false;
            }

            var tokens = classText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var wanted in rule.Classes)
            {
                if (!tokens.Contains(wanted, StringComparer.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void ApplyDeclarations(SvgState state, Dictionary<string, string> own, List<KeyValuePair<string, string>> declarations)
    {
        foreach (var declaration in declarations)
        {
            ApplyDeclaration(state, own, declaration.Key, declaration.Value);
        }
    }

    private static List<KeyValuePair<string, string>> ParseDeclarations(string text)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var part in text.Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon >= part.Length - 1)
            {
                continue;
            }

            var name = part[..colon].Trim().ToLowerInvariant();
            var value = part[(colon + 1)..].Trim();
            if (value.EndsWith("!important", StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^10].Trim();
            }

            if (name.Length > 0 && value.Length > 0)
            {
                result.Add(new KeyValuePair<string, string>(name, value));
            }
        }

        return result;
    }

    private static void ApplyDeclaration(SvgState state, Dictionary<string, string> own, string rawName, string rawValue)
    {
        var name = rawName.Trim().ToLowerInvariant();
        var value = rawValue.Trim();
        if (value.Length == 0 || value.Equals("inherit", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (value.EndsWith("!important", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^10].Trim();
        }

        switch (name)
        {
            case "opacity":
            case "display":
            case "clip-path":
            case "stop-color":
            case "stop-opacity":
                own[name] = value;
                return;

            case "fill":
                state.Fill = value;
                return;

            case "fill-opacity":
                if (TryOpacity(value, out var fillOpacity))
                {
                    state.FillOpacity = fillOpacity;
                }

                return;

            case "fill-rule":
                state.FillRule = value.Equals("evenodd", StringComparison.OrdinalIgnoreCase) ? FillRule.EvenOdd : FillRule.Nonzero;
                return;

            case "stroke":
                state.Stroke = value.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : value;
                return;

            case "stroke-opacity":
                if (TryOpacity(value, out var strokeOpacity))
                {
                    state.StrokeOpacity = strokeOpacity;
                }

                return;

            case "stroke-width":
                if (!value.EndsWith("%") && TryLength(value, 0, state.FontSize, out var strokeWidth) && strokeWidth > 0)
                {
                    state.StrokeWidth = strokeWidth;
                }

                return;

            case "stroke-linecap":
                state.LineCap = value.ToLowerInvariant() switch
                {
                    "round" => PenLineCap.Round,
                    "square" => PenLineCap.Square,
                    _ => PenLineCap.Flat
                };
                return;

            case "stroke-linejoin":
                state.LineJoin = value.ToLowerInvariant() switch
                {
                    "round" => PenLineJoin.Round,
                    "bevel" => PenLineJoin.Bevel,
                    _ => PenLineJoin.Miter
                };
                return;

            case "stroke-miterlimit":
                if (TryNumber(value, out var miterLimit) && miterLimit >= 1)
                {
                    state.MiterLimit = miterLimit;
                }

                return;

            case "stroke-dasharray":
                if (value.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    state.DashArray = null;
                }
                else
                {
                    var dashes = ParseNumberList(value).Where(d => d >= 0).ToArray();
                    state.DashArray = dashes.Length > 0 ? dashes : null;
                }

                return;

            case "stroke-dashoffset":
                if (!value.EndsWith("%") && TryLength(value, 0, state.FontSize, out var dashOffset))
                {
                    state.DashOffset = dashOffset;
                }

                return;

            case "color":
                state.Color = value;
                return;

            case "font-family":
                state.FontFamily = value;
                return;

            case "font-size":
                if (TryLength(value, state.FontSize, state.FontSize, out var fontSize) && fontSize > 0)
                {
                    state.FontSize = fontSize;
                }

                return;

            case "font-weight":
                state.FontWeight = value;
                return;

            case "font-style":
                state.FontStyle = value;
                return;

            case "text-anchor":
                state.TextAnchor = value;
                return;

            case "visibility":
                state.Visible = !(value.Equals("hidden", StringComparison.OrdinalIgnoreCase) || value.Equals("collapse", StringComparison.OrdinalIgnoreCase));
                return;
        }
    }

    private static void LoadStyles(XDocument document, SvgContext context)
    {
        foreach (var styleElement in document.Descendants())
        {
            if (!NameIs(styleElement, "style"))
            {
                continue;
            }

            var css = CssCommentRegex.Replace(styleElement.Value ?? "", " ");
            var position = 0;
            while (position < css.Length)
            {
                var open = css.IndexOf('{', position);
                if (open < 0)
                {
                    break;
                }

                var close = css.IndexOf('}', open + 1);
                if (close < 0)
                {
                    break;
                }

                var selectorText = css[position..open].Trim();
                var body = css[(open + 1)..close];
                position = close + 1;
                if (selectorText.Length == 0 || selectorText.StartsWith('@'))
                {
                    continue;
                }

                var declarations = ParseDeclarations(body);
                if (declarations.Count == 0)
                {
                    continue;
                }

                foreach (var rawSelector in selectorText.Split(','))
                {
                    var rule = ParseSelector(rawSelector.Trim());
                    if (rule is null)
                    {
                        continue;
                    }

                    rule.Declarations = declarations;
                    rule.Order = context.Rules.Count;
                    context.Rules.Add(rule);
                }
            }
        }
    }

    private static CssRule? ParseSelector(string selector)
    {
        if (selector.Length == 0)
        {
            return null;
        }

        foreach (var ch in selector)
        {
            if (char.IsWhiteSpace(ch) || ch == '>' || ch == '+' || ch == '~' || ch == ':' || ch == '[' || ch == '(' || ch == ')')
            {
                return null;
            }
        }

        var rule = new CssRule();
        var position = 0;
        if (selector[0] != '.' && selector[0] != '#')
        {
            var end = 0;
            while (end < selector.Length && selector[end] != '.' && selector[end] != '#')
            {
                end++;
            }

            var tag = selector[..end];
            if (tag.Length > 0 && tag != "*")
            {
                rule.Tag = tag;
            }

            position = end;
        }

        while (position < selector.Length)
        {
            var kind = selector[position];
            if (kind != '.' && kind != '#')
            {
                return null;
            }

            position++;
            var start = position;
            while (position < selector.Length && selector[position] != '.' && selector[position] != '#')
            {
                position++;
            }

            var name = selector[start..position];
            if (name.Length == 0)
            {
                return null;
            }

            if (kind == '#')
            {
                if (rule.Id is not null)
                {
                    return null;
                }

                rule.Id = name;
            }
            else
            {
                rule.Classes = rule.Classes.Append(name).ToArray();
            }
        }

        rule.Specificity = (rule.Tag is null ? 0 : 1) + rule.Classes.Length * 10 + (rule.Id is null ? 0 : 100);
        return rule;
    }

    /// <summary>Parses an SVG transform list. "translate(10) scale(2)" scales first, then moves by 10.</summary>
    private static Matrix ParseTransform(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Matrix.Identity;
        }

        var result = Matrix.Identity;
        foreach (Match match in TransformRegex.Matches(text))
        {
            var name = match.Groups[1].Value.ToLowerInvariant();
            var args = ParseNumberList(match.Groups[2].Value);
            Matrix transform;
            switch (name)
            {
                case "matrix":
                    if (args.Count < 6)
                    {
                        continue;
                    }

                    transform = new Matrix(args[0], args[1], args[2], args[3], args[4], args[5]);
                    break;

                case "translate":
                    if (args.Count < 1)
                    {
                        continue;
                    }

                    transform = new Matrix(1, 0, 0, 1, args[0], args.Count > 1 ? args[1] : 0);
                    break;

                case "scale":
                    if (args.Count < 1)
                    {
                        continue;
                    }

                    transform = new Matrix(args[0], 0, 0, args.Count > 1 ? args[1] : args[0], 0, 0);
                    break;

                case "rotate":
                    if (args.Count < 1)
                    {
                        continue;
                    }

                    var radians = args[0] * Math.PI / 180.0;
                    var cos = Math.Cos(radians);
                    var sin = Math.Sin(radians);
                    var rotation = new Matrix(cos, sin, -sin, cos, 0, 0);
                    if (args.Count >= 3)
                    {
                        var toOrigin = new Matrix(1, 0, 0, 1, -args[1], -args[2]);
                        var back = new Matrix(1, 0, 0, 1, args[1], args[2]);
                        transform = Matrix.Multiply(toOrigin, Matrix.Multiply(rotation, back));
                    }
                    else
                    {
                        transform = rotation;
                    }

                    break;

                case "skewx":
                    if (args.Count < 1)
                    {
                        continue;
                    }

                    transform = new Matrix(1, 0, Math.Tan(args[0] * Math.PI / 180.0), 1, 0, 0);
                    break;

                case "skewy":
                    if (args.Count < 1)
                    {
                        continue;
                    }

                    transform = new Matrix(1, Math.Tan(args[0] * Math.PI / 180.0), 0, 1, 0, 0);
                    break;

                default:
                    continue;
            }

            result = Matrix.Multiply(transform, result);
        }

        return result;
    }

    // =====================================================================
    // Drawing tree
    // =====================================================================

    private static Drawing? Build(XElement element, SvgState parentState, SvgContext context, int depth, HashSet<string> useStack)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        if (++context.ElementCount > MaxElements)
        {
            throw new InvalidDataException("The SVG file is too complex to open (too many elements).");
        }

        var tag = element.Name.LocalName;
        switch (tag)
        {
            case "defs":
            case "style":
            case "title":
            case "desc":
            case "metadata":
            case "linearGradient":
            case "radialGradient":
            case "clipPath":
            case "mask":
            case "marker":
            case "pattern":
            case "filter":
            case "symbol":
            case "script":
            case "stop":
            case "animate":
            case "animateTransform":
            case "animateMotion":
            case "set":
            case "foreignObject":
                return null;
        }

        var (state, own) = ResolveStyle(element, parentState, context);
        if (own.TryGetValue("display", out var display) && display.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var opacity = own.TryGetValue("opacity", out var opacityText) && TryOpacity(opacityText, out var parsedOpacity) ? parsedOpacity : 1.0;
        if (opacity <= 0)
        {
            return null;
        }

        var transform = ParseTransform(Attr(element, "transform"));
        Geometry? clip = null;
        if (own.TryGetValue("clip-path", out var clipText))
        {
            clip = ResolveClip(clipText, context);
        }

        Drawing? content;
        switch (tag)
        {
            case "g":
            case "a":
            case "svg":
                content = BuildChildren(element, state, context, depth, useStack);
                break;

            case "switch":
                content = BuildSwitch(element, state, context, depth, useStack);
                break;

            case "use":
                content = BuildUse(element, state, context, depth, useStack);
                break;

            case "image":
                content = BuildImage(element, state, context);
                break;

            case "text":
                content = BuildText(element, state, context, depth);
                break;

            default:
                content = BuildShape(element, tag, state, context, depth);
                break;
        }

        if (content is null)
        {
            return null;
        }

        return Wrap(content, transform, opacity, clip);
    }

    private static Drawing? BuildChildren(XElement element, SvgState state, SvgContext context, int depth, HashSet<string> useStack)
    {
        DrawingGroup? group = null;
        foreach (var child in element.Elements())
        {
            var drawing = Build(child, state, context, depth + 1, useStack);
            if (drawing is null)
            {
                continue;
            }

            group ??= new DrawingGroup();
            group.Children.Add(drawing);
        }

        return group;
    }

    private static Drawing? BuildSwitch(XElement element, SvgState state, SvgContext context, int depth, HashSet<string> useStack)
    {
        foreach (var child in element.Elements())
        {
            var drawing = Build(child, state, context, depth + 1, useStack);
            if (drawing is not null)
            {
                return drawing;
            }
        }

        return null;
    }

    private static Drawing? BuildUse(XElement element, SvgState state, SvgContext context, int depth, HashSet<string> useStack)
    {
        var href = Href(element);
        if (string.IsNullOrEmpty(href) || href[0] != '#')
        {
            return null;
        }

        var id = href[1..];
        if (!context.Ids.TryGetValue(id, out var target) || useStack.Contains(id))
        {
            return null;
        }

        useStack.Add(id);
        try
        {
            Drawing? drawing;
            if (NameIs(target, "symbol"))
            {
                var (symbolState, symbolOwn) = ResolveStyle(target, state, context);
                if (symbolOwn.TryGetValue("display", out var display) && display.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                drawing = BuildChildren(target, symbolState, context, depth + 1, useStack);
                if (drawing is null)
                {
                    return null;
                }

                var symbolOpacity = symbolOwn.TryGetValue("opacity", out var symbolOpacityText) && TryOpacity(symbolOpacityText, out var parsedSymbolOpacity) ? parsedSymbolOpacity : 1.0;
                if (symbolOpacity <= 0)
                {
                    return null;
                }

                Geometry? symbolClip = symbolOwn.TryGetValue("clip-path", out var symbolClipText) ? ResolveClip(symbolClipText, context) : null;
                drawing = Wrap(drawing, ParseTransform(Attr(target, "transform")), symbolOpacity, symbolClip);

                var symbolViewBox = TryParseViewBox(Attr(target, "viewBox"));
                var useWidth = NumberAttr(element, "width", context.UserWidth);
                var useHeight = NumberAttr(element, "height", context.UserHeight);
                if (symbolViewBox is not null && useWidth > 0 && useHeight > 0)
                {
                    var box = new DrawingGroup
                    {
                        Transform = new MatrixTransform(ViewBoxMatrix(symbolViewBox.Value, useWidth, useHeight, Attr(target, "preserveAspectRatio"))),
                        ClipGeometry = new RectangleGeometry(new Rect(0, 0, useWidth, useHeight))
                    };
                    box.Children.Add(drawing);
                    drawing = box;
                }
            }
            else
            {
                drawing = Build(target, state, context, depth + 1, useStack);
            }

            if (drawing is null)
            {
                return null;
            }

            var x = NumberAttr(element, "x", context.UserWidth);
            var y = NumberAttr(element, "y", context.UserHeight);
            if (Math.Abs(x) < 1e-9 && Math.Abs(y) < 1e-9)
            {
                return drawing;
            }

            var moved = new DrawingGroup { Transform = new MatrixTransform(new Matrix(1, 0, 0, 1, x, y)) };
            moved.Children.Add(drawing);
            return moved;
        }
        finally
        {
            useStack.Remove(id);
        }
    }

    private static Drawing? BuildImage(XElement element, SvgState state, SvgContext context)
    {
        if (!state.Visible)
        {
            return null;
        }

        var href = Href(element);
        if (href is null || !href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var comma = href.IndexOf(',');
        if (comma < 0)
        {
            return null;
        }

        var header = href[5..comma];
        if (!header.Contains("base64", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        BitmapImage bitmap;
        try
        {
            var bytes = Convert.FromBase64String(href[(comma + 1)..]);
            if (bytes.Length == 0)
            {
                return null;
            }

            using var memory = new MemoryStream(bytes);
            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.StreamSource = memory;
            bitmap.EndInit();
            bitmap.Freeze();
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException or ArgumentException or InvalidOperationException or FileFormatException)
        {
            return null;
        }

        var x = NumberAttr(element, "x", context.UserWidth);
        var y = NumberAttr(element, "y", context.UserHeight);
        var width = NumberAttr(element, "width", context.UserWidth);
        var height = NumberAttr(element, "height", context.UserHeight);
        if (width <= 0)
        {
            width = bitmap.PixelWidth;
        }

        if (height <= 0)
        {
            height = bitmap.PixelHeight;
        }

        var target = new Rect(x, y, width, height);
        var preserve = (Attr(element, "preserveAspectRatio") ?? "").Trim();
        if (!preserve.Equals("none", StringComparison.OrdinalIgnoreCase) && width > 0 && height > 0)
        {
            var scale = Math.Min(width / bitmap.PixelWidth, height / bitmap.PixelHeight);
            var drawWidth = bitmap.PixelWidth * scale;
            var drawHeight = bitmap.PixelHeight * scale;
            target = new Rect(x + (width - drawWidth) / 2, y + (height - drawHeight) / 2, drawWidth, drawHeight);
        }

        return new ImageDrawing(bitmap, target);
    }

    private static Drawing? BuildShape(XElement element, string tag, SvgState state, SvgContext context, int depth)
    {
        if (!state.Visible)
        {
            return null;
        }

        var geometry = CreateShapeGeometry(element, tag, context);
        if (geometry is null)
        {
            return null;
        }

        if (geometry is PathGeometry pathGeometry)
        {
            pathGeometry.FillRule = state.FillRule;
        }

        var fill = tag == "line" ? null : ResolvePaint(state.Fill, state.FillOpacity, state, context, depth);
        var pen = CreatePen(state, context, depth);
        if (fill is null && pen is null)
        {
            return null;
        }

        return new GeometryDrawing(fill, pen, geometry);
    }

    private static Geometry? CreateShapeGeometry(XElement element, string tag, SvgContext context)
    {
        var unitX = context.UserWidth;
        var unitY = context.UserHeight;
        switch (tag)
        {
            case "rect":
            {
                var x = NumberAttr(element, "x", unitX);
                var y = NumberAttr(element, "y", unitY);
                var width = NumberAttr(element, "width", unitX);
                var height = NumberAttr(element, "height", unitY);
                if (width <= 0 || height <= 0)
                {
                    return null;
                }

                var hasRx = element.Attribute("rx") is not null;
                var hasRy = element.Attribute("ry") is not null;
                var rx = NumberAttr(element, "rx", unitX);
                var ry = NumberAttr(element, "ry", unitY);
                if (hasRx && !hasRy)
                {
                    ry = rx;
                }
                else if (hasRy && !hasRx)
                {
                    rx = ry;
                }

                rx = Math.Clamp(rx, 0, width / 2);
                ry = Math.Clamp(ry, 0, height / 2);
                var rect = new Rect(x, y, width, height);
                return rx > 0 || ry > 0 ? new RectangleGeometry(rect, rx, ry) : new RectangleGeometry(rect);
            }

            case "circle":
            {
                var radius = NumberAttr(element, "r", context.Diagonal);
                if (radius <= 0)
                {
                    return null;
                }

                return new EllipseGeometry(new Point(NumberAttr(element, "cx", unitX), NumberAttr(element, "cy", unitY)), radius, radius);
            }

            case "ellipse":
            {
                var rx = NumberAttr(element, "rx", unitX);
                var ry = NumberAttr(element, "ry", unitY);
                if (rx <= 0 || ry <= 0)
                {
                    return null;
                }

                return new EllipseGeometry(new Point(NumberAttr(element, "cx", unitX), NumberAttr(element, "cy", unitY)), rx, ry);
            }

            case "line":
                return new LineGeometry(
                    new Point(NumberAttr(element, "x1", unitX), NumberAttr(element, "y1", unitY)),
                    new Point(NumberAttr(element, "x2", unitX), NumberAttr(element, "y2", unitY)));

            case "polyline":
            case "polygon":
            {
                var numbers = ParseNumberList(Attr(element, "points"));
                if (numbers.Count < 4)
                {
                    return null;
                }

                var points = new List<Point>();
                for (var i = 0; i + 1 < numbers.Count; i += 2)
                {
                    points.Add(new Point(numbers[i], numbers[i + 1]));
                }

                if (points.Count < 2)
                {
                    return null;
                }

                var figure = new PathFigure { StartPoint = points[0], IsClosed = tag == "polygon", IsFilled = true };
                figure.Segments.Add(new PolyLineSegment(points.Skip(1), true));
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                return geometry;
            }

            case "path":
            {
                var data = Attr(element, "d");
                if (string.IsNullOrWhiteSpace(data))
                {
                    return null;
                }

                try
                {
                    return ParsePathGeometry(data);
                }
                catch (FormatException)
                {
                    // A broken path does not hide the rest of the drawing.
                    return null;
                }
            }

            default:
                return null;
        }
    }

    private static Drawing Wrap(Drawing content, Matrix transform, double opacity, Geometry? clip)
    {
        if (opacity < 0.999 || clip is not null)
        {
            var group = new DrawingGroup();
            if (opacity < 0.999)
            {
                group.Opacity = Math.Clamp(opacity, 0, 1);
            }

            if (clip is not null)
            {
                group.ClipGeometry = clip;
            }

            group.Children.Add(content);
            content = group;
        }

        if (!transform.IsIdentity)
        {
            var moved = new DrawingGroup { Transform = new MatrixTransform(transform) };
            moved.Children.Add(content);
            content = moved;
        }

        return content;
    }

    private static Geometry? ResolveClip(string text, SvgContext context)
    {
        var match = UrlRegex.Match(text.Trim());
        if (!match.Success || !context.Ids.TryGetValue(match.Groups[2].Value, out var clipElement) || !NameIs(clipElement, "clipPath"))
        {
            return null;
        }

        var units = Attr(clipElement, "clipPathUnits");
        if (!string.IsNullOrEmpty(units) && units.Equals("objectBoundingBox", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        GeometryGroup? group = null;
        var clipTransform = ParseTransform(Attr(clipElement, "transform"));
        foreach (var child in clipElement.Elements())
        {
            var geometry = CreateShapeGeometry(child, child.Name.LocalName, context);
            if (geometry is null)
            {
                continue;
            }

            var combined = Matrix.Multiply(ParseTransform(Attr(child, "transform")), clipTransform);
            if (!combined.IsIdentity)
            {
                geometry.Transform = new MatrixTransform(combined);
            }

            group ??= new GeometryGroup { FillRule = FillRule.Nonzero };
            group.Children.Add(geometry);
        }

        return group;
    }

    // =====================================================================
    // Paint: colors, gradients and pens
    // =====================================================================

    private static Brush? ResolvePaint(string? paint, double opacity, SvgState state, SvgContext context, int depth)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        if (opacity <= 0 || string.IsNullOrWhiteSpace(paint))
        {
            return null;
        }

        var text = paint.Trim();
        if (text.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (text.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
        {
            text = state.Color;
        }

        if (text.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return Brushes.Transparent;
        }

        Brush? brush;
        if (text.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
        {
            if (depth > 8)
            {
                return null;
            }

            var match = UrlRegex.Match(text);
            if (!match.Success || !context.Ids.TryGetValue(match.Groups[2].Value, out var server))
            {
                return null;
            }

            if (NameIs(server, "linearGradient") || NameIs(server, "radialGradient"))
            {
                brush = BuildGradientBrush(server, context, depth + 1);
            }
            else
            {
                return null;
            }
        }
        else
        {
            var color = ParseColor(text);
            if (color is null)
            {
                return null;
            }

            brush = new SolidColorBrush(color.Value);
        }

        if (brush is null)
        {
            return null;
        }

        if (opacity < 0.999)
        {
            brush.Opacity = opacity;
        }

        return brush;
    }

    private static Brush? BuildGradientBrush(XElement gradient, SvgContext context, int depth)
    {
        var chain = new List<XElement>();
        var seen = new HashSet<XElement>();
        var current = gradient;
        while (current is not null && seen.Add(current) && chain.Count < 16)
        {
            chain.Add(current);
            var href = Href(current);
            if (string.IsNullOrEmpty(href) || href[0] != '#')
            {
                break;
            }

            if (!context.Ids.TryGetValue(href[1..], out var next) || !(NameIs(next, "linearGradient") || NameIs(next, "radialGradient")))
            {
                break;
            }

            current = next;
        }

        string? GetAttribute(string name)
        {
            foreach (var item in chain)
            {
                var attribute = item.Attribute(name);
                if (attribute is not null)
                {
                    return attribute.Value;
                }
            }

            return null;
        }

        var stopsOwner = chain.FirstOrDefault(item => item.Elements().Any(child => NameIs(child, "stop")));
        if (stopsOwner is null)
        {
            return null;
        }

        var stops = new GradientStopCollection();
        var lastOffset = 0.0;
        foreach (var stopElement in stopsOwner.Elements())
        {
            if (!NameIs(stopElement, "stop"))
            {
                continue;
            }

            var offset = 0.0;
            var offsetText = Attr(stopElement, "offset");
            if (!string.IsNullOrWhiteSpace(offsetText))
            {
                var trimmed = offsetText.Trim();
                if (trimmed.EndsWith('%'))
                {
                    if (TryNumber(trimmed[..^1], out var percent))
                    {
                        offset = percent / 100.0;
                    }
                }
                else
                {
                    TryNumber(trimmed, out offset);
                }
            }

            offset = Math.Clamp(offset, lastOffset, 1.0);
            lastOffset = offset;

            var (_, own) = ResolveStyle(stopElement, new SvgState(), context);
            var colorText = own.TryGetValue("stop-color", out var stopColorText) ? stopColorText : "black";
            var color = ParseColor(colorText) ?? Colors.Black;
            var stopOpacity = 1.0;
            if (own.TryGetValue("stop-opacity", out var stopOpacityText) && TryOpacity(stopOpacityText, out var parsedOpacity))
            {
                stopOpacity = parsedOpacity;
            }

            var alpha = (byte)Math.Round(color.A * Math.Clamp(stopOpacity, 0, 1));
            stops.Add(new GradientStop(Color.FromArgb(alpha, color.R, color.G, color.B), offset));
        }

        if (stops.Count == 0)
        {
            return null;
        }

        if (stops.Count == 1)
        {
            return new SolidColorBrush(stops[0].Color);
        }

        var relative = !string.Equals(GetAttribute("gradientUnits") ?? "objectBoundingBox", "userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
        var mapping = relative ? BrushMappingMode.RelativeToBoundingBox : BrushMappingMode.Absolute;
        var spread = (GetAttribute("spreadMethod") ?? "pad").ToLowerInvariant() switch
        {
            "reflect" => GradientSpreadMethod.Reflect,
            "repeat" => GradientSpreadMethod.Repeat,
            _ => GradientSpreadMethod.Pad
        };

        GradientBrush brush;
        if (NameIs(gradient, "linearGradient"))
        {
            var x1 = GradientCoord(GetAttribute("x1") ?? "0%", relative, context.UserWidth);
            var y1 = GradientCoord(GetAttribute("y1") ?? "0%", relative, context.UserHeight);
            var x2 = GradientCoord(GetAttribute("x2") ?? "100%", relative, context.UserWidth);
            var y2 = GradientCoord(GetAttribute("y2") ?? "0%", relative, context.UserHeight);
            brush = new LinearGradientBrush
            {
                GradientStops = stops,
                StartPoint = new Point(x1, y1),
                EndPoint = new Point(x2, y2),
                MappingMode = mapping,
                SpreadMethod = spread
            };
        }
        else
        {
            var diagonal = context.Diagonal;
            var cx = GradientCoord(GetAttribute("cx") ?? "50%", relative, context.UserWidth);
            var cy = GradientCoord(GetAttribute("cy") ?? "50%", relative, context.UserHeight);
            var radius = GradientCoord(GetAttribute("r") ?? "50%", relative, diagonal);
            if (radius <= 0)
            {
                return null;
            }

            var fx = GetAttribute("fx") is { } fxText ? GradientCoord(fxText, relative, context.UserWidth) : cx;
            var fy = GetAttribute("fy") is { } fyText ? GradientCoord(fyText, relative, context.UserHeight) : cy;
            brush = new RadialGradientBrush
            {
                GradientStops = stops,
                Center = new Point(cx, cy),
                GradientOrigin = new Point(fx, fy),
                RadiusX = radius,
                RadiusY = radius,
                MappingMode = mapping,
                SpreadMethod = spread
            };
        }

        var gradientTransform = ParseTransform(GetAttribute("gradientTransform"));
        if (!gradientTransform.IsIdentity)
        {
            var transform = new MatrixTransform(gradientTransform);
            if (relative)
            {
                brush.RelativeTransform = transform;
            }
            else
            {
                brush.Transform = transform;
            }
        }

        return brush;
    }

    private static double GradientCoord(string? text, bool relative, double reference)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var trimmed = text.Trim();
        if (relative)
        {
            if (trimmed.EndsWith('%'))
            {
                return TryNumber(trimmed[..^1], out var percent) ? percent / 100.0 : 0;
            }

            return TryNumber(trimmed, out var number) ? number : 0;
        }

        return TryLength(trimmed, reference, 16, out var length) ? length : 0;
    }

    private static Pen? CreatePen(SvgState state, SvgContext context, int depth)
    {
        if (state.Stroke is null || state.StrokeWidth <= 0)
        {
            return null;
        }

        var brush = ResolvePaint(state.Stroke, state.StrokeOpacity, state, context, depth);
        if (brush is null)
        {
            return null;
        }

        var pen = new Pen(brush, state.StrokeWidth)
        {
            StartLineCap = state.LineCap,
            EndLineCap = state.LineCap,
            DashCap = state.LineCap,
            LineJoin = state.LineJoin,
            MiterLimit = state.MiterLimit
        };

        if (state.DashArray is { Length: > 0 } dashes && dashes.All(value => value > 0))
        {
            // WPF dash lengths are multiples of the stroke thickness, like SVG user units divided by it.
            var scaled = dashes.Select(value => value / state.StrokeWidth).ToList();
            if (scaled.Count % 2 == 1)
            {
                scaled.AddRange(scaled.ToList());
            }

            pen.DashStyle = new DashStyle(scaled, state.DashOffset / state.StrokeWidth);
        }

        return pen;
    }

    private static Color? ParseColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        if (value[0] == '#')
        {
            var hex = value[1..];
            if (hex.Length is 3 or 4)
            {
                hex = string.Concat(hex.Select(ch => new string(ch, 2)));
            }

            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            }

            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgba))
            {
                // CSS puts alpha last (#RRGGBBAA); WPF colors put it first.
                return Color.FromArgb((byte)rgba, (byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8));
            }

            return null;
        }

        var lower = value.ToLowerInvariant();
        if (lower.StartsWith("rgb(", StringComparison.Ordinal) || lower.StartsWith("rgba(", StringComparison.Ordinal))
        {
            var parts = SplitColorArguments(value);
            if (parts.Count is 3 or 4)
            {
                var red = ParseColorChannel(parts[0]);
                var green = ParseColorChannel(parts[1]);
                var blue = ParseColorChannel(parts[2]);
                var alpha = parts.Count == 4 ? ParseColorAlpha(parts[3]) : 1.0;
                if (red is not null && green is not null && blue is not null)
                {
                    return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), red.Value, green.Value, blue.Value);
                }
            }

            return null;
        }

        if (lower.StartsWith("hsl(", StringComparison.Ordinal) || lower.StartsWith("hsla(", StringComparison.Ordinal))
        {
            var parts = SplitColorArguments(value);
            if (parts.Count is 3 or 4 && TryHue(parts[0], out var hue) && TryRatio(parts[1], out var saturation) && TryRatio(parts[2], out var lightness))
            {
                var (red, green, blue) = HslToRgb(hue, saturation, lightness);
                var alpha = parts.Count == 4 ? ParseColorAlpha(parts[3]) : 1.0;
                return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), red, green, blue);
            }

            return null;
        }

        if (lower == "rebeccapurple")
        {
            return Color.FromRgb(0x66, 0x33, 0x99);
        }

        try
        {
            if (ColorConverter.ConvertFromString(value) is Color named)
            {
                return named;
            }
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException)
        {
        }

        if (lower.Contains("grey", StringComparison.Ordinal))
        {
            // CSS accepts both spellings; WPF knows the "gray" names only.
            try
            {
                if (ColorConverter.ConvertFromString(lower.Replace("grey", "gray", StringComparison.Ordinal)) is Color greyNamed)
                {
                    return greyNamed;
                }
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException)
            {
            }
        }

        return null;
    }

    private static List<string> SplitColorArguments(string text)
    {
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        if (open < 0 || close <= open)
        {
            return new List<string>();
        }

        return text[(open + 1)..close]
            .Split(new[] { ',', ' ', '/', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .ToList();
    }

    private static byte? ParseColorChannel(string text)
    {
        var trimmed = text.Trim();
        double value;
        if (trimmed.EndsWith('%'))
        {
            if (!TryNumber(trimmed[..^1], out var percent))
            {
                return null;
            }

            value = percent * 2.55;
        }
        else if (!TryNumber(trimmed, out value))
        {
            return null;
        }

        return (byte)Math.Round(Math.Clamp(value, 0, 255));
    }

    private static double ParseColorAlpha(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
        {
            return TryNumber(trimmed[..^1], out var percent) ? percent / 100.0 : 1.0;
        }

        return TryNumber(trimmed, out var value) ? value : 1.0;
    }

    private static bool TryHue(string text, out double degrees)
    {
        degrees = 0;
        var trimmed = text.Trim().ToLowerInvariant();
        foreach (var suffix in new[] { "deg", "grad", "rad", "turn" })
        {
            if (trimmed.EndsWith(suffix, StringComparison.Ordinal) && TryNumber(trimmed[..^suffix.Length], out var raw))
            {
                degrees = suffix switch
                {
                    "grad" => raw * 0.9,
                    "rad" => raw * 180.0 / Math.PI,
                    "turn" => raw * 360.0,
                    _ => raw
                };
                return true;
            }
        }

        return TryNumber(trimmed, out degrees);
    }

    private static bool TryRatio(string text, out double ratio)
    {
        var trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
        {
            if (TryNumber(trimmed[..^1], out var percent))
            {
                ratio = Math.Clamp(percent / 100.0, 0, 1);
                return true;
            }

            ratio = 0;
            return false;
        }

        if (TryNumber(trimmed, out var value))
        {
            ratio = Math.Clamp(value, 0, 1);
            return true;
        }

        ratio = 0;
        return false;
    }

    private static (byte Red, byte Green, byte Blue) HslToRgb(double degrees, double saturation, double lightness)
    {
        var hue = ((degrees % 360) + 360) % 360 / 360.0;
        if (saturation <= 0)
        {
            var gray = (byte)Math.Round(lightness * 255);
            return (gray, gray, gray);
        }

        var q = lightness < 0.5 ? lightness * (1 + saturation) : lightness + saturation - lightness * saturation;
        var p = 2 * lightness - q;
        var red = HueToRgb(p, q, hue + 1.0 / 3.0);
        var green = HueToRgb(p, q, hue);
        var blue = HueToRgb(p, q, hue - 1.0 / 3.0);
        return ((byte)Math.Round(red * 255), (byte)Math.Round(green * 255), (byte)Math.Round(blue * 255));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0)
        {
            t += 1;
        }

        if (t > 1)
        {
            t -= 1;
        }

        if (t < 1.0 / 6)
        {
            return p + (q - p) * 6 * t;
        }

        if (t < 0.5)
        {
            return q;
        }

        if (t < 2.0 / 3)
        {
            return p + (q - p) * (2.0 / 3 - t) * 6;
        }

        return p;
    }

    // =====================================================================
    // Text
    // =====================================================================

    private static Drawing? BuildText(XElement element, SvgState state, SvgContext context, int depth)
    {
        if (!state.Visible)
        {
            return null;
        }

        var x = NumberAttr(element, "x", context.UserWidth) + NumberAttr(element, "dx", context.UserWidth);
        var y = NumberAttr(element, "y", context.UserHeight) + NumberAttr(element, "dy", context.UserHeight);
        var group = new DrawingGroup();
        var firstRun = true;
        AppendTextRuns(element, state, context, depth, ref x, ref y, group, ref firstRun);
        if (group.Children.Count == 0)
        {
            return null;
        }

        return group.Children.Count == 1 ? group.Children[0] : group;
    }

    private static void AppendTextRuns(XElement element, SvgState state, SvgContext context, int depth, ref double x, ref double y, DrawingGroup group, ref bool firstRun)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        foreach (var node in element.Nodes())
        {
            if (node is XText textNode)
            {
                var text = CollapseWhitespace(textNode.Value, firstRun);
                if (text.Length == 0)
                {
                    continue;
                }

                firstRun = false;
                var drawing = BuildTextRun(text, state, context, x, y, out var advance);
                if (drawing is not null)
                {
                    group.Children.Add(drawing);
                }

                x += advance;
            }
            else if (node is XElement child && (NameIs(child, "tspan") || NameIs(child, "a")))
            {
                var (childState, childOwn) = ResolveStyle(child, state, context);
                if (childOwn.TryGetValue("display", out var display) && display.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (child.Attribute("x") is not null)
                {
                    x = NumberAttr(child, "x", context.UserWidth);
                }

                if (child.Attribute("y") is not null)
                {
                    y = NumberAttr(child, "y", context.UserHeight);
                }

                x += NumberAttr(child, "dx", context.UserWidth);
                y += NumberAttr(child, "dy", context.UserHeight);
                AppendTextRuns(child, childState, context, depth + 1, ref x, ref y, group, ref firstRun);
            }
        }
    }

    private static GeometryDrawing? BuildTextRun(string text, SvgState state, SvgContext context, double x, double y, out double advance)
    {
        advance = 0;
        if (!state.Visible)
        {
            return null;
        }

        try
        {
            var typeface = new Typeface(
                ResolveFontFamily(state.FontFamily),
                ParseFontStyle(state.FontStyle),
                ParseFontWeight(state.FontWeight),
                FontStretches.Normal);
            var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, state.FontSize, Brushes.Black, 1.0);
            var width = formatted.WidthIncludingTrailingWhitespace;
            advance = width;
            var offset = state.TextAnchor.ToLowerInvariant() switch
            {
                "middle" => -width / 2,
                "end" => -width,
                _ => 0
            };
            var geometry = formatted.BuildGeometry(new Point(x + offset, y - formatted.Baseline));
            if (geometry is null || geometry.IsEmpty())
            {
                return null;
            }

            var fill = ResolvePaint(state.Fill, state.FillOpacity, state, context, 0);
            var pen = CreatePen(state, context, 0);
            if (fill is null && pen is null)
            {
                return null;
            }

            return new GeometryDrawing(fill, pen, geometry);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    private static string CollapseWhitespace(string text, bool trimStart)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        // Runs keep a single trailing space so text next to a tspan keeps its word gap. Only the
        // leading space of the first run is removed.
        var collapsed = Regex.Replace(text, @"\s+", " ");
        return trimStart ? collapsed.TrimStart() : collapsed;
    }

    private static FontFamily ResolveFontFamily(string? text)
    {
        var fallback = new FontFamily("Segoe UI");
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        var first = text.Split(',')[0].Trim().Trim('\'', '"');
        if (first.Length == 0 || first.Equals("sans-serif", StringComparison.OrdinalIgnoreCase) || first.Equals("system-ui", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        if (first.Equals("serif", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("Times New Roman");
        }

        if (first.Equals("monospace", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("Consolas");
        }

        try
        {
            return new FontFamily(first);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            return fallback;
        }
    }

    private static FontWeight ParseFontWeight(string? text)
    {
        var value = (text ?? "").Trim().ToLowerInvariant();
        if (value.Equals("bold", StringComparison.Ordinal) || value.Equals("bolder", StringComparison.Ordinal))
        {
            return FontWeights.Bold;
        }

        if (value.Equals("lighter", StringComparison.Ordinal))
        {
            return FontWeights.Light;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var weight))
        {
            return FontWeight.FromOpenTypeWeight(Math.Clamp(weight, 1, 999));
        }

        return FontWeights.Normal;
    }

    private static FontStyle ParseFontStyle(string? text)
    {
        var value = (text ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            "italic" => FontStyles.Italic,
            "oblique" => FontStyles.Oblique,
            _ => FontStyles.Normal
        };
    }

    // =====================================================================
    // Path data
    // =====================================================================

    /// <summary>Parses SVG path data (M, L, H, V, C, S, Q, T, A, Z in absolute and relative form) into a geometry.</summary>
    public static Geometry ParsePathGeometry(string? data, bool evenOdd = false)
    {
        var geometry = new PathGeometry { FillRule = evenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
        if (string.IsNullOrWhiteSpace(data))
        {
            return geometry;
        }

        var parser = new PathScanner(data);
        PathFigure? figure = null;
        var current = new Point(0, 0);
        var start = new Point(0, 0);
        var lastCubicControl = new Point(0, 0);
        var lastQuadControl = new Point(0, 0);
        var lastCommand = '\0';
        var previousWasCubic = false;
        var previousWasQuad = false;

        while (true)
        {
            parser.SkipSeparators();
            if (parser.AtEnd)
            {
                break;
            }

            char command;
            var next = parser.PeekChar();
            if (IsCommandLetter(next))
            {
                command = next;
                parser.Advance();
            }
            else if (lastCommand != '\0')
            {
                command = lastCommand;
            }
            else
            {
                throw new FormatException("Invalid SVG path data.");
            }

            var relative = char.IsLower(command);
            var upper = char.ToUpperInvariant(command);
            switch (upper)
            {
                case 'Z':
                    if (figure is not null)
                    {
                        figure.IsClosed = true;
                        figure = null;
                    }

                    current = start;
                    previousWasCubic = false;
                    previousWasQuad = false;
                    lastCommand = '\0';
                    break;

                case 'M':
                {
                    var point = ReadPoint(parser, relative, current);
                    current = point;
                    start = point;
                    figure = new PathFigure { StartPoint = point, IsFilled = true, IsClosed = false };
                    geometry.Figures.Add(figure);
                    lastCommand = relative ? 'l' : 'L';
                    previousWasCubic = false;
                    previousWasQuad = false;
                    break;
                }

                case 'L':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var point = ReadPoint(parser, relative, current);
                    figure!.Segments.Add(new LineSegment(point, true));
                    current = point;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = false;
                    break;
                }

                case 'H':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var x = parser.ReadNumber();
                    var point = new Point(relative ? current.X + x : x, current.Y);
                    figure!.Segments.Add(new LineSegment(point, true));
                    current = point;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = false;
                    break;
                }

                case 'V':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var y = parser.ReadNumber();
                    var point = new Point(current.X, relative ? current.Y + y : y);
                    figure!.Segments.Add(new LineSegment(point, true));
                    current = point;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = false;
                    break;
                }

                case 'C':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var control1 = ReadPoint(parser, relative, current);
                    var control2 = ReadPoint(parser, relative, current);
                    var end = ReadPoint(parser, relative, current);
                    figure!.Segments.Add(new BezierSegment(control1, control2, end, true));
                    lastCubicControl = control2;
                    current = end;
                    lastCommand = command;
                    previousWasCubic = true;
                    previousWasQuad = false;
                    break;
                }

                case 'S':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var control2 = ReadPoint(parser, relative, current);
                    var end = ReadPoint(parser, relative, current);
                    var control1 = previousWasCubic
                        ? new Point(2 * current.X - lastCubicControl.X, 2 * current.Y - lastCubicControl.Y)
                        : current;
                    figure!.Segments.Add(new BezierSegment(control1, control2, end, true));
                    lastCubicControl = control2;
                    current = end;
                    lastCommand = command;
                    previousWasCubic = true;
                    previousWasQuad = false;
                    break;
                }

                case 'Q':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var control = ReadPoint(parser, relative, current);
                    var end = ReadPoint(parser, relative, current);
                    figure!.Segments.Add(new QuadraticBezierSegment(control, end, true));
                    lastQuadControl = control;
                    current = end;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = true;
                    break;
                }

                case 'T':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var end = ReadPoint(parser, relative, current);
                    var control = previousWasQuad
                        ? new Point(2 * current.X - lastQuadControl.X, 2 * current.Y - lastQuadControl.Y)
                        : current;
                    figure!.Segments.Add(new QuadraticBezierSegment(control, end, true));
                    lastQuadControl = control;
                    current = end;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = true;
                    break;
                }

                case 'A':
                {
                    EnsureFigure(geometry, ref figure, current);
                    var rx = Math.Abs(parser.ReadNumber());
                    var ry = Math.Abs(parser.ReadNumber());
                    var rotation = parser.ReadNumber();
                    var largeArc = parser.ReadFlag();
                    var sweep = parser.ReadFlag();
                    var end = ReadPoint(parser, relative, current);
                    if (Math.Abs(end.X - current.X) < 1e-12 && Math.Abs(end.Y - current.Y) < 1e-12)
                    {
                        lastCommand = command;
                        previousWasCubic = false;
                        previousWasQuad = false;
                        break;
                    }

                    if (rx <= 1e-12 || ry <= 1e-12)
                    {
                        figure!.Segments.Add(new LineSegment(end, true));
                    }
                    else
                    {
                        figure!.Segments.Add(new ArcSegment(
                            end,
                            new Size(rx, ry),
                            rotation,
                            largeArc,
                            sweep ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                            true));
                    }

                    current = end;
                    lastCommand = command;
                    previousWasCubic = false;
                    previousWasQuad = false;
                    break;
                }

                default:
                    throw new FormatException("Invalid SVG path command: " + command);
            }
        }

        return geometry;
    }

    private static void EnsureFigure(PathGeometry geometry, ref PathFigure? figure, Point current)
    {
        if (figure is not null)
        {
            return;
        }

        figure = new PathFigure { StartPoint = current, IsFilled = true, IsClosed = false };
        geometry.Figures.Add(figure);
    }

    private static Point ReadPoint(PathScanner parser, bool relative, Point current)
    {
        var x = parser.ReadNumber();
        var y = parser.ReadNumber();
        return relative ? new Point(current.X + x, current.Y + y) : new Point(x, y);
    }

    private static bool IsCommandLetter(char value) =>
        value is 'M' or 'm' or 'L' or 'l' or 'H' or 'h' or 'V' or 'v' or 'C' or 'c' or 'S' or 's'
            or 'Q' or 'q' or 'T' or 't' or 'A' or 'a' or 'Z' or 'z';

    private sealed class PathScanner
    {
        private readonly string _text;
        private int _position;

        public PathScanner(string text) => _text = text;

        public bool AtEnd => _position >= _text.Length;

        public char PeekChar() => _text[_position];

        public void Advance() => _position++;

        public void SkipSeparators()
        {
            while (_position < _text.Length && (char.IsWhiteSpace(_text[_position]) || _text[_position] == ','))
            {
                _position++;
            }
        }

        public double ReadNumber()
        {
            SkipSeparators();
            var start = _position;
            if (_position < _text.Length && (_text[_position] == '+' || _text[_position] == '-'))
            {
                _position++;
            }

            var digits = false;
            while (_position < _text.Length && char.IsDigit(_text[_position]))
            {
                _position++;
                digits = true;
            }

            if (_position < _text.Length && _text[_position] == '.')
            {
                _position++;
                while (_position < _text.Length && char.IsDigit(_text[_position]))
                {
                    _position++;
                    digits = true;
                }
            }

            if (!digits)
            {
                throw new FormatException("Invalid number in SVG path data.");
            }

            if (_position < _text.Length && (_text[_position] == 'e' || _text[_position] == 'E'))
            {
                var exponentStart = _position;
                _position++;
                if (_position < _text.Length && (_text[_position] == '+' || _text[_position] == '-'))
                {
                    _position++;
                }

                var exponentDigits = false;
                while (_position < _text.Length && char.IsDigit(_text[_position]))
                {
                    _position++;
                    exponentDigits = true;
                }

                if (!exponentDigits)
                {
                    _position = exponentStart;
                }
            }

            var text = _text[start.._position];
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new FormatException("Invalid number in SVG path data: " + text);
            }

            return value;
        }

        public bool ReadFlag()
        {
            SkipSeparators();
            if (_position >= _text.Length || (_text[_position] != '0' && _text[_position] != '1'))
            {
                throw new FormatException("Invalid arc flag in SVG path data.");
            }

            var value = _text[_position] == '1';
            _position++;
            return value;
        }
    }

    // =====================================================================
    // Small helpers
    // =====================================================================

    private static bool NameIs(XElement element, string name) => string.Equals(element.Name.LocalName, name, StringComparison.Ordinal);

    private static string? Attr(XElement element, string name) => element.Attribute(name)?.Value;

    private static string? Href(XElement element)
    {
        foreach (var attribute in element.Attributes())
        {
            if (!attribute.IsNamespaceDeclaration && attribute.Name.LocalName == "href")
            {
                return attribute.Value.Trim();
            }
        }

        return null;
    }

    private static bool TryOpacity(string? text, out double opacity)
    {
        opacity = 1;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
        {
            if (!TryNumber(trimmed[..^1], out var percent))
            {
                return false;
            }

            opacity = Math.Clamp(percent / 100.0, 0, 1);
            return true;
        }

        if (!TryNumber(trimmed, out var value))
        {
            return false;
        }

        opacity = Math.Clamp(value, 0, 1);
        return true;
    }

    private static bool TryNumber(string? text, out double value)
    {
        value = 0;
        return !string.IsNullOrWhiteSpace(text)
            && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value)
            && !double.IsInfinity(value);
    }

    private static List<double> ParseNumberList(string? text)
    {
        var numbers = new List<double>();
        if (string.IsNullOrEmpty(text))
        {
            return numbers;
        }

        foreach (Match match in NumberRegex.Matches(text))
        {
            if (double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && !double.IsNaN(value) && !double.IsInfinity(value))
            {
                numbers.Add(value);
            }
        }

        return numbers;
    }

    private static bool TryParseRootLength(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
        {
            return false;
        }

        return TryLength(trimmed, 0, 16, out value) && value > 0;
    }

    private static bool TryLength(string? text, double percentReference, double fontSize, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var match = NumberRegex.Match(trimmed);
        if (!match.Success || match.Index != 0)
        {
            return false;
        }

        if (!double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || double.IsNaN(number) || double.IsInfinity(number))
        {
            return false;
        }

        var unit = trimmed[match.Length..].Trim().ToLowerInvariant();
        switch (unit)
        {
            case "":
            case "px":
                value = number;
                return true;
            case "pt":
                value = number * 96.0 / 72.0;
                return true;
            case "pc":
                value = number * 16.0;
                return true;
            case "mm":
                value = number * 96.0 / 25.4;
                return true;
            case "cm":
                value = number * 96.0 / 2.54;
                return true;
            case "in":
                value = number * 96.0;
                return true;
            case "em":
                value = number * (fontSize > 0 ? fontSize : 16);
                return true;
            case "ex":
                value = number * (fontSize > 0 ? fontSize : 16) * 0.5;
                return true;
            case "%":
                value = number * percentReference / 100.0;
                return true;
            default:
                return false;
        }
    }

    private static double NumberAttr(XElement element, string name, double percentReference = 0, double fallback = 0)
    {
        var text = Attr(element, name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        var trimmed = text.Trim();
        if (trimmed.EndsWith('%'))
        {
            if (percentReference <= 0)
            {
                return fallback;
            }

            var percentNumbers = ParseNumberList(trimmed);
            return percentNumbers.Count > 0 ? percentNumbers[0] * percentReference / 100.0 : fallback;
        }

        if (TryLength(trimmed, 0, 16, out var length) && !trimmed.Contains(' ') && !trimmed.Contains(','))
        {
            return length;
        }

        var numbers = ParseNumberList(trimmed);
        return numbers.Count > 0 ? numbers[0] : fallback;
    }

    private sealed class SvgState
    {
        public string? Fill = "#000000";
        public double FillOpacity = 1;
        public FillRule FillRule = FillRule.Nonzero;
        public string? Stroke;
        public double StrokeOpacity = 1;
        public double StrokeWidth = 1;
        public PenLineCap LineCap = PenLineCap.Flat;
        public PenLineJoin LineJoin = PenLineJoin.Miter;
        public double MiterLimit = 4;
        public double[]? DashArray;
        public double DashOffset;
        public string Color = "#000000";
        public string? FontFamily;
        public double FontSize = 16;
        public string FontWeight = "normal";
        public string FontStyle = "normal";
        public string TextAnchor = "start";
        public bool Visible = true;

        public SvgState Clone() => (SvgState)MemberwiseClone();
    }

    private sealed class SvgContext
    {
        public double Width = 300;
        public double Height = 150;
        public double UserWidth = 300;
        public double UserHeight = 150;
        public readonly Dictionary<string, XElement> Ids = new(StringComparer.Ordinal);
        public readonly List<CssRule> Rules = new();
        public int ElementCount;

        /// <summary>Length that SVG uses for percentages of circles, radii and stroke widths.</summary>
        public double Diagonal => Math.Sqrt((UserWidth * UserWidth + UserHeight * UserHeight) / 2.0);
    }

    private sealed class CssRule
    {
        public string? Tag;
        public string? Id;
        public string[] Classes = Array.Empty<string>();
        public int Specificity;
        public int Order;
        public List<KeyValuePair<string, string>> Declarations = new();
    }
}
