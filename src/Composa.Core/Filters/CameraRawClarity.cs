using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Composa.Filters;

public static unsafe partial class CameraRawPixels
{
    private static readonly double[] ByteUnit = Enumerable.Range(0, 256).Select(i => i / 255d).ToArray();
    private static readonly double[] LumaRed = ByteUnit.Select(v => .2126 * v).ToArray();
    private static readonly double[] LumaGreen = ByteUnit.Select(v => .7152 * v).ToArray();
    private static readonly double[] LumaBlue = ByteUnit.Select(v => .0722 * v).ToArray();

    // With Clarity alone, blur each luma row as it is read, then write the grade while producing
    // the vertical average. The two float rounding points and double running sums match BoxBlur.
    private static void ApplyClarity(byte* pixels, int width, int height, int stride, bool floating,
        int radius, double strength, CancellationToken cancellation)
    {
        using var planes = new PlanePool();
        var horizontal = planes.Rent(width * height, clear: false);
        int window = 2 * radius + 1;
        int bytes = floating ? 16 : 4;
        const int rowsPerJob = 32;
        ForRows((height + rowsPerJob - 1) / rowsPerJob, block =>
        {
            var luma = ArrayPool<float>.Shared.Rent(width);
            try
            {
                int end = Math.Min(height, (block + 1) * rowsPerJob);
                for (int y = block * rowsPerJob; y < end; y++)
                {
                    var row = pixels + (long)y * stride;
                    for (int x = 0; x < width; x++, row += bytes)
                        luma[x] = LumaAt(row, floating);

                    BlurLumaRow(luma.AsSpan(0, width), horizontal.AsSpan(y * width, width), radius, window);
                }
            }
            finally { ArrayPool<float>.Shared.Return(luma); }
        }, cancellation);

        const int columns = 96;
        ForRows((width + columns - 1) / columns, block =>
        {
            int left = block * columns;
            int count = Math.Min(columns, width - left);
            Span<double> sums = stackalloc double[columns];
            Span<float> blurred = stackalloc float[count];
            sums.Clear();
            for (int k = -radius; k <= radius; k++)
            {
                int offset = ClampedIndex(k, height) * width + left;
                for (int x = 0; x < count; x++) sums[x] += horizontal[offset + x];
            }

            for (int y = 0; y < height; y++)
            {
                var row = pixels + (long)y * stride + left * bytes;
                int incoming = ClampedIndex(y + radius + 1, height) * width + left;
                int outgoing = ClampedIndex(y - radius, height) * width + left;
                BlurLumaColumnRow(horizontal.AsSpan(incoming, count), horizontal.AsSpan(outgoing, count), sums, blurred, window);
                for (int x = 0; x < count; x++, row += bytes)
                    WriteClarity(row, floating, blurred[x], strength);
            }
        }, cancellation);
    }

    private static void ApplyCachedClarity(byte* pixels, int width, int height, int stride, bool floating,
        int radius, double strength, DraftCache cache, CancellationToken cancellation)
    {
        using var planes = new PlanePool();
        var blurred = cache.Blur(false, radius, () =>
        {
            var luma = cache.Luma(() => LumaPlane(planes, pixels, width, height, stride, floating, owned: true, cancellation));
            var result = GC.AllocateUninitializedArray<float>(width * height);
            BoxBlur(luma, result, width, height, radius, cancellation);
            return result;
        });
        int bytes = floating ? 16 : 4;
        ForRows(height, y =>
        {
            var row = pixels + (long)y * stride;
            int offset = y * width;
            for (int x = 0; x < width; x++, row += bytes)
                WriteClarity(row, floating, blurred[offset + x], strength);
        }, cancellation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteClarity(byte* pixel, bool floating, float blurred, double strength)
    {
        if (Alpha(pixel, floating) == 0) return;
        if (!floating && pixel[3] == 255)
        {
            double tone = LumaRed[pixel[0]] + LumaGreen[pixel[1]] + LumaBlue[pixel[2]];
            double r = ByteUnit[pixel[0]], g = ByteUnit[pixel[1]], b = ByteUnit[pixel[2]];
            ApplyClarityPixel(ref r, ref g, ref b, tone, blurred, strength);
            pixel[0] = (byte)Math.Round(r * 255);
            pixel[1] = (byte)Math.Round(g * 255);
            pixel[2] = (byte)Math.Round(b * 255);
        }
        else
        {
            Read(pixel, floating, out var r, out var g, out var b);
            ApplyClarityPixel(ref r, ref g, ref b, Rec709(r, g, b), blurred, strength);
            Write(pixel, r, g, b, floating);
        }
    }

    private static void BlurLumaRow(ReadOnlySpan<float> input, Span<float> output, int radius, int window)
    {
        int width = input.Length;
        double sum = 0;
        for (int k = -radius; k <= radius; k++) sum += input[ClampedIndex(k, width)];
        int x = 0;
        for (; x < Math.Min(radius, width); x++)
        {
            output[x] = (float)(sum / window);
            sum += input[ClampedIndex(x + radius + 1, width)];
            sum -= input[0];
        }
        for (; x < width - radius - 1; x++)
        {
            output[x] = (float)(sum / window);
            sum += input[x + radius + 1];
            sum -= input[x - radius];
        }
        for (; x < width; x++)
        {
            output[x] = (float)(sum / window);
            sum += input[^1];
            sum -= input[x - radius];
        }
    }

    // Keep the rounding and the add-then-subtract order of each independent running sum.
    private static void BlurLumaColumnRow(ReadOnlySpan<float> incoming, ReadOnlySpan<float> outgoing,
        Span<double> sums, Span<float> output, int window)
    {
        int x = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var divisor = new Vector<double>(window);
            int half = Vector<double>.Count;
            for (; x <= output.Length - Vector<float>.Count; x += Vector<float>.Count)
            {
                var low = new Vector<double>(sums[x..]);
                var high = new Vector<double>(sums[(x + half)..]);
                Vector.Narrow(low / divisor, high / divisor).CopyTo(output[x..]);
                Vector.Widen(new Vector<float>(incoming[x..]), out var addLow, out var addHigh);
                Vector.Widen(new Vector<float>(outgoing[x..]), out var subtractLow, out var subtractHigh);
                (low + addLow - subtractLow).CopyTo(sums[x..]);
                (high + addHigh - subtractHigh).CopyTo(sums[(x + half)..]);
            }
        }
        for (; x < output.Length; x++)
        {
            output[x] = (float)(sums[x] / window);
            sums[x] += incoming[x];
            sums[x] -= outgoing[x];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LumaAt(byte* pixel, bool floating)
    {
        if (!floating && pixel[3] == 255)
            return (float)(LumaRed[pixel[0]] + LumaGreen[pixel[1]] + LumaBlue[pixel[2]]);
        Read(pixel, floating, out var r, out var g, out var b);
        return (float)Rec709(r, g, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyClarityPixel(ref double r, ref double g, ref double b, double tone, float blurred, double strength)
    {
        double delta = strength * (tone - blurred);
        if (delta != 0) ScaleLuminance(ref r, ref g, ref b, tone + delta, tone);
    }
}
