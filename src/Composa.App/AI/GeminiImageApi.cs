using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Composa.AI;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.AI;

internal static class GeminiImageProfile
{
    internal const string Host = "generativelanguage.googleapis.com";
    internal const string EngineId = "gemini-direct-nano-banana-3";
    internal const string OpenRouterEngineId = "openrouter-nano-banana-3";
    internal const string PolzaEngineId = "polza-nano-banana-3";
    internal const string GatewayModel = "google/" + NanoBanana.Model3;
    internal const string BackgroundSetting = "nanoBananaBackground";
    internal const string WebSearchSetting = "geminiWebSearch";
    internal const string ImageSearchSetting = "geminiImageSearch";
    internal static readonly string[] Backgrounds = ["auto", "opaque", "transparent"];
    internal static readonly string[] UpscaleSizes = ["2K", "4K", "8K"];
    internal static readonly string[] MaskSizes = ["1K", "2K"];

    internal static IReadOnlyList<string> AvailableUpscaleSizes(int width, int height) =>
        Math.Max(width, height) >= 4096 || ((width + 31L) / 32) * ((height + 31L) / 32) > 2048
            ? UpscaleSizes : UpscaleSizes[..2];

    internal static bool Matches(string address, string model) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && IsNativeAddress(uri) &&
        model == NanoBanana.Model3;

    internal static bool IsHost(Uri uri) => uri.IdnHost.Equals(Host, StringComparison.OrdinalIgnoreCase);
    internal static bool IsNativeAddress(Uri uri) => IsHost(uri) &&
        !uri.AbsolutePath.Split('/').Contains("openai", StringComparer.OrdinalIgnoreCase);

    internal static string DecompositionPrompt(string prompt) =>
        "Decompose this image into 3 to 6 separate full-canvas PNG layers. Return the reconstructed background first, then isolated foreground elements on transparent layers in stacking order. Preserve the position, scale and framing of every element. " + prompt;

    internal static bool IsSpecialOperation(AiTaskKind task) => task == AiTaskKind.Upscale || IsLayered(task);

    internal static bool IsLayered(AiTaskKind task) =>
        task is AiTaskKind.DecomposeImage or AiTaskKind.GenerateSvg;

    internal static string? GatewayEngineId(ImageApiProvider provider) => provider switch
    {
        ImageApiProvider.OpenRouter => OpenRouterEngineId,
        ImageApiProvider.Polza => PolzaEngineId,
        _ => null
    };

    internal static bool IsGatewayEngine(string? engineId) => engineId is OpenRouterEngineId or PolzaEngineId;
}

internal sealed class GeminiImageResult : IDisposable
{
    internal List<SKBitmap> Images { get; } = [];
    internal byte[]? Svg { get; set; }

    internal SKBitmap TakeFirst()
    {
        if (Images.Count == 0) throw new InvalidDataException("Gemini returned no image.");
        var first = Images[0];
        Images.RemoveAt(0);
        return first;
    }

    public void Dispose()
    {
        foreach (var image in Images) image.Dispose();
        Images.Clear();
    }
}

internal static class GeminiImageApi
{
    internal static readonly Uri Endpoint = new($"https://{GeminiImageProfile.Host}/v1beta/interactions");
    internal static readonly Uri Models = new($"https://{GeminiImageProfile.Host}/v1beta/models?pageSize=1000");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(6), MaxResponseContentBufferSize = 256 * 1024 * 1024
    };

    internal static JsonObject CreateRequest(string model, AiTaskKind task, string prompt, int width, int height,
        DirectImageFiles? files, IReadOnlyDictionary<string, object?>? settings)
    {
        var upscale = task == AiTaskKind.Upscale;
        var svg = task == AiTaskKind.GenerateSvg;
        var layers = task == AiTaskKind.DecomposeImage;
        var masked = files?.Mask != null;
        var resolution = settings?.GetValueOrDefault("apiQuality") as string;
        var input = new JsonArray();
        if (!upscale) input.Add(new JsonObject { ["type"] = "text", ["text"] = prompt });
        if (files is { Images.Count: > 0 })
        {
            input.Add(Image(files.Images[0], files.Mask == null ? null : "base_image"));
            if (files.Mask != null) input.Add(Image(files.Mask, "mask"));
            foreach (var reference in files.Images.Skip(1)) input.Add(Image(reference));
        }

        var available = upscale ? GeminiImageProfile.AvailableUpscaleSizes(width, height) :
            masked || svg ? GeminiImageProfile.MaskSizes : null;
        if (available != null && !NanoBanana.IsAutoResolution(resolution) && !available.Contains(resolution))
            resolution = "2K";
        var output = new JsonObject
        {
            ["type"] = "image",
            ["mime_type"] = "image/png",
            ["image_size"] = NanoBanana.Resolution(resolution, model, width, height, available)
        };
        var config = new JsonObject();
        if (upscale) config["image_config"] = new JsonObject { ["task"] = "upscale" };
        else
        {
            config["thinking_level"] = NanoBanana.ThinkingLevel(settings?.GetValueOrDefault(NanoBanana.ThinkingSetting) as string)
                .ToLowerInvariant();
            if (svg) config["image_config"] = new JsonObject { ["task"] = "svg_layering" };
            else if (!masked && width > 0 && height > 0) output["aspect_ratio"] = NanoBanana.Aspect(width, height);
            if (!svg)
            {
                var background = settings?.GetValueOrDefault(GeminiImageProfile.BackgroundSetting) as string;
                output["background"] = layers || !GeminiImageProfile.Backgrounds.Contains(background) ? "auto" : background;
            }
        }
        var request = new JsonObject
        {
            ["model"] = model, ["input"] = input, ["generation_config"] = config, ["response_format"] = output
        };
        if (svg) request["response_modalities"] = new JsonArray("text", "image");
        var searches = new JsonArray();
        if (settings?.GetValueOrDefault(GeminiImageProfile.WebSearchSetting) is true) searches.Add("web_search");
        if (settings?.GetValueOrDefault(GeminiImageProfile.ImageSearchSetting) is true) searches.Add("image_search");
        if (!upscale && !svg && files?.Mask == null && searches.Count > 0)
            request["tools"] = new JsonArray(new JsonObject { ["type"] = "google_search", ["search_types"] = searches });
        return request;
    }

    private static JsonObject Image(byte[] bytes, string? role = null)
    {
        var part = new JsonObject { ["type"] = "image", ["mime_type"] = "image/png", ["data"] = Convert.ToBase64String(bytes) };
        if (role != null)
            part["annotations"] = new JsonArray(new JsonObject { ["type"] = "image_metadata", ["reference_type"] = role });
        return part;
    }

    internal static async Task<GeminiImageResult> SendAsync(string key, string model, AiTaskKind task, string prompt,
        int width, int height, DirectImageFiles? files, IReadOnlyDictionary<string, object?>? settings,
        CancellationToken token, IProgress<TransferProgress>? progress = null, HttpClient? transport = null)
    {
        var body = JsonContent.Create(CreateRequest(model, task, prompt, width, height, files, settings));
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = progress == null ? body : new MeasuredHttpContent(body, progress, "Waiting for Gemini…")
        };
        request.Headers.Add("x-goog-api-key", key);
        request.Headers.Add("Api-Revision", "2026-05-20");
        using var response = await (transport ?? Client).SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            string? detail = null;
            try
            {
                using var failure = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token);
                if (failure?.RootElement.ValueKind == JsonValueKind.Object &&
                    failure.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    detail = message.GetString()?.Replace(key, "[redacted]", StringComparison.Ordinal);
            }
            catch (JsonException) { }
            var reason = $"Gemini API ({(int)response.StatusCode}): {detail ?? response.ReasonPhrase}";
            if (GeminiImageProfile.IsSpecialOperation(task))
                throw new AiProviderRejectedException(reason, NanoBananaProviderErrors.GeminiCapabilityUnavailable(response.StatusCode, detail));
            throw new InvalidOperationException(reason);
        }
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token);
        return ReadResult(json?.RootElement ?? default);
    }

    internal static GeminiImageResult ReadResult(JsonElement response)
    {
        var result = new GeminiImageResult();
        try
        {
            if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("steps", out var steps))
                foreach (var step in steps.EnumerateArray())
                    if (step.GetProperty("type").GetString() == "model_output" && step.TryGetProperty("content", out var content))
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.GetProperty("type").GetString() != "image" || !part.TryGetProperty("data", out var data)) continue;
                            if (part.GetProperty("mime_type").GetString() == "image/svg+xml")
                                result.Svg ??= data.GetBytesFromBase64();
                            else
                            {
                                using var stream = new MemoryStream(data.GetBytesFromBase64(), writable: false);
                                result.Images.Add(DirectImageGenerator.Decode(stream, pngOnly: false, maximumBytes: 192 * 1024 * 1024));
                            }
                        }
            if (result.Svg == null && result.Images.Count == 0) throw new InvalidDataException("Gemini returned no image.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
