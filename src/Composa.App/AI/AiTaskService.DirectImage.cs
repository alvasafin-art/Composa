using Composa.AI;
using Composa.Editing;
using Composa.Model;
using Composa.IO;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.AI;

public sealed partial class AiTaskService
{
    internal (DirectImageGenerator Generator, ImageApiRate Rate)? LastDirectImageCharge { get; private set; }

    internal async Task<bool> RunDirectImageAsync(IEditorCommandService editor, DirectImageGenerator generator, AiTaskRequest request,
        Func<bool> targetAvailable, CancellationToken cancellationToken = default, Func<bool>? expansionFrameUnchanged = null,
        bool allowTransaction = false)
    {
        if (running != null) throw new InvalidOperationException("Another AI operation is already running.");
        if (request.Task == AiTaskKind.MatchToScene && request.Scene.MatchMode == SceneMatchMode.ToneAndColor)
        {
            await RunAsync(editor, request, cancellationToken);
            return false;
        }
        var selectionTask = request.Task is AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject;
        var upscale = request.Task == AiTaskKind.Upscale;
        var decompose = request.Task == AiTaskKind.DecomposeImage;
        var svg = request.Task == AiTaskKind.GenerateSvg;
        var utility = selectionTask || upscale;
        if (utility)
        {
            if (editor.Session.Selection is { } empty && SelectionMask.IsEmpty(empty) && request.SelectionRegion == null)
                throw new InvalidOperationException("The selection is empty.");
            generator = generator with { Task = upscale ? AiTaskKind.Upscale : AiTaskKind.ObjectSelection };
            request = request with { Task = generator.Task, ReferenceImages = [], ReferenceImage = null,
                Settings = request.Settings with { Variants = 1 } };
        }
        var unavailable = generator.Availability(request.Task, request.ReferenceImages.Count + (request.ReferenceImage == null ? 0 : 1));
        if (unavailable != null) throw new InvalidOperationException(unavailable);
        if (request.Settings.Variants is < 1 or > 3) throw new ArgumentException("Choose one, two or three variants.");
        var target = editor.Session;
        var artboard = target.ActiveArtboard?.Id;
        if (target.IsInteracting) throw new InvalidOperationException("Finish the current interaction before running AI.");
        request = PrepareRequest(target, request);
        var pixelPerfect = PixelPerfect.Enabled(request);
        if (!pixelPerfect) request = PrepareGenericCoordinates(target, request);
        var initialState = target.History.CurrentId;
        var initialLayer = target.Document.ActiveLayerId;
        var bounds = target.Document.Bounds;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        running = linked;
        LastDirectImageCharge = null;
        var charges = new List<ImageApiRate>();
        void ReportCharge(ImageApiRate charge)
        {
            charges.Add(charge);
            LastDirectImageCharge = (generator, charge);
        }
        var remaining = new List<SKBitmap>();
        byte[]? svgSource = null;
        SKRectI decompositionContent = default;
        SKSizeI decompositionFrame = default;
        DirectCapabilityRoute? nanoRoute = null;
        try
        {
            if (request.Task is AiTaskKind.MatchToScene or AiTaskKind.Harmonize or AiTaskKind.Relight or AiTaskKind.ChangeBackground)
            {
                await RunDirectSceneAsync(editor, generator, request, targetAvailable, initialState, initialLayer, linked, ReportCharge);
                return false;
            }
            if (generator.IsNanoBanana3 && GeminiImageProfile.IsSpecialOperation(request.Task))
            {
                nanoRoute = DirectCapabilityConnection(generator)
                    ?? throw new AiOperationUnavailableException(Locale.T("Add the image API key in AI Settings → Image generation."));
                var verification = VerifyNanoBananaDirect(nanoRoute, request.Task, linked.Token);
                if (!verification.IsCompleted)
                {
                    Operation = new() { Status = AiOperationStatus.Queued, Stage = "Checking provider support…" };
                    StateChanged?.Invoke();
                }
                await verification;
                EnsureTargetAvailable(targetAvailable, linked.Token);
            }
            var expand = request.Task == AiTaskKind.GenerativeExpand;
            var remove = request.Task == AiTaskKind.RemoveObject;
            var fill = request.Task == AiTaskKind.GenerativeFill;
            var edit = request.Task == AiTaskKind.ImageEdit || fill || remove || expand;
            if (fill && (target.Selection == null || SelectionMask.IsEmpty(target.Selection)))
                throw new InvalidOperationException("Make a selection first.");
            using var selection = fill ? Pixels.Clone(target.Selection!) : null;
            var hasReferences = request.ReferenceImages.Count > 0 || request.ReferenceImage != null;
            Operation = new() { Status = AiOperationStatus.Queued, Stage = "Preparing inputs" };
            StateChanged?.Invoke();
            var inputRequest = decompose || svg ? request with { Task = AiTaskKind.ImageEdit } : request;
            using var prepared = edit || utility || hasReferences || decompose || svg
                ? await PrepareInputsAsync(target, inputRequest, generator.ReferenceLimit(request.Task), linked.Token) : null;
            if (expand && request.ExpansionMode == AiExpansionMode.MaskedRegion && SelectionMask.IsEmpty(prepared!.PreprocessedMask!))
                throw new InvalidOperationException("No empty canvas in the target area. Extend Crop, expose transparent space, or choose Whole image.");
            var modelMask = expand && request.ExpansionMode == AiExpansionMode.MaskedRegion ? prepared!.PreprocessedMask
                : remove ? prepared!.PreprocessedMask : selection;
            using var editInputs = edit ? await Task.Run(() => new DirectImageEdit(prepared!, request, generator), linked.Token) : null;
            using var expansionMask = expand ? editInputs!.OutputMask() : null;
            var outputMask = expand ? expansionMask : remove ? prepared!.OutputMask : selection;
            DirectImageFiles? files = null;
            var prompt = prepared?.Prompt ?? request.Prompt;
            if (editInputs != null)
            {
                prompt = editInputs.RegionPromptFor(prompt, request);
                var nativeMask = modelMask != null && (generator.UsesNativeMask || generator.IsGemini && fill);
                files = await Task.Run(() => editInputs.Encode(prepared!, modelMask, nativeMask, linked.Token), linked.Token);
                prompt = "Edit the first image. Preserve its framing, proportions and unchanged details. "
                    + (hasReferences ? "Use the following reference images as guidance. " : "")
                    + (modelMask != null ? nativeMask ? "Edit the area indicated by the mask. "
                        : "The last image is the edit mask. Edit only its white region in the first image. " : "") + prompt;
            }
            else if (prepared != null)
            {
                files = await Task.Run(() => new DirectImageFiles(prepared.ReferenceImages.Select(image =>
                {
                    linked.Token.ThrowIfCancellationRequested();
                    return DirectImageEdit.EncodePng(image);
                }).ToArray()), linked.Token);
                prompt = "Use the attached images as visual references for the new image. " + prompt;
            }
            if (decompose)
            {
                files = new([await Task.Run(() =>
                {
                    using var padded = NanoBanana.Pad(prepared!.SourceImage, out decompositionContent);
                    decompositionFrame = new(padded.Width, padded.Height);
                    return DirectImageEdit.EncodePng(padded);
                }, linked.Token)]);
                prompt = GeminiImageProfile.DecompositionPrompt(request.Prompt);
            }
            if (svg)
            {
                var images = files?.Images.ToList() ?? [];
                if (prepared!.SourceImage.GetPixelSpan().IndexOfAnyExcept((byte)0) >= 0)
                    images.Insert(0, await Task.Run(() => DirectImageEdit.EncodePng(prepared.SourceImage), linked.Token));
                files = new(images);
                prompt = request.Prompt;
            }
            var generationSettings = editInputs?.ResolutionSettings(generator, request.Settings.Values, files?.Mask != null)
                ?? request.Settings.Values;
            if (upscale && generator.IsGemini &&
                NanoBanana.IsAutoResolution(generationSettings.GetValueOrDefault("apiQuality") as string))
                generationSettings = new Dictionary<string, object?>(generationSettings)
                {
                    ["apiQuality"] = request.Settings.UpscaleFactor == 4 ? "4K" : "2K"
                };
            var variants = decompose || svg || utility ? 1 : request.Settings.Variants;
            var stage = utility ? generator.Label : generator.Route switch
            {
                ImageGenerationRoute.LocalCodex => "Generating through Codex CLI…",
                ImageGenerationRoute.RemoteCodex => "Generating through Codex CLI on the ComfyUI server…",
                _ => "Generating through the image API…"
            };
            var outputPixels = 0L;
            var maskPixels = outputMask == null ? 0L : (long)outputMask.Width * outputMask.Height;
            for (var i = 0; i < variants; i++)
            {
                EnsureTargetAvailable(targetAvailable, linked.Token);
                Operation = new() { Status = AiOperationStatus.Running, Stage = variants == 1 ? stage : $"{i + 1}/{variants} · {stage}" };
                StateChanged?.Invoke();
                if (generator.IsGemini && !selectionTask)
                {
                    if (upscale) files = new([await Task.Run(() => DirectImageEdit.EncodePng(prepared!.SourceImage), linked.Token)]);
                    var width = upscale ? prepared!.SourceImage.Width :
                        editInputs?.Width ?? (decompose ? decompositionFrame.Width : request.Settings.Width);
                    var height = upscale ? prepared!.SourceImage.Height :
                        editInputs?.Height ?? (decompose ? decompositionFrame.Height : request.Settings.Height);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(6));
                    using var output = await TrackTransfer(linked, progress => generator.RunGeminiAsync(request.Task, prompt,
                        width, height, files, generator.HasGeminiProfile || nanoRoute != null ? generationSettings : null,
                        timeout.Token, progress, draftKey: nanoRoute?.Credential, transport: nanoRoute?.Transport));
                    svgSource = output.Svg;
                    if (svg && svgSource == null) throw new InvalidDataException("Gemini returned no editable SVG.");
                    while (output.Images.Count != 0)
                    {
                        var generated = output.TakeFirst();
                        if (decompose) generated = NanoBanana.Unpad(generated, decompositionContent, decompositionFrame);
                        if (editInputs != null) generated = await Task.Run(() => editInputs.Finish(generated, linked.Token));
                        if (remove && prepared!.SelectionMask is { } geminiRemoval)
                        {
                            using var unmatched = generated;
                            generated = await Task.Run(() => AiResultPostprocessor.MatchRemoval(unmatched, prepared.ContextImage, geminiRemoval, prepared.Seed));
                        }
                        remaining.Add(generated);
                        outputPixels += (long)generated.Width * generated.Height;
                    }
                    if (!utility && outputPixels + maskPixels * remaining.Count > DocumentLimits.DocumentPixelBudget)
                        throw new InvalidOperationException("These variants exceed the document's raster budget.");
                    continue;
                }
                SKBitmap image;
                if (utility)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    try
                    {
                        image = await TrackTransfer(linked, progress => Task.Run(() => upscale
                            ? DirectImageUtilities.UpscaleAsync(generator, prepared!.SourceImage, request.Settings.UpscaleFactor, timeout.Token, ReportCharge, progress)
                            : DirectImageUtilities.SelectAsync(generator, prepared!.SourceImage, timeout.Token, progress), timeout.Token));
                    }
                    catch (OperationCanceledException) when (!linked.IsCancellationRequested)
                    { throw new InvalidOperationException("The selected AI operation timed out."); }
                }
                else
                {
                    image = await TrackTransfer(linked, progress => generator.GenerateAsync(prompt, editInputs?.Width ?? request.Settings.Width,
                        editInputs?.Height ?? request.Settings.Height, linked.Token, files: files, onCharge: ReportCharge, edit: edit,
                        progress: progress, settings: generationSettings));
                    if (editInputs != null) image = await Task.Run(() => editInputs.Finish(image, linked.Token));
                    if (remove && prepared!.SelectionMask is { } removal)
                    {
                        using var unmatched = image;
                        image = await Task.Run(() => AiResultPostprocessor.MatchRemoval(unmatched, prepared.ContextImage, removal, prepared.Seed));
                    }
                }
                remaining.Add(image);
                outputPixels += (long)image.Width * image.Height;
                if (!utility && outputPixels + maskPixels * remaining.Count > DocumentLimits.DocumentPixelBudget)
                    throw new InvalidOperationException("These variants exceed the document's raster budget.");
            }
            var mode = selectionTask ? AiOutputMode.Selection : outputMask != null ? AiOutputMode.NewLayerWithMask : AiOutputMode.NewLayer;
            if (decompose && remaining.Count < 2)
                throw new InvalidDataException("Gemini returned a single image instead of separate layers.");
            var placement = svg ? bounds : upscale ? prepared!.TargetBounds : edit || selectionTask ? bounds : Fit(remaining[0], bounds);
            Operation = Operation! with { Stage = "Applying result", Value = null, Maximum = null, TransferBytes = null };
            StateChanged?.Invoke();
            if (!pixelPerfect) await WaitForResultTargetAsync(target, targetAvailable, linked.Token, artboard, allowTransaction);
            var depthScale = target.Document.Depth == ColorDepth.Sixteen ? 4 : 1;
            if (!utility && !pixelPerfect && target.Document.RasterPixels() + outputPixels * depthScale + maskPixels * variants > DocumentLimits.DocumentPixelBudget)
                throw new InvalidOperationException("These variants exceed the document's raster budget.");
            var layerOnly = ResultNeedsSeparateLayer(target, initialState, initialLayer, mode);
            var hasExpansionFrame = expand && prepared?.ExpansionBounds != null;
            layerOnly |= hasExpansionFrame && expansionFrameUnchanged?.Invoke() == false;
            if (svg)
                await ApplyNanoBananaSvg(target, svgSource!, remaining, targetAvailable, artboard, linked.Token);
            else if (decompose)
                InsertNanoBananaLayers(target, remaining, bounds);
            else if (pixelPerfect)
            {
                await ApplyPixelPerfectLayersAsync(target, request.Task, mode, remaining, prepared!, outputIsComposited: false,
                    variants: variants > 1 || request.CollectVariants, appendTo: layerOnly ? null : request.AppendToVariants,
                    localOutputMask: outputMask, targetAvailable, artboard, linked.Token);
                remaining.Clear();
            }
            else
            {
                Insert(editor, request.Task, mode, remaining, placement, inputs: prepared, variants: remaining.Count > 1 || request.CollectVariants,
                    appendTo: request.AppendToVariants, localOutputMask: outputMask, upscaleLayerOnly: request.Settings.UpscaleLayerOnly, layerOnly: layerOnly, preserveUpscalePixels: upscale && generator.IsGemini);
                remaining.Clear();
            }
            var total = charges.Count == variants && charges.All(rate => rate.Currency == charges[0].Currency)
                ? new ImageApiRate(charges.Sum(rate => rate.Minimum), charges.Sum(rate => rate.Maximum), charges[0].Currency).Label : null;
            Operation = new() { Status = AiOperationStatus.Completed, Stage = "Completed", DirectCharge = total };
            StateChanged?.Invoke();
            return hasExpansionFrame && !layerOnly;
        }
        catch (OperationCanceledException)
        {
            Operation = new() { Status = AiOperationStatus.Cancelled, Stage = "Cancelled" };
            StateChanged?.Invoke();
            throw;
        }
        catch (AiProviderRejectedException error) when (nanoRoute != null)
        {
            if (error.CapabilityUnavailable)
                _ = ObserveNanoBananaCheck(() => NanoBananaCache.RefreshAfterRejectionAsync(nanoRoute.Key, request.Task, nanoRoute.Probe));
            Operation = new() { Status = AiOperationStatus.Failed, Stage = "Failed", Error = error.Message };
            StateChanged?.Invoke();
            throw new AiOperationUnavailableException(error.Message);
        }
        catch (Exception error)
        {
            Operation = new() { Status = AiOperationStatus.Failed, Stage = "Failed", Error = error.Message };
            StateChanged?.Invoke();
            throw;
        }
        finally
        {
            foreach (var image in remaining) image.Dispose();
            if (ReferenceEquals(running, linked)) running = null;
        }
    }

    private static SKRectI Fit(SKBitmap image, SKRectI bounds)
    {
        var scale = Math.Min((double)bounds.Width / image.Width, (double)bounds.Height / image.Height);
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        return SKRectI.Create(bounds.Left + (bounds.Width - width) / 2, bounds.Top + (bounds.Height - height) / 2, width, height);
    }
}
