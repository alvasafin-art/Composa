using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public bool CanUpscaleLayer(Layer layer) => document.Find(layer.Id) == layer && layer.Pixels != null &&
        !layer.IsLive && !layer.IsAdjustment && !layer.IsGroup && EffectiveLocks(layer) == LayerLocks.None;

    public void ApplyUpscaledLayer(Layer layer, SKBitmap pixels, int scale)
    {
        if (!CanUpscaleLayer(layer) || layer.Pixels is not { } before || scale is not (2 or 4) ||
            pixels.Width != before.Width * scale || pixels.Height != before.Height * scale)
            throw new InvalidOperationException("The layer cannot be enlarged.");
        if (document.RasterPixels() + ((long)pixels.ByteCount - before.ByteCount) / 4 > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The enlarged layer exceeds the document raster memory budget.");
        Apply("Upscale layer", () =>
        {
            var t = layer.Transform;
            if (layer.Mask != null && layer.MaskTransform == null)
                layer.Mask = Resample(layer.Mask, checked(layer.Mask.Width * scale), checked(layer.Mask.Height * scale));
            layer.Pixels = pixels;
            layer.Transform = t with { Width = t.Width * scale, Height = t.Height * scale,
                Distort = t.Distort?.Select(value => value * scale).ToArray() };
        });
        InvalidateAll();
        LayersChanged?.Invoke();
    }
}
