using System.Text.Json.Nodes;
using Composa.AI;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.AI;

internal static class PanoramaAnyAngle
{
    internal const string LoraFile = "QI2.1_AnyAngle.safetensors";
    internal static string? Server => Environment.GetEnvironmentVariable("COMPOSA_PANORAMA_QWEN_URL");

    internal static bool Available(AiTaskService service)
    {
        if (service.ConnectionState != ComfyConnectionState.Connected || service.ServerCapabilities is not { } catalog)
            return false;
        if (!string.IsNullOrWhiteSpace(Server) && !string.Equals(Server.TrimEnd('/'), service.ConnectedServerUrl?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return false;
        var graph = Workflow("source.png", "shot.png", 512, 512);
        WorkflowModels.ResolvePaths(graph, catalog);
        return new[] { "UNETLoader.unet_name", "CLIPLoader.clip_name", "VAELoader.vae_name", "LoraLoaderModelOnly.lora_name" }
            .All(catalog.ModelChoices.ContainsKey) && EngineCompatibility.CheckWorkflow(graph, catalog).IsCompatible;
    }

    internal static JsonObject Workflow(string original, string shot, int width, int height) => new()
    {
        ["1"] = Node("LoadImage", new() { ["image"] = original }),
        ["2"] = Node("LoadImage", new() { ["image"] = shot }),
        ["3"] = Node("UNETLoader", new() { ["unet_name"] = "qwen_image_2.1_int8_convrot.safetensors", ["weight_dtype"] = "default" }),
        ["4"] = Node("CLIPLoader", new() { ["clip_name"] = "qwen3vl_8b_int8_convrot.safetensors", ["type"] = "qwen_image", ["device"] = "default" }),
        ["5"] = Node("VAELoader", new() { ["vae_name"] = "qwen_image_2.1_vae_bf16.safetensors" }),
        ["6"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("3"), ["lora_name"] = LoraFile, ["strength_model"] = 1 }),
        ["7"] = Encode(),
        ["9"] = Node("EmptyLatentImage", new() { ["width"] = width, ["height"] = height, ["batch_size"] = 1 }),
        ["10"] = Node("KSampler", new()
        {
            ["model"] = Link("6"), ["seed"] = 1234, ["steps"] = 25, ["cfg"] = 1,
            ["sampler_name"] = "euler", ["scheduler"] = "simple", ["denoise"] = 1,
            ["positive"] = Link("7"), ["negative"] = Link("7", 1), ["latent_image"] = Link("9")
        }),
        ["11"] = Node("VAEDecode", new() { ["samples"] = Link("10"), ["vae"] = Link("5") }),
        ["12"] = Node("SaveImage", new() { ["images"] = Link("11"), ["filename_prefix"] = "Composa-Panorama-AnyAngle" })
    };

    internal static async Task<SKBitmap> Generate(string server, SKBitmap original, SKBitmap shot, CancellationToken token)
    {
        using var client = new ComfyClient(server);
        return await Generate(client, original, shot, token);
    }

    internal static async Task<SKBitmap> Generate(IComfyConnection client, SKBitmap original, SKBitmap shot, CancellationToken token)
    {
        var (_, capabilities) = await client.TestConnectionAsync(token);
        var graph = Workflow("source.png", "shot.png", shot.Width, shot.Height);
        WorkflowModels.ResolvePaths(graph, capabilities);
        var check = EngineCompatibility.CheckWorkflow(graph, capabilities);
        if (!check.IsCompatible)
            throw new InvalidOperationException("Qwen 2.1 AnyAngle requires: " + string.Join(", ", check.Missing));
        var originalName = await client.UploadPngAsync("panorama-original", original, token);
        var shotName = await client.UploadPngAsync("panorama-shot", shot, token);
        if (client is ComfyClient transport) transport.Transfer?.Report(new("Waiting for image provider…"));
        graph["1"]!["inputs"]!["image"] = originalName;
        graph["2"]!["inputs"]!["image"] = shotName;
        var result = await client.ExecuteAsync(graph, cancellationToken: token);
        using var history = result.History;
        if (result.Images.Count == 0) throw new InvalidOperationException("AnyAngle returned no images.");
        return await client.DownloadAsync(result.Images[0], token);
    }

    private static JsonObject Encode() => Node("TextEncodeQwenImage21", new()
    {
        ["clip"] = Link("4"), ["vae"] = Link("5"), ["prompt"] = PanoramaExperiment.Prompt, ["negative_prompt"] = "", ["resolution"] = 0,
        ["images.image_1"] = Link("1"), ["images.image_2"] = Link("2")
    });

    private static JsonArray Link(string id, int output = 0) => new(JsonValue.Create(id), JsonValue.Create(output));
    private static JsonObject Node(string type, JsonObject inputs) => new() { ["class_type"] = type, ["inputs"] = inputs };
}
