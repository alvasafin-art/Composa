using Composa.AI;
using Composa.Editing;
using Composa.IO;
using Composa.Model;

using SkiaSharp;

namespace Composa.App.AI;

internal sealed class AiOperationUnavailableException(string message) : InvalidOperationException(message)
{
    internal static AiOperationUnavailableException Comfy(AiTaskKind task, IReadOnlyList<string> missing) =>
        new(string.Format(Locale.T("Nano Banana 3 cannot run {0} on this ComfyUI server. Missing nodes — {1}. Update ComfyUI or choose a different connection."),
            Locale.T(task.DisplayName()), string.Join(", ", missing)));

    internal static AiOperationUnavailableException Provider(string provider, string model, AiTaskKind task) =>
        new(string.Format(Locale.T("{0} does not offer {1} for {2} on this connection. Choose a different model or connection."),
            provider, Locale.T(task.DisplayName()), model));
}

public sealed partial class AiTaskService
{
    private static async Task<ComfyServerCapabilities> ReadNanoBananaComfyCapabilities(IComfyConnection client, CancellationToken token)
    {
        try { return await client.ReadCapabilitiesAsync(token); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException)
        {
            throw new AiOperationUnavailableException(Locale.T("Could not check Nano Banana 3 on ComfyUI. Check the connection and try again."));
        }
    }

    private static async Task ApplyNanoBananaSvg(EditorSession target, byte[] svg, List<SKBitmap> previews,
        Func<bool>? targetAvailable, Guid? artboard, CancellationToken token)
    {
        using var source = new MemoryStream(svg, writable: false);
        var budget = DocumentLimits.DocumentPixelBudget - target.Document.RasterPixels();
        var content = await Task.Run(() => SvgImporter.ReadVectors(source, budget), token);
        var borrowedPreview = content == null;
        if (content == null)
        {
            var preview = previews.FirstOrDefault() ?? throw new InvalidDataException("The provider returned an SVG without a usable preview.");
            content = new Document(preview.Width, preview.Height);
            content.Layers.Add(Layer.Raster("SVG preview", preview));
        }
        try
        {
            await WaitForResultTargetAsync(target, targetAvailable, token, artboard);
            target.PlaceSmartObject(content, "Nano Banana 3 SVG", originalSvg: svg);
        }
        catch
        {
            if (!borrowedPreview)
                foreach (var pixels in content.AllLayers().Select(layer => layer.Pixels).OfType<SKBitmap>())
                    pixels.Dispose();
            throw;
        }
        foreach (var image in previews.Skip(borrowedPreview ? 1 : 0)) image.Dispose();
        previews.Clear();
    }

    private static void InsertNanoBananaLayers(EditorSession target, List<SKBitmap> images, SKRectI bounds)
    {
        if (images.Count < 2) throw new InvalidDataException("The provider returned a single image instead of separate layers.");
        if (images.Any(image => image.Info.Size != images[0].Info.Size))
            throw new InvalidDataException("The provider returned layers with different canvas sizes.");
        var depthScale = target.Document.Depth == ColorDepth.Sixteen ? 4 : 1;
        var pixels = images.Sum(image => (long)image.Width * image.Height * depthScale);
        if (target.Document.RasterPixels() + pixels > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException("The generated layers exceed the document's raster budget.");
        var frame = Fit(images[0], bounds);
        var placement = new SKRect(frame.Left, frame.Top, frame.Right, frame.Bottom);
        // Composa stores frontmost layers first. The API sends background first.
        var layers = images.Select((image, index) =>
            new AiOutput(index == 0 ? "Background" : $"Layer {index}", image, Bounds: placement)).Reverse().ToList();
        target.InsertAiOutput(AiTaskKind.DecomposeImage, layers, group: true);
        images.Clear();
    }
}
