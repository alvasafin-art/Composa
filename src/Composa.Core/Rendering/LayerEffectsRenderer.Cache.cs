using Composa.Model;
using SkiaSharp;
using System.Runtime.CompilerServices;

namespace Composa.Rendering;

public static partial class LayerEffectsRenderer
{
    private readonly record struct Key(SKBitmap Pixels, SKBitmap? Mask, LayerEffects Effects, double FillOpacity,
        Region? Part = null)
    {
        public bool Includes(SKBitmap bitmap) => ReferenceEquals(Pixels, bitmap) || ReferenceEquals(Mask, bitmap);
        public bool Equals(Key other) => ReferenceEquals(Pixels, other.Pixels) && ReferenceEquals(Mask, other.Mask)
            && Effects == other.Effects && FillOpacity.Equals(other.FillOpacity) && Part == other.Part;
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Pixels),
            Mask == null ? 0 : RuntimeHelpers.GetHashCode(Mask), Effects, FillOpacity, Part);
    }

    // All CPU bands and sibling tiles of a frame request the same window. The
    // cache only retains this lightweight token, never the document or its tiles.
    internal sealed class Frame(SKRect bounds) : IDisposable
    {
        private volatile bool active = true;
        public SKRect Bounds { get; } = bounds;
        public long Number { get; private set; }
        public bool IsActive => active;

        // Called under the cache lock, and only for frames that use effects.
        public void Register()
        {
            if (Number == 0) Number = ++lastFrame;
        }

        public void Dispose() => active = false;
    }

    private sealed class Entry(Key key, SKBitmap image, int inset)
    {
        public Key Key { get; } = key;
        public (SKBitmap Image, int Inset) Result { get; } = (image, inset);
        public Frame? Frame { get; set; }
        public LinkedListNode<Slot>? Order { get; set; }
    }

    private sealed class Slot(Entry entry, long bytes)
    {
        public WeakReference<Entry> Entry { get; } = new(entry);
        public long Bytes { get; } = bytes;
    }

    private sealed class Pending
    {
        private readonly Lazy<(SKBitmap Image, int Inset)?> result;
        public Frame? Frame { get; set; }
        public bool Evict { get; set; }
        public bool Speculative { get; }
        public (SKBitmap Image, int Inset)? Result => result.Value;

        public Pending(Key key, Frame? frame, bool evict)
        {
            Frame = frame;
            Evict = evict;
            Speculative = !evict;
            result = new(() => Build(key, this));
        }
    }

    // Only the weak table owns the effects of a source. The LRU accounts for
    // their storage without extending the lifetime of the source pixels.
    private static readonly ConditionalWeakTable<SKBitmap, List<Entry>> Cache = new();
    private static readonly LinkedList<Slot> Lru = new();
    private static readonly Dictionary<Key, Pending> InFlight = [];
    private const int MaxEntries = 128;
    private const long Budget = 384L * 1024 * 1024;
    private const long LargeEffectBytes = 16L * 1024 * 1024;
    private static readonly SemaphoreSlim OpeningPreparation = new(1, 1);
    private static readonly SemaphoreSlim LargeBuild = new(1, 1);
    private static long lastFrame;
    private static long retainedBytes;
    private static long calculations;
    private static long calculatedPixels;

    static LayerEffectsRenderer() => Pixels.Invalidated += bitmap =>
    {
        // An open stroke keeps the full effect from when it began. Regional
        // entries are never built from mutable stroke pixels.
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
                if (!node.Value.Entry.TryGetTarget(out var entry)) RemoveSlot(node);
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

    internal static (SKBitmap Image, int Inset)? Cached(SKBitmap pixels, SKBitmap? mask, LayerEffects? effects,
        double fillOpacity, bool existingOnly)
    {
        if (effects?.Visible() is not { IsEmpty: false } visible) return null;
        return CachedVisible(pixels, mask, visible, fillOpacity, existingOnly, null);
    }

    internal static (SKBitmap Image, int Inset)? CachedVisible(SKBitmap pixels, SKBitmap? mask, LayerEffects visible,
        double fillOpacity, bool existingOnly, Frame? frame) =>
        Get(new(pixels, mask, visible, fillOpacity), frame, existingOnly);

    private static Entry? Find(Key key) =>
        Cache.TryGetValue(key.Pixels, out var entries) ? entries.Find(entry => entry.Key == key) : null;

    private static (SKBitmap Image, int Inset) Use(Entry hit, Frame? frame)
    {
        if (frame != null && (hit.Frame == null || hit.Frame.Number < frame.Number)) hit.Frame = frame;
        if (hit.Order is { } node && node != Lru.Last) { Lru.Remove(node); Lru.AddLast(node); }
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.EffectHit();
#endif
        return hit.Result;
    }

    private static (SKBitmap Image, int Inset)? Get(Key key, Frame? frame, bool existingOnly = false, bool evict = true)
    {
        Pending request;
        lock (Lru)
        {
            frame?.Register();
            if (Find(key) is { } hit) return Use(hit, frame);
            if (existingOnly) return null;
            if (!InFlight.TryGetValue(key, out request!))
                InFlight.Add(key, request = new Pending(key, frame, evict));
            else
            {
                if (!evict) return null; // Speculative open must never wait for a renderer.
                request.Evict = true;
                if (frame != null && (request.Frame == null || request.Frame.Number < frame.Number)) request.Frame = frame;
            }
        }

        // Concurrent bands share a computation. Wait outside the cache lock.
        return request.Result;
    }

    private static (SKBitmap Image, int Inset)? Build(Key key, Pending request)
    {
        var inputPixels = key.Part is { } part
            ? (long)part.Padded.Width * part.Padded.Height
            : EstimatedBytes(key.Pixels, key.Effects) / key.Pixels.BytesPerPixel;
        var large = !request.Speculative && inputPixels * key.Pixels.BytesPerPixel >= LargeEffectBytes;
        if (large) LargeBuild.Wait();
        try
        {
            Interlocked.Increment(ref calculations);
            Interlocked.Add(ref calculatedPixels, inputPixels);
            (SKBitmap Image, int Inset)? made;
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.EffectStarted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { made = RenderKey(key); }
            finally
            {
                CanvasPerformanceTrace.StageCompleted(key.Part == null ? "full effect" : "viewport effect region", started);
                CanvasPerformanceTrace.EffectCompleted(key.Pixels, key.Mask, key.Effects, key.FillOpacity);
            }
#else
            made = RenderKey(key);
#endif
            lock (Lru)
            {
                // Invalidation and clearing detach pending work. Existing callers
                // may finish drawing it but an obsolete result cannot be admitted.
                if (made is { } result && InFlight.GetValueOrDefault(key) == request)
                    Remember(key, result.Image, result.Inset, request.Frame, request.Evict);
            }
            return made;
        }
        finally
        {
            if (large) LargeBuild.Release();
            lock (Lru)
                if (InFlight.GetValueOrDefault(key) == request) InFlight.Remove(key);
        }
    }

    private static long FullStorage(long bytes) => bytes + bytes / 3; // Reserve for the attached half-size pyramid.

    private static bool Remember(Key key, SKBitmap image, int inset, Frame? frame = null, bool evict = true)
    {
        var bytes = (long)image.RowBytes * image.Height;
        if (key.Part == null) bytes = FullStorage(bytes);
        if (bytes > Budget || !(evict ? MakeRoom(bytes, frame) : RoomFor(bytes, 1))) return false;
        var entry = new Entry(key, image, inset) { Frame = frame };
        Cache.GetOrCreateValue(key.Pixels).Add(entry);
        entry.Order = Lru.AddLast(new Slot(entry, bytes));
        retainedBytes += bytes;
        return true;
    }

    private static bool MakeRoom(long bytes, Frame? frame)
    {
        if (Fits(bytes, 1)) return true;
        Prune();
        if (Fits(bytes, 1)) return true;

        // A miss must not evict a result already in use, or sweep last frame's
        // working set before this frame reaches it in layer order. A view that
        // changes keeps the prior frame for one repaint, then admits new work.
        List<Entry> victims = [];
        var recovered = 0L;
        for (var node = Lru.First; node != null; node = node.Next)
        {
            if (!node.Value.Entry.TryGetTarget(out var entry)) continue;
            if (entry.Frame is { } prior && (prior.IsActive || frame != null && prior.Number >= frame.Number - 1))
                continue;
            victims.Add(entry);
            recovered += node.Value.Bytes;
            if (!Fits(bytes - recovered, 1 - victims.Count)) continue;
            foreach (var victim in victims) Remove(victim);
            return true;
        }
        return false;
    }

    private static void Prune()
    {
        for (var node = Lru.First; node != null;)
        {
            var next = node.Next;
            if (!node.Value.Entry.TryGetTarget(out _)) RemoveSlot(node);
            node = next;
        }
    }

    private static bool Fits(long bytes, int entries) => retainedBytes + bytes <= Budget && Lru.Count + entries <= MaxEntries;

    private static bool RoomFor(long bytes, int entries)
    {
        if (Fits(bytes, entries)) return true;
        Prune();
        return Fits(bytes, entries);
    }

    private static long EstimatedBytes(SKBitmap pixels, LayerEffects effects)
    {
        var inset = Math.Max(2, effects.Margin());
        return (pixels.Width + inset * 2L) * (pixels.Height + inset * 2L) * pixels.BytesPerPixel;
    }

    /// <summary>Prepare independent small raster styles before a serial frame composes them in layer order.</summary>
    internal static void PrepareFrame(IReadOnlyList<Layer> layers, Frame frame, CancellationToken cancellation)
    {
        const int minLayers = 8;
        // Small frames finish quickly in layer order and need no worker fan-out.
        const long minWork = 1024 * 1024;
        if (layers.Count < minLayers || Environment.ProcessorCount < 2) return;
        int available;
        long availableBytes;
        lock (Lru)
        {
            // Existing work can still be used by another frame. Speculation
            // uses available slots and never evicts another frame's styles.
            if (Lru.Count > MaxEntries - minLayers) Prune();
            available = MaxEntries - Lru.Count;
            availableBytes = Budget - retainedBytes;
            if (available < minLayers) return;
        }

        var keys = new HashSet<Key>();
        long work = 0;
        foreach (var layer in layers)
        {
            if (keys.Count >= available) break;
            if (!layer.Visible || layer.Opacity <= 0 || layer.Kind != LayerKind.Raster || layer.Clipped ||
                layer.HasWarp || layer.IsSmartObject || layer.FilterSource != null || layer.VectorMask != null ||
                layer.MaskTransform != null || layer.MaskFeather != 0 || layer.MaskDensity != 1 ||
                layer.Pixels is not { } pixels || pixels.ByteCount >= LargeEffectBytes || Pixels.IsLive(pixels) ||
                !frame.Bounds.IntersectsWith(layer.VisibleBounds) || layer.Effects?.Visible() is not { IsEmpty: false } style)
                continue;
            var mask = layer.RenderMask();
            if (mask != null && (Pixels.IsLive(mask) || mask.Width != pixels.Width || mask.Height != pixels.Height)) continue;
            var key = new Key(pixels, mask, style, layer.FillOpacity);
            var bytes = EstimatedBytes(pixels, style);
            var retained = FullStorage(bytes);
            if (bytes >= LargeEffectBytes || retained > availableBytes) continue;
            lock (Lru)
                if (Find(key) != null || InFlight.ContainsKey(key)) continue;
            if (!keys.Add(key)) continue;
            work += bytes / pixels.BytesPerPixel;
            availableBytes -= retained;
        }
        if (keys.Count < minLayers || work < minWork) return;
        Parallel.ForEach(keys, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation },
            key => { _ = Get(key, frame, evict: false); });
    }

    // A load owns these pixels until publication. Avoid evicting other tabs or
    // publishing a speculative result after its input has been invalidated.
    private static void PrepareEntry(Key key)
    {
        lock (Lru)
            if (!RoomFor(FullStorage(EstimatedBytes(key.Pixels, key.Effects)), 1)) return;
        if (!LargeBuild.Wait(0)) return;
        try { _ = Get(key, null, evict: false); }
        finally { LargeBuild.Release(); }
    }

    private static void Remove(Entry entry)
    {
        if (Cache.TryGetValue(entry.Key.Pixels, out var entries)) entries.Remove(entry);
        if (entry.Order is { } node) RemoveSlot(node);
        entry.Order = null;
        // An in-progress render or an SKImage wrapper can still use this result.
    }

    private static void RemoveSlot(LinkedListNode<Slot> node)
    {
        retainedBytes -= node.Value.Bytes;
        Lru.Remove(node);
    }

    internal static (int Entries, long Bytes, long Calculations, long Pixels) CacheStatistics()
    {
        lock (Lru)
        {
            Prune();
            return (Lru.Count, retainedBytes, Interlocked.Read(ref calculations), Interlocked.Read(ref calculatedPixels));
        }
    }

#if CANVAS_PERFORMANCE
    internal static long MeasureCacheBytes() => CacheStatistics().Bytes;
#endif

    /// <summary>Drops every cached result, for tests and when memory is short.</summary>
    public static void ClearCache()
    {
        lock (Lru)
        {
            Cache.Clear();
            Lru.Clear();
            InFlight.Clear();
            retainedBytes = 0;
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
                layer.Pixels is { } pixels && pixels.ByteCount >= LargeEffectBytes && layer.Effects != null)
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
                if (required < LargeEffectBytes) continue;
                bytes += FullStorage(required);
                if (bytes > Budget / 2 || candidates.Count >= MaxEntries / 2) return false;
                candidates.Add(layer);
            }
            return true;
        }
    }

}
