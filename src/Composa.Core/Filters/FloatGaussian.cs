using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

/// <summary>Full float RGB blur. Skia image-filter intermediates may quantize to eight bits even on a float canvas.</summary>
internal static unsafe class FloatGaussian
{
    internal static void ApplyInPlace(SKBitmap bitmap, double sigma, bool clamp = true)
    {
        if (sigma <= 0) return;
        using var temporary = Pixels.NewLike(bitmap);
        if (sigma <= 2)
        {
            var radius = Math.Max(1, (int)Math.Ceiling(3 * sigma));
            var kernel = Enumerable.Range(-radius, radius * 2 + 1).Select(x => Math.Exp(-x * x / (2 * sigma * sigma))).ToArray();
            var sum = kernel.Sum();
            for (var i = 0; i < kernel.Length; i++) kernel[i] /= sum;
            Filter(bitmap, temporary, radius, kernel, clamp);
        }
        else
        {
            Span<int> radii = stackalloc int[3];
            BoxRadii(sigma, radii);
            if (GpuAcceleration.TryBlur(bitmap, temporary, radii, clamp))
                temporary.GetPixelSpan().CopyTo(bitmap.GetPixelSpan());
            else
                ApplyBoxes(bitmap, temporary, radii, clamp);
        }
        Pixels.Invalidate(bitmap);
    }

    private static void BoxRadii(double sigma, Span<int> radii)
    {
        // Three odd-width box convolutions approximate a Gaussian with the requested variance, in O(pixels).
        // The sum of their radii stays inside the renderer's three-sigma halo.
        var ideal = Math.Sqrt(4 * sigma * sigma + 1);
        var lower = (int)Math.Floor(ideal);
        if ((lower & 1) == 0) lower--;
        var upper = lower + 2;
        var lowerVariance = (lower * (double)lower - 1) / 12;
        var upperVariance = (upper * (double)upper - 1) / 12;
        var lowerCount = Math.Clamp((int)Math.Round((3 * upperVariance - sigma * sigma) / (upperVariance - lowerVariance)), 0, 3);
        for (var i = 0; i < radii.Length; i++)
            radii[i] = ((i < lowerCount ? lower : upper) - 1) / 2;
    }

    internal static void ApplyBoxes(SKBitmap bitmap, SKBitmap temporary, ReadOnlySpan<int> radii, bool clamp)
    {
        foreach (var radius in radii) Filter(bitmap, temporary, radius, null, clamp);
    }

    private static void Filter(SKBitmap image, SKBitmap temporary, int radius, double[]? kernel, bool clamp)
    {
        int w = image.Width, h = image.Height;
        var pixels = (Vector4*)image.GetPixels();
        var scratch = (Vector4*)temporary.GetPixels();
        int stride = image.RowBytes / 16, scratchStride = temporary.RowBytes / 16;
        FilterExecution.For(0, h, y => Row(pixels + y * stride, scratch + y * scratchStride, w, radius, kernel, clamp));

        const int block = 32;
        FilterExecution.For(0, (w + block - 1) / block, band =>
        {
            int left = band * block, count = Math.Min(block, w - left);
            var strip = ArrayPool<Vector4>.Shared.Rent(2 * count * h);
            try
            {
                fixed (Vector4* columns = strip)
                {
                    var filtered = columns + count * h;
                    for (var top = 0; top < h; top += block)
                    for (var x = 0; x < count; x++)
                    for (var y = top; y < Math.Min(h, top + block); y++)
                        columns[x * h + y] = scratch[y * scratchStride + left + x];
                    for (var x = 0; x < count; x++)
                        Row(columns + x * h, filtered + x * h, h, radius, kernel, clamp);
                    for (var top = 0; top < h; top += block)
                    for (var y = top; y < Math.Min(h, top + block); y++)
                    for (var x = 0; x < count; x++)
                        pixels[y * stride + left + x] = filtered[x * h + y];
                }
            }
            finally { ArrayPool<Vector4>.Shared.Return(strip); }
        });
        GC.KeepAlive(image);
        GC.KeepAlive(temporary);
    }

    private static void Row(Vector4* input, Vector4* output, int length, int radius, double[]? kernel, bool clamp)
    {
        Vector4 Edge(int index) => (uint)index < length ? input[index] : clamp ? input[Math.Clamp(index, 0, length - 1)] : default;
        static Vector4 Premul(Vector4 p) => Vector4.Clamp(p, Vector4.Zero, new Vector4(Math.Clamp(p.W, 0, 1)));

        var first = Math.Min(radius, length);
        if (kernel != null)
        {
            var last = Math.Max(first, length - radius);
            void ConvolveEdge(int x)
            {
                var sum = Vector4.Zero;
                for (var k = -radius; k <= radius; k++) sum += Edge(x + k) * (float)kernel[k + radius];
                output[x] = Premul(sum);
            }

            for (var x = 0; x < first; x++) ConvolveEdge(x);
            for (var x = first; x < last; x++)
            {
                var sum = Vector4.Zero;
                for (var k = -radius; k <= radius; k++) sum += input[x + k] * (float)kernel[k + radius];
                output[x] = Premul(sum);
            }
            for (var x = last; x < length; x++) ConvolveEdge(x);
            return;
        }

        // The running sum needs extra precision across long rows. Match the OpenCL double4 kernel.
        static Vector256<double> Wide(Vector4 v) =>
            Vector256.Create((double)v.X, (double)v.Y, (double)v.Z, (double)v.W);
        var total = Vector256<double>.Zero;
        for (var k = -radius; k <= radius; k++) total += Wide(Edge(k));
        var divisor = Vector256.Create((double)(2 * radius + 1));
        void WriteAverage(int x)
        {
            var avg = total / divisor;
            output[x] = Premul(new((float)avg[0], (float)avg[1], (float)avg[2], (float)avg[3]));
        }
        void BoxEdge(int x)
        {
            WriteAverage(x);
            total += Wide(Edge(x + radius + 1)) - Wide(Edge(x - radius));
        }

        var middleEnd = Math.Max(first, length - radius - 1);
        for (var x = 0; x < first; x++) BoxEdge(x);
        for (var x = first; x < middleEnd; x++)
        {
            WriteAverage(x);
            total += Wide(input[x + radius + 1]) - Wide(input[x - radius]);
        }
        for (var x = middleEnd; x < length; x++) BoxEdge(x);
    }
}
