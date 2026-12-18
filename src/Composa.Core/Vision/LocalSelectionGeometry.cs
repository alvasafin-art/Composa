using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.Vision;

internal static class LocalSelectionGeometry
{
    internal static SKBitmap ConstrainBox(SKBitmap image, SKBitmap picked, SKRectI box, CancellationToken cancellation)
    {
        var pad = Math.Max(8, Math.Min(box.Width, box.Height) / 6);
        var allowed = box;
        allowed.Inflate(pad, pad);
        allowed = SKRectI.Intersect(allowed, image.Info.Rect);
        var extent = SelectionMask.Bounds(picked, 128);
        using var plain = extent.Contains(allowed) && !allowed.Contains(extent) ? ObjectSelection.Subject(image) : null;
        var prior = plain != null && box.Contains(SelectionMask.Bounds(plain, 128)) ? plain : picked;
        var result = Pixels.NewMask(image.Width, image.Height);
        try
        {
            var input = prior.GetPixelSpan();
            var output = result.GetPixelSpan();
            for (var y = allowed.Top; y < allowed.Bottom; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                input.Slice(y * prior.RowBytes + allowed.Left, allowed.Width)
                    .CopyTo(output.Slice(y * result.RowBytes + allowed.Left, allowed.Width));
            }
            Pixels.Invalidate(result);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static bool Agrees(SKBitmap prior, SKBitmap refined, CancellationToken cancellation)
    {
        long intersection = 0, union = 0;
        var a = prior.GetPixelSpan();
        var b = refined.GetPixelSpan();
        for (var y = 0; y < prior.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < prior.Width; x++)
            {
                var before = a[y * prior.RowBytes + x] >= 128;
                var after = b[y * refined.RowBytes + x] >= 128;
                if (before || after) union++;
                if (before && after) intersection++;
            }
        }
        return union > 0 && intersection >= .88 * union;
    }

    internal static SKBitmap? RefineOpenings(SKBitmap source, SKBitmap selection, CancellationToken cancellation)
    {
        var bounds = SelectionMask.Bounds(selection, 128);
        if (bounds.IsEmpty) return null;
        using var result = Pixels.Clone(selection);
        var pad = Math.Max(12, (int)Math.Round(.08 * Math.Max(bounds.Width, bounds.Height)));
        var area = SKRectI.Intersect(new SKRectI(bounds.Left - pad, bounds.Top - pad, bounds.Right + pad, bounds.Bottom + pad), source.Info.Rect);
        using var cropped = Pixels.Subset(source, area);
        using var alpha = PredictForeground(cropped, cancellation);
        return TransferInside(selection, result, alpha, area, cancellation) ? Pixels.Clone(result) : null;
    }

    internal static SKBitmap PredictForeground(SKBitmap source, CancellationToken cancellation) =>
        PredictForeground(source, LocalSelectionModels.Openings, cancellation);

    internal static SKBitmap PredictForeground(SKBitmap source, OnnxModel model, CancellationToken cancellation)
    {
        const int side = 1024;
        using var display = Pixels.IsSrgb8(source) ? null : Pixels.DisplayCopy(source);
        using var scaled = Pixels.NewColor(side, side);
        using (var canvas = new SKCanvas(scaled))
            canvas.DrawImage(Pixels.ImageOf(display ?? source), SKRect.Create(side, side), new SKSamplingOptions(SKFilterMode.Linear));
        var rgb = new PixelBuffer(scaled);
        var plane = side * side;
        var values = new float[3 * plane];
        for (var y = 0; y < side; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < side; x++)
            {
                var pixel = rgb.Read(x, y).Straight;
                var i = y * side + x;
                values[i] = (pixel.R - .485f) / .229f;
                values[plane + i] = (pixel.G - .456f) / .224f;
                values[2 * plane + i] = (pixel.B - .406f) / .225f;
            }
        }
        var (output, width, height) = ModelRunner.RunImage(model, values, side, side, cancellation, LocalSelectionRuntime.PreferNativeGpu);
        if (width != side || height != side || output.Length != plane)
            throw new InvalidDataException($"{model.Name} returned an unexpected alpha grid.");
        using var modelAlpha = Pixels.NewMask(side, side);
        var pixels = modelAlpha.GetPixelSpan();
        for (var y = 0; y < side; y++)
        for (var x = 0; x < side; x++)
        {
            var logit = output[y * side + x];
            if (!float.IsFinite(logit)) throw new InvalidDataException($"{model.Name} returned an invalid alpha value.");
            pixels[y * modelAlpha.RowBytes + x] = (byte)MathF.Round(255 / (1 + MathF.Exp(-logit)));
        }
        Pixels.Invalidate(modelAlpha);
        var alpha = Pixels.NewMask(source.Width, source.Height);
        using (var canvas = new SKCanvas(alpha))
            canvas.DrawImage(Pixels.ImageOf(modelAlpha), SKRect.Create(source.Width, source.Height), new SKSamplingOptions(SKFilterMode.Linear));
        Pixels.Invalidate(alpha);
        return alpha;
    }

    internal static bool TransferInside(SKBitmap selection, SKBitmap result, SKBitmap alpha, SKRectI area, CancellationToken cancellation)
    {
        // Protect the exterior and the one-pixel contour. V2 is allowed to lower coverage only.
        using var core = SelectionMask.Contract(selection, 1);
        if (core == null) return false;
        var output = result.GetPixelSpan();
        var original = selection.GetPixelSpan();
        var interior = core.GetPixelSpan();
        var raw = alpha.GetPixelSpan();
        var changed = false;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = area.Left; x < area.Right; x++)
            {
                var before = original[y * selection.RowBytes + x];
                if (before < 128 || interior[y * core.RowBytes + x] < 128) continue;
                var next = Math.Min(before, raw[(y - area.Top) * alpha.RowBytes + x - area.Left]);
                if (next == before) continue;
                output[y * result.RowBytes + x] = next;
                changed = true;
            }
        }
        if (changed) Pixels.Invalidate(result);
        return changed;
    }
}
