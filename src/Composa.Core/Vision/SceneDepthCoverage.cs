using System.Numerics;
using System.Runtime.InteropServices;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Two separated depths and fractional foreground coverage in the original photo's grid.
/// The analysis depth is unchanged. RGB only resolves coverage close to an existing geometric boundary.</summary>
public sealed partial class SceneDepthCoverage
{
    private const int LegacyMagic = 0x31435644;
    private const int Magic = 0x33435644;
    private const int HeaderSize = 12;
    private const uint FarCode = 4093, SkyCode = 4094, Missing = 4095;
    private const float SkyBand = 1.12f;
    private const float DepthStep = .045f;
    private readonly uint[] samples;
    // Color in encoded sRGB and the upper byte for the softer optical matte.
    private readonly uint[]? optical;
    public int Width { get; }
    public int Height { get; }
    internal long Size => HeaderSize + (optical == null ? 4L : 8L) * samples.Length;
    public bool IsCurrent => optical != null;
    internal static long MaxPixels => DocumentLimits.MaxDocumentDepthBytes / 8;
    internal static double WorkingScale(int width, int height) =>
        Math.Min(1, Math.Sqrt(MaxPixels / ((double)width * height)));

    private SceneDepthCoverage(int width, int height, uint[] samples, uint[]? optical = null)
    {
        Width = width;
        Height = height;
        this.samples = samples;
        this.optical = optical;
    }

    internal readonly record struct Sample(float Near, float Far, float Coverage)
    {
        public float Dominant => RangeDepth(Coverage >= .5f ? Near : Far);
        public static float RangeDepth(float value) => float.IsPositiveInfinity(value) ? 1 : value;
    }

    internal Sample At(float x, float y)
    {
        if (!(x >= 0 && y >= 0 && x < Width && y < Height)) return new(float.NaN, float.NaN, 1);
        var index = (int)y * Width + (int)x;
        var data = samples[index];
        return new(Decode(data & Missing), Decode((data >> 12) & Missing), Foreground(index, SceneDepthControls.DefaultEdgeSmoothing));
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
        header.Write(IsCurrent ? Magic : LegacyMagic);
        header.Write(Width);
        header.Write(Height);
        WriteArray(samples);
        if (optical != null) WriteArray(optical);

        void WriteArray(uint[] values)
        {
            if (BitConverter.IsLittleEndian) stream.Write(MemoryMarshal.AsBytes(values.AsSpan()));
            else foreach (var value in values) header.Write(value);
        }
    }

    internal static SceneDepthCoverage Read(Stream stream, long length)
    {
        using var header = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (length < HeaderSize) throw new InvalidDataException("Invalid scene depth coverage.");
        var magic = header.ReadInt32();
        if (magic is not (Magic or LegacyMagic)) throw new InvalidDataException("Invalid scene depth coverage.");
        var width = header.ReadInt32();
        var height = header.ReadInt32();
        if (width is < 1 or > DocumentLimits.MaxSide || height is < 1 or > DocumentLimits.MaxSide ||
            (long)width * height > MaxPixels || length != HeaderSize + (magic == Magic ? 8L : 4L) * width * height)
            throw new InvalidDataException("Invalid scene depth coverage dimensions.");
        return new(width, height, ReadArray(), magic == Magic ? ReadArray() : null);

        uint[] ReadArray()
        {
            var data = new uint[width * height];
            if (BitConverter.IsLittleEndian) stream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
            else for (var i = 0; i < data.Length; i++) data[i] = header.ReadUInt32();
            return data;
        }
    }

    internal static SceneDepthCoverage Build(SKBitmap source, MoGeMap map, float near, float far, CancellationToken cancellation,
        bool[]? confirmedOpenings = null)
    {
        var scale = WorkingScale(source.Width, source.Height);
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
        var rgbAnchors = new Vector3[values.Length];
        var hues = new Vector2[values.Length];
        for (var y = 0; y < ny; y++)
        for (var x = 0; x < nx; x++)
        {
            var p = colors.Read(Math.Min(w - 1, (int)((x + .5f) * w / nx)), Math.Min(h - 1, (int)((y + .5f) * h / ny)));
            anchors[y * nx + x] = ColorFeature(p);
            rgbAnchors[y * nx + x] = RgbGuidedDepth.PlateColor(colors, w, h, nx, ny, x, y);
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

        var (pockets, pocketSources) = FindPocketGuides(values, hues, anchors, guides, nx, ny, cancellation);
        var result = new uint[w * h];
        var endpoints = new uint[result.Length];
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
                var topLeft = Math.Clamp(top, 0, ny - 1) * nx + Math.Clamp(left, 0, nx - 1);
                var topRight = Math.Clamp(top, 0, ny - 1) * nx + Math.Clamp(left + 1, 0, nx - 1);
                var bottomLeft = Math.Clamp(top + 1, 0, ny - 1) * nx + Math.Clamp(left, 0, nx - 1);
                var bottomRight = Math.Clamp(top + 1, 0, ny - 1) * nx + Math.Clamp(left + 1, 0, nx - 1);
                var wtl = (1 - ux) * (1 - vy);
                var wtr = ux * (1 - vy);
                var wbl = (1 - ux) * vy;
                var wbr = ux * vy;

                // Interpolate neighboring color models, not the nearest model
                // cell. Reject guides for a different depth break (e.g. sky
                // beyond a foreground object) before mixing their statistics.
                var guide = guides[i];
                if (!guide.Exists)
                {
                    guide = guides[topLeft];
                    Pick(topRight); Pick(bottomLeft); Pick(bottomRight);
                }
                float guideMass = 0;
                Boundary averaged = default;
                if (guide.Exists)
                {
                    Accumulate(topLeft, wtl); Accumulate(topRight, wtr);
                    Accumulate(bottomLeft, wbl); Accumulate(bottomRight, wbr);
                    if (guideMass > .0001f) guide = averaged.Scaled(1 / guideMass);
                }
                float aWeight = 0, aDepth = 0, bDepth = 0, bWeight = 0;
                Add(topLeft, wtl); Add(topRight, wtr);
                Add(bottomLeft, wbl); Add(bottomRight, wbr);
                var foreground = aWeight > .0001f ? aDepth / aWeight : guide.Exists ? guide.NearDepth : z;
                var background = bWeight > .0001f ? bDepth / bWeight : guide.Exists ? guide.FarDepth : z;
                var weight = aWeight + bWeight > .0001f ? aWeight / (aWeight + bWeight) : 1;
                if (guideMass > .0001f)
                {
                    var line = guide.NearColor - guide.FarColor;
                    var separation = line.LengthSquared();
                    if (separation > .001f)
                    {
                        var delta = ColorFeature(colors.Read(x, y)) - guide.FarColor;
                        var fraction = Math.Clamp(Vector3.Dot(delta, line) / separation, 0, 1);
                        var error = (delta - line * fraction).LengthSquared();
                        var evidence = SceneDepthSampler.Smooth(.001f, .021f, separation) *
                            (1 - SceneDepthSampler.Smooth(.08f, .7f, error / (separation + .004f))) *
                            SceneDepthSampler.Smooth(0, .48f, guideMass);
                        // A foreground-colored surface well behind the
                        // estimated silhouette is still background. Preserve
                        // texture there and leave the local matte to recover
                        // mixed fringe within the measured transition band.
                        if (fraction > weight)
                            evidence *= SceneDepthSampler.Smooth(.015f, .31f, weight);
                        weight += (fraction - weight) * evidence;
                    }
                }
                var (recovered, distant, distantColor) = Pocket();
                if (guide.Exists && (nx < w || ny < h))
                {
                    var rgbPixel = RgbGuidedDepth.Rgb(colors.Read(x, y));
                    var layers = RgbGuidedDepth.Layers(sx, sy, nx, ny, values, rgbAnchors, rgbPixel, guide.Cut);
                    // Preserve partial coverage when the two layers have similar colors. For a
                    // confidently matched opening, use the measured background behind the metal.
                    var confidence = layers.Confidence;
                    if (confidence > 0)
                    {
                        if (confirmedOpenings != null && weight > .35f && layers.Confidence >= .80f &&
                            layers.Coverage <= .12f && layers.Far > layers.Near + DepthStep)
                            confirmedOpenings[y * w + x] = true;
                        var nearer = layers.Coverage > weight;
                        if (nearer) confidence *= SceneDepthSampler.Smooth(.05f, .55f, weight);
                        weight += (layers.Coverage - weight) * confidence;
                        foreground += (layers.Near - foreground) * confidence;
                        background += (layers.Far - background) * confidence;
                        if (!nearer && layers.Far > distant && confidence * (1 - layers.Coverage) > recovered)
                            (recovered, distant, distantColor) = (confidence * (1 - layers.Coverage), layers.Far,
                                new(.88f * (layers.FarColor.X - layers.FarColor.Y), layers.FarColor.Y - layers.FarColor.Z,
                                    .25f * (layers.FarColor.X + layers.FarColor.Y + layers.FarColor.Z)));
                    }
                }
                var oldBackground = 1 - weight;
                if (recovered > 0)
                {
                    // Coverage and depth are separate. A blue opening that was
                    // already labelled background can still carry the depth of
                    // an intermediate MoGe cell at the silhouette.
                    if (distant > background)
                        background += (distant - background) * SceneDepthSampler.Smooth(.04f, .72f, recovered);
                    if (recovered > oldBackground)
                    {
                        background = (background * oldBackground + distant * (recovered - oldBackground)) / recovered;
                        weight = 1 - recovered;
                    }
                }
                var index = y * w + x;
                result[index] = Pack(foreground, background, weight);
                if (background > foreground + .023f && background <= 1)
                {
                    var color = guide.Exists ? guide.FarColor : distantColor;
                    if (recovered > 0 && guide.Exists)
                        color = Vector3.Lerp(color, distantColor, SceneDepthSampler.Smooth(.04f, .68f, recovered));
                    endpoints[index] = PackColor(FeatureColor(color));
                }

                void Pick(int index)
                {
                    var alternative = guides[index];
                    if (!alternative.Exists) return;
                    if (!guide.Exists || MathF.Abs(alternative.Cut - z) < MathF.Abs(guide.Cut - z)) guide = alternative;
                }

                void Accumulate(int index, float fraction)
                {
                    var other = guides[index];
                    if (!other.Exists || (other.FarDepth > 1) != (guide.FarDepth > 1)) return;
                    var compatible = 1 - SceneDepthSampler.Smooth(.024f, .105f, MathF.Abs(other.Cut - guide.Cut));
                    var amount = fraction * compatible;
                    averaged = averaged.Plus(other.Scaled(amount));
                    guideMass += amount;
                }

                (float Coverage, float Depth, Vector3 Color) Pocket()
                {
                    var tl = pockets[topLeft]; var tr = pockets[topRight];
                    var bl = pockets[bottomLeft]; var br = pockets[bottomRight];
                    if (tl < 0 && tr < 0 && bl < 0 && br < 0) return default;
                    var pixel = colors.Read(x, y);
                    var hue = Chromaticity(pixel);
                    var confidence = 0f;
                    var depth = 0f;
                    var color = Vector3.Zero;
                    var illumination = SceneDepthSampler.Smooth(.125f, .23f, pixel.R + pixel.G + pixel.B);
                    Candidate(tl, wtl); Candidate(tr, wtr); Candidate(bl, wbl); Candidate(br, wbr);
                    return confidence > 0 ? (confidence, depth / confidence, color / confidence) : default;

                    void Candidate(int source, float proportion)
                    {
                        if (source < 0) return;
                        var seed = pocketSources[source];
                        var contribution = proportion * PocketCoverage(hue, seed) * illumination;
                        confidence += contribution;
                        depth += contribution * seed.FarDepth;
                        color += contribution * seed.FarColor;
                    }
                }

                void Add(int index, float fraction)
                {
                    var value = values[index];
                    if (!float.IsFinite(value)) return;
                    if (!guide.Exists && MathF.Abs(value - z) > DepthStep) return;
                    if (!guide.Exists || value <= guide.Cut) { aDepth += value * fraction; aWeight += fraction; }
                    else { bDepth += value * fraction; bWeight += fraction; }
                }
            }
        });
        RefineLocalMatte(result, endpoints, colors, w, h, cancellation);
        return new(w, h, result, endpoints);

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
        var evidence = SceneDepthSampler.Smooth(-.006f, .056f, near.LengthSquared() - farError) *
            (1 - SceneDepthSampler.Smooth(.023f, .075f, farError));
        // Use the mixed color between local endpoints as coverage, including
        // intermediate shades in the edge. Chroma separates distant bluish
        // surfaces from dark foreground in the same local geometry band.
        var front = Math.Clamp(Vector2.Dot(far, direction) / separation, 0, 1);
        return evidence * (1 - SceneDepthSampler.Smooth(0, .90f, front));
    }

    private static (int[] Owners, Boundary[] Sources) FindPocketGuides(float[] depths, Vector2[] color, Vector3[] appearance,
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
                if (!float.IsFinite(depth) || depth > source.FarDepth + .028f || depth < source.NearDepth - .040f) return;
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
            Vector3 totalAppearance = default;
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
                totalColor += weight * color[i]; totalAppearance += weight * appearance[i];

                bool Stable(int neighbor) => MathF.Abs(depths[neighbor] - z) < .016f;
            }
            return mass >= .024f ? guide with { FarDepth = totalDepth / mass,
                FarHue = Vector2.Lerp(guide.FarHue, totalColor / mass, .63f),
                FarColor = Vector3.Lerp(guide.FarColor, totalAppearance / mass, .63f) } : guide;
        }
    }

    private readonly record struct Boundary(float Cut, Vector3 NearColor, Vector3 FarColor, Vector2 NearHue, Vector2 FarHue,
        float NearDepth, float FarDepth)
    {
        public bool Exists => FarDepth > NearDepth;

        public Boundary Scaled(float amount) => new(Cut * amount, NearColor * amount, FarColor * amount,
            NearHue * amount, FarHue * amount, NearDepth * amount, FarDepth * amount);
        public Boundary Plus(Boundary other) => new(Cut + other.Cut, NearColor + other.NearColor,
            FarColor + other.FarColor, NearHue + other.NearHue, FarHue + other.FarHue,
            NearDepth + other.NearDepth, FarDepth + other.FarDepth);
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
