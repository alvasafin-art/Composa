using System.Text.Json.Nodes;

namespace Composa.App.AI;

internal static class ReferenceWorkflow
{
    internal static bool AddImages(JsonObject graph, IReadOnlyDictionary<string, string> files, JsonObject references)
    {
        var index = 0;
        foreach (var semantic in Enumerable.Range(1, 6).Select(i => "referenceImage" + i).Prepend("sourceImage"))
        {
            if (!files.TryGetValue(semantic, out var file)) continue;
            var id = "reference" + index;
            graph[id] = new JsonObject { ["class_type"] = "LoadImage", ["inputs"] = new JsonObject { ["image"] = file } };
            references["images.image" + index++] = new JsonArray(id, 0);
        }
        if (index == 0) return false;
        graph["references"] = new JsonObject { ["class_type"] = "ReferenceMultiLatent", ["inputs"] = references };
        return true;
    }

    internal static void AddBaseline(JsonObject graph, string folder)
    {
        // Reconstruct the same source through the VAE so registration and shadow
        // extraction can distinguish model edits from the VAE's pixel changes.
        graph["encodeBaseline"] = new JsonObject { ["class_type"] = "VAEEncode",
            ["inputs"] = new JsonObject { ["pixels"] = new JsonArray("reference0", 0), ["vae"] = new JsonArray("vae", 0) } };
        graph["decodeBaseline"] = new JsonObject { ["class_type"] = "VAEDecode",
            ["inputs"] = new JsonObject { ["samples"] = new JsonArray("encodeBaseline", 0), ["vae"] = new JsonArray("vae", 0) } };
        graph["baseline"] = new JsonObject { ["class_type"] = "SaveImage",
            ["inputs"] = new JsonObject { ["images"] = new JsonArray("decodeBaseline", 0), ["filename_prefix"] = $"Composa/{folder}/baseline" } };
    }
}
