using System.Text.Json.Nodes;

namespace Composa.App.AI;

internal static class Flux3Workflow
{
    public const string EngineId = "flux3-image-klein";

    internal static void Bind(JsonObject graph, IReadOnlyDictionary<string, string> files,
        string prompt, long seed, int width, int height)
    {
        graph["prompt"]!["inputs"]!["text"] = prompt;
        var sampler = graph["sample"]!["inputs"]!;
        sampler["seed"] = seed;
        graph["latent"]!["inputs"]!["width"] = width;
        graph["latent"]!["inputs"]!["height"] = height;
        var references = new JsonObject
        {
            ["positive"] = new JsonArray("prompt", 0), ["negative"] = new JsonArray("negative", 0),
            ["vae"] = new JsonArray("vae", 0), ["resolution"] = "keep resolution"
        };
        if (!ReferenceWorkflow.AddImages(graph, files, references)) return;
        sampler["positive"] = new JsonArray("references", 0);
        sampler["negative"] = new JsonArray("references", 1);
    }

    internal static void BindScene(JsonObject graph, IReadOnlyDictionary<string, string> files,
        string prompt, long seed, int width, int height)
    {
        if (!files.ContainsKey("sourceImage")) throw new InvalidDataException("Scene editing requires a source image.");
        Bind(graph, files, prompt, seed, width, height);
        ReferenceWorkflow.AddBaseline(graph, "Flux3Klein");
    }
}
