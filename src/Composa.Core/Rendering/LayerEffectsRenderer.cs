using Composa.Model;
using SkiaSharp;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Composa.Rendering;

/// <summary>
/// Draws a layer's effects around its pixels. The result is the layer as it should appear (shadow and glow behind,
/// stroke around, pixels on top, overlay, inner glow and inner shadow over them) on a canvas grown by <c>Inset</c> pixels on every side,
/// so the caller places it by shifting the layer's own matrix by the same amount. The last few results are kept, so
/// redrawing the canvas does not rebuild them.
/// </summary>
public static partial class LayerEffectsRenderer
{
    public const long MaxPixels = 100_000_000;

    internal sealed record Patch(Guid LayerId, SKBitmap Image, int Inset, SKPointI Offset, SKSize Scale, bool OwnsImage = true) : IDisposable
    {
        public void Dispose() { if (OwnsImage) Image.Dispose(); }
    }

    // Preserve Skia's sampling phase by keeping the effect on its original
    // grid. Reuse the intersection of successive patches outside stroke damage.
    internal sealed class PatchGrid : IDisposable
    {
        private SKBitmap? bitmap;
        private SKRectI previous;
        private SKRectI damage;
        private (SKBitmap Pixels, SKBitmap? Mask, LayerEffects Effects, double Fill, SKRectI Full)? input;

        internal void MarkDirty(SKRectI area)
        {
            if (!area.IsEmpty) damage = Geometry.Union(damage, area);
        }

        internal SKBitmap Rasterize(SKBitmap pixels, SKBitmap? mask, LayerEffects effects, double fillOpacity,
            SKRectI full, SKRectI region)
        {
            var key = (pixels, mask, effects, fillOpacity, full);
            var positioned = BackingBitmap(pixels, full.Width, full.Height);
            var requested = region;
            requested.Offset(-full.Left, -full.Top);
            var refresh = region;
            if (input == key)
            {
                var overlap = SKRectI.Intersect(previous, requested);
                if (!overlap.IsEmpty)
                {
                    refresh = damage;
                    if (!refresh.IsEmpty) refresh = StyleBounds(refresh, effects, output: true);
                    refresh = SKRectI.Intersect(refresh, region);
                    if (requested.Left < overlap.Left) Include(new(requested.Left, requested.Top, overlap.Left, requested.Bottom));
                    if (requested.Right > overlap.Right) Include(new(overlap.Right, requested.Top, requested.Right, requested.Bottom));
                    if (requested.Top < overlap.Top) Include(new(overlap.Left, requested.Top, overlap.Right, overlap.Top));
                    if (requested.Bottom > overlap.Bottom) Include(new(overlap.Left, overlap.Bottom, overlap.Right, requested.Bottom));
                }
            }
            if (!refresh.IsEmpty)
            {
                var padded = SKRectI.Intersect(StyleBounds(refresh, effects, output: false), full);
                using var image = RenderBrushArea(pixels, mask, effects, fillOpacity, padded, refresh);
                var destination = refresh;
                destination.Offset(-full.Left, -full.Top);
                DocumentRenderer.CopyRows(image, SKPointI.Empty, positioned, destination);
            }
            ClearOutside(positioned, previous, requested);
            previous = requested;
            damage = default;
            input = key;
            return positioned;

            void Include(SKRectI exposed)
            {
                exposed.Offset(full.Left, full.Top);
                refresh = Geometry.Union(refresh, exposed);
            }
        }

        public SKBitmap ForPatch(SKBitmap source, int width, int height, SKRectI area)
        {
            var positioned = BackingBitmap(source, width, height);
            ClearOutside(positioned, previous, area);
            previous = area;
            input = null;
            return positioned;
        }

        private SKBitmap BackingBitmap(SKBitmap source, int width, int height)
        {
            if (bitmap?.Width != width || bitmap.Height != height)
            {
                var next = Pixels.NewLike(source, width, height);
                bitmap?.Dispose();
                bitmap = next;
                previous = default;
                input = null;
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.SurfaceAllocated("effect view sampling grid", bitmap);
#endif
            }
            return bitmap;
        }

        private static void ClearOutside(SKBitmap bitmap, SKRectI oldArea, SKRectI newArea)
        {
            if (oldArea.IsEmpty || oldArea == newArea) return;
            var kept = SKRectI.Intersect(oldArea, newArea);
            if (kept.IsEmpty) Clear(oldArea);
            else
            {
                Clear(new(oldArea.Left, oldArea.Top, oldArea.Right, kept.Top));
                Clear(new(oldArea.Left, kept.Bottom, oldArea.Right, oldArea.Bottom));
                Clear(new(oldArea.Left, kept.Top, kept.Left, kept.Bottom));
                Clear(new(kept.Right, kept.Top, oldArea.Right, kept.Bottom));
            }

            void Clear(SKRectI area)
            {
                if (area.IsEmpty) return;
                var pixels = bitmap.GetPixelSpan();
                var bytes = bitmap.BytesPerPixel;
                var stride = bitmap.RowBytes;
                for (var y = area.Top; y < area.Bottom; y++)
                    pixels.Slice(y * stride + area.Left * bytes, area.Width * bytes).Clear();
            }
        }

        public void Dispose() => bitmap?.Dispose();
    }

    internal sealed class StrokeBase(SKBitmap image, int inset, SKPointI origin, LayerEffects effects, double fillOpacity) : IDisposable
    {
        private SKBitmap? firstPatch;
        private SKRectI firstDestination;
        private SKRectI damage;
        public LayerEffects Effects { get; } = effects;
        internal SKBitmap? Updated { get; set; }
        internal SKRectI Pending { get; set; }
        internal int Inset => inset;
        internal double FillOpacity => fillOpacity;

        internal void AddDamage(SKRectI changed)
        {
            if (changed.IsEmpty) return;
            var halo = PatchHalo(Effects);
            changed.Inflate(halo, halo);
            Pending = Geometry.Union(Pending, changed);
            damage = Geometry.Union(damage, changed);
        }

        internal void SeedLevels(Layer layer, SKBitmap result)
        {
            var matrix = layer.Matrix;
            if (origin.X != matrix.TransX || origin.Y != matrix.TransY || damage.IsEmpty) return;
            var changed = damage;
            changed.Offset(inset, inset);
            Pixels.SeedStrokeLevels(image, result, Geometry.Intersect(changed, result.Info.Rect));
        }

        internal SKBitmap? Prepare(Layer layer, SKRectI full)
        {
            if (Updated != null) return Updated;
            if ((long)full.Width * full.Height > MaxPixels || full.Width > Document.MaxSide * 2 || full.Height > Document.MaxSide * 2)
                return null;
            var matrix = layer.Matrix;
            var previous = SKRectI.Create(origin.X - (int)matrix.TransX, origin.Y - (int)matrix.TransY, image.Width, image.Height);
            var bounds = SKRectI.Create(full.Width, full.Height);
            if (!bounds.Contains(previous)) return null;
            var result = previous == bounds ? Pixels.Clone(image) : Pixels.NewLike(layer.Pixels!, full.Width, full.Height);
            try
            {
                if (previous != bounds) DocumentRenderer.CopyRows(image, SKPointI.Empty, result, previous);
                if (firstPatch is { } first) DocumentRenderer.CopyRows(first, SKPointI.Empty, result, firstDestination);
            }
            catch { result.Dispose(); throw; }
            firstPatch?.Dispose();
            firstPatch = null;
            return Updated = result;
        }

        internal void Apply(Layer layer, SKBitmap patch, SKRectI region, SKRectI valid, SKRectI full)
        {
            if (Pending.IsEmpty) return;
            var changed = SKRectI.Intersect(Pending, full);
            if (changed.IsEmpty || !valid.Contains(changed)) return;
            var source = new SKPointI(changed.Left - region.Left, changed.Top - region.Top);
            changed.Offset(inset, inset);
            if (Updated == null && firstPatch == null)
            {
                // Let the first dab reach the screen before allocating the full cache image.
                firstPatch = Pixels.Subset(patch, SKRectI.Create(source.X, source.Y, changed.Width, changed.Height));
                firstDestination = changed;
            }
            else
            {
                if (Prepare(layer, full) is not { } result) return;
                DocumentRenderer.CopyRows(patch, source, result, changed);
            }
            Pending = SKRectI.Empty;
        }

        public void Dispose()
        {
            firstPatch?.Dispose();
            Updated?.Dispose();
        }
    }

    internal static StrokeBase? CaptureStrokeBase(Layer layer)
    {
        if (PatchEffects(layer) is not { } effects) return null;
        var key = new Key(layer.Pixels!, layer.RenderMask(), effects, layer.FillOpacity);
        lock (Lru)
        {
            if (!Cache.TryGetValue(key.Pixels, out var entries) || entries.Find(entry => entry.Key == key) is not { } hit)
                return null;
            var matrix = layer.Matrix;
            return new(hit.Result.Image, hit.Result.Inset, new SKPointI((int)matrix.TransX, (int)matrix.TransY), effects, layer.FillOpacity);
        }
    }

    internal static bool CacheStroke(Layer layer, StrokeBase basis)
    {
        if (PatchEffects(layer) != basis.Effects || layer.FillOpacity != basis.FillOpacity) return false;
        var pixels = layer.Pixels!;
        var mask = layer.RenderMask();
        var inset = basis.Inset;
        var full = new SKRectI(-inset, -inset, pixels.Width + inset, pixels.Height + inset);
        if (!basis.Pending.IsEmpty)
        {
            var changed = SKRectI.Intersect(basis.Pending, full);
            var region = changed;
            var halo = PatchHalo(basis.Effects);
            region.Inflate(halo, halo);
            region = SKRectI.Intersect(region, full);
            if (changed.IsEmpty || region == full || basis.Prepare(layer, full) == null) return false;
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.EffectPatch();
#endif
            using var patch = RenderArea(pixels, mask, basis.Effects, layer.FillOpacity, region);
            basis.Apply(layer, patch, region, changed, full);
        }
        if (basis.Prepare(layer, full) is not { } result) return false;
        var key = new Key(pixels, mask, basis.Effects, layer.FillOpacity);
        lock (Lru)
        {
            if (InFlight.ContainsKey(key) ||
                (Cache.TryGetValue(pixels, out var entries) && entries.Exists(entry => entry.Key == key))) return false;
            if (!Remember(key, result, inset)) return false;
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.SurfaceAllocated("effect retained after stroke", result);
#endif
            basis.SeedLevels(layer, result);
            basis.Updated = null;
            return true;
        }
    }

    // The raster blur's three box passes fit within three sigmas. Allow extra
    // pixels for rounding the windows and for a fractional shadow offset.
    internal static int PatchHalo(LayerEffects effects) => effects.Stack?.Items.Max(PatchHalo) ?? (int)Math.Ceiling(Math.Max(
        Math.Max(effects.Stroke?.Size ?? 0, (effects.OuterGlow?.Size ?? 0) * 1.5),
        Math.Max((effects.Shadow?.Distance ?? 0) + (effects.Shadow?.Blur ?? 0) * 1.5,
            Math.Max((effects.InnerShadow?.Distance ?? 0) + (effects.InnerShadow?.Blur ?? 0) * 1.5,
                (effects.InnerGlow?.Size ?? 0) * 1.5)))) + 4;

    // A shifted kernel reaches in opposite directions when finding the input
    // for a patch and when propagating source damage to its output.
    private static SKRectI StyleBounds(SKRectI area, LayerEffects effects, bool output)
    {
        if (effects.Stack != null)
        {
            var bounds = area;
            foreach (var item in effects.Stack.Items) bounds = Geometry.Union(bounds, StyleBounds(area, item, output));
            return bounds;
        }
        var uniform = Math.Max(effects.Stroke?.Size ?? 0,
            1.5 * Math.Max(effects.OuterGlow?.Size ?? 0, effects.InnerGlow?.Size ?? 0)) + 4;
        double left = uniform, top = uniform, right = uniform, bottom = uniform;
        Include(effects.Shadow);
        Include(effects.InnerShadow);
        return new(area.Left - (int)Math.Ceiling(left), area.Top - (int)Math.Ceiling(top),
            area.Right + (int)Math.Ceiling(right), area.Bottom + (int)Math.Ceiling(bottom));

        void Include(ShadowEffect? shadow)
        {
            if (shadow == null) return;
            var (dx, dy) = shadow.Offset;
            var radius = 1.5 * shadow.Blur + 4;
            if (!output) { dx = -dx; dy = -dy; }
            left = Math.Max(left, radius - dx);
            right = Math.Max(right, radius + dx);
            top = Math.Max(top, radius - dy);
            bottom = Math.Max(bottom, radius + dy);
        }
    }

    /// <summary>Retained stroke bases need integer translation. A positioned patch can
    /// also be sampled through an axis-aligned scale on its original pixel grid.</summary>
    internal static LayerEffects? PatchEffects(Layer layer, bool allowScaled = false)
    {
        if (layer.Pixels == null || layer.IsSmartObject || layer.FilterSource != null || layer.HasWarp
            || layer.VectorMask != null || layer.MaskTransform != null || layer.MaskFeather > 0) return null;
        var m = layer.Matrix;
        if (m.SkewX != 0 || m.SkewY != 0 || m.Persp0 != 0 || m.Persp1 != 0 || m.Persp2 != 1) return null;
        if (m.ScaleX != 1 || m.ScaleY != 1 || m.TransX != MathF.Round(m.TransX) || m.TransY != MathF.Round(m.TransY))
        {
            if (!allowScaled || !(m.ScaleX is >= .5f and <= 2 && m.ScaleY is >= .5f and <= 2)) return null;
        }
        var effects = layer.Effects?.Visible();
        return effects is { IsEmpty: false }
            ? effects : null;
    }

    internal static Patch? RenderPatch(Layer layer, SKRectI localTarget, LayerEffects effects, float scale, bool nativeGrid,
        StrokeBase? stroke, PatchGrid? grid)
    {
        var pixels = layer.Pixels!;
        var inset = Math.Max(2, effects.Margin());
        var full = new SKRectI(-inset, -inset, pixels.Width + inset, pixels.Height + inset);
        if ((long)full.Width * full.Height > MaxPixels || full.Width > Document.MaxSide * 2 || full.Height > Document.MaxSide * 2)
            return null;
        var mipWidth = full.Width;
        var mipHeight = full.Height;
        var stride = 1;
        while (scale < .5f && scale * stride <= .5f && mipWidth > 64 && mipHeight > 64)
        {
            stride *= 2;
            mipWidth /= 2;
            mipHeight /= 2;
        }
        // The output tile sees exactly the same source neighbourhood as the full renderer.
        // Include the extra source pixels needed for reduction and linear sampling of the mip.
        var region = localTarget;
        if (!nativeGrid) region.Inflate(2 * stride, 2 * stride);
        region = SKRectI.Intersect(region, full);
        if (region.IsEmpty) return null;
        // Reduction averages the same 2×2 blocks as the full image, starting at its top-left.
        region.Left = full.Left + (region.Left - full.Left) / stride * stride;
        region.Top = full.Top + (region.Top - full.Top) / stride * stride;
        region.Right = Math.Min(full.Right, full.Left + (region.Right - full.Left + stride - 1) / stride * stride);
        region.Bottom = Math.Min(full.Bottom, full.Top + (region.Bottom - full.Top + stride - 1) / stride * stride);
        if (region.Width < stride || region.Height < stride) return null;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.EffectPatch();
        var rendering = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var mask = layer.RenderMask();
        if (grid != null && stride == 1 && effects.GradientOverlay == null &&
            (long)full.Width * full.Height * pixels.BytesPerPixel <= LargeEffectBytes)
        {
            var positioned = grid.Rasterize(pixels, mask, effects, layer.FillOpacity, full, region);
            if (stroke?.Effects == effects && stroke.FillOpacity == layer.FillOpacity)
                stroke.Apply(layer, positioned, full, localTarget, full);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("effect patch raster", rendering);
#endif
            return new(layer.Id, positioned, inset, SKPointI.Empty, new SKSize(1, 1), OwnsImage: false);
        }
        var input = SKRectI.Intersect(StyleBounds(region, effects, output: false), full);
        var image = RenderBrushArea(pixels, mask, effects, layer.FillOpacity, input, region);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("effect patch raster", rendering);
        var placing = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            if (stroke?.Effects == effects && stroke.FillOpacity == layer.FillOpacity)
                stroke.Apply(layer, image, region, localTarget, full);
            for (var step = stride; step > 1; step /= 2)
            {
                var half = Pixels.Halve(image);
                image.Dispose();
                image = half;
            }
            var offset = new SKPointI((region.Left - full.Left) / stride, (region.Top - full.Top) / stride);
            if (nativeGrid) return new(layer.Id, image, inset, offset, new SKSize(1, 1));

            // The scaled draw must have the same origin and dimensions as a full effect draw.
            // Translating a cropped image changes Skia's fractional sampling rounding.
            // Only the part this view can sample has been rendered into this bitmap.
            var area = SKRectI.Create(offset.X, offset.Y, image.Width, image.Height);
            var positioned = grid?.ForPatch(image, mipWidth, mipHeight, area) ?? Pixels.NewLike(image, mipWidth, mipHeight);
            try
            {
                DocumentRenderer.CopyRows(image, SKPointI.Empty, positioned, area);
#if CANVAS_PERFORMANCE
                if (grid == null) CanvasPerformanceTrace.SurfaceAllocated("effect view sampling grid", positioned);
#endif
            }
            catch { if (grid == null) positioned.Dispose(); throw; }
            image.Dispose();
            return new(layer.Id, positioned, inset, SKPointI.Empty,
                new SKSize((float)full.Width / mipWidth, (float)full.Height / mipHeight), OwnsImage: grid == null);
        }
        catch { image.Dispose(); throw; }
#if CANVAS_PERFORMANCE
        finally { CanvasPerformanceTrace.StageCompleted("effect patch scale and placement", placing); }
#endif
    }

    /// <summary>Renders the effects without the cache. <paramref name="visible"/> should come from <see cref="LayerEffects.Visible"/>.</summary>
    public static (SKBitmap Image, int Inset)? Render(SKBitmap pixels, SKBitmap? mask, LayerEffects visible, double fillOpacity = 1)
    {
        var inset = visible.Margin();
        if (inset == 0) inset = 2;
        long width = pixels.Width + inset * 2L, height = pixels.Height + inset * 2L;
        if (width * height > MaxPixels || width > Document.MaxSide * 2 || height > Document.MaxSide * 2) return null;
        return (RenderArea(pixels, mask, visible, fillOpacity, new SKRectI(-inset, -inset,
            pixels.Width + inset, pixels.Height + inset)), inset);
    }

    internal static Patch? RenderVisible(Layer layer, SKBitmap pixels, SKBitmap? mask, LayerEffects effects, SKRect documentBounds)
    {
        if (!layer.Matrix.TryInvert(out var inverse)) return null;
        var halo = PatchHalo(effects.MapEntries(item => item with
        {
            Shadow = item.Shadow is { } shadow ? shadow with { Distance = 0 } : null,
            InnerShadow = item.InnerShadow is { } inner ? inner with { Distance = 0 } : null
        }));
        var region = Geometry.RoundOut(inverse.MapRect(documentBounds));
        region.Inflate(halo, halo);
        var inset = effects.Margin();
        region = SKRectI.Intersect(region, new SKRectI(-inset, -inset, pixels.Width + inset, pixels.Height + inset));
        if (region.IsEmpty || (long)region.Width * region.Height * pixels.BytesPerPixel > DocumentLimits.MaxSurfaceBytes) return null;
        return new(layer.Id, RenderArea(pixels, mask, effects, layer.FillOpacity, region, sampleShiftedSource: true), 0,
            new SKPointI(region.Left, region.Top), new SKSize(1, 1));
    }

    internal static SKBitmap RenderBrushArea(SKBitmap pixels, SKBitmap? mask, LayerEffects effects, double fillOpacity, SKRectI area)
        => RenderBrushArea(pixels, mask, effects, fillOpacity, area, area);

    private static SKBitmap RenderBrushArea(SKBitmap pixels, SKBitmap? mask, LayerEffects effects, double fillOpacity,
        SKRectI input, SKRectI output)
    {
        // Outside effects are entirely behind opaque paint. Once the whole padded patch
        // is opaque, copying its color pixels produces the same image as rendering the styles.
        if (effects.Stack == null && mask == null && fillOpacity == 1 && effects.Stroke?.Inside != true && effects.ColorOverlay == null && effects.GradientOverlay == null && effects.InnerGlow == null && effects.InnerShadow == null && IsOpaquePatch(pixels, output))
        {
            var opaque = Pixels.NewLike(pixels, output.Width, output.Height);
            DocumentRenderer.CopyRows(pixels, new SKPointI(output.Left, output.Top), opaque, opaque.Info.Rect);
            return opaque;
        }

        var halo = PatchHalo(effects);
        var bands = (long)output.Width * output.Height >= 180_000
            ? Math.Min(Math.Min(4, Environment.ProcessorCount), output.Height / Math.Max(128, halo * 2)) : 1;
        if (bands <= 1) return RenderArea(pixels, mask, effects, fillOpacity, input, output: output);
        var result = Pixels.NewLike(pixels, output.Width, output.Height);
        try
        {
            Parallel.For(0, bands, band =>
            {
                var top = output.Top + output.Height * band / bands;
                var bottom = output.Top + output.Height * (band + 1) / bands;
                var bandOutput = new SKRectI(output.Left, top, output.Right, bottom);
                var padded = new SKRectI(input.Left, Math.Max(input.Top, top - halo), input.Right, Math.Min(input.Bottom, bottom + halo));
                using var image = RenderArea(pixels, mask, effects, fillOpacity, padded, output: bandOutput);
                DocumentRenderer.CopyRows(image, SKPointI.Empty, result,
                    new SKRectI(0, top - output.Top, output.Width, bottom - output.Top));
            });
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static bool IsOpaquePatch(SKBitmap pixels, SKRectI area)
    {
        if (!BitConverter.IsLittleEndian || pixels.ColorType != SKColorType.Rgba8888 || !pixels.Info.Rect.Contains(area)) return false;
        var bytes = pixels.GetPixelSpan();
        var stride = pixels.RowBytes;
        var alpha = new Vector<uint>(0xff000000u);
        for (var y = area.Top; y < area.Bottom; y++)
        {
            var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.Slice(y * stride + area.Left * 4, area.Width * 4));
            var x = 0;
            if (Vector.IsHardwareAccelerated)
            {
                for (; x + Vector<uint>.Count <= row.Length; x += Vector<uint>.Count)
                    if (!Vector.EqualsAll(new Vector<uint>(row.Slice(x, Vector<uint>.Count)) & alpha, alpha)) return false;
            }
            for (; x < row.Length; x++)
                if (row[x] < 0xff000000u) return false;
        }
        return true;
    }

    private static SKBitmap RenderArea(SKBitmap pixels, SKBitmap? mask, LayerEffects visible, double fillOpacity, SKRectI area,
        bool sampleShiftedSource = false, SKRectI? output = null)
    {
        var width = area.Width;
        var height = area.Height;
        var x = -area.Left;
        var y = -area.Top;
        var drawn = output ?? area;
        SKRectI? clip = drawn == area ? null : new SKRectI(drawn.Left - area.Left, drawn.Top - area.Top,
            drawn.Right - area.Left, drawn.Bottom - area.Top);
        SKRect? blurClip = clip is { } bounds ? (SKRect)bounds : null;
        var result = Pixels.NewLike(pixels, drawn.Width, drawn.Height);
        using var canvas = new SKCanvas(result);
        canvas.Translate(area.Left - drawn.Left, area.Top - drawn.Top);

        // The layer as it is shown: its pixels through its mask, with room around them for the effects.
        bool direct = pixels.ColorType == SKColorType.Rgba8888 && pixels.AlphaType == SKAlphaType.Premul && mask == null &&
            visible.GradientOverlay == null && visible.ColorOverlay == null;
        using ScratchBitmaps.Lease? shownLease = direct ? null : ScratchBitmaps.Like(pixels, width, height);
        var shown = shownLease?.Bitmap;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.SurfaceAllocated("effect result", result);
        if (shown != null) CanvasPerformanceTrace.SurfaceAllocated("effect masked source", shown);
#endif
        if (shown != null)
        using (var shownCanvas = new SKCanvas(shown))
        {
            // Snapshotting a mutable SKBitmap can copy the entire source even when
            // the destination is a small patch. This raster draw only borrows it.
            shownCanvas.DrawImage(Pixels.ImageOf(pixels), x, y);
            if (mask != null)
            {
                using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
                shownCanvas.DrawImage(Pixels.ImageOf(mask), SKRect.Create(x, y, pixels.Width, pixels.Height), keep);
            }
        }
        // Its coverage: white where the layer is.
        using var coverageLease = ScratchBitmaps.Mask(width, height);
        var coverage = coverageLease.Bitmap;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.SurfaceAllocated("effect coverage", coverage);
#endif
        if (shown == null) CopyCoverage(pixels, coverage, area);
        else using (var coverageCanvas = new SKCanvas(coverage)) DrawBorrowed(coverageCanvas, shown);

        // All instances sample the same original coverage. Traverse each compositing
        // stage from back to front. Only draw the masked source once.
        ReadOnlySpan<LayerEffects> passes = visible.Stack == null ? [visible] : visible.Stack.Items.AsSpan();
        bool filled = false;
        for (int index = passes.Length - 1; index >= 0; index--)
        {
            var item = passes[index];
            if (item.Shadow is { Opacity: > 0 } shadow)
            {
                var (dx, dy) = shadow.Offset;
                using var movedLease = ScratchBitmaps.Mask(width, height);
                var moved = movedLease.Bitmap;
                RenderShift(moved, (float)dx, (float)dy, (float)(shadow.Blur / 2));
                Tint(canvas, moved, shadow.Color, shadow.Opacity, pixels.ColorSpace);
            }
            if (item.OuterGlow is { Opacity: > 0, Size: > 0 } glow)
            {
                // The shape softened on every side, with the shape itself cut out so a translucent layer is not lit from
                // behind by its own glow. Half the size as sigma puts the visible edge of the glow about a size away.
                using var softLease = ScratchBitmaps.Mask(width, height);
                var soft = softLease.Bitmap;
                Shifted(coverage, soft, 0, 0, (float)(glow.Size / 2), blurClip);
                using (var cutCanvas = new SKCanvas(soft))
                using (var cut = new SKPaint { BlendMode = SKBlendMode.DstOut })
                    cutCanvas.DrawBitmap(coverage, 0, 0, cut);
                Tint(canvas, soft, glow.Color, glow.Opacity, pixels.ColorSpace);
            }
            // An outside stroke sits behind the layer's own pixels; an inside one is drawn over them, or the pixels would
            // simply cover it.
            var stroke = item.Stroke is { Size: > 0, Opacity: > 0 } s ? s : null;
            if (stroke is { Inside: false })
            {
                using var ringLease = ScratchBitmaps.Mask(width, height);
                var ring = ringLease.Bitmap;
                FillRing(coverage, stroke, ring, clip);
                Tint(canvas, ring, stroke.Color, stroke.Opacity, pixels.ColorSpace);
            }
            if (item.GradientOverlay is { Opacity: > 0 } gradient)
            {
                var radians = gradient.Angle * Math.PI / 180;
                var dx = (float)Math.Cos(radians); var dy = (float)-Math.Sin(radians);
                var center = new SKPoint(x + pixels.Width / 2f, y + pixels.Height / 2f);
                var reach = (Math.Abs(dx) * pixels.Width + Math.Abs(dy) * pixels.Height) / 2f * (float)(gradient.Scale / 100);
                var colors = (gradient.Ramp ?? GradientRamp.Between(gradient.StartColor, gradient.EndColor)).ShaderColors(gradient.Reverse);
                using var shader = gradient.Radial
                    ? Pixels.WorkingGradient(shown!, center, center, colors, true, Math.Max(pixels.Width, pixels.Height) / 2f * (float)(gradient.Scale / 100))
                    : Pixels.WorkingGradient(shown!, new SKPoint(center.X - dx * reach, center.Y - dy * reach), new SKPoint(center.X + dx * reach, center.Y + dy * reach), colors, false);
                using var shownCanvas = new SKCanvas(shown);
                using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.SrcATop, Color = SKColors.White.WithAlpha((byte)Math.Round(gradient.Opacity * 255)) };
                shownCanvas.DrawRect(SKRect.Create(0, 0, width, height), paint);
            }
            if (item.ColorOverlay is { Opacity: > 0 } overlay)
            {
                MixColorOverlay(shown!, overlay, filled ? 1 : fillOpacity);
                filled = true;
            }
        }
        if (filled) DrawBorrowed(canvas, shown!);
        else using (var fill = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(fillOpacity, 0, 1) * 255)) })
        {
            if (shown == null) canvas.DrawImage(Pixels.ImageOf(pixels), x, y, fill);
            else DrawBorrowed(canvas, shown, fill);
        }
        for (int index = passes.Length - 1; index >= 0; index--)
        {
            var item = passes[index];
            if (item.InnerGlow is { Opacity: > 0, Size: > 0 } innerGlow)
            {
                // The shape softened inward: what is inside it but not inside its blurred self, kept to the layer's own shape.
                using var softLease = ScratchBitmaps.Mask(width, height);
                var soft = softLease.Bitmap;
                Shifted(coverage, soft, 0, 0, (float)(innerGlow.Size / 2), blurClip);
                using var insideLease = ScratchBitmaps.Mask(width, height);
                var inside = insideLease.Bitmap;
                using (var insideCanvas = new SKCanvas(inside))
                {
                    insideCanvas.DrawBitmap(coverage, 0, 0);
                    using var cut = new SKPaint { BlendMode = SKBlendMode.DstOut };
                    insideCanvas.DrawBitmap(soft, 0, 0, cut);
                }
                Tint(canvas, inside, innerGlow.Color, innerGlow.Opacity, pixels.ColorSpace);
            }
            if (item.InnerShadow is { Opacity: > 0 } inner)
            {
                // What lies outside the layer, moved and softened, kept to the layer's own shape.
                var (dx, dy) = inner.Offset;
                using var movedLease = ScratchBitmaps.Mask(width, height);
                var moved = movedLease.Bitmap;
                RenderShift(moved, (float)dx, (float)dy, (float)(inner.Blur / 2));
                using var insideLease = ScratchBitmaps.Mask(width, height);
                var inside = insideLease.Bitmap;
                using (var insideCanvas = new SKCanvas(inside))
                {
                    insideCanvas.DrawBitmap(coverage, 0, 0);
                    using var cut = new SKPaint { BlendMode = SKBlendMode.DstOut };
                    insideCanvas.DrawBitmap(moved, 0, 0, cut);
                }
                Tint(canvas, inside, inner.Color, inner.Opacity, pixels.ColorSpace);
            }
            if (item.Stroke is { Inside: true, Size: > 0, Opacity: > 0 } stroke)
            {
                using var ringLease = ScratchBitmaps.Mask(width, height);
                var ring = ringLease.Bitmap;
                FillRing(coverage, stroke, ring, clip);
                Tint(canvas, ring, stroke.Color, stroke.Opacity, pixels.ColorSpace);
            }
        }
        canvas.Flush();
        return result;

        void RenderShift(SKBitmap target, float dx, float dy, float sigma)
        {
            if (!sampleShiftedSource)
            {
                Shifted(coverage, target, dx, dy, sigma, blurClip);
                return;
            }
            using var shifted = ScratchBitmaps.Mask(width, height);
            using (var shiftedCanvas = new SKCanvas(shifted.Bitmap))
            {
                var rect = SKRect.Create(x + dx, y + dy, pixels.Width, pixels.Height);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear);
                shiftedCanvas.DrawImage(Pixels.ImageOf(pixels), rect, sampling);
                if (mask != null)
                {
                    using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
                    shiftedCanvas.DrawImage(Pixels.ImageOf(mask), rect, sampling, keep);
                }
            }
            Shifted(shifted.Bitmap, target, 0, 0, sigma);
        }
    }

    // Rgba8888 already stores the exact coverage. Read it without staging a
    // second copy of the color plane or sending that copy through Skia.
    private static void CopyCoverage(SKBitmap source, SKBitmap coverage, SKRectI area)
    {
        var inside = SKRectI.Intersect(area, source.Info.Rect);
        if (inside.IsEmpty) return;
        var input = source.GetPixelSpan();
        var output = coverage.GetPixelSpan();
        var sourceStride = source.RowBytes;
        var targetStride = coverage.RowBytes;
        var alpha = Vector128.Create((byte)3, 7, 11, 15, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255);
        for (var y = inside.Top; y < inside.Bottom; y++)
        {
            var from = input.Slice(y * sourceStride + inside.Left * 4, inside.Width * 4);
            var to = output.Slice((y - area.Top) * targetStride + inside.Left - area.Left, inside.Width);
            var x = 0;
            if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
                for (; x + 4 <= to.Length; x += 4)
                {
                    var rgba = MemoryMarshal.Read<Vector128<byte>>(from[(4 * x)..]);
                    var sample = Vector128.Shuffle(rgba, alpha).AsUInt32().ToScalar();
                    MemoryMarshal.Write(to[x..], in sample);
                }
            for (; x < to.Length; x++) to[x] = from[4 * x + 3];
        }
    }

    private static void DrawBorrowed(SKCanvas canvas, SKBitmap bitmap, SKPaint? paint = null)
    {
        // These are synchronous raster draws. Borrow the temporary source pixels
        // instead of asking DrawBitmap for an immutable copy of the whole patch.
        using var pixmap = bitmap.PeekPixels();
        using var image = SKImage.FromPixels(pixmap);
        canvas.DrawImage(image, 0, 0, paint);
        GC.KeepAlive(bitmap);
    }

    private static unsafe void MixColorOverlay(SKBitmap image, ColorOverlayEffect overlay, double fillOpacity)
    {
        var color = new SKColor(overlay.Color); var amount = (float)Math.Clamp(overlay.Opacity, 0, 1);
        var keep = (float)Math.Clamp(fillOpacity, 0, 1) * (1 - amount); var data = (byte*)image.GetPixels();
        if (image.ColorType == SKColorType.RgbaF32)
        {
            var pixels = new PixelBuffer(image);
            for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
            {
                var p = pixels.Read(x, y);
                pixels.Write(x, y, new(p.R * keep + color.Red / 255f * p.A * amount,
                    p.G * keep + color.Green / 255f * p.A * amount, p.B * keep + color.Blue / 255f * p.A * amount, p.A * (keep + amount)));
            }
            return;
        }
        int width = image.Width, height = image.Height, stride = image.RowBytes;
        for (var y = 0; y < height; y++)
        {
            var p = data + (long)y * stride;
            for (var x = 0; x < width; x++, p += 4)
            {
                var alpha = p[3];
                p[0] = (byte)Math.Clamp(p[0] * keep + color.Red * alpha / 255f * amount + .5f, 0, 255);
                p[1] = (byte)Math.Clamp(p[1] * keep + color.Green * alpha / 255f * amount + .5f, 0, 255);
                p[2] = (byte)Math.Clamp(p[2] * keep + color.Blue * alpha / 255f * amount + .5f, 0, 255);
                p[3] = (byte)Math.Clamp(alpha * (keep + amount) + .5f, 0, 255);
            }
        }
    }

    /// <summary>The coverage moved by an offset and softened by a Gaussian of <paramref name="sigma"/>.</summary>
    private static void Shifted(SKBitmap coverage, SKBitmap moved, float dx, float dy, float sigma, SKRect? clip = null)
    {
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.SurfaceAllocated("effect shifted coverage", moved);
#endif
        if (!GpuAcceleration.TryLayerEffectBlur(coverage, moved, dx, dy, sigma))
            DrawShifted(coverage, moved, dx, dy, sigma, clip);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted(dx == 0 && dy == 0 ? "stationary blur" : "offset blur", started);
#endif

    }

    internal static void DrawShifted(SKBitmap coverage, SKBitmap target, float dx, float dy, float sigma, SKRect? clip = null)
    {
        using var canvas = new SKCanvas(target);
        if (clip is { } bounds) canvas.ClipRect(bounds);
        using var paint = new SKPaint();
        using var filter = sigma > 0.01f ? SKImageFilter.CreateBlur(sigma, sigma) : null;
        paint.ImageFilter = filter;
        canvas.DrawBitmap(coverage, dx, dy, paint);
    }

    /// <summary>
    /// Where a stroke lands: the shape grown (or shrunk) by its size, less the shape itself. A square reach, not a
    /// round one: a round one eats into the corners of a rectangle, which reads as a wobbly edge.
    /// </summary>
    internal static SKBitmap Ring(SKBitmap coverage, StrokeEffect stroke)
    {
        var ring = Pixels.NewMask(coverage.Width, coverage.Height);
        FillRing(coverage, stroke, ring);
        return ring;
    }

    private static void FillRing(SKBitmap coverage, StrokeEffect stroke, SKBitmap ring, SKRectI? clip = null)
    {
        var reach = Math.Max(1, (int)Math.Round(stroke.Size));
        if (!GpuAcceleration.TryStrokeRing(coverage, ring, reach, stroke.Inside))
            DrawStrokeRing(coverage, ring, reach, stroke.Inside, clip);
    }

    internal static void DrawStrokeRing(SKBitmap coverage, SKBitmap ring, int reach, bool inside, SKRectI? clip = null)
    {
        if (!inside && Vector.IsHardwareAccelerated && reach <= 8)
        {
            // This writes the complete Alpha8 ring, including the DstOut cut.
            DilateStrokeCoverage(coverage, reach, ring, clip ?? coverage.Info.Rect);
            return;
        }
        ring.Erase(SKColors.Transparent);
        using var canvas = new SKCanvas(ring);
        using var cut = new SKPaint { BlendMode = SKBlendMode.DstOut };
        if (inside)
        {
            using var shrink = SKImageFilter.CreateErode(reach, reach);
            cut.ImageFilter = shrink;
            canvas.DrawBitmap(coverage, 0, 0);
            canvas.DrawBitmap(coverage, 0, 0, cut);
        }
        else
        {
            using var grow = SKImageFilter.CreateDilate(reach, reach);
            using var grown = new SKPaint { ImageFilter = grow };
            canvas.DrawBitmap(coverage, 0, 0, grown);
            canvas.DrawBitmap(coverage, 0, 0, cut);
        }
    }

    // A square max kernel is separable. Vectorize contiguous samples in both
    // passes and clamp at the edge, like the Skia filter. Apply the byte
    // DstOut rounding as the vertical pass writes the resulting ring.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DilateStrokeCoverage(SKBitmap coverage, int reach, SKBitmap result, SKRectI bounds)
    {
        int width = coverage.Width, height = coverage.Height;
        using var acrossLease = ScratchBitmaps.Mask(width, height);
        var across = acrossLease.Bitmap;
        var source = coverage.GetPixelSpan();
        var horizontal = across.GetPixelSpan();
        var output = result.GetPixelSpan();
        int sourceStride = coverage.RowBytes, horizontalStride = across.RowBytes, outputStride = result.RowBytes;
        int block = Vector<byte>.Count;
        for (int y = Math.Max(0, bounds.Top - reach); y < Math.Min(height, bounds.Bottom + reach); y++)
        {
            var input = source.Slice(y * sourceStride, width);
            var row = horizontal.Slice(y * horizontalStride, width);
            int x = bounds.Left;
            for (; x < Math.Min(reach, bounds.Right); x++) row[x] = Edge(x, input);
            for (; x + block <= Math.Min(width - reach, bounds.Right); x += block)
            {
                var value = new Vector<byte>(input.Slice(x - reach, block));
                for (int dx = 1 - reach; dx <= reach; dx++)
                {
                    var next = new Vector<byte>(input.Slice(x + dx, block));
                    value = Vector.Max(value, next);
                }
                value.CopyTo(row.Slice(x, block));
            }
            for (; x < bounds.Right; x++) row[x] = Edge(x, input);
        }
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            var row = output.Slice(y * outputStride, width);
            var original = source.Slice(y * sourceStride, width);
            var top = Math.Max(0, y - reach);
            var bottom = Math.Min(height - 1, y + reach);
            var topRow = horizontal.Slice(top * horizontalStride, width);
            int x = bounds.Left;
            for (; x + block <= bounds.Right; x += block)
            {
                var grown = new Vector<byte>(topRow.Slice(x, block));
                for (var k = top + 1; k <= bottom; k++)
                    grown = Vector.Max(grown, new Vector<byte>(horizontal.Slice(k * horizontalStride + x, block)));
                Vector.Widen(grown, out var low, out var high);
                Vector.Widen(~new Vector<byte>(original.Slice(x, block)), out var keepLow, out var keepHigh);
                Vector.Narrow(Divide255(low * keepLow), Divide255(high * keepHigh)).CopyTo(row.Slice(x, block));
            }
            for (; x < bounds.Right; x++)
            {
                var grown = topRow[x];
                for (var k = top + 1; k <= bottom; k++) grown = Math.Max(grown, horizontal[k * horizontalStride + x]);
                row[x] = (byte)((grown * (255 - original[x]) + 127) / 255);
            }
        }

        static Vector<ushort> Divide255(Vector<ushort> product)
        {
            var rounded = product + new Vector<ushort>(128);
            return (rounded + (rounded >> 8)) >> 8;
        }

        byte Edge(int x, ReadOnlySpan<byte> row)
        {
            var value = row[x];
            var end = Math.Min(width - 1, x + reach);
            for (int k = Math.Max(0, x - reach); k <= end; k++)
                value = Math.Max(value, row[k]);
            return value;
        }
    }

    /// <summary>Fills the coverage with a color at an opacity.</summary>
    private static void Tint(SKCanvas canvas, SKBitmap coverage, uint color, double opacity, SKColorSpace? workingSpace)
    {
        var tint = new SKColor(color).WithAlpha((byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255));

        // The color-filter overload only accepts implicit sRGB. Compose shaders so wide-gamut
        // working colors survive, and the coverage still supplies exactly the mask's alpha.
        using var mask = coverage.ToShader();
        using var colorShader = SKShader.CreateColor((SKColorF)tint, workingSpace);
        using var shader = SKShader.CreateBlend(SKBlendMode.SrcIn, mask, colorShader);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(SKRect.Create(0, 0, coverage.Width, coverage.Height), paint);
    }
}
