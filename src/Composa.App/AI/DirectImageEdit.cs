using Composa.AI;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

internal sealed record DirectImageFiles(IReadOnlyList<byte[]> Images, byte[]? Mask = null);

/// <summary>Uses the editor's context crop and finishing, with a model-sized frame shared by the source and mask.</summary>
internal sealed class DirectImageEdit : IDisposable
{
    private readonly PartnerImageInputs inputs;
    private readonly SKRectI frame;
    private readonly SKRectI content;
    private readonly bool gemini;
    private readonly bool pixelPerfect;

    internal int Width => frame.Width;
    internal int Height => frame.Height;
    internal IReadOnlyDictionary<string, object?> ResolutionSettings(DirectImageGenerator generator,
        IReadOnlyDictionary<string, object?> settings, bool hasNativeMask)
    {
        if ((!generator.IsGemini && generator.GatewayProfileId == null)
            || !NanoBanana.IsAutoResolution(settings.GetValueOrDefault("apiQuality") as string)) return settings;

        var originalFrame = NanoBanana.PaddedSize(inputs.ModelBounds.Width, inputs.ModelBounds.Height);
        return new Dictionary<string, object?>(settings)
        {
            ["apiQuality"] = NanoBanana.Resolution(NanoBanana.AutoResolution, NanoBanana.Model3,
                originalFrame.Width, originalFrame.Height, generator.IsGemini && hasNativeMask ? GeminiImageProfile.MaskSizes : null)
        };
    }

    internal SKBitmap? OutputMask() => inputs.OutputMask();

    internal string RegionPromptFor(string prompt, AiTaskRequest request) =>
        pixelPerfect ? new PixelPerfectFrame(content, frame.Size).Prompt(prompt, request, inputs.ModelBounds)
            : RegionPrompt.MaskedPrompt(prompt, request, inputs.ModelBounds, content, new SKSizeI(Width, Height));

    internal DirectImageEdit(AiTaskInputs prepared, AiTaskRequest request, DirectImageGenerator? generator = null)
    {
        pixelPerfect = PixelPerfect.Enabled(request);
        gemini = generator?.IsGemini == true;
        inputs = new PartnerImageInputs(prepared, request, planPartnerOutput: false,
            fullMaskInput: gemini && request.Task == AiTaskKind.GenerativeFill);
        var source = inputs.Images["apiSource"];
        var (width, height) = generator?.GenerationSize(inputs.DesiredSize.Width, inputs.DesiredSize.Height)
            ?? DirectImageGenerator.RequestSize(source.Width, source.Height);
        if (gemini || generator?.GatewayProfileId != null)
        {
            var ratio = NanoBanana.Ratio(source.Width, source.Height);
            var minimum = (int)Math.Ceiling(512.0 / Math.Min(ratio.W, ratio.H));
            var maximum = (int)Math.Floor(Math.Sqrt(2048.0 * 2048 / ratio.W / ratio.H));
            var fit = (int)Math.Ceiling(Math.Max((double)source.Width / ratio.W, (double)source.Height / ratio.H));
            var units = Math.Clamp(fit, minimum, maximum);
            (width, height) = (ratio.W * units, ratio.H * units);
        }
        frame = SKRectI.Create(width, height);
        var scale = Math.Min((double)width / source.Width, (double)height / source.Height);
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        content = SKRectI.Create((width - w) / 2, (height - h) / 2, w, h);
    }

    internal DirectImageFiles Encode(AiTaskInputs prepared, SKBitmap? selection, bool nativeMask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sampling = pixelPerfect && content.Size == inputs.Images["apiSource"].Info.Size
            ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell);
        using var source = Pixels.NewColor(Width, Height);
        using (var canvas = new SKCanvas(source))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(Pixels.ImageOf(inputs.Images["apiSource"]), content, sampling);
        }
        if (pixelPerfect) PixelPerfectFrame.Extend(source, content);
        var images = new List<byte[]> { EncodePng(source) };
        foreach (var reference in prepared.ReferenceImages)
        {
            token.ThrowIfCancellationRequested();
            images.Add(EncodePng(reference));
        }
        if (selection == null) return new(images);

        using var coverage = Pixels.NewMask(Width, Height);
        using (var canvas = new SKCanvas(coverage))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(Pixels.ImageOf(selection), inputs.ModelBounds, content, new SKSamplingOptions(SKFilterMode.Nearest));
        }
        using var mask = Pixels.NewColor(Width, Height);
        if (gemini && nativeMask)
        {
            var alpha = coverage.GetPixelSpan();
            var rgba = mask.GetPixelSpan();
            for (var y = 0; y < Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < Width; x++)
                {
                    var offset = y * mask.RowBytes + x * 4;
                    var value = (byte)(alpha[y * coverage.RowBytes + x] > 0 ? 255 : 0);
                    rgba[offset] = rgba[offset + 1] = rgba[offset + 2] = value;
                    rgba[offset + 3] = 255;
                }
            }
            Pixels.Invalidate(mask);
            return new(images, EncodePng(mask));
        }
        using (var canvas = new SKCanvas(mask))
        {
            canvas.Clear(SKColors.Black);
            using var paint = new SKPaint { Color = SKColors.White, BlendMode = nativeMask ? SKBlendMode.DstOut : SKBlendMode.SrcOver };
            canvas.DrawImage(Pixels.ImageOf(coverage), 0, 0, paint);
        }
        var encoded = EncodePng(mask);
        if (nativeMask) return new(images, encoded);
        images.Add(encoded);
        return new(images);
    }

    internal SKBitmap Finish(SKBitmap generated, CancellationToken token = default)
    {
        using (generated)
        {
            var ratioError = Math.Abs((double)generated.Width / generated.Height / ((double)Width / Height) - 1);
            if (ratioError > 0.025)
                throw new InvalidDataException("The model returned a different aspect ratio. The edit was discarded.");
            var crop = inputs.ModelBounds;
            var fitted = Pixels.NewColor(crop.Width, crop.Height);
            try
            {
                var area = new SKRect((float)content.Left / Width * generated.Width, (float)content.Top / Height * generated.Height,
                    (float)content.Right / Width * generated.Width, (float)content.Bottom / Height * generated.Height);
                using var canvas = new SKCanvas(fitted);
                canvas.DrawImage(Pixels.ImageOf(generated), area, SKRect.Create(crop.Width, crop.Height),
                    pixelPerfect && generated.Info.Size == frame.Size && content.Size == crop.Size
                        ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell));
            }
            catch { fitted.Dispose(); throw; }
            return inputs.FinishUnmasked(fitted, token);
        }
    }

    internal static byte[] EncodePng(SKBitmap bitmap)
    {
        using var encoded = Pixels.ImageOf(bitmap).Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("Composa could not encode an image input.");
        return encoded.ToArray();
    }

    public void Dispose() => inputs.Dispose();
}
