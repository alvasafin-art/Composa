using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    internal static bool TryRenderGpu(Document document, SKBitmap target, SKRectI area, RenderView view, RenderOptions? options)
    {
        if (!GpuAcceleration.EditorEnabled || document.CameraCpuSurface || document.SceneCamera is { HasMotion: true } || options?.EffectPatch != null || !float.IsFinite(view.Scale) || view.Scale <= 0) return false;
        var depth = document.WorkingDepth;
        var colorType = depth == ColorDepth.Sixteen ? SKColorType.RgbaF32 : SKColorType.Rgba8888;
        var pixelBytes = depth == ColorDepth.Sixteen ? 16 : 4;
        var pixelCount = (long)area.Width * area.Height;
        if (pixelCount < (depth == ColorDepth.Sixteen ? 720_000 : 400_000)
            || pixelCount * pixelBytes > OpenClDevice.MaxCompositeBytes) return false;
        var layers = new List<GpuCompositeLayer>();
        var offset = view.OutputOffset ?? new SKPoint(-view.Origin.X * view.Scale, -view.Origin.Y * view.Scale);
        if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y)) return false;
#if CANVAS_PERFORMANCE
        var collecting = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var eligible = Collect(document.Layers) && layers.Count >= 2;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted(eligible ? "OpenCL scene capture" : "OpenCL scene fallback", collecting);
#endif
        if (!eligible) return false;
        // A small two-layer update is cheaper in Skia when the readback also needs a row copy.
        if (layers.Count == 2 && pixelCount < 1_000_000 && target.RowBytes != area.Width * target.BytesPerPixel) return false;
        if (!GpuAcceleration.CanCompositeGpu)
        {
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.StageCompleted("OpenCL device fallback", collecting);
#endif
            return false;
        }
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        if (target.ColorType == colorType && RgbProfile.SameSpace(target.ColorSpace, document.Profile.Space))
        {
            // If a driver fails during readback, the normal renderer overwrites the entire area.
            if (!GpuAcceleration.TryComposite(target, area, layers)) return false;
        }
        else
        {
            if (!GpuAcceleration.CompositeInputsReady(layers)) return false;
            using var scratch = Pixels.NewWorkingColor(area.Width, area.Height, depth, document.Profile);
            if (!GpuAcceleration.TryComposite(scratch, scratch.Info.Rect, layers)) return false;
            CopyRows(scratch, SKPointI.Empty, target, area);
        }
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("GPU canvas composite", started);
#endif
        return true;

        bool Collect(IReadOnlyList<Layer> nodes)
        {
            foreach (var original in nodes)
            {
                var layer = Resolve(original, options);
                if (layer.Clipped) return false;
                if (!layer.Visible || layer.Opacity <= 0) continue;
                if (layer.Opacity != 1 || !layer.BlendIf.IsIdentity || layer.Warp != null || layer.LayoutFrame != null) return false;
                if (layer.IsGroup && layer.Blend == BlendMode.PassThrough && layer.Mask == null && layer.VectorMask == null)
                {
                    if (!Collect(layer.Children)) return false;
                    continue;
                }
                if (layer.Kind != LayerKind.Raster || layer.Blend != BlendMode.Normal
                    || layer.HasSmartFilterMask || layer.Transform.Distort != null) return false;
                if (layer.Pixels is not { } pixels) continue;
                if (Pixels.IsLive(pixels)) return false;
                var matrix = layer.Matrix;
                if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)
                    || !Whole(matrix.TransX) || !Whole(matrix.TransY)) return false;
                var x = (int)matrix.TransX;
                var y = (int)matrix.TransY;
                if (LayerEffectsRenderer.Cached(layer.RenderFilterPixels()!, layer.RenderMask(), layer.Effects, layer.FillOpacity) is { } effect)
                {
                    pixels = effect.Image;
                    x -= effect.Inset;
                    y -= effect.Inset;
                }
                else if (layer.Mask != null || layer.VectorMask != null || layer.FillOpacity != 1 ||
                    layer.Effects?.Visible() is { IsEmpty: false }) return false;
                if (pixels.ColorType != colorType || pixels.AlphaType != SKAlphaType.Premul
                    || !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space)) return false;
                var left = x * view.Scale + offset.X;
                var top = y * view.Scale + offset.Y;
                var footprint = new SKRect(left, top, left + pixels.Width * view.Scale, top + pixels.Height * view.Scale);
                if (!footprint.IntersectsWith(area)) continue;
                int Edge(float edge, int min, int max) => (int)Math.Clamp(Math.Ceiling((double)edge - .5), min, max);
                var targetRect = new SKRectI(Edge(footprint.Left, area.Left, area.Right), Edge(footprint.Top, area.Top, area.Bottom),
                    Edge(footprint.Right, area.Left, area.Right), Edge(footprint.Bottom, area.Top, area.Bottom));
                if (targetRect.IsEmpty) continue;
                float step = 1 / view.Scale;
                float firstX = (targetRect.Left + .5f - left) * step - .5f;
                float firstY = (targetRect.Top + .5f - top) * step - .5f;
                var sample = new SKRectI(Math.Clamp((int)Math.Floor(firstX), 0, pixels.Width - 1),
                    Math.Clamp((int)Math.Floor(firstY), 0, pixels.Height - 1),
                    Math.Clamp((int)Math.Ceiling(firstX + (targetRect.Width - 1) * step) + 1, 1, pixels.Width),
                    Math.Clamp((int)Math.Ceiling(firstY + (targetRect.Height - 1) * step) + 1, 1, pixels.Height));
                layers.Add(new(pixels, sample, new(targetRect.Left - area.Left, targetRect.Top - area.Top),
                    new(targetRect.Width, targetRect.Height), new(firstX - sample.Left, firstY - sample.Top), step));
            }
            return true;
        }
    }

    private static bool Whole(float coordinate) => float.IsFinite(coordinate) && coordinate == MathF.Truncate(coordinate);
}
