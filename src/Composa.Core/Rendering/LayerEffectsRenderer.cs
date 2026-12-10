using Composa.Model;
using SkiaSharp;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Composa.Rendering;

/// <summary>
/// Draws a layer's effects around its pixels. The result is the layer as it should appear (shadow and glow behind,
/// stroke around, pixels on top, overlay, inner glow and inner shadow over them) on a canvas grown by <c>Inset</c> pixels on every side,
/// so the caller places it by shifting the layer's own matrix by the same amount. The last few results are kept, so
/// redrawing the canvas does not rebuild them.
/// </summary>
public static class LayerEffectsRenderer
{
    public const long MaxPixels = 100_000_000;

    private readonly record struct Key(SKBitmap Pixels, SKBitmap? Mask, LayerEffects Effects, double FillOpacity)
    {
        public bool Includes(SKBitmap bitmap) => ReferenceEquals(Pixels, bitmap) || ReferenceEquals(Mask, bitmap);
        public bool Equals(Key other) => ReferenceEquals(Pixels, other.Pixels) && ReferenceEquals(Mask, other.Mask)
            && Effects == other.Effects && FillOpacity.Equals(other.FillOpacity);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Pixels),
            Mask == null ? 0 : RuntimeHelpers.GetHashCode(Mask), Effects, FillOpacity);
    }

    private sealed class Entry(Key key, SKBitmap image, int inset)
    {
        public Key Key { get; } = key;
        public (SKBitmap Image, int Inset) Result { get; } = (image, inset);
        public long Bytes { get; } = (long)image.RowBytes * image.Height;
        public LinkedListNode<WeakReference<Entry>>? Order { get; set; }
    }

    private sealed class Pending
    {
        public Lazy<(SKBitmap Image, int Inset)?> Result { get; }
        public Pending(Key key) => Result = new(() => Complete(key, this));
    }

    // The cache cannot keep a layer's pixels (and thus its native surface) alive after
    // its last project, snapshot or render releases them. The LRU only indexes the owners.
    private static readonly ConditionalWeakTable<SKBitmap, List<Entry>> Cache = new();
    private static readonly LinkedList<WeakReference<Entry>> Lru = new();
    private static readonly Dictionary<Key, Pending> InFlight = [];
    // Cache by bytes first. A small count cap causes stacks with many small styled
    // layers to evict each other and rebuild in draw order on every repaint.
    private const int MaxEntries = 128;
    private const long Budget = 384L * 1024 * 1024;
    private static readonly SemaphoreSlim OpeningPreparation = new(1, 1);

    static LayerEffectsRenderer() => Pixels.Invalidated += bitmap =>
    {
        // A stroke in progress keeps its effects from the moment it started; the final pixels are rendered once it ends.
        if (Pixels.IsLive(bitmap)) return;
        Forget(key => key.Includes(bitmap));
    };

    internal static void Forget(IReadOnlySet<SKBitmap> owned) =>
        Forget(key => owned.Contains(key.Pixels) || (key.Mask != null && owned.Contains(key.Mask)));

    private static void Forget(Func<Key, bool> matches)
    {
        lock (Lru)
        {
            for (var node = Lru.First; node != null;)
            {
                var next = node.Next;
                if (!node.Value.TryGetTarget(out var entry)) Lru.Remove(node);
                else if (matches(entry.Key)) Remove(entry);
                node = next;
            }
            foreach (var key in InFlight.Keys.Where(matches).ToArray()) InFlight.Remove(key);
        }
    }

    /// <summary>
    /// The layer's pixels, through its mask, with its visible effects around them; null when there is nothing to
    /// draw or the result would be too large, in which case the caller draws the layer as it is.
    /// </summary>
    public static (SKBitmap Image, int Inset)? Cached(SKBitmap pixels, SKBitmap? mask, LayerEffects? effects, double fillOpacity = 1)
        => Cached(pixels, mask, effects, fillOpacity, existingOnly: false);

    internal static (SKBitmap Image, int Inset)? Cached(SKBitmap pixels, SKBitmap? mask, LayerEffects? effects, double fillOpacity, bool existingOnly)
    {
        if (effects == null) return null;
        var visible = effects.Visible();
        if (visible.IsEmpty) return null;
        var key = new Key(pixels, mask, visible, fillOpacity);
        Pending pending;
        lock (Lru)
        {
            if (Cache.TryGetValue(pixels, out var entries) && entries.Find(e => e.Key == key) is { } hit)
            {
                if (hit.Order is { } node && node != Lru.Last) { Lru.Remove(node); Lru.AddLast(node); }
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.EffectHit();
#endif
                return hit.Result;
            }
            if (existingOnly) return null;
            if (!InFlight.TryGetValue(key, out pending!))
                InFlight.Add(key, pending = new Pending(key));
        }
        // Only threads asking for this key share the calculation. There is no cache
        // lock held while Skia builds the effect or another band draws its own layer.
        return pending.Result.Value;
    }

    private static (SKBitmap Image, int Inset)? Complete(Key key, Pending request)
    {
        try
        {
            (SKBitmap Image, int Inset)? made;
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.EffectStarted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { made = Render(key.Pixels, key.Mask, key.Effects, key.FillOpacity); }
            finally
            {
                CanvasPerformanceTrace.StageCompleted("full effect", started);
                CanvasPerformanceTrace.EffectCompleted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
            }
#else
            made = Render(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
#endif
            lock (Lru)
            {
                // Invalidation or clearing the cache can detach an in-flight request.
                // Its original callers can finish; the old image must not reenter the cache.
                if (made is { } result && InFlight.GetValueOrDefault(key) == request)
                    Remember(key, result.Image, result.Inset);
            }
            return made;
        }
        finally
        {
            lock (Lru)
                if (InFlight.GetValueOrDefault(key) == request) InFlight.Remove(key);
        }
    }

    private static void Remember(Key key, SKBitmap image, int inset)
    {
        var entry = new Entry(key, image, inset);
        Cache.GetOrCreateValue(key.Pixels).Add(entry);
        entry.Order = Lru.AddLast(new WeakReference<Entry>(entry));
        Trim();
    }

    private static void Trim()
    {
        var bytes = BytesInLru();
        while (Lru.First is { } first && (Lru.Count > MaxEntries || (Lru.Count > 1 && bytes > Budget)))
        {
            if (first.Value.TryGetTarget(out var entry))
            {
                bytes -= entry.Bytes;
                Remove(entry);
            }
            else Lru.Remove(first);
        }
    }

    private static long BytesInLru()
    {
        long bytes = 0;
        for (var node = Lru.First; node != null;)
        {
            var next = node.Next;
            if (node.Value.TryGetTarget(out var entry)) bytes += entry.Bytes;
            else Lru.Remove(node);
            node = next;
        }
        return bytes;
    }

    private static bool RoomFor(long bytes, int entries) => BytesInLru() + bytes <= Budget && Lru.Count + entries <= MaxEntries;

    private static long EstimatedBytes(SKBitmap pixels, LayerEffects effects)
    {
        var inset = Math.Max(2, effects.Margin());
        return (pixels.Width + inset * 2L) * (pixels.Height + inset * 2L) * pixels.BytesPerPixel;
    }

    // A load owns these pixels exclusively until publication. Other tabs' cache entries
    // can only be inspected here, never evicted. Normal Cached/Complete stays unchanged.
    private static void PrepareEntry(Key key)
    {
        lock (Lru)
        {
            if (Cache.TryGetValue(key.Pixels, out var entries) && entries.Exists(entry => entry.Key == key)) return;
            if (InFlight.ContainsKey(key) || !RoomFor(EstimatedBytes(key.Pixels, key.Effects), 1)) return;
        }
        (SKBitmap Image, int Inset)? made;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.EffectStarted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { made = Render(key.Pixels, key.Mask, key.Effects, key.FillOpacity); }
        finally
        {
            CanvasPerformanceTrace.StageCompleted("full effect", started);
            CanvasPerformanceTrace.EffectCompleted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
        }
#else
        made = Render(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
#endif
        if (made is not { } result) return;
        var retained = false;
        try
        {
            lock (Lru)
            {
                if (!InFlight.ContainsKey(key) &&
                    !(Cache.TryGetValue(key.Pixels, out var entries) && entries.Exists(entry => entry.Key == key)) &&
                    RoomFor((long)result.Image.RowBytes * result.Image.Height, 1))
                {
                    Remember(key, result.Image, result.Inset);
                    retained = true;
                }
            }
        }
        finally { if (!retained) result.Image.Dispose(); }
    }
    private static void Remove(Entry entry)
    {
        if (Cache.TryGetValue(entry.Key.Pixels, out var entries)) entries.Remove(entry);
        if (entry.Order is { } node) Lru.Remove(node);
        entry.Order = null;
        // An in-progress render or an SKImage wrapper can still use this result.
    }

#if CANVAS_PERFORMANCE
    internal static long MeasureCacheBytes() { lock (Lru) return BytesInLru(); }
#endif

    /// <summary>Drops every cached result, for tests and when memory is short.</summary>
    public static void ClearCache()
    {
        lock (Lru)
        {
            Cache.Clear();
            Lru.Clear();
            InFlight.Clear();
        }
    }

    /// <summary>
    /// Prepares ordinary raster styles on an exclusively owned, unpublished loaded document.
    /// Uses the normal cache and exact render path for large raster styles without evicting other tabs.
    /// Text, shapes, Warp, smart objects, filters, small styles and large stacks stay lazy.
    /// </summary>
    public static void PrepareForOpen(Document document, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        // Keep small and text-only files on their original path, including first-call JIT cost.
        foreach (var layer in document.AllLayers())
            if (layer.Text == null && layer.Shape == null && !layer.HasWarp && !layer.IsSmartObject && layer.FilterSource == null &&
                layer.Pixels is { } pixels && pixels.ByteCount >= 16L * 1024 * 1024 && layer.Effects != null)
            {
                if (!OpeningPreparation.Wait(0)) return; // At most one speculative preparation; never queue or block.
                try { PrepareOpenCore(document, cancellation); }
                finally { OpeningPreparation.Release(); }
                return;
            }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PrepareOpenCore(Document document, CancellationToken cancellation)
    {
        List<Layer> candidates = [];
        long bytes = 0;
        // Keep room for another tab's cache and avoid warming a stack that evicts itself.
        if (!Collect(document.Layers)) return;
        lock (Lru) if (!RoomFor(bytes, candidates.Count)) return;
        try
        {
            foreach (var layer in candidates)
            {
                cancellation.ThrowIfCancellationRequested();
                PrepareEntry(new(layer.Pixels!, layer.RenderMask(), layer.Effects!.Visible(), layer.FillOpacity));
            }
            cancellation.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            ForgetPrepared();
            throw;
        }
        catch (Exception error) when (error is OutOfMemoryException or InvalidOperationException or ArgumentException)
        {
            // Optional preparation must not make a previously openable file fail to load.
            // Its normal renderer remains authoritative if cache preparation cannot finish.
            ForgetPrepared();
        }

        void ForgetPrepared()
        {
            var sources = candidates.Select(layer => layer.Pixels!).ToHashSet(ReferenceEqualityComparer.Instance);
            Forget(key => sources.Contains(key.Pixels));
        }

        bool Collect(IReadOnlyList<Layer> layers)
        {
            foreach (var layer in layers)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!layer.Visible || layer.Opacity <= 0) continue;
                if (layer.IsGroup)
                {
                    if (layer.Clipped) return false;
                    if (!Collect(layer.Children)) return false;
                    continue;
                }
                if (layer.Effects?.Visible() is not { IsEmpty: false } effects) continue;
                if (layer.Text != null || layer.Shape != null) continue;
                if (layer.Kind != LayerKind.Raster || layer.HasWarp || layer.IsSmartObject || layer.FilterSource != null ||
                    layer.Clipped || layer.Pixels is not { } pixels ||
                    Pixels.IsLive(pixels) || layer.VectorMask != null || layer.MaskTransform != null ||
                    layer.MaskDensity != 1 || layer.MaskFeather != 0 || !layer.MaskLinked ||
                    layer.Mask is { } mask && (mask.Width != pixels.Width || mask.Height != pixels.Height)) return false;
                var inset = Math.Max(2, effects.Margin());
                long width = pixels.Width + inset * 2L, height = pixels.Height + inset * 2L;
                if (width * height > MaxPixels || width > Document.MaxSide * 2 || height > Document.MaxSide * 2) return false;
                var required = width * height * pixels.BytesPerPixel;
                if (required < 16L * 1024 * 1024) continue;
                bytes += required;
                if (bytes > Budget / 2 || candidates.Count >= MaxEntries / 2) return false;
                candidates.Add(layer);
            }
            return true;
        }
    }

    internal sealed record Patch(Guid LayerId, SKBitmap Image, int Inset, SKPointI Offset, SKSize Scale, bool OwnsImage = true) : IDisposable
    {
        public void Dispose() { if (OwnsImage) Image.Dispose(); }
    }

    // A reduced render needs the full mip grid to retain Skia's exact sampling
    // phase. Reuse its storage during the stroke and clear only the previous patch.
    internal sealed class PatchGrid : IDisposable
    {
        private SKBitmap? bitmap;
        private SKRectI previous;

        public SKBitmap ForPatch(SKBitmap source, int width, int height, SKRectI area)
        {
            if (bitmap == null || bitmap.Width != width || bitmap.Height != height)
            {
                var next = Pixels.NewLike(source, width, height);
                bitmap?.Dispose();
                bitmap = next;
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.SurfaceAllocated("effect view sampling grid", bitmap);
#endif
            }
            else
            {
                var pixels = bitmap.GetPixelSpan();
                var bytes = bitmap.BytesPerPixel;
                for (var y = previous.Top; y < previous.Bottom; y++)
                    pixels.Slice(y * bitmap.RowBytes + previous.Left * bytes, previous.Width * bytes).Clear();
            }
            previous = area;
            return bitmap;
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
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.SurfaceAllocated("effect retained after stroke", result);
#endif
            Remember(key, result, inset);
            basis.SeedLevels(layer, result);
            basis.Updated = null;
            return true;
        }
    }

    // The raster blur's three box passes fit within three sigmas. Allow extra
    // pixels for rounding the windows and for a fractional shadow offset.
    internal static int PatchHalo(LayerEffects effects) => (int)Math.Ceiling(Math.Max(
        Math.Max(effects.Stroke?.Size ?? 0, (effects.OuterGlow?.Size ?? 0) * 1.5),
        Math.Max((effects.Shadow?.Distance ?? 0) + (effects.Shadow?.Blur ?? 0) * 1.5,
            Math.Max((effects.InnerShadow?.Distance ?? 0) + (effects.InnerShadow?.Blur ?? 0) * 1.5,
                (effects.InnerGlow?.Size ?? 0) * 1.5)))) + 4;

    /// <summary>Only translated raster content with spatially local effects takes the patch path.</summary>
    internal static LayerEffects? PatchEffects(Layer layer)
    {
        if (layer.Pixels == null || layer.IsSmartObject || layer.FilterSource != null || layer.HasWarp
            || layer.VectorMask != null || layer.MaskTransform != null || layer.MaskFeather > 0) return null;
        var m = layer.Matrix;
        if (m.ScaleX != 1 || m.ScaleY != 1 || m.SkewX != 0 || m.SkewY != 0 || m.Persp0 != 0 || m.Persp1 != 0 || m.Persp2 != 1
            || m.TransX != MathF.Round(m.TransX) || m.TransY != MathF.Round(m.TransY)) return null;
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
        var halo = PatchHalo(effects) + (nativeGrid ? 0 : 2 * stride);
        var region = localTarget;
        region.Inflate(halo, halo);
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
        var image = RenderBrushArea(pixels, layer.RenderMask(), effects, layer.FillOpacity, region);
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
                Pixels.Invalidate(positioned);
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
        var halo = PatchHalo(effects with
        {
            Shadow = effects.Shadow is { } shadow ? shadow with { Distance = 0 } : null,
            InnerShadow = effects.InnerShadow is { } inner ? inner with { Distance = 0 } : null
        });
        var region = Geometry.RoundOut(inverse.MapRect(documentBounds));
        region.Inflate(halo, halo);
        var inset = effects.Margin();
        region = SKRectI.Intersect(region, new SKRectI(-inset, -inset, pixels.Width + inset, pixels.Height + inset));
        if (region.IsEmpty || (long)region.Width * region.Height * pixels.BytesPerPixel > DocumentLimits.MaxSurfaceBytes) return null;
        return new(layer.Id, RenderArea(pixels, mask, effects, layer.FillOpacity, region, sampleShiftedSource: true), 0,
            new SKPointI(region.Left, region.Top), new SKSize(1, 1));
    }

    internal static SKBitmap RenderBrushArea(SKBitmap pixels, SKBitmap? mask, LayerEffects effects, double fillOpacity, SKRectI area)
    {
        // Outside effects are entirely behind opaque paint. Once the whole padded patch
        // is opaque, copying its color pixels produces the same image as rendering the styles.
        if (mask == null && fillOpacity == 1 && effects.Stroke?.Inside != true && effects.ColorOverlay == null && effects.GradientOverlay == null && effects.InnerGlow == null && effects.InnerShadow == null && IsOpaquePatch(pixels, area))
        {
            var opaque = Pixels.NewLike(pixels, area.Width, area.Height);
            DocumentRenderer.CopyRows(pixels, new SKPointI(area.Left, area.Top), opaque, opaque.Info.Rect);
            return opaque;
        }

        var halo = PatchHalo(effects);
        var bands = (long)area.Width * area.Height >= 180_000
            ? Math.Min(Math.Min(4, Environment.ProcessorCount), area.Height / Math.Max(128, halo * 2)) : 1;
        if (bands <= 1) return RenderArea(pixels, mask, effects, fillOpacity, area);
        var result = Pixels.NewLike(pixels, area.Width, area.Height);
        try
        {
            Parallel.For(0, bands, band =>
            {
                var top = area.Height * band / bands;
                var bottom = area.Height * (band + 1) / bands;
                var paddedTop = Math.Max(0, top - halo);
                var paddedBottom = Math.Min(area.Height, bottom + halo);
                var padded = new SKRectI(area.Left, area.Top + paddedTop, area.Right, area.Top + paddedBottom);
                using var image = RenderArea(pixels, mask, effects, fillOpacity, padded);
                DocumentRenderer.CopyRows(image, new SKPointI(0, top - paddedTop), result,
                    new SKRectI(0, top, area.Width, bottom));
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
        bool sampleShiftedSource = false)
    {
        var width = area.Width;
        var height = area.Height;
        var x = -area.Left;
        var y = -area.Top;
        var result = Pixels.NewLike(pixels, width, height);
        using var canvas = new SKCanvas(result);

        // The layer as it is shown: its pixels through its mask, with room around them for the effects.
        using var shownLease = ScratchBitmaps.Like(pixels, width, height);
        var shown = shownLease.Bitmap;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.SurfaceAllocated("effect result", result);
        CanvasPerformanceTrace.SurfaceAllocated("effect masked source", shown);
#endif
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
        using (var coverageCanvas = new SKCanvas(coverage)) DrawBorrowed(coverageCanvas, shown);


        if (visible.Shadow is { Opacity: > 0 } shadow)
        {
            var (dx, dy) = shadow.Offset;
            using var movedLease = ScratchBitmaps.Mask(width, height);
            var moved = movedLease.Bitmap;
            RenderShift(moved, (float)dx, (float)dy, (float)(shadow.Blur / 2));
            Tint(canvas, moved, shadow.Color, shadow.Opacity, pixels.ColorSpace);
        }
        if (visible.OuterGlow is { Opacity: > 0, Size: > 0 } glow)
        {
            // The shape softened on every side, with the shape itself cut out so a translucent layer is not lit from
            // behind by its own glow. Half the size as sigma puts the visible edge of the glow about a size away.
            using var softLease = ScratchBitmaps.Mask(width, height);
            var soft = softLease.Bitmap;
            Shifted(coverage, soft, 0, 0, (float)(glow.Size / 2));
            using (var cutCanvas = new SKCanvas(soft))
            using (var cut = new SKPaint { BlendMode = SKBlendMode.DstOut })
                cutCanvas.DrawBitmap(coverage, 0, 0, cut);
            Tint(canvas, soft, glow.Color, glow.Opacity, pixels.ColorSpace);
        }
        // An outside stroke sits behind the layer's own pixels; an inside one is drawn over them, or the pixels would
        // simply cover it.
        var stroke = visible.Stroke is { Size: > 0, Opacity: > 0 } s ? s : null;
        if (stroke is { Inside: false })
        {
            using var ringLease = ScratchBitmaps.Mask(width, height);
            var ring = ringLease.Bitmap;
            FillRing(coverage, stroke, ring);
            Tint(canvas, ring, stroke.Color, stroke.Opacity, pixels.ColorSpace);
        }
        if (visible.GradientOverlay is { Opacity: > 0 } gradient)
        {
            var radians = gradient.Angle * Math.PI / 180;
            var dx = (float)Math.Cos(radians); var dy = (float)-Math.Sin(radians);
            var center = new SKPoint(x + pixels.Width / 2f, y + pixels.Height / 2f);
            var reach = (Math.Abs(dx) * pixels.Width + Math.Abs(dy) * pixels.Height) / 2f * (float)(gradient.Scale / 100);
            var colors = (gradient.Ramp ?? GradientRamp.Between(gradient.StartColor, gradient.EndColor)).ShaderColors(gradient.Reverse);
            using var shader = gradient.Radial
                ? Pixels.WorkingGradient(shown, center, center, colors, true, Math.Max(pixels.Width, pixels.Height) / 2f * (float)(gradient.Scale / 100))
                : Pixels.WorkingGradient(shown, new SKPoint(center.X - dx * reach, center.Y - dy * reach), new SKPoint(center.X + dx * reach, center.Y + dy * reach), colors, false);
            using var shownCanvas = new SKCanvas(shown);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.SrcATop, Color = SKColors.White.WithAlpha((byte)Math.Round(gradient.Opacity * 255)) };
            shownCanvas.DrawRect(SKRect.Create(0, 0, shown.Width, shown.Height), paint);
        }
        if (visible.ColorOverlay is { Opacity: > 0 } overlay)
        {
            MixColorOverlay(shown, overlay, fillOpacity);
            DrawBorrowed(canvas, shown);
        }
        else using (var fill = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(fillOpacity, 0, 1) * 255)) })
            DrawBorrowed(canvas, shown, fill);
        if (visible.InnerGlow is { Opacity: > 0, Size: > 0 } innerGlow)
        {
            // The shape softened inward: what is inside it but not inside its blurred self, kept to the layer's own shape.
            using var softLease = ScratchBitmaps.Mask(width, height);
            var soft = softLease.Bitmap;
            Shifted(coverage, soft, 0, 0, (float)(innerGlow.Size / 2));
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
        if (visible.InnerShadow is { Opacity: > 0 } inner)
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
        if (stroke is { Inside: true })
        {
            using var ringLease = ScratchBitmaps.Mask(width, height);
            var ring = ringLease.Bitmap;
            FillRing(coverage, stroke, ring);
            Tint(canvas, ring, stroke.Color, stroke.Opacity, pixels.ColorSpace);
        }
        canvas.Flush();
        return result;

        void RenderShift(SKBitmap target, float dx, float dy, float sigma)
        {
            if (!sampleShiftedSource)
            {
                Shifted(coverage, target, dx, dy, sigma);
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
    private static void Shifted(SKBitmap coverage, SKBitmap moved, float dx, float dy, float sigma)
    {
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.SurfaceAllocated("effect shifted coverage", moved);
#endif
        if (!GpuAcceleration.TryLayerEffectBlur(coverage, moved, dx, dy, sigma))
            DrawShifted(coverage, moved, dx, dy, sigma);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted(dx == 0 && dy == 0 ? "stationary blur" : "offset blur", started);
#endif

    }

    internal static void DrawShifted(SKBitmap coverage, SKBitmap target, float dx, float dy, float sigma)
    {
        using var canvas = new SKCanvas(target);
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

    private static void FillRing(SKBitmap coverage, StrokeEffect stroke, SKBitmap ring)
    {
        var reach = Math.Max(1, (int)Math.Round(stroke.Size));
        if (!GpuAcceleration.TryStrokeRing(coverage, ring, reach, stroke.Inside))
            DrawStrokeRing(coverage, ring, reach, stroke.Inside);
    }

    internal static void DrawStrokeRing(SKBitmap coverage, SKBitmap ring, int reach, bool inside)
    {
        ring.Erase(SKColors.Transparent);
        using var canvas = new SKCanvas(ring);
        using var cut = new SKPaint { BlendMode = SKBlendMode.DstOut };
        if (!inside && Vector.IsHardwareAccelerated && reach <= 8)
        {
            // Work on the actual Alpha8 plane. Skia's general image-filter path for
            // morphology runs in color, even though every sample here is coverage.
            using var edgeLease = ScratchBitmaps.Mask(coverage.Width, coverage.Height);
            var edge = edgeLease.Bitmap;
            DilateStrokeCoverage(coverage, reach, edge);
            DrawBorrowed(canvas, edge);
            canvas.DrawBitmap(coverage, 0, 0, cut);
        }
        else if (inside)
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
    // passes and clamp at the edge, like the Skia filter. Use the same Skia
    // DstOut blend in Ring for exact partial-alpha and antialiased coverage.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DilateStrokeCoverage(SKBitmap coverage, int reach, SKBitmap result)
    {
        int width = coverage.Width, height = coverage.Height;
        using var acrossLease = ScratchBitmaps.Mask(width, height);
        var across = acrossLease.Bitmap;
        var source = coverage.GetPixelSpan();
        var horizontal = across.GetPixelSpan();
        var output = result.GetPixelSpan();
        int sourceStride = coverage.RowBytes, horizontalStride = across.RowBytes, outputStride = result.RowBytes;
        int block = Vector<byte>.Count;
        for (int y = 0; y < height; y++)
        {
            var input = source.Slice(y * sourceStride, width);
            var row = horizontal.Slice(y * horizontalStride, width);
            int x = 0;
            for (; x < Math.Min(reach, width); x++) row[x] = Edge(x, input);
            for (; x + block <= width - reach; x += block)
            {
                var value = new Vector<byte>(input.Slice(x - reach, block));
                for (int dx = 1 - reach; dx <= reach; dx++)
                {
                    var next = new Vector<byte>(input.Slice(x + dx, block));
                    value = Vector.Max(value, next);
                }
                value.CopyTo(row.Slice(x, block));
            }
            for (; x < width; x++) row[x] = Edge(x, input);
        }
        for (int y = 0; y < height; y++)
        {
            var row = output.Slice(y * outputStride, width);
            var top = Math.Max(0, y - reach);
            var bottom = Math.Min(height - 1, y + reach);
            horizontal.Slice(top * horizontalStride, width).CopyTo(row);
            for (int k = top + 1; k <= bottom; k++)
            {
                var input = horizontal.Slice(k * horizontalStride, width);
                int x = 0;
                for (; x + block <= width; x += block)
                {
                    var value = new Vector<byte>(row.Slice(x, block));
                    var next = new Vector<byte>(input.Slice(x, block));
                    Vector.Max(value, next).CopyTo(row.Slice(x, block));
                }
                for (; x < width; x++) row[x] = Math.Max(row[x], input[x]);
            }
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
