using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    /// <summary>One immutable raster draw shared by every band of a changing zoom.</summary>
    private sealed record ZoomDraw(SKImage Image, SKMatrix Placement, SKRect Bounds, SKPaint Paint, SKPaint? OverClear) : IDisposable
    {
        public void Dispose()
        {
            Paint.Dispose();
            OverClear?.Dispose();
        }
    }

    private static unsafe bool TryRenderZoomRaster(Document document, IReadOnlyList<Layer> layers, SKBitmap target,
        SKRectI area, RenderView view, RenderOptions? options, int bands, int bandHeight)
    {
        if (options is { BypassCompositionCache: true } or { Overrides: not null } or { EffectPatch: not null } or { WarpPreview: not null }
            || options?.PreparedEffects?.Count > 0 || target.ColorType != SKColorType.Rgba8888 ||
            target.AlphaType != SKAlphaType.Premul) return false;
        var depth = document.WorkingDepth;
        var colorType = depth == ColorDepth.Eight ? SKColorType.Rgba8888 : SKColorType.RgbaF32;
        var direct = depth == ColorDepth.Eight && RgbProfile.SameSpace(target.ColorSpace, document.Profile.Space);
        var targetInfo = target.Info;
        var targetPixels = target.GetPixels();
        var targetStride = target.RowBytes;
        var cancellation = options?.Cancellation ?? default;
        List<ZoomDraw> draws = new(layers.Count);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);
        var visible = Tile.SamplingBounds(area, view);
        try
        {
            foreach (var layer in layers)
            {
                if (!layer.Visible || layer.Opacity <= 0) continue;
                if (layer is not { Kind: LayerKind.Raster, Clipped: false, Blend: BlendMode.Normal, FillOpacity: 1,
                        Effects: null, Mask: null, VectorMask: null, LayoutFrame: null, HasWarp: false,
                        HasSmartFilterMask: false, SmartObject: null, FilterSource: null } || !layer.BlendIf.IsIdentity ||
                    layer.Pixels is not { } pixels || pixels.ColorType != colorType || Pixels.IsLive(pixels) ||
                    ReferenceEquals(pixels, target) || !layer.Transform.IsPureTranslation(pixels.Width, pixels.Height) ||
                    !TryRasterBounds(layer, out var bounds)) return false;
                if (!visible.IntersectsWith(bounds)) continue;
                SKImage image;
                if (options?.PreparedLevels?.TryGetValue(pixels, out var ready) == true)
                {
                    if (ready.Level != 0) return false;
                    image = ready.Image;
                }
                else image = Pixels.ImageOf(pixels);
                var paint = new SKPaint { Color = SKColors.White.WithAlpha(ToByte(layer.Opacity)), IsAntialias = true };
                SKPaint? overClear = null;
                if (depth == ColorDepth.Sixteen)
                {
                    paint.ColorF = new(1, 1, 1, (float)Math.Clamp(layer.Opacity, 0, 1));
                    overClear = paint.Clone();
                    overClear.BlendMode = SKBlendMode.Src;
                }
                draws.Add(new(image, layer.Matrix, bounds, paint, overClear));
            }
            if (draws.Count == 0) return false;
            if (bands == 1) DrawBand(0);
            else Parallel.For(0, bands, new ParallelOptions { CancellationToken = cancellation }, DrawBand);
            cancellation.ThrowIfCancellationRequested();
            Pixels.Invalidate(target);
            return true;
        }
        finally
        {
            foreach (var draw in draws) draw.Dispose();
            GC.KeepAlive(target);
        }

        void DrawBand(int index)
        {
            cancellation.ThrowIfCancellationRequested();
            var top = area.Top + index * bandHeight;
            var part = new SKRectI(area.Left, top, area.Right, Math.Min(top + bandHeight, area.Bottom));
            if (part.IsEmpty) return;
            if (direct)
            {
                using var destination = new SKBitmap();
                var address = targetPixels + (nint)((long)top * targetStride + part.Left * 4L);
                if (destination.InstallPixels(targetInfo.WithSize(part.Width, part.Height), address, targetStride))
                {
                    using var canvas = new SKCanvas(destination);
                    canvas.Clear(SKColors.Transparent);
                    Tile.PlaceDocument(canvas, part, view);
                    Draw(canvas, Tile.SamplingBounds(part, view));
                    canvas.Flush();
                    return;
                }
            }
            using var tile = new Tile(part, view, depth: depth, profile: document.Profile);
            Draw(tile.Canvas, tile.DocumentBounds);
            tile.Canvas.Flush();
            CopyRows(tile.Bitmap, SKPointI.Empty, target, part, inspectOpacity: true);
        }

        void Draw(SKCanvas canvas, SKRect sample)
        {
            var empty = true;
            foreach (var draw in draws)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!sample.IntersectsWith(draw.Bounds)) continue;
                var paint = empty ? draw.OverClear ?? draw.Paint : draw.Paint;
                empty = false;
                var placement = draw.Placement;
                if (placement == SKMatrix.Identity) canvas.DrawImage(draw.Image, 0, 0, sampling, paint);
                else
                {
                    canvas.Save();
                    canvas.Concat(in placement);
                    canvas.DrawImage(draw.Image, 0, 0, sampling, paint);
                    canvas.Restore();
                }
            }
        }
    }
}
