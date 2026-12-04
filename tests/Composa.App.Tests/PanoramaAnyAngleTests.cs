using System.Text.Json.Nodes;
using Composa.Rendering;
using Composa.AI;
using Composa.Editing;
using Composa.Model;
using Composa.Vision;
using Composa.App.AI;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class PanoramaAnyAngleTests
{
    [Fact]
    public void Exact_workflow_wires_original_and_shot_to_the_two_reference_slots()
    {
        var graph = PanoramaAnyAngle.Workflow("original.png", "shot.png", 1248, 1664);
        var encode = graph["7"]!["inputs"]!;
        Assert.Equal("Change the camera angle from <image2> to <image1>.", (string?)encode["prompt"]);
        Assert.Equal("", (string?)encode["negative_prompt"]);
        Assert.Equal(0, (int?)encode["resolution"]);
        Assert.Equal("1", (string?)encode["images.image_1"]![0]);
        Assert.Equal("2", (string?)encode["images.image_2"]![0]);
        Assert.Equal("original.png", (string?)graph["1"]!["inputs"]!["image"]);
        Assert.Equal("shot.png", (string?)graph["2"]!["inputs"]!["image"]);

        var sampler = graph["10"]!["inputs"]!;
        Assert.Equal(1234, (int?)sampler["seed"]);
        Assert.Equal(25, (int?)sampler["steps"]);
        Assert.Equal(1, (int?)sampler["cfg"]);
        Assert.Equal(1, (int?)sampler["denoise"]);
        Assert.Equal("euler", (string?)sampler["sampler_name"]);
        Assert.Equal("simple", (string?)sampler["scheduler"]);
        Assert.Equal(0, (int?)sampler["positive"]![1]);
        Assert.Equal(1, (int?)sampler["negative"]![1]);
        Assert.Equal(1248, (int?)graph["9"]!["inputs"]!["width"]);
        Assert.Equal(1664, (int?)graph["9"]!["inputs"]!["height"]);
    }

    [Fact]
    public async Task Generate_three_panorama_angles_on_local_qwen()
    {
        var photos = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_OUTPUT");
        var server = PanoramaAnyAngle.Server;
        if (photos == null || server == null) return;
        foreach (var name in new[] { "room", "portrait", "tanker" })
        {
            using var original = SKBitmap.Decode(Path.Combine(photos, name + "-original.png"));
            using var shot = SKBitmap.Decode(Path.Combine(photos, name + "-panorama-shot.png"));
            Assert.NotNull(original);
            Assert.NotNull(shot);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(25));
            using var output = await PanoramaAnyAngle.Generate(server, original, shot, timeout.Token);
            Assert.Equal(shot.Width, output.Width);
            Assert.Equal(shot.Height, output.Height);
            using var png = output.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(photos, name + "-panorama-qwen.png"));
            png.SaveTo(stream);
        }
    }

    [Fact]
    public async Task Send_both_panorama_images_through_the_Turbo_adapter()
    {
        var photos = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_OUTPUT");
        var server = Environment.GetEnvironmentVariable("COMPOSA_PANORAMA_QA_ALTERNATE_URL");
        if (photos == null || server == null) return;
        using var original = SKBitmap.Decode(Path.Combine(photos, "room-original.png"));
        using var shot = SKBitmap.Decode(Path.Combine(photos, "room-panorama-shot.png"));
        Assert.NotNull(original);
        Assert.NotNull(shot);
        var document = new Document(original.Width, original.Height);
        var layer = Layer.Raster("Original", original);
        document.InsertAboveActive(layer);
        var session = new EditorSession(document);
        var service = new AiTaskService(() => server, Path.Combine(AppContext.BaseDirectory, "ai", "engines"))
        {
            ConnectionTimeoutSeconds = 15
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        await service.RunAsync(new EditorCommandService(session), new AiTaskRequest
        {
            Task = AiTaskKind.ImageEdit, EngineId = QwenImageWorkflow.EngineId,
            Prompt = PanoramaExperiment.Prompt, ReferenceImages = [shot],
            Settings = new AiGenerationSettings
            {
                Width = shot.Width, Height = shot.Height, Seed = 1234, Variants = 1, VariantMode = AiVariantMode.List,
                Values = new() { ["imageOriginalSize"] = false }
            }
        }, timeout.Token);
        Assert.Equal(AiOperationStatus.Completed, service.Operation?.Status);
        Assert.Contains(document.Layers, result => result.Id != layer.Id);
        using var output = session.Flatten();
        using var png = output.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(Path.Combine(photos, "room-panorama-turbo.png"));
        png.SaveTo(file);
    }

    [Fact]
    public async Task Restore_the_three_legacy_Camera_outputs_with_Qwen_2_1()
    {
        var photos = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_OUTPUT");
        var server = Environment.GetEnvironmentVariable("COMPOSA_PANORAMA_QA_RESTORE_URL");
        if (photos == null || server == null) return;
        Assert.False(PanoramaExperiment.DepthEnabled);
        var analyzer = new MoGeDepth(Path.Combine(photos, "depth-cache"));
        using var client = new ComfyClient(server);
        foreach (var (name, pose) in new (string, SceneCameraPose)[]
        {
            ("room", new() { Yaw = 12 }),
            ("portrait", new() { Yaw = -18, Pitch = 8 }),
            ("tanker", new() { X = .12f, Roll = 4 })
        })
        {
            using var token = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            token.CancelAfter(TimeSpan.FromMinutes(25));
            using var original = SKBitmap.Decode(Path.Combine(photos, name + "-original.png"));
            Assert.NotNull(original);
            var document = new Document(original.Width, original.Height);
            document.InsertAboveActive(Layer.Raster("Original", original));
            var depth = await analyzer.Analyze(original, token.Token);
            var settings = new SceneCameraSettings { Scene = pose };
            var effect = new SceneCameraEffect(settings, depth, original.Width, original.Height, 0);
            using var plan = SceneCameraRenderer.Prepare(document, effect, false, token.Token);
            using var frame = plan.RenderForRepair(settings, null, token.Token);
            using var transformed = DocumentRenderer.Flatten(plan.Presentation(frame));
            var primary = await client.UploadPngAsync("legacy-transformed", transformed, token.Token);
            var secondary = await client.UploadPngAsync("legacy-original", original, token.Token);
            var (width, height) = AiDimensions.OriginalGenerationSize(original.Width, original.Height);
            var graph = PanoramaAnyAngle.Workflow(primary, secondary, width, height);
            // The old restoration path used a general image-edit model without AnyAngle conditioning weights.
            graph.Remove("6");
            graph["7"]!["inputs"]!["prompt"] = MainWindow.RepairPrompt(settings, hasReference: true);
            graph["10"]!["inputs"]!["model"] = new JsonArray("3", 0);
            graph["12"]!["inputs"]!["filename_prefix"] = "Composa-Legacy-Qwen21-Restore";
            var result = await client.ExecuteAsync(graph, cancellationToken: token.Token);
            using var history = result.History;
            using var generated = await client.DownloadAsync(Assert.Single(result.Images), token.Token);
            using var fitted = generated.Resize(original.Info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            Assert.NotNull(fitted);
            using var restored = frame.Missing is { } mask ? MainWindow.ApplyCameraRepair(transformed, fitted, mask) : fitted.Copy();
            using var png = restored.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(photos, name + "-legacy-qwen-restore.png"));
            png.SaveTo(stream);
        }
    }

    [Fact]
    public async Task Restore_the_full_size_tanker_with_the_pivot_on_the_tank()
    {
        var photos = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_FIXTURES");
        var results = Environment.GetEnvironmentVariable("COMPOSA_EXPERIMENT_QA_OUTPUT");
        var server = Environment.GetEnvironmentVariable("COMPOSA_PANORAMA_QA_TANKER_URL");
        if (photos == null || results == null || server == null) return;
        using var token = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        token.CancelAfter(TimeSpan.FromMinutes(30));
        using var original = SKBitmap.Decode(Path.Combine(photos, "tanker.png"));
        Assert.NotNull(original);
        Assert.Equal((1792, 2400), (original.Width, original.Height));
        var depth = await new MoGeDepth(Path.Combine(results, "depth-cache")).Analyze(original, token.Token);
        var pose = new SceneCameraPose { Anchor = new(.275f, .72f), X = .035f, Yaw = 4, KeepSize = true };
        var settings = new SceneCameraSettings { Scene = pose };
        using var shot = await Task.Run(() => PanoramaExperiment.Shoot(original, depth, settings, token.Token), token.Token);
        Save(shot, "tanker-full-panorama-shot.png");
        using var restored = await PanoramaAnyAngle.Generate(server, original, shot, token.Token);
        Assert.Equal((shot.Width, shot.Height), (restored.Width, restored.Height));
        Save(restored, "tanker-full-panorama-qwen.png");

        void Save(SKBitmap bitmap, string name)
        {
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = File.Create(Path.Combine(results, name));
            png.SaveTo(stream);
        }
    }
}
