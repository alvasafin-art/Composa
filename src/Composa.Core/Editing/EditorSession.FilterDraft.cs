using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private FilterDraftFrame? filterDraftFrame, capturedFilterDraft;
    private Document? capturedFilterEdit;
    private bool showFilterOriginal;

    // Comparison is view-only. Workers may finish while the original is on screen.
    public void ShowFilterOriginal(bool original)
    {
        if (showFilterOriginal == original) return;
        showFilterOriginal = original;
        ViewportInvalidated?.Invoke(null, null);
    }

    private FilterDraftFrame? ViewFilterDraft => showFilterOriginal ? null :
        (capturedFilterDraft ?? (IsInteracting ? filterDraftFrame : null)) is { IsCurrent: true } frame ? frame : null;

    private void CaptureFilterDraft(EditorSession snapshot)
    {
        if (ViewFilterDraft is not { } frame) return;
        var replacement = frame.Layer?.Clone();
        if (replacement is { Kind: LayerKind.Raster, Mask: null, VectorMask: null, Effects: null, HasWarp: false, HasSmartFilterMask: false } &&
            !GpuAcceleration.EditorEnabled && snapshot.document.Layers.Count == 1 && snapshot.document.Layers[0].Id == replacement.Id)
        {
            // The rendering snapshot can use the ordinary raster path, including its sampling preparation.
            // Only this private canvas copy sees the substitution; the navigator and document retain the source.
            snapshot.document.Layers[0] = replacement;
            replacement = null;
        }
        snapshot.capturedFilterDraft = frame with { Layer = replacement };
        snapshot.capturedFilterEdit = pendingBefore;
    }

    private bool TryRenderFilterRaster(SKBitmap target, SKRectI area, RenderView view, SKRectI? viewport,
        CancellationToken cancellation)
    {
        if (ViewFilterDraft is not { } frame || PlainFilterLayer(frame) is not { Pixels: { } pixels } layer ||
            target.ColorType != SKColorType.Rgba8888 || target.AlphaType != SKAlphaType.Premul ||
            !Pixels.ProfileOf(target).Equals(document.Profile))
            return false;
        DocumentRenderer.RenderFilterRaster(target, area, viewport ?? area, view, pixels, layer.Matrix, cancellation);
        return true;
    }

    // A bounded plain RGB8 frame is cheaper to present in the next UI draw than to
    // send through a second worker and dispatcher turn. Larger or layered previews stay asynchronous.
    private bool ComposeFilterDraftDirectly => ViewFilterDraft is { ComposeDirectly: true } frame &&
        document.Profile.Equals(RgbProfile.Srgb) && PlainFilterLayer(frame) != null;

    private Layer? PlainFilterLayer(FilterDraftFrame frame)
    {
        if (frame is not { Exact: null, Alpha: null } || document.Layers.Count != 1 ||
            document.WorkingDepth != ColorDepth.Eight || document.SceneCamera != null || GpuAcceleration.EditorEnabled ||
            SoloLayerId != null || comparisonGroup != null)
            return null;
        var layer = frame.Layer ?? document.Layers[0];
        if (layer is not { Kind: LayerKind.Raster, Visible: true, Opacity: 1, FillOpacity: 1,
            Blend: BlendMode.Normal, Clipped: false, Effects: null, Mask: null, VectorMask: null, LayoutFrame: null,
            HasWarp: false, HasSmartFilterMask: false, SmartObject: null, Pixels: { } pixels } ||
            !layer.BlendIf.IsIdentity || pixels.ColorType != SKColorType.Rgba8888 || pixels.AlphaType != SKAlphaType.Premul ||
            !Pixels.ProfileOf(pixels).Equals(document.Profile))
            return null;
        var matrix = layer.Matrix;
        return matrix.SkewX == 0 && matrix.SkewY == 0 && matrix.Persp0 == 0 && matrix.Persp1 == 0 &&
            matrix.ScaleX > 0 && matrix.ScaleY > 0 ? layer : null;
    }

    private bool MatchesFilterDraft(EditorSession snapshot) => snapshot.capturedFilterDraft?.IsCurrent != false &&
        (snapshot.capturedFilterEdit == null ? ViewFilterDraft == null :
            ViewFilterDraft != null && ReferenceEquals(snapshot.capturedFilterEdit, pendingBefore));

    private sealed record FilterDraftFrame(Layer? Layer, string? AlphaChannel, SKBitmap? Alpha, SKMatrix AlphaToDocument)
    {
        public ExactFrameLifetime? Exact { get; init; }
        public bool ComposeDirectly { get; init; }
        public bool IsCurrent => Exact?.IsCurrent != false;
    }

    private sealed class ExactFrameLifetime
    {
        private int obsolete;
        public bool IsCurrent => Volatile.Read(ref obsolete) == 0;
        public void Invalidate() => Volatile.Write(ref obsolete, 1);
    }

    /// <summary>A serial viewport worker for one filter dialog. The edit's source remains unchanged until Apply.</summary>
    public sealed partial class FilterDraft : IDisposable
    {
        private readonly EditorSession owner;
        private readonly Document? edit;
        private readonly Document canvas;
        private readonly Layer layer;
        private readonly Layer basis;
        private readonly SKBitmap source;
        private readonly SKMatrix toDocument;
        private readonly SKRectI baseDamage;
        private readonly int damageMargin;
        private readonly SKImage? selectionImage;
        private readonly RgbChannels components;
        private readonly bool mask, smartMask, lockedAlpha, canGrow, wholeImage;
        private readonly string? alpha;
        private readonly SmartFilterDraftStack? stack;
        private readonly CameraRawPixels.DraftCache cameraRaw = new();
        private FilterPreviewGrid grid;
        private SKBitmap? sample, coverage, component;
        private FilterDraftFrame? published;
        private FilterPreviewGrid publishedGrid;
        private bool disposed;

        internal FilterDraft(EditorSession owner, Layer layer, SmartFilter[]? originalStack = null, Guid? editedFilter = null)
        {
            this.owner = owner;
            edit = owner.pendingBefore;
            canvas = owner.document;
            this.layer = layer;
            basis = layer.Clone();
            damageMargin = owner.DamageMargin;
            baseDamage = owner.AffectedArea(layer);
            if (originalStack != null)
            {
                source = basis.FilterSource ?? basis.Pixels!;
                var sourceTransform = basis.FilterSource == null ? basis.Transform : SmartFilterSourceTransform(basis);
                toDocument = sourceTransform.Matrix(source.Width, source.Height);
                stack = new SmartFilterDraftStack(basis, originalStack, editedFilter!.Value, owner.SmartFilterSourceCoversCanvas(layer),
                    EffectiveLocks(canvas, layer).HasFlag(LayerLocks.Transparency));
                wholeImage = true;
                return;
            }
            source = owner.previewOriginal!;
            toDocument = owner.TargetMatrix(layer);
            mask = owner.IsEditingMask;
            smartMask = owner.IsEditingSmartFilterMask;
            alpha = owner.EditingAlphaChannel;
            components = owner.EditingRgbChannels;
            lockedAlpha = !mask && EffectiveLocks(canvas, layer).HasFlag(LayerLocks.Transparency);
            selectionImage = owner.previewSelection is { } selection ? Pixels.ImageOf(selection) : null;
            canGrow = !mask && components == RgbChannels.All && selectionImage == null && basis.Mask == null && !lockedAlpha &&
                basis.Transform.IsPureTranslation(source.Width, source.Height);
            wholeImage = mask || basis.Effects?.Visible().IsEmpty == false || basis.VectorMask != null;
        }

        private bool IsCurrent => !disposed && owner.pendingBefore == edit && owner.document == canvas &&
            (stack != null ? canvas.Find(layer.Id) == layer : owner.previewLayer == layer && owner.previewOriginal == source);

        // A canceled editor can unwind after a tab switch has already started another edit.
        public void CancelIfCurrent()
        {
            if (!IsCurrent) return;
            if (stack == null) owner.CancelPreview();
            else owner.Cancel();
        }

        public async Task<bool> RenderAsync(FilterSettings settings, CameraRawPreview preview, SKRect visible, double zoom,
            Func<bool> current, CancellationToken cancellation, RgbProfile? displayProfile = null)
        {
            if (!IsCurrent || !current()) return false;
            if (stack == null) settings = owner.FilterForPreview(settings);
            var margin = wholeImage ? null : FilterPreviewGrid.SamplingMargin(settings);
            // Keep enough source around a crop for viewport sampling and nearby adjustments.
            if (margin is { } padding) margin = Math.Max(128, padding + damageMargin);
            var nextGrid = FilterPreviewGrid.ForView(source, toDocument, visible, zoom, margin);
            var (frame, pixels) = await Task.Run(() => Render(nextGrid, settings, preview, cancellation), cancellation);
            if (cancellation.IsCancellationRequested || !IsCurrent || !current())
            {
                pixels.Dispose();
                return false;
            }
            InvalidateExactFrame();
            double scale = Math.Min(1, zoom);
            const int viewportPadding = 128;
            published = frame with
            {
                ComposeDirectly = !visible.IsEmpty && Equals(displayProfile, canvas.Profile) &&
                    (visible.Width * scale + viewportPadding) * (visible.Height * scale + viewportPadding) <= 1_000_000
            };
            publishedGrid = nextGrid;
            Publish(published);
            return true;
        }

        public void ViewChanged(SKRect visible)
        {
            if (published == null || published.Exact != null || !ReferenceEquals(owner.filterDraftFrame, published) ||
                publishedGrid.Region == source.Info.Rect || !toDocument.TryInvert(out var inverse)) return;
            var needed = Geometry.Intersect(source.Info.Rect, Geometry.RoundOut(inverse.MapRect(visible)));
            if (!needed.IsEmpty && !publishedGrid.Region.Contains(needed))
                Publish(null);
        }

        private (FilterDraftFrame Frame, SKBitmap Pixels) Render(FilterPreviewGrid nextGrid, FilterSettings settings,
            CameraRawPreview preview, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (sample == null || nextGrid != grid)
            {
                ReleaseSamples();
                grid = nextGrid;
                sample = grid.Sample(source);
                try
                {
                    if (stack != null && (Pixels.DepthOf(sample) != canvas.WorkingDepth || !Pixels.ProfileOf(sample).Equals(canvas.Profile)))
                    {
                        var converted = Pixels.ConvertWorking(sample, canvas.WorkingDepth, canvas.Profile);
                        sample.Dispose();
                        sample = converted;
                    }
                    coverage = selectionImage == null ? null : grid.SampleMask(selectionImage);
                    component = !mask && Pixels.IsSingleChannel(components) ? Pixels.ExtractChannel(sample, components) : null;
                }
                catch { ReleaseSamples(); throw; }
            }

            cancellation.ThrowIfCancellationRequested();
            if (stack != null)
            {
                var proxy = stack.Render(sample, grid, toDocument, settings, preview, cameraRaw, cancellation);
                return (new(proxy, null, null, default), proxy.Pixels!);
            }
            var scaled = grid.ScaleSettings(settings);
            var (result, growX, growY) = FilterPixels(component ?? sample, scaled, preview, cameraRaw, cancellation);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if ((growX != 0 || growY != 0) && !canGrow)
                {
                    var cropped = AlignDraft(sample, result, -growX, -growY);
                    result.Dispose();
                    result = cropped;
                    growX = growY = 0;
                }
                MixBySelection(sample, result, coverage);
                if (!mask && components != RgbChannels.All) Pixels.ConstrainChannels(result, sample, components);
                if (lockedAlpha)
                {
                    var constrained = Pixels.WithAlphaOf(result, sample);
                    result.Dispose();
                    result = constrained;
                }
                cancellation.ThrowIfCancellationRequested();
                var matrix = grid.ToSource(growX, growY).PostConcat(toDocument);
                if (alpha != null) return (new(null, alpha, result, matrix), result);
                var proxy = basis.Clone();
                if (smartMask)
                {
                    proxy.SmartFilterMask = result;
                    proxy.SmartFilterMaskPlacement = matrix.PostConcat(proxy.Matrix.Invert());
                }
                else if (mask)
                {
                    proxy.Mask = result;
                    proxy.PlaceMask(matrix);
                    proxy.MaskFeather *= grid.Scale;
                }
                else
                {
                    proxy.Pixels = result;
                    proxy.Transform = LayerTransform.FromMatrix(matrix, result.Width, result.Height);
                    if (proxy.Mask != null) proxy.PlaceMask(basis.MaskMatrix);
                    if (proxy.Effects is { } effects) proxy.Effects = Layer.ScaleWarpEffects(effects, grid.Scale);
                }
                return (new(proxy, null, null, default), result);
            }
            catch { result.Dispose(); throw; }
        }

        private void Publish(FilterDraftFrame? frame) =>
            owner.SetFilterDraftFrame(frame, owner.document == canvas ? baseDamage : owner.document.Bounds, damageMargin);

        private void ReleaseSamples()
        {
            cameraRaw.Reset();
            stack?.Reset();
            sample?.Dispose(); sample = null;
            coverage?.Dispose(); coverage = null;
            component?.Dispose(); component = null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            InvalidateExactFrame();
            exact?.Release();
            exact = null;
            if (published != null && ReferenceEquals(owner.filterDraftFrame, published))
                Publish(null);
            ReleaseSamples();
        }
    }

    public FilterDraft CreateFilterDraft() => new(this, previewLayer ?? throw new InvalidOperationException("No filter edit is open."));
    public FilterDraft CreateSmartFilterDraft(Layer layer, SmartFilter[] original, Guid id) => new(this, layer, original, id);

    private void SetFilterDraftFrame(FilterDraftFrame? frame, SKRectI damage, int margin)
    {
        if (filterDraftFrame?.Layer is { } old) damage = Geometry.Union(damage, PaddedBounds(old, margin));
        if (frame?.Layer is { } replacement) damage = Geometry.Union(damage, PaddedBounds(replacement, margin));
        filterDraftFrame = frame;
        // Only the viewport consumes this layer. Invalidation of Composite or thumbnails would render the original.
        ViewportInvalidated?.Invoke(damage, null);
    }

    private static SKBitmap AlignDraft(SKBitmap grid, SKBitmap pixels, int x, int y)
    {
        var result = Pixels.NewLike(grid);
        try
        {
            using var canvas = new SKCanvas(result);
            using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawImage(Pixels.ImageOf(pixels), x, y, paint);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
