using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Composa.AI;

namespace Composa.App.AI;

internal static class NanoBananaApiCapabilities
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024
    };

    internal static async Task VerifyAsync(DirectImageApi api, string model, AiTaskKind task, string key,
        CancellationToken token, HttpClient? client = null)
    {
        var native = api.Provider == ImageApiProvider.Gemini;
        var provider = native ? "Google Gemini" : api.Provider == ImageApiProvider.OpenRouter ? "OpenRouter" : api.Protocol;
        if (!native && api.Provider != ImageApiProvider.OpenRouter)
            throw AiOperationUnavailableException.Provider(provider, model, task);

        var endpoint = native
            ? new Uri(GeminiImageApi.Models, "/v1beta/models/" + Uri.EscapeDataString(model))
            : api.OpenRouterImageEndpoints(model);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (native) request.Headers.Add("x-goog-api-key", key);
        else request.Headers.Authorization = new("Bearer", key);
        using var response = await (client ?? Client).SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw AiOperationUnavailableException.Provider(provider, model, task);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AiOperationUnavailableException(string.Format(Locale.T("{0} refused the capability check. Check the API key and model access."), provider));
        if (!response.IsSuccessStatusCode)
            throw new AiOperationUnavailableException(string.Format(Locale.T("Could not verify {0} on {1} (HTTP {2})."),
                Locale.T(task.DisplayName()), provider, (int)response.StatusCode));

        using var reply = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token);
        if (reply == null || !native || !MatchesGeminiModel(model, reply.RootElement))
            throw AiOperationUnavailableException.Provider(provider, model, task);
    }

    // Google publishes the advanced operations for this exact model. The Google model resource
    // confirms it is available on the current connection. OpenRouter's unified Images API exposes
    // raster generation/editing for NB3, with no operation endpoint for these three tasks.
    private static bool MatchesGeminiModel(string model, JsonElement resource) =>
        model == NanoBanana.Model3 &&
        resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("name", out var name) &&
        name.ValueKind == JsonValueKind.String && name.GetString() == "models/" + model;
}
