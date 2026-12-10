using System.Text.Json.Nodes;
using Composa.AI;
using Composa.App.AI;

namespace Composa.App.Tests;

public class WorkflowMemoryTests
{
    [Theory]
    [InlineData("xpu:0 Intel Arc", true)]
    [InlineData("cuda:0", false)]
    public void Intel_memory_workaround_preserves_models_and_links(string device, bool reduced)
    {
        var graph=JsonNode.Parse("""
            {"clip":{"class_type":"CLIPLoader","inputs":{"clip_name":"chosen-text.safetensors","type":"flux2","device":"default"}},
             "sourceEncode":{"class_type":"VAEEncode","inputs":{"pixels":["image",0],"vae":["vae",0]}},
             "decode":{"class_type":"VAEDecode","inputs":{"samples":["sampler",0],"vae":["vae",0]}},
             "vae":{"class_type":"VAELoader","inputs":{"vae_name":"chosen-vae.safetensors"}}}
            """)!.AsObject();
        WorkflowMemory.Apply(graph, new(null, null, null, [device]), new() { NodeTypes = ["VAEEncodeTiled", "VAEDecodeTiled"] });
        Assert.Equal(reduced?"cpu":"default",graph["clip"]!["inputs"]!["device"]!.GetValue<string>());
        Assert.Equal(reduced?"VAEEncodeTiled":"VAEEncode",graph["sourceEncode"]!["class_type"]!.GetValue<string>());
        Assert.Equal(reduced?"VAEDecodeTiled":"VAEDecode",graph["decode"]!["class_type"]!.GetValue<string>());
        Assert.Equal("chosen-text.safetensors",graph["clip"]!["inputs"]!["clip_name"]!.GetValue<string>());
        Assert.Equal("chosen-vae.safetensors",graph["vae"]!["inputs"]!["vae_name"]!.GetValue<string>());
        Assert.Equal("[\"image\",0]",graph["sourceEncode"]!["inputs"]!["pixels"]!.ToJsonString());
        Assert.Equal("[\"sampler\",0]",graph["decode"]!["inputs"]!["samples"]!.ToJsonString());
    }

    [Fact]
    public void Missing_tiled_node_keeps_the_entire_original_graph()
    {
        var graph = JsonNode.Parse("""
            {"clip":{"class_type":"CLIPLoader","inputs":{"device":"default"}},
             "encode":{"class_type":"VAEEncode","inputs":{}},
             "decode":{"class_type":"VAEDecode","inputs":{}}}
            """)!.AsObject();
        var original = graph.DeepClone();
        WorkflowMemory.Apply(graph, new(null, null, null, ["xpu:0 Intel Arc"]), new() { NodeTypes = ["VAEEncodeTiled"] });
        Assert.True(JsonNode.DeepEquals(original, graph));
    }
}
