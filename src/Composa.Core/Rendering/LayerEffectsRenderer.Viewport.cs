using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class LayerEffectsRenderer
{
    // Window is on the full image's mip grid. Padded is in native layer
    // coordinates, with all the input a window can sample through its styles.
    private readonly record struct Region(SKRectI Window, SKRectI Padded, SKSizeI Grid, int Stride, int Inset);

    internal static Patch? CachedRegion(Layer layer, SKBitmap pixels, SKBitmap? mask, LayerEffects visible,
        Frame frame, RenderView view)
    {
        // Small sources keep one complete effect and its existing stroke and
        // pyramid reuse. Local rendering pays off on sources that are costly
        // to copy even before adding style padding.
        if (pixels.ByteCount < LargeEffectBytes || visible.GradientOverlay != null || Pixels.IsLive(pixels) || layer.Pixels is { } source && Pixels.IsLive(source)
            || mask != null && Pixels.IsLive(mask)
            || layer.Transform.Distort != null) return null;
        var matrix = layer.Matrix;
        if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)) return null;
        var scale = view.Scale;
        var offset = view.OutputOffset ?? new SKPoint(-view.Origin.X * scale, -view.Origin.Y * scale);
        var native = scale == 1 && Integral(matrix.TransX) && Integral(matrix.TransY)
            && Integral(offset.X) && Integral(offset.Y);
        if (!float.IsFinite(matrix.TransX) || !float.IsFinite(matrix.TransY) || !float.IsFinite(offset.X)
            || !float.IsFinite(offset.Y) || !native && !(scale > 0 && scale < .5f)) return null;

        var inset = Math.Max(2, visible.Margin());
        var width = pixels.Width + 2 * inset;
        var height = pixels.Height + 2 * inset;
        var fullPixels = (long)width * height;
        if (fullPixels > MaxPixels || width > Document.MaxSide * 2 || height > Document.MaxSide * 2) return null;

        var bounds = frame.Bounds;
        bounds.Offset(inset - matrix.TransX, inset - matrix.TransY);
        bounds = SKRect.Intersect(bounds, SKRect.Create(width, height));
        if (bounds.IsEmpty) return null;

        var stride = 1;
        var gridWidth = width;
        var gridHeight = height;
        if (!native)
        {
            var levels = (int)Math.Floor(Math.Log2(1 / (double)scale));
            for (var level = 0; level < levels && gridWidth > 64 && gridHeight > 64; level++)
            {
                stride *= 2;
                gridWidth /= 2;
                gridHeight /= 2;
            }
            if (stride == 1) return null;
        }

        // Align small pans to the same reusable viewport window. The bounds
        // already include extra device pixels for interpolation at the edges.
        const int block = 128;
        static int Start(float coordinate) => (int)MathF.Floor(coordinate / block) * block;
        static int End(float coordinate, int limit) => Math.Min(limit, (int)MathF.Ceiling(coordinate / block) * block);
        var window = new SKRectI(Start(bounds.Left * gridWidth / width), Start(bounds.Top * gridHeight / height),
            End(bounds.Right * gridWidth / width, gridWidth), End(bounds.Bottom * gridHeight / height, gridHeight));
        if (window.IsEmpty) return null;

        var halo = visible is { Stroke: null, Shadow: null, InnerShadow: null, OuterGlow: null, InnerGlow: null }
            ? 0 : PatchHalo(visible);
        halo = (halo + stride - 1) / stride * stride;
        var padded = new SKRectI(
            Math.Max(0, window.Left * stride - halo) - inset,
            Math.Max(0, window.Top * stride - halo) - inset,
            (window.Right == gridWidth ? width : Math.Min(width, window.Right * stride + halo)) - inset,
            (window.Bottom == gridHeight ? height : Math.Min(height, window.Bottom * stride + halo)) - inset);
        var work = (long)padded.Width * padded.Height;
        if (2 * work >= fullPixels || work * pixels.BytesPerPixel > DocumentLimits.MaxSurfaceBytes) return null;

        var part = new Region(window, padded, new SKSizeI(gridWidth, gridHeight), stride, inset);
        var key = new Key(pixels, mask, visible, layer.FillOpacity);
        var cached = FindCoveringRegion(key, part, frame, out var covered)
            ?? Get(key with { Part = part }, frame)?.Image;
        if (cached == null) return null;
        return native
            ? new(layer.Id, cached, inset, new SKPointI(covered.Left, covered.Top), new SKSize(1, 1), OwnsImage: false)
            : new(layer.Id, cached, inset, SKPointI.Empty,
                new SKSize((float)width / gridWidth, (float)height / gridHeight), OwnsImage: false);

        static bool Integral(float coordinate) => coordinate == MathF.Round(coordinate);
    }

    private static SKBitmap? FindCoveringRegion(Key key, Region part, Frame frame, out SKRectI covered)
    {
        covered = part.Window;
        lock (Lru)
        {
            if (!Cache.TryGetValue(key.Pixels, out var entries)) return null;
            foreach (var hit in entries)
            {
                if (hit.Key.Part is not { } region || region.Stride != part.Stride || !region.Window.Contains(part.Window)
                    || (hit.Key with { Part = null }) != key) continue;
                frame.Register();
                covered = region.Window;
                return Use(hit, frame).Image;
            }
        }
        return null;
    }

    private static (SKBitmap Image, int Inset)? RenderKey(Key key)
    {
        if (key.Part is not { } part) return Render(key.Pixels, key.Mask, key.Effects, key.FillOpacity);

        SKBitmap? image = RenderBrushArea(key.Pixels, key.Mask, key.Effects, key.FillOpacity, part.Padded);
        try
        {
            var window = part.Window;
            for (var step = part.Stride; step > 1; step /= 2)
            {
                var next = Pixels.Halve(image);
                image.Dispose();
                image = next;
            }
            var from = new SKPointI(window.Left - (part.Padded.Left + part.Inset) / part.Stride,
                window.Top - (part.Padded.Top + part.Inset) / part.Stride);
            if (part.Stride == 1 && from == SKPointI.Empty && image.Width == window.Width && image.Height == window.Height)
            {
                var direct = image;
                image = null;
                return (direct, part.Inset);
            }

            // Reduced draws keep the full mip's origin and dimensions, so
            // Skia performs exactly the same fractional sampling as for export.
            var result = part.Stride == 1
                ? Pixels.NewLike(image, window.Width, window.Height)
                : Pixels.NewLike(image, part.Grid.Width, part.Grid.Height);
            try { DocumentRenderer.CopyRows(image, from, result, part.Stride == 1 ? result.Info.Rect : window); }
            catch { result.Dispose(); throw; }
            return (result, part.Inset);
        }
        finally { image?.Dispose(); }
    }
}
