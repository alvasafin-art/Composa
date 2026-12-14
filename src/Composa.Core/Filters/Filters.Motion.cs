using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

public static unsafe partial class ImageFilters
{
    private readonly record struct MotionTap(int X, int Y, float Weight);

    internal static (SKBitmap Result, int GrowX, int GrowY) MotionBlur(SKBitmap source, double distance, double angle, bool clamp)
    {
        var length = Math.Max(1, (int)Math.Round(distance));
        var radians = angle * Math.PI / 180;
        double dx = Math.Cos(radians), dy = -Math.Sin(radians);
        int padX = clamp ? 0 : (int)Math.Ceiling(Math.Abs(dx) * length / 2) + 1;
        int padY = clamp ? 0 : (int)Math.Ceiling(Math.Abs(dy) * length / 2) + 1;
        var result = Pixels.NewLike(source, source.Width + padX * 2, source.Height + padY * 2);
        try
        {
            if (!clamp) result.Erase(SKColors.Transparent);
            if (Math.Abs(dy) < 1e-12) MotionAxis(source, result, padX, padY, length, clamp, horizontal: true);
            else if (Math.Abs(dx) < 1e-12) MotionAxis(source, result, padX, padY, length, clamp, horizontal: false);
            else if (length > 128 && (long)result.Width * result.Height >= 250_000)
                MotionShear(source, result, padX, padY, length, dx, dy, clamp);
            else MotionOblique(source, result, padX, padY, MotionTaps(length, dx, dy), clamp);
            return (result, padX, padY);
        }
        catch { result.Dispose(); throw; }
    }

    // Integrate the distance spent in every pixel cell, including fractional endpoints. The resulting
    // line stays connected at long distances and at arbitrary angles with no sampling-count cutoff.
    private static MotionTap[] MotionTaps(int length, double dx, double dy)
    {
        var half = length / 2d;
        var cuts = new List<double> { -half, half };
        void Split(double v)
        {
            v = Math.Abs(v);
            for (var step = .5; step < half * v; step++)
            {
                cuts.Add(-step / v);
                cuts.Add(step / v);
            }
        }
        Split(dx); Split(dy);
        cuts.Sort();
        var taps = new List<MotionTap>(cuts.Count - 1);
        for (var i = 1; i < cuts.Count; i++)
        {
            var duration = cuts[i] - cuts[i - 1];
            if (duration <= 1e-10) continue;
            var middle = (cuts[i] + cuts[i - 1]) / 2;
            taps.Add(new((int)Math.Round(dx * middle), (int)Math.Round(dy * middle), (float)(duration / length)));
        }
        return taps.ToArray();
    }

    private static void MotionAxis(SKBitmap source, SKBitmap result, int padX, int padY, int length, bool clamp, bool horizontal)
    {
        var input = new PixelBuffer(source);
        var output = new PixelBuffer(result);
        int extent = horizontal ? source.Width : source.Height;
        int lineCount = horizontal ? source.Height : source.Width;
        int pad = horizontal ? padX : padY;
        int border = horizontal ? padY : padX;
        int radius = (length - 1) / 2;
        bool halfEnds = (length & 1) == 0;
        var divisor = 1d / length;
        FilterExecution.For(0, lineCount, line =>
        {
            PixelValue Read(int position)
            {
                if (clamp) position = Math.Clamp(position, 0, extent - 1);
                else if ((uint)position >= (uint)extent) return default;
                return horizontal ? input.Read(position, line) : input.Read(line, position);
            }
            // Use double sums so a rolling result does not accumulate float error along a long line.
            var sum = Vector256<double>.Zero;
            for (var i = -pad - radius; i <= -pad + radius; i++) sum += Wide(Read(i));
            for (var position = -pad; position < extent + pad; position++)
            {
                var value = halfEnds ? sum + (Wide(Read(position - radius - 1)) + Wide(Read(position + radius + 1))) * .5 : sum;
                value *= divisor;
                var pixel = new PixelValue((float)value.GetElement(0), (float)value.GetElement(1), (float)value.GetElement(2), (float)value.GetElement(3));
                if (horizontal) output.Write(position + pad, line + border, pixel);
                else output.Write(line + border, position + pad, pixel);
                sum += Wide(Read(position + radius + 1)) - Wide(Read(position - radius));
            }
        });

        static Vector256<double> Wide(PixelValue value) => Vector256.Create((double)value.R, value.G, value.B, value.A);
    }

    private static void MotionOblique(SKBitmap source, SKBitmap result, int padX, int padY, MotionTap[] taps, bool clamp)
    {
        var pixels = (byte*)source.GetPixels();
        var destination = (byte*)result.GetPixels();
        int sourceWidth = source.Width, sourceHeight = source.Height, stride = source.RowBytes, targetStride = result.RowBytes;
        bool floating = source.ColorType == SKColorType.RgbaF32;
        int pixelSize = source.BytesPerPixel;
        int begin = Math.Clamp(padX - taps.Min(tap => tap.X), 0, result.Width);
        int end = Math.Clamp(padX + sourceWidth - taps.Max(tap => tap.X), begin, result.Width);
        var weights = taps.Select(tap => Vector256.Create(tap.Weight)).ToArray();
        FilterExecution.For(0, result.Height, y =>
        {
            byte** rows = stackalloc byte*[taps.Length];
            int count = 0;
            for (var i = 0; i < taps.Length; i++)
            {
                var sy = y - padY + taps[i].Y;
                if (clamp) sy = Math.Clamp(sy, 0, sourceHeight - 1);
                rows[i] = (uint)sy < (uint)sourceHeight ? pixels + (long)sy * stride : null;
                if (rows[i] != null) count++;
            }
            if (count == 0) return;
            var target = destination + (long)y * targetStride;
            int x = 0;
            if (floating && Fma.IsSupported && end - begin >= 8)
            {
                for (; x < begin; x++) Edge(x);
                x = MotionFloatInterior(rows, taps, weights, padX, (float*)target, x, end);
            }
            if (Vector256.IsHardwareAccelerated && (floating || Avx2.IsSupported && Sse41.IsSupported) && end - x >= 2)
            {
                for (; x < begin; x++) Edge(x);
                for (; x + 1 < end; x += 2)
                {
                    var sum = Vector256<float>.Zero;
                    for (var i = 0; i < taps.Length; i++)
                    {
                        var row = rows[i];
                        if (row == null) continue;
                        var address = row + (x - padX + taps[i].X) * pixelSize;
                        var data = floating ? Vector256.Load((float*)address) : ReadMotionBytes(address);
                        sum = Fma.IsSupported ? Fma.MultiplyAdd(data, weights[i], sum) : sum + data * weights[i];
                    }
                    if (floating) Vector256.Min(sum, Vector256.Create(1f)).Store((float*)(target + x * pixelSize));
                    else WriteMotionBytes(target + x * pixelSize, sum);
                }
            }
            for (; x < result.Width; x++) Edge(x);

            void Edge(int column)
            {
                var sum = Vector128<float>.Zero;
                for (var i = 0; i < taps.Length; i++)
                {
                    var row = rows[i];
                    if (row == null) continue;
                    var sx = column - padX + taps[i].X;
                    if (clamp) sx = Math.Clamp(sx, 0, sourceWidth - 1);
                    else if ((uint)sx >= (uint)sourceWidth) continue;
                    var address = row + sx * pixelSize;
                    var value = floating ? Vector128.Load((float*)address) : Vector128.Create((float)address[0], address[1], address[2], address[3]);
                    sum += value * taps[i].Weight;
                }
                var output = target + column * pixelSize;
                if (floating) Vector128.Min(sum, Vector128.Create(1f)).Store((float*)output);
                else for (var c = 0; c < 4; c++) output[c] = (byte)Math.Min(255, (int)(sum.GetElement(c) + .5f));
            }
        });
        GC.KeepAlive(source);
        GC.KeepAlive(result);
    }

    private static int MotionFloatInterior(byte** rows, MotionTap[] taps, Vector256<float>[] weights, int padX, float* target, int start, int end)
    {
        float** sources = stackalloc float*[taps.Length];
        Vector256<float>* gains = stackalloc Vector256<float>[taps.Length];
        int count = 0;
        for (var i = 0; i < taps.Length; i++)
        {
            if (rows[i] == null) continue;
            sources[count] = (float*)rows[i] + (taps[i].X - padX) * 4;
            gains[count] = weights[i];
            count++;
        }
        var maximum = Vector256.Create(1f);
        var x = start;
        for (; x + 7 < end; x += 8)
        {
            var first = Vector256<float>.Zero;
            var second = Vector256<float>.Zero;
            var third = Vector256<float>.Zero;
            var fourth = Vector256<float>.Zero;
            for (var i = 0; i < count; i++)
            {
                var input = sources[i] + x * 4;
                var gain = gains[i];
                first = Fma.MultiplyAdd(Vector256.Load(input), gain, first);
                second = Fma.MultiplyAdd(Vector256.Load(input + 8), gain, second);
                third = Fma.MultiplyAdd(Vector256.Load(input + 16), gain, third);
                fourth = Fma.MultiplyAdd(Vector256.Load(input + 24), gain, fourth);
            }
            var output = target + x * 4;
            Vector256.Min(first, maximum).Store(output);
            Vector256.Min(second, maximum).Store(output + 8);
            Vector256.Min(third, maximum).Store(output + 16);
            Vector256.Min(fourth, maximum).Store(output + 24);
        }
        return x;
    }

    private static Vector256<float> ReadMotionBytes(byte* address) => Avx.ConvertToVector256Single(
        Avx2.ConvertToVector256Int32(Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(address)).AsByte()));

    private static void WriteMotionBytes(byte* address, Vector256<float> sum)
    {
        var values = Avx.ConvertToVector256Int32WithTruncation(sum + Vector256.Create(.5f));
        var words = Sse41.PackUnsignedSaturate(values.GetLower(), values.GetUpper());
        var bytes = Sse2.PackUnsignedSaturate(words.AsInt16(), Vector128<short>.Zero);
        Unsafe.WriteUnaligned(address, bytes.AsUInt64().GetElement(0));
    }
}
