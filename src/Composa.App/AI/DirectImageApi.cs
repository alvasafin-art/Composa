using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.AI;

public enum ImageApiProvider { Automatic, OpenAiImages, OpenRouter, Polza, Gemini }
public enum ImageModelFamily { Automatic, Basic, NanoBanana3 }

internal sealed class DirectImageApi
{
    private readonly ImageApiProvider format;
    private readonly Uri baseAddress;
    private const string GenerationPath = "/images/generations";
    private const string EditPath = "/images/edits";
    private const string PngPrefix = "data:image/png;base64,";
    internal const int MaximumResponseBytes = 64 * 1024 * 1024;
    private const int MaximumLargeImageResponseBytes = 256 * 1024 * 1024;
    internal ImageApiProvider Provider => format;
    internal bool UsesNativeMask => format == ImageApiProvider.OpenAiImages;

    internal static bool SupportsNativeImageRequest(string address, ImageApiProvider provider = ImageApiProvider.Automatic)
    {
        try { return Parse(address, provider).UsesNativeMask; }
        catch (FormatException) { return false; }
    }
    internal Uri CredentialEndpoint => Endpoint(edit: false);
    internal Uri CatalogEndpoint => format == ImageApiProvider.Gemini ? new(baseAddress.AbsoluteUri + "/models?pageSize=1000") :
        new(baseAddress.AbsoluteUri.TrimEnd('/') + (format == ImageApiProvider.OpenRouter ? "/images/models" : "/models"));
    internal string Protocol => format switch
    {
        ImageApiProvider.Polza => "Polza Images",
        ImageApiProvider.OpenRouter => "OpenRouter Images",
        ImageApiProvider.Gemini => "Google Gemini",
        _ => "OpenAI Images"
    };

    private DirectImageApi(Uri address, ImageApiProvider format)
    {
        baseAddress = address;
        this.format = format;
    }

    internal static DirectImageApi Parse(string value, ImageApiProvider provider = ImageApiProvider.Automatic)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.Scheme == "http" && !uri.IsLoopback || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new FormatException("Enter an HTTPS image API address, or an HTTP loopback address, without credentials or query parameters.");
        var path = uri.AbsolutePath.TrimEnd('/');
        var format = provider != ImageApiProvider.Automatic ? provider : GeminiImageProfile.IsNativeAddress(uri)
            ? ImageApiProvider.Gemini : uri.IdnHost.Equals("polza.ai", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/media", StringComparison.OrdinalIgnoreCase)
                ? ImageApiProvider.Polza : uri.IdnHost.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/images", StringComparison.OrdinalIgnoreCase)
                    ? ImageApiProvider.OpenRouter : ImageApiProvider.OpenAiImages;
        if (format == ImageApiProvider.Gemini)
        {
            foreach (var suffix in new[] { "/interactions", "/models" })
                if (path.EndsWith(suffix, StringComparison.Ordinal)) path = path[..^suffix.Length];
            if (GeminiImageProfile.IsHost(uri)) path = "/v1beta";
            else if (path.Split('/').LastOrDefault() is not ("v1" or "v1beta")) path += "/v1beta";
            return new(new Uri(uri.GetLeftPart(UriPartial.Authority) + path), format);
        }
        foreach (var suffix in new[] { GenerationPath, EditPath, "/images", "/media", "/chat/completions" })
        {
            if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            path = path[..^suffix.Length];
            break;
        }
        if (format is ImageApiProvider.Polza or ImageApiProvider.OpenRouter && path is "" or "/api") path = "/api/v1";
        if (format == ImageApiProvider.Polza && path.EndsWith("/v2", StringComparison.OrdinalIgnoreCase)) path = path[..^1] + "1";
        if (uri.IdnHost.Equals("api.selectel.ru", StringComparison.OrdinalIgnoreCase) && path is "" or "/aig") path = "/aig/v1";
        return new(new Uri(uri.GetLeftPart(UriPartial.Authority) + (path.Length == 0 ? "/v1" : path)), format);
    }

    internal Uri GeminiModelEndpoint(string model) =>
        new(baseAddress.AbsoluteUri + "/models/" + Uri.EscapeDataString(model));

    internal Uri OpenRouterImageEndpoints(string model) =>
        new(baseAddress.AbsoluteUri.TrimEnd('/') + "/images/models/" +
            string.Join("/", model.Split('/').Select(Uri.EscapeDataString)) + "/endpoints");

    internal Uri Endpoint(bool edit)
    {
        var prefix = baseAddress.AbsoluteUri.TrimEnd('/');
        return format switch
        {
            ImageApiProvider.Gemini => new(prefix + "/interactions"),
            ImageApiProvider.OpenRouter => new(prefix + "/images"),
            ImageApiProvider.Polza when edit => new(prefix + "/media"),
            ImageApiProvider.Polza => new((prefix.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? prefix[..^1] + "2" : prefix) + GenerationPath),
            _ => new(prefix + (edit ? EditPath : GenerationPath))
        };
    }

    internal async Task<Dictionary<string, string[]>?> ReadModelParametersAsync(string model, string key, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = ComfyServerAddress.UseProxy(CatalogEndpoint)
        }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        using var request = new HttpRequestMessage(HttpMethod.Get, CatalogEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return null;
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token);
        if (json?.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var entry in data.EnumerateArray())
            if (TryProperty(entry, "id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == model)
                return ImageApiOptions.Read(entry);
        return null;
    }

    internal static string DataUrl(byte[] image) => PngPrefix + Convert.ToBase64String(image);

    internal static HttpContent CreateUpscaleBody(byte[] png, int factor, string model = "topaz/image-upscale") => JsonContent.Create(new
    {
        model,
        @async = true,
        input = new { prompt = "", upscale_factor = factor.ToString(System.Globalization.CultureInfo.InvariantCulture),
            images = new[] { new { type = "base64", data = DataUrl(png) } } }
    });

    internal HttpContent CreateBody(string model, string prompt, int width, int height, DirectImageFiles? files,
        IReadOnlyDictionary<string, object?>? settings = null, IReadOnlyDictionary<string, string[]>? advertised = null,
        (int Width, int Height)? target = null)
    {
        var nano = GeminiImageProfile.GatewayEngineId(format) != null && GeminiImageProfile.IsNanoBanana3Model(model);
        var size = $"{width}x{height}";
        var aspect = width == height ? "1:1" : width > height ? "3:2" : "2:3";
        var options = ImageApiOptions.For(format, model, advertised);
        var requested = target ?? (width, height);
        if (settings?.GetValueOrDefault(ImageApiOptions.TargetWidth) is int targetWidth &&
            settings.GetValueOrDefault(ImageApiOptions.TargetHeight) is int targetHeight)
            requested = (targetWidth, targetHeight);
        if (options.ResolutionField == "size" && options.ResolutionChoices.Length == 0)
            requested = (width, height);
        var parameters = options.Request(model, requested.Width, requested.Height, settings);
        var input = new JsonObject { ["prompt"] = prompt };
        foreach (var (field, value) in parameters) input[field] = value;
        if (format == ImageApiProvider.OpenRouter || format == ImageApiProvider.Polza && (nano || files is { Images.Count: > 0 }))
        {
            if (advertised == null && !input.ContainsKey("aspect_ratio")) input["aspect_ratio"] = aspect;
            if (files is { Images.Count: > 0 })
            {
                var images = new JsonArray();
                foreach (var bytes in files.Images)
                    images.Add(format == ImageApiProvider.Polza
                        ? new JsonObject { ["type"] = "base64", ["data"] = DataUrl(bytes) }
                        : new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = DataUrl(bytes) } });
                input[format == ImageApiProvider.Polza ? "images" : "input_references"] = images;
            }
            if (format == ImageApiProvider.Polza)
                return JsonContent.Create(new JsonObject { ["model"] = model, ["async"] = true, ["input"] = input });
            input["model"] = model;
            return JsonContent.Create(input);
        }
        if (advertised == null && !input.ContainsKey("size")) input["size"] = size;
        if (files is not { Images.Count: > 0 })
        {
            input["model"] = model;
            if (advertised == null || advertised.ContainsKey("n")) input["n"] = 1;
            if (format == ImageApiProvider.Polza) input["response_format"] = "b64_json";
            else if (advertised == null || advertised.ContainsKey("output_format")) input["output_format"] = "png";
            return JsonContent.Create(input);
        }

        var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        foreach (var (field, value) in input)
            if (value?.GetValue<string>() is { } text) form.Add(new StringContent(text), field);
        if (advertised == null || advertised.ContainsKey("output_format")) form.Add(new StringContent("png"), "output_format");
        for (var i = 0; i < files.Images.Count; i++)
            AddPng(files.Images[i], "image[]", $"image-{i + 1}.png");
        if (files.Mask != null) AddPng(files.Mask, "mask", "mask.png");
        return form;

        void AddPng(byte[] bytes, string field, string fileName)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("image/png");
            form.Add(content, field, fileName);
        }
    }

    internal async Task<SKBitmap> GenerateAsync(string key, string model, string prompt, int width, int height, DirectImageFiles? files,
        CancellationToken token, Action<ImageApiRate>? onCharge = null, IProgress<TransferProgress>? progress = null,
        IReadOnlyDictionary<string, object?>? settings = null, IReadOnlyDictionary<string, string[]>? advertised = null,
        (int Width, int Height)? target = null)
    {
        var nano = GeminiImageProfile.GatewayEngineId(format) != null && GeminiImageProfile.IsNanoBanana3Model(model);
        var edit = files is { Images.Count: > 0 } || format == ImageApiProvider.Polza && nano;
        return await GenerateAsync(key, edit, CreateBody(model, prompt, width, height, files, settings, advertised, target),
            token, onCharge, progress, nano ? MaximumLargeImageResponseBytes : MaximumResponseBytes);
    }

    internal Task<SKBitmap> UpscaleAsync(string key, byte[] png, int factor, CancellationToken token, IProgress<TransferProgress>? progress = null) =>
        GenerateAsync(key, true, CreateUpscaleBody(png, factor), token, progress: progress);

    internal Task<SKBitmap> UpscaleAsync(string key, string model, byte[] png, int factor, int width, int height,
        CancellationToken token, Action<ImageApiRate>? onCharge, IProgress<TransferProgress>? progress = null)
    {
        if (format == ImageApiProvider.Polza)
            return GenerateAsync(key, true, CreateUpscaleBody(png, factor, model), token, onCharge, progress);
        return GenerateAsync(key, model, $"Upscale the source image by {factor}x to {width}x{height} pixels. Preserve its content and framing.",
            width, height, new DirectImageFiles([png]), token, onCharge, progress);
    }

    private async Task<SKBitmap> GenerateAsync(string key, bool edit, HttpContent body, CancellationToken token,
        Action<ImageApiRate>? onCharge = null, IProgress<TransferProgress>? progress = null,
        int maximumBytes = MaximumResponseBytes)
    {
        var endpoint = Endpoint(edit);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = progress == null ? body : new MeasuredHttpContent(body, progress, "Waiting for image provider…")
        };
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = ComfyServerAddress.UseProxy(endpoint) })
        {
            MaxResponseContentBufferSize = maximumBytes,
            Timeout = Timeout.InfiniteTimeSpan
        };
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
            using var json = await SendAsync(client, request, token, progress, maximumBytes);
            if (format == ImageApiProvider.Polza && edit)
                return await ReadPolzaMediaAsync(client, json.RootElement, key, token, onCharge, progress, maximumBytes);
            ReportCharge(json.RootElement, onCharge);
            return await ReadImageAsync(client, json.RootElement, token, progress, maximumBytes);
        }
        catch (HttpRequestException) { throw new InvalidOperationException("Could not reach the image API or read its response."); }
        catch (JsonException) { throw new InvalidDataException("The image API returned an invalid image response."); }
        catch (FormatException) { throw new InvalidDataException("The image API returned invalid image data."); }
    }

    private void ReportCharge(JsonElement result, Action<ImageApiRate>? onCharge)
    {
        if (onCharge != null && ImageApiRate.FromResponse(result, format == ImageApiProvider.OpenRouter ? "USD" : null) is { } charge)
            onCharge(charge);
    }

    private static async Task<JsonDocument> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken token,
        IProgress<TransferProgress>? progress = null, int maximumBytes = MaximumResponseBytes)
    {
        using var response = await client.SendAsync(request, progress == null
            ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("The image API refused the credentials or model access.");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            throw new InvalidOperationException("The image provider does not offer this endpoint or model at the configured address.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Image API request failed (HTTP {(int)response.StatusCode}).");
        await using var body = await MeasuredHttpContent.ReadResultAsync(response.Content, progress, maximumBytes, token);
        return await JsonDocument.ParseAsync(body, cancellationToken: token);
    }

    private async Task<SKBitmap> ReadPolzaMediaAsync(HttpClient client, JsonElement reply, string key, CancellationToken token,
        Action<ImageApiRate>? onCharge, IProgress<TransferProgress>? progress, int maximumBytes)
    {
        if (TryProperty(reply, "data", out var ready) && ready.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            ReportCharge(reply, onCharge);
            return await ReadImageAsync(client, reply, token, progress, maximumBytes);
        }
        if (!TryProperty(reply, "id", out var idNode) || idNode.ValueKind != JsonValueKind.String || idNode.GetString() is not { Length: > 0 and <= 128 } id
            || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new InvalidDataException("The image API returned no generation identifier.");
        var statusUrl = new Uri(Endpoint(edit: true).AbsoluteUri + "/" + id);
        progress?.Report(new("Waiting for image provider…"));
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            using var request = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
            using var detail = await SendAsync(client, request, token, maximumBytes: maximumBytes);
            if (!TryProperty(detail.RootElement, "status", out var state) || state.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The image API returned no generation status.");
            if (state.GetString() is "pending" or "processing" or "queued" or "running") continue;
            if (state.GetString() is "completed" or "succeeded" or "success")
            {
                ReportCharge(detail.RootElement, onCharge);
                return await ReadImageAsync(client, detail.RootElement, token, progress, maximumBytes);
            }
            throw new InvalidOperationException("The image provider did not complete the request.");
        }
    }

    private async Task<SKBitmap> ReadImageAsync(HttpClient client, JsonElement response, CancellationToken token,
        IProgress<TransferProgress>? progress, int maximumBytes)
    {
        if (!TryProperty(response, "data", out var entry)) throw new InvalidDataException("The image API returned no image.");
        if (entry.ValueKind == JsonValueKind.Array)
        {
            if (entry.GetArrayLength() != 1) throw new InvalidDataException("The image API did not return exactly one image.");
            entry = entry[0];
        }
        if (TryProperty(entry, "b64_json", out var encoded) && encoded.ValueKind == JsonValueKind.String && encoded.GetString() is { Length: > 0 } base64)
        {
            using var stream = new MemoryStream(Convert.FromBase64String(base64));
            return DirectImageGenerator.Decode(stream, pngOnly: false, maximumBytes: maximumBytes);
        }
        if (TryProperty(entry, "url", out var raw) && raw.ValueKind == JsonValueKind.String
            && Uri.TryCreate(raw.GetString(), UriKind.Absolute, out var link) && IsResultAddress(link))
        {
            using var result = await client.GetAsync(link, progress == null
                ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, token);
            if (!result.IsSuccessStatusCode) throw new InvalidDataException("The generated image could not be downloaded.");
            using var stream = await MeasuredHttpContent.ReadResultAsync(result.Content, progress, maximumBytes, token);
            return DirectImageGenerator.Decode(stream, pngOnly: false, maximumBytes: maximumBytes);
        }
        throw new InvalidDataException("The image API returned no supported image data.");
    }

    private bool IsResultAddress(Uri uri)
    {
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) return false;
        var sameOrigin = uri.GetLeftPart(UriPartial.Authority) == baseAddress.GetLeftPart(UriPartial.Authority);
        if (sameOrigin) return true;
        return format == ImageApiProvider.Polza && uri.Scheme == "https" && uri.IsDefaultPort
            && uri.IdnHost is "storage.polza.ai" or "s3.polza.ai" or "cdn.polza.ai";
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }
}
