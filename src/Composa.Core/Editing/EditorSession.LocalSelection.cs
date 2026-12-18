using Composa.Rendering;
using Composa.Selections;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Editing;

public enum ObjectSelectionProfile { Normal, HairAndFur, FineDetailsAndText }

public sealed partial class EditorSession
{
    public bool CanRemoveBackground => CanEditPixels && !IsEditingMask && !IsEditingChannel && !IsInteracting &&
        ActiveLayer is { Pixels: not null } layer && !EffectiveLocks(layer).HasFlag(Composa.Model.LayerLocks.Transparency);

    public async Task<bool> RemoveBackgroundAsync(CancellationToken cancellation = default, Func<bool>? canApply = null)
    {
        if (!CanRemoveBackground || ActiveLayer is not { Pixels: { } source } layer) return false;
        if (!ModelRunner.CanRun(LocalSelectionModels.Openings))
            throw new InvalidOperationException("Install BiRefNet V2 Lite DIS5K in AI Settings → Models.");
        var revision = Revision;
        var history = History.CurrentId;
        using var cutout = await Task.Run(() =>
        {
            using var alpha = LocalSelectionGeometry.PredictForeground(source, cancellation);
            return ApplyForegroundAlpha(source, alpha);
        }, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (Revision != revision || History.CurrentId != history || ActiveLayer != layer ||
            layer.Pixels != source || !CanRemoveBackground || canApply?.Invoke() == false) return false;
        if (!BeginPreview("Remove Background")) return false;
        try
        {
            Preview(_ => (Pixels.Clone(cutout), 0, 0));
            CommitPreview();
            return true;
        }
        catch { CancelPreview(); throw; }
    }

    internal static SKBitmap ApplyForegroundAlpha(SKBitmap source, SKBitmap alpha)
    {
        var cutout = Pixels.Clone(source);
        using (var canvas = new SKCanvas(cutout))
        using (var paint = new SKPaint { BlendMode = SKBlendMode.DstIn })
            canvas.DrawBitmap(alpha, 0, 0, paint);
        Pixels.Invalidate(cutout);
        return cutout;
    }

    public async Task<bool?> SelectLocalObjectAsync(SKPointI? point, SKRectI? box, ObjectSelectionProfile profile,
        SelectionMode mode, CancellationToken cancellation = default, IProgress<string>? progress = null, Func<bool>? canApply = null,
        bool allowTransaction = false)
    {
        var bounds = document.Bounds;
        if (point is { } hit && !bounds.Contains(hit.X, hit.Y)) return null;
        if (box is { } rect) box = SKRectI.Intersect(bounds, rect);
        if (point == null && (box == null || box.Value.IsEmpty)) return null;
        var revision = Revision;
        var historyId = History.CurrentId;
        var layer = document.ActiveLayerId;
        var sampleAll = SampleAllLayers;
        var offset = ObjectEdgeOffset;
        using var snapshot = MaskRefinement.Source(document.Clone(), sampleAll);
        using var result = await Task.Run(() => BuildLocalSelection(snapshot, point, box, profile, progress, cancellation), cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (revision != Revision || historyId != History.CurrentId || document.ActiveLayerId != layer ||
            SampleAllLayers != sampleAll || IsInteracting && !(allowTransaction && IsInTransaction) || canApply?.Invoke() == false) return null;
        if (result == null || SelectionMask.IsEmpty(result)) return false;
        using var adjusted = offset > 0 ? SelectionMask.Contract(result, offset) :
            offset < 0 ? SelectionMask.Expand(result, -offset) : null;
        if (offset != 0 && (adjusted == null || SelectionMask.IsEmpty(adjusted))) return false;
        SelectForeground(Pixels.Clone(adjusted ?? result), mode, "Object Selection");
        return true;
    }

    private static SKBitmap? BuildLocalSelection(SKBitmap source, SKPointI? point, SKRectI? box,
        ObjectSelectionProfile profile, IProgress<string>? progress, CancellationToken cancellation)
    {
        var bounds = source.Info.Rect;
        var area = PromptSegmentation.SearchArea(bounds, box);
        while (true)
        {
            using var cropped = area == bounds ? null : Pixels.Subset(source, area);
            var image = cropped ?? source;
            SKPointI? localPoint = point is { } p ? new(p.X - area.Left, p.Y - area.Top) : null;
            SKRectI? localBox = box;
            if (localBox is { } shifted) { shifted.Offset(-area.Left, -area.Top); localBox = shifted; }
            using var graphics = profile == ObjectSelectionProfile.FineDetailsAndText
                ? localPoint is { } seed ? GraphicSelection.AtPoint(image, seed, cancellation)
                    : localBox is { } frame ? GraphicSelection.FromBox(image, frame, cancellation) : null
                : null;
            using var letters = profile == ObjectSelectionProfile.FineDetailsAndText && localPoint == null && localBox is { } letteringBox && box != bounds
                ? DisplayLettering.Repair(image, letteringBox, graphics, cancellation) : null;
            if (letters != null) return PromptSegmentation.Place(letters, area, bounds);

            progress?.Report("Selecting with MagicTouch…");
            using var picked = LocalSelectionRuntime.Segment(image, localPoint, localBox, cancellation);
            if (area != bounds && PromptSegmentation.TouchesCrop(SelectionMask.Bounds(picked), area, bounds))
            {
                area = bounds;
                continue;
            }
            using var connected = localPoint is { } click ? ObjectSelection.FromMatte(picked, click.X, click.Y, 0) : null;
            using var bounded = localBox is { } gesture && gesture != image.Info.Rect
                ? LocalSelectionGeometry.ConstrainBox(image, picked, gesture, cancellation) : null;
            using var caption = profile == ObjectSelectionProfile.FineDetailsAndText && localBox is { } captionBox && box != bounds
                ? CaptionSelection.Recover(image, picked, captionBox, cancellation) : null;
            if (caption != null) return PromptSegmentation.Place(caption, area, bounds);
            if (profile == ObjectSelectionProfile.FineDetailsAndText && localPoint is { } detailPoint)
            {
                using var repeated = RepeatedDetailSelection.AtPoint(image, detailPoint, cancellation);
                if (graphics != null || repeated != null) return PromptSegmentation.Place(graphics ?? repeated!, area, bounds);
            }
            var prior = connected ?? bounded ?? picked;
            if (SelectionMask.Bounds(prior, 128).IsEmpty)
                return graphics != null ? PromptSegmentation.Place(graphics, area, bounds) : null;
            if (!LocalSelectionRuntime.CanMatte)
                return PromptSegmentation.Place(prior, area, bounds);

            progress?.Report("Refining object edges…");
            var radius = profile == ObjectSelectionProfile.HairAndFur ? 18 : profile == ObjectSelectionProfile.Normal ? 5 : 2;
            using var matte = TrimapMatting.Refine(image, prior, radius, cancellation: cancellation,
                fineDetail: profile == ObjectSelectionProfile.HairAndFur);
            var output = profile == ObjectSelectionProfile.HairAndFur || LocalSelectionGeometry.Agrees(prior, matte, cancellation)
                ? matte : prior;
            return PromptSegmentation.Place(output, area, bounds);
        }
    }

    public async Task<bool?> RefineSelectionOpeningsAsync(CancellationToken cancellation = default, Func<bool>? canApply = null)
    {
        if (Selection is not { } selection || SelectionMask.Bounds(selection, 128).IsEmpty) return false;
        var revision = Revision;
        var historyId = History.CurrentId;
        var layer = document.ActiveLayerId;
        var sampleAll = SampleAllLayers;
        var foreground = HasForegroundSelection;
        using var image = MaskRefinement.Source(document.Clone(), sampleAll);
        using var result = await Task.Run(() => LocalSelectionGeometry.RefineOpenings(image, selection, cancellation), cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (Revision != revision || History.CurrentId != historyId || document.ActiveLayerId != layer ||
            SampleAllLayers != sampleAll || IsInteracting || canApply?.Invoke() == false) return null;
        if (result == null) return false;
        if (foreground) SelectForeground(Pixels.Clone(result), SelectionMode.Replace, "Refine openings");
        else Select(Pixels.Clone(result), SelectionMode.Replace, "Refine openings");
        return true;
    }
}
