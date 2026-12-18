using System.Text.Json.Nodes;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.Tests;

public class PromptRegionTests
{
    [Fact]
    public void Coordinates_follow_the_model_frame_including_padding()
    {
        var prompt = RegionPrompt.Coordinates("Edit", [new(1, 60, 20, 100, 50, "Blue")], new(10, 10, 110, 60), 0.8, 0.5, true);
        Assert.Contains("\"src_bbox\":[100,400,400,720]", prompt);
        Assert.Contains("<object_1>", prompt);
    }

    [Fact]
    public void Masked_regions_clip_to_the_crop_and_include_letterbox_offsets()
    {
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.GenerativeFill,
            RegionDelivery = RegionDelivery.Coordinates,
            Regions = [new(1, 90, 50, 160, 80, "Edit this"), new(2, 10, 10, 20, 20, "Outside crop")]
        };
        var prompt = RegionPrompt.MaskedPrompt("Fill", request, new SKRectI(100, 40, 300, 140),
            SKRectI.Create(20, 10, 160, 80), new SKSizeI(200, 100));
        Assert.Contains("\"bbox\":[180,100,420,340]", prompt);
        Assert.DoesNotContain("Outside crop", prompt);
    }

    [Theory]
    [InlineData(IdeogramWorkflow.EngineId, RegionDelivery.Coordinates, false)]
    [InlineData(IdeogramWorkflow.EngineId, RegionDelivery.Overlay, false)]
    [InlineData(IdeogramWorkflow.EngineId, RegionDelivery.Coordinates, true)]
    [InlineData(IdeogramWorkflow.EngineId, RegionDelivery.Overlay, true)]
    [InlineData(Flux3Workflow.EngineId, RegionDelivery.Coordinates, true)]
    [InlineData(QwenImageWorkflow.EngineId, RegionDelivery.Coordinates, true)]
    [InlineData(QwenImageWorkflow.EngineId, RegionDelivery.Overlay, true)]
    public void Native_masked_region_workflows_keep_both_selected_islands(string engine, RegionDelivery method, bool pixelPerfect)
    {
        var session = EditorSession.NewCanvas(480, 320, SKColors.White);
        session.SelectRect(new SKRect(124, 109, 154, 139));
        session.SelectRect(new SKRect(231, 157, 261, 187), SelectionMode.Add);
        var request = new AiTaskRequest
        {
            EngineId = engine, Task = AiTaskKind.GenerativeFill, Prompt = "Fill the two objects",
            AlignMaskedEdits = pixelPerfect,
            RegionDelivery = method,
            Regions = [new(1, 124, 109, 154, 139, "First island"), new(2, 231, 157, 261, 187, "Second island"),
                       new(3, 445, 270, 465, 290, "Outside crop")],
            SelectionContextPercent = 30, Settings = new() { Width = 384, Height = 288 }
        };
        using var prepared = AiTaskInputPreparer.Prepare(session, request);
        using var native = new QwenImageInputs(prepared, request);
        var catalog = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var pack = catalog.Find(engine)!;
        var flux = engine == Flux3Workflow.EngineId;
        var graph = native.Bind(catalog.ReadWorkflow(pack, pack.Workflow(pack.Binding(request.Task)!.Workflow)),
            native.Images.Keys.ToDictionary(key => key, key => key + ".png"), 73, flux);
        var plain = flux || engine == IdeogramWorkflow.EngineId;
        var prompt = graph[plain ? "prompt" : "conditioning"]!["inputs"]![plain ? "text" : "prompt"]!.GetValue<string>();
        Assert.NotEqual(session.Document.Bounds, native.Bounds);
        Assert.Contains("First island", prompt);
        Assert.Contains("Second island", prompt);
        Assert.DoesNotContain("Outside crop", prompt);
        if (method == RegionDelivery.Overlay)
        {
            Assert.Contains("blue rectangle", prompt);
            Assert.Contains("Remove all colored annotation lines", prompt);
            Assert.Equal(SKColors.White, prepared.ContextImage.GetPixel(124, 124));
            Assert.Equal(request.Regions[0].Ink.Color, prepared.SourceImage.GetPixel(124, 124));
        }
        else if (engine == IdeogramWorkflow.EngineId) Assert.Contains("of image 1", prompt);
        else Assert.Contains(flux ? "\"src_bbox\"" : "\"bbox\"", prompt);
        if (pixelPerfect)
        {
            Assert.False(graph.ContainsKey("snapback"));
            Assert.Equal("clean", graph["encode"]!["inputs"]!["pixels"]![0]!.GetValue<string>());
        }
        else if (engine == IdeogramWorkflow.EngineId)
        {
            Assert.Equal("clean", graph["snapback"]!["inputs"]!["reference"]![0]!.GetValue<string>());
            Assert.Equal("mask", graph["snapback"]!["inputs"]!["mask"]![0]!.GetValue<string>());
        }
        var noise = native.Images["noiseMask"];
        byte At(int x, int y) => noise.GetPixel(native.ContentBounds.Left + (x - native.Bounds.Left) * native.ContentSize.Width / native.Bounds.Width,
            native.ContentBounds.Top + (y - native.Bounds.Top) * native.ContentSize.Height / native.Bounds.Height).Alpha;
        Assert.Equal(255, At(138, 121));
        Assert.Equal(255, At(244, 172));
        Assert.Equal(0, At(190, 144));
        Assert.Equal("masked", graph["sample"]!["inputs"]!["latent_image"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData(AiTaskKind.GenerateImage)]
    [InlineData(AiTaskKind.ImageEdit)]
    [InlineData(AiTaskKind.GenerativeFill)]
    public void Ideogram_distinguishes_literal_lettering_from_objects(AiTaskKind task)
    {
        var request = new AiTaskRequest
        {
            Task = task, Prompt = "Poster", Regions = [
                new(1, 10, 20, 40, 50, "Cup"),
                new(2, 20, 30, 80, 70, "Кофе «А»") { IsText = true }]
        };
        var json = JsonNode.Parse(IdeogramWorkflow.Regions(request.Prompt, request, new(0, 0, 100, 100), (100, 100), (100, 100)))!;
        var items = task == AiTaskKind.GenerateImage ? json["compositional_deconstruction"]!["elements"]!
            : json["instruction_caption"]!["content_change_instructions"]!;
        Assert.Equal("obj", (string?)items[0]!["type"]);
        Assert.Null(items[0]!["text"]);
        Assert.Equal("text", (string?)items[1]!["type"]);
        Assert.Equal("Кофе «А»", (string?)items[1]!["text"]);
        Assert.Equal("[300,200,700,800]", items[1]!["bbox"]!.ToJsonString());
    }

    [Fact]
    public void Flux_pairs_canvas_boxes_and_uses_reference_coordinates_without_canvas_padding()
    {
        var key = Guid.NewGuid();
        PromptRegion[] regions = [
            new(1, 20, 10, 40, 30, "Cup") { Flux = new(FluxRegionRole.Source) },
            new(2, 60, 20, 100, 50, "Larger") { Flux = new(FluxRegionRole.Move, 1) },
            new(3, 15, 15, 90, 50, "Logo") { Flux = new(FluxRegionRole.Reference, ReferenceKey: key, Crop: new(10, 50, 780, 990)) },
            new(4, 10, 10, 20, 20, "Milk") { Flux = new(FluxRegionRole.Add) },
            new(5, 50, 30, 60, 40, "Spoon") { Flux = new(FluxRegionRole.Remove) }];
        var prompt = RegionPrompt.Coordinates("Edit", regions, new(10, 10, 110, 60), .8, .5, true,
            leftFraction: .1, topFraction: .2, referenceKeys: [Guid.NewGuid(), key]);
        var rows = JsonNode.Parse(prompt[prompt.IndexOf('[')..])!.AsArray();
        Assert.Equal(4, rows.Count);
        Assert.Equal("ref_image_0", (string?)rows[0]!["from"]);
        Assert.Equal("[200,180,400,340]", rows[0]!["src_bbox"]!.ToJsonString());
        Assert.Equal("[300,500,600,820]", rows[0]!["tgt_bbox"]!.ToJsonString());
        Assert.Equal("ref_image_2", (string?)rows[1]!["from"]);
        Assert.Equal("[50,10,990,780]", rows[1]!["src_bbox"]!.ToJsonString());
        Assert.Equal("target", (string?)rows[2]!["from"]);
        Assert.Null(rows[2]!["src_bbox"]);
        Assert.Null(rows[3]!["tgt_bbox"]);
        Assert.Throws<InvalidOperationException>(() => RegionPrompt.Coordinates("", regions, new(0, 0, 110, 60), 1, 1, true));
        Assert.Throws<InvalidOperationException>(() => RegionPrompt.Coordinates("", [regions[1]], new(0, 0, 110, 60), 1, 1, true));
        var fill = new AiTaskRequest { Task = AiTaskKind.GenerativeFill, Regions = regions[..2] };
        Assert.Throws<InvalidOperationException>(() => RegionPrompt.MaskedPrompt("", fill, new(50, 0, 110, 60),
            new(0, 0, 60, 60), new(60, 60), fluxCaption: true));
        Assert.DoesNotContain("src_bbox", RegionPrompt.Coordinates("", regions, new(0, 0, 110, 60), 1, 1, true, false));
    }

    [Fact]
    public void Flux_reference_follows_the_attached_image_and_its_own_crop_in_the_bound_graph()
    {
        var session = EditorSession.NewCanvas(256, 192, SKColors.White);
        var key = Guid.NewGuid();
        using var reference = Pixels.NewColor(80, 120);
        reference.Erase(SKColors.Green);
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.ImageEdit, EngineId = Flux3Workflow.EngineId,
            ReferenceImages = [reference], ReferenceKeys = [key], RegionDelivery = RegionDelivery.Coordinates,
            Regions = [new(1, 40, 60, 90, 110, "Flower") { Flux = new(FluxRegionRole.Reference,
                ReferenceKey: key, Crop: new(120, 250, 820, 965)) }]
        };
        using var prepared = AiTaskInputPreparer.Prepare(session, request);
        using var native = new QwenImageInputs(prepared, request);
        var catalog = new EngineCatalog(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var engine = catalog.Find(Flux3Workflow.EngineId)!;
        var graph = native.Bind(catalog.ReadWorkflow(engine, EngineCatalog.WorkflowFor(engine, request.Task)),
            native.Images.Keys.ToDictionary(k => k, k => k + ".png"), 42, flux3: true);
        Assert.Equal("sourceImage.png", (string?)graph["reference0"]!["inputs"]!["image"]);
        Assert.Equal("referenceImage1.png", (string?)graph["reference1"]!["inputs"]!["image"]);
        var prompt = graph["prompt"]!["inputs"]!["text"]!.GetValue<string>();
        Assert.Contains("<ref_image_1>", prompt);
        Assert.Contains("\"src_bbox\":[250,120,965,820]", prompt);
    }

    [Fact]
    public void A_deleted_source_number_cannot_be_reused_while_a_destination_still_points_to_it()
    {
        var session = EditorSession.NewCanvas(100, 100);
        var source = session.AddPromptRegion(new(0, 0, 30, 30))!;
        var target = session.AddPromptRegion(new(40, 40, 70, 70))!;
        session.ChangePromptRegion(source with { Flux = new(FluxRegionRole.Source) });
        session.ChangePromptRegion(target with { Flux = new(FluxRegionRole.Move, source.Number) });
        session.DeletePromptRegion(source.Number);
        Assert.NotEqual(source.Number, session.AddPromptRegion(source.Bounds)!.Number);
    }

    [Fact]
    public void Document_regions_round_trip_and_undo()
    {
        var session = EditorSession.NewCanvas(160, 100);
        var region = session.AddPromptRegion(new(10, 15, 90, 50))!;
        var edited = region with { Prompt = "Blue", IsText = true, Flux = new(FluxRegionRole.Reference,
            ReferenceKey: Guid.NewGuid(), Crop: new(32, 40, 820, 900)) };
        session.ChangePromptRegion(edited);
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        Assert.Equal(edited, ProjectFile.Read(stream).PromptRegions.Single());
        session.Undo();
        Assert.Equal("", session.Document.PromptRegions.Single().Prompt);
    }

    [Fact]
    public void Region_colors_do_not_repeat_and_bulk_delete_is_one_undo_step()
    {
        var session = EditorSession.NewCanvas(160, 120);
        var regions = Enumerable.Range(1, 1000).Select(number => new PromptRegion(number, 10, 20, 90, 80)).ToArray();
        Assert.Equal(regions.Length, regions.Select(region => region.Ink.Color).Distinct().Count());
        Assert.Equal(regions.Length, regions.Select(region => region.Ink.Name).Distinct().Count());
        session.AddPromptRegion(new(10, 20, 90, 80));
        session.AddPromptRegion(new(20, 30, 40, 60));
        session.DeleteAllPromptRegions();
        Assert.Empty(session.Document.PromptRegions);
        session.Undo();
        Assert.Equal(2, session.Document.PromptRegions.Count);
    }

    public static bool Live => Environment.GetEnvironmentVariable("COMPOSA_REGION_IMAGE") != null;

    [Fact(Skip = "Set COMPOSA_REGION_IMAGE, COMPOSA_REGION_URL and COMPOSA_REGION_OUTPUT.", SkipUnless = nameof(Live))]
    public async Task Compare_Flux_then_Qwen_on_the_same_two_regions()
    {
        var output = Environment.GetEnvironmentVariable("COMPOSA_REGION_OUTPUT")!;
        var url = Environment.GetEnvironmentVariable("COMPOSA_REGION_URL")!;
        using var input = ImageFiles.Load(Environment.GetEnvironmentVariable("COMPOSA_REGION_IMAGE")!);
        Directory.CreateDirectory(output);
        foreach (var engine in new[] { Flux3Workflow.EngineId, QwenImageWorkflow.EngineId })
        {
            var doc = new Document(768, 512);
            var photo = Pixels.NewColor(768, 512);
            using (var canvas = new SKCanvas(photo))
                canvas.DrawImage(Pixels.ImageOf(input), SKRect.Create(768,512), new SKSamplingOptions(SKFilterMode.Linear));
            Pixels.Invalidate(photo);
            doc.Layers.Add(Layer.Raster("Original", photo));
            doc.SelectedLayerIds.Add(doc.Layers[0].Id);
            var session = new EditorSession(doc);
            var service = new AiTaskService(() => url, Path.Combine(AppContext.BaseDirectory, "ai/engines"));
            service.SelectedEngine = service.Engines.Find(engine);
            var request = new AiTaskRequest { EngineId = engine, Task = AiTaskKind.ImageEdit, Prompt = "Keep the original lighting, background and object positions.",
                Regions = [new(1, 30, 137, 397, 373, "Coat the object in deep cobalt blue glaze."), new(2, 468, 182, 722, 371, "Paint narrow green horizontal stripes on the object.")],
                RegionDelivery = engine == Flux3Workflow.EngineId ? RegionDelivery.Coordinates : RegionDelivery.Overlay,
                Settings = new() { Width = 768, Height = 512, Seed = 73, Values = new() { ["imageOriginalSize"] = true } } };
            await service.RunAsync(new EditorCommandService(session), request, TestContext.Current.CancellationToken);
            Assert.Equal(AiOperationStatus.Completed, service.Operation!.Status);
            using var result = DocumentRenderer.Flatten(session.Document);
            ImageFiles.Save(result, Path.Combine(output, engine + ".png"), ExportFormat.Png);
        }
    }
}
