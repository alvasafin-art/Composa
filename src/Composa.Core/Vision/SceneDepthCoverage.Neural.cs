using System.Numerics;
using System.Runtime.InteropServices;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

public sealed partial class SceneDepthCoverage
{
    internal sealed record DepthMattePass(string Name, int UnknownPixels, int WrittenPixels);

    /// <summary>Resolve local depth transitions with a shared neural matte and ordered plateau depths.</summary>
    internal static SceneDepthCoverage BuildNeural(SKBitmap source, MoGeMap map, float near, float far,
        SKBitmap? proposal, CancellationToken cancellation, Action<DepthMattePass, SKBitmap, SKBitmap>? observe = null)
    {
        if (!Pixels.IsSrgb8(source)) throw new ArgumentException("Neural depth matting requires sRGB8.");
        if (proposal != null && (proposal.Width != source.Width || proposal.Height != source.Height ||
            proposal.ColorType != SKColorType.Alpha8))
            throw new ArgumentException("The proposal must be an Alpha8 mask on the working grid.");

        var confirmedOpenings = new bool[source.Width * source.Height];
        var result = Build(source, map, near, far, cancellation, confirmedOpenings);
        var width = result.Width;
        var height = result.Height;
        if (width != source.Width || height != source.Height)
            throw new ArgumentException("Prepare the depth matting image at its working size.");

        var geometry = new DepthGeometry(map, width, height, near, far, cancellation);
        var softProposal = proposal == null ? null : ReadMatte(proposal);
        var colors = new PixelBuffer(source);
        var choices = new float[width * height];
        var radius = Math.Clamp((int)Math.Round(Math.Max(width, height) * .035), 35, 45);

        foreach (var plane in geometry.FindPartitions(softProposal, cancellation))
            Resolve(FormattableString.Invariant($"depth-{plane.Cut:F3}"), plane.Cut, sky: false, plane.Subject, radius, plane.Witnesses);
        Resolve("sky", 0, sky: true, subject: false, Math.Clamp(radius / 2, 10, 20), null);
        // Native support pixels can contain a reversed pair on a shallow
        // ramp. Normalize their order without changing the depth response.
        Parallel.For(0, height, new ParallelOptions { CancellationToken = cancellation }, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                var packed = result.samples[i];
                var front = packed & Missing;
                var back = (packed >> 12) & Missing;
                if (front <= back) continue;
                var c = colors.Read(x, y).Straight;
                var raw = packed >> 24;
                var soft = result.optical![i] >> 24;
                if (raw == 255 && soft == 255) Store(i, front, Missing, 255, PackColor(new(c.R, c.G, c.B)));
                else if (raw == 0 && soft == 0) Store(i, back, Missing, 255, PackColor(new(c.R, c.G, c.B)));
                else
                {
                    result.samples[i] = back | (front << 12) | ((255 - raw) << 24);
                    result.optical[i] = PackColor(new(c.R, c.G, c.B)) | ((255 - soft) << 24);
                }
            }
        });
        return result;

        void Resolve(string name, float cut, bool sky, bool subject, int band, DepthRamp[]? witnesses)
        {
            var partition = geometry.Partition(cut, sky, band, subject ? softProposal : null, witnesses, colors, cancellation);
            if (partition.Count == 0)
            {
                if (sky) WriteKnownSky(partition.Trimap);
                return;
            }
            using var trimap = Pixels.NewMask(width, height);
            for (var y = 0; y < height; y++)
                Marshal.Copy(partition.Trimap, y * width, trimap.GetPixels() + y * trimap.RowBytes, width);
            Pixels.Invalidate(trimap);
            using var matte = TrimapMatting.RefineDepthTrimap(source, trimap, cancellation);
            var alpha = ReadMatte(matte);
            var written = 0;
            var parallel = new ParallelOptions { CancellationToken = cancellation };
            Parallel.For(0, height, parallel, () => 0, (y, _, count) =>
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    if (partition.Trimap[i] != 128 || confirmedOpenings[i]) continue;
                    var a = partition.Foreground.Index[i];
                    var b = partition.Background.Index[i];
                    if (a < 0 || b < 0) continue;
                    var z0 = geometry.ContinueDepth(a, i);
                    var z1 = sky ? SkyCode : geometry.ContinueDepth(b, i);
                    if (z0 > z1)
                    {
                        z0 = geometry.Code[a];
                        z1 = geometry.Code[b];
                        if (z0 > z1) continue;
                    }
                    // Several cuts can meet at one pixel. Prefer a cut close to
                    // the center of its measured plateaus, with nearby anchors.
                    // This assigns competing cuts on the same ramp consistently.
                    var cost = partition.Foreground.Distance[i] + partition.Background.Distance[i];
                    var evidence = sky ? 4f : geometry.SplitEvidence(a, b, cut);
                    if (partition.SubjectCore is { } proposalCore && proposalCore.Index[i] >= 0)
                        evidence *= 1 + (1 - SceneDepthSampler.Smooth(0, band * 3 + 48, proposalCore.Distance[i]));
                    var rank = evidence / Math.Max(1, cost);
                    if (rank <= choices[i]) continue;
                    choices[i] = rank;
                    var coverage = alpha[i];
                    var sourceColor = colors.Read(x, y).Straight;
                    var original = new Vector3(sourceColor.R, sourceColor.G, sourceColor.B);
                    // A distant silhouette and the low air can share the same
                    // finite depth. It still needs coverage even if the input
                    // camera sample was missing.
                    if (z0 == z1)
                    {
                        Store(i, z0, Missing, 255, PackColor(original, preserveBlack: true));
                        count++;
                        continue;
                    }
                    var foregroundColor = Rgb(a);
                    var backgroundPrior = GuidedBackground(partition.Background, x, y, original, sky);
                    var opticalAlpha = coverage;
                    if (partition.SubjectCore is { } core && core.Index[i] >= 0)
                    {
                        foregroundColor = Rgb(core.Index[i]);
                        opticalAlpha = FitCoverage(original, foregroundColor, backgroundPrior, coverage, softProposal![i]);
                    }
                    else if (!sky)
                        opticalAlpha = FitCoverage(original, foregroundColor, backgroundPrior, coverage, 0);
                    if (coverage <= 2)
                    {
                        if (sky) WriteSky(i, geometry.SkyFog[b]);
                        else Store(i, z1, Missing, 255, PackColor(original, preserveBlack: true));
                    }
                    else if (coverage >= 250 && opticalAlpha >= 250)
                    {
                        Store(i, z0, Missing, 255, PackColor(original, preserveBlack: true));
                    }
                    else if (sky && z0 == FarCode)
                    {
                        var front = coverage / 255f;
                        WriteSky(i, front + (1 - front) * geometry.SkyFog[b]);
                    }
                    else
                    {
                        var background = Unmix(original, foregroundColor, backgroundPrior, opticalAlpha / 255f);
                        Store(i, z0, z1, coverage, PackColor(background), opticalAlpha);
                    }
                    count++;
                }
                return count;
            }, count => Interlocked.Add(ref written, count));
            if (sky) written += WriteKnownSky(partition.Trimap);
            observe?.Invoke(new(name, partition.Count, written), trimap, matte);
        }

        int WriteKnownSky(byte[] marks)
        {
            var written = 0;
            for (var y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    if (marks[i] != 0 || !geometry.IsSky[i]) continue;
                    WriteSky(i, geometry.SkyFog[i]);
                    written++;
                }
            }
            return written;
        }

        void Store(int i, uint z0, uint z1, byte alpha, uint color, byte? opticalAlpha = null)
        {
            result.samples[i] = z0 | (z1 << 12) | ((uint)alpha << 24);
            result.optical![i] = color | ((uint)(opticalAlpha ?? alpha) << 24);
        }

        void WriteSky(int i, float amount)
        {
            var fog = Math.Clamp((int)MathF.Round(255 * amount), 0, 255);
            if (fog == 0) Store(i, SkyCode, Missing, 255, 0);
            else Store(i, FarCode, SkyCode, (byte)fog, 0);
        }

        Vector3 Rgb(int i)
        {
            var c = colors.Read(i % width, i / width).Straight;
            return new(c.R, c.G, c.B);
        }

        Vector3 GuidedBackground(DepthDistance field, int x, int y, Vector3 original, bool sky)
        {
            var center = field.Index[y * width + x];
            var baseColor = Rgb(center);
            var total = baseColor;
            var mass = 1f;
            for (var yy = Math.Max(0, y - 2); yy <= Math.Min(height - 1, y + 2); yy += 2)
            for (var xx = Math.Max(0, x - 2); xx <= Math.Min(width - 1, x + 2); xx += 2)
            {
                var neighbor = field.Index[yy * width + xx];
                if (neighbor < 0 || neighbor == center ||
                    (!sky && Math.Abs(geometry.Code[neighbor] - (int)geometry.Code[center]) > 160)) continue;
                var color = Rgb(neighbor);
                var weight = 1 / (1 + 60 * Vector3.DistanceSquared(color, baseColor) + 8 * Vector3.DistanceSquared(color, original));
                total += weight * color;
                mass += weight;
            }
            return total / mass;
        }
    }

    private static byte[] ReadMatte(SKBitmap bitmap)
    {
        var data = new byte[bitmap.Width * bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
            Marshal.Copy(bitmap.GetPixels() + y * bitmap.RowBytes, data, y * bitmap.Width, bitmap.Width);
        return data;
    }

    private static Vector3 Unmix(Vector3 image, Vector3 foreground, Vector3 prior, float alpha)
    {
        var transfer = RgbProfile.Srgb.Transfer;
        var back = 1 - alpha;
        if (back < .25f) return prior;
        // Minimize |I - aF - (1-a)B|² + lambda |B - Bprior|².
        const float regularization = .075f;
        var fit = (back * (Linear(image) - alpha * Linear(foreground)) + regularization * Linear(prior)) /
            (back * back + regularization);
        fit = Vector3.Clamp(fit, Vector3.Zero, Vector3.Min(Vector3.One, Linear(image) / back));
        return new((float)transfer.Encode(fit.X, 0), (float)transfer.Encode(fit.Y, 1), (float)transfer.Encode(fit.Z, 2));
    }

    private static Vector3 Linear(Vector3 color)
    {
        var transfer = RgbProfile.Srgb.Transfer;
        return new((float)transfer.Decode(color.X, 0), (float)transfer.Decode(color.Y, 1), (float)transfer.Decode(color.Z, 2));
    }

    private static byte FitCoverage(Vector3 image, Vector3 foreground, Vector3 background, byte neural, byte proposal)
    {
        var a = neural / 255f;
        var signal = Linear(image) - Linear(background);
        var separation = Linear(foreground) - Linear(background);
        var energy = separation.LengthSquared();
        if (energy < .01f) return neural;
        var projected = Math.Clamp(Vector3.Dot(signal, separation) / energy, 0, 1);
        var error = (signal - projected * separation).Length();
        // Regularize toward the color mixture only when separate, measured
        // foreground and background colors both explain the source pixel.
        var mixture = SceneDepthSampler.Smooth(.01f, .06f, energy) *
            (1 - SceneDepthSampler.Smooth(.024f, .12f, error));
        var backgroundMatch = (1 - SceneDepthSampler.Smooth(.02f, .10f, signal.Length())) *
            (1 - SceneDepthSampler.Smooth(.12f, .60f, projected));
        var trust = Math.Max(mixture, backgroundMatch) * (1 - .65f * SceneDepthSampler.Smooth(0, 255, proposal));
        var fitted = Math.Min(a, projected);
        return (byte)MathF.Round(255 * (a + (fitted - a) * trust));
    }

    private sealed class DepthGeometry
    {
        private readonly MoGeMap camera;
        private readonly int width, height;
        private readonly float[] depth, roughness, angles;
        private readonly int[] sourceIndex;
        private readonly DepthDistance discontinuities;
        private readonly float codesPerMetre;
        internal readonly uint[] Code;
        internal readonly bool[] IsSky;
        internal readonly float[] SkyFog;

        internal DepthGeometry(MoGeMap camera, int width, int height, float near, float far, CancellationToken token)
        {
            this.camera = camera;
            this.width = width;
            this.height = height;
            var count = camera.Width * camera.Height;
            depth = new float[count];
            roughness = new float[count];
            angles = new float[count];
            for (var i = 0; i < count; i++)
                depth[i] = camera.Depth[i] > 0 && (camera.Validity == null || camera.Validity[i] > .5f)
                    ? MathF.Log(camera.Depth[i]) : float.NaN;
            for (var y = 0; y < camera.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < camera.Width; x++)
                {
                    var i = y * camera.Width + x;
                    if (!float.IsFinite(depth[i])) continue;
                    Compare(x - 2, y); Compare(x + 2, y);
                    Compare(x, y - 2); Compare(x, y + 2);

                    void Compare(int xx, int yy)
                    {
                        if ((uint)xx >= camera.Width || (uint)yy >= camera.Height) return;
                        var j = yy * camera.Width + xx;
                        if (!float.IsFinite(depth[j]))
                        {
                            roughness[i] = Math.Max(roughness[i], .16f);
                            return;
                        }
                        roughness[i] = Math.Max(roughness[i], MathF.Abs(depth[i] - depth[j]));
                        var a = new Vector3(camera.Normal[3 * i], camera.Normal[3 * i + 1], camera.Normal[3 * i + 2]);
                        var b = new Vector3(camera.Normal[3 * j], camera.Normal[3 * j + 1], camera.Normal[3 * j + 2]);
                        var norm = a.LengthSquared() * b.LengthSquared();
                        if (norm > .25f)
                            angles[i] = Math.Max(angles[i], 1 - Vector3.Dot(a, b) / MathF.Sqrt(norm));
                    }
                }
            }

            var sky = FindSkyGeometry(camera, depth, far, token);
            var span = Math.Max(.0001f, far - near);
            codesPerMetre = FarCode / span;
            sourceIndex = new int[width * height];
            Code = new uint[sourceIndex.Length];
            IsSky = new bool[sourceIndex.Length];
            SkyFog = new float[sourceIndex.Length];
            var breaks = new bool[sourceIndex.Length];
            for (var y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                var yy = Math.Min(camera.Height - 1, (int)((y + .5f) * camera.Height / height));
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    var xx = Math.Min(camera.Width - 1, (int)((x + .5f) * camera.Width / width));
                    var j = yy * camera.Width + xx;
                    sourceIndex[i] = j;
                    Code[i] = float.IsFinite(depth[j])
                        ? (uint)MathF.Round(FarCode * Math.Clamp((camera.Depth[j] - near) / span, 0, 1))
                        : Missing;
                    IsSky[i] = sky.Exposed[j];
                    SkyFog[i] = sky.Amount[j];
                    breaks[i] = float.IsFinite(depth[j]) && (roughness[j] >= .10f || angles[j] >= .18f);
                }
            }
            discontinuities = DepthDistance.Find(breaks, width, height, 3 * 57, token);
        }

        internal uint ContinueDepth(int seed, int target)
        {
            var a = sourceIndex[seed];
            var b = sourceIndex[target];
            var normal = new Vector3(camera.Normal[3 * a], camera.Normal[3 * a + 1], camera.Normal[3 * a + 2]);
            var start = Vector3.Dot(normal, Ray(a));
            var end = Vector3.Dot(normal, Ray(b));
            if (normal.LengthSquared() < .5f || MathF.Abs(end) < .2f || start * end <= 0) return Code[seed];
            var scale = Math.Clamp(start / end, .85f, 1.15f);
            var value = Code[seed] + camera.Depth[a] * (scale - 1) * codesPerMetre;
            return (uint)MathF.Round(Math.Clamp(value, 0, FarCode));

            Vector3 Ray(int i) => new((i % camera.Width + .5f - camera.Width * .5f) / camera.Focal,
                (i / camera.Width + .5f - camera.Height * .5f) / camera.Focal, 1);
        }

        internal float SplitEvidence(int foreground, int background, float cut)
        {
            var first = depth[sourceIndex[foreground]];
            var last = depth[sourceIndex[background]];
            var gap = last - first;
            if (gap <= 0) return 0;
            var balance = Math.Clamp(2 * Math.Min(cut - first, last - cut) / gap, 0, 1);
            return MathF.Sqrt(gap) * (.08f + .92f * balance * balance);
        }

        internal IEnumerable<DepthPlane> FindPartitions(byte[]? proposal, CancellationToken token)
        {
            var ramps = new Dictionary<(int Edge, int Axis), DepthRamp>();
            var subjectBins = new Dictionary<int, (float Weight, float WeightedCut)>();
            var step = Math.Clamp((int)Math.Round(Math.Max(camera.Width, camera.Height) * .026), 4, 24);
            for (var y = 0; y < camera.Height; y += 2)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < camera.Width; x += 2)
                {
                    var origin = y * camera.Width + x;
                    AddAlong(x, y, origin, 1, step, false);
                    AddAlong(x, y, origin, camera.Width, step, false);
                    AddAlong(x, y, origin, 1, Math.Max(3, step / 3), false);
                    AddAlong(x, y, origin, camera.Width, Math.Max(3, step / 3), false);
                    if (proposal == null) continue;
                    AddAlong(x, y, origin, 1, 2 * step, true);
                    AddAlong(x, y, origin, camera.Width, 2 * step, true);
                }
            }

            float? subjectCut = null;
            if (subjectBins.Count > 0)
            {
                var strongest = subjectBins.OrderByDescending(bin => bin.Value.Weight).ThenBy(bin => bin.Key).First().Value;
                subjectCut = strongest.WeightedCut / strongest.Weight;
            }
            foreach (var plane in CoverDepthRamps(ramps.Values.ToList(), subjectCut, token))
                yield return plane;

            void AddAlong(int x, int y, int origin, int stride, int length, bool subjectOnly)
            {
                if ((stride == 1 ? x + length >= camera.Width : y + length >= camera.Height)) return;
                var end = origin + stride * length;
                if (!float.IsFinite(depth[origin]) || !float.IsFinite(depth[end])) return;
                if (MathF.Abs(depth[origin] - depth[end]) < .19f) return;
                var edge = -1;
                var sharpest = 0f;
                for (var offset = 0; offset <= length; offset++)
                {
                    var index = origin + stride * offset;
                    if (!float.IsFinite(depth[index])) continue;
                    var change = Math.Max(angles[index] / .18f, roughness[index] / .10f);
                    if (change <= sharpest) continue;
                    edge = index;
                    sharpest = change;
                }
                if (edge < 0) edge = origin + stride * (length / 2);
                var reach = Math.Clamp((int)Math.Round(45 * Math.Max(
                    camera.Width / (double)width, camera.Height / (double)height)), 8, 45);
                var first = Plateau(edge, -stride, reach);
                var last = Plateau(edge, stride, reach);
                if (first < 0 || last < 0) return;
                if (depth[first] > depth[last]) (first, last) = (last, first);
                var gap = depth[last] - depth[first];
                if (gap < .19f) return;
                var support = 0f;
                if (proposal != null)
                {
                    var front = proposal[ToPicture(first)];
                    var back = proposal[ToPicture(last)];
                    if (front >= 150 && back <= 100)
                        support = (front - back) / 255f;
                }
                // A steady slope can traverse a depth range; it does not create
                // two surfaces. Keep sharp depth/normal transitions and the broad
                // measured ramp where an RGB proposal brackets both plateaus.
                if (sharpest < 1 && support <= 0 || subjectOnly && support <= 0) return;
                var mid = (depth[first] + depth[last]) * .5f;
                const float plateauMargin = .055f;
                var key = (edge, stride);
                var ramp = new DepthRamp(depth[first] + plateauMargin, depth[last] - plateauMargin, ToPicture(edge),
                    ToPicture(first), ToPicture(last));
                if (!ramps.TryGetValue(key, out var seen) || seen.FarLimit - seen.NearLimit < ramp.FarLimit - ramp.NearLimit)
                    ramps[key] = ramp;
                if (support <= 0) return;
                var weight = Math.Min(1.5f, gap) * support * (subjectOnly ? .6f : 1);
                var bin = (int)MathF.Floor(mid / .045f);
                var previous = subjectBins.GetValueOrDefault(bin);
                subjectBins[bin] = (previous.Weight + weight, previous.WeightedCut + weight * mid);
            }

            int Plateau(int edge, int stride, int reach)
            {
                var x = edge % camera.Width;
                var y = edge / camera.Width;
                for (var distance = 2; distance <= reach; distance++)
                {
                    var dx = Math.Abs(stride) == 1 ? Math.Sign(stride) * distance : 0;
                    var dy = Math.Abs(stride) != 1 ? Math.Sign(stride) * distance : 0;
                    if ((uint)(x + dx) >= camera.Width || (uint)(y + dy) >= camera.Height) break;
                    var i = edge + stride * distance;
                    if (!float.IsFinite(depth[i])) break;
                    if (roughness[i] < .055f && angles[i] < .16f) return i;
                }
                return -1;
            }

            int ToPicture(int i)
            {
                var x = Math.Min(width - 1, (int)((i % camera.Width + .5f) * width / camera.Width));
                var y = Math.Min(height - 1, (int)((i / camera.Width + .5f) * height / camera.Height));
                return y * width + x;
            }
        }
        internal DepthPartition Partition(float cut, bool sky, int band, byte[]? proposal, DepthRamp[]? witnesses, PixelBuffer colors,
            CancellationToken token)
        {
            var n = Code.Length;
            var nearSeeds = new bool[n];
            var farSeeds = new bool[n];
            var marks = new byte[n];
            DepthDistance? support = null;
            Dictionary<int, DepthRamp>? localRamps = null;
            if (witnesses != null)
            {
                var rampPixels = new bool[n];
                localRamps = new Dictionary<int, DepthRamp>();
                foreach (var witness in witnesses)
                {
                    rampPixels[witness.Pixel] = true;
                    if (!localRamps.TryGetValue(witness.Pixel, out var previous) ||
                        witness.FarLimit - witness.NearLimit > previous.FarLimit - previous.NearLimit)
                        localRamps[witness.Pixel] = witness;
                }
                support = DepthDistance.Find(rampPixels, width, height, 3 * band, token);
            }
            for (var i = 0; i < n; i++)
            {
                var j = sourceIndex[i];
                var z = depth[j];
                var finite = float.IsFinite(z);
                var close = finite && (sky || z < cut);
                marks[i] = close ? (byte)255 : (byte)0;
                if (sky)
                {
                    nearSeeds[i] = finite && roughness[j] < .12f;
                    farSeeds[i] = IsSky[i];
                }
                else if (finite && !IsSky[i])
                {
                    var plateau = roughness[j] < .055f && angles[j] < .16f;
                    nearSeeds[i] = z <= cut - .05f && plateau;
                    farSeeds[i] = z >= cut + .05f && plateau;
                }
            }

            var proposalDistance = proposal == null ? null : DepthDistance.Find(
                proposal.Select(value => value >= 160).ToArray(), width, height, 6 * band, token);
            var independentNear = proposalDistance == null ? null :
                ConnectedPlateaus(nearSeeds, proposal!, proposalDistance, band, token);
            var limit = (band + (proposalDistance == null ? 12 : 36)) * 3;
            var front = DepthDistance.Find(nearSeeds, width, height, limit, token);
            var back = DepthDistance.Find(farSeeds, width, height, limit, token);
            var count = 0;
            for (var y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    var j = sourceIndex[i];
                    if (!UseLocalAnchors(i)) continue;
                    var a = front.Index[i];
                    var b = back.Index[i];
                    if (!sky && (Code[i] == Missing || Code[b] <= Code[a] + 34)) continue;
                    var d0 = front.Distance[i];
                    var d1 = back.Distance[i];
                    var softEdge = proposal != null && proposal[i] is > 8 and < 247;
                    var subjectRamp = proposalDistance != null && proposal![i] < 160 && marks[i] == 255 &&
                        proposalDistance.Distance[i] <= 3 * band && !independentNear![i];
                    if (independentNear != null && independentNear[i]) continue;
                    if (support != null && support.Index[i] < 0 && !subjectRamp) continue;
                    var limitHere = band * 3 + (subjectRamp ? 72 : softEdge ? 12 : 0);
                    if (d0 + d1 > 2 * limitHere || Math.Min(d0, d1) > limitHere) continue;
                    var trusted = marks[i] == 255 ? nearSeeds[i] : farSeeds[i];
                    var otherDistance = marks[i] == 255 ? d1 : d0;
                    if (marks[i] == 255 && StableInterior(nearSeeds, x, y) && (!subjectRamp || !MatchesBackground(i, b)))
                        continue;
                    if (!sky && marks[i] == 0 && StableInterior(farSeeds, x, y)) continue;
                    if (!sky && marks[i] == 255 && d0 <= 27 &&
                        MathF.Abs(depth[j] - depth[sourceIndex[a]]) < .11f && MatchesPlateau(i, a, b))
                        continue;
                    var erosion = sky ? 12 : subjectRamp ? 3 * band + 48 : softEdge ? 2 * band : 3 * band / 2;
                    if (trusted && otherDistance > erosion) continue;
                    if (!sky)
                    {
                        var delta = depth[sourceIndex[b]] - depth[sourceIndex[a]];
                        // Continuous terrain can span a cut without forming
                        // an occlusion. Require a nearby measured break in
                        // depth/normal or a soft proposal backed by both plateaus.
                        var physicalEdge = discontinuities.Distance[i] <= band * 3;
                        if ((!physicalEdge && !softEdge && !subjectRamp) || delta < .19f ||
                            (!trusted && MathF.Abs(depth[j] - cut) > .52f)) continue;
                    }
                    marks[i] = 128;
                    count++;
                }
            }
            if (count == 0) return new(marks, front, back, 0);
            for (var i = 0; i < n; i++)
            {
                if (marks[i] != 128) continue;
                nearSeeds[i] = false;
                farSeeds[i] = false;
            }
            front = DepthDistance.Find(nearSeeds, width, height, limit, token);
            back = DepthDistance.Find(farSeeds, width, height, limit, token);
            for (var i = 0; i < n; i++)
            {
                if (marks[i] != 128) continue;
                if (UseLocalAnchors(i)) continue;
                var z = depth[sourceIndex[i]];
                marks[i] = float.IsFinite(z) && (sky || z < cut) ? (byte)255 : (byte)0;
                count--;
            }
            DepthDistance? subjectCore = null;
            if (proposal != null)
            {
                var exterior = DepthDistance.Find(proposal.Select(value => value < 160).ToArray(), width, height, 24, token);
                var interior = new bool[n];
                for (var i = 0; i < n; i++)
                    interior[i] = nearSeeds[i] && proposal[i] >= 200 && exterior.Distance[i] >= 18;
                subjectCore = DepthDistance.Find(interior, width, height, 3 * (band + 24), token);
            }
            return new(marks, front, back, count, subjectCore);

            bool UseLocalAnchors(int pixel)
            {
                if (support == null || support.Index[pixel] < 0)
                    return front.Index[pixel] >= 0 && back.Index[pixel] >= 0;
                var reference = localRamps![support.Index[pixel]];
                var tolerance = Math.Max(.22f, .16f * (reference.FarLimit - reference.NearLimit));
                return Assign(front, nearSeeds, reference.NearPixel, reference.NearLimit) &&
                    Assign(back, farSeeds, reference.FarPixel, reference.FarLimit);

                bool Assign(DepthDistance field, bool[] seeds, int measured, float expected)
                {
                    var nearest = field.Index[pixel];
                    if (nearest >= 0 && MathF.Abs(depth[sourceIndex[nearest]] - expected) <= tolerance) return true;
                    if (measured < 0 || !seeds[measured]) return false;
                    var dx = Math.Abs(measured % width - pixel % width);
                    var dy = Math.Abs(measured / width - pixel / width);
                    var distance = 3 * Math.Max(dx, dy) + Math.Min(dx, dy);
                    if (distance > limit) return false;
                    field.Index[pixel] = measured;
                    field.Distance[pixel] = (ushort)distance;
                    return true;
                }
            }

            bool StableInterior(bool[] seeds, int x, int y)
            {
                const int coreRadius = 3;
                var row = y * width;
                return seeds[row + x] &&
                    seeds[row + Math.Max(0, x - coreRadius)] &&
                    seeds[row + Math.Min(width - 1, x + coreRadius)] &&
                    seeds[Math.Max(0, y - coreRadius) * width + x] &&
                    seeds[Math.Min(height - 1, y + coreRadius) * width + x];
            }

            bool MatchesBackground(int pixel, int anchor)
                => ColorDifference(pixel, anchor) <= .0144f;

            bool MatchesPlateau(int pixel, int anchor, int opposite)
            {
                var error = ColorDifference(pixel, anchor);
                return error <= .0072f && ColorDifference(pixel, opposite) >= error + .0225f;
            }

            float ColorDifference(int pixel, int anchor)
            {
                var a = colors.Read(pixel % width, pixel / width).Straight;
                var b = colors.Read(anchor % width, anchor / width).Straight;
                var difference = new Vector3(a.R - b.R, a.G - b.G, a.B - b.B);
                return difference.LengthSquared();
            }
        }

        private bool[] ConnectedPlateaus(bool[] near, byte[] proposal, DepthDistance fromSubject, int band, CancellationToken token)
        {
            var connected = new bool[near.Length];
            var frontier = new Queue<int>();
            for (var i = 0; i < near.Length; i++)
            {
                if (!near[i] || fromSubject.Distance[i] <= 4 * band) continue;
                connected[i] = true;
                var x = i % width;
                if (x > 0 && fromSubject.Distance[i - 1] <= 4 * band ||
                    x + 1 < width && fromSubject.Distance[i + 1] <= 4 * band ||
                    i >= width && fromSubject.Distance[i - width] <= 4 * band ||
                    i + width < near.Length && fromSubject.Distance[i + width] <= 4 * band)
                    frontier.Enqueue(i);
            }
            var visited = 0;
            while (frontier.TryDequeue(out var i))
            {
                if ((visited++ & 4095) == 0) token.ThrowIfCancellationRequested();
                var x = i % width;
                if (x > 0) Visit(i, i - 1);
                if (x + 1 < width) Visit(i, i + 1);
                if (i >= width) Visit(i, i - width);
                if (i + width < near.Length) Visit(i, i + width);
            }
            return connected;

            void Visit(int from, int to)
            {
                if (connected[to] || !near[to] || proposal[to] >= 160 ||
                    MathF.Abs(depth[sourceIndex[to]] - depth[sourceIndex[from]]) > .035f) return;
                connected[to] = true;
                frontier.Enqueue(to);
            }
        }
    }

    internal readonly record struct DepthRamp(float NearLimit, float FarLimit, int Pixel, int NearPixel = -1, int FarPixel = -1);
    internal sealed record DepthPlane(float Cut, bool Subject, DepthRamp[] Witnesses);

    /// <summary>Cover every measured interval with a depth split. Compatible ramps share one inference.</summary>
    internal static IEnumerable<DepthPlane> CoverDepthRamps(List<DepthRamp> ramps, float? subjectCut, CancellationToken token)
    {
        ramps.Sort((a, b) => a.FarLimit.CompareTo(b.FarLimit));
        if (subjectCut is { } preferred)
        {
            var subject = Take(preferred, out _, out _);
            if (subject.Length > 0) yield return new(preferred, true, subject);
        }
        while (ramps.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            // Every interval covering the first right endpoint has a non-empty
            // intersection. Its center leaves clearance on both plateaus.
            var group = Take(ramps[0].FarLimit, out var left, out var right);
            yield return new((left + right) * .5f, false, group);
        }

        DepthRamp[] Take(float cut, out float left, out float right)
        {
            left = float.NegativeInfinity;
            right = float.PositiveInfinity;
            var witnesses = new List<DepthRamp>();
            var remaining = 0;
            for (var i = 0; i < ramps.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var ramp = ramps[i];
                if (ramp.NearLimit > cut || ramp.FarLimit < cut)
                {
                    ramps[remaining++] = ramp;
                    continue;
                }
                left = Math.Max(left, ramp.NearLimit);
                right = Math.Min(right, ramp.FarLimit);
                witnesses.Add(ramp);
            }
            ramps.RemoveRange(remaining, ramps.Count - remaining);
            return witnesses.ToArray();
        }
    }

    private sealed record DepthPartition(byte[] Trimap, DepthDistance Foreground, DepthDistance Background, int Count,
        DepthDistance? SubjectCore = null);

    private sealed record DepthDistance(int[] Index, ushort[] Distance)
    {
        internal static DepthDistance Find(bool[] seeds, int w, int h, int limit, CancellationToken token)
        {
            var distances = new ushort[seeds.Length];
            var indices = new int[seeds.Length];
            for (var i = 0; i < seeds.Length; i++)
            {
                distances[i] = seeds[i] ? (ushort)0 : ushort.MaxValue;
                indices[i] = seeds[i] ? i : -1;
            }
            Sweep(1);
            Sweep(-1);
            return new(indices, distances);

            void Sweep(int direction)
            {
                for (var row = 0; row < h; row++)
                {
                    token.ThrowIfCancellationRequested();
                    var y = direction == 1 ? row : h - 1 - row;
                    for (var col = 0; col < w; col++)
                    {
                        var x = direction == 1 ? col : w - 1 - col;
                        var i = y * w + x;
                        if (distances[i] == 0) continue;
                        var px = x - direction;
                        if ((uint)px < w) Offer(i, y * w + px, 3);
                        var py = y - direction;
                        if ((uint)py >= h) continue;
                        Offer(i, py * w + x, 3);
                        if (x > 0) Offer(i, py * w + x - 1, 4);
                        if (x + 1 < w) Offer(i, py * w + x + 1, 4);
                    }
                }
            }

            void Offer(int i, int j, int cost)
            {
                var distance = distances[j] + cost;
                if (distance >= distances[i] || distance > limit) return;
                distances[i] = (ushort)distance;
                indices[i] = indices[j];
            }
        }
    }

    private static (bool[] Exposed, float[] Amount) FindSkyGeometry(MoGeMap map, float[] depth, float far, CancellationToken token)
    {
        var w = map.Width;
        var h = map.Height;
        var sky = FindSky(map);
        var fog = new float[depth.Length];
        if (!sky.Any(mark => mark)) return (sky, fog);
        var envelope = new int[w];
        var horizon = new int[w];
        Array.Fill(envelope, h);
        Array.Fill(horizon, -1);
        for (var y = 2; y < h - 2; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (!float.IsFinite(depth[i])) continue;
                if (float.IsFinite(depth[i - 2 * w]) && float.IsFinite(depth[i + 2 * w]) &&
                    float.IsFinite(depth[y * w + Math.Max(0, x - 2)]) &&
                    float.IsFinite(depth[y * w + Math.Min(w - 1, x + 2)]))
                    envelope[x] = Math.Min(envelope[x], y + 2);
                if (map.Depth[i] >= far * .45f && map.Depth[i + w] >= far * .40f)
                    horizon[x] = y;
            }
        }
        var band = Math.Clamp(h / 32, 6, 24);
        for (var x = 0; x < w; x++)
        {
            token.ThrowIfCancellationRequested();
            var below = -1;
            for (var xx = Math.Max(0, x - band); xx <= Math.Min(w - 1, x + band); xx++)
                below = Math.Max(below, horizon[xx]);
            if (below < 0) continue;
            var top = Math.Max(h * 34 / 100, envelope[x]);
            for (var y = 0; y < Math.Min(h, below + band / 2); y++)
            {
                var i = y * w + x;
                if (float.IsFinite(depth[i])) continue;
                if (y >= top || (sky[i] && y + band >= top))
                {
                    sky[i] = true;
                    fog[i] = SceneDepthSampler.Smooth(top - band, top + band, y);
                }
            }
        }
        // Invalid samples straddling the distant silhouette belong to the
        // same low air if they are bracketed by verified sky and distant land.
        var low = DepthDistance.Find(fog.Select(amount => amount > .5f).ToArray(), w, h, 3 * band, token);
        var land = DepthDistance.Find(map.Depth.Select(value => value >= .4f * far).ToArray(), w, h, 3 * band, token);
        for (var i = 0; i < depth.Length; i++)
        {
            if (float.IsFinite(depth[i]) || fog[i] > 0 || low.Index[i] < 0 || land.Index[i] < 0) continue;
            sky[i] = true;
            fog[i] = fog[low.Index[i]];
        }
        // Blend the atmospheric envelope along connected sky runs. A deck
        // or other finite structure interrupts the averaging in either axis.
        var smoothed = SmoothSkyRuns(fog, sky, w, h, 1, w, band, token);
        return (sky, SmoothSkyRuns(smoothed, sky, h, w, w, 1, band / 2, token));
    }

    private static float[] SmoothSkyRuns(float[] source, bool[] sky, int length, int lines, int along, int across,
        int radius, CancellationToken token)
    {
        var output = new float[source.Length];
        var prefix = new float[length + 1];
        for (var line = 0; line < lines; line++)
        {
            token.ThrowIfCancellationRequested();
            var start = line * across;
            var at = 0;
            while (at < length)
            {
                if (!sky[start + at * along])
                {
                    at++;
                    continue;
                }
                var first = at;
                prefix[first] = 0;
                while (at < length && sky[start + at * along])
                {
                    prefix[at + 1] = prefix[at] + source[start + at * along];
                    at++;
                }
                for (var position = first; position < at; position++)
                {
                    var left = Math.Max(first, position - radius);
                    var right = Math.Min(at, position + radius + 1);
                    output[start + position * along] = (prefix[right] - prefix[left]) / (right - left);
                }
            }
        }
        return output;
    }
}
