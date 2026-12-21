using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    // Keep the lower layers' rendered appearance and add only the light calculated on the unlit stack.
    private static void AddLightContribution(Tile tile, SKBitmap unlit, SKBitmap adjusted, Layer layer)
    {
        using var mask = layer.RenderMask() != null ? tile.Sibling(mask: true) : null;
        if (mask != null)
        {
            mask.Canvas.Clear(SKColors.White);
            MultiplyByMask(layer, mask);
            mask.Canvas.Flush();
        }
        var basis = new PixelBuffer(unlit);
        var light = new PixelBuffer(adjusted);
        var target = new PixelBuffer(tile.Bitmap);
        var opacity = (float)layer.Opacity;
        var blendIf = layer.BlendIf;
        ReadOnlySpan<byte> maskPixels = mask == null ? ReadOnlySpan<byte>.Empty : mask.Bitmap.GetPixelSpan();
        var maskStride = mask?.Bitmap.RowBytes ?? 0;
        var bounds = SKRectI.Intersect(tile.Bitmap.Info.Rect, tile.Canvas.DeviceClipBounds);
        for (var y = bounds.Top; y < bounds.Bottom; y++)
        {
            var coverage = maskPixels.IsEmpty ? ReadOnlySpan<byte>.Empty : maskPixels.Slice(y * maskStride, target.Width);
            for (var x = bounds.Left; x < bounds.Right; x++)
            {
                var before = basis.Read(x, y);
                var after = light.Read(x, y);
                if (after == before) continue;
                var amount = opacity * (coverage.IsEmpty ? 1 : coverage[x] / 255f);
                amount *= BlendIfPixels.Coverage(after, before, blendIf);
                target.Write(x, y, target.Read(x, y) + (after - before) * amount);
            }
        }
    }

    private static void MixHighPrecision(Tile tile, SKBitmap replacement, Layer layer, bool hasMask)
    {
        using var mask = hasMask ? tile.Sibling(mask: true) : null;
        if (mask != null)
        {
            mask.Canvas.Clear(SKColors.White);
            MultiplyByMask(layer, mask);
            mask.Canvas.Flush();
        }
        var source = new PixelBuffer(replacement); var target = new PixelBuffer(tile.Bitmap);
        ReadOnlySpan<byte> maskPixels = mask == null ? ReadOnlySpan<byte>.Empty : mask.Bitmap.GetPixelSpan();
        var maskStride = mask?.Bitmap.RowBytes ?? 0;
        var opacity = (float)layer.Opacity;
        var blendIf = layer.BlendIf;
        for (var y = 0; y < target.Height; y++)
        {
            var maskRow = mask == null ? ReadOnlySpan<byte>.Empty : maskPixels.Slice(y * maskStride, target.Width);
            for (var x = 0; x < target.Width; x++)
            {
                var before = target.Read(x, y);
                var after = source.Read(x, y);
                var amount = opacity * (maskRow.IsEmpty ? 1 : maskRow[x] / 255f);
                amount *= BlendIfPixels.Coverage(after, before, blendIf);
                target.Write(x, y, before * (1 - amount) + after * amount);
            }
        }
    }
}
