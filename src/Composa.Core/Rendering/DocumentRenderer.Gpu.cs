using System.Runtime.CompilerServices;
using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    internal static bool TryRenderGpu(Document document, SKBitmap target, SKRectI area, RenderView view, RenderOptions? options)
    {
        // Skia chooses different sampling and antialiasing for fractional and transformed draws.
        // The compute path can reproduce a 1:1 integer grid exactly. The texture viewport handles
        // transformed draws using the same image sampling as the normal renderer.
        if (!GpuAcceleration.EditorEnabled || document.CameraCpuSurface || document.SceneCamera is { HasMotion: true }
            || options is { EffectPatch: not null } or { WarpPreview: not null } || view.Scale != 1
            || target.AlphaType != SKAlphaType.Premul) return false;
        var offset = view.OutputOffset ?? new SKPoint(-view.Origin.X, -view.Origin.Y);
        if (!Whole(offset.X) || !Whole(offset.Y) || area.Left - (double)offset.X < int.MinValue
            || area.Right - (double)offset.X > int.MaxValue || area.Top - (double)offset.Y < int.MinValue
            || area.Bottom - (double)offset.Y > int.MaxValue) return false;
        var region = new SKRectI((int)(area.Left - (double)offset.X), (int)(area.Top - (double)offset.Y),
            (int)(area.Right - (double)offset.X), (int)(area.Bottom - (double)offset.Y));
        var depth = document.WorkingDepth;
        var highPrecision = depth == ColorDepth.Sixteen;
        var colorType = highPrecision ? SKColorType.RgbaF32 : SKColorType.Rgba8888;
        var pixelBytes = highPrecision ? 16 : 4;
        var pixelCount = (long)area.Width * area.Height;
        if (pixelCount < 4096 || pixelCount * pixelBytes > OpenClDevice.MaxCompositeBytes) return false;
        var layers = new List<GpuCompositeLayer>();
        bool coverage = false, color = false, blends = false;
#if CANVAS_PERFORMANCE
        var collecting = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var eligible = Collect(document.Layers) && layers.Count >= 2;
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted(eligible ? "OpenCL scene capture" : "OpenCL scene fallback", collecting);
#endif
        if (!eligible) return false;
        if (layers.Count < 6 && !coverage && !color && !blends)
        {
            var minimum = highPrecision ? 720_000 : 400_000;
            if (layers.Count == 2 && target.RowBytes != area.Width * target.BytesPerPixel) minimum = 1_000_000;
            if (pixelCount < minimum) return false;
        }
        if (!GpuAcceleration.CanCompositeGpu) return false;
#if CANVAS_PERFORMANCE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        if (target.ColorType == colorType && RgbProfile.SameSpace(target.ColorSpace, document.Profile.Space))
        {
            if (!GpuAcceleration.TryComposite(target, area, layers, coverage, color, blends, region)) return false;
        }
        else
        {
            using var scratch = Pixels.NewWorkingColor(area.Width, area.Height, depth, document.Profile);
            if (!GpuAcceleration.TryComposite(scratch, scratch.Info.Rect, layers, coverage, color, blends, region)) return false;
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
                if (!layer.BlendIf.IsIdentity || layer.Warp != null) return false;
                if (layer.IsGroup)
                {
                    if (layer.Opacity < 1 || layer.Blend != BlendMode.PassThrough || layer.MaskEnabled && layer.Mask != null
                        || layer.VectorMaskEnabled && layer.VectorMask != null || !Collect(layer.Children)) return false;
                    continue;
                }
                if (layer.Kind == LayerKind.Adjustment)
                {
                    if (!CollectAdjustment(layer)) return false;
                    continue;
                }
                if (layer.Pixels is not { } pixels) continue;
                if (layer.LayoutFrame != null || layer.HasSmartFilterMask || layer.Transform.Distort != null) return false;
                var matrix = layer.Matrix;
                if (matrix != SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY)
                    || !Whole(matrix.TransX) || !Whole(matrix.TransY)) return false;
                if (!TryDirectMask(layer, pixels, out var mask, allowLive: true)) return false;
                var opacity = layer.Opacity * layer.FillOpacity;
                var inset = 0;
                if (Pixels.IsLive(pixels) && (options?.PreparedEffects != null || layer.Effects?.Visible() is { IsEmpty: false })) return false;
                if (options?.PreparedEffects?.TryGetValue(layer.Id, out var prepared) == true)
                {
                    (pixels, inset) = (prepared.Image, prepared.Inset);
                    mask = null;
                    opacity = layer.Opacity;
                }
                else if (layer.Effects?.Visible() is { IsEmpty: false } || layer.FillOpacity != 1)
                {
                    if (Pixels.IsLive(mask ?? pixels) || LayerEffectsRenderer.Cached(pixels, mask, layer.Effects, layer.FillOpacity, existingOnly: true) is not { } effect)
                    {
                        if (layer.Effects?.Visible() is { IsEmpty: false }) return false;
                    }
                    else
                    {
                        (pixels, inset) = effect;
                        mask = null;
                        opacity = layer.Opacity;
                    }
                    // With a mask and nontrivial fill, Skia may apply fill in a separate pass.
                    if (mask != null && layer.FillOpacity != 1) return false;
                }
                var blend = layer.Blend switch
                {
                    BlendMode.Normal => GpuCompositeBlend.Normal,
                    BlendMode.Screen => GpuCompositeBlend.Screen,
                    BlendMode.Multiply => GpuCompositeBlend.Multiply,
                    _ => (GpuCompositeBlend?)null
                };
                if (blend == null || highPrecision && (opacity != 1 || mask != null || blend != GpuCompositeBlend.Normal)
                    || pixels.ColorType != colorType || pixels.AlphaType != SKAlphaType.Premul
                    || !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space)) return false;
                var left = (double)matrix.TransX + offset.X - inset;
                var top = (double)matrix.TransY + offset.Y - inset;
                var right = Math.Min(left + pixels.Width, area.Right);
                var bottom = Math.Min(top + pixels.Height, area.Bottom);
                var clippedLeft = Math.Max(left, area.Left);
                var clippedTop = Math.Max(top, area.Top);
                if (right <= clippedLeft || bottom <= clippedTop) continue;
                var sample = new SKRectI((int)(clippedLeft - left), (int)(clippedTop - top),
                    (int)(right - left), (int)(bottom - top));
                var alpha = ToByte(opacity);
                coverage |= alpha != 255 || mask != null;
                blends |= blend != GpuCompositeBlend.Normal;
                layers.Add(new(pixels, sample, new((int)clippedLeft - area.Left, (int)clippedTop - area.Top), alpha, mask, Blend: blend.Value));
            }
            return true;
        }

        bool CollectAdjustment(Layer layer)
        {
            if (layer.SceneDepth != null) return false;
            if (layer.Adjustment is not { IsIdentity: false } adjustment) return true;
            if (highPrecision || layer.Opacity != 1 || layer.MaskEnabled && layer.Mask != null
                || layer.VectorMaskEnabled && layer.VectorMask != null ||
                adjustment is ExposureAdjustment && !document.Profile.Equals(RgbProfile.Srgb)
                || ColorTableFor(adjustment) is not { } table) return false;
            layers.Add(new(null, default, default, ColorTable: table));
            color = true;
            return true;
        }
    }

    private static bool TryDirectMask(Layer layer, SKBitmap pixels, out SKBitmap? mask, bool allowLive = false)
    {
        mask = layer.MaskEnabled ? layer.Mask : null;
        return !(layer.VectorMaskEnabled && layer.VectorMask != null) && (mask == null ||
            layer.MaskTransform == null && layer.MaskDensity >= 1 && layer.MaskFeather <= 0 && layer.MaskLinked
            && mask.Width == pixels.Width && mask.Height == pixels.Height && mask.ColorType == SKColorType.Alpha8 && (allowLive || !Pixels.IsLive(mask)));
    }

    private static readonly ConditionalWeakTable<Adjustment, byte[]> ColorTables = new();

    internal static byte[]? ColorTableFor(Adjustment adjustment) => adjustment is
        InvertAdjustment or ExposureAdjustment or LevelsAdjustment or CurvesAdjustment or BrightnessContrastAdjustment
        ? ColorTables.GetValue(adjustment, static settings =>
        {
            var apply = settings.CreateOp();
            var table = new byte[3 * 256];
            for (var i = 0; i < 256; i++)
            {
                int r = i, g = i, b = i;
                apply(ref r, ref g, ref b, 0, 0);
                table[i] = (byte)r;
                table[256 + i] = (byte)g;
                table[512 + i] = (byte)b;
            }
            return table;
        }) : null;

    private static bool Whole(float coordinate) => float.IsFinite(coordinate) && coordinate == MathF.Truncate(coordinate);
}
