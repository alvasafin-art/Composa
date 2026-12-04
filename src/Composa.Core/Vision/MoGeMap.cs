using System.Numerics;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>MoGe camera-space maps on the analysis grid. Nonpositive depth is treated as missing.</summary>
public sealed class MoGeMap(int width, int height, float focal, float[] depth, float[] normal)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public float Focal { get; } = focal;
    internal string ModelSha256 { get; set; } = MoGeDepth.LegacyModelSha256;
    public string SourceSha256 { get; internal set; } = "";
    internal byte[]? SourceWitness { get; set; }
    internal float[] Depth { get; } = depth;
    internal float[] Normal { get; } = normal;
    internal float[]? Validity { get; init; }

    internal static MoGeMap Calibrate(int width, int height, float[] affine, float[] normal, float[] confidence, float scale,
        CancellationToken cancellation)
    {
        if (affine.Length != width * height * 3 || normal.Length != affine.Length || confidence.Length != width * height ||
            !float.IsFinite(scale) || scale <= 0)
            throw new InvalidDataException("The model returned invalid camera maps.");
        var diagonal = Math.Sqrt((double)width * width + (double)height * height);
        var samples = new List<(double U, double V, float X, float Y, float Z, float Confidence)>();
        for (var row = 0; row < 64; row++)
        for (var col = 0; col < 64; col++)
        {
            var x = col * width / 64;
            var y = row * height / 64;
            var i = y * width + x;
            if (!(confidence[i] > .5f && float.IsFinite(confidence[i])) ||
                !float.IsFinite(affine[i * 3]) || !float.IsFinite(affine[i * 3 + 1]) || !float.IsFinite(affine[i * 3 + 2])) continue;
            samples.Add(((2 * x + 1 - width) / diagonal, (2 * y + 1 - height) / diagonal,
                affine[i * 3], affine[i * 3 + 1], affine[i * 3 + 2], Math.Min(confidence[i], 1)));
        }
        if (samples.Count < 64) throw new InvalidDataException("The photograph did not yield enough valid depth.");
        var depths = samples.Select(sample => sample.Z).Order().ToArray();
        var min = depths[0];
        var max = depths[^1];
        var front = depths[depths.Length / 10];
        var range = Math.Max(1e-5, (double)depths[depths.Length * 9 / 10] - front);
        // Fix weights before searching so shift cannot improve its loss by reweighting the observations.
        var weighted = samples.Select(sample =>
        {
            var relative = Math.Clamp((sample.Z - front) / range, 0, 1);
            var radial = sample.U * sample.U + sample.V * sample.V;
            var weight = sample.Confidence * sample.Confidence / ((1 + 4 * relative * relative) * (1 + 2 * radial));
            return (sample.U, sample.V, sample.X, sample.Y, sample.Z, Weight: weight);
        }).ToArray();
        double hi = Math.Max(2, Math.Abs(max) + Math.Abs(min)) * 3;
        (double Loss, double Focal) Objective(double shift)
        {
            double xyUv = 0, xy2 = 0, uv2 = 0;
            foreach (var (u, v, x, y, z, weight) in weighted)
            {
                var dz = z + shift;
                if (dz < 1e-5) return (double.PositiveInfinity, 0);
                var px = x / dz;
                var py = y / dz;
                xyUv += weight * (px * u + py * v);
                xy2 += weight * (px * px + py * py);
                uv2 += weight * (u * u + v * v);
            }
            return xy2 > 0 ? (uv2 - xyUv * xyUv / xy2, xyUv / xy2) : (double.PositiveInfinity, 0);
        }
        var lo = -min + 1e-5;
        for (var i = 0; i < 38; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var left = lo + (hi - lo) * .382;
            var right = lo + (hi - lo) * .618;
            if (Objective(left).Loss < Objective(right).Loss) hi = right;
            else lo = left;
        }
        var shift = (lo + hi) * .5;
        var focal = (float)(Objective(shift).Focal * diagonal * .5);
        if (!float.IsFinite(focal) || focal < 1) throw new InvalidDataException("The model could not calibrate this photograph.");
        var depth = new float[width * height];
        for (var i = 0; i < depth.Length; i++)
        {
            var value = (affine[i * 3 + 2] + (float)shift) * scale;
            if (confidence[i] > .5f && float.IsFinite(value) && value > 0) depth[i] = value;
        }
        return new(width, height, focal, depth, normal) { Validity = confidence };
    }

    private Vector3 Ray(float x, float y) => new((x - Width * .5f) / Focal, (y - Height * .5f) / Focal, 1);
    private Vector3 Point(int i) => Ray(i % Width + .5f, i / Width + .5f) * Depth[i];
    private SKPoint Project(Vector3 point) => new(point.X * Focal / point.Z + Width * .5f, point.Y * Focal / point.Z + Height * .5f);
    private Vector3 N(int i) => new(Normal[i * 3], Normal[i * 3 + 1], Normal[i * 3 + 2]);

    /// <summary>Grow a connected plane from the clicked point, then project a robust inner rectangle back into the photo.</summary>
    public SKPoint[]? Suggest(SKPoint normalized) => Suggest(normalized, CancellationToken.None);

    public SKPoint[]? Suggest(SKPoint normalized, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!float.IsFinite(normalized.X) || !float.IsFinite(normalized.Y) ||
            normalized.X is < 0 or >= 1 || normalized.Y is < 0 or >= 1) return null;
        var seedX = (int)(normalized.X * Width);
        var seedY = (int)(normalized.Y * Height);
        if (seedX < 0 || seedY < 0 || seedX >= Width || seedY >= Height) return null;
        var seed = seedY * Width + seedX;
        var reference = Depth[seed];
        if (!(reference > 0 && float.IsFinite(reference))) return null;
        var radius = Math.Max(3, Math.Min(Width, Height) / 60);
        var neighborhood = new List<(int Index, Vector3 Normal)>();
        for (var y = Math.Max(0, seedY - radius); y <= Math.Min(Height - 1, seedY + radius); y++)
        for (var x = Math.Max(0, seedX - radius); x <= Math.Min(Width - 1, seedX + radius); x++)
        {
            var i = y * Width + x;
            var n = N(i);
            if (Math.Abs(Depth[i] - reference) <= reference * .025f && n.LengthSquared() is > .25f and < 4)
                neighborhood.Add((i, Vector3.Normalize(n)));
        }
        if (neighborhood.Count < 12) return null;
        var median = new Vector3(Median(n => n.X), Median(n => n.Y), Median(n => n.Z));
        if (median.LengthSquared() < .25f) return null;
        median = Vector3.Normalize(median);
        var origin = Vector3.Zero;
        var direction = Vector3.Zero;
        var mass = 0f;
        foreach (var (i, n) in neighborhood)
        {
            if (Vector3.Dot(n, median) < .95f) continue;
            var dx = (i % Width - seedX) / (float)radius;
            var dy = (i / Width - seedY) / (float)radius;
            var weight = 1 / (1 + dx * dx + dy * dy);
            origin += Point(i) * weight;
            direction += n * weight;
            mass += weight;
        }
        if (mass < 4) return null;
        origin /= mass;
        var faceNormal = Vector3.Normalize(direction);
        // Visit at pixel spacing to resolve narrow depth breaks.
        var seen = new bool[Depth.Length];
        var queue = new Queue<(int X, int Y, Vector3 Normal)>();
        var collected = new List<Vector3>();
        var areaLimit = (int)(Width * Height * .72);
        seen[seed] = true;
        queue.Enqueue((seedX, seedY, faceNormal));
        while (queue.TryDequeue(out var current))
        {
            if ((collected.Count & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            var (x, y, n) = current;
            var z = Depth[y * Width + x];
            var point = Point(y * Width + x);
            collected.Add(point);
            if (collected.Count > areaLimit) return null;
            Visit(x - 1, y); Visit(x + 1, y);
            Visit(x, y - 1); Visit(x, y + 1);

            void Visit(int nx, int ny)
            {
                if ((uint)nx >= (uint)Width || (uint)ny >= (uint)Height) return;
                var i = ny * Width + nx;
                if (seen[i] || !(Depth[i] > 0 && Math.Abs(Depth[i] - z) <= z * .015f)) return;
                var next = N(i);
                if (!(next.LengthSquared() is > .25f and < 4)) return;
                next = Vector3.Normalize(next);
                if (Vector3.Dot(next, n) < .94f || Vector3.Dot(next, faceNormal) < .57f) return;
                // For a smooth arc the chord lies in the mean tangent, even as it
                // moves away from the plane at the click. Measure residual in pixel footprints.
                var chord = Point(i) - point;
                var tangentNormal = Vector3.Normalize(n + next);
                if (Math.Abs(Vector3.Dot(chord, tangentNormal)) > .70f * z / Focal) return;
                seen[i] = true;
                queue.Enqueue((nx, ny, next));
            }
        }
        if (collected.Count < Math.Max(16, Width * Height * .0008)) return null;

        float Median(Func<Vector3, float> axis) => neighborhood.Select(sample => axis(sample.Normal)).Order().ElementAt(neighborhood.Count / 2);

        var horizontal = Vector3.UnitX - faceNormal * Vector3.Dot(faceNormal, Vector3.UnitX);
        if (horizontal.LengthSquared() < .03f) return null;
        horizontal = Vector3.Normalize(horizontal);
        var vertical = Vector3.Normalize(Vector3.Cross(faceNormal, horizontal));
        if (vertical.Y < 0) vertical = -vertical;
        float[] Axis(Vector3 axis) => collected.Select(point => Vector3.Dot(point - origin, axis)).Order().ToArray();
        var (l, r) = Bounds(Axis(horizontal));
        var (t, b) = Bounds(Axis(vertical));
        var quad = new[] { Corner(l, t), Corner(r, t), Corner(r, b), Corner(l, b) };
        return quad.All(p => p.X is >= 0 and <= 1 && p.Y is >= 0 and <= 1) ? quad : null;

        SKPoint Corner(float x, float y)
        {
            var pixel = Project(origin + horizontal * x + vertical * y);
            return new(pixel.X / Width, pixel.Y / Height);
        }
    }

    private static (float Min, float Max) Bounds(float[] sorted)
    {
        var tail = sorted.Length * 4 / 100;
        var span = sorted[^(tail + 1)] - sorted[tail];
        // Keep dense edges and trim at most the outer 4% where support is sparse.
        var window = Math.Max(span * .025f, 1e-6f);
        var support = Math.Max(3, sorted.Length / 100);
        return (Edge(0, 1), Edge(sorted.Length - 1, -1));

        float Edge(int start, int direction)
        {
            var inner = start;
            for (var offset = 0; offset < tail; offset++)
            {
                var i = start + offset * direction;
                while ((uint)inner < (uint)sorted.Length && Math.Abs(sorted[inner] - sorted[i]) <= window)
                    inner += direction;
                if ((inner - i) * direction >= support) return sorted[i];
            }
            return sorted[start + tail * direction];
        }
    }
}

/// <summary>The exact analysis input, plus a small comparison sample for RGB16 project quantization.</summary>
public sealed class MoGeSourceStamp
{
    public string Sha256 { get; }
    internal byte[] Witness { get; }
    internal MoGeSourceStamp(string sha256, byte[] witness) { Sha256 = sha256; Witness = witness; }

    public bool Matches(MoGeMap map)
    {
        if (map.SourceSha256 == Sha256) return true;
        if (map.SourceWitness is not { } previous || previous.Length != Witness.Length) return false;
        var total = 0;
        var different = 0;
        for (var i = 0; i < Witness.Length; i++)
        {
            var delta = Math.Abs(Witness[i] - previous[i]);
            if (delta > 3) return false;
            if (delta > 1) different++;
            total += delta;
        }
        // Default CMPS uses 16-bit PNG, which can move a few final RGB8 samples across a rounding boundary.
        return total <= Witness.Length / 5 && different <= Witness.Length / 200;
    }
}
