using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.IO;

public static partial class SvgImporter
{
    private const int MaxSvgCharacters = 8 * 1024 * 1024;
    private static readonly XNamespace SvgNamespace = "http://www.w3.org/2000/svg";

    /// <summary>Builds nested editable shapes for the supported SVG subset, with a source-sized document.</summary>
    public static Document? ReadVectors(Stream source, long budget = long.MaxValue)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MaxSvgCharacters
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != SvgNamespace + "svg") return null;
        var box = Values((string?)root.Attribute("viewBox"));
        var widthValue = Length(root, "width", box.Length == 4 ? box[2] : 300);
        var heightValue = Length(root, "height", box.Length == 4 ? box[3] : 150);
        if (!(widthValue > 0 && heightValue > 0) || !DocumentLimits.FitsSurface((long)Math.Ceiling(widthValue), (long)Math.Ceiling(heightValue)))
            return null;
        int width = (int)Math.Ceiling(widthValue), height = (int)Math.Ceiling(heightValue);
        if (box.Length is not (0 or 4) || box.Length == 4 && !(box[2] > 0 && box[3] > 0)) return null;
        budget -= (long)width * height;
        if (budget < 0) throw new InvalidDataException("The SVG exceeds the document memory limit.");
        var matrix = SKMatrix.Identity;
        if (box.Length == 4)
        {
            var ratio = (string?)root.Attribute("preserveAspectRatio");
            float sx = widthValue / box[2], sy = heightValue / box[3];
            if (ratio == "none") matrix = new(sx, 0, -box[0] * sx, 0, sy, -box[1] * sy, 0, 0, 1);
            else if (ratio is null or "xMidYMid" or "xMidYMid meet")
            {
                var scale = Math.Min(sx, sy);
                matrix = new(scale, 0, (widthValue - box[2] * scale) / 2 - box[0] * scale,
                    0, scale, (heightValue - box[3] * scale) / 2 - box[1] * scale, 0, 0, 1);
            }
            else return null;
        }

        var owned = new List<SKBitmap>();
        try
        {
            var doc = new Document(width, height);
            var count = 0;
            var gradients = root.Descendants(SvgNamespace + "linearGradient")
                .Where(element => element.Attribute("id") != null)
                .DistinctBy(element => (string)element.Attribute("id")!)
                .ToDictionary(element => (string)element.Attribute("id")!, StringComparer.Ordinal);
            if (!ReadElement(root, doc.Layers, new(), matrix, ref budget, ref count, owned, gradients, 0) || doc.Layers.Count == 0)
                return null;
            doc.SetActive(doc.Layers[^1].Id);
            owned.Clear();
            return doc;
        }
        finally { foreach (var pixels in owned) pixels.Dispose(); }
    }

    private sealed record Style(string Fill = "black", string Stroke = "none", string FillOpacity = "1",
        string StrokeOpacity = "1", string StrokeWidth = "1", string FillRule = "nonzero", string StrokeCap = "butt");

    private static bool ReadElement(XElement element, List<Layer> layers, Style inherited, SKMatrix parent,
        ref long budget, ref int count, List<SKBitmap> owned, IReadOnlyDictionary<string, XElement> gradients, int level)
    {
        if (element.Name.Namespace != SvgNamespace || level > 64 || ++count >= EditorSession.MaxLayers) return false;
        var kind = element.Name.LocalName;
        if (kind is "title" or "desc" or "metadata" or "defs") return true;
        if (element.Attributes().Any(a => a.Name.LocalName is "class" or "clip-path" or "mask" or "filter" or "vector-effect"
                or "stroke-dasharray" or "stroke-linejoin" or "marker-start" or "marker-mid" or "marker-end"))
            return false;
        var css = ((string?)element.Attribute("style") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(property => property.Split(':', 2, StringSplitOptions.TrimEntries)).ToArray();
        if (css.Any(item => item.Length != 2 || item[0] is not ("fill" or "stroke" or "fill-opacity" or "stroke-opacity"
                or "stroke-width" or "fill-rule" or "stroke-linecap" or "opacity" or "display" or "visibility"))) return false;
        string Get(string name, string fallback) => css.LastOrDefault(item => item[0] == name)?[1] ?? (string?)element.Attribute(name) ?? fallback;
        if (Get("display", "") == "none") return true;
        if (Get("visibility", "") is "hidden" or "collapse") return false;
        if (!TryTransform((string?)element.Attribute("transform"), out var local)) return false;
        var matrix = SKMatrix.Concat(parent, local);
        if (!float.TryParse(Get("opacity", "1"), CultureInfo.InvariantCulture, out var opacity) || opacity is < 0 or > 1)
            return false;
        var style = new Style(Get("fill", inherited.Fill), Get("stroke", inherited.Stroke),
            Get("fill-opacity", inherited.FillOpacity), Get("stroke-opacity", inherited.StrokeOpacity),
            Get("stroke-width", inherited.StrokeWidth), Get("fill-rule", inherited.FillRule), Get("stroke-linecap", inherited.StrokeCap));
        var name = (string?)element.Attribute("id") ?? kind;
        if (kind == "g" || kind == "svg" && level == 0)
        {
            var group = Layer.Group(name);
            group.Opacity = opacity;
            foreach (var child in element.Elements())
                if (!ReadElement(child, group.Children, style, matrix, ref budget, ref count, owned, gradients, level + 1)) return false;
            if (group.Children.Count > 0)
            {
                if (kind == "svg" && opacity == 1) layers.AddRange(group.Children);
                else layers.Add(group);
            }
            return true;
        }

        using var path = Shape(element);
        if (path == null) return false;
        if (path.IsEmpty) return true;
        var ink = path.TightBounds;
        if (!Paint(style.Fill, style.FillOpacity, gradients, ink, out var fill, out var fillGradient)
            || !Paint(style.Stroke, style.StrokeOpacity, gradients, ink, out var stroke, out var strokeGradient)
            || style.FillRule is not ("nonzero" or "evenodd") || style.StrokeCap is not ("butt" or "round")) return false;
        if (fill == null && stroke == null) return true;
        var strokeWidth = stroke == null ? 0 : Length(style.StrokeWidth);
        if (!float.IsFinite(strokeWidth) || strokeWidth < 0 || strokeWidth > 5000) return false;
        var bounds = ink;
        bounds.Inflate(strokeWidth / 2 + 1, strokeWidth / 2 + 1);
        if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) || !DocumentLimits.FitsSurface((long)Math.Ceiling(bounds.Width + 1), (long)Math.Ceiling(bounds.Height + 1))) return false;
        var rect = new SKRectI((int)MathF.Floor(bounds.Left), (int)MathF.Floor(bounds.Top), (int)MathF.Ceiling(bounds.Right), (int)MathF.Ceiling(bounds.Bottom));
        if ((long)rect.Width * rect.Height > budget) throw new InvalidDataException("The SVG exceeds the document memory limit.");
        var geometry = Geometry(path, rect, fill != null, style.FillRule == "evenodd");
        if (geometry == null) return false;
        var shape = new ShapeStyle(ShapeKind.Path, fill ?? 0, 0)
        {
            Path = geometry, FillEnabled = fill != null, Stroke = stroke, StrokeEnabled = strokeWidth > 0,
            StrokeWidth = strokeWidth, RoundCaps = style.StrokeCap == "round",
            FillGradient = fillGradient?.Invoke(rect), StrokeGradient = strokeGradient?.Invoke(rect)
        };
        var pixels = EditorSession.RenderShape(shape, rect.Width, rect.Height);
        owned.Add(pixels);
        budget -= (long)rect.Width * rect.Height;
        var layer = Layer.Raster(name, pixels);
        layer.Shape = shape;
        layer.Opacity = opacity;
        layer.Transform = LayerTransform.FromMatrix(SKMatrix.Concat(matrix, SKMatrix.CreateTranslation(rect.Left, rect.Top)), rect.Width, rect.Height);
        layers.Add(layer);
        return true;
    }

    private static SKPath? Shape(XElement element)
    {
        var kind = element.Name.LocalName;
        if (kind == "path") return SKPath.ParseSvgPathData((string?)element.Attribute("d") ?? "");
        var path = new SKPath();
        float N(string property) => Length(element, property, 0);
        switch (kind)
        {
            case "rect":
                var bounds = SKRect.Create(N("x"), N("y"), N("width"), N("height"));
                var rx = Length(element, "rx", N("ry"));
                var ry = Length(element, "ry", rx);
                path.AddRoundRect(bounds, rx, ry);
                break;
            case "circle":
                path.AddCircle(N("cx"), N("cy"), N("r"));
                break;
            case "ellipse":
                path.AddOval(SKRect.Create(N("cx") - N("rx"), N("cy") - N("ry"), 2 * N("rx"), 2 * N("ry")));
                break;
            case "line":
                path.MoveTo(N("x1"), N("y1")); path.LineTo(N("x2"), N("y2"));
                break;
            case "polygon":
            case "polyline":
                var points = Values((string?)element.Attribute("points"));
                if (points.Length is >= 4 and <= 16384 && points.Length % 2 == 0)
                    path.AddPoly(Enumerable.Range(0, points.Length / 2).Select(i => new SKPoint(points[2 * i], points[2 * i + 1])).ToArray(),
                        close: kind == "polygon");
                break;
            default:
                path.Dispose();
                return null;
        }
        return path;
    }

    private static VectorPath? Geometry(SKPath path, SKRectI rect, bool fill, bool evenOdd)
    {
        if (path.PointCount > 8192) return null;
        var nodes = new List<BezierNode>();
        using var iterator = path.CreateRawIterator();
        var points = new SKPoint[4];
        SKPoint Normalize(SKPoint p) => new((p.X - rect.Left) / rect.Width, (p.Y - rect.Top) / rect.Height);
        void Add(SKPoint p, bool starts = false)
        {
            var n = Normalize(p);
            nodes.Add(BezierNode.Corner(n.X, n.Y) with { StartsContour = starts });
        }
        static SKPoint Interpolate(SKPoint a, SKPoint b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        var closed = true;
        var ended = true;
        for (var verb = iterator.Next(points); verb != SKPathVerb.Done; verb = iterator.Next(points))
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    closed &= ended; ended = false;
                    Add(points[0], nodes.Count > 0);
                    break;
                case SKPathVerb.Line: Add(points[1]); break;
                case SKPathVerb.Cubic:
                case SKPathVerb.Quad:
                case SKPathVerb.Conic:
                    if (nodes.Count == 0) return null;
                    var last = verb == SKPathVerb.Cubic ? points[3] : points[2];
                    // Quadratics become cubics. Quarter circles use Skia's conic weight to preserve their tangents.
                    var weight = verb == SKPathVerb.Conic ? (float)(4 * iterator.ConicWeight() / (3 * (1 + iterator.ConicWeight()))) : 2f / 3;
                    var a = Normalize(verb == SKPathVerb.Cubic ? points[1] : Interpolate(points[0], points[1], weight));
                    var b = Normalize(verb == SKPathVerb.Cubic ? points[2] : Interpolate(last, points[1], weight));
                    nodes[^1] = nodes[^1] with { OutX = a.X, OutY = a.Y };
                    Add(last);
                    nodes[^1] = nodes[^1] with { InX = b.X, InY = b.Y };
                    break;
                case SKPathVerb.Close: ended = true; break;
            }
        }
        closed &= ended;
        if (nodes.Count < 2 || !closed && fill && nodes.Any(node => node.StartsContour)) return null;
        return new VectorPath { Closed = closed || fill, EvenOdd = evenOdd, Nodes = nodes.ToArray() };
    }

    private static bool Paint(string value, string alpha, IReadOnlyDictionary<string, XElement> gradients, SKRect ink,
        out uint? color, out Func<SKRectI, VectorGradient>? gradient)
    {
        gradient = null;
        if (!value.StartsWith("url(#", StringComparison.Ordinal) || !value.EndsWith(')'))
            return Color(value, alpha, out color);
        color = null;
        if (!gradients.TryGetValue(value[5..^1], out var source)
            || source.Attributes().Any(a => a.Name.LocalName is "href" or "gradientTransform")
            || (string?)source.Attribute("spreadMethod") is not (null or "pad")
            || !float.TryParse(alpha, CultureInfo.InvariantCulture, out var opacity)
            || !float.IsFinite(opacity) || opacity is < 0 or > 1) return false;
        var units = (string?)source.Attribute("gradientUnits");
        if (units is not (null or "objectBoundingBox" or "userSpaceOnUse")) return false;
        var relative = units != "userSpaceOnUse";
        float Position(string attr, string defaultValue)
        {
            var raw = (string?)source.Attribute(attr) ?? defaultValue;
            return relative ? Fraction(raw) : Length(raw);
        }
        var x1 = Position("x1", "0%"); var y1 = Position("y1", "0%");
        var x2 = Position("x2", "100%"); var y2 = Position("y2", "0%");
        if (!(float.IsFinite(x1) && float.IsFinite(y1) && float.IsFinite(x2) && float.IsFinite(y2))) return false;
        if (relative)
        {
            x1 = ink.Left + x1 * ink.Width; x2 = ink.Left + x2 * ink.Width;
            y1 = ink.Top + y1 * ink.Height; y2 = ink.Top + y2 * ink.Height;
        }
        var stops = source.Elements().ToArray();
        if (stops.Length is < 2 or > 64) return false;
        var colors = new List<GradientColorStop>(stops.Length);
        var alphas = new List<GradientOpacityStop>(stops.Length);
        float last = 0;
        foreach (var stop in stops)
        {
            if (stop.Name != SvgNamespace + "stop" || stop.Attributes().Any(a => a.Name.LocalName is "class" or "style")) return false;
            var offset = Fraction((string?)stop.Attribute("offset") ?? "0");
            if (!float.IsFinite(offset) || !Color((string?)stop.Attribute("stop-color") ?? "black",
                    (string?)stop.Attribute("stop-opacity") ?? "1", out var stopColor) || stopColor is not { } rgba) return false;
            last = Math.Clamp(offset, last, 1);
            colors.Add(new(last, rgba | 0xFF000000));
            alphas.Add(new(last, (rgba >> 24) / 255.0 * opacity));
        }
        var ramp = new GradientRamp { Colors = colors.ToArray(), Opacities = alphas.ToArray() };
        color = 0xFFFFFFFF;
        gradient = rect => new(ramp)
        {
            Endpoints = new((x1 - rect.Left) / rect.Width, (y1 - rect.Top) / rect.Height,
                (x2 - rect.Left) / rect.Width, (y2 - rect.Top) / rect.Height)
        };
        return true;
    }

    private static float Fraction(string value) => value.EndsWith('%') ? Length(value[..^1]) / 100 : Length(value);

    private static bool Color(string value, string alpha, out uint? color)
    {
        color = null;
        if (value == "none") return true;
        value = value switch { "black" => "#000000", "white" => "#ffffff", "red" => "#ff0000",
            "green" => "#008000", "blue" => "#0000ff", "transparent" => "#00000000", _ => value };
        if (!SKColor.TryParse(value, out var parsed) || !float.TryParse(alpha, CultureInfo.InvariantCulture, out var factor)
            || !float.IsFinite(factor) || factor is < 0 or > 1) return false;
        color = (uint)parsed.WithAlpha((byte)Math.Round(parsed.Alpha * factor));
        return true;
    }

    private static float Length(XElement element, string name, float fallback) =>
        element.Attribute(name) is { } value ? Length(value.Value) : fallback;
    private static float Length(string value) =>
        float.TryParse(value.EndsWith("px", StringComparison.Ordinal) ? value[..^2] : value, CultureInfo.InvariantCulture, out var length)
            ? length : float.NaN;
    private static float[] Values(string? input) => Regex.Matches(input ?? "", @"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?")
        .Select(match => float.Parse(match.Value, CultureInfo.InvariantCulture)).ToArray();

    private static bool TryTransform(string? value, out SKMatrix matrix)
    {
        matrix = SKMatrix.Identity;
        if (string.IsNullOrWhiteSpace(value)) return true;
        const string pattern = @"([a-zA-Z]+)\s*\(([^)]*)\)";
        if (Regex.Replace(value, pattern, "").Trim(' ', ',', '\r', '\n', '\t').Length != 0) return false;
        foreach (Match match in Regex.Matches(value, pattern))
        {
            var a = Values(match.Groups[2].Value);
            if (a.Any(number => !float.IsFinite(number))) return false;
            SKMatrix? next = match.Groups[1].Value switch
            {
                "matrix" when a.Length == 6 => new(a[0], a[2], a[4], a[1], a[3], a[5], 0, 0, 1),
                "translate" when a.Length is 1 or 2 => SKMatrix.CreateTranslation(a[0], a.Length == 2 ? a[1] : 0),
                "scale" when a.Length is 1 or 2 => SKMatrix.CreateScale(a[0], a.Length == 2 ? a[1] : a[0]),
                "rotate" when a.Length == 1 => SKMatrix.CreateRotationDegrees(a[0]),
                "rotate" when a.Length == 3 => SKMatrix.CreateRotationDegrees(a[0], a[1], a[2]),
                "skewX" when a.Length == 1 => SKMatrix.CreateSkew(MathF.Tan(a[0] * MathF.PI / 180), 0),
                "skewY" when a.Length == 1 => SKMatrix.CreateSkew(0, MathF.Tan(a[0] * MathF.PI / 180)),
                _ => null
            };
            if (next is not { } transform || !transform.TryInvert(out _)) return false;
            matrix = SKMatrix.Concat(matrix, transform);
        }
        return true;
    }
}
