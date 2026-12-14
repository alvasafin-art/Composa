using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class LayersPanel
{
    private sealed class WarpThumbnailState(Layer snapshot, RgbProfile profile)
    {
        internal readonly Layer Snapshot = snapshot;
        internal readonly RgbProfile Profile = profile;
        private readonly object pixels = Generation(snapshot.Pixels!)!;
        private readonly object? source = Generation(snapshot.FilterSource), mask = Generation(snapshot.Mask), filterMask = Generation(snapshot.SmartFilterMask);
        private static object? Generation(SKBitmap? bitmap) => bitmap == null ? null : Thumbnails.GetValue(bitmap, static _ => new());
        internal bool Matches(Layer layer, RgbProfile display)
        {
            var a = Snapshot;
            return Profile.Equals(display) && ReferenceEquals(pixels, Generation(layer.Pixels)) && ReferenceEquals(source, Generation(layer.FilterSource)) &&
                ReferenceEquals(mask, Generation(layer.Mask)) && ReferenceEquals(filterMask, Generation(layer.SmartFilterMask)) &&
                Equals(a.Warp, layer.Warp) && Equals(a.Transform, layer.Transform) && a.FilterPaddingX == layer.FilterPaddingX && a.FilterPaddingY == layer.FilterPaddingY &&
                a.MaskEnabled == layer.MaskEnabled && a.MaskLinked == layer.MaskLinked && a.MaskFollowsWarp == layer.MaskFollowsWarp &&
                Equals(a.MaskTransform, layer.MaskTransform) && a.MaskDensity == layer.MaskDensity && a.MaskFeather == layer.MaskFeather && a.MaskDefault == layer.MaskDefault &&
                Equals(a.VectorMask, layer.VectorMask) && a.VectorMaskEnabled == layer.VectorMaskEnabled && a.VectorMaskFollowsWarp == layer.VectorMaskFollowsWarp &&
                a.SmartFilters.SequenceEqual(layer.SmartFilters) && a.SmartFilterMaskEnabled == layer.SmartFilterMaskEnabled &&
                a.SmartFilterMaskDefault == layer.SmartFilterMaskDefault && a.SmartFilterMaskX == layer.SmartFilterMaskX && a.SmartFilterMaskY == layer.SmartFilterMaskY &&
                a.SmartFilterMaskMatrix == layer.SmartFilterMaskMatrix;
        }
    }
    private sealed class WarpThumbnailEntry
    {
        internal WarpThumbnailState? Wanted, Ready;
        internal Bitmap? Image;
        internal bool Queued;
    }
    private readonly ConditionalWeakTable<Layer, WarpThumbnailEntry> warpThumbnails = new();
    private readonly Queue<WeakReference<Layer>> warpThumbnailRequests = new();
    private bool warpThumbnailWorker;
    internal bool WarpThumbnailsPending => warpThumbnailWorker || warpThumbnailRequests.Count != 0;

    private Bitmap? WarpThumbnail(Layer layer, RowHost host)
    {
        if (session?.IsInteracting == true) { _ = RefreshAfterEdit(); return host.Shown?.Pixels; }
        var entry = warpThumbnails.GetValue(layer, static _ => new());
        if (entry.Ready?.Matches(layer, displayProfile) == true) return entry.Image;
        var snapshot = layer.Clone(); snapshot.SmartFilters = layer.SmartFilters.ToArray();
        entry.Wanted = new(snapshot, displayProfile);
        if (!entry.Queued) { entry.Queued = true; warpThumbnailRequests.Enqueue(new(layer)); }
        if (!warpThumbnailWorker) _ = PrepareWarpThumbnails();
        return entry.Image ?? host.Shown?.Pixels;
    }

    private async Task PrepareWarpThumbnails()
    {
        warpThumbnailWorker = true;
        try
        {
            while (warpThumbnailRequests.TryDequeue(out var request))
            {
                if (!request.TryGetTarget(out var layer) || !warpThumbnails.TryGetValue(layer, out var entry) || entry.Wanted is not { } wanted) continue;
                entry.Queued = false;
                // Only the immutable snapshot crosses the await. Queue keys do not
                // keep closed documents or original layers alive.
                layer = null;
                Bitmap image;
                try { image = await Task.Run(() => BuildWarpThumbnail(wanted)); }
                catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); continue; }
                if (!request.TryGetTarget(out var current) || session?.Document.Find(current.Id) != current ||
                    !warpThumbnails.TryGetValue(current, out var live) || !ReferenceEquals(live, entry) || !wanted.Matches(current, displayProfile))
                { image.Dispose(); continue; }
                entry.Ready = wanted; entry.Image = image;
                foreach (var row in entries.OfType<Entry>())
                    if (ReferenceEquals(row.Layer, current) && row.Host is { } host) RefreshHost(row, host);
                current = null;
            }
        }
        finally { warpThumbnailWorker = false; }
    }

    private static Bitmap BuildWarpThumbnail(WarpThumbnailState state)
    {
        var layer = state.Snapshot;
        var appearance = layer.WarpAppearance(Math.Min(1, 68d / Math.Max(layer.Pixels!.Width, layer.Pixels.Height)));
        if (!appearance.HasSmartFilterMask) return BuildThumbnail(appearance.Pixels!, state.Profile);
        using var small = appearance.RenderFilterPreview(68);
        return Ui.ToAvaloniaBitmap(small, 68, state.Profile);
    }
}
