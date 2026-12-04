using System.Text.Json.Nodes;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.AI;

internal static class PanoramaAnyAngle
{
    internal static string? Server => Environment.GetEnvironmentVariable("COMPOSA_PANORAMA_QWEN_URL");

    internal static JsonObject Workflow(string original, string shot, int width, int height) => new()
    {
        ["1"] = Node("LoadImage", new() { ["image"] = original }),
        ["2"] = Node("LoadImage", new() { ["image"] = shot }),
        ["3"] = Node("UNETLoader", new() { ["unet_name"] = "qwen_image_2.1_int8_convrot.safetensors", ["weight_dtype"] = "default" }),
        ["4"] = Node("CLIPLoader", new() { ["clip_name"] = "qwen3vl_8b_int8_convrot.safetensors", ["type"] = "qwen_image", ["device"] = "default" }),
        ["5"] = Node("VAELoader", new() { ["vae_name"] = "qwen_image_2.1_vae_bf16.safetensors" }),
        ["6"] = Node("LoraLoaderModelOnly", new() { ["model"] = Link("3"), ["lora_name"] = "QI2.1_AnyAngle.safetensors", ["strength_model"] = 1 }),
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
        var originalName = await client.UploadPngAsync("panorama-original", original, token);
        var shotName = await client.UploadPngAsync("panorama-shot", shot, token);
        var result = await client.ExecuteAsync(Workflow(originalName, shotName, shot.Width, shot.Height), cancellationToken: token);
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
