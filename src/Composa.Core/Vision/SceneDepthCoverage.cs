using System.Numerics;
using System.Runtime.InteropServices;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Two separated depths and fractional foreground coverage in the original photo's grid.
/// The analysis depth is unchanged. RGB only resolves coverage close to an existing geometric boundary.</summary>
public sealed class SceneDepthCoverage
{
    private const int Magic = 0x31435644;
    private const int HeaderSize = 12;
    private const uint FarCode = 4093, SkyCode = 4094, Missing = 4095;
    private const float SkyBand = 1.12f;
    private const float DepthStep = .045f;
    private readonly uint[] samples;
    public int Width { get; }
    public int Height { get; }
    internal long Size => HeaderSize + 4L * samples.Length;
    internal static long MaxPixels => DocumentLimits.MaxDocumentDepthBytes / 8;

    private SceneDepthCoverage(int width, int height, uint[] samples)
    {
        Width = width;
        Height = height;
        this.samples = samples;
    }

    internal readonly record struct Sample(float Near, float Far, float Coverage)
    {
        public float Dominant => RangeDepth(Coverage >= .5f ? Near : Far);
        public static float RangeDepth(float value) => float.IsPositiveInfinity(value) ? 1 : value;
    }

    internal Sample At(float x, float y)
    {
        if (!(x >= 0 && y >= 0 && x < Width && y < Height)) return new(float.NaN, float.NaN, 1);
        var data = samples[(int)y * Width + (int)x];
        return new(Decode(data & Missing), Decode((data >> 12) & Missing), (data >> 24) * (1f / 255));
    }

    private static float Decode(uint z) => z switch
    {
        Missing => float.NaN,
        SkyCode => float.PositiveInfinity,
        _ => z * (1f / FarCode)
    };

    private static uint Pack(float near, float far, float coverage)
    {
        static uint Encode(float value) => !float.IsFinite(value) ? Missing : value >= (1 + SkyBand) * .5f ? SkyCode
            : (uint)MathF.Round(FarCode * Math.Clamp(value, 0, 1));
        return Encode(near) | (Encode(far) << 12) | ((uint)MathF.Round(255 * Math.Clamp(coverage, 0, 1)) << 24);
    }

    internal void Write(Stream stream)
    {
        using var header = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        header.Write(Magic);
        header.Write(Width);
        header.Write(Height);
        if (BitConverter.IsLittleEndian) stream.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        else foreach (var sample in samples) header.Write(sample);
    }

    internal static SceneDepthCoverage Read(Stream stream, long length)
    {
        using var header = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (length < HeaderSize || header.ReadInt32() != Magic) throw new InvalidDataException("Invalid scene depth coverage.");
        var width = header.ReadInt32();
        var height = header.ReadInt32();
        if (width is < 1 or > DocumentLimits.MaxSide || height is < 1 or > DocumentLimits.MaxSide ||
            (long)width * height > MaxPixels || length != HeaderSize + 4L * width * height)
            throw new InvalidDataException("Invalid scene depth coverage dimensions.");
        var data = new uint[width * height];
        if (BitConverter.IsLittleEndian) stream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
        else for (var i = 0; i < data.Length; i++) data[i] = header.ReadUInt32();
        return new(width, height, data);
    }

    internal static SceneDepthCoverage Build(SKBitmap source, MoGeMap map, float near, float far, CancellationToken cancellation)
    {
        var scale = Math.Min(1, Math.Sqrt(MaxPixels / ((double)source.Width * source.Height)));
        var w = Math.Max(1, (int)(source.Width * scale));
        var h = Math.Max(1, (int)(source.Height * scale));
        using var rgb = Pixels.NewColor(w, h);
        using (var graphics = new SKCanvas(rgb))
        {
            graphics.Clear(SKColors.White);
            graphics.DrawImage(Pixels.ImageOf(source), SKRect.Create(w, h), new SKSamplingOptions(SKFilterMode.Linear));
            graphics.Flush();
        }
        var colors = new PixelBuffer(rgb);
        var nx = map.Width;
        var ny = map.Height;
        var values = new float[nx * ny];
        var sky = FindSky(map);
        var span = far - near;
        for (var i = 0; i < values.Length; i++)
            values[i] = sky[i] ? SkyBand : map.Depth[i] > 0 ? Math.Clamp((map.Depth[i] - near) / span, 0, 1) : float.NaN;

        var anchors = new Vector3[values.Length];
        var hues = new Vector2[values.Length];
        for (var y = 0; y < ny; y++)
        for (var x = 0; x < nx; x++)
        {
            var p = colors.Read(Math.Min(w - 1, (int)((x + .5f) * w / nx)), Math.Min(h - 1, (int)((y + .5f) * h / ny)));
            anchors[y * nx + x] = ColorFeature(p);
            hues[y * nx + x] = Chromaticity(p);
        }

        // Select a local separation only from adjacent analysis samples, never from an image gradient.
        var cuts = new float[values.Length];
        Array.Fill(cuts, float.NaN);
        Parallel.For(0, ny, new ParallelOptions { CancellationToken = cancellation }, y =>
        {
            for (var x = 0; x < nx; x++)
            {
                float best = 0, cut = float.NaN;
                for (var yy = Math.Max(0, y - 2); yy <= Math.Min(y + 2, ny - 1); yy++)
                for (var xx = Math.Max(0, x - 2); xx <= Math.Min(x + 2, nx - 1); xx++)
                {
                    var i = yy * nx + xx;
                    if (xx < nx - 1) Test(i, i + 1, xx + .5f - x, yy - y);
                    if (yy < ny - 1) Test(i, i + nx, xx - x, yy + .5f - y);
                }
                cuts[y * nx + x] = cut;

                void Test(int a, int b, float dx, float dy)
                {
                    var av = values[a];
                    var bv = values[b];
                    if (!float.IsFinite(av) || !float.IsFinite(bv)) return;
                    var gap = MathF.Abs(av - bv);
                    var min = MathF.Min(map.Depth[a], map.Depth[b]);
                    if (gap < DepthStep && !(gap >= .014f && (sky[a] != sky[b] ||
                        MathF.Abs(map.Depth[a] - map.Depth[b]) > min * .23f))) return;
                    var strength = (gap + (sky[a] != sky[b] ? .025f : 0)) / (1 + dx * dx + dy * dy);
                    if (strength <= best) return;
                    best = strength;
                    cut = (av + bv) * .5f;
                }
            }
        });

        var guides = new Boundary[values.Length];
        Parallel.For(0, ny, new ParallelOptions { CancellationToken = cancellation }, y =>
        {
            for (var x = 0; x < nx; x++)
            {
                var i = y * nx + x;
                var cut = cuts[i];
                if (!float.IsFinite(cut) || !float.IsFinite(values[i])) continue;
                var a = Seeds(x, y, cut, closer: true);
                var b = Seeds(x, y, cut, closer: false);
                if (a.Weight > 0 && b.Weight > 0)
                    guides[i] = new Boundary(cut, a.Color / a.Weight, b.Color / b.Weight,
                        a.Hue / a.Weight, b.Hue / b.Weight, a.Depth / a.Weight, b.Depth / b.Weight);
            }
        });

        var (pockets, pocketSources) = FindPocketGuides(values, hues, guides, nx, ny, cancellation);
        var result = new uint[w * h];
        Parallel.For(0, h, new ParallelOptions { CancellationToken = cancellation }, y =>
        {
            var sy = (y + .5f) * ny / h - .5f;
            var top = (int)MathF.Floor(sy);
            var vy = sy - top;
            var cy = Math.Clamp((int)(sy + .5f), 0, ny - 1);
            for (var x = 0; x < w; x++)
            {
                var sx = (x + .5f) * nx / w - .5f;
                var left = (int)MathF.Floor(sx);
                var ux = sx - left;
                var cx = Math.Clamp((int)(sx + .5f), 0, nx - 1);
                var i = cy * nx + cx;
                var z = values[i];
                if (!float.IsFinite(z))
                {
                    result[y * w + x] = Pack(float.NaN, float.NaN, 1);
                    continue;
                }
                var guide = guides[i];
                float aWeight = 0, aDepth = 0, bDepth = 0, bWeight = 0, totalWeight = 0;
                Add(left, top, (1 - ux) * (1 - vy));
                Add(left + 1, top, ux * (1 - vy));
                Add(left, top + 1, (1 - ux) * vy);
                Add(left + 1, top + 1, ux * vy);
                if (!guide.Exists)
                {
                    var d = aWeight > 0 ? aDepth / aWeight : z;
                    var (covered, depth) = Pocket();
                    result[y * w + x] = Pack(d, covered > 0 ? depth : d, 1 - covered);
                    continue;
                }

                var geometric = totalWeight > .001f ? aWeight / totalWeight : z <= guide.Cut ? 1f : 0;
                var weight = geometric;
                var line = guide.NearColor - guide.FarColor;
                var separation = line.LengthSquared();
                if (separation > .004f)
                {
                    var pixel = colors.Read(x, y);
                    var delta = ColorFeature(pixel) - guide.FarColor;
                    var fraction = Math.Clamp(Vector3.Dot(delta, line) / separation, 0, 1);
                    var error = (delta - line * fraction).LengthSquared();
                    var evidence = Math.Clamp((separation - .004f) * 26, 0, 1) *
                        (1 - Math.Clamp(error / (separation * .43f + .006f), 0, 1));
                    weight += (fraction - weight) * evidence;
                    if (evidence > .85f && fraction < .065f) weight = 0;
                    if (evidence > .85f && fraction > .935f) weight = 1;
                }
                var foreground = aWeight > .001f ? aDepth / aWeight : guide.NearDepth;
                var background = bWeight > .001f ? bDepth / bWeight : guide.FarDepth;
                var (recovered, distant) = Pocket();
                var oldBackground = 1 - weight;
                if (recovered > oldBackground)
                {
                    background = (background * oldBackground + distant * (recovered - oldBackground)) / recovered;
                    weight = 1 - recovered;
                }
                result[y * w + x] = Pack(foreground, background, weight);

                (float Coverage, float Depth) Pocket()
                {
                    var a = Math.Clamp(top, 0, ny - 1) * nx;
                    var b = Math.Clamp(top + 1, 0, ny - 1) * nx;
                    var l = Math.Clamp(left, 0, nx - 1);
                    var r = Math.Clamp(left + 1, 0, nx - 1);
                    var tl = pockets[a + l]; var tr = pockets[a + r]; var bl = pockets[b + l]; var br = pockets[b + r];
                    if (tl < 0 && tr < 0 && bl < 0 && br < 0) return default;
                    var pixel = colors.Read(x, y);
                    if (pixel.R + pixel.G + pixel.B < .08f) return default;
                    var hue = Chromaticity(pixel);
                    var confidence = 0f;
                    var depth = 0f;
                    Candidate(tl, (1 - ux) * (1 - vy));
                    Candidate(tr, ux * (1 - vy));
                    Candidate(bl, (1 - ux) * vy);
                    Candidate(br, ux * vy);
                    return confidence > 0 ? (confidence, depth / confidence) : default;

                    void Candidate(int source, float proportion)
                    {
                        if (source < 0) return;
                        var seed = pocketSources[source];
                        var contribution = proportion * PocketCoverage(hue, seed);
                        confidence += contribution;
                        depth += contribution * seed.FarDepth;
                    }
                }

                void Add(int ix, int iy, float weight)
                {
                    var value = values[Math.Clamp(iy, 0, ny - 1) * nx + Math.Clamp(ix, 0, nx - 1)];
                    if (!float.IsFinite(value)) return;
                    if (!guide.Exists && MathF.Abs(value - z) > DepthStep) return;
                    totalWeight += weight;
                    if (!guide.Exists || value <= guide.Cut) { aDepth += value * weight; aWeight += weight; }
                    else { bDepth += value * weight; bWeight += weight; }
                }
            }
        });
        return new(w, h, result);

        (Vector3 Color, Vector2 Hue, float Depth, float Weight) Seeds(int x, int y, float cut, bool closer)
        {
            Vector3 sum = default;
            Vector2 hue = default;
            float z = 0, total = 0;
            for (var yy = Math.Max(0, y - 4); yy <= Math.Min(y + 4, ny - 1); yy++)
            for (var xx = Math.Max(0, x - 4); xx <= Math.Min(x + 4, nx - 1); xx++)
            {
                var i = yy * nx + xx;
                var value = values[i];
                if (!float.IsFinite(value) || (value <= cut) != closer) continue;
                var count = 0;
                Check(xx - 1, yy); Check(xx + 1, yy); Check(xx, yy - 1); Check(xx, yy + 1);
                // Slightly inset colour models have less mixed aerial or silhouette colour.
                var weight = (count >= 3 ? 1f : .18f) / (1 + (xx - x) * (xx - x) + (yy - y) * (yy - y));
                sum += anchors[i] * weight;
                hue += hues[i] * weight;
                z += value * weight;
                total += weight;

                void Check(int a, int b)
                {
                    if ((uint)a >= nx || (uint)b >= ny) return;
                    var neighbor = values[b * nx + a];
                    if (float.IsFinite(neighbor) && (neighbor <= cut) == closer) count++;
                }
            }
            return (sum, hue, z, total);
        }
    }

    private static Vector3 ColorFeature(PixelValue value) =>
        new(.88f * (value.R - value.G), value.G - value.B, .25f * (value.R + value.G + value.B));

    private static Vector2 Chromaticity(PixelValue pixel)
    {
        var sum = MathF.Max(.09f, pixel.R + pixel.G + pixel.B);
        return new(pixel.R / sum, pixel.B / sum);
    }

    private static float PocketCoverage(Vector2 hue, Boundary guide)
    {
        var far = hue - guide.FarHue;
        var near = hue - guide.NearHue;
        var direction = guide.NearHue - guide.FarHue;
        var separation = direction.LengthSquared();
        if (separation < .018f) return 0;
        var farError = far.LengthSquared();
        var evidence = SceneDepthSampler.Smooth(.009f, .038f, near.LengthSquared() - farError) *
            (1 - SceneDepthSampler.Smooth(.012f, .037f, farError));
        // Form a fractional estimate from both surfaces. At close background
        // matches, removing the geometry's erroneous foreground assignment is
        // more stable than matching the luminance of a dark forest opening.
        var front = Math.Clamp(Vector2.Dot(far, direction) / separation, 0, 1);
        return evidence * (1 - SceneDepthSampler.Smooth(.055f, .58f, front));
    }

    private static (int[] Owners, Boundary[] Sources) FindPocketGuides(float[] depths, Vector2[] color,
        Boundary[] guides, int w, int h, CancellationToken cancellation)
    {
        const int maxReach = 21;
        var owners = new int[depths.Length];
        Array.Fill(owners, -1);
        var sources = new Boundary[depths.Length];
        var distance = new byte[depths.Length];
        var queue = new Queue<int>();
        for (var i = 0; i < guides.Length; i++)
        {
            if ((i & 2047) == 0) cancellation.ThrowIfCancellationRequested();
            var guide = guides[i];
            if (guide.FarDepth - guide.NearDepth < .061f || guide.FarDepth > 1 ||
                guide.FarDepth < 1.55f * guide.NearDepth + .041f ||
                !float.IsFinite(depths[i]) || depths[i] > guide.Cut || (guide.NearHue - guide.FarHue).LengthSquared() < .018f) continue;
            sources[i] = BackgroundPlateau(i, guide);
            owners[i] = i;
            queue.Enqueue(i);
        }
        var visited = 0;
        while (queue.TryDequeue(out var i))
        {
            if ((visited++ & 2047) == 0) cancellation.ThrowIfCancellationRequested();
            if (distance[i] >= maxReach) continue;
            var x = i % w;
            if (x > 0) Visit(i - 1);
            if (x + 1 < w) Visit(i + 1);
            if (i >= w) Visit(i - w);
            if (i < (h - 1) * w) Visit(i + w);

            void Visit(int next)
            {
                if (owners[next] >= 0) return;
                var source = sources[owners[i]];
                var depth = depths[next];
                if (!float.IsFinite(depth) || depth > source.Cut || MathF.Abs(depth - source.NearDepth) > .052f) return;
                owners[next] = owners[i];
                distance[next] = (byte)(distance[i] + 1);
                queue.Enqueue(next);
            }
        }
        return (owners, sources);

        Boundary BackgroundPlateau(int root, Boundary guide)
        {
            // Small intermediate depths along a blurred model edge are poor
            // background seeds. Find a locally consistent deeper station.
            var cx = root % w;
            var cy = root / w;
            float mass = 0, totalDepth = 0;
            Vector2 totalColor = default;
            for (var y = Math.Max(1, cy - 9); y <= Math.Min(h - 2, cy + 9); y++)
            for (var x = Math.Max(1, cx - 9); x <= Math.Min(w - 2, cx + 9); x++)
            {
                var i = y * w + x;
                var z = depths[i];
                if (!(z >= guide.FarDepth + .006f && z <= MathF.Min(1, guide.FarDepth + .10f)) ||
                    Vector2.DistanceSquared(color[i], guide.FarHue) > .033f) continue;
                if (!(Stable(i - 1) && Stable(i + 1) && Stable(i - w) && Stable(i + w))) continue;
                var dx = x - cx; var dy = y - cy;
                var weight = 1f / (14 + dx * dx + dy * dy);
                mass += weight;
                totalDepth += weight * z;
                totalColor += weight * color[i];

                bool Stable(int neighbor) => MathF.Abs(depths[neighbor] - z) < .016f;
            }
            return mass >= .024f ? guide with { FarDepth = totalDepth / mass,
                FarHue = Vector2.Lerp(guide.FarHue, totalColor / mass, .63f) } : guide;
        }
    }

    private readonly record struct Boundary(float Cut, Vector3 NearColor, Vector3 FarColor, Vector2 NearHue, Vector2 FarHue,
        float NearDepth, float FarDepth)
    {
        public bool Exists => FarDepth > NearDepth;
    }

    private static bool[] FindSky(MoGeMap map)
    {
        var found = new bool[map.Depth.Length];
        var queue = new Queue<int>();
        var nx = map.Width;
        var ceiling = Math.Max(1, map.Height * 58 / 100);
        if (Enumerable.Range(0, nx).Count(x => map.Depth[x] <= 0) < nx * .28f) return found;
        for (var x = 0; x < nx; x++) Push(x, 0);
        var n = 0;
        while (queue.TryDequeue(out var i))
        {
            n++;
            var x = i % nx;
            var y = i / nx;
            Push(x - 1, y); Push(x + 1, y); Push(x, y - 1); Push(x, y + 1);
        }
        if (n < found.Length * .012f) Array.Clear(found);
        return found;

        void Push(int x, int y)
        {
            if ((uint)x >= nx || (uint)y >= ceiling) return;
            var i = y * nx + x;
            if (found[i] || map.Depth[i] > 0) return;
            found[i] = true;
            queue.Enqueue(i);
        }
    }
}
