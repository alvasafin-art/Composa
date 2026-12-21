using Composa.Model;
using Composa.ColorManagement;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>How a render maps the document onto its target: target pixel = (document point - Origin) × Scale.</summary>
public readonly record struct RenderView(float Scale, SKPoint Origin)
{
    public static readonly RenderView Identity = new(1, SKPoint.Empty);
    // A reduced viewport already knows the document origin on its snapped output grid.
    // Keep it as an output offset so rebasing a cached viewport never rounds it through document coordinates.
    public SKPoint? OutputOffset { get; init; }
    /// <summary>A full navigation frame on a newly requested reduced sampling grid.</summary>
    public bool TransientZoom { get; init; }
}

/// <summary>Bounded storage for transient compositing bands and effect planes.</summary>
internal static class ScratchBitmaps
{
    private const long Limit = 64L << 20;
    private static readonly List<SKBitmap> idle = [];
    private static long retained;

    internal static SKBitmap Rent(int w, int h, bool mask, ColorDepth depth, RgbProfile profile)
    {
        SKBitmap? found = null;
        lock (idle)
        {
            for (var i = idle.Count - 1; i >= 0; --i)
            {
                var item = idle[i];
                if (item.Width != w || item.Height != h || (item.ColorType == SKColorType.Alpha8) != mask ||
                    !mask && (Pixels.DepthOf(item) != depth || !Pixels.ProfileOf(item).Equals(profile))) continue;
                found = item;
                idle.RemoveAt(i);
                retained -= item.ByteCount;
                break;
            }
        }
        if (found == null) return mask ? Pixels.NewMask(w, h) : Pixels.NewWorkingColor(w, h, depth, profile);
        found.Erase(SKColors.Transparent);
        return found;
    }

    internal static void Return(SKBitmap bitmap)
    {
        Pixels.InvalidateCaches(bitmap);
        if (bitmap.ByteCount > Limit || bitmap.IsImmutable) { bitmap.Dispose(); return; }
        lock (idle)
        {
            while (idle.Count >= 64 || retained + bitmap.ByteCount > Limit)
            {
                retained -= idle[0].ByteCount;
                idle[0].Dispose();
                idle.RemoveAt(0);
            }
            retained += bitmap.ByteCount;
            idle.Add(bitmap);
        }
    }

    internal readonly struct Lease(SKBitmap bitmap) : IDisposable
    {
        internal SKBitmap Bitmap => bitmap;
        public void Dispose() => Return(bitmap);
    }

    internal static Lease Mask(int w, int h) => new(Rent(w, h, true, ColorDepth.Eight, RgbProfile.Srgb));
    internal static Lease Like(SKBitmap source, int w, int h) =>
        new(Rent(w, h, false, Pixels.DepthOf(source), Pixels.ProfileOf(source)));
}

/// <summary>A buffer covering <see cref="Area"/> of the render target, with a canvas that draws in document space.</summary>
internal sealed class Tile : IDisposable
{
    internal const int SamplingFringe = 4;
    public SKBitmap Bitmap { get; }
    public SKCanvas Canvas { get; }
    /// <summary>In target pixels.</summary>
    public SKRectI Area { get; }
    public RenderView View { get; }
    public ColorDepth Depth { get; }
    public SKRect DocumentBounds { get; }
    internal LayerEffectsRenderer.Frame? EffectFrame { get; }
    internal bool ParallelDepthBlur { get; }
    internal Tile? Unlit { get; }
    internal bool OmitSceneLight { get; }
    private readonly RgbProfile profile;
    private readonly SKRectI? sampled;

    public Tile(SKRectI area, RenderView view, bool mask = false, ColorDepth depth = ColorDepth.Eight, RgbProfile? profile = null,
        SKRectI? sampled = null, LayerEffectsRenderer.Frame? effectFrame = null, bool parallelDepthBlur = false,
        bool trackUnlit = false, bool omitSceneLight = false)
    {
        Area = area;
        View = view;
        Depth = depth;
        EffectFrame = effectFrame;
        ParallelDepthBlur = parallelDepthBlur;
        OmitSceneLight = omitSceneLight;
        // Keep a sampling fringe and account for float rounding at band edges.
        this.sampled = sampled;
        DocumentBounds = SamplingBounds(sampled ?? area, view);
        this.profile = profile ?? RgbProfile.Srgb;
#if CANVAS_PERFORMANCE
        var allocationStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        Bitmap = ScratchBitmaps.Rent(area.Width, area.Height, mask, depth, this.profile);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Composition tile allocation", allocationStart);
        CanvasPerformanceTrace.SurfaceAllocated(mask ? "render mask tile" : "render color tile", Bitmap);
#endif
        Canvas = new SKCanvas(Bitmap);
        PlaceDocument(Canvas, area, view);
        if (trackUnlit)
        {
            try { Unlit = new Tile(area, view, mask, depth, profile, sampled, effectFrame, parallelDepthBlur, omitSceneLight: true); }
            catch { Dispose(); throw; }
        }
    }

    internal static void PlaceDocument(SKCanvas canvas, SKRectI area, RenderView view)
    {
        canvas.Translate(-area.Left, -area.Top);
        if (view.OutputOffset is { } offset) canvas.Translate(offset.X, offset.Y);
        canvas.Scale(view.Scale);
        if (view.OutputOffset == null) canvas.Translate(-view.Origin.X, -view.Origin.Y);
    }

    internal static SKRect SamplingBounds(SKRectI area, RenderView view) => new(
        view.Origin.X + (area.Left - SamplingFringe) / view.Scale, view.Origin.Y + (area.Top - SamplingFringe) / view.Scale,
        view.Origin.X + (area.Right + SamplingFringe) / view.Scale, view.Origin.Y + (area.Bottom + SamplingFringe) / view.Scale);

    /// <summary>A sibling buffer over the same area.</summary>
    public Tile Sibling(bool mask = false, bool trackUnlit = false) =>
        new(Area, View, mask, Depth, profile, sampled, EffectFrame, ParallelDepthBlur, trackUnlit && Unlit != null, OmitSceneLight);

    /// <summary>Draws a bitmap covering the same area straight onto this tile, pixel for pixel.</summary>
    public void DrawRaw(SKBitmap bitmap, SKPaint? paint = null)
    {
        Canvas.Save();
        Canvas.ResetMatrix();
        using var image = SKImage.FromPixels(bitmap.PeekPixels());
        Canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        Canvas.Restore();
    }

    /// <summary>The document point at this tile's top-left pixel, and the document distance between pixels.</summary>
    public (double X, double Y, double Step) DocumentGrid => View.OutputOffset is { } offset
        ? ((Area.Left - offset.X) / (double)View.Scale, (Area.Top - offset.Y) / (double)View.Scale, 1.0 / View.Scale)
        : (View.Origin.X + Area.Left / (double)View.Scale, View.Origin.Y + Area.Top / (double)View.Scale, 1.0 / View.Scale);

    public void Dispose()
    {
        Unlit?.Dispose();
        Canvas.Dispose();
        ScratchBitmaps.Return(Bitmap);
    }
}

public sealed class RenderOptions
{
    internal IReadOnlyDictionary<SKBitmap, (SKImage Image, int Level)>? PreparedLevels { get; init; }
    /// <summary>Stops background rendering when the target is no longer needed.</summary>
    public CancellationToken Cancellation { get; init; }
    internal bool BypassCompositionCache { get; init; }
    internal IReadOnlyDictionary<Guid, (SKBitmap Image, int Inset)>? PreparedEffects { get; init; }
    /// <summary>Layers replaced while rendering (hidden for solo, or swapped for previews).</summary>
    public Dictionary<Guid, Layer>? Overrides { get; init; }
    internal LayerEffectsRenderer.Patch? EffectPatch { get; init; }
    internal (Guid LayerId, SKRect Viewport, bool Interactive)? WarpPreview { get; init; }
}

/// <summary>Flattens the layer tree: blend modes, opacity, masks, clipping masks, folders and adjustment layers.</summary>
public static partial class DocumentRenderer
{
    /// <summary>A bounded raster refresh whose derived sources are already prepared and retained.
    /// Warm source leases must be rendered and disposed on their capturing thread.</summary>
    public sealed class CachedCanvasFrame : IDisposable
    {
        private SKBitmap[] held = [];
        private float? warmScale;
        private bool disposed;
        private readonly Document document;
        private readonly RenderOptions options;
        internal CachedCanvasFrame(Document document, RenderOptions options) => (this.document, this.options) = (document, options);
        public void Render(SKBitmap target, SKRectI area, RenderView view, SKRectI frame)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (warmScale is { } scale && scale != view.Scale) throw new InvalidOperationException("The warm frame belongs to another sampling scale.");
            RenderViewport(document, target, area, view, options, frame, exactDamage: true);
            GC.KeepAlive(this);
        }
        public bool FitsWarmBudget(SKSizeI viewport, long budget)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (warmScale is not { } scale) return false;
            var area = (long)viewport.Width * viewport.Height;
            var weight = document.WorkingDepth == ColorDepth.Sixteen ? 4 : 1;
            double work = 0;
            foreach (var layer in document.AllLayers().Where(l => l.Visible && l.Opacity > 0 && document.IsEffectivelyVisible(l)))
            {
                if (layer.IsGroup) { if (layer.Opacity < 1) work += area * weight * 2; continue; }
                var source = layer.Pixels!; var styled = false;
                if (options.PreparedEffects?.TryGetValue(layer.Id, out var effect) == true) { source = effect.Image; styled = true; }
                work += Math.Min(area, (double)source.Width * source.Height * scale * scale) * weight * (!styled && layer.Mask != null ? 2 : 1);
            }
            return work <= budget;
        }
        internal CachedCanvasFrame? HoldWarmSources(float scale)
        {
            var sources = new HashSet<SKBitmap>();
            foreach (var layer in document.AllLayers().Where(l => l.Visible && l.Pixels != null))
                if (options.PreparedEffects?.TryGetValue(layer.Id, out var effect) == true) sources.Add(effect.Image);
                else { sources.Add(layer.Pixels!); if (layer.Mask != null) sources.Add(layer.Mask); }
            List<SKBitmap> locks = new(sources.Count); Dictionary<SKBitmap, (SKImage Image, int Level)> levels = new(sources.Count);
            var level = scale >= .5 ? 0 : (int)Math.Floor(Math.Log2(1 / scale));
            try
            {
                foreach (var source in sources)
                {
                    if (source.ColorType is not (SKColorType.Rgba8888 or SKColorType.RgbaF32 or SKColorType.Alpha8) || !Pixels.TryHoldPreparedLevel(source, level, out var ready))
                    { foreach (var bitmap in locks) Monitor.Exit(bitmap); return null; }
                    locks.Add(source); levels.Add(source, ready);
                }
                return new(document, new RenderOptions { PreparedEffects = options.PreparedEffects, PreparedLevels = levels }) { held = [.. locks], warmScale = scale };
            }
            catch { foreach (var bitmap in locks) Monitor.Exit(bitmap); throw; }
        }
        public void Dispose() { foreach (var bitmap in held) Monitor.Exit(bitmap); held = []; disposed = true; }
    }

    internal static CachedCanvasFrame? CaptureCachedCanvasFrame(Document document, bool allowFadedGroups = false)
    {
        if (document.SceneCamera != null) return null;
        Dictionary<Guid, (SKBitmap Image, int Inset)> effects = [];
        var visible = 0;
        foreach (var layer in document.AllLayers())
        {
            if (!layer.Visible || layer.Opacity <= 0 || !document.IsEffectivelyVisible(layer)) continue;
            if (++visible > 8) return null;
            if (layer.IsGroup)
            {
                if (layer.Blend != BlendMode.PassThrough || !allowFadedGroups && layer.Opacity != 1 || !layer.BlendIf.IsIdentity ||
                    layer.Mask != null || layer.VectorMask != null || layer.Effects != null) return null;
                continue;
            }
            if (layer.Kind != LayerKind.Raster || layer.Pixels is not { } pixels ||
                layer.FilterSource != null || layer.IsSmartObject || layer.HasWarp || layer.HasSmartFilterMask || layer.SceneDepth != null || layer.Transform.Distort != null ||
                layer.VectorMask != null || !layer.BlendIf.IsIdentity || layer.Blend.IsCustom() ||
                layer.Mask is { } mask && (!layer.MaskLinked || layer.MaskTransform != null || layer.MaskFeather != 0 || layer.MaskDensity != 1 ||
                    mask.Width != pixels.Width || mask.Height != pixels.Height)) return null;
            var matrix = layer.Matrix;
            if (matrix.Persp0 != 0 || matrix.Persp1 != 0) return null;
            var scale = ScaleOf(matrix); // The fast caller uses the native viewport grid.
            // Reduced sources call the pyramid lock even when their level is ready.
            // Keep them on the worker so another level builder cannot stall UI.
            if (!double.IsFinite(scale) || scale < .5) return null;
            if (layer.Effects?.Visible().IsEmpty == false)
            {
                if (LayerEffectsRenderer.Cached(pixels, layer.Mask, layer.Effects, layer.FillOpacity, existingOnly: true) is not { } image) return null;
                effects.Add(layer.Id, image); // Keep it alive even if the LRU evicts it before rendering.
            }
        }
        return visible == 0 ? null : new(document.Clone(), new RenderOptions { PreparedEffects = effects });
    }
    /// <summary>A new bitmap holding the whole flattened document.</summary>
    public static SKBitmap Flatten(Document document, RenderOptions? options = null)
    {
        var target = Pixels.NewWorkingColor(document.Width, document.Height, document.WorkingDepth, document.Profile);
        Render(document, target, document.Bounds, options);
        return target;
    }

    /// <summary>Re-renders <paramref name="area"/> of the document into a document-sized target.</summary>
    public static void Render(Document document, SKBitmap target, SKRectI area, RenderOptions? options = null) =>
        Render(document, target, Geometry.Intersect(area, document.Bounds), RenderView.Identity, options);

    /// <summary>
    /// Renders the document through a view (scaled and offset) into <paramref name="area"/> of a target bitmap. The
    /// canvas uses this to draw only what is on screen, at screen resolution, however large the document is.
    /// </summary>
    public static void Render(Document document, SKBitmap target, SKRectI area, RenderView view, RenderOptions? options = null)
        => RenderViewport(document, target, area, view, options);

    // Reports whether this frame can be incrementally refreshed with the CPU band renderer.
    internal static bool RenderViewport(Document document, SKBitmap target, SKRectI area, RenderView view, RenderOptions? options,
        SKRectI? viewport = null, bool parallelizeLayerStrips = false, bool exactDamage = false)
    {
        options?.Cancellation.ThrowIfCancellationRequested();
        area = Geometry.Intersect(area, new SKRectI(0, 0, target.Width, target.Height));
        if (area.IsEmpty) return false;
        // A stroke effect patch covers the requested update and its sampling
        // fringe. Preserve the completed pixels in the rest of those bands.
        exactDamage |= options?.EffectPatch != null;
        if (document.SceneCamera is { HasMotion: true } effect && effect.Fits(document))
        {
            var cancellation = options?.Cancellation ?? default;
            using var plan = SceneCameraRenderer.Prepare(document, effect, interactive: false, cancellation, options);
            using var frame = plan.Render(effect.Settings, effect.Fill, includeMissing: false, cancellation);
            var presentation = cancellation.CanBeCanceled ? new RenderOptions { Cancellation = cancellation } : null;
            RenderViewport(plan.Presentation(frame), target, area, view, presentation, viewport, parallelizeLayerStrips, exactDamage);
            return false;
        }
        if (TryCopyRasterViewport(document, target, area, view, options))
        {
            Pixels.Invalidate(target);
            return true;
        }
        if (TryRenderGpuBackdrop(document, target, area, view, options, viewport, parallelizeLayerStrips)) return false;
        if (TryRenderGpu(document, target, area, view, options))
        {
            Pixels.ClampColor(target, area);
            Pixels.Invalidate(target);
            return false;
        }
        // Live viewport patches use the same bands as a full frame so Skia sees
        // the same raster coordinates and interpolation at fractional zoom.
        var margin = SamplingMargin(document, options);
        var clipBandWidth = viewport.HasValue && margin == 0;
        var cropBandWidth = clipBandWidth && view.Scale == 1 && view.OutputOffset == null
            && view.Origin.X == MathF.Round(view.Origin.X) && view.Origin.Y == MathF.Round(view.Origin.Y)
            && options?.Overrides == null && IsIntegralRasterStack(document.Layers) && (!exactDamage || CanReuseViewportPan(document));
        RenderCpu(document, target, viewport ?? area, area, view, options, margin,
            parallelizeLayerStrips: parallelizeLayerStrips, clipBandWidth: clipBandWidth, cropBandWidth: cropBandWidth, exactDamage: exactDamage, allowLocalColumns: viewport.HasValue);
        return true;
    }

    private static bool TryCopyRasterViewport(Document document, SKBitmap target, SKRectI area, RenderView view, RenderOptions? options)
    {
        if (options is { Overrides: not null } or { EffectPatch: not null } or { WarpPreview: not null }
            || view.Scale != 1 || view.OutputOffset != null || document.Layers.Count != 1
            || target.ColorType != SKColorType.Rgba8888 || target.AlphaType != SKAlphaType.Premul) return false;
        var workingType = document.WorkingDepth == ColorDepth.Sixteen ? SKColorType.RgbaF32 : SKColorType.Rgba8888;
        var layer = document.Layers[0];
        if (layer is not { Kind: LayerKind.Raster, Visible: true, Opacity: 1, FillOpacity: 1, Blend: BlendMode.Normal,
                Clipped: false, Effects: null, Mask: null, VectorMask: null, LayoutFrame: null, HasWarp: false, HasSmartFilterMask: false }
            || !layer.BlendIf.IsIdentity || layer.Pixels is not { AlphaType: SKAlphaType.Premul } pixels
            || pixels.ColorType != workingType || ReferenceEquals(pixels, target)
            || !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space)) return false;
        var matrix = layer.Matrix;
        if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)
            || !Whole(matrix.TransX) || !Whole(matrix.TransY) || !Whole(view.Origin.X) || !Whole(view.Origin.Y))
            return false;
        // At native zoom a single premultiplied layer over clear pixels is already
        // the composite. Only handle regions entirely inside that layer's grid.
        var x = area.Left + view.Origin.X - matrix.TransX;
        var y = area.Top + view.Origin.Y - matrix.TransY;
        if (x < 0 || y < 0 || x + area.Width > pixels.Width || y + area.Height > pixels.Height)
            return false;
        CopyRows(pixels, new((int)x, (int)y), target, area);
        return true;
    }

    // Native, pixel-aligned layers retain the same sample coordinates when the
    // band starts at the damage's left edge. Scaled and projective draws keep
    // the full band so Skia's interpolation phase stays identical.
    private static bool IsIntegralRasterStack(IReadOnlyList<Layer> layers)
    {
        foreach (var layer in layers)
        {
            if (!layer.Visible || layer.Opacity <= 0) continue;
            if (layer.IsGroup && layer.Mask == null && layer.VectorMask == null && IsIntegralRasterStack(layer.Children)) continue;
            if (layer.Kind != LayerKind.Raster || layer.HasWarp || layer.HasSmartFilterMask || layer.Pixels == null) return false;
            var matrix = layer.Matrix;
            if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)
                || matrix.TransX != MathF.Round(matrix.TransX) || matrix.TransY != MathF.Round(matrix.TransY))
                return false;
        }
        return true;
    }

    internal static bool CanReuseViewportPan(Document document) => document.SceneCamera == null &&
        IsIntegralRasterStack(document.Layers) && document.AllLayers().All(l => !l.Visible || l.Opacity <= 0 ||
            l.Effects == null && l.VectorMask == null && l.LayoutFrame == null && l.SceneDepth == null &&
            (l.Mask == null || l.MaskLinked && l.MaskTransform == null &&
                l.MaskFeather == 0 && l.MaskDensity == 1 && l.Pixels != null && l.Mask.Width == l.Pixels.Width && l.Mask.Height == l.Pixels.Height));

    /// <summary>Updates complete bands on the same grid as the previous full CPU render.</summary>
    internal static bool TryRefreshVisibility(Document document, SKBitmap target, SKRectI viewport, RenderView view, SKRect bounds)
    {
        if (document.SceneCamera is { HasMotion: true } || !(view.Scale > 0 && view.Scale <= 1) || SamplingMargin(document) > 0) return false;
        var mapped = new SKRect(
            (bounds.Left - view.Origin.X) * view.Scale, (bounds.Top - view.Origin.Y) * view.Scale,
            (bounds.Right - view.Origin.X) * view.Scale, (bounds.Bottom - view.Origin.Y) * view.Scale);
        mapped.Inflate(Tile.SamplingFringe, Tile.SamplingFringe);
        var viewportBounds = (SKRect)viewport;
        if (mapped.IntersectsWith(viewportBounds))
            RenderCpu(document, target, viewport, Geometry.RoundOut(SKRect.Intersect(mapped, viewportBounds)), view, null, 0);
        return true;
    }

    // Used only with a cached full frame and an effect stack without neighborhood sampling.
    internal static void RenderLocalPatches(Document document, SKBitmap target, List<SKRectI> patches, RenderView view)
    {
        if (patches.Count == 0)
        {
            Pixels.Invalidate(target);
            return;
        }
        var sampled = patches[0];
        for (var i = 1; i < patches.Count; i++) sampled = Geometry.Union(sampled, patches[i]);
        using var effectFrame = new LayerEffectsRenderer.Frame(EffectBounds(sampled, view));
        var trackUnlit = HasMultipleSceneLightLayers(document.Layers);
        if (patches.Count > 1)
        {
            PrepareViewportLevels(document.Layers, view, sampled, null);
            Parallel.ForEach(patches, RenderPatch);
        }
        else RenderPatch(patches[0]);
        Pixels.Invalidate(target);

        void RenderPatch(SKRectI patch)
        {
            using var tile = new Tile(patch, view, depth: document.WorkingDepth, profile: document.Profile, effectFrame: effectFrame,
                trackUnlit: trackUnlit);
            RenderNodes(document.Layers, tile, null);
            tile.Canvas.Flush();
            CopyRows(tile.Bitmap, SKPointI.Empty, target, patch);
        }
    }

    internal static void RenderMoveBands(Document document, SKBitmap target, SKRectI viewport, SKRectI changed,
        RenderView view, IReadOnlyList<Layer> layers, SKBitmap? backdrop = null) =>
        RenderCpu(document, target, viewport, changed, view, null, 0, layers, backdrop);

    private static void RenderCpu(Document document, SKBitmap target, SKRectI area, SKRectI changed, RenderView view,
        RenderOptions? options, double samplingMargin, IReadOnlyList<Layer>? layers = null, SKBitmap? backdrop = null,
        bool parallelizeLayerStrips = false, bool clipBandWidth = false, bool cropBandWidth = false, bool exactDamage = false,
        bool allowLocalColumns = false, SKBitmap? captureGpuBackdrop = null, int? gpuBandHeight = null)
    {
#if CANVAS_PERFORMANCE
        var cpuStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        layers ??= document.Layers;
        // Skia's raster backend draws on one thread, so large areas are split into bands rendered side by side.
        // Every layer operation is per-pixel, which makes the bands independent of each other, except the blur
        // adjustments: their bands are rendered with a halo of the picture around them that is then left out.
        // A tall exposed strip can be cheap in pixels but still composite many layers.
        var work = (long)area.Width * area.Height * (parallelizeLayerStrips ? Math.Clamp(layers.Count, 1, 4) : 1);
        var margin = (int)Math.Ceiling(samplingMargin * view.Scale);
        var workers = Environment.ProcessorCount;
        var usualBands = gpuBandHeight is { } height ? (area.Height + height - 1) / height
            : work < 300_000 ? 1 : Math.Clamp(area.Height / 48, 1, workers);
        // Wide depth blur spends more time in the adjustment than in compositing. Larger
        // bands reuse the sampling pyramid, with a bound on the padded size of each band.
        const int depthBandPixelLimit = 1_500_000;
        var depthBandHeight = depthBandPixelLimit / (area.Width + 2L * margin) - 2L * margin;
        var depthBands = depthBandHeight > 0 ? (int)((area.Height + depthBandHeight - 1) / depthBandHeight) : int.MaxValue;
        var useDepthBands = gpuBandHeight == null && margin >= 8 && area == changed && work >= 65_536 && depthBands <= usualBands &&
            document.AllLayers().Any(layer =>
            {
                var shown = Resolve(layer, options);
                return shown.Visible && shown.Opacity > 0 && document.IsEffectivelyVisible(shown) &&
                    shown.SceneDepth is { Kind: SceneDepthKind.FocusBlur } effect &&
                    RelativeSceneDepth.DetailOf(effect.Map).HasValue;
            });
        var bands = useDepthBands ? depthBands : usualBands;
        var parallelDepthBlur = useDepthBands && bands <= Math.Max(1, workers / 2);
        var bandHeight = gpuBandHeight ?? (area.Height + bands - 1) / bands;
        // Preserve the original band boundaries. A fully covering normal layer makes the
        // entire prefix irrelevant, including its effect preparation and tile checkpoints.
        if (backdrop == null && captureGpuBackdrop == null && margin == 0 && document.WorkingDepth == ColorDepth.Eight &&
            options is not ({ BypassCompositionCache: true } or { Overrides: not null } or { PreparedLevels: not null }
                or { PreparedEffects: not null } or { EffectPatch: not null } or { WarpPreview: not null }))
            layers = VisibleRasterSuffix(layers, area, view);
        if (view.TransientZoom && view.Scale is >= .5f and < 1 && margin == 0 && area == changed &&
            backdrop == null && captureGpuBackdrop == null &&
            TryRenderZoomRaster(document, layers, target, area, view, options, bands, bandHeight))
        {
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("reduced zoom raster bands", cpuStart);
#endif
            return;
        }
        if (view.TransientZoom) view = view with { TransientZoom = false };
        IReadOnlyList<Layer>? expanded = null;
        if (backdrop == null && captureGpuBackdrop == null && options?.BypassCompositionCache != true && options?.Overrides == null &&
            options?.PreparedLevels == null && options?.PreparedEffects == null)
            expanded = ExpandPassThrough(layers);
        var compositionLayers = expanded ?? layers;
        // A checkpoint holds the lit backdrop only. Multiple light layers also need its unlit counterpart.
        var trackUnlit = HasMultipleSceneLightLayers(layers, options);
        var composition = !trackUnlit && backdrop == null && captureGpuBackdrop == null && options?.BypassCompositionCache != true
            ? CompositionPlan.Create(document, compositionLayers, view, options, area, changed, bandHeight, margin, allowLocalColumns || exactDamage) : null;
        var stableColumns = composition?.CanCutColumns == true;
        var canvas = Geometry.RoundOut(new SKRect(-view.Origin.X * view.Scale, -view.Origin.Y * view.Scale,
            (document.Width - view.Origin.X) * view.Scale, (document.Height - view.Origin.Y) * view.Scale));
        var depth = document.WorkingDepth;
        var left = cropBandWidth && !stableColumns ? changed.Left : area.Left;
        var right = cropBandWidth && !stableColumns ? changed.Right : area.Right;
        var copyLeft = clipBandWidth || exactDamage || allowLocalColumns && stableColumns ? changed.Left : left;
        var copyRight = clipBandWidth || exactDamage || allowLocalColumns && stableColumns ? changed.Right : right;
        var cropBandHeight = exactDamage && cropBandWidth && !stableColumns && CanReuseViewportPan(document);
        var firstBand = (changed.Top - area.Top) / bandHeight;
        var lastBand = (changed.Bottom - 1 - area.Top) / bandHeight;
        var effectArea = exactDamage ? changed : new SKRectI(copyLeft,
            area.Top + firstBand * bandHeight, copyRight, Math.Min(area.Bottom, area.Top + (lastBand + 1) * bandHeight));
        effectArea.Inflate(margin, margin);
        using var effectFrame = new LayerEffectsRenderer.Frame(EffectBounds(effectArea, view));
        // A warm lease already pins the sampled effects/mask levels. Preparing
        // original planes here could wait for an unrelated builder or build unused levels.
        if (bands > 1 && options?.PreparedLevels == null)
        {
            // Prepare only what the selected bands can sample, including their adjustment halo.
            // Use their full raster width even when output is clipped to a narrow damage strip.
            var sampled = exactDamage ? changed : new SKRectI(left, area.Top + firstBand * bandHeight, right,
                Math.Min(area.Bottom, area.Top + (lastBand + 1) * bandHeight));
            if (margin > 0)
            {
                var padded = sampled;
                padded.Inflate(margin, margin);
                sampled = Geometry.Union(sampled, Geometry.Intersect(padded, canvas));
            }
            PrepareViewportLevels(layers, view, sampled, options);
        }
        var cancellation = options?.Cancellation ?? default;
        cancellation.ThrowIfCancellationRequested();
        if (bands == 1 && changed == area && backdrop == null && options?.EffectPatch == null &&
            options?.Overrides == null && options?.PreparedEffects == null)
            LayerEffectsRenderer.PrepareFrame(compositionLayers, effectFrame, cancellation);
        if (firstBand == lastBand) RenderBand(firstBand);
        else Parallel.For(firstBand, lastBand + 1, new ParallelOptions { CancellationToken = cancellation }, RenderBand);

        void RenderBand(int band)
        {
            options?.Cancellation.ThrowIfCancellationRequested();
            var top = area.Top + band * bandHeight;
            var part = new SKRectI(left, top, right, Math.Min(area.Bottom, top + bandHeight));
            if (cropBandHeight) part = Geometry.Intersect(part, changed);
            if (part.Height <= 0) return;
            var padded = part;
            if (margin > 0)
            {
                // The halo stops at the canvas: beyond it there is nothing to sample, and the blurs continue the edge instead.
                padded.Inflate(margin, margin);
                padded = Geometry.Union(part, Geometry.Intersect(padded, canvas));
            }
            var raster = padded;
            if (stableColumns)
            {
                // Preserve the original band height and canvas-edge padding. Snap the
                // needed columns to the same horizontal chunks as the full frame.
                var needed = new SKRectI(copyLeft, part.Top, copyRight, part.Bottom);
                if (margin > 0)
                {
                    var expanded = needed;
                    expanded.Inflate(margin, margin);
                    needed = Geometry.Union(needed, Geometry.Intersect(expanded, canvas));
                }
                var chunk = CompositionPlan.TileWidth;
                var first = (Math.Max(needed.Left, padded.Left) - padded.Left) / chunk;
                var last = (Math.Min(needed.Right, padded.Right) - padded.Left + chunk - 1) / chunk;
                padded.Right = Math.Min(padded.Right, padded.Left + last * chunk);
                padded.Left += first * chunk;
            }
            var sampled = changed;
            if (margin > 0) sampled.Inflate(margin, margin);
            using var tile = new Tile(padded, view, depth: depth, profile: document.Profile,
                sampled: exactDamage && !stableColumns ? Geometry.Intersect(sampled, padded) : null,
                effectFrame: effectFrame, parallelDepthBlur: parallelDepthBlur, trackUnlit: trackUnlit);
            var coverage = padded;
            if (!stableColumns && (exactDamage || clipBandWidth && !cropBandWidth && (copyLeft != left || copyRight != right)))
            {
                // Clip on the existing device grid. Rebasing a scaled band can
                // change Skia's rounding at the edges of an otherwise identical draw.
                var matrix = tile.Canvas.TotalMatrix;
                tile.Canvas.ResetMatrix();
                var clip = exactDamage ? changed : new SKRectI(copyLeft, padded.Top, copyRight, padded.Bottom);
                if (exactDamage) clip.Inflate(margin, margin);
                coverage = Geometry.Intersect(padded, clip);
                tile.Canvas.ClipRect(new SKRect(clip.Left - padded.Left, clip.Top - padded.Top, clip.Right - padded.Left, clip.Bottom - padded.Top));
                tile.Canvas.SetMatrix(in matrix);
                if (tile.Unlit is { } unlit)
                {
                    unlit.Canvas.ResetMatrix();
                    unlit.Canvas.ClipRect(new SKRect(clip.Left - padded.Left, clip.Top - padded.Top, clip.Right - padded.Left, clip.Bottom - padded.Top));
                    unlit.Canvas.SetMatrix(in matrix);
                }
            }
            if (backdrop != null)
            {
                CopyRows(backdrop, new SKPointI(padded.Left, padded.Top), tile.Bitmap, tile.Bitmap.Info.Rect);
                if (tile.Unlit is { } unlit)
                    CopyRows(backdrop, new SKPointI(padded.Left, padded.Top), unlit.Bitmap, unlit.Bitmap.Info.Rect);
            }
            // A native translation-only seed can also serve the cropped legacy
            // path for a styled layer above it without changing that layer's sampling.
            SKRectI? canonical = cropBandWidth && !stableColumns && !cropBandHeight
                ? new SKRectI(area.Left, raster.Top, area.Right, raster.Bottom) : null;
            if (composition != null)
                composition.Render(compositionLayers, tile, options, coverage, depth, document.Profile, raster, canonical);
            else if (captureGpuBackdrop != null)
            {
                RenderNodes(layers, tile, options, 0, layers.Count - 1);
                tile.Canvas.Flush();
                CopyRows(tile.Bitmap, SKPointI.Empty, captureGpuBackdrop, part);
                RenderNodes(layers, tile, options, layers.Count - 1);
            }
            else RenderNodes(layers, tile, options, clearBackdrop: backdrop == null && options?.BypassCompositionCache != true);
            tile.Canvas.Flush();
            var copied = new SKRectI(copyLeft, exactDamage ? Math.Max(part.Top, changed.Top) : part.Top,
                copyRight, exactDamage ? Math.Min(part.Bottom, changed.Bottom) : part.Bottom);
#if CANVAS_PERFORMANCE
            var copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            CopyRows(tile.Bitmap, new SKPointI(copyLeft - padded.Left, copied.Top - padded.Top), target, copied, inspectOpacity: options?.BypassCompositionCache != true);
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("Composition tile output copy", copyStart);
#endif
        }
        if (target.ColorType == SKColorType.RgbaF32)
        {
            // These are the complete bands just copied into the destination.
            var copied = exactDamage ? changed : new SKRectI(copyLeft, area.Top + firstBand * bandHeight, copyRight,
                Math.Min(area.Bottom, area.Top + (lastBand + 1) * bandHeight));
            Pixels.ClampColor(target, copied);
        }
        Pixels.Invalidate(target);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("CPU composition bands", cpuStart);
#endif
    }

    private static void PrepareViewportLevels(IReadOnlyList<Layer> layers, RenderView view, SKRectI area, RenderOptions? options)
    {
        if (view.Scale >= .5f) return;
        // Reuse the raster renderer's conservative bounds. Unsupported geometry, overrides
        // and output-offset views keep the original preparation path. Drawing stays unchanged
        // and can still create any level it needs lazily.
        if (view.OutputOffset != null || options?.Overrides != null || !(view.Scale > 0) || !float.IsFinite(view.Scale))
        {
            Pixels.PrepareLevels(layers, view.Scale);
            return;
        }
        var sampled = Tile.SamplingBounds(area, view);
        Pixels.PrepareLevels(layers, view.Scale, layer => options?.EffectPatch?.LayerId != layer.Id &&
            TryRasterBounds(layer, out var bounds) && !sampled.IntersectsWith(bounds));
    }

    private static SKRect EffectBounds(SKRectI area, RenderView view)
    {
        if (view.OutputOffset is { } offset)
            view = view with { Origin = new SKPoint(-offset.X / view.Scale, -offset.Y / view.Scale) };
        return Tile.SamplingBounds(area, view);
    }

    /// <summary>The widest halo any visible adjustment layer needs around an area rendered on its own, in document pixels.</summary>
    public static double SamplingMargin(Document document, RenderOptions? options = null)
    {
        double margin = 0, depthMargin = 0;
        foreach (var layer in document.AllLayers())
        {
            var shown = Resolve(layer, options);
            if (shown.Adjustment is { SamplingMargin: > 0 } adjustment && shown.Visible && shown.Opacity > 0 && document.IsEffectivelyVisible(shown))
                margin = Math.Max(margin, adjustment.SamplingMargin);
            if (shown.SceneDepth is { SamplingMargin: > 0 } sceneDepth && shown.Visible && shown.Opacity > 0 && document.IsEffectivelyVisible(shown))
                depthMargin += sceneDepth.SamplingMargin;
        }
        return margin + depthMargin;
    }

    internal static unsafe void CopyRows(SKBitmap from, SKPointI fromOrigin, SKBitmap to, SKRectI area, bool inspectOpacity = false)
    {
        var source = (byte*)from.GetPixels();
        var destination = (byte*)to.GetPixels();
        var targetSpace = to.ColorType == SKColorType.Alpha8 ? null : to.ColorSpace ?? RgbProfile.Srgb.Space;
        if (from.ColorType != to.ColorType || !RgbProfile.SameSpace(from.ColorSpace, targetSpace))
        {
            using var opaque = inspectOpacity && from.ColorType == SKColorType.RgbaF32 && to.ColorType == SKColorType.Rgba8888 &&
                area.Width >= 256 ? OpaqueFloatView(from, fromOrigin, area.Size) : null;
            using var sourcePixels = opaque == null ? from.PeekPixels() : null;
            var origin = opaque == null ? fromOrigin : SKPointI.Empty;
            var at = (nint)(destination + (long)area.Top * to.RowBytes + (long)area.Left * to.BytesPerPixel);
            if (!(opaque ?? sourcePixels)!.ReadPixels(to.Info.WithSize(area.Width, area.Height).WithColorSpace(targetSpace), at, to.RowBytes, origin.X, origin.Y))
                throw new InvalidOperationException("The rendered pixels could not be converted for display.");
            return;
        }
        var sourceStride = from.RowBytes;
        var targetStride = to.RowBytes;
        long bytes = (long)area.Width * from.BytesPerPixel;
        source += (long)fromOrigin.Y * sourceStride + (long)fromOrigin.X * from.BytesPerPixel;
        destination += (long)area.Top * targetStride + (long)area.Left * to.BytesPerPixel;
        for (var y = 0; y < area.Height; y++)
            Buffer.MemoryCopy(source + (long)y * sourceStride, destination + (long)y * targetStride, bytes, bytes);
    }

    private static unsafe SKPixmap? OpaqueFloatView(SKBitmap source, SKPointI origin, SKSizeI size)
    {
        var stride = source.RowBytes;
        var address = (byte*)source.GetPixels() + origin.Y * stride + origin.X * 16;
        for (var y = 0; y < size.Height; y++)
        {
            var pixel = (float*)(address + y * stride) + 3;
            for (var x = 0; x < size.Width; x++, pixel += 4)
                if (*pixel != 1f) return null;
        }
        return new SKPixmap(source.Info.WithSize(size.Width, size.Height).WithAlphaType(SKAlphaType.Opaque),
            (nint)address, stride);
    }

    /// <summary>Renders only the given layers (and their clipped followers) over a document-space area, for merges and copies.</summary>
    public static SKBitmap RenderLayers(Document document, IEnumerable<Layer> layers, SKRectI area)
    {
        var nodes = layers.ToList();
        using var tile = new Tile(new SKRectI(0, 0, area.Width, area.Height), new RenderView(1, new SKPoint(area.Left, area.Top)),
            depth: document.WorkingDepth, profile: document.Profile, trackUnlit: HasMultipleSceneLightLayers(nodes));
        RenderNodes(nodes, tile, null);
        tile.Canvas.Flush();
        return Pixels.Clone(tile.Bitmap);
    }

    internal static SKBitmap RenderCoverage(Document document, Layer layer, SKRectI area, SKSizeI size, float scale)
    {
        // Render the layer in isolation so only its own masks and transparency receive the shadow.
        var isolated = layer.Clone();
        isolated.Effects = null;
        isolated.Blend = BlendMode.Normal;
        isolated.BlendIf = new();
        using var tile = new Tile(SKRectI.Create(size.Width, size.Height), new RenderView(scale, new SKPoint(area.Left, area.Top)),
            depth: document.WorkingDepth, profile: document.Profile, trackUnlit: HasMultipleSceneLightLayers([isolated]));
        RenderNodes([isolated], tile, null);
        var mask = Pixels.NewMask(size.Width, size.Height);
        using var canvas = new SKCanvas(mask);
        canvas.DrawImage(Pixels.ImageOf(tile.Bitmap), 0, 0);
        return mask;
    }

    private static Layer Resolve(Layer layer, RenderOptions? options) =>
        options?.Overrides != null && options.Overrides.TryGetValue(layer.Id, out var replacement) ? replacement : layer;

    internal static bool HasMultipleSceneLightLayers(IReadOnlyList<Layer> layers, RenderOptions? options = null)
    {
        var count = 0;
        return Visit(layers);

        bool Visit(IReadOnlyList<Layer> nodes)
        {
            foreach (var node in nodes)
            {
                var layer = Resolve(node, options);
                if (!layer.Visible || layer.Opacity <= 0) continue;
                if (layer.SceneDepth?.Kind == SceneDepthKind.SceneLight && ++count == 2) return true;
                if (layer.IsGroup && Visit(layer.Children)) return true;
            }
            return false;
        }
    }

    private static void RenderNodes(IReadOnlyList<Layer> nodes, Tile tile, RenderOptions? options, int start = 0, int? end = null, bool clearBackdrop = false)
    {
        Layer WarpView(Layer layer) => options?.WarpPreview is { } warp && warp.LayerId == layer.Id
            ? layer.WarpAppearanceForView(tile.View.Scale, warp.Interactive, warp.Viewport, options.Cancellation)
            : layer.WarpAppearanceForView(tile.View.Scale, false, null, options?.Cancellation ?? default);
        var limit = end ?? nodes.Count;
        for (var i = start; i < limit; i++)
        {
            options?.Cancellation.ThrowIfCancellationRequested();
            var layer = Resolve(nodes[i], options);
            // A clipping base and the clipped layers directly above it render as one unit.
            var firstClipped = i + 1;
            while (i + 1 < limit && nodes[i + 1].Clipped) i++;
            if (layer.Clipped || !layer.Visible || layer.Opacity <= 0) continue;
            // A raster clipping base bounds the whole unit: its original alpha is restored
            // after blending its followers. Skip empty bands before resolving masks or effects.
            if (options?.EffectPatch?.LayerId != layer.Id && TryRasterBounds(layer, out var bounds) &&
                !tile.DocumentBounds.IntersectsWith(bounds)) continue;
            List<Layer>? clipped = null;
            for (var j = firstClipped; j <= i; j++)
            {
                var follower = Resolve(nodes[j], options);
                if (follower.Visible && follower.Opacity > 0)
                    (clipped ??= []).Add(WarpView(follower));
            }
            RenderUnit(WarpView(layer), clipped is null ? [] : clipped, tile, options, clearBackdrop);
            clearBackdrop = false;
        }
    }

    private static bool TryRasterBounds(Layer layer, out SKRect bounds)
    {
        bounds = default;
        if (layer.Kind != LayerKind.Raster || layer.Pixels == null || layer.HasWarp || layer.HasSmartFilterMask ||
            layer.Transform.Distort != null) return false;
        bounds = layer.VisibleBounds;
        return float.IsFinite(bounds.Left) && float.IsFinite(bounds.Top) && float.IsFinite(bounds.Right) &&
            float.IsFinite(bounds.Bottom) && !bounds.IsEmpty;
    }

    internal static SKRect? VisibilityBounds(Document document, Layer layer)
    {
        var bounds = SKRect.Empty;
        if (layer.Clipped)
        {
            var siblings = document.SiblingsOf(layer.Id);
            if (siblings == null) return null;
            var i = siblings.IndexOf(layer) - 1;
            while (i >= 0 && siblings[i].Clipped) i--;
            // Switching between the direct and clipping paths can change the entire base.
            if (i >= 0 && !Collect(siblings[i])) return null;
        }
        return Collect(layer) && !bounds.IsEmpty ? bounds : null;

        bool Collect(Layer node)
        {
            if (node.IsGroup)
            {
                // Mixing a seeded pass-through group can affect the backdrop outside its children.
                if (node.Blend == BlendMode.PassThrough &&
                    (node.Opacity < 1 || node.Mask != null || node.VectorMask != null || !node.BlendIf.IsIdentity))
                    return false;
                foreach (var child in node.Children)
                    if (child.Visible && child.Opacity > 0 && !Collect(child)) return false;
                return true;
            }
            if (!TryRasterBounds(node, out var rasterBounds)) return false;
            bounds = bounds.IsEmpty ? rasterBounds : SKRect.Union(bounds, rasterBounds);
            return true;
        }
    }

    private static void RenderUnit(Layer layer, IReadOnlyList<Layer> clipped, Tile tile, RenderOptions? options, bool clearBackdrop)
    {
        if (layer.IsAdjustment)
        {
            ApplyAdjustment(layer, tile);
            if (tile.Unlit is { } unlit) ApplyAdjustment(layer, unlit);
            return;
        }
        // Effects are drawn from an image that already has the mask applied, so the mask is not applied again.
        var effects = EffectsOf(layer, options, tile, out var localEffects);
        using var disposeLocal = localEffects;
        var hasMask = layer.RenderMask() != null && effects == null;
        if (layer.IsGroup && !hasMask && layer.Opacity >= 1 && layer.BlendIf.IsIdentity && layer.Blend == BlendMode.PassThrough && clipped.Count == 0)
        {
            RenderNodes(layer.Children, tile, options); // Pass-through folder.
            return;
        }
        RenderLayer(tile, layer, clipped, options, clearBackdrop, effects, hasMask);
        if (tile.Unlit is { } basis) RenderLayer(basis, layer, clipped, options, clearBackdrop, effects, hasMask);
    }

    private static void RenderLayer(Tile tile, Layer layer, IReadOnlyList<Layer> clipped, RenderOptions? options,
        bool clearBackdrop, EffectImage? effects, bool hasMask)
    {
        if (layer.Kind == LayerKind.Raster && !hasMask && layer.BlendIf.IsIdentity && clipped.Count == 0 && !layer.Blend.IsCustom())
        {
            var highPrecision = tile.Depth == ColorDepth.Sixteen;
            DrawPixels(layer, tile.Canvas, layer.Opacity, layer.Blend, effects, highPrecision, options,
                replaceClear: clearBackdrop && highPrecision && layer.Blend == BlendMode.Normal && effects == null);
            return;
        }

        // A Pass Through folder is rendered over a copy of what lies beneath it and then mixed back in by its mask and
        // opacity. For ordinary layers that equals compositing the folder on its own, and it is what lets adjustment
        // layers inside the folder see (and change) the picture below them.
        if (layer.IsGroup && layer.Blend == BlendMode.PassThrough && clipped.Count == 0)
        {
            tile.Canvas.Flush();
            using var seeded = tile.Sibling(trackUnlit: true);
            if (tile.Depth == ColorDepth.Eight) CopyRows(tile.Bitmap, SKPointI.Empty, seeded.Bitmap, seeded.Bitmap.Info.Rect);
            else seeded.DrawRaw(tile.Bitmap, Replace);
            if (seeded.Unlit is { } unlit)
            {
                tile.Unlit!.Canvas.Flush();
                CopyRows(tile.Unlit.Bitmap, SKPointI.Empty, unlit.Bitmap, unlit.Bitmap.Info.Rect);
            }
            RenderNodes(layer.Children, seeded, options);
            seeded.Canvas.Flush();
            Mix(tile, seeded.Bitmap, layer, hasMask);
            return;
        }

        using var content = tile.Sibling(trackUnlit: layer.IsGroup || clipped.Count > 0);
        if (layer.IsGroup) RenderNodes(layer.Children, content, options);
        else
        {
            DrawPixels(layer, content.Canvas, 1, BlendMode.Normal, effects, content.Depth == ColorDepth.Sixteen, options);
            if (clipped.Count > 0 && content.Unlit is { } unlit)
                DrawPixels(layer, unlit.Canvas, 1, BlendMode.Normal, effects, content.Depth == ColorDepth.Sixteen, options);
        }
        if (hasMask)
        {
            MultiplyByMask(layer, content, options);
            if (clipped.Count > 0 && content.Unlit is { } unlit) MultiplyByMask(layer, unlit, options);
        }

        if (clipped.Count > 0)
        {
            // Clipped layers paint onto the base's colors as if the base were opaque; the base's own coverage is
            // applied once, at the end. Blending onto the still-transparent base instead would let its color bleed
            // through and square its alpha wherever it is soft or semi-transparent.
            content.Canvas.Flush();
            using var baseAlpha = Pixels.Clone(content.Bitmap);
            MakeOpaque(content.Bitmap);
            if (content.Unlit is { } unlitBase)
            {
                unlitBase.Canvas.Flush();
                MakeOpaque(unlitBase.Bitmap);
            }
            foreach (var top in clipped)
            {
                RenderClippedLayer(top, content, options);
                if (content.Unlit is { } unlit) RenderClippedLayer(top, unlit, options);
            }
            using var restore = new SKPaint { BlendMode = SKBlendMode.DstIn };
            content.DrawRaw(baseAlpha, restore);
        }

        content.Canvas.Flush();
        if (!layer.BlendIf.IsIdentity)
        {
            tile.Canvas.Flush();
            BlendIfPixels.Apply(content.Bitmap, content.Bitmap, tile.Bitmap, layer.BlendIf);
        }
        if (layer.Blend.IsCustom())
        {
            // Skia has no equivalent for these modes, so the layer's finished content is combined by hand.
            tile.Canvas.Flush();
            var grid = tile.DocumentGrid;
            SeparableBlend.Composite(tile.Bitmap, content.Bitmap, layer.Blend, layer.Opacity, new((float)grid.X, (float)grid.Y), grid.Step);
            return;
        }
        using var paint = new SKPaint { BlendMode = layer.Blend.ToSkia(), Color = SKColors.White.WithAlpha(ToByte(layer.Opacity)) };
        if (tile.Depth == ColorDepth.Sixteen) paint.ColorF = new(1, 1, 1, (float)Math.Clamp(layer.Opacity, 0, 1));
        tile.DrawRaw(content.Bitmap, paint);
    }

    private static void RenderClippedLayer(Layer layer, Tile content, RenderOptions? options)
    {
        if (layer.IsAdjustment) { ApplyAdjustment(layer, content); return; }
        using var over = content.Sibling(trackUnlit: layer.IsGroup);
        var effects = EffectsOf(layer, options, over, out var localEffects);
        using var disposeLocal = localEffects;
        if (layer.IsGroup) RenderNodes(layer.Children, over, options);
        else DrawPixels(layer, over.Canvas, 1, BlendMode.Normal, effects, over.Depth == ColorDepth.Sixteen, options);
        if (layer.RenderMask() != null && effects == null) MultiplyByMask(layer, over, options);
        over.Canvas.Flush();
        if (!layer.BlendIf.IsIdentity)
        {
            content.Canvas.Flush();
            BlendIfPixels.Apply(over.Bitmap, over.Bitmap, content.Bitmap, layer.BlendIf);
        }
        if (layer.Blend.IsCustom())
        {
            content.Canvas.Flush();
            var grid = content.DocumentGrid;
            SeparableBlend.Composite(content.Bitmap, over.Bitmap, layer.Blend, layer.Opacity, new((float)grid.X, (float)grid.Y), grid.Step);
            return;
        }
        using var blend = new SKPaint { BlendMode = layer.Blend.ToSkia(), Color = SKColors.White.WithAlpha(ToByte(layer.Opacity)) };
        if (content.Depth == ColorDepth.Sixteen) blend.ColorF = new(1, 1, 1, (float)Math.Clamp(layer.Opacity, 0, 1));
        content.DrawRaw(over.Bitmap, blend);
    }

    private static readonly SKPaint Replace = new() { BlendMode = SKBlendMode.Src };

    /// <summary>Straightens premultiplied pixels and gives every covered pixel full alpha.</summary>
    private static unsafe void MakeOpaque(SKBitmap bitmap)
    {
        // SKBitmap queries its dimensions through Skia. Read them once per band.
        var info = bitmap.Info;
        if (info.ColorType == SKColorType.RgbaF32)
        {
            var colors = new PixelBuffer(bitmap);
            for (var y = 0; y < info.Height; y++)
            for (var x = 0; x < info.Width; x++)
            {
                var value = colors.Read(x, y);
                if (value.A > 0) colors.Write(x, y, value.Straight with { A = 1 });
            }
            return;
        }
        var pixels = (byte*)bitmap.GetPixels();
        var stride = bitmap.RowBytes;
        for (var y = 0; y < info.Height; y++)
        {
            var p = pixels + (long)y * stride;
            for (var x = 0; x < info.Width; x++, p += 4)
            {
                int a = p[3];
                if (a is 0 or 255) continue;
                p[0] = (byte)Math.Min(255, (p[0] * 255 + a / 2) / a);
                p[1] = (byte)Math.Min(255, (p[1] * 255 + a / 2) / a);
                p[2] = (byte)Math.Min(255, (p[2] * 255 + a / 2) / a);
                p[3] = 255;
            }
        }
    }

    /// <summary>tile = tile × (1 - m) + replacement × m, where m is the layer's mask times its opacity.</summary>
    private static void Mix(Tile tile, SKBitmap replacement, Layer layer, bool hasMask)
    {
        if (tile.Depth == ColorDepth.Sixteen) { MixHighPrecision(tile, replacement, layer, hasMask); return; }
        if (!hasMask && layer.Opacity >= 1 && layer.BlendIf.IsIdentity)
        {
            tile.DrawRaw(replacement, Replace);
            return;
        }
        if (!hasMask && layer.BlendIf.IsIdentity)
        {
            tile.Canvas.Flush();
            MixUniformBytes(tile.Bitmap, replacement, tile.Canvas.DeviceClipBounds, ToByte(layer.Opacity));
            return;
        }
        using var coverage = tile.Sibling(mask: true);
        coverage.Canvas.Clear(SKColors.Black.WithAlpha(ToByte(layer.Opacity)));
        if (hasMask) MultiplyByMask(layer, coverage);
        coverage.Canvas.Flush();
        BlendIfPixels.Apply(coverage.Bitmap, replacement, tile.Bitmap, layer.BlendIf);
        using (var canvas = new SKCanvas(replacement))
        using (var keep = new SKPaint { BlendMode = SKBlendMode.DstIn })
            canvas.DrawBitmap(coverage.Bitmap, 0, 0, keep);
        using (var remove = new SKPaint { BlendMode = SKBlendMode.DstOut }) tile.DrawRaw(coverage.Bitmap, remove);
        using var plus = new SKPaint { BlendMode = SKBlendMode.Plus };
        tile.DrawRaw(replacement, plus);
    }

    private static byte ToByte(double opacity) => (byte)Math.Clamp(Math.Round(opacity * 255), 0, 255);

    private static double ScaleOf(SKMatrix m)
    {
        if (m.Persp0 == 0 && m.Persp1 == 0)
        {
            var affine = Math.Sqrt(Math.Abs((double)m.ScaleX * m.ScaleY - (double)m.SkewX * m.SkewY));
            return Math.Abs(affine - 1) < 1e-6 ? 1 : affine;
        }
        // The Jacobian determinant at the source origin. The affine 2×2 corner alone changes when a
        // perspective is translated on screen, which selected different sampling/mip levels for render bands.
        double a = m.ScaleX, b = m.SkewX, c = m.TransX, d = m.SkewY, e = m.ScaleY, f = m.TransY, g = m.Persp0, h = m.Persp1, i = m.Persp2;
        var determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        var scale = Math.Abs(i) > 1e-12 ? Math.Sqrt(Math.Abs(determinant / (i * i * i))) : 1;
        return Math.Abs(scale - 1) < 1e-6 ? 1 : scale;
    }

    /// <summary>The sampling for drawing a bitmap through a matrix: exact pixels when nothing is resampled, smooth otherwise.</summary>
    public static SKSamplingOptions SamplingFor(SKMatrix matrix)
    {
        if (matrix.ScaleX == 1 && matrix.ScaleY == 1 && matrix.SkewX == 0 && matrix.SkewY == 0 && matrix.Persp0 == 0 && matrix.Persp1 == 0
            && matrix.TransX == MathF.Round(matrix.TransX) && matrix.TransY == MathF.Round(matrix.TransY))
            return new SKSamplingOptions(SKFilterMode.Nearest);
        return ScaleOf(matrix) < 1 ? new SKSamplingOptions(SKFilterMode.Linear) : new SKSamplingOptions(SKCubicResampler.CatmullRom);
    }

    /// <summary>
    /// Draws a bitmap through the canvas's current matrix. Strong reductions read from a prebuilt half-size pyramid, so
    /// a 24-megapixel layer shown at 10% costs about as much as a small one, and stays free of aliasing.
    /// </summary>
    internal static void DrawBitmap(SKCanvas canvas, SKBitmap bitmap, SKPaint paint, RenderOptions? options = null)
    {
        var scale = ScaleOf(canvas.TotalMatrix);
        var level = scale >= 0.5 || Pixels.IsLive(bitmap) ? 0 : (int)Math.Floor(Math.Log2(1 / scale));
        SKImage image;
        if (options?.PreparedLevels?.TryGetValue(bitmap, out var ready) == true) { image = ready.Image; level = ready.Level; }
        else image = Pixels.Level(bitmap, ref level);
        if (level == 0)
        {
            canvas.DrawImage(image, 0, 0, SamplingFor(canvas.TotalMatrix), paint);
            return;
        }
        canvas.Save();
        canvas.Scale((float)bitmap.Width / image.Width, (float)bitmap.Height / image.Height);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Restore();
    }

    /// <summary>The layer's pixels with its effects drawn around them, or null when it has none (or they cannot be drawn).</summary>
    private readonly record struct EffectImage(SKBitmap Image, int Inset, LayerEffectsRenderer.Patch? Patch = null);

    private static EffectImage? EffectsOf(Layer layer, RenderOptions? options, Tile tile, out LayerEffectsRenderer.Patch? local)
    {
        if (options?.PreparedEffects?.TryGetValue(layer.Id, out var prepared) == true)
        { local = null; return new(prepared.Image, prepared.Inset); }
        local = null;
        if (options?.EffectPatch is { } patch && patch.LayerId == layer.Id)
            return new EffectImage(patch.Image, patch.Inset, patch);
        if (layer.Pixels == null || layer.Effects?.Visible() is not { IsEmpty: false } visible) return null;
        var pixels = layer.RenderFilterPixels()!;
        var mask = layer.RenderMask();
        if (tile.EffectFrame is { } frame)
        {
            if (LayerEffectsRenderer.CachedVisible(pixels, mask, visible, layer.FillOpacity, existingOnly: true, frame) is { } ready)
                return new EffectImage(ready.Image, ready.Inset);
            if (LayerEffectsRenderer.CachedRegion(layer, pixels, mask, visible, frame, tile.View) is { } region)
                return new EffectImage(region.Image, region.Inset, region);
        }
        if (LayerEffectsRenderer.CachedVisible(pixels, mask, visible, layer.FillOpacity, existingOnly: false, tile.EffectFrame) is { } full)
            return new EffectImage(full.Image, full.Inset);
        local = LayerEffectsRenderer.RenderVisible(layer, pixels, mask, visible, tile.DocumentBounds);
        return local is { } part ? new EffectImage(part.Image, part.Inset, part) : null;
    }

    private static void DrawPixels(Layer layer, SKCanvas canvas, double opacity, BlendMode blend, EffectImage? effects, bool highPrecision, RenderOptions? options = null, bool replaceClear = false)
    {
        if (layer.Pixels == null) return;
        if (effects == null) opacity *= layer.FillOpacity;
        using var paint = new SKPaint { BlendMode = replaceClear ? SKBlendMode.Src : blend.ToSkia(), Color = SKColors.White.WithAlpha(ToByte(opacity)), IsAntialias = true };
        if (highPrecision) paint.ColorF = new(1, 1, 1, (float)Math.Clamp(opacity, 0, 1));
        void Draw(SKCanvas target)
        {
            if (effects is { } built)
            {
                // The effects image is the layer's pixels grown by the inset on every side, so it lands in the same place.
                target.Save();
                target.Translate(-built.Inset, -built.Inset);
                if (built.Patch is { } patch)
                {
                    var reduced = patch.Scale.Width != 1 || patch.Scale.Height != 1;
                    var sampling = reduced ? new SKSamplingOptions(SKFilterMode.Linear) : SamplingFor(target.TotalMatrix);
                    if (reduced) target.Scale(patch.Scale.Width, patch.Scale.Height);
                    using var pixmap = built.Image.PeekPixels();
                    using var image = SKImage.FromPixels(pixmap);
                    target.DrawImage(image, patch.Offset.X, patch.Offset.Y, sampling, paint);
                }
                else DrawBitmap(target, built.Image, paint, options);
                target.Restore();
                // While a stroke is in progress the effects are those of the pixels at its start; the wet paint goes over them.
                if (built.Patch == null && Pixels.IsLive(layer.Pixels) && layer.RenderMask() == null) DrawBitmap(target, layer.Pixels, paint, options);
            }
            else if (layer.SmartObject is { CanDrawVectors: true } source && layer.FilterSource == null && !layer.HasWarp
                && layer.Pixels.Width == source.Width && layer.Pixels.Height == source.Height
                && !layer.Transform.IsPureTranslation(source.Width, source.Height))
                source.DrawVectors(target, paint);
            else if (!layer.DrawSmartFilterPixels(target, paint)) DrawBitmap(target, layer.Pixels, paint, options);
        }
        var pixels = layer.Pixels;
        var corners = layer.Transform.Distort == null ? null : layer.Transform.Corners(pixels.Width, pixels.Height);
        if (corners != null && !Geometry.IsConvex(corners))
        {
            // A folded shape (a corner dragged past its neighbours) has no perspective that takes the image to it, so
            // each half is taken there on its own, as two triangles meeting along the shape's diagonal.
            var source = new SKPoint[] { new(0, 0), new(pixels.Width, 0), new(pixels.Width, pixels.Height), new(0, pixels.Height) };
            foreach (var (i, j, k) in new[] { (0, 1, 2), (0, 2, 3) })
            {
                if (Geometry.Affine(source[i], source[j], source[k], corners[i], corners[j], corners[k]) is not { } affine) continue;
                using var triangle = new SKPath();
                triangle.AddPoly([corners[i], corners[j], corners[k]], close: true);
                canvas.Save();
                if (layer.LayoutFrame is { } cropped) canvas.ClipRect(cropped.Bounds);
                canvas.ClipPath(triangle, SKClipOperation.Intersect, antialias: false);
                canvas.Concat(in affine);
                Draw(canvas);
                canvas.Restore();
            }
            return;
        }
        var matrix = layer.Matrix;
        canvas.Save();
        if (layer.LayoutFrame is { } frame) canvas.ClipRect(frame.Bounds);
        canvas.Concat(in matrix);
        Draw(canvas);
        canvas.Restore();
    }

    /// <summary>The matrix placing a layer's mask on the document: the pixel transform for raster layers, identity otherwise.</summary>
    public static SKMatrix MaskMatrix(Layer layer) => layer.MaskMatrix;

    private static void MultiplyByMask(Layer layer, Tile content, RenderOptions? options = null)
    {
        var mask = layer.RenderMask()!;
        if (layer.Pixels == null)
        {
            using var coverage = content.Sibling(mask: true);
            var outside = (byte)Math.Clamp(Math.Round(255 - (255 - layer.MaskDefault) * Math.Clamp(layer.MaskDensity, 0, 1)), 0, 255);
            coverage.Canvas.Clear(SKColors.Black.WithAlpha(outside));
            var matrix = layer.MaskMatrix;
            coverage.Canvas.Concat(in matrix);
            using (var sourcePaint = new SKPaint { BlendMode = SKBlendMode.Src }) DrawBitmap(coverage.Canvas, mask, sourcePaint, options);
            coverage.Canvas.Flush();
            using var multiply = new SKPaint { BlendMode = SKBlendMode.DstIn };
            content.DrawRaw(coverage.Bitmap, multiply);
            return;
        }
        DrawRasterMask(layer, content.Canvas, mask, options);
    }

    private static void DrawRasterMask(Layer layer, SKCanvas canvas, SKBitmap mask, RenderOptions? options = null)
    {
        var matrix = layer.Transform.Matrix(mask.Width, mask.Height);
        canvas.Save();
        canvas.Concat(in matrix);
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        DrawBitmap(canvas, mask, paint, options);
        canvas.Restore();
    }

    private static void ApplyAdjustment(Layer layer, Tile tile)
    {
        var depth = layer.SceneDepth;
        if (tile.OmitSceneLight && depth?.Kind == SceneDepthKind.SceneLight) depth = null;
        var adjustment = layer.Adjustment;
        if (depth == null && (adjustment == null || adjustment.IsIdentity)) return;
        if (depth?.Kind == SceneDepthKind.RangeMask && (adjustment == null || adjustment.IsIdentity)) return;
        tile.Canvas.Flush();
        var unlit = depth?.Kind == SceneDepthKind.SceneLight ? tile.Unlit : null;
        unlit?.Canvas.Flush();
        var source = unlit?.Bitmap ?? tile.Bitmap;
#if CANVAS_PERFORMANCE
        var copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        using var adjusted = Pixels.Clone(source);
        var (originX, originY, step) = tile.DocumentGrid;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Adjustment raster copy", copyStart);
        var adjustmentStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        // Bands already run side by side unless depth blur is processing a shared frame.
        var parallel = tile.Area.Height * (long)tile.Area.Width > 2_000_000;
        adjustment?.Apply(adjusted, adjusted.Info.Rect, originX, originY, step, parallel);
        if (depth != null)
            SceneDepthRenderer.Apply(depth, source, adjusted, originX, originY, step,
                parallel || tile.ParallelDepthBlur && depth.Kind == SceneDepthKind.FocusBlur);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Adjustment kernel", adjustmentStart);
        var mixStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        if (unlit != null) AddLightContribution(tile, source, adjusted, layer);
        else Mix(tile, adjusted, layer, layer.RenderMask() != null);
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Adjustment mix", mixStart);
#endif
    }
}
