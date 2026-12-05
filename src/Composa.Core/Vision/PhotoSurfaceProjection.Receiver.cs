using System.Numerics;
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Composa.Vision;

internal sealed partial class PhotoSurfaceProjection
{
    // Fit the receiver in camera space before asking where the artwork lands.
    // Units are arbitrary until tied to the observed depth. Neither artwork size
    // nor the clicked point enters the silhouette fit.
    internal sealed record AxialReceiver(Vector3 Center, Vector3 Axis, float Radius, float Slope, float Focal, float HalfHeight, bool Calibrated = true)
    {
        internal (Vector3 Hit, Vector3 Normal, float Radius)? Intersect(Vector3 ray)
        {
            var along = Vector3.Dot(ray, Axis);
            var across = ray - along * Axis;
            var offset = Center - Vector3.Dot(Center, Axis) * Axis;
            var r = Radius - Slope * Vector3.Dot(Center, Axis);
            var k = Slope * along;
            var a = across.LengthSquared() - k * k;
            var b = Vector3.Dot(across, offset) + k * r;
            var discriminant = b * b - a * (offset.LengthSquared() - r * r);
            if (a <= 0 || discriminant <= 0) return null;
            var z = (b - MathF.Sqrt(discriminant)) / a;
            if (z <= 0) return null;
            var hit = ray * z;
            var ring = hit - Center;
            var rise = Vector3.Dot(ring, Axis);
            var radius = Radius + rise * Slope;
            if (Math.Abs(rise) > HalfHeight || radius <= 0) return null;
            return (hit, Normalize(Normalize(ring - rise * Axis) - Slope * Axis), radius);
        }

        internal RoundSurface? At(SKPoint point, MoGeMap map, Vector3 measured, Vector3 normal, float normalAgreement = .88f)
        {
            var ray = new Vector3((point.X - map.Width * .5f) / Focal, (point.Y - map.Height * .5f) / Focal, 1);
            if (Intersect(ray) is not { } sample || Vector3.Dot(sample.Normal, normal) < normalAgreement ||
                MathF.Abs(sample.Hit.Z - measured.Z) > measured.Z * .09f) return null;
            return new(false, Axis, sample.Normal, sample.Radius, Slope, sample.Hit, this);
        }
    }

    private sealed class ReceiverCache
    {
        public bool[] Component = [];
        public AxialReceiver? Surface;
    }

    private static readonly ConditionalWeakTable<MoGeMap, ConditionalWeakTable<byte[], ReceiverCache>> Receivers = new();

    private AxialReceiver? ReceiverFromOutline(SKPoint seed, byte[] rgb)
    {
        var cache = Receivers.GetOrCreateValue(map).GetOrCreateValue(rgb);
        var start = (int)seed.Y * map.Width + (int)seed.X;
        lock (cache)
        {
            if (cache.Component.Length > start && cache.Component[start]) return cache.Surface;
            var region = new bool[map.Width * map.Height];
            cache.Component = region;
            cache.Surface = null;
            var queue = new Queue<int>();
            region[start] = true;
            queue.Enqueue(start);
            var boundary = new List<Vector2>();
            var normals = new List<Vector3>();
            var sum = Vector3.Zero;
            while (queue.TryDequeue(out var i))
            {
                var x = i % map.Width;
                var y = i / map.Width;
                if (x == 0 || y == 0 || x + 1 == map.Width || y + 1 == map.Height) return null;
                var edge = false;
                Visit(i - 1);
                Visit(i + 1);
                Visit(i - map.Width);
                Visit(i + map.Width);
                if (edge) boundary.Add(new(x + .5f - map.Width * .5f, y + .5f - map.Height * .5f));
                if (x % 6 == 0 && y % 6 == 0 && map.Depth[i] > 0 && Normal(i).LengthSquared() > .7f)
                {
                    var n = Normalize(Normal(i));
                    normals.Add(n);
                    sum += n;
                }
                void Visit(int j)
                {
                    if (region[j]) return;
                    // A depth discontinuity can close a low-contrast RGB contour.
                    var near = Math.Min(map.Depth[i], map.Depth[j]);
                    var nx = j % map.Width - x;
                    var ny = j / map.Width - y;
                    var oldNormal = Normal(i);
                    var newNormal = Normal(j);
                    var outward = oldNormal.X * nx + oldNormal.Y * ny;
                    var next = newNormal.X * nx + newNormal.Y * ny;
                    if (outward > .35f && next < outward - .12f || !(near > 0) || Math.Abs(map.Depth[i] - map.Depth[j]) > .06f * near)
                    {
                        edge = true;
                        return;
                    }
                    for (var c = 0; c < 3; c++)
                    {
                        var channel = 8 + c * region.Length;
                        if (Math.Abs(rgb[channel + i] - rgb[channel + j]) > 32)
                        {
                            edge = true;
                            return;
                        }
                    }
                    region[j] = true;
                    queue.Enqueue(j);
                }
            }
            if (boundary.Count < 48 || boundary.Count > 8 * (map.Width + map.Height) || normals.Count < 32) return null;
            var axis = LeastVarianceAxis(normals, sum / normals.Count);
            if (axis.Y < 0) axis = -axis;
            if (axis.LengthSquared() < .9f || Math.Abs(axis.Z) > .85f) return null;
            cache.Surface = CalibrateReceiver(boundary, region, axis);
            return cache.Surface;
        }
    }

    private AxialReceiver? CalibrateReceiver(List<Vector2> boundary, bool[] region, Vector3 axis)
    {
        const int directions = 96;
        var polygon = ConvexHull(boundary);
        var outward = new Vector2[directions];
        var extent = new double[directions];
        for (var i = 0; i < directions; i++)
        {
            var angle = i * 2 * MathF.PI / directions;
            outward[i] = new(MathF.Cos(angle), MathF.Sin(angle));
            extent[i] = polygon.Max(p => Vector2.Dot(p, outward[i]));
        }
        if (polygon.Count < 3) return null;
        var diameter = Math.Max(extent[0] + extent[48], extent[24] + extent[72]);
        if (diameter < 32) return null;
        // Reject open, concave or textured regions whose measured edges do not
        // follow the convex envelope of a truncated cone.
        var stray = 0;
        foreach (var p in boundary)
        {
            var gap = float.PositiveInfinity;
            for (var i = 0; i < polygon.Count; i++)
            {
                var a = polygon[i];
                var side = polygon[(i + 1) % polygon.Count] - a;
                var relative = p - a;
                gap = Math.Min(gap, (side.X * relative.Y - side.Y * relative.X) / side.Length());
            }
            if (gap > 2 && ++stray > boundary.Count * .08) return null;
        }

        var sensor = Math.Max(map.Width, map.Height);
        // Take the depth-camera focal as initialization. The normalized centre depth
        // fixes the single-view scale ambiguity until depth is sampled.
        var across = Vector2.Normalize(new(axis.Y, -axis.X));
        var along = new Vector2(-across.Y, across.X);
        double HalfSpan(Vector2 d) =>
            (boundary.Max(p => Vector2.Dot(p, d)) - boundary.Min(p => Vector2.Dot(p, d))) * .5 / map.Focal;
        // Centre X/Y, axis roll/pitch, half-height, mid-radius, taper, normalized focal.
        double[] pose = [(extent[0]-extent[48])*.5/map.Focal, (extent[24]-extent[72])*.5/map.Focal,
            Math.Atan2(axis.X,axis.Y), Math.Asin(axis.Z), HalfSpan(along), HalfSpan(across), 0, map.Focal/sensor];
        var predicted = new double[directions];
        if (!Supports(pose, predicted)) return null;
        // Alternating directions are reserved for validation.
        double Loss(double[] values)
        {
            double sum = 0;
            for (var i = 0; i < directions; i += 2) sum += Math.Pow(values[i] - extent[i], 2);
            return sum;
        }
        var loss = Loss(predicted);
        var damping = .001;
        const int count = 8; // number of free pose and camera parameters
        var jacobian = new double[count, directions];
        var trial = new double[directions];
        for (var iteration = 0; iteration < 75; iteration++)
        {
            var system = NormalEquations(damping);
            if (system == null) return null;
            if (!Solve(system)) return null;
            var candidate = new double[count];
            for (var j = 0; j < count; j++) candidate[j] = pose[j] + system[j, count];
            var next = Supports(candidate, trial) ? Loss(trial) : double.PositiveInfinity;
            if (next >= loss)
            {
                damping *= 8;
                if (damping > 1e7) break;
                continue;
            }
            pose = candidate;
            Array.Copy(trial, predicted, directions);
            if (loss - next < 1e-7) break;
            loss = next;
            damping = Math.Max(1e-9, damping * .35);
        }
        var errors = Enumerable.Range(0, directions).Where(i => i % 2 == 1).Select(i => Math.Abs(predicted[i] - extent[i])).Order().ToArray();
        if (errors[(int)(errors.Length * .95)] > Math.Max(.8, diameter * .003)) return null;

        // A nearly rectangular silhouette can admit many focal lengths. Estimate
        // focal uncertainty after marginalizing over the pose and shape.
        var information = NormalEquations(0);
        if (information == null) return null;
        for (var j = 0; j < count; j++) information[j, count] = j == 7 ? 1 : 0;
        if (!Solve(information) || !(information[7, count] > 0)) return null;
        var edgeNoise = Math.Max(.5, Math.Sqrt(Loss(predicted) / (directions / 2 - count)));
        if (edgeNoise * Math.Sqrt(information[7, count]) > .15 * pose[7]) return null;

        var fittedAxis = new Vector3((float)(Math.Sin(pose[2]) * Math.Cos(pose[3])),
            (float)(Math.Cos(pose[2]) * Math.Cos(pose[3])), (float)Math.Sin(pose[3]));
        var surface = new AxialReceiver(new((float)pose[0], (float)pose[1], 1), fittedAxis,
            (float)pose[5], (float)pose[6], (float)pose[7] * sensor, (float)pose[4]);
        var scales = new List<float>();
        var total = 0;
        for (var y = 3; y < map.Height; y += 7)
            for (var x = 3; x < map.Width; x += 7)
            {
                var i = y * map.Width + x;
                if (!region[i] || map.Depth[i] <= 0) continue;
                total++;
                var ray = new Vector3((x + .5f - map.Width * .5f) / surface.Focal, (y + .5f - map.Height * .5f) / surface.Focal, 1);
                if (surface.Intersect(ray) is { } hit && Vector3.Dot(hit.Normal, Normal(i)) > .90f)
                    scales.Add(map.Depth[i] / hit.Hit.Z);
            }
        if (scales.Count < Math.Max(16, total * .78)) return null;
        scales.Sort();
        var scale = scales[scales.Count / 2];
        if (scales[(int)(scales.Count * .90)] - scales[scales.Count / 10] > scale * .12f) return null;
        return surface with { Center = surface.Center * scale, Radius = surface.Radius * scale, HalfHeight = surface.HalfHeight * scale };

        double[,]? NormalEquations(double damping)
        {
            for (var j = 0; j < count; j++)
            {
                const double step = 1e-5;
                var old = pose[j];
                pose[j] = old + step;
                var valid = Supports(pose, trial);
                pose[j] = old;
                if (!valid) return null;
                for (var i = 0; i < directions; i += 2) jacobian[j, i] = (trial[i] - predicted[i]) / step;
            }
            var system = new double[count, count + 1];
            for (var j = 0; j < count; j++)
            {
                for (var i = 0; i < directions; i += 2)
                {
                    system[j, count] += jacobian[j, i] * (extent[i] - predicted[i]);
                    for (var k = 0; k < count; k++) system[j, k] += jacobian[j, i] * jacobian[k, i];
                }
                system[j, j] *= 1 + damping;
            }
            return system;
        }

        bool Supports(double[] p, double[] values)
        {
            var f = p[7] * sensor;
            if (!(f > sensor * .20 && f < sensor * 6 && p[4] > .005 && p[5] > .005 && Math.Abs(p[3]) < 1.45 &&
                Math.Abs(p[6]) < 1.5)) return false;
            var ax = Math.Sin(p[2]) * Math.Cos(p[3]);
            var ay = Math.Cos(p[2]) * Math.Cos(p[3]);
            var az = Math.Sin(p[3]);
            for (var end = -1; end <= 1; end += 2)
            {
                var rise = end * p[4];
                var r = p[5] + rise * p[6];
                var z = 1 + az * rise;
                if (r <= 0 || z <= r) return false;
                var rr = r * r;
                var den = z * z - rr * (1 - az * az);
                for (var i = 0; i < directions; i++)
                {
                    // Extremum of projected dot(direction, point) around a circle.
                    var d = outward[i];
                    var a = (p[0] + ax * rise) * d.X + (p[1] + ay * rise) * d.Y;
                    var t = ax * d.X + ay * d.Y;
                    var b = a * z + rr * t * az;
                    var c = a * a - rr * (1 - t * t);
                    var support = f * (b + Math.Sqrt(Math.Max(0, b * b - den * c))) / den;
                    values[i] = end < 0 ? support : Math.Max(values[i], support);
                }
            }
            return true;
        }
    }

    private static List<Vector2> ConvexHull(List<Vector2> points)
    {
        var sorted = points.OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        var hull = new List<Vector2>();
        foreach (var point in sorted) Add(point, 0);
        var lower = hull.Count - 1;
        for (var i = sorted.Length - 2; i >= 0; i--) Add(sorted[i], lower);
        hull.RemoveAt(hull.Count - 1);
        return hull;

        void Add(Vector2 point, int start)
        {
            while (hull.Count >= start + 2)
            {
                var a = hull[^1] - hull[^2];
                var b = point - hull[^1];
                if (a.X * b.Y > a.Y * b.X) break;
                hull.RemoveAt(hull.Count - 1);
            }
            hull.Add(point);
        }
    }

    private static bool Solve(double[,] augmented)
    {
        var n = augmented.GetLength(0);
        for (var j = 0; j < n; j++)
        {
            var pivot = j;
            for (var i = j + 1; i < n; i++)
                if (Math.Abs(augmented[i, j]) > Math.Abs(augmented[pivot, j])) pivot = i;
            if (Math.Abs(augmented[pivot, j]) < 1e-12) return false;
            for (var k = j; k <= n; k++) (augmented[j, k], augmented[pivot, k]) = (augmented[pivot, k], augmented[j, k]);
            var divisor = augmented[j, j];
            for (var k = j; k <= n; k++) augmented[j, k] /= divisor;
            for (var i = 0; i < n; i++)
            {
                if (i == j) continue;
                var factor = augmented[i, j];
                for (var k = j; k <= n; k++) augmented[i, k] -= factor * augmented[j, k];
            }
        }
        return true;
    }
}
