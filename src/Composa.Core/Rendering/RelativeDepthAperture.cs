using System.Numerics;
using Composa.Model;

namespace Composa.Rendering;

/// <summary>Integrates a variable-radius Gaussian with depth-dependent visibility.</summary>
internal sealed class RelativeDepthAperture
{
    // The source's circle of confusion covers 2.5 standard deviations.
    private const float GaussianExponent = 3.125f;
    private const int GaussianSteps = 128;
    private static readonly float[] GaussianWeights = Enumerable.Range(0, GaussianSteps + 1)
        .Select(i => MathF.Exp(-GaussianExponent * i / GaussianSteps)).ToArray();

    private static float Gaussian(float squaredRadiusFraction)
    {
        var position = squaredRadiusFraction * GaussianSteps;
        var i = Math.Min((int)position, GaussianSteps - 1);
        return GaussianWeights[i] + (GaussianWeights[i + 1] - GaussianWeights[i]) * (position - i);
    }

    internal readonly struct Sample
    {
        internal float Depth { get; }
        internal float Radius { get; }
        internal float Highlight { get; }
        internal float RadiusSquared { get; }
        internal float FullRadiusSquared { get; }
        internal float AreaScale { get; }
        private readonly float inverseRim;
        private readonly float inverseRadiusSquared;

        internal Sample(float depth, float radius, float highlight)
        {
            Depth = depth;
            Radius = radius;
            Highlight = highlight;
            RadiusSquared = radius * radius;
            inverseRadiusSquared = radius > 0 ? 1 / RadiusSquared : 0;
            var fullRadius = radius - Math.Clamp((radius - 8) * .12f, 0, 2.5f);
            FullRadiusSquared = fullRadius * fullRadius;
            var rim = RadiusSquared - FullRadiusSquared;
            inverseRim = rim > 0 ? 1 / rim : 0;
            var rimFraction = rim * inverseRadiusSquared;
            var edgeWeight = GaussianWeights[^1];
            // Normalize the Gaussian integral (including its tapered rim) to the disc area.
            var meanWeight = rimFraction <= .001f ? (1 - edgeWeight) / GaussianExponent :
                (1 - (Gaussian(1 - rimFraction) - edgeWeight) / (GaussianExponent * rimFraction)) / GaussianExponent;
            AreaScale = radius > 0 ? 1 / meanWeight : 1;
        }

        internal float Coverage(float distanceSquared) =>
            Gaussian(distanceSquared * inverseRadiusSquared) *
            (distanceSquared <= FullRadiusSquared ? 1 : (RadiusSquared - distanceSquared) * inverseRim);
    }

    private readonly record struct Sum(Vector4 Color, float Weight)
    {
        internal Sum Add(Sum other, float scale) => new(Color + other.Color * scale, Weight + other.Weight * scale);
    }

    // A block can stand in for its pixels when the aperture accepts them all with
    // the same depth visibility, and either the source or the destination sets their weights.
    private readonly record struct Block(float Nearest, float Farthest, float MinRadius, float MaxRadius, float FullRadiusSquared,
        float MinBrightness, float MaxBrightness, Sum Unweighted, Sum BySourceRadius)
    {
        internal Block Add(Block other) => Unweighted.Weight == 0 ? other : other.Unweighted.Weight == 0 ? this : new(
            Math.Min(Nearest, other.Nearest), Math.Max(Farthest, other.Farthest),
            Math.Min(MinRadius, other.MinRadius), Math.Max(MaxRadius, other.MaxRadius),
            Math.Min(FullRadiusSquared, other.FullRadiusSquared),
            Math.Min(MinBrightness, other.MinBrightness), Math.Max(MaxBrightness, other.MaxBrightness),
            Unweighted.Add(other.Unweighted, 1), BySourceRadius.Add(other.BySourceRadius, 1));
    }

    private sealed class Level(int width, int height, int size)
    {
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal int Size { get; } = size;
        internal Block[] Blocks { get; } = new Block[width * height];
    }

    private sealed class Grid(int left, int top, int width, int height, int spacing)
    {
        internal int Left { get; } = left;
        internal int Top { get; } = top;
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal int Spacing { get; } = spacing;
        internal (float Radius, Sum Integral)[] Points { get; } = new (float, Sum)[width * height];
    }

    private const int SmallestBlock = 4;
    private readonly PixelBuffer source;
    private readonly Sample[] samples;
    private readonly float[] sourceShare;
    private readonly Level[] levels;
    private readonly float radius;
    private readonly float cell;
    private readonly float sampleDensity;
    private readonly int reach;
    private readonly int blockOffsetX;
    private readonly int blockOffsetY;
    private Grid? grid;

    private static int GridPhase(double origin, double step, int spacing) =>
        (int)(((long)Math.Floor(origin / step + 1e-7) % spacing + spacing) % spacing);

    internal RelativeDepthAperture(PixelBuffer source, Sample[] samples, float radius,
        double x0 = 0, double y0 = 0, double step = 1)
    {
        this.source = source;
        this.samples = samples;
        this.radius = radius;
        cell = radius / 8;
        // The old aperture sampled 64 points over the disc, plus one explicit center sample.
        // Integrating the disc densely must keep that same balance at depth boundaries.
        sampleDensity = 64 / (MathF.PI * radius * radius);
        sourceShare = new float[samples.Length];
        var pyramid = new List<Level>();
        var maxBlockSize = Math.Clamp((int)radius, SmallestBlock, 32);
        // Give adjacent render bands the same source blocks as well as the same output grid.
        var alignment = 1 << BitOperations.Log2((uint)maxBlockSize);
        blockOffsetX = GridPhase(x0, step, alignment);
        blockOffsetY = GridPhase(y0, step, alignment);
        for (var size = SmallestBlock; size <= maxBlockSize; size *= 2)
        {
            var level = new Level((source.Width + blockOffsetX + size - 1) / size,
                (source.Height + blockOffsetY + size - 1) / size, size);
            var children = pyramid.Count == 0 ? null : pyramid[^1];
            for (var row = 0; row < level.Height; row++)
            for (var col = 0; col < level.Width; col++)
            {
                var block = default(Block);
                if (children == null)
                {
                    for (var y = Math.Max(row * size - blockOffsetY, 0); y < Math.Min((row + 1) * size - blockOffsetY, source.Height); y++)
                    for (var x = Math.Max(col * size - blockOffsetX, 0); x < Math.Min((col + 1) * size - blockOffsetX, source.Width); x++)
                    {
                        var index = y * source.Width + x;
                        var sample = samples[index];
                        if (sample.Highlight <= 0) continue;
                        var pixel = source.Read(x, y);
                        var brightness = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B));
                        var weight = sample.Highlight * sample.AreaScale;
                        var term = new Sum(new Vector4(pixel.R, pixel.G, pixel.B, pixel.A) * weight, weight);
                        var share = sourceShare[index] = Share(sample.Radius);
                        block = block.Add(new(sample.Depth, sample.Depth, sample.Radius, sample.Radius, sample.FullRadiusSquared,
                            brightness, brightness, term, default(Sum).Add(term, share)));
                    }
                }
                else
                {
                    for (var y = row * 2; y < Math.Min(row * 2 + 2, children.Height); y++)
                    for (var x = col * 2; x < Math.Min(col * 2 + 2, children.Width); x++)
                        block = block.Add(children.Blocks[y * children.Width + x]);
                }
                level.Blocks[row * level.Width + col] = block;
            }
            pyramid.Add(level);
        }
        levels = pyramid.ToArray();
        reach = (int)levels[^1].Blocks.Max(block => block.MaxRadius);
    }

    private float Share(float radius)
    {
        var ratio = cell / Math.Max(cell, radius);
        return ratio * ratio;
    }

    private Sum Read(int x, int y, float weight)
    {
        var pixel = source.Read(x, y);
        return new(new Vector4(pixel.R, pixel.G, pixel.B, pixel.A) * weight, weight);
    }

    internal void PrepareGrid(double x0, double y0, double step, float maximumRadius, bool parallel)
    {
        // Interpolated aperture centers must still see their complete support inside a render band's padding.
        var availablePadding = radius - maximumRadius + 2 / step;
        if (availablePadding < 1) return;
        var spacing = availablePadding >= 3 ? 4 : 2;
        var minRadius = Math.Max(12, radius * .18f);
        if (maximumRadius < minRadius) return;
        int Offset(double origin) => (spacing - GridPhase(origin, step, spacing)) % spacing;
        var left = Offset(x0);
        var top = Offset(y0);
        if (left >= source.Width || top >= source.Height) return;
        var output = new Grid(left, top, (source.Width - 1 - left) / spacing + 1, (source.Height - 1 - top) / spacing + 1, spacing);

        void FillRow(int row)
        {
            var y = top + row * spacing;
            for (var col = 0; col < output.Width; col++)
            {
                var x = left + col * spacing;
                var center = samples[y * source.Width + x];
                if (center.Highlight <= 0 || center.Radius < minRadius) continue;
                output.Points[row * output.Width + col] = (center.Radius, Integrate(x, y, center, behind: 1));
            }
        }

        if (parallel) Parallel.For(0, output.Height, FillRow);
        else for (var row = 0; row < output.Height; row++) FillRow(row);
        grid = output;
    }

    internal PixelValue Gather(int x, int y, Sample center, float behind)
    {
        var sum = behind == 1 ? Interpolate(x, y, center) : default;
        if (sum.Weight <= 0) sum = Integrate(x, y, center, behind);

        // Retain the source in and around focus. Far out of focus, the explicit center
        // tap would otherwise show through as a sharp copy over the integrated blur.
        var centerStrength = 1 - .9f * SceneDepthSampler.Smooth(.28f, .62f, center.Radius / radius)
            * SceneDepthSampler.Smooth(3, 12, center.Radius);
        sum = Read(x, y, Share(center.Radius) * center.Highlight * centerStrength).Add(sum, sampleDensity);
        var result = sum.Color / sum.Weight;
        return new(result.X, result.Y, result.Z, result.W);
    }

    private Sum Interpolate(int x, int y, Sample center)
    {
        if (grid is not { } cache || x < cache.Left || y < cache.Top) return default;
        var col = (x - cache.Left) / cache.Spacing;
        var row = (y - cache.Top) / cache.Spacing;
        if (col + 1 >= cache.Width || row + 1 >= cache.Height) return default;
        var pos = row * cache.Width + col;
        var a = cache.Points[pos];
        var b = cache.Points[pos + 1];
        var c = cache.Points[pos + cache.Width];
        var d = cache.Points[pos + cache.Width + 1];
        var radiusTolerance = center.Radius * .08f;
        if (Math.Abs(center.Radius - a.Radius) > radiusTolerance ||
            Math.Abs(center.Radius - b.Radius) > radiusTolerance ||
            Math.Abs(center.Radius - c.Radius) > radiusTolerance ||
            Math.Abs(center.Radius - d.Radius) > radiusTolerance) return default;
        var fx = (x - cache.Left - col * cache.Spacing) / (float)cache.Spacing;
        var fy = (y - cache.Top - row * cache.Spacing) / (float)cache.Spacing;
        return default(Sum).Add(a.Integral, (1 - fx) * (1 - fy)).Add(b.Integral, fx * (1 - fy))
            .Add(c.Integral, (1 - fx) * fy).Add(d.Integral, fx * fy);
    }

    private Sum Integrate(int x, int y, Sample center, float behind)
    {
        var levelIndex = levels.Length - 1;
        var size = levels[levelIndex].Size;
        var centerWeightRadius = Math.Max(cell, center.Radius);
        var centerShare = Share(centerWeightRadius);
        var depthLimit = center.Depth + 1e-4f;
        var sum = default(Sum);
        for (var row = (Math.Max(0, y - reach) + blockOffsetY) / size;
             row <= (Math.Min(source.Height - 1, y + reach) + blockOffsetY) / size; row++)
        for (var col = (Math.Max(0, x - reach) + blockOffsetX) / size;
             col <= (Math.Min(source.Width - 1, x + reach) + blockOffsetX) / size; col++)
            Accumulate(levelIndex, col, row, x, y, centerWeightRadius, centerShare, depthLimit, behind, ref sum);
        return sum;
    }

    private void Accumulate(int levelIndex, int col, int row, int x, int y, float centerWeightRadius, float centerShare,
        float depthLimit, float behind, ref Sum sum)
    {
        var level = levels[levelIndex];
        ref readonly var block = ref level.Blocks[row * level.Width + col];
        if (block.Unweighted.Weight == 0 || behind == 0 && block.Nearest > depthLimit) return;

        var left = Math.Max(col * level.Size - blockOffsetX, 0);
        var top = Math.Max(row * level.Size - blockOffsetY, 0);
        var right = Math.Min((col + 1) * level.Size - blockOffsetX, source.Width) - 1;
        var bottom = Math.Min((row + 1) * level.Size - blockOffsetY, source.Height) - 1;
        var dx = x - Math.Clamp(x, left, right);
        var dy = y - Math.Clamp(y, top, bottom);
        if (dx * dx + dy * dy > block.MaxRadius * block.MaxRadius) return;

        var uniformVisibility = behind == 1 || block.Farthest <= depthLimit || block.Nearest > depthLimit;
        if (uniformVisibility)
        {
            var farX = Math.Max(Math.Abs(x - left), Math.Abs(x - right));
            var farY = Math.Max(Math.Abs(y - top), Math.Abs(y - bottom));
            if (farX * farX + farY * farY <= block.FullRadiusSquared &&
                block.MinRadius >= 3 * level.Size && block.MaxRadius - block.MinRadius <= .12f * block.MinRadius &&
                block.MaxBrightness - block.MinBrightness <= .2f)
            {
                var visibility = block.Nearest > depthLimit ? behind : 1;
                var centerX = (left + right) * .5f - x;
                var centerY = (top + bottom) * .5f - y;
                var width = right - left + 1;
                var height = bottom - top + 1;
                var meanDistanceSquared = centerX * centerX + centerY * centerY + (width * width + height * height - 2) / 12f;
                var meanRadius = (block.MinRadius + block.MaxRadius) * .5f;
                var gaussian = Gaussian(meanDistanceSquared / (meanRadius * meanRadius));
                if (block.MaxRadius <= centerWeightRadius)
                {
                    sum = sum.Add(block.Unweighted, visibility * centerShare * gaussian);
                    return;
                }
                if (block.MinRadius >= centerWeightRadius || centerWeightRadius == cell)
                {
                    sum = sum.Add(block.BySourceRadius, visibility * gaussian);
                    return;
                }
            }
        }

        if (levelIndex > 0)
        {
            var children = levels[levelIndex - 1];
            for (var childRow = row * 2; childRow < Math.Min(row * 2 + 2, children.Height); childRow++)
            for (var childCol = col * 2; childCol < Math.Min(col * 2 + 2, children.Width); childCol++)
                Accumulate(levelIndex - 1, childCol, childRow, x, y, centerWeightRadius, centerShare, depthLimit, behind, ref sum);
            return;
        }

        for (var sy = top; sy <= bottom; sy++)
        {
            var offsetY = sy - y;
            var index = sy * source.Width + left;
            for (var sx = left; sx <= right; sx++, index++)
            {
                ref readonly var sample = ref samples[index];
                var offsetX = sx - x;
                var distanceSquared = offsetX * offsetX + offsetY * offsetY;
                if (sample.Highlight <= 0 || distanceSquared > sample.RadiusSquared) continue;
                var visibility = sample.Depth > depthLimit ? behind : 1;
                var weight = visibility * Math.Min(centerShare, sourceShare[index])
                    * sample.Highlight * sample.AreaScale * sample.Coverage(distanceSquared);
                if (weight > 0) sum = sum.Add(Read(sx, sy, weight), 1);
            }
        }
    }
}
