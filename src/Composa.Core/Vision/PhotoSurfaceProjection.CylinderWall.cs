using System.Numerics;
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    private sealed class WallCache
    {
        public SKPoint? LastSeed;
        public AxialReceiver? Receiver;
    }

    private static readonly ConditionalWeakTable<MoGeMap, ConditionalWeakTable<byte[], WallCache>> Walls = new();

    private RoundSurface? CylindricalWall(SKPoint seed, Vector3 origin, Vector3 normal, byte[] rgb)
    {
        var cache = Walls.GetOrCreateValue(map).GetOrCreateValue(rgb);
        lock (cache)
        {
            if (cache.Receiver?.At(seed, map, origin, normal) is { } known) return known;
            if (cache.LastSeed == seed) return null;
            cache.LastSeed = seed;
            var receiver = FitCylinderWall(seed, origin.Z, rgb);
            if (receiver?.At(seed, map, origin, normal) is not { } fit) return null;
            cache.Receiver = receiver;
            return fit;
        }
    }

    private readonly record struct WallRow(float T, float Left, float Right)
    {
        public float Radius => (Right - Left) * .5f;
        public float Middle => (Left + Right) * .5f;
    }

    private readonly record struct WallLine(float Slope, float Intercept)
    {
        public float At(float t) => Intercept + Slope * t;
    }

    // A straight cylindrical wall may have a narrower lid and rounded shoulders.
    // Its two generators determine tangent planes. A circular rim supplies the
    // missing camera constraint independently of the label or its placement.
    private AxialReceiver? FitCylinderWall(SKPoint seed, float depth, byte[] rgb)
    {
        var shortSide = Math.Min(map.Width, map.Height);
        var stride = Math.Max(2, shortSide / 100);
        var radius = shortSide / 4;
        var normals = new List<Vector3>();
        for (var y = Math.Max(0, (int)seed.Y - radius); y < Math.Min(map.Height, seed.Y + radius); y += stride)
            for (var x = Math.Max(0, (int)seed.X - radius); x < Math.Min(map.Width, seed.X + radius); x += stride)
            {
                var i = y * map.Width + x;
                if (Math.Abs(map.Depth[i] - depth) < depth * .17f && Normal(i).LengthSquared() > .8f)
                    normals.Add(Normal(i));
            }
        if (normals.Count < 32) return null;
        var mean = normals.Aggregate(Vector3.Zero, (a, n) => a + n) / normals.Count;
        if (1 - mean.LengthSquared() < .035f) return null;
        var axis = LeastVarianceAxis(normals, mean);
        if (axis.Y < 0) axis = -axis;
        if (axis.LengthSquared() < .9f || Math.Abs(axis.Z) > .72f ||
            Math.Abs(Vector3.Dot(axis, mean)) > .22f ||
            normals.Average(n => MathF.Pow(Vector3.Dot(n - mean, axis), 2)) > .005f) return null;

        var down = Vector2.Normalize(new(axis.X, axis.Y));
        var across = new Vector2(down.Y, -down.X);
        var midpoint = new Vector2(map.Width / 2f, map.Height / 2f);
        var seedOffset = new Vector2(seed.X, seed.Y) - midpoint;
        var seedS = Vector2.Dot(across, seedOffset);
        var seedT = Vector2.Dot(down, seedOffset);
        var rows = new List<WallRow>();
        var reach = Math.Max(map.Width, map.Height);
        for (var t = -reach; t <= reach; t += stride)
        {
            if (!OnObject(seedS, t)) continue;
            var left = seedS;
            var right = seedS;
            while (OnObject(left - 1, t) && ConvexStep(left, t, -1)) left--;
            while (OnObject(right + 1, t) && ConvexStep(right, t, 1)) right++;
            if (right - left < Math.Max(16, shortSide * .075f) || Index(left - 1, t) < 0 || Index(right + 1, t) < 0) continue;
            rows.Add(new(t, left - .5f, right + .5f));
        }
        if (rows.Count < 12) return null;
        var seedRow = rows.MinBy(r => Math.Abs(r.T - seedT));
        var near = rows.Where(r => Math.Abs(r.T - seedT) < seedRow.Radius &&
                                   Math.Abs(r.Radius - seedRow.Radius) < seedRow.Radius * .12f).ToArray();
        if (near.Length < 10) return null;
        var leftLine = RobustLine(near, true);
        var rightLine = RobustLine(near, false);
        var tolerance = Math.Max(2, seedRow.Radius * .025f);
        bool Agrees(WallRow row) => Math.Abs(row.Left - leftLine.At(row.T)) <= tolerance &&
                                    Math.Abs(row.Right - rightLine.At(row.T)) <= tolerance;
        var straight = rows.Where(Agrees).ToArray();
        if (straight.Length < 12 || straight.Length * stride < seedRow.Radius * 1.35f ||
            straight[^1].T - straight[0].T > straight.Length * stride * 1.22f) return null;
        leftLine = RobustLine(straight, true);
        rightLine = RobustLine(straight, false);
        var t0 = straight[0].T;
        var t1 = straight[^1].T;
        if (seedT < t0 || seedT > t1 || Math.Abs(rightLine.Slope - leftLine.Slope) > .15f) return null;

        // Rectify the sampling frame using the two measured generators. Restrict
        // the ellipse search to an end beyond the straight part of the receiver.
        var wallSlope = (leftLine.Slope + rightLine.Slope) / 2;
        var wallDown = Vector2.Normalize(down + wallSlope * across);
        var wallRight = new Vector2(wallDown.Y, -wallDown.X);
        var offsets = new (float X, float Y)[32];
        for (var i = 0; i < offsets.Length; i++)
        {
            var a = (i + .5f) * MathF.PI / offsets.Length;
            offsets[i] = (MathF.Cos(a), MathF.Sin(a));
        }
        var upper = FindRim(-1);
        var lower = FindRim(1);
        var rim = upper.Score >= lower.Score ? upper : lower;

        var sensor = Math.Max(map.Width, map.Height);
        var nearF = sensor * .45f;
        var farF = sensor * 16f;
        float focal;
        var nearError = RimError(nearF);
        if (rim.Score > 0 && Math.Sign(nearError) != Math.Sign(RimError(farF)))
        {
            for (var i = 0; i < 28; i++)
            {
                var f = MathF.Sqrt(nearF * farF);
                if (Math.Sign(RimError(f)) == Math.Sign(nearError)) nearF = f; else farF = f;
            }
            focal = (nearF + farF) * .5f;
        }
        else
        {
            // With a cropped end, separated printed bands supply circular
            // sections of the same wall. Require consensus and normal support.
            var chosen = BodyFocal(nearF, farF);
            if (chosen == null) return null;
            focal = chosen.Value;
        }
        var (leftPlane, rightPlane, direction) = Tangents(focal);
        if (Math.Abs(Vector3.Dot(direction, axis)) < .93f) return null;
        var midT = (t0 + t1) * .5f;
        var bisector = leftPlane + rightPlane;
        var cross3 = new Vector3(across, 0);
        var down3 = new Vector3(down, 0);
        var midS = -(Vector3.Dot(bisector, down3) * midT + bisector.Z * focal) / Vector3.Dot(bisector, cross3);
        var center = new Vector3((midS * across + midT * down) / focal, 1);
        var wallRadius = Math.Abs(Vector3.Dot(center, leftPlane));
        var unit = new AxialReceiver(center, direction, wallRadius, 0, focal, float.MaxValue);
        var scales = new List<float>();
        var rises = new List<float>();
        var tested = 0;
        foreach (var row in straight)
        {
            for (var j = -3; j <= 3; j++)
            {
                var s = row.Middle + row.Radius * j / 4;
                var i = Index(s, row.T);
                if (i < 0 || map.Depth[i] <= 0) continue;
                var ray = new Vector3((across * s + down * row.T) / focal, 1);
                if (unit.Intersect(ray) is not { } hit) continue;
                tested++;
                if (Vector3.Dot(hit.Normal, Normal(i)) < .9f) continue;
                scales.Add(map.Depth[i] / hit.Hit.Z);
                rises.Add(Vector3.Dot(hit.Hit - center, direction));
            }
        }
        if (scales.Count < 32 || scales.Count < tested * .80f) return null;
        scales.Sort();
        var scale = scales[scales.Count / 2];
        if (scales[scales.Count * 9 / 10] - scales[scales.Count / 10] > .12f * scale) return null;
        // One silhouette edge may disappear against a surface at similar depth.
        // Continue the wall through those rows only while interior samples still
        // agree with the calibrated cylinder. Stop at the shoulder or foot.
        foreach (var end in new[] { -1, 1 })
        {
            var start = end < 0 ? t0 : t1;
            for (var distance = stride; distance <= seedRow.Radius; distance += stride)
            {
                var t = start + end * distance;
                var middle = (leftLine.At(t) + rightLine.At(t)) * .5f;
                var section = new List<float>(7);
                for (var j = -3; j <= 3; j++)
                {
                    var s = middle + j * seedRow.Radius / 4;
                    var i = Index(s, t);
                    if (i < 0) continue;
                    var ray = new Vector3((across * s + down * t) / focal, 1);
                    if (unit.Intersect(ray) is not { } hit ||
                        Math.Abs(map.Depth[i] - hit.Hit.Z * scale) > depth * .06f ||
                        Vector3.Dot(hit.Normal, Normal(i)) < .94f ||
                        Math.Abs(Vector3.Dot(direction, Normal(i))) > .18f) continue;
                    section.Add(Vector3.Dot(hit.Hit - center, direction));
                }
                if (section.Count < 6) break;
                section.Sort();
                rises.Add(section[section.Count / 2]);
            }
        }
        var low = rises.Min();
        var high = rises.Max();
        return unit with
        {
            Center = (center + direction * ((low + high) / 2)) * scale,
            HalfHeight = (high - low) * scale / 2,
            Radius = wallRadius * scale
        };

        int Index(float s, float t)
        {
            var p = midpoint + across * s + down * t;
            return p.X >= 0 && p.X < map.Width && p.Y >= 0 && p.Y < map.Height ? (int)p.Y * map.Width + (int)p.X : -1;
        }

        bool ConvexStep(float s, float t, int direction)
        {
            var i = Index(s, t);
            var j = Index(s + direction, t);
            if (i < 0 || j < 0) return false;
            var n = Normal(i);
            var next = Normal(j);
            var facing = direction * (across.X * n.X + across.Y * n.Y);
            var after = direction * (across.X * next.X + across.Y * next.Y);
            return facing < .30f || after >= facing - .12f;
        }

        bool OnObject(float s, float t)
        {
            var i = Index(s, t);
            return i >= 0 && map.Depth[i] > depth * .68f && map.Depth[i] < depth * 1.38f;
        }

        (Vector3 Left, Vector3 Right, Vector3 Axis) Tangents(float f)
        {
            Vector3 Plane(WallLine l) => Vector3.Normalize(new Vector3(across - l.Slope * down, -l.Intercept / f));
            var a = Plane(leftLine);
            var b = Plane(rightLine);
            var d = Vector3.Normalize(Vector3.Cross(a, b));
            if (Vector3.Dot(d, new Vector3(down, 0)) < 0) d = -d;
            return (a, b, d);
        }

        float? BodyFocal(float lo, float hi)
        {
            float bestScore = 0, bestF = 0;
            for (var i = 0; i <= 40; i++)
            {
                var f = lo * MathF.Pow(hi / lo, i / 40f);
                var direction = Tangents(f).Axis;
                if (Vector3.Dot(direction, axis) < .96f) continue;
                var bands = new List<(float T, float Score)>();
                for (var t = t0; t <= t1; t += Math.Max(1, stride / 2))
                {
                    var s = (leftLine.At(t) + rightLine.At(t)) * .5f;
                    var r = (rightLine.At(t) - leftLine.At(t)) * .5f;
                    var p = midpoint + across * s + down * t;
                    var ray = new Vector3((p - midpoint) / f, 1);
                    var ay = Vector3.Dot(direction, new Vector3(wallDown, 0));
                    var ratio = Vector3.Dot(direction, ray) / MathF.Sqrt(1 + MathF.Pow(ay * r / f, 2));
                    var score = ScoreArc(p, r, r * ratio);
                    if (score > 10) bands.Add((t, score));
                }
                if (bands.Count < 2) continue;
                var peak = bands.MaxBy(b => b.Score);
                var other = bands.Where(b => Math.Abs(b.T - peak.T) > seedRow.Radius * .25f).Select(b => b.Score).DefaultIfEmpty().Max();
                var consensus = MathF.Sqrt(peak.Score * other) * MathF.Pow(Math.Max(0, Vector3.Dot(direction, axis)), 8);
                if (consensus <= bestScore) continue;
                bestScore = consensus;
                bestF = f;
            }
            return bestScore > 12 ? bestF : null;
        }

        float RimError(float f)
        {
            var d = Tangents(f).Axis;
            var ray = new Vector3((rim.Pixel - midpoint) / f, 1);
            var ay = Vector3.Dot(d, new Vector3(wallDown, 0));
            return Vector3.Dot(d, ray) / MathF.Sqrt(1 + MathF.Pow(ay * rim.Major / f, 2)) - rim.Ratio;
        }

        (float Score, Vector2 Pixel, float Major, float Ratio) FindRim(int end)
        {
            (float Score, Vector2 Pixel, float Major, float Ratio) best = default;
            foreach (var row in rows)
            {
                var distance = end < 0 ? t0 - row.T : row.T - t1;
                if (distance <= 0 || distance > seedRow.Radius * 1.25f ||
                    row.Radius < .60f * seedRow.Radius || row.Radius > 1.05f * seedRow.Radius) continue;
                var bodyCenter = (leftLine.At(row.T) + rightLine.At(row.T)) * .5f;
                if (Math.Abs(row.Middle - bodyCenter) > .09f * row.Radius) continue;
                var basePoint = midpoint + row.Middle * across + row.T * down;
                for (var shift = -stride / 2; shift <= stride / 2; shift++)
                    for (var r = .94f * row.Radius; r <= row.Radius * 1.03f; r += Math.Max(1f, row.Radius * .02f))
                        for (var height = 3f; height < .78f * r; height += 1)
                        {
                            var p = basePoint + shift * wallDown;
                            var upperScore = ScoreArc(p, r, -height);
                            if (upperScore < 5) continue;
                            var lowerScore = ScoreArc(p, r, height);
                            var score = MathF.Sqrt(upperScore * lowerScore);
                            if (lowerScore >= 5 && score > best.Score)
                                best = (score, p, r, -end * height / r);
                        }
            }
            return best;

        }

        float ScoreArc(Vector2 p, float a, float b)
        {
            float left = 0, right = 0;
            int positive = 0, negative = 0;
            for (var i = 0; i < offsets.Length; i++)
            {
                var q = p + a * offsets[i].X * wallRight + b * offsets[i].Y * wallDown;
                var gradient = Luma(q + wallDown) - Luma(q - wallDown);
                if (!float.IsFinite(gradient)) return 0;
                if (gradient > 5) positive++;
                if (gradient < -5) negative++;
                if (i < offsets.Length / 2) right += Math.Min(40, Math.Abs(gradient));
                else left += Math.Min(40, Math.Abs(gradient));
            }
            return Math.Min(left, right) * 2 / offsets.Length * Math.Max(positive, negative) / offsets.Length;
        }

        float Luma(Vector2 p)
        {
            if (p.X < 0 || p.X >= map.Width || p.Y < 0 || p.Y >= map.Height) return float.NaN;
            var i = 8 + (int)p.Y * map.Width + (int)p.X;
            var area = map.Width * map.Height;
            return .213f * rgb[i] + .715f * rgb[i + area] + .072f * rgb[i + 2 * area];
        }
    }

    private static WallLine RobustLine(WallRow[] rows, bool left)
    {
        var slopes = new List<float>();
        // Widely separated samples keep pixel quantization out of the vanishing point.
        var step = Math.Max(1, rows.Length / 36);
        for (var i = 0; i < rows.Length / 2; i += step)
            for (var j = i + rows.Length / 2; j < rows.Length; j += step)
            {
                var dx = left ? rows[j].Left - rows[i].Left : rows[j].Right - rows[i].Right;
                slopes.Add(dx / (rows[j].T - rows[i].T));
            }
        slopes.Sort();
        var slope = slopes[slopes.Count / 2];
        var intercepts = rows.Select(r => (left ? r.Left : r.Right) - slope * r.T).Order().ToArray();
        return new(slope, intercepts[intercepts.Length / 2]);
    }
}
