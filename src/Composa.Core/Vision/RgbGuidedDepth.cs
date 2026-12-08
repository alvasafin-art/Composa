using System.Numerics;
using Composa.Rendering;
using Composa.Model;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>RGB-guided sampling of measured depth layers near a depth discontinuity.</summary>
internal sealed class RgbGuidedDepth
{
    private readonly PixelBuffer colors;
    private readonly int width, height, columns, rows;
    private readonly float[] depths;
    private readonly Vector3[] anchors;
    private readonly bool[] edges;
    private const int Radius = 2;

    public RgbGuidedDepth(SKBitmap image, MoGeMap map, CancellationToken cancellation)
    {
        colors = new(image);
        width = image.Width;
        height = image.Height;
        columns = map.Width;
        rows = map.Height;
        depths = map.Depth;
        anchors = new Vector3[depths.Length];
        edges = new bool[depths.Length];
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = cancellation }, y =>
        {
            for (var x = 0; x < columns; x++)
            {
                var i = y * columns + x;
                anchors[i] = PlateColor(colors, width, height, columns, rows, x, y);
                var z = depths[i];
                var valid = Valid(z);
                for (var row = Math.Max(0, y - Radius); row <= Math.Min(rows - 1, y + Radius) && !edges[i]; row++)
                    for (var column = Math.Max(0, x - Radius); column <= Math.Min(columns - 1, x + Radius); column++)
                    {
                        var other = depths[row * columns + column];
                        if (Valid(other) != valid || valid && MathF.Abs(other - z) > .10f * MathF.Min(other, z))
                        {
                            edges[i] = true;
                            break;
                        }
                    }
            }
        });
    }

    private static bool Valid(float value) => value > 0 && float.IsFinite(value);

    public float At(MoGeMap map, float u, float v)
    {
        var sx = u * columns - .5f;
        var sy = v * rows - .5f;
        var x = Math.Clamp((int)(sx + .5f), 0, columns - 1);
        var y = Math.Clamp((int)(sy + .5f), 0, rows - 1);
        var center = y * columns + x;
        var sampled = SceneCameraProjection.SampleDepth(map, u, v);
        var original = Valid(sampled) ? sampled : 0;
        if (!edges[center]) return original;
        var pixel = colors.Read(Math.Clamp((int)(u * width), 0, width - 1), Math.Clamp((int)(v * height), 0, height - 1));
        if (pixel.A < .5f) return original;
        var color = Rgb(pixel);
        var closest = float.PositiveInfinity;
        var matchingDepth = original;
        for (var row = Math.Max(0, y - Radius); row <= Math.Min(rows - 1, y + Radius); row++)
        for (var column = Math.Max(0, x - Radius); column <= Math.Min(columns - 1, x + Radius); column++)
        {
            var i = row * columns + column;
            var candidate = depths[i];
            // A sky-coloured pixel can select the missing-depth side of an edge.
            if (!Valid(candidate) && candidate != 0 && !float.IsPositiveInfinity(candidate)) continue;
            var dx = sx - column;
            var dy = sy - row;
            // Minimize the negative log of the joint bilateral weight.
            var distance = Vector3.DistanceSquared(anchors[i], color) + .008f * (dx * dx + dy * dy);
            if (distance >= closest) continue;
            closest = distance;
            matchingDepth = Valid(candidate) ? candidate : 0;
        }
        return matchingDepth;
    }

    internal static Vector3 Rgb(PixelValue pixel)
    {
        var color = pixel.Straight;
        return new(color.R, color.G, color.B);
    }

    internal static Vector3 PlateColor(PixelBuffer pixels, int width, int height, int columns, int rows, int column, int row)
    {
        var stepX = width / (float)columns;
        var stepY = height / (float)rows;
        if (stepX < 2 && stepY < 2)
            return Read(.5f, .5f);
        // One pixel at the cell center can lie inside a hole that the model never saw.
        // Sample both sides of the center and use the robust color of the cell.
        var center = Read(.5f, .5f);
        var a = Read(.14f, .14f);
        var b = Read(.86f, .14f);
        var c = Read(.14f, .86f);
        var d = Read(.86f, .86f);
        return new(Median(center.X, a.X, b.X, c.X, d.X), Median(center.Y, a.Y, b.Y, c.Y, d.Y),
            Median(center.Z, a.Z, b.Z, c.Z, d.Z));

        Vector3 Read(float dx, float dy) => Rgb(pixels.Read(
            Math.Min(width - 1, (int)((column + dx) * stepX)), Math.Min(height - 1, (int)((row + dy) * stepY))));

        static float Median(float a, float b, float c, float d, float e)
        {
            Span<float> values = [a, b, c, d, e];
            values.Sort();
            return values[2];
        }
    }

    internal static (float Coverage, float Near, float Far, Vector3 FarColor, float Confidence) Layers(
        float sx, float sy, int columns, int rows, float[] depths, Vector3[] anchors, Vector3 color, float cut)
    {
        var x = Math.Clamp((int)(sx + .5f), 0, columns - 1);
        var y = Math.Clamp((int)(sy + .5f), 0, rows - 1);
        float near = 0, far = 0, nearWeight = 0, farWeight = 0;
        var farColor = Vector3.Zero;
        var bestNear = float.PositiveInfinity;
        var bestFar = float.PositiveInfinity;
        for (var row = Math.Max(0, y - Radius); row <= Math.Min(rows - 1, y + Radius); row++)
        for (var column = Math.Max(0, x - Radius); column <= Math.Min(columns - 1, x + Radius); column++)
        {
            var i = row * columns + column;
            var z = depths[i];
            if (!float.IsFinite(z)) continue;
            var dx = sx - column;
            var dy = sy - row;
            var difference = Vector3.DistanceSquared(anchors[i], color);
            var weight = MathF.Exp(-(difference + .009f * (dx * dx + dy * dy)) / .017f);
            if (z <= cut)
            {
                near += z * weight;
                nearWeight += weight;
                bestNear = MathF.Min(bestNear, difference);
            }
            else
            {
                far += z * weight;
                farWeight += weight;
                farColor += anchors[i] * weight;
                bestFar = MathF.Min(bestFar, difference);
            }
        }

        if (!(nearWeight > 1e-8f && farWeight > 1e-8f)) return default;
        var confidence = SceneDepthSampler.Smooth(.012f, .10f, MathF.Abs(bestNear - bestFar)) *
            (1 - SceneDepthSampler.Smooth(.014f, .055f, MathF.Min(bestNear, bestFar)));
        return (nearWeight / (nearWeight + farWeight), near / nearWeight, far / farWeight, farColor / farWeight, confidence);
    }
}
