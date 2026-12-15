using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Composa.Filters;

public static unsafe partial class CameraRawPixels
{
    private static readonly double[] ByteUnit = Enumerable.Range(0, 256).Select(i => i / 255d).ToArray();
    private static readonly double[] LumaRed = ByteUnit.Select(v => .2126 * v).ToArray();
    private static readonly double[] LumaGreen = ByteUnit.Select(v => .7152 * v).ToArray();
    private static readonly double[] LumaBlue = ByteUnit.Select(v => .0722 * v).ToArray();

    private static bool AllOpaque(byte* pixels, int width, int height, int stride, CancellationToken cancellation)
    {
        int translucent = 0;
        const int rows = 32;
        ForRows((height + rows - 1) / rows, block =>
        {
            if (Volatile.Read(ref translucent) != 0) return;
            int end = Math.Min(height, (block + 1) * rows);
            for (int y = block * rows; y < end; y++)
            {
                var row = pixels + (long)y * stride;
                int x = 0;
                if (Sse2.IsSupported)
                {
                    var alpha = Vector128.Create(0xff000000u);
                    for (; x <= width - 4; x += 4)
                    {
                        var values = Sse2.And(Sse2.LoadVector128((uint*)(row + x * 4)), alpha);
                        if (Sse2.MoveMask(Sse2.CompareEqual(values, alpha).AsByte()) == 0xffff) continue;
                        Volatile.Write(ref translucent, 1);
                        return;
                    }
                }
                for (; x < width; x++)
                {
                    if (row[x * 4 + 3] == 255) continue;
                    Volatile.Write(ref translucent, 1);
                    return;
                }
            }
        }, cancellation);
        return translucent == 0;
    }

    private static void ApplyOpaqueToneClarity(byte* source, byte* target, int width, int height, int sourceStride,
        int targetStride, int radius, double strength, (byte[] Red, byte[] Green, byte[] Blue) grade, CancellationToken cancellation)
    {
        var (red, green, blue) = grade;
        var lumaRed = red.Select(value => LumaRed[value]).ToArray();
        var lumaGreen = green.Select(value => LumaGreen[value]).ToArray();
        var lumaBlue = blue.Select(value => LumaBlue[value]).ToArray();
        int window = 2 * radius + 1;
        const int rows = 96;
        ForRows((height + rows - 1) / rows, band =>
        {
            int top = band * rows, bottom = Math.Min(height, top + rows);
            int first = Math.Max(0, top - radius), last = Math.Min(height, bottom + radius);
            using var planes = new PlanePool();
            var luma = planes.Rent(width, clear: false);
            var horizontal = planes.Rent((last - first) * width, clear: false);
            for (int y = first; y < last; y++)
            {
                var pixel = source + (long)y * sourceStride;
                for (int x = 0; x < width; x++, pixel += 4)
                    luma[x] = (float)(lumaRed[pixel[0]] + lumaGreen[pixel[1]] + lumaBlue[pixel[2]]);
                BlurLumaRow(luma.AsSpan(0, width), horizontal.AsSpan((y - first) * width, width), radius, window);
            }
            var sums = new double[width];
            // Opaque RGB8 luma has at most 24 significand bits, with the smallest
            // averaged nonzero value above 2^-19. All additions in this window are
            // exact in double, so restarting the vertical sum at this band gives
            // the same value as sliding it from the top of the image.
            for (int k = -radius; k <= radius; k++)
            {
                int offset = (ClampedIndex(top + k, height) - first) * width;
                for (int x = 0; x < width; x++) sums[x] += horizontal[offset + x];
            }
            var blurred = luma.AsSpan(0, width);
            for (int y = top; y < bottom; y++)
            {
                int incoming = Math.Min(last - 1, ClampedIndex(y + radius + 1, height));
                int outgoing = ClampedIndex(y - radius, height);
                BlurLumaColumnRow(horizontal.AsSpan((incoming - first) * width, width),
                    horizontal.AsSpan((outgoing - first) * width, width), sums, blurred, window);
                var input = source + (long)y * sourceStride;
                var output = target + (long)y * targetStride;
                for (int x = 0; x < width; x++, input += 4, output += 4)
                {
                    output[0] = red[input[0]];
                    output[1] = green[input[1]];
                    output[2] = blue[input[2]];
                    output[3] = 255;
                }
                WriteClarityRow(target + (long)y * targetStride, false, blurred, strength);
            }
        }, cancellation);
    }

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
                WriteClarityRow(row, floating, blurred, strength);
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
        ForRows(height, y =>
            WriteClarityRow(pixels + (long)y * stride, floating, blurred.AsSpan(y * width, width), strength), cancellation);
    }

    private static void WriteClarityRow(byte* pixel, bool floating, ReadOnlySpan<float> blurred, double strength)
    {
        int x = 0, size = floating ? 16 : 4;
        if (!floating && Avx2.IsSupported)
        {
            var amount = Vector256.Create(strength);
            fixed (double* unit = ByteUnit)
                for (; x <= blurred.Length - 4; x += 4, pixel += 16)
                {
                    if ((pixel[3] & pixel[7] & pixel[11] & pixel[15]) == 255 && OpaqueGroup(pixel, blurred[x..], amount, unit))
                        continue;
                    for (int lane = 0; lane < 4; lane++)
                        WriteClarity(pixel + lane * 4, false, blurred[x + lane], strength);
                }
        }
        for (; x < blurred.Length; x++, pixel += size)
            WriteClarity(pixel, floating, blurred[x], strength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool OpaqueGroup(byte* p, ReadOnlySpan<float> blurred, Vector256<double> amount, double* unit)
    {
        var packed = Sse2.LoadVector128((uint*)p);
        var mask = Vector128.Create(255u);
        var r = Avx2.GatherVector256(unit, Sse2.And(packed, mask).AsInt32(), 8);
        var g = Avx2.GatherVector256(unit, Sse2.And(Sse2.ShiftRightLogical(packed, 8), mask).AsInt32(), 8);
        var b = Avx2.GatherVector256(unit, Sse2.And(Sse2.ShiftRightLogical(packed, 16), mask).AsInt32(), 8);
        var epsilon = Vector256.Create(1e-8);
        var one = Vector256.Create(1.0);
        var zero = Vector256<double>.Zero;
        var tone = Avx.Add(Avx.Add(Avx.Multiply(r, Vector256.Create(.2126)), Avx.Multiply(g, Vector256.Create(.7152))),
            Avx.Multiply(b, Vector256.Create(.0722)));
        // Preserve the scalar neutral lift at zero and the same rounding at the byte boundary.
        if (Avx.MoveMask(Avx.CompareLessThan(tone, epsilon)) != 0) return false;
        var low = Avx.ConvertToVector256Double(Vector128.Create(blurred[0], blurred[1], blurred[2], blurred[3]));
        var delta = Avx.Multiply(amount, Avx.Subtract(tone, low));
        var target = Avx.Min(one, Avx.Max(zero, Avx.Add(tone, delta)));
        var difference = Avx.AndNot(Vector256.Create(-0.0), Avx.Subtract(target, tone));
        var changed = Avx.CompareGreaterThanOrEqual(difference, epsilon);
        var ratio = Avx.Divide(target, tone);
        var red = Encode(r, ratio, changed, one, zero).AsUInt32();
        var green = Sse2.ShiftLeftLogical(Encode(g, ratio, changed, one, zero).AsUInt32(), 8);
        var blue = Sse2.ShiftLeftLogical(Encode(b, ratio, changed, one, zero).AsUInt32(), 16);
        Sse2.Store((uint*)p, Sse2.Or(Sse2.Or(red, green), Sse2.Or(blue, Vector128.Create(0xff000000u))));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Encode(Vector256<double> color, Vector256<double> ratio, Vector256<double> changed,
        Vector256<double> one, Vector256<double> zero)
    {
        var scaled = Avx.Min(one, Avx.Max(zero, Avx.Multiply(color, ratio)));
        var value = Avx.BlendVariable(color, scaled, changed);
        return Avx.ConvertToVector128Int32WithTruncation(Avx.RoundToNearestInteger(Avx.Multiply(value, Vector256.Create(255.0))));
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
