using System.Text.Json.Nodes;
using Composa.AI;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>API inputs use original canvas coordinates. No latent-size crop, model weights or GPU buffers.</summary>
internal sealed class PartnerImageInputs : IDisposable
{
    public Dictionary<string, SKBitmap> Images { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SKBitmap> owned = [];
    private readonly AiTaskInputs original;
    private readonly AiTaskRequest request;
    private readonly SKRectI crop;
    private readonly SKRectI modelBounds;
    private readonly SKBitmap? blendMask;
    private readonly AiMaskPlan? plan;
    private readonly (int Width, int Height) generationSize;
    private readonly bool seedream;
    private readonly bool nano;
    private readonly bool nano3;
    private readonly SKRectI nanoContent;
    private readonly SKSizeI nanoPadded;
    internal const int DefaultContextPadding = 0;
    internal const int MaximumContextPadding = 1024;
    internal SKBitmap SourceReference => original.ContextImage;
    internal SKRectI SourceBounds => crop;
    internal SKRectI ModelBounds => modelBounds;
    internal (int Width, int Height) DesiredSize { get; }

    public PartnerImageInputs(AiTaskInputs inputs, AiTaskRequest request, string? apiModel = null, bool planPartnerOutput = true,
        bool fullMaskInput = false)
    {
        original = inputs; this.request = request; nano = NanoBanana.IsModel(apiModel);
        seedream = apiModel == PartnerNodes.Seedream;
        nano3 = apiModel == NanoBanana.Model3;
        var source = request.Task is AiTaskKind.RemoveObject or AiTaskKind.ChangeBackground or AiTaskKind.GenerativeExpand
            ? inputs.PreprocessedImage ?? inputs.SourceImage : inputs.SourceImage;
        var mask = request.Task == AiTaskKind.ChangeBackground ? inputs.BackgroundMask
            : request.Task == AiTaskKind.GenerativeExpand ? inputs.PreprocessedMask : inputs.SelectionMask;
        if (request.Task is AiTaskKind.GenerateImage or AiTaskKind.ImageEdit || request.Task == AiTaskKind.GenerativeExpand && request.ExpansionMode == AiExpansionMode.WholeImage) mask = null;
        if (mask != null && SelectionMask.IsEmpty(mask)) throw new InvalidOperationException("The edit mask is empty. For Expand, expose empty canvas or choose Whole image.");
        crop = source.Info.Rect;
        if (mask != null)
        {
            using var context = request.Task == AiTaskKind.GenerativeExpand ? inputs.ExpandedContext() : Pixels.Clone(inputs.ContextImage);
            var core = request.Task == AiTaskKind.GenerativeExpand ? inputs.OutputMask ?? mask : mask;
            plan = inputs.MaskPlan ?? AutomaticAiMask.Analyze(core, context);
            blendMask = Own(AutomaticAiMask.OutputMask(core, context, plan, request.Task == AiTaskKind.GenerativeExpand));
            if (request.Task == AiTaskKind.RemoveObject)
            {
                var removal = RemoveObjectPreprocessor.Prepare(inputs.SourceImage, mask, new RemoveObjectSettings { Dilation = 0, Feather = 0 });
                source = Own(removal.Image); removal.Mask.Dispose();
            }
            if (request.Task is AiTaskKind.GenerativeFill or AiTaskKind.RemoveObject or AiTaskKind.Harmonize or AiTaskKind.Relight or AiTaskKind.GenerativeExpand)
            {
                crop = plan.Bounds;
            }
        }
        var nanoMask = nano3 && NanoBanana.HasMaskMode(request.Task) ? mask : null;
        modelBounds = mask != null && (fullMaskInput || nano3 && NanoBanana.HasMaskMode(request.Task) &&
            NanoBanana.UsesFullImage(request.Settings.Values.GetValueOrDefault(NanoBanana.MaskModeSetting) as string))
            ? source.Info.Rect : crop;
        if (request.Task != AiTaskKind.GenerateImage &&
            (request.Task != AiTaskKind.GenerateSvg || source.GetPixelSpan().IndexOfAnyExcept((byte)0) >= 0))
            Images["apiSource"] = Own(Crop(source, modelBounds));
        for (var i = 0; i < inputs.ReferenceImages.Count; i++) Images[$"referenceImage{i + 1}"] = inputs.ReferenceImages[i];
        var desired = (Width: crop.Width, Height: crop.Height);
        if (request.Task == AiTaskKind.GenerateImage) desired = (inputs.CanvasWidth, inputs.CanvasHeight);
        else if (request.Task == AiTaskKind.GenerativeExpand) desired = AiDimensions.FromMaximumSide(request.ExpansionMinimumSide, crop.Width, crop.Height);
        else if (!Convert.ToBoolean(request.Settings.Values.GetValueOrDefault("imageOriginalSize") ?? false) && request.Settings.Width > 0 && request.Settings.Height > 0)
        {
            var scale = Math.Sqrt((double)request.Settings.Width * request.Settings.Height / crop.Width / crop.Height);
            desired = ((int)Math.Round(crop.Width * scale), (int)Math.Round(crop.Height * scale));
        }
        var originalSize = request.Task == AiTaskKind.GenerativeExpand ? request.ExpansionMinimumSide == 0
            : Convert.ToBoolean(request.Settings.Values.GetValueOrDefault("imageOriginalSize") ?? false);
        if (originalSize)
        {
            desired = AiDimensions.OriginalGenerationSize(desired.Width, desired.Height);
            var keepNativeUpload = request.Task == AiTaskKind.ImageEdit && apiModel?.StartsWith("gpt-image-", StringComparison.Ordinal) == true;
            if (planPartnerOutput && !nano3 && !keepNativeUpload && Images.TryGetValue("apiSource", out var input) && (long)input.Width * input.Height < Composa.Model.DocumentLimits.MinimumGenerationPixels)
                Images["apiSource"] = Own(Resize(input, desired.Width, desired.Height));
        }
        DesiredSize = desired;
        if (!planPartnerOutput) return;
        try
        {
            if(nano)
            {
                generationSize=desired;
                if(Images.TryGetValue("apiSource",out var input))
                {
                    var padded = Own(NanoBanana.Pad(input, out nanoContent));
                    if (PixelPerfect.Enabled(request)) PixelPerfectFrame.Extend(padded, nanoContent);
                    Images["apiSource"] = padded;
                    nanoPadded = new(padded.Width, padded.Height);
                    if (nanoMask != null) Images["apiMask"] = Own(BinaryMask(nanoMask, modelBounds, nanoContent.Location, nanoPadded));
                }
                else
                {
                    var ratio=NanoBanana.Ratio(desired.Width,desired.Height);
                    var units=(int)Math.Ceiling(Math.Max((double)desired.Width/ratio.W,(double)desired.Height/ratio.H));
                    nanoPadded=new(ratio.W*units,ratio.H*units);
                    var x=(nanoPadded.Width-desired.Width)/2; var y=(nanoPadded.Height-desired.Height)/2;
                    nanoContent=new(x,y,x+desired.Width,y+desired.Height);
                }
            }
            else if (seedream) generationSize = PartnerNodes.SeedreamSize(desired.Width, desired.Height);
            else generationSize = PartnerImageSize.Plan(desired.Width, desired.Height,
                originalSize ? Composa.Model.DocumentLimits.MinimumGenerationPixels : PartnerImageSize.MinimumPixels);
        }
        catch { Dispose(); throw; }
    }

    internal string NanoResolution(string? model, IReadOnlyList<string>? available = null)
        => NanoBanana.Resolution(request.Settings.Values.GetValueOrDefault("apiQuality")?.ToString(),
            model, nanoPadded.Width, nanoPadded.Height, available);

    public JsonObject Bind(JsonObject graph, EngineProfile engine, IReadOnlyDictionary<string, string> files, long seed,
        IReadOnlyList<string>? availableResolutions = null)
    {
        var result = (JsonObject)graph.DeepClone(); var node = result["gpt"]!["inputs"]!.AsObject();
        if (!nano3) node["model"] = engine.ApiModel;
        node["seed"] = seed % int.MaxValue;
        if (nano)
        {
            if (Images.Count > 14) throw new InvalidOperationException("Nano Banana accepts up to 14 input images, including the source and any mask.");
            var resolution = NanoResolution(engine.ApiModel, availableResolutions);
            var aspect = NanoBanana.Aspect(nanoPadded.Width, nanoPadded.Height);
            if (nano3)
            {
                node["thinking_level"] = NanoBanana.ThinkingLevel(request.Settings.Values.GetValueOrDefault(NanoBanana.ThinkingSetting)?.ToString());
                if (request.Task == AiTaskKind.GenerateSvg)
                    node["resolution"] = NanoBanana.Resolution(request.Settings.Values.GetValueOrDefault("apiQuality")?.ToString(),
                        NanoBanana.Model3, nanoPadded.Width, nanoPadded.Height, availableResolutions ?? GeminiImageProfile.MaskSizes);
                else
                {
                    node["resolution"] = resolution;
                    node["resolution.aspect_ratio"] = aspect;
                    var background = request.Settings.Values.GetValueOrDefault(GeminiImageProfile.BackgroundSetting) as string;
                    node["background"] = request.Task == AiTaskKind.DecomposeImage ? "auto" :
                        GeminiImageProfile.Backgrounds.Contains(background) ? background :
                        request.Task == AiTaskKind.GenerateImage ? "auto" : "opaque";
                }
            }
            else
            {
                node["model.resolution"] = resolution;
                node["model.aspect_ratio"] = aspect;
                node["model.thinking_level"] = "MINIMAL";
            }
        }
        else if (engine.ApiModel == PartnerNodes.Seedream)
        {
            node.Remove("seed");
            node["model.seed"] = seed % int.MaxValue;
            node["model.size_preset"] = "Custom";
            node["model.width"] = generationSize.Width;
            node["model.height"] = generationSize.Height;
            node["model.background"] = request.Task == AiTaskKind.GenerateImage ? "auto" : "opaque";
        }
        else
        {
            node["model.quality"] = request.Settings.Values.GetValueOrDefault("apiQuality")?.ToString() ?? "low";
            node["model.size"] = "Custom";
            node["model.custom_width"] = generationSize.Width;
            node["model.custom_height"] = generationSize.Height;
        }
        // Do not let template image ports or upload enumeration order
        // change source/reference numbering, or accidentally add a mask as a reference.
        var imagePrefix = nano3 ? "images.image_" : "model.images.image_";
        foreach (var key in node.Select(pair => pair.Key).Where(key => key == "model.mask" || key.StartsWith(imagePrefix, StringComparison.Ordinal)).ToArray())
            node.Remove(key);
        var semantics = Images.ContainsKey("apiSource") ? new List<string> { "apiSource" } : [];
        if (Images.ContainsKey("apiMask")) semantics.Add("apiMask");
        semantics.AddRange(Enumerable.Range(1, original.ReferenceImages.Count).Select(index => $"referenceImage{index}"));
        var number = 0;
        foreach (var semantic in semantics)
        {
            var filename = files[semantic];
            var id = "composa_api_image_" + ++number;
            result[id] = Load(filename); node[$"{imagePrefix}{number}"] = new JsonArray(id, 0);
        }
        node["prompt"] = Prompt();
        return result;
    }

    private string Prompt()
    {
        var guidance = request.Prompt.Trim();
        var instruction = request.Task switch
        {
            AiTaskKind.GenerativeFill when request.BlackEditRegion => AiPromptDefaults.Expand,
            AiTaskKind.GenerativeFill => guidance,
            AiTaskKind.Harmonize when blendMask != null => $"Harmonize the object in image 1 with its surrounding scene while preserving identity, silhouette, geometry, pose and important texture. Match scene lighting direction, exposure, white balance, color, contrast, focus and grain. Guidance: {guidance}",
            AiTaskKind.Relight when blendMask != null => $"Relight image 1. Preserve identity, geometry, pose, materials and texture. Apply coherent light direction, shadow softness, exposure and color spill. Lighting request: {guidance}",
            AiTaskKind.GenerativeExpand => AiPromptDefaults.Expand,
            AiTaskKind.DecomposeImage => GeminiImageProfile.DecompositionPrompt(guidance),
            _ => null
        };
        var prompt = instruction == null ? original.Prompt
            : string.Join("\n\n", new[] { instruction, request.AdditionalPrompt.Trim() }.Where(value => value.Length > 0));
        if (Images.ContainsKey("apiMask"))
            prompt += "\n\nImage 2 is a black-and-white mask aligned with image 1. Edit image 1 in the white area. Keep the black area as context and return the whole edited image 1 with the same framing. Any later images are references.";
        if (seedream && request.RegionDelivery == RegionDelivery.Coordinates && request.Regions.Length > 0 &&
            request.Task is AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill)
            return PartnerNodes.SeedreamRegionPrompt(prompt, request.Regions, modelBounds);
        if (PixelPerfect.Enabled(request) && request.Regions.Length > 0)
        {
            var size = Images["apiSource"].Info;
            return new PixelPerfectFrame(nano ? nanoContent : size.Rect, size.Size).Prompt(prompt, request, modelBounds);
        }
        if (request.Task != AiTaskKind.GenerativeFill || request.Regions.Length == 0) return prompt;
        var source = Images["apiSource"];
        return RegionPrompt.MaskedPrompt(prompt, request, modelBounds, nano ? nanoContent : source.Info.Rect,
            new SKSizeI(source.Width, source.Height));
    }

    public SKBitmap Finish(SKBitmap generated)
    {
        if (request.Task == AiTaskKind.GenerateImage)
        {
            return FinishUnmasked(generated);
        }
        var raw = FinishUnmasked(generated);
        if (blendMask == null || request.Task == AiTaskKind.ChangeBackground) return raw;
        using (raw)
        using (var context = request.Task == AiTaskKind.GenerativeExpand ? original.ExpandedContext() : Pixels.Clone(original.ContextImage))
            return AiResultPostprocessor.Constrain(raw, context, blendMask);
    }
    internal SKBitmap? OutputMask()
    {
        return blendMask == null ? null : Pixels.Clone(blendMask);
    }

    internal SKBitmap UnpadNanoBanana(SKBitmap generated) => NanoBanana.Unpad(generated, nanoContent, nanoPadded);

    internal SKBitmap FinishUnmasked(SKBitmap generated, CancellationToken token = default)
    {
        if (nano) generated = UnpadNanoBanana(generated);
        if (request.Task == AiTaskKind.GenerateImage)
        {
            if (nano3) return generated;
            using (generated) return Resize(generated, original.CanvasWidth, original.CanvasHeight);
        }
        using (generated)
        {
            if (request.Task == AiTaskKind.ImageEdit)
            {
                var full = FitCrop(generated);
                if (!PixelPerfect.Enabled(request)) return full;
                try { PixelPerfect.Apply(full, original.ContextImage, crop, token); return full; }
                catch { full.Dispose(); throw; }
            }
            using var window = modelBounds != crop ? CropModelResult(generated) : null;
            using var fitted = FitCrop(window ?? generated);
            var result = PixelPerfect.Enabled(request) ? Pixels.NewColor(original.ContextImage.Width, original.ContextImage.Height)
                : request.Task == AiTaskKind.GenerativeExpand ? original.ExpandedContext() : Pixels.Clone(original.ContextImage);
            Blend(result, fitted, null, crop);
            if (PixelPerfect.Enabled(request))
            {
                try { PixelPerfect.Apply(result, original.ContextImage, crop, token); return result; }
                catch { result.Dispose(); throw; }
            }
            if (blendMask == null) return result;
            using (result)
            using (var context = request.Task == AiTaskKind.GenerativeExpand ? original.ExpandedContext() : Pixels.Clone(original.ContextImage))
                return AiSeamlessFinisher.Match(result, context, blendMask, crop, plan!.SeamWidth,
                    request.Task is not (AiTaskKind.Relight or AiTaskKind.Harmonize or AiTaskKind.ChangeBackground),
                    alignPixels: request.AlignMaskedEdits && request.Task != AiTaskKind.GenerativeExpand,
                    keepGeneratedContext: request.Task == AiTaskKind.GenerativeFill);
        }
    }

    private SKBitmap CropModelResult(SKBitmap generated)
    {
        ValidateProportions(generated, modelBounds.Width, modelBounds.Height);
        var x = generated.Width / (float)modelBounds.Width;
        var y = generated.Height / (float)modelBounds.Height;
        var source = new SKRect((crop.Left - modelBounds.Left) * x, (crop.Top - modelBounds.Top) * y,
            (crop.Right - modelBounds.Left) * x, (crop.Bottom - modelBounds.Top) * y);
        var patch = Pixels.NewColor(crop.Width, crop.Height);
        using var canvas = new SKCanvas(patch);
        canvas.DrawImage(Pixels.ImageOf(generated), source, SKRect.Create(crop.Width, crop.Height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        return patch;
    }

    private static SKBitmap BinaryMask(SKBitmap mask, SKRectI bounds, SKPointI offset, SKSizeI size)
    {
        var result = Pixels.NewColor(size.Width, size.Height);
        result.Erase(SKColors.Black);
        // The mask is a regular RGB reference: opaque white selection and opaque black elsewhere.
        var coverage = mask.GetPixelSpan();
        var output = result.GetPixelSpan();
        for (var y = 0; y < bounds.Height; y++)
        {
            var row = coverage.Slice((bounds.Top + y) * mask.RowBytes + bounds.Left, bounds.Width);
            var destination = output.Slice((offset.Y + y) * result.RowBytes + offset.X * 4, bounds.Width * 4);
            for (var x = 0; x < row.Length; x++)
                if (row[x] != 0) destination.Slice(x * 4, 4).Fill(byte.MaxValue);
        }
        Pixels.Invalidate(result);
        return result;
    }

    private SKBitmap FitCrop(SKBitmap generated)
    {
        if (request.Task is not (AiTaskKind.ImageEdit or AiTaskKind.GenerativeFill)) return Resize(generated, crop.Width, crop.Height);
        ValidateProportions(generated, crop.Width, crop.Height);
        return AiSeamlessFinisher.FitEdit(generated, original.ContextImage, crop, blendMask, align: false);
    }

    private SKBitmap Own(SKBitmap bitmap) { owned.Add(bitmap); return bitmap; }
    private static JsonObject Load(string filename) => new() { ["class_type"] = "LoadImage", ["inputs"] = new JsonObject { ["image"] = filename } };
    private static SKBitmap Crop(SKBitmap source, SKRectI bounds)
    {
        var result = source.ColorType == SKColorType.Alpha8 ? Pixels.NewMask(bounds.Width, bounds.Height) : Pixels.NewColor(bounds.Width, bounds.Height);
        using var canvas = new SKCanvas(result); canvas.DrawImage(Pixels.ImageOf(source), -bounds.Left, -bounds.Top); return result;
    }
    private static SKBitmap Resize(SKBitmap source, int width, int height)
    {
        if (source.Width == width && source.Height == height) return Pixels.Clone(source);
        ValidateProportions(source, width, height);
        var result = Pixels.NewColor(width, height); using var canvas = new SKCanvas(result);
        canvas.DrawImage(Pixels.ImageOf(source), SKRect.Create(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell)); return result;
    }

    private static void ValidateProportions(SKBitmap source, int width, int height)
    {
        var mismatch = Math.Abs((double)source.Width / source.Height / ((double)width / height) - 1);
        if (mismatch > 0.025) throw new InvalidDataException($"The image model returned {source.Width} × {source.Height} with different proportions from {width} × {height}. Refusing to stretch or misalign it with the mask; no edit was applied.");
    }
    private static unsafe void Blend(SKBitmap destination, SKBitmap image, SKBitmap? mask, SKRectI bounds)
    {
        var target = (byte*)destination.GetPixels(); var source = (byte*)image.GetPixels(); var coverage = mask == null ? null : (byte*)mask.GetPixels();
        for (var y = bounds.Top; y < bounds.Bottom; y++)
        for (var x = bounds.Left; x < bounds.Right; x++)
        {
            var amount = coverage == null ? 255 : coverage[(long)y * mask!.RowBytes + x];
            for (var c = 0; c < 4; c++)
            {
                var offset = (long)y * destination.RowBytes + x * 4 + c;
                target[offset] = (byte)((target[offset] * (255 - amount) + source[(long)(y - bounds.Top) * image.RowBytes + (x - bounds.Left) * 4 + c] * amount + 127) / 255);
            }
        }
        Pixels.Invalidate(destination);
    }
    public void Dispose() { foreach (var bitmap in owned) bitmap.Dispose(); }
}
