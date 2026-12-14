using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    private readonly record struct SeedPlane(SKRectI Bounds, nint Pixels, int Stride, byte Alpha, Layer? SkiaLayer = null);

    private static readonly Vector256<byte> SeedAlpha = Vector256.Create(Vector128.Create(
        (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15));

    // The cold display and the resident backdrop are produced together. Keep the
    // exact integer source-over path narrow. Draw transformed and blended layers
    // into those same rows with the standard Skia painter.
    private static unsafe bool TrySeedIntegralBackdrop(Document document, SKBitmap target, SKBitmap backdrop,
        SKRectI area, SKPoint offset, int bandHeight, CancellationToken cancellation)
    {
        if (!Avx2.IsSupported || document.WorkingDepth != ColorDepth.Eight ||
            !document.Profile.Equals(RgbProfile.Srgb) || target.ColorType != SKColorType.Rgba8888 ||
            !RgbProfile.SameSpace(target.ColorSpace, document.Profile.Space)) return false;

        var nodes = document.Layers;
        var sources = new List<SeedPlane>(nodes.Count);
        foreach (var layer in nodes)
        {
            if (!layer.Visible || layer.Opacity <= 0) continue;
            if (layer.Pixels is not { ColorType: SKColorType.Rgba8888, AlphaType: SKAlphaType.Premul } pixels ||
                ReferenceEquals(target, pixels) ||
                !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space) ||
                layer.MaskEnabled && layer.Mask != null || layer.VectorMaskEnabled && layer.VectorMask != null) return false;
            var matrix = layer.Matrix;
            var opacity = ToByte(layer.Opacity * layer.FillOpacity);
            if (layer.Blend != BlendMode.Normal || matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY) ||
                !Whole(matrix.TransX) || !Whole(matrix.TransY) || Math.Abs(matrix.TransX) >= 1_000_000 ||
                Math.Abs(matrix.TransY) >= 1_000_000 || opacity != 255 && !GpuAcceleration.CanSeedOpacity)
            {
                sources.Add(new(default, 0, 0, 0, layer));
                continue;
            }
            sources.Add(new(SKRectI.Create((int)(matrix.TransX + offset.X), (int)(matrix.TransY + offset.Y), pixels.Width, pixels.Height),
                pixels.GetPixels(), pixels.RowBytes, opacity));
        }

        var backdropPointer = backdrop.GetPixels();
        var backdropStride = backdrop.RowBytes;
        var targetPointer = target.GetPixels();
        var targetStride = target.RowBytes;
        var top = sources[^1];
        var bands = (area.Height + bandHeight - 1) / bandHeight;
        var nativeAllocationFailed = 0;
        Parallel.For(0, bands, new ParallelOptions { CancellationToken = cancellation }, band =>
        {
            var rows = new SKRectI(0, band * bandHeight, area.Width, Math.Min(area.Height, (band + 1) * bandHeight));
            // The newly allocated backdrop is clear. Each band owns its rows,
            // including the final output copy and the top layer composited over it.
            SKSurface? native = null;
            try
            {
                for (var i = 0; i < sources.Count - 1; i++)
                {
                    var input = sources[i];
                    if (input.SkiaLayer is { } layer)
                    {
                        if (native == null)
                        {
                            var info = Pixels.ColorInfo(area.Width, rows.Height, ColorDepth.Eight, backdrop.ColorSpace);
                            native = SKSurface.Create(info, backdropPointer + (nint)((long)rows.Top * backdropStride), backdropStride);
                            if (native == null) { Volatile.Write(ref nativeAllocationFailed, 1); return; }
                            native.Canvas.Translate(0, -rows.Top);
                            native.Canvas.Translate(offset);
                        }
                        DrawPixels(layer, native.Canvas, layer.Opacity, layer.Blend, null, highPrecision: false);
                        native.Canvas.Flush();
                    }
                    else BlendSeedPlane(input, rows, backdropPointer, backdropStride);
                }
            }
            finally { native?.Dispose(); }
            for (var y = rows.Top; y < rows.Bottom; y++)
                Buffer.MemoryCopy((byte*)backdropPointer + (long)y * backdropStride, (byte*)targetPointer + (long)y * targetStride,
                    targetStride, (long)area.Width * 4);
            BlendSeedPlane(top, rows, targetPointer, targetStride);
        });
        GC.KeepAlive(document);
        GC.KeepAlive(backdrop);
        if (nativeAllocationFailed != 0) return false;
        Pixels.Invalidate(target);
        return true;
    }

    private static unsafe void BlendSeedPlane(SeedPlane layer, SKRectI area, nint destination, int stride)
    {
        var clip = SKRectI.Intersect(layer.Bounds, area);
        if (clip.IsEmpty) return;
        for (var y = clip.Top; y < clip.Bottom; y++)
        {
            var source = (byte*)layer.Pixels + (long)(y - layer.Bounds.Top) * layer.Stride + (clip.Left - layer.Bounds.Left) * 4;
            var output = (byte*)destination + (long)y * stride + clip.Left * 4;
            var width = clip.Width * 4;
            var i = 0;
            for (; i <= width - 32; i += 32)
            {
                var input = Avx.LoadVector256(source + i);
                var current = Avx.LoadVector256(output + i);
                var alphas = Avx2.Shuffle(input, SeedAlpha);
                var low = SeedOver(Avx2.UnpackLow(input, Vector256<byte>.Zero).AsUInt16(),
                    Avx2.UnpackLow(current, Vector256<byte>.Zero).AsUInt16(),
                    Avx2.UnpackLow(alphas, Vector256<byte>.Zero).AsUInt16(), layer.Alpha);
                var high = SeedOver(Avx2.UnpackHigh(input, Vector256<byte>.Zero).AsUInt16(),
                    Avx2.UnpackHigh(current, Vector256<byte>.Zero).AsUInt16(),
                    Avx2.UnpackHigh(alphas, Vector256<byte>.Zero).AsUInt16(), layer.Alpha);
                Avx.Store(output + i, Avx2.PackUnsignedSaturate(low.AsInt16(), high.AsInt16()));
            }
            for (; i < width; i += 4)
            {
                var inverse = 255 - (source[i + 3] * layer.Alpha + 255) / 256;
                for (var channel = 0; channel < 4; channel++)
                {
                    var index = i + channel;
                    var foreground = (source[index] * layer.Alpha + 255) / 256;
                    output[index] = (byte)Math.Min(255, foreground + (output[index] * inverse + 127) / 255);
                }
            }
        }
    }

    private static Vector256<ushort> SeedOver(Vector256<ushort> source, Vector256<ushort> destination,
        Vector256<ushort> alpha, byte opacity)
    {
        var full = Vector256.Create((ushort)255);
        if (opacity != 255)
        {
            var scale = Vector256.Create((ushort)opacity);
            source = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(source, scale), full), 8);
            alpha = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(alpha, scale), full), 8);
        }
        var faded = Avx2.Add(Avx2.MultiplyLow(destination, Avx2.Subtract(full, alpha)), Vector256.Create((ushort)128));
        var rounded = Avx2.ShiftRightLogical(Avx2.Add(faded, Avx2.ShiftRightLogical(faded, 8)), 8);
        return Avx2.Add(source, rounded);
    }
}
