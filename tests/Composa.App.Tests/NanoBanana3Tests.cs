using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class NanoBanana3Tests
{
    private static EngineCatalog Catalog() => new(Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
    private static EngineProfile Pack() => Catalog().Profiles.Single(engine => engine.ApiModel == NanoBanana.Model3);

    private static ComfyServerCapabilities Capabilities(bool intermediateResolution = false)
    {
        var schema = """
            {"GeminiNanoBanana3": {
              "input":{"required":{
                "resolution":["COMFY_DYNAMICCOMBO_V3",{"options":[{"key":"1K"},{"key":"2K"},{"key":"4K"},{"key":"8K"},{"key":"custom"}]}],
                "thinking_level":["COMBO",{"options":["MINIMAL","MEDIUM","HIGH"]}]}},
              "price_badge":{"expr":"($image := {\"1k\":0.048048,\"8k\":0.486486}; $thinking := {\"minimal\":0,\"medium\":0.010725,\"high\":0.01769625};)"}},
             "LoadImage":{},"SaveImage":{}}
            """;
        if (intermediateResolution)
            schema = schema.Replace("""{"key":"custom"}""", """{"key":"custom"},{"key":"1.5K"}""", StringComparison.Ordinal);
        using var json = JsonDocument.Parse(schema);
        return ComfyClient.ParseCapabilities(json.RootElement);
    }

    private static AiTaskService Service(PartnerImageTests.Connection connection) =>
        new(() => "http://localhost:8188", Catalog().Root, _ => connection, (input, _, _) => Pixels.Clone(input.ObjectAlpha))
        { SelectedEngine = Pack(), ApiKey = () => "test-comfy-key" };

    [Theory]
    [InlineData(1024, 1024, "1K")]
    [InlineData(1250, 1250, "2K")]
    [InlineData(1300, 750, "1K")]
    [InlineData(1312, 768, "2K")]
    [InlineData(4000, 4000, "4K")]
    [InlineData(5000, 5000, "8K")]
    public void Auto_uses_real_pixel_dimensions_for_both_axes(int width, int height, string expected)
    {
        Assert.Equal(expected, NanoBanana.Resolution(NanoBanana.AutoResolution, NanoBanana.Model3, width, height));
        Assert.Equal("1K", NanoBanana.Resolution("1K", NanoBanana.Model3, width, height));
    }

    [Theory]
    [InlineData(false, "2K")]
    [InlineData(true, "1.5K")]
    public async Task Auto_fill_respects_server_tiers_using_the_uploaded_image_and_mask_frame(bool intermediateResolution, string expected)
    {
        var session = EditorSession.NewCanvas(1250, 1250, SKColors.White);
        session.SelectRect(new(125, 250, 700, 950));
        var connection = new PartnerImageTests.Connection { Server = Capabilities(intermediateResolution) };
        var settings = new Settings().OperationFor("nano-banana-3", AiTaskKind.GenerativeFill);
        Assert.Equal(NanoBanana.AutoResolution, settings.ApiQuality);

        await Service(connection).RunAsync(new EditorCommandService(session), new()
        {
            Task = AiTaskKind.GenerativeFill, Prompt = "Add a blue object",
            Settings = new() { Values = new() { [NanoBanana.MaskModeSetting] = NanoBanana.FullImage } },
        }, TestContext.Current.CancellationToken);
        Assert.Equal(expected, Assert.Single(connection.Graphs)["gpt"]!["inputs"]!["resolution"]!.GetValue<string>());
        Assert.Contains("apiMask", connection.Uploads);
        Assert.Equal("4K", NanoBanana.Resolution(NanoBanana.AutoResolution, NanoBanana.Model3, 1250, 1250, ["1K", "4K"]));
    }

    [Theory]
    [InlineData("1.5K", 1250, 1250, "1.5K")]
    [InlineData("1.5K", 1536, 1536, "1.5K")]
    [InlineData("1.5K", 1537, 1537, "2K")]
    [InlineData("1.5K", 1888, 1125, "1.5K")]
    [InlineData("1.5K", 2016, 1152, "2K")]
    [InlineData("1.25K", 1250, 1250, "1.25K")]
    [InlineData("1.25K", 1281, 1281, "2K")]
    public void Auto_chooses_an_advertised_intermediate_tier_only_if_both_axes_fit(
        string intermediate, int width, int height, string expected)
    {
        string[] advertised = ["2K", "custom", "1K", intermediate];
        Assert.Equal(expected, NanoBanana.Resolution(NanoBanana.AutoResolution, NanoBanana.Model3, width, height, advertised));
        Assert.Equal(intermediate, NanoBanana.Resolution(intermediate, NanoBanana.Model3, width, height, advertised));
    }

    [Theory]
    [InlineData(NanoBanana.ContextCrop)]
    [InlineData(NanoBanana.FullImage)]
    public async Task Fill_pairs_the_binary_mask_with_its_input_frame_and_places_an_editable_layer(string mode)
    {
        var session = EditorSession.NewCanvas(320, 192, SKColors.White);
        var selection = new SKRectI(212, 64, 252, 104);
        session.SelectRect(selection);
        var canvas = session.Document.Bounds;
        var frame = mode == NanoBanana.FullImage ? canvas : AutomaticAiMask.Geometry(selection, canvas).Bounds;
        using var blank = Pixels.NewColor(frame.Width, frame.Height);
        using var padded = NanoBanana.Pad(blank, out var content);
        var x = selection.Left - frame.Left + content.Left;
        var y = selection.Top - frame.Top + content.Top;
        var inspected = new List<(SKSizeI Size, SKColor First, SKColor Before, SKColor Inside, SKColor After)>();
        var connection = new PartnerImageTests.Connection
        {
            Server = Capabilities(),
            InspectUpload = image => inspected.Add(inspected.Count == 1 ? default
                : (new(image.Width, image.Height), image.GetPixel(0, 0), image.GetPixel(x - 1, y),
                    image.GetPixel(x, y), image.GetPixel(x + selection.Width, y))),
            DrawResult = image =>
            {
                image.Erase(SKColors.White);
                using var output = new SKCanvas(image);
                output.Scale((float)image.Width / padded.Width, (float)image.Height / padded.Height);
                using var paint = new SKPaint { Color = SKColors.CornflowerBlue };
                output.DrawRect(SKRect.Create(x + 7, y + 7, 26, 26), paint);
            },
        };
        using var reference = Pixels.NewColor(padded.Width, padded.Height);
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.GenerativeFill, Prompt = "Add a blue object", ReferenceImages = [reference],
            AlignMaskedEdits = false,
            Settings = new() { Values = new() { ["apiQuality"] = "2K", [NanoBanana.ThinkingSetting] = "MEDIUM", [NanoBanana.MaskModeSetting] = mode } },
        };

        await Service(connection).RunAsync(new EditorCommandService(session), request, TestContext.Current.CancellationToken);

        var settings = Assert.Single(connection.Graphs)["gpt"]!["inputs"]!;
        Assert.Equal(NanoBanana.Aspect(frame.Width, frame.Height), settings["resolution.aspect_ratio"]!.GetValue<string>());
        Assert.Equal("MEDIUM", settings["thinking_level"]!.GetValue<string>());
        Assert.Equal("2K", settings["resolution"]!.GetValue<string>());
        var graph = connection.Graphs[0];
        Assert.Equal("apiSource.png", FileAt(1));
        Assert.Equal("apiMask.png", FileAt(2));
        Assert.Equal("referenceImage1.png", FileAt(3));
        var source = inspected[connection.Uploads.IndexOf("apiSource")];
        var mask = inspected[connection.Uploads.IndexOf("apiMask")];
        Assert.Equal(new SKSizeI(padded.Width, padded.Height), source.Size);
        Assert.Equal(source.Size, mask.Size);
        Assert.Equal(SKColors.Black, mask.First);
        Assert.Equal(SKColors.Black, mask.Before);
        Assert.Equal(SKColors.White, mask.Inside);
        Assert.Equal(SKColors.Black, mask.After);
        Assert.NotNull(session.Document.ActiveLayer!.Mask);
        using var result = session.Flatten();
        Assert.Equal(SKColors.White, result.GetPixel(18, 96));
        Assert.Equal(SKColors.White, result.GetPixel(selection.Left - 20, selection.MidY));
        Assert.NotEqual(SKColors.White, result.GetPixel(selection.MidX, selection.MidY));
        session.Undo();
        Assert.Single(session.Document.Layers);

        string FileAt(int slot) => graph[settings[$"images.image_{slot}"]![0]!.GetValue<string>()]!["inputs"]!["image"]!.GetValue<string>();
    }

    [Theory]
    [InlineData(AiTaskKind.GenerateImage, 0, true)]
    [InlineData(AiTaskKind.ImageEdit, 1, false)]
    [InlineData(AiTaskKind.ImageEdit, 1, true)]
    public async Task Generation_and_unmasked_edit_use_the_official_node_without_a_mask(AiTaskKind task, int sourceCount, bool pixelPerfect)
    {
        var session = EditorSession.NewCanvas(160, 120, SKColors.White);
        var connection = new PartnerImageTests.Connection { Server = Capabilities() };
        await Service(connection).RunAsync(new EditorCommandService(session), new()
        {
            Task = task, Prompt = "Green glass", AlignMaskedEdits = pixelPerfect,
            Settings = new() { Values = new() { ["apiQuality"] = "8K", [NanoBanana.ThinkingSetting] = "HIGH" } },
        }, TestContext.Current.CancellationToken);

        var node = Assert.Single(connection.Graphs)["gpt"]!;
        Assert.Equal(NanoBanana.Node3, node["class_type"]!.GetValue<string>());
        Assert.Null(node["inputs"]!["model"]);
        Assert.Equal("8K", node["inputs"]!["resolution"]!.GetValue<string>());
        Assert.Equal("HIGH", node["inputs"]!["thinking_level"]!.GetValue<string>());
        Assert.Equal(sourceCount, connection.Uploads.Count);
        var result = session.Document.ActiveLayer!;
        if (task == AiTaskKind.ImageEdit && pixelPerfect)
        {
            Assert.NotNull(result.Mask);
            Assert.True(result.MaskEnabled);
            Assert.Equal(result.Pixels!.Info.Size, result.Mask.Info.Size);
        }
        else Assert.Null(result.Mask);
    }

    [Fact]
    public async Task Repeating_a_pixel_perfect_edit_appends_a_masked_variant()
    {
        var token = TestContext.Current.CancellationToken;
        var session = EditorSession.NewCanvas(160, 120, SKColors.White);
        var sourceLayer = session.ActiveLayer!.Id;
        var connection = new PartnerImageTests.Connection { Server = Capabilities() };
        var service = Service(connection);
        var editor = new EditorCommandService(session);
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.ImageEdit, Prompt = "Green glass", AlignMaskedEdits = true,
            CollectVariants = true, VariantSourceLayer = sourceLayer,
        };

        await service.RunAsync(editor, request, token);
        var group = session.AiVariantGroup;
        Assert.NotNull(group);
        Assert.NotNull(Assert.Single(group.Children).Mask);

        await service.RunAsync(editor, request with { AppendToVariants = group.Id }, token);
        group = session.AiVariantGroup;
        Assert.NotNull(group);
        Assert.Equal(2, group.Children.Count);
        Assert.False(group.Children[0].Visible);
        Assert.True(group.Children[1].Visible);
        Assert.NotNull(group.Children[1].Mask);
        Assert.Equal(2, session.Document.Layers.Count);
    }

    [Fact]
    public async Task Reference_limit_reserves_both_the_source_and_mask_before_uploading()
    {
        var session = EditorSession.NewCanvas(96, 96);
        session.SelectRect(new(20, 20, 40, 40));
        using var reference = Pixels.NewColor(20, 20);
        var connection = new PartnerImageTests.Connection { Server = Capabilities() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(connection).RunAsync(new EditorCommandService(session), new()
        {
            Task = AiTaskKind.GenerativeFill, ReferenceImages = Enumerable.Repeat(reference, 13).ToArray(),
        }, TestContext.Current.CancellationToken));
        Assert.Empty(connection.Uploads);
    }

    [AvaloniaFact]
    public async Task Advanced_settings_save_resolution_thinking_and_mask_mode_together()
    {
        var window = new MainWindow();
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            window.AiTasks.SelectedEngine = window.AiTasks.Engines.Profiles.Single(engine => engine.Id == Pack().Id);
            var pending = AiDialogs.Advanced(window, window.Settings, window.AiTasks, AiTaskKind.GenerativeFill,
                new AiOperationSettings(), deferSave: true);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var combos = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            Assert.All(combos, item => Assert.Equal(Palette.FieldRadius, item.CornerRadius));
            Assert.Single(combos, item => item.Items.OfType<string>().Contains("8K")).SelectedItem = "8K";
            Assert.Single(combos, item => item.Items.OfType<string>().Contains("MEDIUM")).SelectedItem = "MEDIUM";
            var crop = Locale.T("Context crop");
            var full = Locale.T("Full image");
            var mask = Assert.Single(combos, item => Avalonia.Automation.AutomationProperties.GetName(item) == Locale.T("Mask input"));
            Assert.Equal(new[] { crop, full }, mask.Items.OfType<string>());
            Assert.Equal(crop, mask.SelectedItem);
            var cropHint = Locale.T("More detail in the selection. Resolution applies to the crop.");
            var fullHint = Locale.T("Uses the full scene. Resolution applies to the whole image.");
            var hint = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), item => item.Text == cropHint);
            Assert.True(Screenshots.Save(dialog, "nano-banana-3-mask-context-crop"));
            mask.SelectedItem = full;
            Assert.Equal(fullHint, hint.Text);
            Assert.True(Screenshots.Save(dialog, "nano-banana-3-mask-full-image"));
            mask.SelectedItem = crop;
            Assert.Equal(cropHint, hint.Text);
            mask.SelectedItem = full;
            dialog.Close(true);
            Assert.True(await pending);
            var saved = window.Settings.OperationFor(Pack().Id, AiTaskKind.GenerativeFill, true);
            Assert.Equal("8K", saved.ApiQuality);
            Assert.Equal("MEDIUM", saved.NanoBananaThinkingLevel);
            Assert.Equal(NanoBanana.FullImage, saved.NanoBananaMaskMode);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task Official_schema_supports_all_resolutions_and_includes_thinking_in_estimates()
    {
        var server = Capabilities();
        var url = Environment.GetEnvironmentVariable("COMPOSA_PARTNER_SCHEMA_TEST_URL");
        if (!string.IsNullOrEmpty(url))
        {
            using var client = new ComfyClient(url);
            (_, server) = await client.TestConnectionAsync(TestContext.Current.CancellationToken);
        }
        Assert.True(EngineCompatibility.Check(Pack(), server).IsCompatible);
        Assert.Equal(["1K", "2K", "4K", "8K"], PartnerPricing.Choices(server, NanoBanana.Model3, "resolution"));
        Assert.Equal(["MINIMAL", "MEDIUM", "HIGH"], PartnerPricing.Choices(server, NanoBanana.Model3, "thinking_level"));
        Assert.Equal(0.048048 + 0.010725, PartnerPricing.Estimate(server, NanoBanana.Model3, "1K", "Custom", 2, 1, "MEDIUM")!.MinimumUsd, 8);
    }
}
