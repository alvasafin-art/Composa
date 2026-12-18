using System.Net;
using Composa.AI;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.AI;

internal sealed class AiProviderRejectedException(string message, bool capabilityUnavailable) : InvalidOperationException(message)
{
    internal bool CapabilityUnavailable { get; } = capabilityUnavailable;
}

internal static class NanoBananaProviderErrors
{
    internal static bool GeminiCapabilityUnavailable(HttpStatusCode status, string? detail)
    {
        if (status is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) return true;
        return status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity &&
            detail != null && MentionsCapability(detail) && DeniesCapability(detail);
    }

    internal static bool ComfyCapabilityUnavailable(Exception error)
    {
        if (error is HttpRequestException { StatusCode: { } status } &&
            (status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500))
            return false;

        var message = error.Message;
        if (Has(message, "quota") || Has(message, "rate limit") || Has(message, "temporarily")) return false;
        if (Has(message, "missing_node_type")) return true;
        return NanoBananaCapabilities.ComfyNodes.Any(node => Has(message, node)) &&
            (DeniesCapability(message) || Has(message, "missing") || Has(message, "not installed") ||
             Has(message, "not registered") || Has(message, "does not exist"));
    }

    private static bool MentionsCapability(string message) =>
        Has(message, "model") || Has(message, "operation") || Has(message, "task") ||
        Has(message, "SVG") || Has(message, "upscale") || Has(message, "decomposition");

    private static bool DeniesCapability(string message) =>
        !Has(message, "temporarily") && !Has(message, "quota") && !Has(message, "rate limit") &&
        (Has(message, "not supported") || Has(message, "unsupported") || Has(message, "does not support") ||
         Has(message, "not available") || Has(message, "unavailable") || Has(message, "not found"));

    private static bool Has(string text, string fragment) => text.Contains(fragment, StringComparison.OrdinalIgnoreCase);
}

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
    internal NanoBananaCapabilityCache NanoBananaCache { get; init; } = NanoBananaCapabilityCache.ForApp();
    internal HttpClient? NanoBananaTransport { get; init; }


    private sealed record ComfyCapabilityRoute(ComfyServerAddress Address, string? Credential)
    {
        internal string Key => NanoBananaCapabilityCache.Key("ComfyUI", Address.ToString(), NanoBanana.Model3, Credential);
    }

    private sealed record DirectCapabilityRoute(DirectImageApi Api, string Model, string Credential, HttpClient? Transport)
    {
        internal string Name => Api.Provider == ImageApiProvider.Gemini ? "Google Gemini" :
            Api.Provider == ImageApiProvider.OpenRouter ? "OpenRouter" : Api.Protocol;
        internal string Key => NanoBananaCapabilityCache.Key(Api.Provider.ToString(), Api.CredentialEndpoint.AbsoluteUri, Model, Credential);
        internal async Task<NanoBananaCapabilities> Probe(CancellationToken token) =>
            new(default, await NanoBananaApiCapabilities.ReadAsync(Api, Model, Credential, token, Transport));
    }

    private ComfyCapabilityRoute ComfyCapabilityConnection(ComfyServerAddress address) =>
        new(address, address.IsCloud ? Credential : null);

    private DirectCapabilityRoute? DirectCapabilityConnection(DirectImageGenerator generator)
    {
        if (!generator.IsNanoBanana3) return null;
        var api = generator.Api;
        var key = DirectImageGenerator.ReadKey(api.CredentialEndpoint);
        return string.IsNullOrWhiteSpace(key) ? null : new(api, generator.Model, key.Trim(), NanoBananaTransport);
    }

    private static NanoBananaCapabilities NanoBananaComfySnapshot(ComfyServerCapabilities capabilities)
    {
        var nodes = capabilities.NodeTypes.Where(NanoBananaCapabilities.ComfyNodes.Contains).ToHashSet(StringComparer.Ordinal);
        var snapshot = new ComfyServerCapabilities
        {
            Version = capabilities.Version,
            NodeTypes = nodes,
            NodeDefinitions = capabilities.NodeDefinitions.Where(entry => nodes.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
            ModelChoices = capabilities.ModelChoices.Where(entry => nodes.Contains(entry.Key.Split('.')[0]))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
        };
        return new(default, false, snapshot);
    }

    private async Task<NanoBananaCapabilities> ProbeNanoBananaComfy(ComfyCapabilityRoute route, CancellationToken token)
    {
        using var client = Client(route.Address.ToString());
        if (client is ComfyClient transport) transport.Credential = () => route.Credential;
        return NanoBananaComfySnapshot(await client.ReadCapabilitiesAsync(token).ConfigureAwait(false));
    }

    private async Task<ComfyServerCapabilities> ReadNanoBananaComfyCapabilities(ComfyCapabilityRoute route, AiTaskKind task, CancellationToken token)
    {
        try
        {
            var snapshot = await NanoBananaCache.GetAsync(route.Key, deadline => ProbeNanoBananaComfy(route, deadline), token, task);
            if (snapshot.Rejected.ContainsKey(task))
                throw AiOperationUnavailableException.Provider("ComfyUI", "Nano Banana 3", task);
            return snapshot.Comfy ?? throw new InvalidDataException("The cached ComfyUI capability catalog is missing.");
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException)
        {
            throw new AiOperationUnavailableException(Locale.T("Could not check Nano Banana 3 on ComfyUI. Check the connection and try again."));
        }
    }

    private async Task VerifyNanoBananaDirect(DirectCapabilityRoute route, AiTaskKind task, CancellationToken token)
    {
        try
        {
            if (!(await NanoBananaCache.GetAsync(route.Key, route.Probe, token, task)).Supports(task))
                throw AiOperationUnavailableException.Provider(route.Name, route.Model, task);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            throw new AiOperationUnavailableException(string.Format(Locale.T("Could not check {0} on {1}. Check the connection and try again."),
                Locale.T(task.DisplayName()), route.Name));
        }
    }

    internal async Task WarmNanoBananaConnectionsAsync(IEnumerable<DirectImageGenerator> direct, bool comfy)
    {
        var checks = new List<Task>();
        if (comfy)
            checks.Add(ObserveNanoBananaCheck(async () =>
            {
                var route = ComfyCapabilityConnection(ComfyServerAddress.Parse(serverUrl()));
                if (!route.Address.IsCloud || !string.IsNullOrWhiteSpace(route.Credential))
                    await NanoBananaCache.GetAsync(route.Key, token => ProbeNanoBananaComfy(route, token)).ConfigureAwait(false);
            }));
        foreach (var generator in direct)
            checks.Add(ObserveNanoBananaCheck(async () =>
            {
                if (DirectCapabilityConnection(generator) is { } route)
                    await NanoBananaCache.GetAsync(route.Key, route.Probe).ConfigureAwait(false);
            }));
        await Task.WhenAll(checks).ConfigureAwait(false);
    }

    private static async Task ObserveNanoBananaCheck(Func<Task> check)
    {
        try { await check().ConfigureAwait(false); }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException or
            UnauthorizedAccessException or FormatException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or OperationCanceledException)
        {
            // A launch will report the current failure if no cached result is available.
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
