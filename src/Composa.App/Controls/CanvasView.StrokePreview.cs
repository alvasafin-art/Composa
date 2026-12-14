using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Geometry = Composa.Model.Geometry;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private const int StrokePreviewTileSide = 64;
    private readonly BrushCursorOverlay brushCursorOverlay;
    private readonly StrokePreviewSurface strokePreview = new() { IsHitTestVisible = false };
    private StrokePreviewFrame? strokePreviewFrame;
    private bool strokePreviewDisplayed;
    private bool verifyCommittedStroke;
    private long strokePreviewGeneration, strokePreviewVersion = -1, reusableStrokeVersion = -1;
    private StrokeReceipt? presentedStroke;

    private sealed record StrokePreviewFrame(Size Size, SKRect Screen, SKRectI Source, SKRect Target, float Scaling,
        float PixelSize, bool Nearest, StrokePreviewScratch Scratch);
    private sealed record StrokePreviewTile(ViewportImage Image, SKRectI Pixels, SKRect Bounds);
    private sealed record StrokeReceipt(WeakReference<CanvasView> Owner, PresentedFrame Frame, long Generation);
    private sealed record StrokePreviewUpdate(StrokePreviewFrame Frame, Dictionary<SKPointI, StrokePreviewTile>? Tiles, SKRect Bounds, StrokeReceipt Receipt);
    private static readonly Dictionary<(int Width, int Height), Stack<SKBitmap>> freeStrokeTiles = [];
    private static int freeTileCount;
    private static readonly Stack<Dictionary<SKPointI, StrokePreviewTile>> freeUpdates = new();

    private static SKBitmap RentStrokeTile(int w, int h)
    {
        lock (freeStrokeTiles)
        {
            if (freeStrokeTiles.TryGetValue((w, h), out var stack))
            {
                var bitmap = stack.Pop();
                freeTileCount--;
                if (stack.Count == 0) freeStrokeTiles.Remove((w, h));
                return bitmap;
            }
        }
        return Pixels.NewColor(w, h);
    }

    // The backing frame is immutable while this overlay is active. Seed each tile from
    // it once, then overwrite only the changed pixels in the worker's private viewport.
    private sealed class StrokePreviewScratch
    {
        private readonly Dictionary<SKPointI, SKRectI> seeded = [];
        private SKBitmap? bitmap;
        private int owners = 1;

        internal void Retain() => Interlocked.Increment(ref owners);
        internal void Release() { if (Interlocked.Decrement(ref owners) == 0) bitmap?.Dispose(); }

        internal SKBitmap Prepare(FramePlan plan, SKBitmap baseline)
        {
            var target = bitmap ??= Pixels.NewWorkingColor(plan.Grid.Width, plan.Grid.Height, ColorDepth.Eight, plan.ViewStamp.Profile);
            foreach (var (key, part) in StrokeParts(plan.TileRegions))
                if (!seeded.ContainsKey(key))
                {
                    CopyFrameRows(baseline, target, part, SKPointI.Empty);
                    seeded.Add(key, part);
                }
            return target;
        }

        internal SKRectI[] CopyTo(SKBitmap target, SKRectI[] damage)
        {
            if (bitmap == null || seeded.Count == 0) return damage;
            var regions = seeded.Values.ToArray();
            foreach (var region in regions) CopyFrameRows(bitmap, target, region, SKPointI.Empty);
            return CanvasFrameDamage.Except(damage, regions);
        }

        internal bool MatchesPresentation(SKBitmap canonical, SKBitmap baseline, SKRectI[] damage, SKRectI visible)
        {
            if (bitmap == null || seeded.Count == 0) return false;
            var tiles = seeded.Values.ToArray();
            foreach (var tile in tiles)
                if (!SameRows(canonical, bitmap, tile)) return false;
            foreach (var remaining in CanvasFrameDamage.Except(damage, tiles))
                if (!SameRows(canonical, baseline, Geometry.Intersect(remaining, visible))) return false;
            return true;
        }

        private static bool SameRows(SKBitmap a, SKBitmap b, SKRectI area)
        {
            if (area.IsEmpty) return true;
            var left = area.Left * 4;
            var bytes = area.Width * 4;
            var first = a.GetPixelSpan();
            var second = b.GetPixelSpan();
            for (var y = area.Top; y < area.Bottom; y++)
                if (!first.Slice(y * a.RowBytes + left, bytes).SequenceEqual(second.Slice(y * b.RowBytes + left, bytes)))
                    return false;
            return true;
        }
    }

    private enum ClearStroke { Invalidate, ReplacedByViewport }

    private void ResetStrokePreview(bool viewportReplacingStroke = false)
    {
        Interlocked.Increment(ref strokePreviewGeneration);
        strokePreviewVersion = -1;
        reusableStrokeVersion = -1;
        strokePreviewFrame?.Scratch.Release();
        strokePreviewFrame = null;
        if (!strokePreviewDisplayed) return;
        strokePreviewDisplayed = false;
        strokePreview.Send(viewportReplacingStroke ? ClearStroke.ReplacedByViewport : ClearStroke.Invalidate);
    }

    private void PrepareStrokePreview(Size size, SKRect screen, SKRect source, SKRect target, float scaling, bool nearest)
    {
        if (publishedFrameVersion != frameVersion || publishedFrame?.ViewStamp != CurrentFrameView || viewStale || !viewDirty.IsEmpty) return;
        if (source.IsEmpty || target.IsEmpty) return;
        var devicePixelSize = MathF.Round(target.Width * scaling / source.Width);
        if (!strokePreview.Ready || !displayProfile.Equals(ColorManagement.RgbProfile.Srgb)
            || source.Left != MathF.Round(source.Left) || source.Top != MathF.Round(source.Top)
            || devicePixelSize < 1 || !nearest && (devicePixelSize != 1
                || MathF.Abs(target.Left * scaling - MathF.Round(target.Left * scaling)) > .001f
                || MathF.Abs(target.Top * scaling - MathF.Round(target.Top * scaling)) > .001f)
            || MathF.Abs(target.Width * scaling - source.Width * devicePixelSize) > .001f
            || MathF.Abs(target.Height * scaling - source.Height * devicePixelSize) > .001f) return;

        // On a nearest-neighbor grid with integral magnification, a fractional pan
        // shifts every tile by the same amount. Linear draws need pixel alignment
        // so they never sample past the edge of an isolated tile.
        strokePreviewFrame = new(size, screen, Geometry.RoundOut(source), target, scaling, devicePixelSize / scaling, nearest, new());
        strokePreviewVersion = frameVersion;
    }

    private FramePlan PlanStrokeTiles(FramePlan plan)
    {
        if (strokePreviewFrame is not { } frame || !strokePreview.Ready || session is not { IsStroking: true }
            || drag is not (Drag.None or Drag.Stroke) || session.Selection != null || viewStale
            || session.IsEditingAlphaChannel || session.VisibleRgbChannels != RgbChannels.All
            || session.Document.SceneCamera is { HasMotion: true } || publishedFrameVersion > strokePreviewVersion
            || frame.Size != Bounds.Size || frame.Scaling != (float)Scaling || publishedFrame?.ViewStamp != plan.ViewStamp
            || publishedFrame?.Grid != plan.Grid || plan.Regions.Length == 0 || zoom >= 8 && ShowPixelGrid)
            return plan;

        const int side = StrokePreviewTileSide;
        var visible = SKRect.Intersect(frame.Screen, SKRect.Create((float)frame.Size.Width, (float)frame.Size.Height));
        var regions = CanvasFrameDamage.Merge(frameDamage.Where(d => d.Version > strokePreviewVersion && d.Area != null).Select(d =>
        {
            var damage = d.Area!.Value;
            damage.Inflate(2, 2);
            return Geometry.Intersect(damage, frame.Source);
        }).Where(r => !r.IsEmpty && StrokePreviewBounds(frame, r).IntersectsWith(visible)));
        if (regions.Length == 0) return plan;
        var covered = CanvasFrameDamage.Merge(regions.Select(r => Geometry.Intersect(new SKRectI(
            r.Left / side * side, r.Top / side * side, (r.Right + side - 1) / side * side,
            (r.Bottom + side - 1) / side * side), frame.Source)));
        var pixels = covered.Sum(r => (long)r.Width * r.Height);
        var window = (long)frame.Source.Width * frame.Source.Height;
        if (frame.Nearest ? pixels * 4 > window * 3 : pixels * 3 > window) return plan;
        return plan with { Regions = regions, StrokeTiles = frame, TileRegions = covered, StrokeGeneration = strokePreviewGeneration };
    }

    private static IEnumerable<(SKPointI Key, SKRectI Area)> StrokeParts(SKRectI[] regions)
    {
        const int side = StrokePreviewTileSide;
        foreach (var covered in regions)
        for (var y = covered.Top / side * side; y < covered.Bottom; y += side)
        for (var x = covered.Left / side * side; x < covered.Right; x += side)
            yield return (new(x, y), Geometry.Intersect(SKRectI.Create(x, y, side, side), covered));
    }

    private static Dictionary<SKPointI, StrokePreviewTile> CreateStrokeTiles(SKBitmap scratch, FramePlan plan)
    {
        Dictionary<SKPointI, StrokePreviewTile> replacements;
        lock (freeUpdates) replacements = freeUpdates.TryPop(out var saved) ? saved : [];
        try
        {
            var frame = plan.StrokeTiles!;
            foreach (var (key, part) in StrokeParts(plan.TileRegions))
            {
                var tile = RentStrokeTile(part.Width, part.Height);
                try
                {
                    CopyFrameRows(scratch, tile, SKRectI.Create(0, 0, part.Width, part.Height), new(part.Left, part.Top));
                    var target = StrokePreviewBounds(frame, part);
                    var local = part;
                    local.Offset(-frame.Source.Left, -frame.Source.Top);
                    replacements.Add(key, new(new(tile, released: () => ReturnStrokeTile(tile)), local, target));
                }
                catch { ReturnStrokeTile(tile); throw; }
            }
            return replacements;
        }
        catch { ReleaseStrokeTiles(replacements); throw; }
    }

    private static void ReleaseStrokeTiles(Dictionary<SKPointI, StrokePreviewTile> tiles)
    {
        foreach (var tile in tiles.Values) tile.Image.Release();
        RecycleStrokeTiles(tiles);
    }

    private static void RecycleStrokeTiles(Dictionary<SKPointI, StrokePreviewTile> tiles)
    {
        tiles.Clear();
        lock (freeUpdates) if (freeUpdates.Count < 4) freeUpdates.Push(tiles);
    }

    private void PublishStrokeTiles(FrameWork work, Dictionary<SKPointI, StrokePreviewTile> tiles)
    {
        var frame = work.Plan.StrokeTiles!;
        var bounds = work.Plan.Regions.Aggregate(Geometry.Union);
        SendStrokePresentation(work, frame, tiles, bounds, work.Plan.StrokeGeneration);
    }

    private bool PublishCommittedStroke(FrameWork work, StrokePreviewFrame frame)
    {
        if (!ReferenceEquals(strokePreviewFrame, frame) || !strokePreview.Ready || !strokePreviewDisplayed) return false;
        var bounds = Geometry.Intersect(work.Plan.Damage, frame.Source);
        if (bounds.IsEmpty) return false;
        // The retained tiles already contain the exact pixels now in the backing
        // frame. Present them once more with its receipt, without rebuilding the
        // canvas scene just to replace identical pixels.
        SendStrokePresentation(work, frame, null, bounds, strokePreviewGeneration);
        return true;
    }

    private void SendStrokePresentation(FrameWork work, StrokePreviewFrame frame,
        Dictionary<SKPointI, StrokePreviewTile>? tiles, SKRectI bounds, long generation)
    {
        strokePreviewDisplayed = true;
        strokePreviewVersion = work.Version;
        var receipt = new StrokeReceipt(new(this),
            new(++frameDrawOrder, work.Version, work.Epoch, work.Plan.ViewStamp, work.InputAt), generation);
        strokePreview.Send(new StrokePreviewUpdate(frame, tiles, StrokePreviewBounds(frame, bounds), receipt));
    }

    private static SKRect StrokePreviewBounds(StrokePreviewFrame frame, SKRectI pixels) =>
        SKRect.Create(frame.Target.Left + (pixels.Left - frame.Source.Left) * frame.PixelSize,
            frame.Target.Top + (pixels.Top - frame.Source.Top) * frame.PixelSize,
            pixels.Width * frame.PixelSize, pixels.Height * frame.PixelSize);

    private sealed class StrokePreviewSurface : Control
    {
        private CompositionCustomVisual? visual;
        public bool Ready => visual != null;
        public void Send(object message) => visual?.SendHandlerMessage(message);

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (ElementComposition.GetElementVisual(this) is not { } element) return;
            visual = element.Compositor.CreateCustomVisual(new StrokePreviewRenderer());
            visual.Size = new(Bounds.Width, Bounds.Height);
            ElementComposition.SetElementChildVisual(this, visual);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Send(ClearStroke.Invalidate);
            ElementComposition.SetElementChildVisual(this, null);
            visual = null;
            base.OnDetachedFromVisualTree(e);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (visual != null && change.Property == BoundsProperty) visual.Size = new(Bounds.Width, Bounds.Height);
        }
    }

    private sealed class StrokePreviewRenderer : CompositionCustomVisualHandler
    {
        private readonly Dictionary<SKPointI, StrokePreviewTile> tiles = [];
        private StrokePreviewFrame? frame;
        private SKShader? checkerShader;
        private SKPoint checkerOrigin;
        private StrokeReceipt? receipt;
        private SKRect undrawn;

        public override void OnMessage(object message)
        {
            if (message is StrokePreviewUpdate update)
            {
                if (!update.Receipt.Owner.TryGetTarget(out var owner) ||
                    Volatile.Read(ref owner.strokePreviewGeneration) != update.Receipt.Generation)
                {
                    if (update.Tiles != null) ReleaseStrokeTiles(update.Tiles);
                    return;
                }
                frame = update.Frame;
                receipt = update.Receipt;
                if (update.Tiles is { } replacements)
                {
                    foreach (var (key, tile) in replacements)
                    {
                        if (tiles.Remove(key, out var previous)) previous.Image.Release();
                        tiles.Add(key, tile);
                    }
                    RecycleStrokeTiles(replacements);
                }
                var visible = SKRect.Intersect(frame.Screen, SKRect.Create((float)frame.Size.Width, (float)frame.Size.Height));
                var damage = SKRect.Intersect(update.Bounds, visible);
                if (!damage.IsEmpty) undrawn = undrawn.IsEmpty ? damage : SKRect.Union(undrawn, damage);
                InvalidateUndrawn();
            }
            else if (message is ClearStroke clear)
            {
                foreach (var tile in tiles.Values) tile.Image.Release();
                tiles.Clear();
                checkerShader?.Dispose();
                checkerShader = null;
                frame = null;
                receipt = null;
                undrawn = SKRect.Empty;
                // A newly recorded viewport already dirties the whole canvas.
                if (clear == ClearStroke.Invalidate) Invalidate();
            }
        }

        private void InvalidateUndrawn()
        {
            if (frame == null || undrawn.IsEmpty) return;
            Invalidate(new Rect(undrawn.Left, undrawn.Top, undrawn.Width, undrawn.Height).Inflate(2 / frame.Scaling));
        }

        public override void OnAnimationFrameUpdate() => InvalidateUndrawn();

        public override void OnRender(Avalonia.Media.ImmediateDrawingContext context)
        {
            if (frame == null || receipt is not { } shown || !shown.Owner.TryGetTarget(out var owner) ||
                Volatile.Read(ref owner.frameEpoch) != shown.Frame.Epoch || Volatile.Read(ref owner.strokePreviewGeneration) != shown.Generation ||
                context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.ClipRect(frame.Screen);
            var sampling = new SKSamplingOptions(frame.Nearest ? SKFilterMode.Nearest : SKFilterMode.Linear);
            var origin = new SKPoint(frame.Screen.Left, frame.Screen.Top);
            if (checkerShader == null || checkerOrigin != origin)
            {
                checkerShader?.Dispose();
                checkerShader = CheckerShader(frame.Screen);
                checkerOrigin = origin;
            }
            using var checker = new SKPaint { Shader = checkerShader };
            var clip = canvas.LocalClipBounds;
            foreach (var tile in tiles.Values)
            {
                if (!clip.IntersectsWith(tile.Bounds)) continue;
                canvas.Save();
                canvas.ClipRect(tile.Bounds);
                canvas.DrawRect(tile.Bounds, checker);
                canvas.Translate(frame.Target.Left, frame.Target.Top);
                canvas.Scale(frame.PixelSize);
                canvas.DrawImage(tile.Image.Image, tile.Pixels.Left, tile.Pixels.Top, sampling);
                canvas.Restore();
            }
            canvas.Restore();
            // The cursor can cause a render clipped to its own damage before
            // the compositor processes the canvas tiles' invalidation. Keep
            // the older tiles dirty until those pixels have actually drawn.
            if (!undrawn.IsEmpty && !clip.Contains(undrawn))
            {
                RegisterForNextAnimationFrameUpdate();
                return;
            }
            undrawn = SKRect.Empty;
            owner.RecordPresentedFrame(shown.Frame);
            Volatile.Write(ref owner.presentedStroke, shown);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.FrameCompleted();
#endif
        }
    }

    private static void ReturnStrokeTile(SKBitmap tile)
    {
        lock (freeStrokeTiles)
        {
            if (freeTileCount < 256)
            {
                var key = (tile.Width, tile.Height);
                if (!freeStrokeTiles.TryGetValue(key, out var stack)) freeStrokeTiles.Add(key, stack = new());
                stack.Push(tile);
                freeTileCount++;
                return;
            }
        }
        tile.Dispose();
    }
}
