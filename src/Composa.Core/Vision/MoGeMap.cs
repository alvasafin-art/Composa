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
        var samples = new List<(double U, double V, float X, float Y, float Z)>();
        for (var row = 0; row < 64; row++)
        for (var col = 0; col < 64; col++)
        {
            var x = col * width / 64;
            var y = row * height / 64;
            var i = y * width + x;
            if (confidence[i] <= .5f || !float.IsFinite(affine[i * 3 + 2])) continue;
            samples.Add(((2 * x + 1 - width) / diagonal, (2 * y + 1 - height) / diagonal,
                affine[i * 3], affine[i * 3 + 1], affine[i * 3 + 2]));
        }
        if (samples.Count < 64) throw new InvalidDataException("The photograph did not yield enough valid depth.");
        var min = samples.Min(sample => sample.Z);
        var max = samples.Max(sample => sample.Z);
        var lo = Math.Min(0, -min + 1e-5);
        double hi = Math.Max(2, Math.Abs(max) + Math.Abs(min)) * 3;
        (double Loss, double Focal) Objective(double shift)
        {
            double xyUv = 0, xy2 = 0, uv2 = 0;
            foreach (var (u, v, x, y, z) in samples)
            {
                var dz = z + shift;
                if (dz < 1e-5) return (double.PositiveInfinity, 0);
                var px = x / dz;
                var py = y / dz;
                xyUv += px * u + py * v;
                xy2 += px * px + py * py;
                uv2 += u * u + v * v;
            }
            return (uv2 - xyUv * xyUv / xy2, xyUv / xy2);
        }
        lo = Math.Max(lo, -min + 1e-5);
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
    public SKPoint[]? Suggest(SKPoint normalized)
    {
        var seedX = (int)(normalized.X * Width);
        var seedY = (int)(normalized.Y * Height);
        if (seedX < 0 || seedY < 0 || seedX >= Width || seedY >= Height) return null;
        var origin = new Vector3();
        var direction = new Vector3();
        var count = 0;
        var radius = Math.Max(3, Math.Min(Width, Height) / 60);
        for (var y = Math.Max(0, seedY - radius); y <= Math.Min(Height - 1, seedY + radius); y++)
        for (var x = Math.Max(0, seedX - radius); x <= Math.Min(Width - 1, seedX + radius); x++)
        {
            var i = y * Width + x;
            if (Depth[i] <= 0) continue;
            direction += N(i);
            origin += Point(i);
            count++;
        }
        if (count < 12 || direction.Length() < count * .75f) return null;
        origin /= count;
        var faceNormal = Vector3.Normalize(direction);
        var tolerance = Math.Max(.006f, origin.Z * .034f);
        var step = Math.Max(2, Math.Min(Width, Height) / 150);
        var seen = new bool[Depth.Length];
        var queue = new Queue<(int X, int Y)>();
        var collected = new List<Vector3>();
        queue.Enqueue((seedX, seedY));
        while (queue.TryDequeue(out var next))
        {
            var (x, y) = next;
            if (x < 0 || x >= Width || y < 0 || y >= Height) continue;
            var i = y * Width + x;
            if (seen[i]) continue;
            seen[i] = true;
            if (Depth[i] <= 0 || Vector3.Dot(N(i), faceNormal) < .95f) continue;
            var point = Point(i);
            if (Math.Abs(Vector3.Dot(point - origin, faceNormal)) > tolerance) continue;
            collected.Add(point);
            queue.Enqueue((x - step, y)); queue.Enqueue((x + step, y));
            queue.Enqueue((x, y - step)); queue.Enqueue((x, y + step));
        }
        var area = collected.Count * step * step;
        if (area < Width * Height * .009 || area > Width * Height * .72) return null;

        var horizontal = Vector3.UnitX - faceNormal * Vector3.Dot(faceNormal, Vector3.UnitX);
        if (horizontal.LengthSquared() < .03f) return null;
        horizontal = Vector3.Normalize(horizontal);
        var vertical = Vector3.Normalize(Vector3.Cross(faceNormal, horizontal));
        if (vertical.Y < 0) vertical = -vertical;
        float[] Axis(Vector3 axis) => collected.Select(point => Vector3.Dot(point - origin, axis)).Order().ToArray();
        var xs = Axis(horizontal);
        var ys = Axis(vertical);
        var trim = collected.Count * 12 / 100;
        var l = xs[trim];
        var r = xs[^(trim + 1)];
        var t = ys[trim];
        var b = ys[^(trim + 1)];
        var quad = new[] { Corner(l, t), Corner(r, t), Corner(r, b), Corner(l, b) };
        return quad.All(p => p.X is >= 0 and <= 1 && p.Y is >= 0 and <= 1) ? quad : null;

        SKPoint Corner(float x, float y)
        {
            var pixel = Project(origin + horizontal * x + vertical * y);
            return new(pixel.X / Width, pixel.Y / Height);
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
