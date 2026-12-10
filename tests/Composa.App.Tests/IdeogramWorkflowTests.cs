using System.Text.Json.Nodes;
using Composa.AI;
using Composa.Rendering;
using SkiaSharp;
using Composa.App.AI;

namespace Composa.App.Tests;

public class IdeogramWorkflowTests
{
    private static JsonObject Graph()
    {
        var catalog = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var engine = Assert.Single(catalog.Profiles, e => e.Id == IdeogramWorkflow.EngineId);
        return catalog.ReadWorkflow(engine, engine.Workflow(engine.Binding(AiTaskKind.GenerateImage)!.Workflow));
    }

    [Fact]
    public void Generation_uses_the_46_schedule_and_normalizes_boxes_after_padding()
    {
        var graph = Graph();
        var caption = IdeogramWorkflow.Regions("Still life", [new(1, 32, 64, 160, 192, "Blue vase")],
            new(0, 0, 300, 240), (300, 240), (320, 256), true);
        var item = JsonNode.Parse(caption)!["compositional_deconstruction"]!["elements"]![0]!;
        Assert.Equal("[250,100,750,500]", item["bbox"]!.ToJsonString());
        Assert.Equal("Blue vase", item["desc"]!.GetValue<string>());
        IdeogramWorkflow.Bind(graph, new Dictionary<string, string>(), caption, 73, 320, 256, magicPrompt: true);
        Assert.False(graph.ContainsKey("magicPrompt"));
        Assert.Equal(caption, graph["prompt"]!["inputs"]!["text"]!.GetValue<string>());
        Assert.False(graph.ContainsKey("snapback"));
        Assert.False(graph.ContainsKey("references"));
        Assert.Equal(73L, graph["noise"]!["inputs"]!["noise_seed"]!.GetValue<long>());
        Assert.Equal(12, graph["schedule"]!["inputs"]!["steps"]!.GetValue<int>());
        foreach (var id in new[] { "latent", "schedule" })
        {
            Assert.Equal(320, graph[id]!["inputs"]!["width"]!.GetValue<int>());
            Assert.Equal(256, graph[id]!["inputs"]!["height"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Magic_prompt_switch_routes_the_caption_through_the_local_rewriter_only_when_enabled(bool enabled)
    {
        var graph = Graph();
        IdeogramWorkflow.Bind(graph, new Dictionary<string, string>
            { ["referenceImage1"] = "style.png", ["sourceImage"] = "source.png" },
            "Change the jacket", 73, 768, 576, magicPrompt: enabled);

        var encoder = graph["prompt"]!["inputs"]!;
        Assert.Equal("clip", encoder["clip"]![0]!.GetValue<string>());
        Assert.Equal(enabled, graph.ContainsKey("magicPromptLora"));
        Assert.Equal(enabled, graph.ContainsKey("magicPrompt"));
        if (!enabled)
        {
            Assert.Equal("Change the jacket", encoder["text"]!.GetValue<string>());
            return;
        }

        Assert.Equal("magicPrompt", encoder["text"]![0]!.GetValue<string>());
        Assert.Equal("Ideogram46MagicPrompt", graph["magicPrompt"]!["class_type"]!.GetValue<string>());
        var rewrite = graph["magicPrompt"]!["inputs"]!;
        Assert.Equal("Change the jacket", rewrite["prompt"]!.GetValue<string>());
        Assert.Equal("""["magicPromptLora",1]""", rewrite["clip"]!.ToJsonString());
        Assert.Equal("reference0", rewrite["images.image1"]![0]!.GetValue<string>());
        Assert.Equal("reference1", rewrite["images.image2"]![0]!.GetValue<string>());
        Assert.Equal(73L, rewrite["seed"]!.GetValue<long>());
        Assert.Equal(IdeogramWorkflow.MagicPromptLora, graph["magicPromptLora"]!["inputs"]!["lora_name"]!.GetValue<string>());
    }

    [Fact]
    public void Restored_guides_leave_the_new_content_and_unmarked_edges_intact()
    {
        using var clean = Pixels.NewColor(128, 96);
        clean.Erase(SKColors.White);
        using var edit = Pixels.Clone(clean);
        Composa.Model.PromptRegion[] boxes = [new(1, 15, 10, 64, 80), new(2, 70, 10, 128, 96)];
        RegionPrompt.Draw(edit, boxes.Take(1));
        edit.SetPixel(32, 32, SKColors.Red);
        edit.SetPixel(70, 40, SKColors.Black);
        IdeogramWorkflow.RestoreGuides(edit, clean, boxes);
        Assert.Equal(SKColors.White, edit.GetPixel(15, 40));
        Assert.Equal(SKColors.White, edit.GetPixel(40, 80));
        Assert.Equal(SKColors.Red, edit.GetPixel(32, 32));
        Assert.Equal(SKColors.Black, edit.GetPixel(70, 40));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Source_precedes_references_and_only_scene_edits_export_a_baseline(bool scene)
    {
        var graph = Graph();
        IdeogramWorkflow.Bind(graph, new Dictionary<string, string>
            { ["referenceImage1"] = "style.png", ["sourceImage"] = "source.png" }, "Edit", 42, 768, 576, scene);
        Assert.Equal("source.png", graph["reference0"]!["inputs"]!["image"]!.GetValue<string>());
        Assert.Equal("style.png", graph["reference1"]!["inputs"]!["image"]!.GetValue<string>());
        Assert.Equal("vae", graph["references"]!["inputs"]!["vae"]![0]!.GetValue<string>());
        Assert.Equal("references", graph["guider"]!["inputs"]!["conditioning"]![0]!.GetValue<string>());
        Assert.Equal(scene, graph.ContainsKey("baseline"));
        Assert.Equal(!scene, graph.ContainsKey("snapback"));
        Assert.Equal(scene ? "decode" : "snapback", graph["save"]!["inputs"]!["images"]![0]!.GetValue<string>());
    }
}
