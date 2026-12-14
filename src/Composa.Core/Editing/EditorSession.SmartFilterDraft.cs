using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    private sealed class SmartFilterDraftStack(Layer layer, SmartFilter[] original, Guid id, bool coversCanvas, bool lockAlpha)
    {
        private readonly SmartFilter? edited = original.FirstOrDefault(filter => filter.Id == id);
        private readonly SmartFilter[] before = original.TakeWhile(filter => filter.Id != id).ToArray();
        private readonly SmartFilter[] after = original.SkipWhile(filter => filter.Id != id).Skip(1).ToArray();
        private SKBitmap? prefix, previewSource, alphaGrid;
        private SKPointI prefixPadding;

        public Guid EditedId => id;
        private SmartFilter Edited(FilterSettings settings) => (edited ?? new SmartFilter(id, settings)) with { Settings = settings };
        public SmartFilter[] WithEdited(FilterSettings settings) => [.. before, Edited(settings), .. after];

        public void Reset()
        {
            prefix?.Dispose();
            prefix = null;
            alphaGrid?.Dispose();
            alphaGrid = null;
            // Published render layers may still refer to this immutable source.
            previewSource = null;
            prefixPadding = default;
        }

        public Layer Render(SKBitmap sample, FilterPreviewGrid grid, SKMatrix toDocument, FilterSettings settings,
            CameraRawPreview preview, CameraRawPixels.DraftCache cameraRaw, CancellationToken cancellation)
        {
            previewSource ??= Pixels.Clone(sample);
            if (prefix == null)
            {
                using var result = new DraftStackResult(sample, default);
                foreach (var filter in before) Run(result, filter);
                prefixPadding = result.Padding;
                prefix = result.TakeOwned();
            }
            using var draft = new DraftStackResult(prefix, prefixPadding);
            var current = Edited(settings);
            Run(draft, current, preview);
            if (preview == default)
                foreach (var filter in after) Run(draft, filter);

            void Run(DraftStackResult state, SmartFilter filter, CameraRawPreview mode = default)
            {
                cancellation.ThrowIfCancellationRequested();
                if (mode == default && (!filter.Enabled || filter.Settings.IsIdentity)) return;
                var scaled = grid.ScaleSettings(filter.Settings);
                var (next, growX, growY) = FilterPixels(state.Pixels,
                    scaled with { ClampEdges = coversCanvas || scaled.ClampEdges }, mode,
                    filter.Id == id ? cameraRaw : null, cancellation);
                try
                {
                    if (mode == default) FilterBlending.Apply(state.Pixels, next, growX, growY, filter.Opacity, filter.Blend);
                    cancellation.ThrowIfCancellationRequested();
                }
                catch { next.Dispose(); throw; }
                state.Replace(next, new(state.Padding.X + growX, state.Padding.Y + growY));
            }

            if (lockAlpha)
            {
                var originalPixels = layer.Pixels!;
                int width = Math.Max(1, (int)Math.Round(originalPixels.Width * grid.Scale));
                int height = Math.Max(1, (int)Math.Round(originalPixels.Height * grid.Scale));
                alphaGrid ??= new FilterPreviewGrid(originalPixels.Info.Rect, width, height).Sample(originalPixels);
                var oldPadding = new SKPointI((int)Math.Round(layer.FilterPaddingX * grid.Scale),
                    (int)Math.Round(layer.FilterPaddingY * grid.Scale));
                using var aligned = AlignDraft(alphaGrid, draft.Pixels, oldPadding.X - draft.Padding.X, oldPadding.Y - draft.Padding.Y);
                draft.Replace(Pixels.WithAlphaOf(aligned, alphaGrid), oldPadding);
            }

            cancellation.ThrowIfCancellationRequested();
            var proxy = layer.Clone();
            var matrix = grid.ToSource(draft.Padding.X, draft.Padding.Y).PostConcat(toDocument);
            proxy.Pixels = draft.Pixels;
            proxy.Transform = LayerTransform.FromMatrix(matrix, draft.Pixels.Width, draft.Pixels.Height);
            proxy.FilterSource = previewSource;
            proxy.SmartFilters = WithEdited(settings);
            proxy.FilterPaddingX = draft.Padding.X;
            proxy.FilterPaddingY = draft.Padding.Y;
            if (proxy.Mask != null) proxy.PlaceMask(layer.MaskMatrix);
            if (proxy.SmartFilterMask != null)
                proxy.SmartFilterMaskPlacement = layer.SmartFilterMaskMatrix.PostConcat(matrix.Invert());
            if (layer.Effects is { } effects) proxy.Effects = Layer.ScaleWarpEffects(effects, grid.Scale);
            if (layer.VectorMask is { } vector)
            {
                var toPreview = layer.Matrix.PostConcat(matrix.Invert());
                SKPoint Map(double x, double y)
                {
                    var point = toPreview.MapPoint((float)(x * layer.Pixels!.Width), (float)(y * layer.Pixels.Height));
                    return new(point.X / draft.Pixels.Width, point.Y / draft.Pixels.Height);
                }
                proxy.VectorMask = vector with { Nodes = vector.Nodes.Select(node =>
                {
                    var at = Map(node.X, node.Y);
                    var before = Map(node.InX, node.InY);
                    var after = Map(node.OutX, node.OutY);
                    return new BezierNode(at.X, at.Y, before.X, before.Y, after.X, after.Y)
                    { StartsContour = node.StartsContour, StartsUnion = node.StartsUnion };
                }).ToArray() };
            }
            proxy.Pixels = draft.TakeOwned();
            return proxy;
        }
    }

    private sealed class DraftStackResult(SKBitmap pixels, SKPointI padding) : IDisposable
    {
        private SKBitmap? owned;
        public SKBitmap Pixels => owned ?? pixels;
        public SKPointI Padding { get; private set; } = padding;

        public void Replace(SKBitmap next, SKPointI padding)
        {
            owned?.Dispose();
            owned = next;
            Padding = padding;
        }

        public SKBitmap TakeOwned()
        {
            var result = owned ?? Rendering.Pixels.Clone(pixels);
            owned = null;
            return result;
        }

        public void Dispose() => owned?.Dispose();
    }
}
