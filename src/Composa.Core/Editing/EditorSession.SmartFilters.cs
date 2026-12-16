using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public bool CanSmartFilter => ActiveLayer is { Pixels: not null, Shape: null, Text: null } layer && !PixelsLocked(layer) && !IsEditingMask && !IsEditingComponent;
    public void PreviewSmartFilters(Layer layer, SmartFilter[] filters)
    {
        if (!IsInteracting || PixelsLocked(layer) || layer.Pixels == null) return;
        if (filters.Length > 64) throw new InvalidOperationException("This layer already has 64 smart filters.");
        layer.FilterSource ??= layer.Pixels; layer.SmartFilters = filters.Select(f => f.Normalized()).ToArray();
        RenderSmartFilters(layer); InvalidateAll(); LayersChanged?.Invoke();
    }

    /// <summary>Renders a borrowed snapshot off the UI thread and only adopts the current dialog's result.</summary>
    public async Task<bool> PreviewSmartFiltersAsync(Layer layer, SmartFilter[] filters, Func<bool> current,
        Guid? cameraRawFilter = null, CameraRawPreview cameraRawPreview = default)
    {
        if (!current() || !IsInteracting || PixelsLocked(layer) || layer.Pixels == null || document.Find(layer.Id) != layer) return false;
        if (filters.Length > 64) throw new InvalidOperationException("This layer already has 64 smart filters.");
        var edit = pendingBefore;
        var snapshot = document.Clone();
        var candidate = snapshot.Find(layer.Id)!;
        var oldPixels = candidate.Pixels;
        var oldSource = candidate.FilterSource ?? oldPixels;
        var oldMask = candidate.Mask;
        candidate.FilterSource = oldSource;
        candidate.SmartFilters = filters.Select(f => f.Normalized()).ToArray();
        await Task.Run(() => RenderSmartFilters(candidate, snapshot, cameraRawFilter, cameraRawPreview));
        if (!current() || pendingBefore != edit || document.Find(layer.Id) != layer || layer.Pixels != oldPixels)
        {
            DiscardSmartFilterCandidate(candidate, oldPixels!, oldSource!, oldMask);
            return false;
        }
        CopySmartFilterCandidate(layer, candidate);
        InvalidateAll(); LayersChanged?.Invoke();
        return true;
    }

    private static void DiscardSmartFilterCandidate(Layer candidate, SKBitmap oldPixels, SKBitmap oldSource, SKBitmap? oldMask)
    {
        if (candidate.Pixels != oldPixels && candidate.Pixels != oldSource && candidate.Pixels != candidate.FilterSource)
            candidate.Pixels?.Dispose();
        if (candidate.FilterSource != oldSource) candidate.FilterSource?.Dispose();
        if (candidate.Mask != oldMask) candidate.Mask?.Dispose();
    }

    private static void CopySmartFilterCandidate(Layer layer, Layer candidate)
    {
        layer.Pixels = candidate.Pixels;
        layer.FilterSource = candidate.FilterSource;
        layer.SmartFilters = candidate.SmartFilters;
        layer.Transform = candidate.Transform;
        layer.Mask = candidate.Mask;
        layer.MaskTransform = candidate.MaskTransform;
        layer.VectorMask = candidate.VectorMask;
        layer.FilterPaddingX = candidate.FilterPaddingX;
        layer.FilterPaddingY = candidate.FilterPaddingY;
    }
    public void AddSmartFilter(Layer layer, FilterSettings settings)
    {
        FinishText();
        if (layer.Pixels == null || layer.Shape != null || layer.Text != null || PixelsLocked(layer) || settings.IsIdentity) return;
        if (layer.SmartFilters.Length >= 64) throw new InvalidOperationException("This layer already has 64 smart filters.");
        Apply("Add Smart Filter", () =>
        {
            layer.FilterSource ??= layer.Pixels;
            layer.SmartFilters = layer.SmartFilters.Append(new SmartFilter(Guid.NewGuid(), settings)).ToArray();
            RenderSmartFilters(layer);
        });
        InvalidateAll(); LayersChanged?.Invoke();
    }
    public void ChangeSmartFilter(Layer layer, Guid id, FilterSettings? settings = null, bool? enabled = null, bool remove = false, double? opacity = null, BlendMode? blend = null, long? previousSample = null)
    {
        FinishText();
        if (document.Find(layer.Id) != layer || PixelsLocked(layer) || !layer.SmartFilters.Any(f => f.Id == id)) return;
        var blending = opacity != null || blend != null;
        ApplyPropertyChange(remove ? "Delete Smart Filter" : blending ? "Smart Filter Blending" : "Change Smart Filter", () =>
        {
            layer.SmartFilters = layer.SmartFilters.Where(f => !remove || f.Id != id).Select(f => f.Id == id ? (f with { Settings = settings ?? f.Settings, Enabled = enabled ?? f.Enabled, Opacity = opacity ?? f.Opacity, Blend = blend ?? f.Blend }).Normalized() : f).ToArray();
            RenderSmartFilters(layer);
            if (layer.SmartFilters.Length == 0) { layer.FilterSource = null; layer.SmartFilterMask = null; }
        }, blending ? previousSample : null);
        InvalidateAll(); LayersChanged?.Invoke();
    }
    /// <summary>Array order is evaluation order; positive direction moves up in the reversed Layers panel.</summary>
    public void MoveSmartFilter(Layer layer, Guid id, int direction)
    {
        FinishText();
        var index = Array.FindIndex(layer.SmartFilters, f => f.Id == id);
        if (PixelsLocked(layer) || index < 0 || direction == 0) return;
        var destination = Math.Clamp(index + Math.Sign(direction), 0, layer.SmartFilters.Length - 1);
        if (destination == index) return;
        Apply("Reorder Smart Filters", () =>
        {
            var filters = layer.SmartFilters.ToArray(); (filters[index], filters[destination]) = (filters[destination], filters[index]);
            layer.SmartFilters = filters; RenderSmartFilters(layer);
        });
        InvalidateAll(); LayersChanged?.Invoke();
    }
    private static LayerTransform SmartFilterSourceTransform(Layer layer)
    {
        var source = layer.FilterSource!; var old = layer.Pixels!; var matrix = layer.Matrix;
        if (layer.Transform.Distort != null)
            return LayerTransform.FromMatrix(SKMatrix.CreateTranslation(layer.FilterPaddingX, layer.FilterPaddingY).PostConcat(matrix), source.Width, source.Height);
        var sourceCenter = matrix.MapPoint(layer.FilterPaddingX + source.Width / 2f, layer.FilterPaddingY + source.Height / 2f);
        var sourceWidth = layer.Transform.Width * source.Width / old.Width; var sourceHeight = layer.Transform.Height * source.Height / old.Height;
        return layer.Transform with { X = sourceCenter.X - sourceWidth / 2, Y = sourceCenter.Y - sourceHeight / 2, Width = sourceWidth, Height = sourceHeight };
    }

    public bool SmartFilterSourceCoversCanvas(Layer layer) => SmartFilterSourceCoversCanvas(document, layer);

    private static bool SmartFilterSourceCoversCanvas(Document owner, Layer layer)
    {
        var input = layer.FilterSource ?? layer.Pixels!;
        var transform = layer.FilterSource == null ? layer.Transform : SmartFilterSourceTransform(layer);
        var bounds = transform.Matrix(input.Width, input.Height).MapRect(new SKRect(0, 0, input.Width, input.Height));
        return bounds.Left <= .5f && bounds.Top <= .5f && bounds.Right >= owner.Width - .5f && bounds.Bottom >= owner.Height - .5f;
    }

    private static (SKBitmap Result, int GrowX, int GrowY) RunSmartFilter(SKBitmap input, SmartFilter filter, bool coversCanvas, double scale = 1,
        CameraRawPreview preview = default, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var settings = filter.Settings;
        if (scale != 1)
        {
            settings = settings with
            {
                Radius = settings.Radius * scale, BloomRadius = settings.BloomRadius * scale,
                TonalRadius = settings.TonalRadius * scale, CameraRawScale = settings.CameraRawScale * scale,
                Painterly = settings.Painterly with { BrushSize = settings.Painterly.BrushSize * scale }
            };
        }
        if (preview != default && settings.Kind == FilterKind.CameraRaw)
            return (CameraRawPixels.Apply(input, settings.CameraRaw, settings.CameraRawScale, settings.Seed, preview,
                cancellation: cancellation), 0, 0);
        var next = FilterPixels(input, settings with { ClampEdges = coversCanvas || settings.ClampEdges }, cancellation: cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!DocumentLimits.FitsSurface(next.Result.Width, next.Result.Height))
                throw new InvalidOperationException("The smart filter exceeds the surface size limit.");
            FilterBlending.Apply(input, next.Result, next.GrowX, next.GrowY, filter.Opacity, filter.Blend);
            return next;
        }
        catch { next.Result.Dispose(); throw; }
    }

    /// <summary>Renders the preceding filters onto a reduced thumbnail, adopting the supplied bitmap.</summary>
    public static SKBitmap RenderSmartFilterDraftInput(SKBitmap thumbnail, IEnumerable<SmartFilter> preceding, double scale, bool coversCanvas,
        out SKPointI margin)
    {
        margin = default;
        try
        {
            foreach (var filter in preceding.Where(f => f.Enabled && !f.Settings.IsIdentity))
            {
                var next = RunSmartFilter(thumbnail, filter, coversCanvas, scale);
                margin = new SKPointI(margin.X + next.GrowX, margin.Y + next.GrowY);
                thumbnail.Dispose();
                thumbnail = next.Result;
            }
            return thumbnail;
        }
        catch { thumbnail.Dispose(); throw; }
    }

    private sealed record FilterStep(SmartFilter Filter, SKBitmap Output, int GrowX, int GrowY);
    private sealed record FilterPrefix(SKImage Generation, bool CoversCanvas, FilterStep[] Steps);
    private FilterPrefix? filterPrefix;
    private const long PrefixByteLimit = 128L * 1024 * 1024;

    private void RenderSmartFilters(Layer layer, Document? budgetDocument = null, Guid? cameraRawFilter = null,
        CameraRawPreview cameraRawPreview = default, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var source = layer.FilterSource!; var old = layer.Pixels!;
        var maskPlacement = layer.MaskTransform != null ? layer.MaskMatrix : (SKMatrix?)null;
        var originalSource = source;
        var sourceTransform = SmartFilterSourceTransform(layer);
        var sourceWidth = sourceTransform.Width; var sourceHeight = sourceTransform.Height;
        var working = budgetDocument ?? document;
        var coversCanvas = SmartFilterSourceCoversCanvas(working, layer);
        var lockAlpha = EffectiveLocks(working, layer).HasFlag(LayerLocks.Transparency);
        var result = source; var growX = 0; var growY = 0;
        bool ownsResult = false;
        try
        {
            if (Pixels.DepthOf(source) != working.WorkingDepth || !Pixels.ProfileOf(source).Equals(working.Profile))
                result = source = Pixels.ConvertWorking(source, working.WorkingDepth, working.Profile);
            var filters = layer.SmartFilters.Where(f => f.Id == cameraRawFilter || f.Enabled && !f.Settings.IsIdentity).ToArray();
            // Diagnostics inspect the Camera Raw step itself. Its predecessors are still evaluated and can be cached.
            var previewIndex = cameraRawFilter is { } id ? Array.FindIndex(filters, filter => filter.Id == id) : -1;
            if (previewIndex >= 0)
                filters = filters[..(previewIndex + 1)];
            var generation = filters.Length > 1 ? Pixels.ImageOf(source) : null;
            var cached = Volatile.Read(ref filterPrefix);
            List<FilterStep> steps = [];
            long bytes = 0;
            if (cached != null && ReferenceEquals(cached.Generation, generation) && cached.CoversCanvas == coversCanvas)
            {
                foreach (var step in cached.Steps)
                {
                    if (steps.Count >= filters.Length - 1 || step.Filter != filters[steps.Count]) break;
                    steps.Add(step);
                    result = step.Output;
                    growX = step.GrowX;
                    growY = step.GrowY;
                    bytes += result.ByteCount;
                }
            }
            for (var i = steps.Count; i < filters.Length; i++)
            {
#if CANVAS_PERFORMANCE
                var runStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var next = RunSmartFilter(result, filters[i], coversCanvas,
                    preview: filters[i].Id == cameraRawFilter ? cameraRawPreview : default, cancellation: cancellation);
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("Smart Filter kernel and output", runStart);
#endif
                if (ownsResult) result.Dispose();
                result = next.Result;
                growX += next.GrowX;
                growY += next.GrowY;
                ownsResult = true;
                if (i == steps.Count && i + 1 < filters.Length && bytes + result.ByteCount <= PrefixByteLimit)
                {
                    steps.Add(new(filters[i], result, growX, growY));
                    bytes += result.ByteCount;
                    ownsResult = false;
                }
            }
            if (lockAlpha && !ReferenceEquals(result, old))
            {
                using var aligned = Pixels.NewLike(old);
                using (var canvas = new SKCanvas(aligned))
                using (var paint = new SKPaint { BlendMode = SKBlendMode.Src })
                    canvas.DrawImage(Pixels.ImageOf(result), layer.FilterPaddingX - growX, layer.FilterPaddingY - growY, paint);
                var locked = Pixels.WithAlphaOf(aligned, old);
                if (ownsResult) result.Dispose();
                result = locked;
                ownsResult = true;
                growX = layer.FilterPaddingX; growY = layer.FilterPaddingY;
            }
            cancellation.ThrowIfCancellationRequested();
            var resizeMask = maskPlacement == null && layer.Mask != null && (old.Width != result.Width ||
                old.Height != result.Height || growX != layer.FilterPaddingX || growY != layer.FilterPaddingY);
            var retained = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance) { result, source };
            working.CollectBitmaps(retained, new(), includeSelection: false, replacingRaster: layer);
            if (!resizeMask && layer.Mask != null) retained.Add(layer.Mask);
            var maskUnits = resizeMask ? ((long)result.Width * result.Height + 3) / 4 : 0;
            if (maskUnits + retained.Sum(bitmap => ((long)bitmap.ByteCount + 3) / 4) > DocumentLimits.DocumentPixelBudget)
                throw new InvalidOperationException("The smart filter exceeds the document raster budget.");
            var center = sourceTransform.Matrix(source.Width, source.Height).MapPoint(result.Width / 2f - growX, result.Height / 2f - growY);
            var w = sourceWidth * result.Width / source.Width; var h = sourceHeight * result.Height / source.Height;
            if (maskPlacement == null && layer.Mask is { } mask && (old.Width != result.Width || old.Height != result.Height || growX != layer.FilterPaddingX || growY != layer.FilterPaddingY))
            {
                var next = Pixels.NewMask(result.Width, result.Height, 255);
                using var canvas = new SKCanvas(next); canvas.DrawBitmap(mask, growX - layer.FilterPaddingX, growY - layer.FilterPaddingY); layer.Mask = next;
            }
            if (layer.VectorMask is { } vector && (old.Width != result.Width || old.Height != result.Height || growX != layer.FilterPaddingX || growY != layer.FilterPaddingY))
            {
                var dx = growX - layer.FilterPaddingX; var dy = growY - layer.FilterPaddingY;
                layer.VectorMask = vector with { Nodes = vector.Nodes.Select(n => new BezierNode((n.X * old.Width + dx) / result.Width, (n.Y * old.Height + dy) / result.Height,
                    (n.InX * old.Width + dx) / result.Width, (n.InY * old.Height + dy) / result.Height, (n.OutX * old.Width + dx) / result.Width, (n.OutY * old.Height + dy) / result.Height) { StartsContour = n.StartsContour, StartsUnion = n.StartsUnion }).ToArray() };
            }
            layer.Transform = sourceTransform.Distort != null
                ? LayerTransform.FromMatrix(SKMatrix.CreateTranslation(-growX, -growY).PostConcat(sourceTransform.Matrix(source.Width, source.Height)), result.Width, result.Height)
                : sourceTransform with { X = center.X - w / 2, Y = center.Y - h / 2, Width = w, Height = h };
            layer.Pixels = result; layer.FilterSource = source; layer.FilterPaddingX = growX; layer.FilterPaddingY = growY;
            if (layer.MaskLinked && maskPlacement is { } placement) layer.PlaceMask(placement);
            Volatile.Write(ref filterPrefix, steps.Count == 0 ? null : new FilterPrefix(generation!, coversCanvas, [.. steps]));
        }
        catch
        {
            if (ownsResult) result.Dispose();
            if (!ReferenceEquals(source, originalSource)) source.Dispose();
            throw;
        }
    }
}
