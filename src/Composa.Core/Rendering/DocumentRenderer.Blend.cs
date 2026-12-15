using System.Runtime.Intrinsics;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    /// <summary>Applies uniform coverage with the same two byte roundings as Skia's DstIn, DstOut and Plus.</summary>
    internal static unsafe void MixUniformBytes(SKBitmap backdrop, SKBitmap replacement, SKRectI region, byte opacity)
    {
        var destination = (byte*)backdrop.GetPixels();
        var source = (byte*)replacement.GetPixels();
        var destinationStride = backdrop.RowBytes;
        var sourceStride = replacement.RowBytes;
        var count = region.Width * 4;
        var amount = Vector128.Create((ushort)opacity);
        var remainder = Vector128.Create((ushort)(255 - opacity));
        var rounding = Vector128.Create((ushort)128);
        for (var y = region.Top; y < region.Bottom; y++)
        {
            var output = destination + y * destinationStride + region.Left * 4;
            var input = source + y * sourceStride + region.Left * 4;
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                for (; x <= count - Vector128<byte>.Count; x += Vector128<byte>.Count)
                {
                    var (beforeLow, beforeHigh) = Vector128.Widen(Vector128.Load(output + x));
                    var (afterLow, afterHigh) = Vector128.Widen(Vector128.Load(input + x));
                    Vector128.Narrow(
                        Scale(beforeLow, remainder) + Scale(afterLow, amount),
                        Scale(beforeHigh, remainder) + Scale(afterHigh, amount)).Store(output + x);
                }
            }
            for (; x < count; x++)
                output[x] = (byte)(ScaleScalar(output[x], 255 - opacity) + ScaleScalar(input[x], opacity));
        }
        GC.KeepAlive(backdrop);
        GC.KeepAlive(replacement);

        Vector128<ushort> Scale(Vector128<ushort> value, Vector128<ushort> alpha)
        {
            var product = value * alpha + rounding;
            return (product + (product >> 8)) >> 8;
        }
        static int ScaleScalar(int value, int alpha)
        {
            var product = value * alpha + 128;
            return (product + (product >> 8)) >> 8;
        }
    }
}
