using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    // A full cold view can cost more in transfers than the actual drawing. Keep the
    // working-color result immediately below the active layer and transfer it once.
    // Several views may share its CPU copy, including a reopened tab or an undo.
    private const long GpuBackdropLimit = 32 * 1024 * 1024;
    private const int GpuBackdropCount = 4;
    private static readonly Lock gpuBackdropGate = new();
    private static readonly List<GpuBackdrop> gpuBackdrops = [];
    private static long gpuBackdropBytes, nextGpuPlane;

    private sealed record GpuPlaneIdentity(long Id);
    private static readonly ConditionalWeakTable<SKImage, GpuPlaneIdentity> GpuPlaneIdentities = new();

    private readonly record struct GpuBackdropLayer(long Pixels, long Mask, LayerTransform Transform,
        double Opacity, double Fill, BlendMode Blend);

    private readonly record struct GpuBackdropGrid(SKSizeI Size, RenderView View, ColorDepth Depth, RgbProfile Profile, int BandHeight);
    private readonly record struct SampledTop(long Source, LayerTransform Transform, SKBitmap Pixels);

    private sealed record GpuBackdrop(GpuBackdropGrid Grid, GpuBackdropLayer[] Layers, SKBitmap Pixels, long Charge)
    {
        internal SampledTop? Sample;
    }

    private static long GpuGeneration(SKBitmap? bitmap) => bitmap == null ? 0 :
        GpuPlaneIdentities.GetValue(Pixels.ImageOf(bitmap), static _ => new(Interlocked.Increment(ref nextGpuPlane))).Id;

    internal static void ReleaseGpuBackdrops()
    {
        lock (gpuBackdropGate)
        {
            gpuBackdrops.Clear();
            gpuBackdropBytes = 0;
        }
    }

    private static bool TryRenderGpuBackdrop(Document document, SKBitmap target, SKRectI area, RenderView view,
        RenderOptions? options, SKRectI? viewport, bool parallelizeLayerStrips)
    {
        if (!GpuAcceleration.EditorEnabled || document.CameraCpuSurface || document.SceneCamera != null ||
            options is { Overrides: not null } or { PreparedLevels: not null } or { PreparedEffects: not null } or
                { EffectPatch: not null } or { WarpPreview: not null } or { BypassCompositionCache: true } ||
            area.Left != 0 || area.Top != 0 || viewport.HasValue && viewport.Value != area ||
            document.Layers.Count < 3 || !float.IsFinite(view.Scale) || view.Scale <= 0) return false;

        var pageOffset = view.OutputOffset ?? new SKPoint(-view.Origin.X * view.Scale, -view.Origin.Y * view.Scale);
        if (!float.IsFinite(pageOffset.X) || !float.IsFinite(pageOffset.Y) ||
            Math.Abs(pageOffset.X) >= 1_000_000 || Math.Abs(pageOffset.Y) >= 1_000_000) return false;
        var depth = document.WorkingDepth;
        if (depth == ColorDepth.Eight && document.Layers.Count < 8) return false;
        var info = Pixels.ColorInfo(area.Width, area.Height, depth, document.Profile.Space);
        var bytes = (long)area.Width * area.Height * info.BytesPerPixel;
        if (bytes * 2 > GpuBackdropLimit || bytes < 1024 * 1024 || target.AlphaType != SKAlphaType.Premul) return false;
        var exactFormat = target.ColorType == info.ColorType && RgbProfile.SameSpace(target.ColorSpace, document.Profile.Space);

        var nodes = document.Layers;
        var top = nodes[^1];
        if (document.ActiveLayerId != top.Id || !IsOrdinary(top, out var pixels, out var topMask) || !top.Visible ||
            top.Blend != BlendMode.Normal || top.Opacity != 1 || top.FillOpacity != 1 || topMask != null ||
            pixels.ColorType != info.ColorType || pixels.AlphaType != SKAlphaType.Premul ||
            !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space)) return false;
        var matrix = top.Matrix;
        if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY) ||
            Math.Abs(matrix.TransX) >= 1_000_000 || Math.Abs(matrix.TransY) >= 1_000_000) return false;
        var sampled = view.Scale != 1 || !Whole(pageOffset.X) || !Whole(pageOffset.Y) ||
            !Whole(matrix.TransX) || !Whole(matrix.TransY);
        if (sampled)
        {
            if (depth != ColorDepth.Sixteen || Pixels.IsLive(pixels)) return false;
            // An antialiased outer edge can apply its coverage after blending. Keep
            // these pixels on Skia. Interior RGBAF32 samples can be composited as-is.
            var x = matrix.TransX * view.Scale + pageOffset.X;
            var y = matrix.TransY * view.Scale + pageOffset.Y;
            var right = x + pixels.Width * view.Scale;
            var bottom = y + pixels.Height * view.Scale;
            if (!float.IsFinite(right) || !float.IsFinite(bottom) || x > -1 || y > -1 ||
                right < area.Right + 1 || bottom < area.Bottom + 1) return false;
        }

        var stamps = new GpuBackdropLayer[nodes.Count - 1];
        long uncompositedBytes = 0;
        for (var i = 0; i < stamps.Length; i++)
        {
            var layer = nodes[i];
            if (layer.Clipped) return false;
            if (!layer.Visible || layer.Opacity <= 0) continue;
            if (!IsOrdinary(layer, out var source, out var mask) || Pixels.IsLive(source) || mask != null && Pixels.IsLive(mask))
                return false;
            stamps[i] = new(GpuGeneration(source), GpuGeneration(mask), layer.Transform, layer.Opacity, layer.FillOpacity, layer.Blend);
            if (Geometry.Intersect(area, Geometry.RoundOut(layer.Bounds)).IsEmpty && pageOffset == SKPoint.Empty) continue;
            uncompositedBytes += Math.Min(bytes, (long)source.Width * source.Height * source.BytesPerPixel);
        }
        var minimumCost = (sampled ? 2 : 16) * 1024 * 1024;
        if (uncompositedBytes <= minimumCost || !(sampled ? GpuAcceleration.CanCompositeSampledFloat : GpuAcceleration.CanCompositeGpu)) return false;

        var work = area.Width * (long)area.Height * (parallelizeLayerStrips ? Math.Clamp(nodes.Count, 1, 4) : 1);
        var bands = work < 300_000 ? 1 : Math.Clamp(area.Height / 48, 1, Environment.ProcessorCount);
        var bandHeight = (area.Height + bands - 1) / bands;
        var grid = new GpuBackdropGrid(new(area.Width, area.Height), view, depth, document.Profile, bandHeight);
        var cached = FindGpuBackdrop(grid, stamps);
        var cancellation = options?.Cancellation ?? default;
        if (cached != null)
        {
            GpuCompositeLayer overlay;
            if (sampled)
            {
                var sampledTop = FindSample(cached, pixels, top.Transform) ?? SampleTop();
                overlay = new(sampledTop, area, SKPointI.Empty);
            }
            else
            {
                var x = (int)matrix.TransX + (int)pageOffset.X;
                var y = (int)matrix.TransY + (int)pageOffset.Y;
                var visible = Geometry.Intersect(area, SKRectI.Create(x, y, pixels.Width, pixels.Height));
                if (visible.IsEmpty)
                {
                    CopyRows(cached.Pixels, SKPointI.Empty, target, area);
                    Pixels.ClampColor(target, area);
                    Pixels.Invalidate(target);
                    return true;
                }
                var source = visible;
                source.Offset(-x, -y);
                overlay = new(pixels, source, new(visible.Left, visible.Top));
            }

            GpuCompositeLayer[] operations = [new(cached.Pixels, area, SKPointI.Empty), overlay];
            using var scratch = exactFormat ? null : Pixels.NewWorkingColor(area.Width, area.Height, depth, document.Profile);
            // A committed top can be uploaded out of band. Until both planes are
            // resident, one exact Skia draw over the cached background is cheaper
            // than making the viewport wait for a transfer. Live pixels must upload
            // while their caller owns them.
            if (GpuAcceleration.TryComposite(scratch ?? target, area, operations, false, false, false, area,
                preferCpuWhenCold: depth == ColorDepth.Eight && !Pixels.IsLive(pixels)))
            {
                if (scratch != null) CopyRows(scratch, SKPointI.Empty, target, area);
                Pixels.ClampColor(target, area);
                Pixels.Invalidate(target);
                return true;
            }

            RenderCpu(document, target, area, area, view, options, 0, [top], cached.Pixels, gpuBandHeight: bandHeight);
            return true;
        }

#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var backdrop = Pixels.NewWorkingColor(area.Width, area.Height, depth, document.Profile);
        try
        {
            if (sampled || !TrySeedIntegralBackdrop(document, target, backdrop, area, pageOffset, bandHeight, cancellation))
                RenderCpu(document, target, area, area, view, options, 0, parallelizeLayerStrips: parallelizeLayerStrips, captureGpuBackdrop: backdrop);
            RememberGpuBackdrop(new(grid, stamps, backdrop, depth == ColorDepth.Sixteen ? bytes * 2 : bytes));
            if (depth == ColorDepth.Eight && !Pixels.IsLive(pixels))
            {
                var x = (int)matrix.TransX + (int)pageOffset.X;
                var y = (int)matrix.TransY + (int)pageOffset.Y;
                var visible = SKRectI.Intersect(area, SKRectI.Create(x, y, pixels.Width, pixels.Height));
                if (!visible.IsEmpty)
                {
                    var source = visible;
                    source.Offset(-x, -y);
                    GpuAcceleration.PrepareCompositeInputs([
                        new(backdrop, area, SKPointI.Empty), new(pixels, source, new(visible.Left, visible.Top))
                    ]);
                }
            }
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("GPU backdrop cold Skia composition", started);
#endif
            return true;
        }
        catch { backdrop.Dispose(); throw; }

        SKBitmap SampleTop()
        {
            var sampledTop = Pixels.NewWorkingColor(area.Width, area.Height, depth, document.Profile);
            try
            {
                if (bands > 1) PrepareViewportLevels([top], view, area, options);
                ForEachBand((part, tile) =>
                {
                    RenderNodes(nodes, tile, options, nodes.Count - 1);
                    tile.Canvas.Flush();
                    CopyRows(tile.Bitmap, SKPointI.Empty, sampledTop, part);
                });
                var source = GpuGeneration(pixels);
                lock (gpuBackdropGate) cached!.Sample = new(source, top.Transform, sampledTop);
                return sampledTop;
            }
            catch { sampledTop.Dispose(); throw; }
        }

        void ForEachBand(Action<SKRectI, Tile> draw)
        {
            if (bands == 1) DrawBand(0);
            else Parallel.For(0, bands, new ParallelOptions { CancellationToken = cancellation }, DrawBand);
            cancellation.ThrowIfCancellationRequested();

            void DrawBand(int band)
            {
                var part = new SKRectI(area.Left, band * bandHeight, area.Right, Math.Min(area.Bottom, (band + 1) * bandHeight));
                if (part.IsEmpty) return;
                using var tile = new Tile(part, view, depth: depth, profile: document.Profile);
                draw(part, tile);
            }
        }
    }

    private static SKBitmap? FindSample(GpuBackdrop backdrop, SKBitmap pixels, LayerTransform transform)
    {
        var source = GpuGeneration(pixels);
        lock (gpuBackdropGate)
            return backdrop.Sample is { } sample && sample.Source == source && sample.Transform == transform ? sample.Pixels : null;
    }

    private static bool IsOrdinary(Layer layer, out SKBitmap pixels, out SKBitmap? mask)
    {
        pixels = layer.Pixels!;
        mask = null;
        return pixels != null && layer.Kind == LayerKind.Raster && !layer.Clipped && layer.BlendIf.IsIdentity &&
            !layer.HasWarp && !layer.HasSmartFilterMask && layer.LayoutFrame == null && layer.Transform.Distort == null &&
            layer.Effects?.Visible() is not { IsEmpty: false } && layer.SmartObject?.CanDrawVectors != true &&
            !layer.Blend.IsCustom() && TryDirectMask(layer, pixels, out mask, allowLive: true);
    }

    private static GpuBackdrop? FindGpuBackdrop(GpuBackdropGrid grid, GpuBackdropLayer[] layers)
    {
        lock (gpuBackdropGate)
        {
            for (var i = gpuBackdrops.Count - 1; i >= 0; i--)
            {
                var entry = gpuBackdrops[i];
                if (entry.Grid != grid || !entry.Layers.AsSpan().SequenceEqual(layers)) continue;
                gpuBackdrops.RemoveAt(i);
                gpuBackdrops.Add(entry);
                return entry;
            }
            return null;
        }
    }

    private static void RememberGpuBackdrop(GpuBackdrop backdrop)
    {
        lock (gpuBackdropGate)
        {
            var bytes = backdrop.Charge;
            while (gpuBackdrops.Count >= GpuBackdropCount || gpuBackdropBytes + bytes > GpuBackdropLimit)
            {
                gpuBackdropBytes -= gpuBackdrops[0].Charge;
                gpuBackdrops.RemoveAt(0);
            }
            gpuBackdrops.Add(backdrop);
            gpuBackdropBytes += bytes;
        }
    }
}
