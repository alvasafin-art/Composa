using System.Text.Json.Nodes;
using Composa.AI;

namespace Composa.App.AI;

internal static class WorkflowMemory
{
    internal static void Apply(JsonObject graph, ComfyServerInfo? server, ComfyServerCapabilities capabilities)
    {
        if (server?.Devices.Any(device => device.Contains("xpu", StringComparison.OrdinalIgnoreCase)) != true) return;
        // Older servers can still run the original graph if they lack a tiled VAE node.
        if (graph.Any(pair => pair.Value?["class_type"]?.GetValue<string>() is string type
            && type is ("VAEEncode" or "VAEDecode") && !capabilities.NodeTypes.Contains(type + "Tiled"))) return;
        foreach (var (_, node) in graph)
        {
            if (node is not JsonObject obj || obj["inputs"] is not JsonObject fields) continue;
            var type = obj["class_type"]?.GetValue<string>();
            if (type is "CLIPLoader" or "DualCLIPLoader") fields["device"] = "cpu";
            if (type is not ("VAEEncode" or "VAEDecode")) continue;
            obj["class_type"] = type + "Tiled";
            fields["tile_size"] = 512; fields["overlap"] = 64;
            fields["temporal_size"] = 64; fields["temporal_overlap"] = 8;
        }
    }
}
