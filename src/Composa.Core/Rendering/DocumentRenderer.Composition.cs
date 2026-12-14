using System.Buffers;
using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    // These folders render their children directly into the parent backdrop.
    // Preserve clipping boundaries when exposing their children as checkpoints.
    private static IReadOnlyList<Layer> ExpandPassThrough(IReadOnlyList<Layer> layers)
    {
        List<Layer>? flattened = null;
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (!layer.IsGroup || !layer.Visible || layer.Opacity != 1 || layer.Blend != BlendMode.PassThrough ||
                !layer.BlendIf.IsIdentity || layer.Pixels != null || layer.Mask != null || layer.VectorMask != null ||
                layer.Effects != null || layer.Clipped || i + 1 < layers.Count && layers[i + 1].Clipped)
            {
                flattened?.Add(layer);
                continue;
            }
            flattened ??= new List<Layer>(layers.Take(i));
            var children = ExpandPassThrough(layer.Children);
            var first = 0;
            while (first < children.Count && children[first].Clipped) first++;
            for (var child = first; child < children.Count; child++) flattened.Add(children[child]);
        }
        return flattened ?? layers;
    }
    private sealed class CompositionPlan
    {
        internal const int TileWidth = 128;
        private readonly Checkpoint[] checkpoints;
        private readonly record struct Checkpoint(int End, Prefix Prefix);
        internal bool CanCutColumns { get; }

        private CompositionPlan(Checkpoint[] checkpoints, bool canCutColumns)
            => (this.checkpoints, CanCutColumns) = (checkpoints, canCutColumns);

        internal static CompositionPlan? Create(Document document, IReadOnlyList<Layer> layers, RenderView view, RenderOptions? options, SKRectI extent, SKRectI changed,
            int bandHeight, int margin, bool allowLocalColumns)
        {
            if (layers.Count < 2 || options?.PreparedLevels != null || options?.PreparedEffects != null) return null;
            var bytesPerPixel = document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4;
            if (extent == changed && (long)extent.Width * extent.Height * bytesPerPixel > CompositionTiles.FrameBudget)
                return null;
            // Integer translations preserve both the Skia sample phase and the adjustment's document grid.
            bool canRebaseView = view.Scale == 1 && view.OutputOffset == null
                && view.Origin.X == MathF.Round(view.Origin.X) && view.Origin.Y == MathF.Round(view.Origin.Y)
                && Math.Abs(view.Origin.X) < 1_000_000 && Math.Abs(view.Origin.Y) < 1_000_000;
            int blurs = 0;
            var canCutColumns = canRebaseView && CanCut(layers, root: true);
            var firstBand = (changed.Top - extent.Top) / bandHeight;
            var lastBand = (changed.Bottom - 1 - extent.Top) / bandHeight;
            var bandCount = Math.Max(1, lastBand - firstBand + 1);
            var height = Math.Min((long)bandHeight * bandCount, extent.Height) + 2L * margin * bandCount;
            var width = (canCutColumns && allowLocalColumns && changed.Width < extent.Width
                ? Math.Min(extent.Width, changed.Width + 2L * (TileWidth - 1)) : extent.Width) + 2L * margin;
            var bytes = width * height * bytesPerPixel;
            // Keep headroom for a second view or a preceding revision. Oversize full
            // frames still use the band renderer. Their next small update may cache its own strips.
            if (bytes > CompositionTiles.FrameBudget || width > int.MaxValue)
                return canCutColumns ? new([], true) : null;
            var tileCount = (width + TileWidth - 1) / TileWidth * bandCount;
            var states = new List<NodeStamp>();
            var checkpoints = new List<Checkpoint>(4);
            var active = document.ActiveLayerId;
            bool clipIndependent = true;
            bool rebaseSafe = canRebaseView;
            bool activeCheckpoint = false;
            int activeEnd = -1;
            int stableEnd = 0;
            for (var start = 0; start < layers.Count;)
            {
                var end = start + 1;
                while (end < layers.Count && layers[end].Clipped) end++;
                if (!activeCheckpoint && active is { } id)
                {
                    for (var i = start; i < end; i++)
                    {
                        if (!ContainsLayer(Resolve(layers[i], options), id)) continue;
                        Save(start);
                        activeEnd = start;
                        activeCheckpoint = true;
                        break;
                    }
                }
                var count = states.Count;
                if (!Collect(layers, start, end, states, ref clipIndependent) || states.Count > 4096)
                {
                    states.RemoveRange(count, states.Count - count);
                    break;
                }
                stableEnd = end;
                start = end;
                // Keep a checkpoint in the middle for edits below the selected layer.
                if (layers.Count >= 16 && start >= layers.Count / 2 && checkpoints.Count == 0 && !activeCheckpoint) Save(start);
            }
            Save(stableEnd);
            // Admit only a working set that fits. Favor the checkpoint below the
            // edit target, then the deepest stable result, then the optional midpoint.
            var selected = new List<Checkpoint>(checkpoints.Count);
            long charge = 0;
            foreach (var point in checkpoints.OrderByDescending(point => point.End == activeEnd).ThenByDescending(point => point.End))
            {
                var cost = bytes + tileCount * CompositionTiles.MetadataBytes(point.Prefix);
                if (cost + charge > CompositionTiles.FrameBudget ||
                    tileCount * (selected.Count + 1) > CompositionTiles.MaxEntries / 2) continue;
                selected.Add(point with { Prefix = CompositionTiles.Intern(point.Prefix) });
                charge += cost;
            }
            selected.Sort(static (left, right) => left.End.CompareTo(right.End));
            return selected.Count == 0 && !canCutColumns ? null : new([.. selected], canCutColumns);

            void Save(int end)
            {
                if (states.Count == 0 || (checkpoints.Count != 0 && checkpoints[^1].End == end)) return;
                checkpoints.Add(new(end, new Prefix([.. states], clipIndependent, rebaseSafe)));
            }

            bool CanCut(IReadOnlyList<Layer> nodes, bool root)
            {
                foreach (var original in nodes)
                {
                    var layer = Resolve(original, options);
                    if (!layer.Visible || layer.Opacity <= 0) continue;
                    if (layer.IsAdjustment)
                    {
                        // Preserve the existing vertical band and its edge extension. Several spatial
                        // stages can have different boundary behavior on the legacy band, so keep it whole.
                        if (layer.SceneDepth != null || layer.MaskTransform != null || layer.VectorMask != null) return false;
                        if (layer.Adjustment is { SamplingMargin: > 0 } &&
                            (!root || document.WorkingDepth == ColorDepth.Sixteen || layer.Clipped ||
                                layer.Adjustment is not GaussianBlurAdjustment || ++blurs > 1)) return false;
                        continue;
                    }
                    if (layer.Blend.IsCustom() || layer.Effects != null || options?.EffectPatch?.LayerId == layer.Id ||
                        layer.VectorMask != null || layer.LayoutFrame != null || layer.MaskTransform != null) return false;
                    if (layer.IsGroup)
                    {
                        if (layer.Mask != null || !CanCut(layer.Children, root: false)) return false;
                    }
                    else if (layer.Pixels is { } pixels &&
                        (!layer.Transform.IsPureTranslation(pixels.Width, pixels.Height) ||
                            Math.Abs(layer.Transform.X) >= 1_000_000 || Math.Abs(layer.Transform.Y) >= 1_000_000 ||
                            layer.HasWarp || layer.HasSmartFilterMask ||
                            layer.Mask is { } mask && (mask.Width != pixels.Width || mask.Height != pixels.Height)))
                        return false;
                }
                return true;
            }

            bool Collect(IReadOnlyList<Layer> nodes, int start, int end, List<NodeStamp> destination, ref bool independent)
            {
                for (var i = start; i < end; i++)
                {
                    var original = nodes[i];
                    var layer = Resolve(original, options);
                    if (!layer.Visible || layer.Opacity <= 0)
                    {
                        // Original clipping flags determine the grouping even when an override hides a node.
                        destination.Add(new() { OriginalClipping = original.Clipped });
                        continue;
                    }
                    if (options?.EffectPatch?.LayerId == layer.Id || layer.HasWarp || layer.HasSmartFilterMask ||
                        layer.SmartObject?.CanDrawVectors == true || layer.Transform.Distort != null ||
                        layer.MaskTransform?.Distort != null || layer.SceneDepth != null ||
                        layer.Adjustment is { SamplingMargin: > 0 } ||
                        layer.Pixels is { } source && Pixels.IsLive(source) ||
                        layer.Mask is { } mask && Pixels.IsLive(mask)) return false;
                    independent &= layer.Effects == null && !layer.Blend.IsCustom() &&
                        (document.WorkingDepth == ColorDepth.Eight || !layer.IsGroup && !layer.IsAdjustment);
                    rebaseSafe &= !layer.IsGroup && !layer.IsAdjustment && layer.Mask == null &&
                        layer.VectorMask == null && layer.Effects == null && layer.LayoutFrame == null &&
                        !layer.Blend.IsCustom() && (layer.Pixels is not { } plane ||
                            layer.Transform.IsPureTranslation(plane.Width, plane.Height));
                    // An unclipped native raster contributes only within its coverage.
                    // Keep groups and clipping units atomic, including their backdrop reads.
                    SKRect? bounds = rebaseSafe && ReferenceEquals(nodes, layers) && end == start + 1 &&
                        layer.Blend == BlendMode.Normal && layer.FillOpacity == 1 &&
                        TryRasterBounds(layer, out var visibleBounds) ? visibleBounds : null;
                    destination.Add(new NodeStamp
                    {
                        Bounds = bounds,
                        Kind = layer.Kind, OriginalClipping = original.Clipped, Clipping = layer.Clipped,
                        ChildCount = layer.IsGroup ? layer.Children.Count : 0,
                        Opacity = layer.Opacity, Fill = layer.FillOpacity, Blend = layer.Blend,
                        BlendIf = Identity(layer.BlendIf).Id,
                        Pixels = SourceStamp.For(layer.Pixels), Mask = SourceStamp.For(layer.Mask),
                        Transform = Identity(layer.Transform).Id, Layout = Identity(layer.LayoutFrame).Id,
                        Adjustment = Identity(layer.Adjustment).Id, Effects = Identity(layer.Effects).Id,
                        MaskTransform = Identity(layer.MaskTransform).Id, VectorMask = Identity(layer.VectorMask).Id,
                        MaskLinked = layer.MaskLinked, MaskEnabled = layer.MaskEnabled, MaskDefault = layer.MaskDefault,
                        Density = layer.MaskDensity, Feather = layer.MaskFeather, VectorEnabled = layer.VectorMaskEnabled,
                    });
                    if (layer.IsGroup && !Collect(layer.Children, 0, layer.Children.Count, destination, ref independent)) return false;
                }
                return true;
            }
        }

        private static bool ContainsLayer(Layer layer, Guid id)
        {
            if (layer.Id == id) return true;
            foreach (var child in layer.Children)
                if (ContainsLayer(child, id)) return true;
            return false;
        }

        internal void Render(IReadOnlyList<Layer> layers, Tile tile, RenderOptions? options, SKRectI coverage, ColorDepth depth, RgbProfile profile, SKRectI raster, SKRectI? canonical)
        {
            var position = 0;
            var next = 0;
            CacheGrid Grid(Prefix prefix) =>
                new(tile.View, depth, profile, prefix.RebaseSafe && canonical is { } area ? area : raster);
            // Parallel bands can share the plan. Each cache transfer copies to a private scratch surface.
            for (var i = checkpoints.Length - 1; i >= 0; i--)
            {
                var checkpoint = checkpoints[i];
                if (coverage != tile.Area && !checkpoint.Prefix.ClipIndependent) continue;
                if (!CompositionTiles.Restore(Grid(checkpoint.Prefix), checkpoint.Prefix, tile, coverage)) continue;
                position = checkpoint.End;
                next = i + 1;
                break;
            }
            for (; next < checkpoints.Length; next++)
            {
                var checkpoint = checkpoints[next];
                RenderNodes(layers, tile, options, position, checkpoint.End);
                position = checkpoint.End;
                if (coverage != tile.Area) continue;
                tile.Canvas.Flush();
                CompositionTiles.Save(Grid(checkpoint.Prefix), checkpoint.Prefix, tile);
            }
            RenderNodes(layers, tile, options, position);
        }
    }

    private sealed class SourceIdentity(long id)
    {
        internal long Id { get; } = id;
        internal long Revision;
    }

    private static long nextSourceId;
    private static readonly ConditionalWeakTable<object, SourceIdentity> compositionSources = new();

    private static SourceIdentity Identity(object? source) => source == null ? emptySource :
        compositionSources.GetValue(source, static _ => new SourceIdentity(Interlocked.Increment(ref nextSourceId)));
    private static readonly SourceIdentity emptySource = new(0);

    private readonly record struct SourceStamp(long Id, long Revision)
    {
        internal static SourceStamp For(SKBitmap? bitmap)
        {
            var identity = Identity(bitmap);
            return new(identity.Id, Interlocked.Read(ref identity.Revision));
        }
    }

    private readonly record struct NodeStamp
    {
        internal SKRect? Bounds { get; init; }
        internal LayerKind Kind { get; init; }
        internal BlendMode Blend { get; init; }
        internal int ChildCount { get; init; }
        internal bool OriginalClipping { get; init; }
        internal bool Clipping { get; init; }
        internal bool MaskEnabled { get; init; }
        internal bool MaskLinked { get; init; }
        internal bool VectorEnabled { get; init; }
        internal byte MaskDefault { get; init; }
        internal double Opacity { get; init; }
        internal double Fill { get; init; }
        internal double Density { get; init; }
        internal double Feather { get; init; }
        internal SourceStamp Pixels { get; init; }
        internal SourceStamp Mask { get; init; }
        internal long Layout { get; init; }
        internal long Transform { get; init; }
        internal long MaskTransform { get; init; }
        internal long VectorMask { get; init; }
        internal long Adjustment { get; init; }
        internal long Effects { get; init; }
        internal long BlendIf { get; init; }
    }

    private sealed class Prefix(NodeStamp[] states, bool clipIndependent, bool rebaseSafe) : IEquatable<Prefix>
    {
        internal NodeStamp[] States { get; } = states;
        internal bool ClipIndependent { get; } = clipIndependent;
        internal bool RebaseSafe { get; } = rebaseSafe;
        private readonly int hash = Hash(states);
        private readonly SKRect? commonBounds = CommonBounds(states);

        internal Prefix ForChunk(CacheGrid grid, int left, int right)
        {
            if (commonBounds is not { } common) return this;
            var raster = grid.Raster;
            var bounds = Tile.SamplingBounds(new SKRectI(left, raster.Top, right, raster.Bottom), grid.View);
            if (common.IntersectsWith(bounds)) return this;
            return new(States.Where(state => state.Bounds is not { } coverage || coverage.IntersectsWith(bounds)).ToArray(),
                ClipIndependent, RebaseSafe);
        }

        private static SKRect? CommonBounds(NodeStamp[] items)
        {
            SKRect? common = null;
            foreach (var item in items)
                if (item.Bounds is { } next) common = common is { } area ? SKRect.Intersect(area, next) : next;
            return common;
        }

        private static int Hash(NodeStamp[] items)
        {
            var hash = new HashCode();
            foreach (var item in items) hash.Add(item);
            return hash.ToHashCode();
        }

        public bool Equals(Prefix? other) => ReferenceEquals(this, other) ||
            other != null && ClipIndependent == other.ClipIndependent && RebaseSafe == other.RebaseSafe && hash == other.hash && States.AsSpan().SequenceEqual(other.States);
        public override bool Equals(object? obj) => obj is Prefix other && Equals(other);
        public override int GetHashCode() => hash;
    }

    private readonly record struct CacheGrid(RenderView View, ColorDepth Depth, RgbProfile Profile, SKRectI Raster);

    private static class CompositionTiles
    {
        internal const long Budget = 32L << 20;
        internal const int MaxEntries = 1024;
        private const int PrefixBudget = 512 << 10;
        private const long TileBudget = Budget - PrefixBudget;
        internal const long FrameBudget = TileBudget / 2;
        private const int MaxTileBytes = 2 << 20;
        private static readonly Dictionary<Key, LinkedListNode<Entry>> entries = [];
        private static readonly LinkedList<Entry> order = [];
        private static long retained;
        private static long hits;
        private static readonly Dictionary<Prefix, Prefix> prefixes = [];
        private static long prefixBytes;

        internal static Prefix Intern(Prefix prefix)
        {
            var bytes = MetadataBytes(prefix);
            if (bytes > PrefixBudget) return prefix;
            lock (prefixes)
            {
                if (prefixes.TryGetValue(prefix, out var existing)) return existing;
                if (prefixBytes + bytes > PrefixBudget)
                {
                    prefixes.Clear();
                    prefixBytes = 0;
                }
                prefixes.Add(prefix, prefix);
                prefixBytes += bytes;
                return prefix;
            }
        }

        private readonly record struct Key(CacheGrid Grid, Prefix Prefix, int Left, int Right);
        private sealed record Entry(Key Key, byte[] Data, long Charge);

        static CompositionTiles() => Pixels.Invalidated += static bitmap =>
        {
            if (compositionSources.TryGetValue(bitmap, out var identity)) Interlocked.Increment(ref identity.Revision);
        };

        internal static (int Count, long Bytes, long Hits) Statistics
        {
            get { lock (entries) return (entries.Count, retained, hits); }
        }

        internal static long MetadataBytes(Prefix prefix) => (long)prefix.States.Length * 192 + 256;

        internal static bool Restore(CacheGrid grid, Prefix prefix, Tile tile, SKRectI coverage)
        {
            const int width = CompositionPlan.TileWidth;
            var raster = grid.Raster;
            var first = raster.Left + (coverage.Left - raster.Left) / width * width;
            var count = (coverage.Right - first + width - 1) / width;
            if (count <= 0) return false;
            var sources = ArrayPool<byte[]>.Shared.Rent(count);
            var keys = ArrayPool<Key>.Shared.Rent(count);
            int fetched = 0;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var x = first + i * width;
                    var right = Math.Min(x + width, raster.Right);
                    keys[i] = new(grid, prefix.ForChunk(grid, x, right), x, right);
                }
                lock (entries)
                {
                    // Pin all the immutable arrays before copying any bytes. Eviction only removes
                    // the dictionary reference. We leave a miss entirely clear.
                    while (fetched < count)
                    {
                        if (!entries.TryGetValue(keys[fetched], out var entry))
                            return false;
                        sources[fetched++] = entry.Value.Data;
                        order.Remove(entry);
                        order.AddLast(entry);
                    }
                    hits++;
                }
                var bitmap = tile.Bitmap;
                var bytesPerPixel = bitmap.BytesPerPixel;
                var output = bitmap.GetPixelSpan();
                for (var i = 0; i < count; i++)
                {
                    int x = first + i * width;
                    var end = Math.Min(x + width, raster.Right);
                    var left = Math.Max(x, coverage.Left);
                    var length = (Math.Min(end, coverage.Right) - left) * bytesPerPixel;
                    var stride = (end - x) * bytesPerPixel;
                    var sourceX = (left - x) * bytesPerPixel;
                    var destinationX = (left - tile.Area.Left) * bytesPerPixel;
                    var data = sources[i];
                    for (var y = coverage.Top; y < coverage.Bottom; y++)
                        data.AsSpan((y - raster.Top) * stride + sourceX, length)
                            .CopyTo(output.Slice((y - tile.Area.Top) * bitmap.RowBytes + destinationX, length));
                }
                return true;
            }
            finally
            {
                Array.Clear(sources, 0, fetched);
                ArrayPool<byte[]>.Shared.Return(sources);
                Array.Clear(keys, 0, count);
                ArrayPool<Key>.Shared.Return(keys);
            }
        }

        internal static void Save(CacheGrid grid, Prefix prefix, Tile tile)
        {
            const int width = CompositionPlan.TileWidth;
            var bitmap = tile.Bitmap;
            var bytesPerPixel = bitmap.BytesPerPixel;
            var input = bitmap.GetPixelSpan();
            var raster = grid.Raster;
            var first = raster.Left + (tile.Area.Left - raster.Left + width - 1) / width * width;
            for (var x = first; x < tile.Area.Right; x += width)
            {
                var right = Math.Min(x + width, raster.Right);
                if (right > tile.Area.Right) break;
                var stride = (right - x) * bytesPerPixel;
                var bytes = (long)stride * tile.Area.Height;
                var charge = bytes + MetadataBytes(prefix);
                if (bytes > MaxTileBytes || charge > TileBudget) continue;
                var key = new Key(grid, prefix.ForChunk(grid, x, right), x, right);
                lock (entries)
                {
                    if (Touch(key)) continue;
                }
                var data = GC.AllocateUninitializedArray<byte>((int)bytes);
                var sourceX = (x - tile.Area.Left) * bytesPerPixel;
                for (var y = 0; y < tile.Area.Height; y++)
                    input.Slice(y * bitmap.RowBytes + sourceX, stride).CopyTo(data.AsSpan(y * stride, stride));
                lock (entries)
                {
                    if (Touch(key)) continue;
                    while (order.Count >= MaxEntries || retained + charge > TileBudget)
                    {
                        var oldest = order.First!;
                        order.RemoveFirst();
                        entries.Remove(oldest.Value.Key);
                        retained -= oldest.Value.Charge;
                    }
                    entries.Add(key, order.AddLast(new Entry(key, data, charge)));
                    retained += charge;
                }
            }
        }

        private static bool Touch(Key key)
        {
            if (!entries.TryGetValue(key, out var entry)) return false;
            order.Remove(entry);
            order.AddLast(entry);
            return true;
        }
    }
    internal static (int Count, long Bytes, long Hits) CompositionCacheStatistics => CompositionTiles.Statistics;
    internal static long CompositionCacheBudget => CompositionTiles.Budget;
}
