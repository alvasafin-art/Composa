using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public sealed partial class FilterDraft
    {
        private PreparedExact? exact;

        private sealed class PreparedExact(FilterSettings settings, CameraRawPreview preview,
            FilterDraftFrame frame, SKBitmap? target, Action release)
        {
            private bool shared;
            public FilterDraftFrame Frame { get; } = frame;
            public SKBitmap? Target { get; } = target;
            public bool Matches(FilterSettings value, CameraRawPreview mode) => settings == value && preview == mode;
            // A canvas worker can keep any published generation alive past the end of the dialog.
            public void Share() => shared = true;
            public void Release() { if (!shared) release(); }
        }

        public bool HasExact(FilterSettings settings, CameraRawPreview mode = default) => IsCurrent && exact?.Matches(settings, mode) == true;

        public bool IsShowingExact(FilterSettings settings, CameraRawPreview mode) =>
            HasExact(settings, mode) && published is { Exact: not null, IsCurrent: true };

        public void InvalidateExactFrame() => published?.Exact?.Invalidate();

        /// <summary>Prepares native pixels independently of viewport sampling. Only a still-current request may publish.</summary>
        public async Task<bool> RenderExactAsync(FilterSettings settings, CameraRawPreview mode, Func<bool> current,
            CancellationToken cancellation, Action? beforePublish = null, bool publish = true)
        {
            if (!IsCurrent || !current() || cancellation.IsCancellationRequested) return false;
            if (exact?.Matches(settings, mode) != true)
            {
                var adjusted = stack == null ? owner.FilterForPreview(settings) : settings;
                var snapshot = stack == null ? null : canvas.Clone();
                var result = await Task.Run(() => PrepareExact(settings, adjusted, mode, snapshot, cancellation, background: publish), cancellation);
                if (!IsCurrent || !current() || cancellation.IsCancellationRequested)
                {
                    result.Release();
                    return false;
                }
                exact?.Release();
                exact = result;
            }
            if (publish)
            {
                beforePublish?.Invoke();
                InvalidateExactFrame();
                exact.Share();
                published = exact.Frame with { Exact = new ExactFrameLifetime() };
                Publish(published);
            }
            return true;
        }

        public bool TryApplyExact(FilterSettings settings)
        {
            if (!IsCurrent || exact is not { } result || !result.Matches(settings, default)) return false;
            var before = baseDamage;
            result.Share();
            InvalidateExactFrame();
            if (stack != null)
            {
                CopySmartFilterCandidate(layer, result.Frame.Layer!);
                owner.InvalidateAll();
                owner.LayersChanged?.Invoke();
            }
            else
            {
                owner.StoreTarget(layer, result.Target!);
                layer.Transform = result.Frame.Layer?.Transform ?? basis.Transform;
                owner.Invalidate(Geometry.Union(before, PaddedBounds(layer, damageMargin)));
            }
            return true;
        }

        private PreparedExact PrepareExact(FilterSettings settings, FilterSettings adjusted, CameraRawPreview mode,
            Document? snapshot, CancellationToken cancellation, bool background)
        {
            using var work = FilterExecution.Begin(cancellation, background);
            cancellation.ThrowIfCancellationRequested();
            if (stack != null)
            {
                var candidate = snapshot!.Find(layer.Id)!;
                var filters = stack.WithEdited(settings);
                if (filters.Length > 64) throw new InvalidOperationException("This layer already has 64 smart filters.");
                candidate.FilterSource ??= candidate.Pixels;
                candidate.SmartFilters = filters.Select(filter => filter.Normalized()).ToArray();
                owner.RenderSmartFilters(candidate, snapshot, mode == default ? null : stack.EditedId, mode, cancellation);
                return new(settings, mode, new(candidate, null, null, default), null,
                    () => DiscardSmartFilterCandidate(candidate, basis.Pixels!, source, basis.Mask));
            }

            if (mode == default && settings.IsIdentity)
            {
                var identity = alpha == null ? new FilterDraftFrame(basis, null, null, default) : new(null, alpha, source, toDocument);
                return new(settings, mode, identity, source, static () => { });
            }

            using var selection = selectionImage == null ? null :
                new FilterPreviewGrid(SKRectI.Create(selectionImage.Width, selectionImage.Height), selectionImage.Width, selectionImage.Height)
                    .SampleMask(selectionImage);
            using var channel = !mask && Pixels.IsSingleChannel(components) ? Pixels.ExtractChannel(source, components) : null;
            var (filtered, growX, growY) = FilterPixels(channel ?? source, adjusted, mode, cancellation: cancellation);
            var prepared = PreparePreviewPixels(source, filtered, growX, growY, canGrow, selection, cancellation);
            var pixels = prepared.Pixels;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (!mask && components != RgbChannels.All) Pixels.ConstrainChannels(pixels, source, components);
                if (lockedAlpha)
                {
                    var constrained = Pixels.WithAlphaOf(pixels, source);
                    pixels.Dispose();
                    pixels = constrained;
                }
                if (alpha != null)
                    return new(settings, mode, new(null, alpha, pixels, toDocument), pixels, pixels.Dispose);

                var proxy = basis.Clone();
                if (smartMask) proxy.SmartFilterMask = pixels;
                else if (mask) proxy.Mask = pixels;
                else proxy.Pixels = pixels;
                proxy.Transform = FilterResultTransform(basis.Transform, pixels, prepared.GrowX, prepared.GrowY);
                return new(settings, mode, new(proxy, null, null, default), pixels, pixels.Dispose);
            }
            catch { pixels.Dispose(); throw; }
        }
    }
}
