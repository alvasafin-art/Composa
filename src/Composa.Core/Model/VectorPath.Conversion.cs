using SkiaSharp;

namespace Composa.Model;

public sealed partial record VectorPath
{
    /// <summary>Convert Skia curves to editable cubic handles on the destination grid.</summary>
    internal static VectorPath? FromOutline(SKPath path, SKRectI rect, bool fill, bool evenOdd, bool mergeClosingAnchors = false)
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
        var closed = false;
        var contour = 0;
        List<int>? openContours = null;
        bool ended = true;
        for (var verb = iterator.Next(points); verb != SKPathVerb.Done; verb = iterator.Next(points))
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    if (!ended) (openContours ??= []).Add(contour);
                    contour = nodes.Count;
                    ended = false;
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
                case SKPathVerb.Close:
                    // PathOps often ends the last cubic at the first anchor. Keeping both points
                    // makes one appear stuck when editing that corner with the pen.
                    if (mergeClosingAnchors && nodes.Count > contour + 2 &&
                        nodes[contour].X == nodes[^1].X && nodes[contour].Y == nodes[^1].Y)
                    {
                        nodes[contour] = nodes[contour] with { InX = nodes[^1].InX, InY = nodes[^1].InY };
                        nodes.RemoveAt(nodes.Count - 1);
                    }
                    closed = ended = true;
                    break;
            }
        }
        if (nodes.Count < 2 || (fill && !closed && openContours != null)) return null;
        if (closed && (!ended || openContours != null))
        {
            // The editor fills only explicitly closed contours in a mixed path.
            // Keep the existing raster fallback when SVG would also fill open contours.
            if (fill) return null;
            if (!ended) nodes[contour] = nodes[contour] with { OpensContour = true };
            if (openContours != null)
                foreach (var start in openContours) nodes[start] = nodes[start] with { OpensContour = true };
        }
        // The fill implicitly spans the endpoints. Only an explicit close also strokes that edge.
        return new VectorPath { Closed = closed, EvenOdd = evenOdd, Nodes = nodes.ToArray() };
    }
}
