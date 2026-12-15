using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    /// <summary>
    /// Drop only whole root units hidden over the complete render grid. Using the dirty
    /// rectangle here would incorrectly seed other pixels in an incremental band.
    /// </summary>
    internal static IReadOnlyList<Layer> VisibleRasterSuffix(IReadOnlyList<Layer> layers, SKRectI area, RenderView view)
    {
        if (layers.Count < 2 || !(view.Scale > 0) || !float.IsFinite(view.Scale)) return layers;
        var offset = view.OutputOffset ?? new SKPoint(-view.Origin.X * view.Scale, -view.Origin.Y * view.Scale);
        if (!float.IsFinite(offset.X) || !float.IsFinite(offset.Y)) return layers;
        var aligned = view.Scale == 1 && offset.X == MathF.Round(offset.X) && offset.Y == MathF.Round(offset.Y);
        if (!aligned) area.Inflate(Tile.SamplingFringe, Tile.SamplingFringe);
        var work = (long)area.Width * area.Height;
        for (int i = layers.Count - 1; i > 0; i--)
        {
            var layer = layers[i];
            if (layer is not { Kind: LayerKind.Raster, Visible: true, Opacity: 1, FillOpacity: 1,
                    Blend: BlendMode.Normal, Clipped: false, Mask: null, VectorMask: null, Effects: null,
                    SmartObject: null, FilterSource: null, HasSmartFilterMask: false, LayoutFrame: null, HasWarp: false,
                    Pixels: { AlphaType: SKAlphaType.Premul } pixels } ||
                i + 1 < layers.Count && layers[i + 1].Clipped || !layer.BlendIf.IsIdentity ||
                !layer.Transform.IsPureTranslation(pixels.Width, pixels.Height)) continue;
            double left = offset.X + layer.Transform.X * view.Scale;
            double top = offset.Y + layer.Transform.Y * view.Scale;
            if (left > area.Left || top > area.Top || left + pixels.Width * (double)view.Scale < area.Right ||
                top + pixels.Height * (double)view.Scale < area.Bottom) continue;
            // Avoid probing a giant plane when a small view could render more cheaply.
            if ((long)pixels.Width * pixels.Height > work * (i + 1L) || !Pixels.IsOpaqueRaster(pixels)) continue;
            var suffix = new Layer[layers.Count - i];
            for (int j = i; j < layers.Count; j++) suffix[j - i] = layers[j];
            return suffix;
        }
        return layers;
    }
}
