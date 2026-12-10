using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

// Rectangles are disjoint. Bound fragmentation, while keeping distant small
// changes apart instead of compositing the large empty rectangle between them.
internal static class CanvasFrameDamage
{
    internal static SKRectI[] Merge(IEnumerable<SKRectI> rectangles)
    {
        List<SKRectI> result = [];
        foreach (var rectangle in rectangles)
        {
            if (rectangle.IsEmpty) continue;
            var merged = rectangle;
            for (var i = result.Count - 1; i >= 0; i--)
            {
                if (!merged.IntersectsWith(result[i])) continue;
                merged = Geometry.Union(merged, result[i]); result.RemoveAt(i); i = result.Count;
            }
            result.Add(merged);
            if (result.Count > 16) result = [result.Aggregate(Geometry.Union)];
        }
        return [.. result];
    }

    internal static SKRectI[] Except(IEnumerable<SKRectI> source, IReadOnlyList<SKRectI> overwritten)
    {
        List<SKRectI> result = [.. source];
        foreach (var cut in overwritten)
        {
            List<SKRectI> next = [];
            foreach (var rectangle in result)
            {
                var intersection = Geometry.Intersect(rectangle, cut);
                if (intersection.IsEmpty) { next.Add(rectangle); continue; }
                Add(new(rectangle.Left, rectangle.Top, rectangle.Right, intersection.Top));
                Add(new(rectangle.Left, intersection.Bottom, rectangle.Right, rectangle.Bottom));
                Add(new(rectangle.Left, intersection.Top, intersection.Left, intersection.Bottom));
                Add(new(intersection.Right, intersection.Top, rectangle.Right, intersection.Bottom));
            }
            result = next;
            void Add(SKRectI r) { if (!r.IsEmpty) next.Add(r); }
        }
        return [.. result];
    }
}
