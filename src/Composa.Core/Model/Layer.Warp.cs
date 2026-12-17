using Composa.Rendering;
using SkiaSharp;

namespace Composa.Model;

public sealed partial class Layer
{
    /// <summary>Immutable deformation of the retained source grid, evaluated after Smart Filters and before styles.</summary>
    public WarpMesh? Warp { get; set; }
    private sealed class WarpCache
    {
        public readonly Lock Gate = new();
        public sealed record Entry(WarpMesh Mesh, WarpGeometry Geometry, SKImage Source, SKImage? Original, SKImage? Mask,
            double Scale, bool Interactive, SKRectI? Crop, WarpedPixels Appearance, WarpedPixels? Before);
        public sealed record Covered(SKImage Source, SKImage Mask, SKPoint Origin, SKMatrix? Placement, SKBitmap Texture);
        public Entry? Native, Preview, Viewport;
        public Covered? InteractiveCoverage;
        private sealed record ReleaseRequest(WarpMesh? Keep);
        private ReleaseRequest? pendingRelease;

        public void RequestRelease(WarpMesh? keep)
        {
            Interlocked.Exchange(ref pendingRelease, new(keep));
            if (!Gate.TryEnter()) return;
            try { ApplyRelease(); }
            finally { Gate.Exit(); }
        }

        public void ApplyRelease()
        {
            if (Interlocked.Exchange(ref pendingRelease, null) is not { } request) return;
            if (request.Keep == null || Viewport?.Mesh.Equals(request.Keep) != true) Viewport = null;
            ReleaseCoverage();
        }

        public void ReleaseCoverage()
        {
            if (InteractiveCoverage is not { } cached) return;
            InteractiveCoverage = null;
            Rendering.Pixels.Invalidate(cached.Texture);
            cached.Texture.Dispose();
        }
    }
    private WarpCache warpCache = new();
    private Layer? warpMaskSource;

    internal void ReleaseWarpViewport(bool retainAppearance = false)
    {
        // UI completion must not wait for a rasterizer. Coverage stays owned by
        // this cache until its current reader exits the gate and applies release.
        warpCache.RequestRelease(retainAppearance ? Warp : null);
    }

    public bool HasWarp => Pixels != null && Warp is { IsIdentity: false };
    internal SKRect WarpBounds
    {
        get
        {
            if (Pixels == null) return SKRect.Empty;
            if (!HasWarp) return new(0, 0, Pixels.Width, Pixels.Height);
            var bounds = GeometryForWarp(Warp!).Bounds;
            if (FilterSource != null) bounds.Offset(FilterPaddingX, FilterPaddingY);
            return bounds;
        }
    }

    /// <summary>Borrowed immutable appearance node for the renderer. Independent masks remain in document space;
    /// linked raster/vector coverage follows the material, and styles are applied to its deformed silhouette.</summary>
    public Layer WarpAppearance(double scale = 1) => WarpAppearance(scale, interactive: false, crop: null);

    private Layer WarpAppearance(double scale, bool interactive, SKRectI? crop, CancellationToken cancellation = default)
    {
        if (!HasWarp) return this;
        var source = Pixels!;
        var sourceImage = Rendering.Pixels.ImageOf(source);
        var originalImage = HasSmartFilterMask ? Rendering.Pixels.ImageOf(FilterSource!) : null;
        WarpedPixels appearance; WarpedPixels? before;
        lock (warpCache.Gate)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var geometry = GeometryForWarp(Warp!);
                SKBitmap? mask;
                if ((Mask == null || MaskLinked && MaskFollowsWarp) && (VectorMask == null || VectorMaskFollowsWarp)) mask = RenderMask();
                else
                {
                    // Coverage added after Warp (or independent of the layer) must not enter its source texture.
                    warpMaskSource ??= new Layer();
                    warpMaskSource.Pixels = Pixels; warpMaskSource.Transform = Transform;
                    warpMaskSource.Mask = MaskLinked && MaskFollowsWarp ? Mask : null;
                    warpMaskSource.MaskTransform = MaskTransform; warpMaskSource.MaskEnabled = MaskEnabled; warpMaskSource.MaskDefault = MaskDefault;
                    warpMaskSource.MaskDensity = MaskDensity; warpMaskSource.MaskFeather = MaskFeather;
                    warpMaskSource.VectorMask = VectorMaskFollowsWarp ? VectorMask : null; warpMaskSource.VectorMaskEnabled = VectorMaskEnabled;
                    mask = warpMaskSource.RenderMask();
                }
                var maskImage = mask == null ? null : Rendering.Pixels.ImageOf(mask);
                bool Matches(WarpCache.Entry entry) => entry.Mesh.Equals(Warp) && ReferenceEquals(entry.Geometry, geometry)
                    && ReferenceEquals(entry.Source, sourceImage) && ReferenceEquals(entry.Original, originalImage)
                    && ReferenceEquals(entry.Mask, maskImage) && entry.Scale == scale && entry.Interactive == interactive
                    && (entry.Crop == crop || crop is { } requested && (entry.Crop == null || entry.Crop.Value.Contains(requested)));
                // A full appearance or a containing exact viewport also has every requested sample.
                // Validate the complete generation key before borrowing either one.
                var cached = crop != null && warpCache.Native is { } native && Matches(native)
                    ? native : crop != null ? warpCache.Viewport : scale == 1 ? warpCache.Native : warpCache.Preview;
                if (cached != null && Matches(cached))
                {
                    appearance = cached.Appearance; before = cached.Before;
                    if (!interactive) warpCache.ReleaseCoverage();
                }
                else
                {
                    var origin = FilterSource == null ? SKPoint.Empty : new SKPoint(-FilterPaddingX, -FilterPaddingY);
                    SKMatrix? coverage = mask == null ? null : SKMatrix.CreateScale((float)source.Width / mask.Width, (float)source.Height / mask.Height)
                        .PostConcat(SKMatrix.CreateTranslation(origin.X, origin.Y));
                    var texture = source;
                    var prepared = warpCache.InteractiveCoverage;
                    if (prepared != null && prepared.Source == sourceImage && prepared.Mask == maskImage && prepared.Origin == origin && prepared.Placement == coverage)
                        texture = prepared.Texture;
                    else
                    {
                        warpCache.ReleaseCoverage();
                        if (interactive && mask != null && (long)source.RowBytes * source.Height <= DocumentLimits.MaxWarpPreviewCoverageBytes)
                        {
                            texture = WarpRenderer.ApplyCoverage(source, mask, origin, coverage);
                            warpCache.InteractiveCoverage = new(sourceImage, maskImage!, origin, coverage, texture);
                        }
                    }
                    try
                    {
                        appearance = WarpRenderer.RenderRegion(texture, geometry, origin, ReferenceEquals(texture, source) ? mask : null, coverage, scale,
                            cancellationToken: cancellation, interactive: interactive, renderClip: crop);
                    }
                    finally
                    {
                        // The exact raster samples the same immutable material. Only the tessellation and output grid change.
                        if (!interactive) warpCache.ReleaseCoverage();
                    }
                    before = null;
                    try
                    {
                        if (originalImage != null)
                        {
                            if (ReferenceEquals(source, FilterSource) && FilterPaddingX == 0 && FilterPaddingY == 0) before = appearance;
                            else
                            {
                                var raw = FilterSource!; var extent = Rendering.Pixels.ContentBounds(raw);
                                var region = extent.IsEmpty ? new SKRect(0, 0, raw.Width, raw.Height) : new SKRect(extent.Left, extent.Top, extent.Right, extent.Bottom);
                                // A black filter mask must reproduce the original warp independently of the filter's
                                // growing border/tessellation. Both textures still land in the same output pixel grid.
                                var originalGeometry = new WarpGeometry(Warp!, raw.Width, raw.Height, region);
                                before = WarpRenderer.RenderRegion(raw, originalGeometry, SKPoint.Empty, mask, coverage, scale, appearance.Bounds, cancellation,
                                    interactive: interactive, renderClip: crop);
                            }
                        }
                    }
                    catch { appearance.Dispose(); throw; }
                    // Render bands may still read the preceding generation. Its bitmap is collected only after the
                    // last borrowed appearance node releases it, never disposed while another band is drawing.
                    var next = new WarpCache.Entry(Warp!, geometry, sourceImage, originalImage, maskImage, scale, interactive, crop, appearance, before);
                    if (crop.HasValue) warpCache.Viewport = next;
                    else if (scale == 1)
                    {
                        warpCache.Native = next;
                        // The full appearance now covers every viewport. Drop the redundant cache root;
                        // existing borrowers retain their generation without disposing shared pixels.
                        warpCache.Viewport = null;
                    }
                    else
                    {
                        warpCache.Preview = next;
                        if (warpCache.Native?.Mesh.Equals(Warp) == false) warpCache.Native = null;
                    }
                }
            }
            finally { warpCache.ApplyRelease(); }
        }
        var proxy = Clone(); proxy.Warp = null; proxy.Pixels = appearance.Bitmap;
        var frame = SKMatrix.CreateScale((float)appearance.Bounds.Width / appearance.Bitmap.Width, (float)appearance.Bounds.Height / appearance.Bitmap.Height)
            .PostConcat(SKMatrix.CreateTranslation(appearance.Bounds.Left, appearance.Bounds.Top)).PostConcat(WarpMatrix);
        proxy.Transform = LayerTransform.FromMatrix(frame, appearance.Bitmap.Width, appearance.Bitmap.Height);
        proxy.FilterSource = null; proxy.SmartFilters = []; proxy.SmartFilterMask = null; proxy.FilterPaddingX = proxy.FilterPaddingY = 0;
        proxy.SmartFilterMaskPlacement = null;
        if (before != null)
        {
            proxy.FilterSource = before.Bitmap; proxy.SmartFilters = SmartFilters; proxy.SmartFilterMask = SmartFilterMask;
            proxy.SmartFilterMaskX = proxy.SmartFilterMaskY = 0;
            if (!proxy.Matrix.TryInvert(out var inverse)) throw new InvalidOperationException("The Warp appearance transform is singular.");
            proxy.SmartFilterMaskPlacement = SmartFilterMaskMatrix.PostConcat(inverse);
        }
        proxy.Shape = null; proxy.Text = null; proxy.SmartObject = null; proxy.VectorMask = null;
        if (VectorMask != null && !VectorMaskFollowsWarp)
        {
            double X(double value) => (value * Pixels!.Width - (FilterSource == null ? 0 : FilterPaddingX) - appearance.Bounds.Left) / appearance.Bounds.Width;
            double Y(double value) => (value * Pixels!.Height - (FilterSource == null ? 0 : FilterPaddingY) - appearance.Bounds.Top) / appearance.Bounds.Height;
            proxy.VectorMask = VectorMask with { Nodes = VectorMask.Nodes.Select(n => new BezierNode(X(n.X), Y(n.Y), X(n.InX), Y(n.InY), X(n.OutX), Y(n.OutY)) { StartsContour = n.StartsContour, StartsUnion = n.StartsUnion }).ToArray() };
        }
        if (scale != 1 && Effects is { } effects) proxy.Effects = ScaleWarpEffects(effects, (double)appearance.Bitmap.Width / appearance.Bounds.Width);
        if (MaskLinked && MaskFollowsWarp) proxy.Mask = null;
        else if (Mask != null) { proxy.MaskLinked = false; proxy.PlaceMask(MaskMatrix); }
        return proxy;
    }

    internal static LayerEffects ScaleWarpEffects(LayerEffects effects, double scale) => effects.MapEntries(item => ScaleEffectFields(item, scale));
    private static LayerEffects ScaleEffectFields(LayerEffects effects, double scale) => effects with
    {
        Stroke = effects.Stroke is { } stroke ? stroke with { Size = stroke.Size * scale } : null,
        Shadow = effects.Shadow is { } shadow ? shadow with { Distance = shadow.Distance * scale, Blur = shadow.Blur * scale } : null,
        InnerShadow = effects.InnerShadow is { } inner ? inner with { Distance = inner.Distance * scale, Blur = inner.Blur * scale } : null,
        OuterGlow = effects.OuterGlow is { } outer ? outer with { Size = outer.Size * scale } : null,
        InnerGlow = effects.InnerGlow is { } glow ? glow with { Size = glow.Size * scale } : null
    };

    internal Layer WarpAppearanceForView(float viewScale, bool interactive = false, SKRect? viewport = null)
        => WarpAppearanceForView(viewScale, interactive, viewport, default);

    internal Layer WarpAppearanceForView(float viewScale, bool interactive, SKRect? viewport, CancellationToken cancellation)
    {
        if (!HasWarp) return this;
        var matrix = WarpMatrix;
        // A projective transform can magnify an arbitrarily small region near its horizon. Keep its native cache.
        double a = matrix.ScaleX, b = matrix.SkewX, c = matrix.SkewY, d = matrix.ScaleY;
        var sum = a * a + b * b + c * c + d * d; var determinant = a * d - b * c;
        var magnification = matrix.Persp0 != 0 || matrix.Persp1 != 0 ? 1
            : Math.Sqrt((sum + Math.Sqrt(Math.Max(0, sum * sum - 4 * determinant * determinant))) / 2) * viewScale;
        var scale = 1.0;
        if (interactive)
        {
            // A zoomed-in drag otherwise rasterizes the full layer for every mesh change.
            // Keep the normal viewport resolution once the pointer is released.
            const double pixelBudget = 1_500_000;
            var bounds = GeometryForWarp(Warp!).Bounds;
            var area = (double)bounds.Width * bounds.Height;
            while (area * scale * scale > pixelBudget) scale /= 2;
        }
        while (scale / 2 >= magnification && scale * Math.Max(Pixels!.Width, Pixels.Height) > 2) scale /= 2;
        SKRectI? crop = null;
        if (scale == 1 && viewScale == 1 && viewport is { } window && Effects?.IsEmpty != false
            && Mask == null && VectorMask == null && !HasSmartFilterMask
            && matrix == SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)
            && matrix.TransX == MathF.Round(matrix.TransX) && matrix.TransY == MathF.Round(matrix.TransY))
        {
            // Keep Skia's native raster origin and skip mesh chunks outside the view.
            // Rebasing the destination would change some interpolated channel values.
            window.Offset(-matrix.TransX, -matrix.TransY);
            var bounds = Geometry.RoundOut(GeometryForWarp(Warp!).Bounds);
            var visible = Geometry.Intersect(bounds, Geometry.RoundOut(window));
            if (!visible.IsEmpty && visible != bounds)
            {
                // Keep a little exact coverage around the view so small pans and toolbar reflow can
                // reuse it. Only the chunk rejection region grows: the full raster origin, allocation,
                // tessellation and samples stay unchanged.
                const int cacheTile = 128;
                var retained = new SKRectI((int)(Math.Floor(visible.Left / (double)cacheTile) * cacheTile),
                    (int)(Math.Floor(visible.Top / (double)cacheTile) * cacheTile),
                    (int)(Math.Ceiling(visible.Right / (double)cacheTile) * cacheTile),
                    (int)(Math.Ceiling(visible.Bottom / (double)cacheTile) * cacheTile));
                retained = Geometry.Intersect(bounds, retained);
                if (retained != bounds) crop = retained;
            }
        }
        return WarpAppearance(scale, interactive && scale < 1, crop, cancellation);
    }

    /// <summary>Coverage for picking the actual visible material, excluding styles such as its cast shadow.</summary>
    public float HitCoverage(SKPoint documentPoint, float viewScale = 1)
    {
        if (LayoutFrame is { } frame && !frame.Bounds.Contains(documentPoint)) return 0;
        // Picking needs only this pixel. Native viewport rendering retains the full raster origin;
        // a containing viewport or a full appearance remains a cache hit.
        var appearance = WarpAppearanceForView(viewScale, viewport: SKRect.Create(documentPoint.X - 2, documentPoint.Y - 2, 4, 4));
        if (appearance.Pixels == null || !appearance.Matrix.TryInvert(out var inverse)) return 0;
        var point = inverse.MapPoint(documentPoint); var x = (int)Math.Floor(point.X); var y = (int)Math.Floor(point.Y);
        var material = appearance.RenderFilterPixels()!;
        if (x < 0 || y < 0 || x >= material.Width || y >= material.Height) return 0;
        var alpha = Text != null && !HasWarp ? 1 : new PixelBuffer(material).Read(x, y).A;
        if (appearance.RenderMask() is { } mask)
        {
            var mx = Math.Min(mask.Width - 1, (int)(point.X * mask.Width / material.Width));
            var my = Math.Min(mask.Height - 1, (int)(point.Y * mask.Height / material.Height));
            alpha *= mask.GetPixel(mx, my).Alpha / 255f;
        }
        return alpha;
    }
}
