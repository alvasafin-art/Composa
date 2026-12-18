using System.Text.Json.Nodes;
using Composa.AI;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>Native Qwen references are opaque sRGB model copies. Crops and output masks stay in document coordinates.</summary>
internal sealed class QwenImageInputs : IDisposable
{
    internal Dictionary<string, SKBitmap> Images { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal SKBitmap? Mask { get; }
    internal SKRectI Bounds { get; }
    internal (int Width, int Height) ContentSize { get; }
    internal (int Width, int Height) PaddedSize { get; }
    private readonly PixelPerfectFrame? pixelFrame;
    private readonly AiTaskInputs inputs;
    private readonly AiTaskRequest request;
    private readonly AiMaskPlan? plan;
    private readonly string prompt;
    private readonly List<SKBitmap> owned = [];

    internal QwenImageInputs(AiTaskInputs inputs, AiTaskRequest request)
    {
        this.inputs = inputs; this.request = request;
        try
        {
            var generate = request.Task == AiTaskKind.GenerateImage;
            var expand = request.Task == AiTaskKind.GenerativeExpand;
            var source = expand ? inputs.PreprocessedImage! : inputs.SourceImage;
            var mask = expand ? inputs.PreprocessedMask : inputs.SelectionMask;
            if (generate || request.Task == AiTaskKind.ImageEdit || expand && request.ExpansionMode == AiExpansionMode.WholeImage) mask = null;
            Bounds = source.Info.Rect;
            if (mask != null)
            {
                if (SelectionMask.IsEmpty(mask)) throw new InvalidOperationException("The edit mask is empty.");
                using var context = expand ? inputs.ExpandedContext() : Pixels.Clone(inputs.ContextImage);
                var core = expand ? inputs.OutputMask ?? mask : mask;
                plan = inputs.MaskPlan ?? AutomaticAiMask.Analyze(core, context);
                Bounds = plan.Bounds;
                Mask = Own(AutomaticAiMask.OutputMask(core, context, plan, expand));
                // Keep the actual object visible for instruction-based edits such as recoloring.
                // Only removal and expansion use a deliberately blanked conditioning image.
                if (request.Task == AiTaskKind.RemoveObject || expand || request.BlackEditRegion)
                {
                    var marked = RemoveObjectPreprocessor.Prepare(request.BlackEditRegion ? inputs.ContextImage : source, mask, new() { Dilation = 0, Feather = 0 });
                    source = Own(marked.Image);
                    marked.Mask.Dispose();
                }
            }
            if (generate)
            {
                ContentSize = (inputs.CanvasWidth, inputs.CanvasHeight);
                PaddedSize = PadSize(ContentSize, request.EngineId == IdeogramWorkflow.EngineId);
                prompt = request.Prompt.Trim();
            }
            else
            {
                var original = expand ? request.ExpansionMinimumSide == 0 : Convert.ToBoolean(request.Settings.Values.GetValueOrDefault("imageOriginalSize") ?? false);
                if (PixelPerfect.Enabled(request))
                {
                    var frame = PixelPerfectFrame.Create(Bounds, request);
                    pixelFrame = frame;
                    ContentSize = (frame.Content.Width, frame.Content.Height);
                    PaddedSize = (frame.Size.Width, frame.Size.Height);
                }
                else
                {
                    ContentSize = AiContextGeometry.FluxSize(Bounds, inputs.TargetBounds, inputs.CanvasWidth, inputs.CanvasHeight, original,
                        expand ? request.ExpansionMinimumSide : null).Content;
                    PaddedSize = PadSize(ContentSize, request.EngineId == IdeogramWorkflow.EngineId);
                }
                SKBitmap Input(SKBitmap image) => Own(pixelFrame?.Pad(image, Bounds) ?? Pad(image, Bounds, ContentSize, PaddedSize));
                Images["sourceImage"] = Input(source);
                // Never use the colored annotation as Snapback's restoration target.
                if (mask == null && request.EngineId == IdeogramWorkflow.EngineId &&
                    request.RegionDelivery == RegionDelivery.Overlay && request.Regions.Length > 0)
                    Images["latentSource"] = Input(inputs.ContextImage);
                if (mask != null)
                {
                    // Diffusion needs source latents outside the hole. The conditioning node supplies
                    // a blank sampling latent, even when its image reference contains real pixels.
                    using var clean = expand ? inputs.ExpandedContext() : Pixels.Clone(inputs.ContextImage);
                    Images["latentSource"] = Input(clean);
                    using var grown = SelectionMask.Expand(mask, plan!.ConditioningGrow(ContentSize.Width / (double)Bounds.Width));
                    var noiseMask = Own(Pixels.NewMask(PaddedSize.Width, PaddedSize.Height));
                    using (var draw = new SKCanvas(noiseMask))
                        draw.DrawImage(Pixels.ImageOf(grown), new SKRect(Bounds.Left, Bounds.Top, Bounds.Right, Bounds.Bottom),
                            ContentBounds, new SKSamplingOptions(SKFilterMode.Linear));
                    Pixels.Invalidate(noiseMask);
                    Images["noiseMask"] = noiseMask;
                }
                prompt = request.Task switch
                {
                    AiTaskKind.GenerativeFill when request.BlackEditRegion => AiPromptDefaults.Expand,
                    AiTaskKind.GenerativeFill => request.Prompt.Trim() + "\nApply only the requested change in the selected region. Preserve the original geometry, details, lighting and texture unless the request changes them.",
                    AiTaskKind.RemoveObject when mask != null => "Remove the object marked in black and reconstruct the surrounding background naturally. " + request.Prompt,
                    AiTaskKind.GenerativeExpand => AiPromptDefaults.Expand,
                    _ => inputs.Prompt
                };
                if (request.Task is AiTaskKind.GenerativeFill or AiTaskKind.GenerativeExpand || request.Task == AiTaskKind.RemoveObject && mask != null)
                    if (!string.IsNullOrWhiteSpace(request.AdditionalPrompt))
                    prompt += "\n" + request.AdditionalPrompt.Trim();
            }
            if (request.EngineId == IdeogramWorkflow.EngineId && request.Regions.Length > 0 && request.RegionDelivery == RegionDelivery.Coordinates)
                prompt = IdeogramWorkflow.Regions(prompt, request, Bounds, ContentSize, PaddedSize, ContentBounds.Location);
            else if (request.Task == AiTaskKind.GenerativeFill)
                prompt = RegionPrompt.MaskedPrompt(prompt, request, Bounds, ContentBounds,
                    new SKSizeI(PaddedSize.Width, PaddedSize.Height), fluxCaption: request.EngineId == Flux3Workflow.EngineId,
                    fluxSource: request.EngineId == Flux3Workflow.EngineId ? FluxSource : null);
            else if (request.Regions.Length > 0 && request.RegionDelivery == RegionDelivery.Coordinates)
                prompt = RegionPrompt.Coordinates(prompt, request.Regions, Bounds, ContentSize.Width / (double)PaddedSize.Width,
                    ContentSize.Height / (double)PaddedSize.Height, !generate, request.EngineId == Flux3Workflow.EngineId,
                    (double)ContentBounds.Left / PaddedSize.Width, (double)ContentBounds.Top / PaddedSize.Height,
                    request.EngineId == Flux3Workflow.EngineId ? FluxSource : null);
            for (var index = 0; index < inputs.ReferenceImages.Count; index++) Images["referenceImage" + (index + 1)] = inputs.ReferenceImages[index];
        }
        catch { Dispose(); throw; }
    }

    private (int Index, int[] Box) FluxSource(PromptRegionSource source)
    {
        if (!source.Valid) throw new InvalidOperationException("Draw a valid source box.");
        if (source.Reference is { } key)
        {
            var index = Array.IndexOf(request.ReferenceKeys, key);
            if (index < 0 || index >= Math.Min(6, inputs.ReferenceImages.Count))
                throw new InvalidOperationException("Choose an available reference for the source box.");
            return (index + 1, [source.Top, source.Left, source.Bottom, source.Right]);
        }

        // The canvas source is cropped and padded before FLUX sees it.
        var full = inputs.ContextImage.Info.Rect;
        int Pixel(int fraction, int length) => (int)Math.Round(fraction * length / 1000d);
        var box = new SKRectI(Pixel(source.Left, full.Width), Pixel(source.Top, full.Height),
            Pixel(source.Right, full.Width), Pixel(source.Bottom, full.Height));
        if (box.IsEmpty || !Bounds.Contains(box))
            throw new InvalidOperationException("The source box is outside the input frame. Enlarge the selection context or use Image Edit.");
        int Map(int value, int start, int length, int offset, int content, int padded) =>
            (int)Math.Round(1000d * (offset + (value - start) * (double)content / length) / padded);
        int X(int x) => Map(x, Bounds.Left, Bounds.Width, ContentBounds.Left, ContentBounds.Width, PaddedSize.Width);
        int Y(int y) => Map(y, Bounds.Top, Bounds.Height, ContentBounds.Top, ContentBounds.Height, PaddedSize.Height);
        return (0, [Y(box.Top), X(box.Left), Y(box.Bottom), X(box.Right)]);
    }

    internal JsonObject Bind(JsonObject graph, IReadOnlyDictionary<string, string> files, long seed, bool flux3 = false)
    {
        var result = (JsonObject)graph.DeepClone();
        if (request.EngineId == IdeogramWorkflow.EngineId)
            IdeogramWorkflow.Bind(result, files, prompt, seed, PaddedSize.Width, PaddedSize.Height, magicPrompt: request.Settings.IdeogramMagicPrompt, snapback: pixelFrame == null);
        else if (flux3) Flux3Workflow.Bind(result, files, prompt, seed, PaddedSize.Width, PaddedSize.Height);
        else QwenImageWorkflow.Bind(result, files, prompt, seed, PaddedSize.Width, PaddedSize.Height);
        if (files.ContainsKey("latentSource"))
            result["clean"] = new JsonObject { ["class_type"] = "LoadImage", ["inputs"] = new JsonObject { ["image"] = files["latentSource"] } };
        if (Mask != null)
        {
            result["encode"] = new JsonObject { ["class_type"] = "VAEEncode", ["inputs"] = new JsonObject { ["pixels"] = new JsonArray("clean", 0), ["vae"] = new JsonArray("vae", 0) } };
            result["mask"] = new JsonObject { ["class_type"] = "LoadImageMask", ["inputs"] = new JsonObject { ["image"] = files["noiseMask"], ["channel"] = "red" } };
            result["masked"] = new JsonObject { ["class_type"] = "SetLatentNoiseMask", ["inputs"] = new JsonObject { ["samples"] = new JsonArray("encode", 0), ["mask"] = new JsonArray("mask", 0) } };
            result["sample"]!["inputs"]!["latent_image"] = new JsonArray("masked", 0);
            if (result["snapback"] is JsonObject snapback) snapback["inputs"]!["mask"] = new JsonArray("mask", 0);
        }
        return result;
    }

    internal SKRectI ContentBounds => pixelFrame?.Content ?? SKRectI.Create(ContentSize.Width, ContentSize.Height);

    internal SKBitmap Finish(SKBitmap decoded, CancellationToken token = default)
    {
        if (pixelFrame is { } frame)
        {
            var edited = frame.Restore(decoded, inputs.ContextImage, Bounds, token);
            if (request.EngineId == IdeogramWorkflow.EngineId && request.RegionDelivery == RegionDelivery.Overlay && request.Regions.Length > 0)
                IdeogramWorkflow.RestoreGuides(edited, inputs.ContextImage, request.Regions);
            return edited;
        }
        using (decoded)
        {
            if ((decoded.Width, decoded.Height) != PaddedSize)
                throw new InvalidDataException($"Model returned {decoded.Width} × {decoded.Height}; expected {PaddedSize.Width} × {PaddedSize.Height}. No edit was applied.");
            using var content = new SKBitmap();
            if (!decoded.ExtractSubset(content, SKRectI.Create(ContentSize.Width, ContentSize.Height)))
                throw new InvalidDataException("Cannot remove technical padding.");
            if (request.Task == AiTaskKind.GenerateImage) return Pixels.Clone(content);
            var result = request.Task == AiTaskKind.GenerativeExpand ? inputs.ExpandedContext() : Pixels.Clone(inputs.ContextImage);
            using (var draw = new SKCanvas(result))
            using (var paint = new SKPaint { BlendMode = SKBlendMode.Src })
                draw.DrawImage(Pixels.ImageOf(content), new SKRect(Bounds.Left, Bounds.Top, Bounds.Right, Bounds.Bottom),
                    (content.Width, content.Height) == (Bounds.Width, Bounds.Height) ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            Pixels.Invalidate(result);
            if (request.EngineId == IdeogramWorkflow.EngineId && request.RegionDelivery == RegionDelivery.Overlay && request.Regions.Length > 0)
                IdeogramWorkflow.RestoreGuides(result, inputs.ContextImage, request.Regions);
            if (Mask == null) return result;
            using (result)
            using (var context = request.Task == AiTaskKind.GenerativeExpand ? inputs.ExpandedContext() : Pixels.Clone(inputs.ContextImage))
                return AiSeamlessFinisher.Match(result, context, Mask, Bounds, plan!.SeamWidth,
                    alignPixels: request.AlignMaskedEdits && request.Task != AiTaskKind.GenerativeExpand,
                    keepGeneratedContext: request.Task == AiTaskKind.GenerativeFill);
        }
    }

    private SKBitmap Own(SKBitmap image) { owned.Add(image); return image; }
    internal static (int Width, int Height) PadSize((int Width, int Height) size, bool ideogram)
    {
        var result = (Width: checked((size.Width + 31) / 32 * 32), Height: checked((size.Height + 31) / 32 * 32));
        if (ideogram) result = (Math.Max(256, result.Width), Math.Max(256, result.Height));
        if (!DocumentLimits.FitsSurface(result.Width, result.Height)) throw new InvalidOperationException("Model input including padding exceeds document limits. Reduce image size.");
        return result;
    }
    private static SKBitmap Pad(SKBitmap source, SKRectI bounds, (int Width, int Height) content, (int Width, int Height) padded)
    {
        var result = Pixels.NewColor(padded.Width, padded.Height);
        try
        {
            result.Erase(SKColors.White);
            using var crop = new SKBitmap();
            if (!source.ExtractSubset(crop, bounds)) throw new InvalidDataException("Cannot read the context crop.");
            using var draw = new SKCanvas(result);
            draw.DrawImage(Pixels.ImageOf(crop), SKRect.Create(content.Width, content.Height),
                (crop.Width, crop.Height) == content ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (padded.Width > content.Width)
                draw.DrawImage(Pixels.ImageOf(crop), new SKRect(crop.Width - 1, 0, crop.Width, crop.Height), new SKRect(content.Width, 0, padded.Width, content.Height), new SKSamplingOptions(SKFilterMode.Nearest));
            if (padded.Height > content.Height)
                draw.DrawImage(Pixels.ImageOf(crop), new SKRect(0, crop.Height - 1, crop.Width, crop.Height), new SKRect(0, content.Height, padded.Width, padded.Height), new SKSamplingOptions(SKFilterMode.Nearest));
            Pixels.Invalidate(result); return result;
        }
        catch { result.Dispose(); throw; }
    }
    public void Dispose() { foreach (var image in owned) image.Dispose(); }
}
