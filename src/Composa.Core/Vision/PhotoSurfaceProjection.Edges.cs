using System.Numerics;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    private int AlignFaceEdges(Face[] faces, byte[] rgb, SKPoint center, float width)
    {
        if (rgb.Length != 8 + map.Width * map.Height * 3) return 0;
        var coefficients = faces.Select(face => face.Normal / face.Offset).ToArray();
        var equations = new List<(int A, int B, Vector3 Normal)>();
        for (var a = 0; a < faces.Length; a++)
        for (var b = a + 1; b < faces.Length; b++)
        {
            if (FindVisibleEdge(faces[a], faces[b], coefficients[a] - coefficients[b], rgb, center, width) is { } edge)
                equations.Add((a, b, edge));
        }
        if (equations.Count < faces.Length - 1) return 0;
        for (var i = 0; i < 14; i++)
        {
            foreach (var (a, b, normal) in equations)
            {
                var difference = coefficients[a] - coefficients[b];
                var correction = normal * Vector3.Dot(normal, difference) - difference;
                coefficients[a] += correction * (a == 0 ? .25f : .5f);
                coefficients[b] -= correction * (a == 0 ? .75f : .5f);
            }
        }
        for (var i = 0; i < faces.Length; i++)
        {
            var value = coefficients[i];
            var length = value.Length();
            if (length <= 1e-7f || Vector3.Dot(faces[i].Normal, -value / length) < .92f) return 0;
        }
        for (var i = 0; i < faces.Length; i++)
        {
            var value = coefficients[i];
            var offset = -1 / value.Length();
            faces[i] = new(value * offset, offset);
        }
        return equations.Count;
    }

    // The learned plane boundary limits the area searched in RGB. Inverse
    // depth makes a projected crease a linear constraint on the two planes.
    private Vector3? FindVisibleEdge(Face a, Face b, Vector3 difference, byte[] rgb, SKPoint center, float width)
    {
        var length = MathF.Sqrt(difference.X * difference.X + difference.Y * difference.Y);
        if (length < .002f) return null;
        var normal = new SKPoint(difference.X / length, difference.Y / length);
        var tangent = new SKPoint(-normal.Y, normal.X);
        var atCenter = Vector3.Dot(difference, Ray(center)) * map.Focal / length;
        if (MathF.Abs(atCenter) > width * .78f) return null;
        var centerOnLine = new SKPoint(center.X - normal.X * atCenter, center.Y - normal.Y * atCenter);
        var reach = (int)MathF.Ceiling(width * .72f);
        var radius = Math.Clamp((int)MathF.Ceiling(width * .10f), 5, 15);
        var candidates = new List<(float T, float O, float Strength)>();
        for (var t = -reach; t <= reach; t += 3)
        {
            float top = 0;
            var best = 0;
            for (var o = -radius; o <= radius; o++)
            {
                var px = centerOnLine.X + tangent.X * t + normal.X * o;
                var py = centerOnLine.Y + tangent.Y * t + normal.Y * o;
                var lo = new SKPoint(px - normal.X * 1.35f, py - normal.Y * 1.35f);
                var hi = new SKPoint(px + normal.X * 1.35f, py + normal.Y * 1.35f);
                var gradient = ColorDifference(lo, hi);
                if (gradient < 23) continue;
                var left = new SKPoint(px - normal.X * 4.5f, py - normal.Y * 4.5f);
                var right = new SKPoint(px + normal.X * 4.5f, py + normal.Y * 4.5f);
                if (!(Consistent(left, a) && Consistent(right, b) ||
                      Consistent(left, b) && Consistent(right, a))) continue;
                var strength = MathF.Min(175, gradient) * (1 - .28f * MathF.Abs(o) / radius);
                if (strength <= top) continue;
                top = strength;
                best = o;
            }
            if (top > 0) candidates.Add((t, best, top));
        }
        if (candidates.Count < 8) return null;
        float winning = 0, offset = 0, skew = 0;
        foreach (var start in candidates)
        foreach (var end in candidates)
        {
            if (end.T - start.T < width * .20f) continue;
            var slope = (end.O - start.O) / (end.T - start.T);
            if (MathF.Abs(slope) > .24f) continue;
            var bias = start.O - start.T * slope;
            var score = 0f;
            var count = 0;
            foreach (var line in candidates)
            {
                var error = MathF.Abs(line.O - bias - slope * line.T);
                if (error > 1.35f) continue;
                score += line.Strength * (1 - error * .35f);
                count++;
            }
            score *= 1 - .27f * MathF.Abs(slope) / .24f;
            if (count < Math.Max(8, candidates.Count * .35f) || score <= winning) continue;
            winning = score;
            offset = bias;
            skew = slope;
        }
        if (winning <= 0) return null;
        var lineX = normal.X - tangent.X * skew;
        var lineY = normal.Y - tangent.Y * skew;
        var lineBias = -lineX * centerOnLine.X - lineY * centerOnLine.Y - offset;
        return Vector3.Normalize(new(lineX * map.Focal, lineY * map.Focal,
            lineBias + lineX * map.Width * .5f + lineY * map.Height * .5f));

        bool Consistent(SKPoint p, Face face)
        {
            var index = Index(p);
            if (index < 0 || map.Depth[index] <= 0) return false;
            var ray = Ray(p);
            return MathF.Abs(face.Distance(ray * map.Depth[index])) < map.Depth[index] * .08f &&
                MathF.Abs(Vector3.Dot(face.Normal, Normal(index))) > .71f;
        }

        float ColorDifference(SKPoint a, SKPoint b)
        {
            var left = Index(a);
            var right = Index(b);
            if (left < 0 || right < 0) return 0;
            var channel = map.Width * map.Height;
            return Math.Max(Math.Abs(rgb[8 + left] - rgb[8 + right]), Math.Max(
                Math.Abs(rgb[8 + channel + left] - rgb[8 + channel + right]),
                Math.Abs(rgb[8 + 2 * channel + left] - rgb[8 + 2 * channel + right])));
        }

        int Index(SKPoint p) => p.X >= 0 && p.X < map.Width && p.Y >= 0 && p.Y < map.Height
            ? (int)p.Y * map.Width + (int)p.X : -1;
    }
}
