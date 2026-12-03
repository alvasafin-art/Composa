using System.Numerics;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    private static bool Oscillates(SurfacePoint[] chart)
    {
        float convex = 0, concave = 0;
        for (var i = Mid * Side + 1; i < (Mid + 1) * Side; i++)
        {
            var difference = chart[i].Normal - chart[i - 1].Normal;
            var curvature = Vector3.Dot(difference, Normalize(chart[i].Position - chart[i - 1].Position));
            convex += Math.Max(0, curvature);
            concave += Math.Max(0, -curvature);
        }
        return convex > .35f && concave > .35f;
    }

    // Refine a measured sheet section against continuous material contrast.
    // The anchor fixes its phase. Search both ways along the section, penalising
    // displacement and rapid changes so unrelated crossing strokes cannot steer it.
    private void RegisterMaterialRow(SKPoint[] points, SurfacePoint[] chart, byte[] coverage, byte[] rgb, SKMatrix inverse)
    {
        if (rgb.Length != 8 + 3 * map.Width * map.Height) return;
        const int subdivisions = 4;
        // Include texture outside the artwork so the optimisation has two-sided
        // support even at the visible endpoints of the decal.
        var path = new SKPoint[(Side + 1) * subdivisions + 1];
        for (var i = 0; i < path.Length; i++)
        {
            var col = Math.Clamp(i / subdivisions - 1, 0, Side - 2);
            var t = i / (float)subdivisions - 1 - col;
            var a = inverse.MapPoint(points[Mid * Side + col]);
            var b = inverse.MapPoint(points[Mid * Side + col + 1]);
            path[i] = new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }
        var spread = Math.Clamp((int)(SKPoint.Distance(path[0], path[^1]) * .08f), 4, 20);
        var bins = spread * 2 + 1;
        var parents = new int[path.Length, bins];
        var shifts = new float[path.Length];
        var normals = new SKPoint[path.Length];
        var anchor = path.Length / 2;
        var direction = path[anchor + 1] - path[anchor - 1];
        if (direction.Length < .1f) return;
        normals[anchor] = new(-direction.Y / direction.Length, direction.X / direction.Length);
        var phase = 0;
        var peak = Contrast(path[anchor], normals[anchor], 0);
        for (var offset = -3; offset <= 3; offset++)
        {
            var intensity = Contrast(path[anchor], normals[anchor], offset);
            if (intensity <= peak) continue;
            phase = offset; peak = intensity;
        }
        float Subpixel(int i, int bin)
        {
            var l = Contrast(path[i], normals[i], bin - 1);
            var m = Contrast(path[i], normals[i], bin);
            var r = Contrast(path[i], normals[i], bin + 1);
            var curvature = l - 2 * m + r;
            return curvature < -1 && m >= l && m >= r ? .5f * (l - r) / curvature : 0;
        }
        var anchorPhase = phase + Subpixel(anchor, phase);
        float gain = 0, contrast = 0;
        foreach (var sign in new[] { -1, 1 })
        {
            var costs = Enumerable.Repeat(float.NegativeInfinity, bins).ToArray();
            costs[spread + phase] = 0;
            for (var i = anchor + sign; i >= 0 && i < path.Length; i += sign)
            {
                var tangent = path[Math.Min(path.Length - 1, i + 1)] - path[Math.Max(0, i - 1)];
                if (tangent.Length < .1f) return;
                var n = normals[i] = new SKPoint(-tangent.Y / tangent.Length, tangent.X / tangent.Length);
                var next = new float[bins];
                for (var j = 0; j < bins; j++)
                {
                    var edge = Contrast(path[i], n, j - spread);
                    var best = float.NegativeInfinity;
                    for (var k = Math.Max(0, j - 3); k <= Math.Min(bins - 1, j + 3); k++)
                    {
                        var score = costs[k] - 4 * Math.Abs(j - k);
                        if (score <= best) continue;
                        best = score; parents[i, j] = k;
                    }
                    next[j] = best + edge - .65f * Math.Abs(j - spread);
                }
                costs = next;
            }
            var end = sign > 0 ? path.Length - 1 : 0;
            var state = Array.IndexOf(costs, costs.Max());
            for (var i = end; i != anchor; i -= sign)
            {
                shifts[i] = state - spread + Subpixel(i, state - spread) - anchorPhase;
                var edge = Contrast(path[i], normals[i], state - spread);
                contrast += edge;
                gain += edge - Contrast(path[i], normals[i], 0);
                state = parents[i, state];
            }
        }
        if (contrast / path.Length < 24 || gain / path.Length < 3) return;
        for (var x = 0; x < Side; x++)
        {
            var i = (x + 1) * subdivisions;
            var offset = new SKPoint(normals[i].X * shifts[i], normals[i].Y * shifts[i]);
            for (var y = 0; y < Side; y++)
            {
                var at = y * Side + x;
                var pixel = inverse.MapPoint(points[at]) + offset;
                if (!Measure(pixel, out var p, out var n) || Math.Abs(p.Z - chart[at].Position.Z) > p.Z * .04f) continue;
                points[at] = toDocument.MapPoint(pixel);
                chart[at] = new(p, n);
                coverage[at] = Visibility(pixel, p, n);
            }
        }

        float Contrast(SKPoint p, SKPoint n, int offset)
        {
            Vector3 SideColor(float d)
            {
                var sx = p.X + n.X * d - .5f;
                var sy = p.Y + n.Y * d - .5f;
                var x = (int)MathF.Floor(sx);
                var y = (int)MathF.Floor(sy);
                if (x < 1 || y < 1 || x >= map.Width - 2 || y >= map.Height - 2) return default;
                var area = map.Width * map.Height;
                Vector3 Color(int k) => new(rgb[k], rgb[k + area], rgb[k + 2 * area]);
                var sum = Vector3.Zero;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var k = 8 + (y + dy) * map.Width + x + dx;
                        var top = Vector3.Lerp(Color(k), Color(k + 1), sx - x);
                        var bottom = Vector3.Lerp(Color(k + map.Width), Color(k + map.Width + 1), sx - x);
                        sum += Vector3.Lerp(top, bottom, sy - y);
                    }
                return sum / 9;
            }
            var low = SideColor(offset - 3);
            var high = SideColor(offset + 3);
            var middle = SideColor(offset);
            var dark = Math.Max(0, Math.Min(low.Length(), high.Length()) - middle.Length());
            return Math.Min(110, .65f * Vector3.Distance(low, high) + 2 * dark);
        }
    }
}
