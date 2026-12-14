using Composa.AI;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>One frame shared by source, clean latent, conditioning mask, prompts and result.</summary>
internal readonly record struct PixelPerfectFrame(SKRectI Content, SKSizeI Size)
{
    internal static bool UsesLocalFrame(string? engine) =>
        engine is "flux2-klein-intel-xpu" or QwenImageWorkflow.EngineId or Flux3Workflow.EngineId or IdeogramWorkflow.EngineId;

    internal static PixelPerfectFrame Create(SKRectI bounds, AiTaskRequest request) =>
        Plan(bounds, request.EngineId, request.Settings.Values.GetValueOrDefault("imageOriginalSize") is not false,
            request.Settings.Width, request.Settings.Height);

    internal static PixelPerfectFrame Plan(SKRectI bounds, string? engine, bool original, int width, int height)
    {
        var w = bounds.Width;
        var h = bounds.Height;
        // Original is a true 1:1 edit. An explicit MP choice still limits the model workload.
        if (!original && width > 0 && height > 0)
        {
            var scale = Math.Sqrt((double)width * height / w / h);
            w = Math.Max(1, checked((int)Math.Round(w * scale)));
            h = Math.Max(1, checked((int)Math.Round(h * scale)));
        }
        var min = engine == IdeogramWorkflow.EngineId ? 256 : 64;
        int Pad(int n) => Math.Max(min, checked((n + 31) / 32 * 32));
        var size = new SKSizeI(Pad(w), Pad(h));
        if (!DocumentLimits.FitsSurface(size.Width, size.Height))
            throw new InvalidOperationException("Model input including padding exceeds document limits. Reduce image size.");
        return new(SKRectI.Create((size.Width - w) / 2, (size.Height - h) / 2, w, h), size);
    }

    internal SKBitmap Pad(SKBitmap source, SKRectI bounds, bool mask = false)
    {
        var frame = mask ? Pixels.NewMask(Size.Width, Size.Height) : Pixels.NewColor(Size.Width, Size.Height);
        try
        {
            using var crop = new SKBitmap();
            if (!source.ExtractSubset(crop, bounds)) throw new InvalidDataException("Cannot read the context crop.");
            using (var canvas = new SKCanvas(frame))
            using (var paint = new SKPaint { BlendMode = SKBlendMode.Src })
            {
                canvas.Clear(mask ? SKColors.Transparent : SKColors.White);
                if (!mask) paint.BlendMode = SKBlendMode.SrcOver;
                canvas.DrawImage(Pixels.ImageOf(crop), Content, Content.Size == bounds.Size
                    ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            }
            if (!mask) Extend(frame, Content);
            Pixels.Invalidate(frame);
            return frame;
        }
        catch { frame.Dispose(); throw; }
    }

    // Repeat the already rasterized rows/columns, including all four corners.
    internal static void Extend(SKBitmap frame, SKRectI content)
    {
        if (frame.Info.Rect == content) return;
        var bytes = frame.GetPixelSpan();
        int width = frame.Width, height = frame.Height, stride = frame.RowBytes;
        for (var y = content.Top; y < content.Bottom; y++)
        {
            var row = bytes.Slice(y * stride, width * 4);
            for (var x = 0; x < content.Left; x++)
                row.Slice(content.Left * 4, 4).CopyTo(row.Slice(x * 4, 4));
            for (var x = content.Right; x < width; x++)
                row.Slice((content.Right - 1) * 4, 4).CopyTo(row.Slice(x * 4, 4));
        }
        for (var y = 0; y < height; y++)
        {
            if (y >= content.Top && y < content.Bottom) continue;
            var row = Math.Clamp(y, content.Top, content.Bottom - 1);
            bytes.Slice(row * stride, width * 4).CopyTo(bytes.Slice(y * stride, width * 4));
        }
        Pixels.Invalidate(frame);
    }

    internal void Bind(Dictionary<string, object?> values, AiTaskInputs inputs, AiTaskRequest request)
    {
        values["width"] = Size.Width;
        values["height"] = Size.Height;
        values["prompt"] = Prompt(inputs.Prompt, request, inputs.SourceImage.Info.Rect, inputs.MaskPlan?.Bounds);
    }

    internal string Prompt(string prompt, AiTaskRequest request, SKRectI bounds, SKRectI? annotationBounds = null)
    {
        if (request.Task == AiTaskKind.GenerativeFill)
            return RegionPrompt.MaskedPrompt(prompt, request, bounds, Content, Size, annotationBounds: annotationBounds);
        if (request.Regions.Length == 0 || request.RegionDelivery != RegionDelivery.Coordinates) return prompt;
        return RegionPrompt.Coordinates(prompt, request.Regions, bounds, (double)Content.Width / Size.Width,
            (double)Content.Height / Size.Height, true, false, (double)Content.Left / Size.Width, (double)Content.Top / Size.Height);
    }

    internal SKBitmap Restore(SKBitmap decoded, SKBitmap reference, SKRectI bounds, CancellationToken token)
    {
        using (decoded)
        using (var content = new SKBitmap())
        {
            if (decoded.Info.Size != Size || !decoded.ExtractSubset(content, Content))
                throw new InvalidDataException($"Model returned {decoded.Width} × {decoded.Height}; expected {Size.Width} × {Size.Height}. No edit was applied.");
            var result = Pixels.NewColor(reference.Width, reference.Height);
            try
            {
                using (var canvas = new SKCanvas(result))
                    canvas.DrawImage(Pixels.ImageOf(content), bounds, Content.Size == bounds.Size
                        ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell));
                PixelPerfect.Apply(result, reference, bounds, token);
                return result;
            }
            catch { result.Dispose(); throw; }
        }
    }
}
