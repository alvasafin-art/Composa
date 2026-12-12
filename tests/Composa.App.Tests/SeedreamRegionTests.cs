using System.Text.Json;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.Tests;

public class SeedreamRegionTests
{
    private const string PackId = "seedream-5.5";
    private static EngineCatalog Catalog() => new(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));

    [Theory]
    [InlineData(RegionDelivery.Coordinates)]
    [InlineData(RegionDelivery.Overlay)]
    public async Task Image_edit_uses_the_selected_region_delivery(RegionDelivery mode)
    {
        var catalog = Catalog();
        var engine = catalog.Find(PackId)!;
        using var schema = JsonDocument.Parse("""
            {
              "ByteDanceSeedreamNodeV3": { "input": { "required": {
                "model": ["COMFY_DYNAMICCOMBO_V3", { "options": [{
                  "key": "seedream 5.5", "inputs": { "required": {
                    "size_preset": ["COMBO", { "options": ["Custom"] }]
                  }}
                }]}]
              }}}, "LoadImage": {}, "SaveImage": {}
            }
            """);
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.ImageEdit, Prompt = "Keep the rest.", RegionDelivery = mode,
            Regions = [new(1, 24, 16, 108, 80, "Make it yellow.")],
            UseDefaultAdditionalPrompt = false
        };
        Assert.Equal(RegionDelivery.Overlay, new Settings().RegionMode(PackId));
        var connection = new PartnerImageTests.Connection
        {
            Server = ComfyClient.ParseCapabilities(schema.RootElement),
            InspectUpload = bitmap => Assert.Equal(
                mode == RegionDelivery.Overlay ? request.Regions[0].Ink.Color : SKColors.White,
                bitmap.GetPixel(24, 32))
        };
        var service = new AiTaskService(() => "http://localhost:8188", catalog.Root, _ => connection)
        {
            SelectedEngine = engine, ApiKey = () => "test-only-comfy-key"
        };
        var session = EditorSession.NewCanvas(120, 80, SKColors.White);

        await service.RunAsync(new EditorCommandService(session), request, TestContext.Current.CancellationToken);

        Assert.Equal("apiSource", Assert.Single(connection.Uploads));
        var graph = Assert.Single(connection.Graphs);
        var node = graph["gpt"]!["inputs"]!;
        Assert.Equal("composa_api_image_1", node["model.images.image_1"]![0]!.GetValue<string>());
        Assert.Null(node["model.images.image_2"]);
        var prompt = node["prompt"]!.GetValue<string>();
        if (mode == RegionDelivery.Coordinates)
            Assert.Equal("Image 1<bbox>200 200 900 999</bbox> Make it yellow.\nKeep the rest.", prompt);
        else
        {
            Assert.Contains("Inside the blue rectangle: Make it yellow.", prompt);
            Assert.Contains("Remove all colored annotation lines", prompt);
            Assert.DoesNotContain("<bbox>", prompt);
        }
    }

    [Fact]
    public void Generative_fill_normalizes_visible_regions_to_the_uploaded_crop()
    {
        using var image = Pixels.NewColor(400, 240);
        image.Erase(SKColors.White);
        using var mask = SelectionMask.FromRect(400, 240, new SKRect(120, 52, 280, 130));
        var frame = new SKRectI(100, 40, 300, 140);
        var inputs = new AiTaskInputs
        {
            SourceImage = image, ContextImage = image, SelectionMask = mask,
            MaskPlan = new AiMaskPlan(frame, 8, 0)
        };
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.GenerativeFill, Prompt = "Keep the rest.", RegionDelivery = RegionDelivery.Coordinates,
            Regions = [new(1, 90, 50, 160, 80, "Edit this."), new(2, 240, 110, 340, 150, "And this."),
                new(3, 320, 180, 370, 220, "Outside crop.")]
        };
        var catalog = Catalog();
        var engine = catalog.Find(PackId)!;
        using var partner = new PartnerImageInputs(inputs, request, engine.ApiModel);
        var graph = partner.Bind(catalog.ReadWorkflow(engine, engine.Workflows[0]), engine,
            new Dictionary<string, string> { ["apiSource"] = "crop.png" }, 73);

        Assert.Equal(new SKSizeI(200, 100), partner.Images["apiSource"].Info.Size);
        Assert.Equal("Image 1<bbox>0 100 300 400</bbox> Edit this.\nImage 1<bbox>700 700 999 999</bbox> And this.\nKeep the rest.",
            graph["gpt"]!["inputs"]!["prompt"]!.GetValue<string>());
    }
}
