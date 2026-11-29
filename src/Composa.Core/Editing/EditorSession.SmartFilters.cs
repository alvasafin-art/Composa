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
    public async Task<bool> PreviewSmartFiltersAsync(Layer layer, SmartFilter[] filters, Func<bool> current)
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
        await Task.Run(() => RenderSmartFilters(candidate, snapshot));
        if (!current() || pendingBefore != edit || document.Find(layer.Id) != layer || layer.Pixels != oldPixels)
        {
            if (candidate.Pixels != oldPixels && candidate.Pixels != oldSource && candidate.Pixels != candidate.FilterSource)
                candidate.Pixels?.Dispose();
            if (candidate.FilterSource != oldSource) candidate.FilterSource?.Dispose();
            if (candidate.Mask != oldMask) candidate.Mask?.Dispose();
            return false;
        }
        layer.Pixels = candidate.Pixels;
        layer.FilterSource = candidate.FilterSource;
        layer.SmartFilters = candidate.SmartFilters;
        layer.Transform = candidate.Transform;
        layer.Mask = candidate.Mask;
        layer.MaskTransform = candidate.MaskTransform;
        layer.VectorMask = candidate.VectorMask;
        layer.FilterPaddingX = candidate.FilterPaddingX;
        layer.FilterPaddingY = candidate.FilterPaddingY;
        InvalidateAll(); LayersChanged?.Invoke();
        return true;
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
    public void ChangeSmartFilter(Layer layer, Guid id, FilterSettings? settings = null, bool? enabled = null, bool remove = false, double? opacity = null, BlendMode? blend = null)
    {
        FinishText();
        if (PixelsLocked(layer) || !layer.SmartFilters.Any(f => f.Id == id)) return;
        Apply(remove ? "Delete Smart Filter" : "Change Smart Filter", () =>
        {
            layer.SmartFilters = layer.SmartFilters.Where(f => !remove || f.Id != id).Select(f => f.Id == id ? (f with { Settings = settings ?? f.Settings, Enabled = enabled ?? f.Enabled, Opacity = opacity ?? f.Opacity, Blend = blend ?? f.Blend }).Normalized() : f).ToArray();
            RenderSmartFilters(layer);
            if (layer.SmartFilters.Length == 0) { layer.FilterSource = null; layer.SmartFilterMask = null; }
        });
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
    private void RenderSmartFilters(Layer layer, Document? budgetDocument = null)
    {
        var source = layer.FilterSource!; var old = layer.Pixels!;
        var maskPlacement = layer.MaskTransform != null ? layer.MaskMatrix : (SKMatrix?)null;
        var originalSource = source;
        var sourceTransform = SmartFilterSourceTransform(layer);
        var sourceWidth = sourceTransform.Width; var sourceHeight = sourceTransform.Height;
        var result = source; var growX = 0; var growY = 0;
        try
        {
            var working = budgetDocument ?? document;
            if (Pixels.DepthOf(source) != working.WorkingDepth || !Pixels.ProfileOf(source).Equals(working.Profile))
                result = source = Pixels.ConvertWorking(source, working.WorkingDepth, working.Profile);
            foreach (var filter in layer.SmartFilters.Where(f => f.Enabled))
            {
#if CANVAS_PERFORMANCE
                var runStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var next = ImageFilters.Run(result, filter.Settings);
#if CANVAS_PERFORMANCE
                CanvasPerformanceTrace.StageCompleted("Smart Filter kernel and output", runStart);
#endif
                if (!DocumentLimits.FitsSurface(next.Result.Width, next.Result.Height)) { next.Result.Dispose(); throw new InvalidOperationException("The smart filter exceeds the surface size limit."); }
                try { FilterBlending.Apply(result, next.Result, next.GrowX, next.GrowY, filter.Opacity, filter.Blend); }
                catch { next.Result.Dispose(); throw; }
                if (!ReferenceEquals(result, source)) result.Dispose(); result = next.Result; growX += next.GrowX; growY += next.GrowY;
            }
            var candidate = (budgetDocument ?? document).Clone();
            var proposed = candidate.Find(layer.Id)!; proposed.Pixels = result; proposed.FilterSource = source;
            if (candidate.RasterPixels() > DocumentLimits.DocumentPixelBudget)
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
        }
        catch
        {
            if (!ReferenceEquals(result, source)) result.Dispose();
            if (!ReferenceEquals(source, originalSource)) source.Dispose();
            throw;
        }
    }
}
