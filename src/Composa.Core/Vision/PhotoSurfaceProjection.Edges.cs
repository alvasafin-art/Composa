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
        RectifyCorner(faces, equations, center, width);
        return equations.Count;
    }

    private void RectifyCorner(Face[] faces, List<(int A, int B, Vector3 Normal)> equations, SKPoint center, float width)
    {
        if (faces.Length != 3 || equations.Count != 3) return;
        var measured = faces.Select(f => f.Normal).ToArray();
        if (MathF.Abs(Vector3.Dot(measured[0], measured[1])) > .55f ||
            MathF.Abs(Vector3.Dot(measured[0], measured[2])) > .55f ||
            MathF.Abs(Vector3.Dot(measured[1], measured[2])) > .55f) return;

        // Three supported crease lines of a box constrain the vanishing
        // directions of the three perpendicular faces. Correct their common
        // orientation, which pairwise seam alignment alone cannot determine.
        var lines = new Vector3[3];
        foreach (var (a, b, normal) in equations) lines[3 - a - b] = normal;
        var n0 = measured[0];
        var n1 = Normalize(measured[1] - measured[0] * Vector3.Dot(measured[1], measured[0]));
        var n2 = Normalize(Vector3.Cross(n0, n1));
        if (Vector3.Dot(n2, measured[2]) < 0) n2 = -n2;
        var axes = new[] { n0, n1, n2 };
        for (var step = 0; step < 28; step++)
        {
            var rowX = new Vector3(.003f, 0, 0);
            var rowY = new Vector3(0, .003f, 0);
            var rowZ = new Vector3(0, 0, .003f);
            var rhs = Vector3.Zero;
            for (var i = 0; i < 3; i++)
            {
                Accumulate(lines[i], axes[i], 0, 1);
                for (var axis = 0; axis < 3; axis++)
                {
                    var basis = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
                    Accumulate(basis, axes[i], measured[i][axis], .007f);
                }
            }
            var determinant = Vector3.Dot(rowX, Vector3.Cross(rowY, rowZ));
            if (MathF.Abs(determinant) < 1e-10f) return;
            var turn = new Vector3(Vector3.Dot(rhs, Vector3.Cross(rowY, rowZ)),
                Vector3.Dot(rowX, Vector3.Cross(rhs, rowZ)),
                Vector3.Dot(rowX, Vector3.Cross(rowY, rhs))) / determinant;
            var angle = turn.Length();
            if (angle < 1e-5f) break;
            var rotation = Quaternion.CreateFromAxisAngle(turn / angle, MathF.Min(.20f, angle));
            for (var i = 0; i < 3; i++) axes[i] = Vector3.Transform(axes[i], rotation);

            void Accumulate(Vector3 target, Vector3 n, float expected, float weight)
            {
                var j = Vector3.Cross(n, target);
                var r = Vector3.Dot(n, target) - expected;
                rowX += j * (j.X * weight);
                rowY += j * (j.Y * weight);
                rowZ += j * (j.Z * weight);
                rhs -= j * (r * weight);
            }
        }

        if (axes.Where((n, i) => Vector3.Dot(n, measured[i]) < .77f ||
            MathF.Abs(Vector3.Dot(n, lines[i])) > .026f).Any()) return;
        float xx = 0, xy = 0, yy = 0, bx = 0, by = 0;
        foreach (var line in lines)
        {
            xx += line.X * line.X; xy += line.X * line.Y; yy += line.Y * line.Y;
            bx -= line.X * line.Z; by -= line.Y * line.Z;
        }
        var det = xx * yy - xy * xy;
        if (det < .0001f) return;
        var junctionRay = new Vector3((bx * yy - by * xy) / det, (by * xx - bx * xy) / det, 1);
        if (SKPoint.Distance(Screen(junctionRay), center) > width * .87f) return;
        var centerRay = Ray(center);
        var expectedDepth = faces[0].Offset / Vector3.Dot(faces[0].Normal, centerRay);
        var denominator = Vector3.Dot(axes[0], junctionRay);
        if (MathF.Abs(denominator) < .05f || expectedDepth <= 0) return;
        var depth = expectedDepth * Vector3.Dot(axes[0], centerRay) / denominator;
        if (!(depth > expectedDepth * .62f && depth < expectedDepth * 1.48f)) return;
        var junction = junctionRay * depth;
        for (var i = 0; i < 3; i++) faces[i] = new(axes[i], Vector3.Dot(axes[i], junction));
    }

    // The learned plane boundary limits the area searched in RGB. Inverse
    // depth makes a projected crease a linear constraint on the two planes.
    private Vector3? FindVisibleEdge(Face a, Face b, Vector3 difference, byte[] rgb, SKPoint center, float width, bool requireNormalJump = false)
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
                if (requireNormalJump)
                {
                    var measuredJump = Normal(Index(left)) - Normal(Index(right));
                    var planeJump = a.Normal - b.Normal;
                    if (Math.Abs(Vector3.Dot(measuredJump, planeJump)) < .35f * planeJump.LengthSquared()) continue;
                }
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
        // Measure the normal transition across the registered crease. A coloured
        // stripe on a broad normal ramp may be very sharp in RGB alone.
        var profiles = 0;
        var sharp = 0;
        foreach (var sample in candidates)
        {
            if (Math.Abs(sample.O - offset - skew * sample.T) > 2) continue;
            var p = centerOnLine + new SKPoint(tangent.X * sample.T, tangent.Y * sample.T) + new SKPoint(normal.X * (offset + skew * sample.T), normal.Y * (offset + skew * sample.T));
            int At(float d) => Index(p + new SKPoint(normal.X * d, normal.Y * d));
            var left = At(-14);
            var right = At(14);
            if (left < 0 || right < 0) continue;
            var nl = Normal(left);
            var nr = Normal(right);
            var jump = nr - nl;
            if (jump.LengthSquared() < .35f || Math.Abs(Vector3.Dot(Normalize(jump), Normalize(a.Normal - b.Normal))) < .8f) continue;
            var horizontalDelta = Ray(p + new SKPoint(14 * normal.X, 14 * normal.Y)) * map.Depth[right]
                - Ray(p - new SKPoint(14 * normal.X, 14 * normal.Y)) * map.Depth[left];
            profiles++;
            if (Vector3.Dot(horizontalDelta, jump) <= 0) continue;
            for (var shift = -3; shift <= 3; shift++)
            {
                var lo = Normal(At(shift - 3));
                var hi = Normal(At(shift + 3));
                var inner = Vector3.Distance(nl, lo) + Vector3.Distance(nr, hi);
                if (Vector3.Dot(hi - lo, jump) < .70f * jump.LengthSquared() ||
                    Vector3.Distance(hi, lo) / 6 < 3.5f * inner / 22) continue;
                sharp++;
                break;
            }
        }
        if (sharp < 4 || sharp < profiles * .45f) return null;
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
