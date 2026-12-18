using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class GeminiImageTests
{
    private const string Address = "https://generativelanguage.googleapis.com/v1beta";
    private static DirectImageGenerator Model(AiTaskKind task) =>
        new(ImageGenerationRoute.DirectApi, "", Address, NanoBanana.Model3) { Task = task };

    [Theory]
    [InlineData("https://openrouter.ai/api/v1", ImageApiProvider.OpenRouter, "resolution", "input_references")]
    [InlineData("https://polza.ai/api/v1", ImageApiProvider.Polza, "image_resolution", "images")]
    public async Task The_same_model_uses_each_gateways_documented_image_parameters(string address, ImageApiProvider provider,
        string resolutionField, string referenceField)
    {
        var generator = new DirectImageGenerator(ImageGenerationRoute.DirectApi, "", address, GeminiImageProfile.GatewayModel);
        Assert.Equal(provider, generator.Api.Provider);
        Assert.NotNull(generator.GatewayProfileId);
        Assert.False(generator.HasGeminiProfile);
        Assert.Null((generator with { ModelFamily = ImageModelFamily.Basic }).GatewayProfileId);
        Assert.Equal(14, generator.ReferenceLimit(AiTaskKind.GenerateImage));
        Assert.Equal(12, generator.ReferenceLimit(AiTaskKind.GenerativeFill));
        var settings = new Dictionary<string, object?>
        {
            ["apiQuality"] = "8K", [GeminiImageProfile.BackgroundSetting] = "transparent",
            [NanoBanana.ThinkingSetting] = "HIGH", [GeminiImageProfile.WebSearchSetting] = true
        };
        using var body = generator.Api.CreateBody(generator.Model, "A leaf", 900, 1600, new([[1]]), settings);
        using var json = JsonDocument.Parse(await body.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var input = provider == ImageApiProvider.Polza ? json.RootElement.GetProperty("input") : json.RootElement;
        Assert.Equal("8K", input.GetProperty(resolutionField).GetString());
        Assert.Equal("transparent", input.GetProperty("background").GetString());
        Assert.Equal("9:16", input.GetProperty("aspect_ratio").GetString());
        Assert.Single(input.GetProperty(referenceField).EnumerateArray());
        Assert.False(input.TryGetProperty("thinking_level", out _));
        Assert.False(input.TryGetProperty("tools", out _));
    }

    [AvaloniaTheory]
    [InlineData("https://openrouter.ai/api/v1", "openrouter")]
    [InlineData("https://polza.ai/api/v1", "polza")]
    public async Task Gateway_model_settings_show_resolution_and_background_without_native_gemini_controls(string address, string name)
    {
        var previousLanguage = Locale.Language;
        var window = new MainWindow { Width = 850, Height = 670 };
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            Locale.Language = "ru";
            var generator = new DirectImageGenerator(ImageGenerationRoute.DirectApi, "", address, GeminiImageProfile.GatewayModel);
            var profile = new AiOperationSettings { ApiQuality = "2K", NanoBananaBackground = "transparent" };
            var pending = AiDialogs.Advanced(window, window.Settings, task: AiTaskKind.GenerateImage,
                initialProfile: profile, deferSave: true, directEngine: generator.PromptProfile(), direct: generator);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var combos = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            Assert.Contains(combos, field => field.Items.OfType<string>().Contains("8K"));
            Assert.Contains(combos, field => field.Items.OfType<string>().Contains(Locale.T("Transparent")));
            Assert.DoesNotContain(combos, field => field.Items.OfType<string>().Contains("HIGH"));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), field => field.Text == Locale.T("Google web search"));
            Assert.True(Screenshots.Save(dialog, "nano-banana-3-" + name + "-settings"));
            dialog.Close(false);
            Assert.False(await pending);
        }
        finally
        {
            Locale.Language = previousLanguage;
            window.Close();
        }
    }


    [Fact]
    public async Task Gemini_protocol_keeps_a_third_party_base_path_for_discovery_and_generation()
    {
        const string gateway = "https://images.example.test/google/v1beta";
        var generator = Model(AiTaskKind.GenerateImage) with { ApiAddress = gateway, ApiProvider = ImageApiProvider.Gemini };
        Assert.True(generator.HasGeminiProfile);
        Assert.Equal(gateway + "/models?pageSize=1000", generator.Api.CatalogEndpoint.AbsoluteUri);
        Assert.Equal(gateway + "/interactions", generator.Api.CredentialEndpoint.AbsoluteUri);
        using var handler = new GatewayHandler();
        using var client = new HttpClient(handler);
        var token = TestContext.Current.CancellationToken;
        Assert.True(await NanoBananaApiCapabilities.ReadAsync(generator.Api, generator.Model, "fixture", token, client));
        using var reply = await generator.RunGeminiAsync(AiTaskKind.GenerateImage, "leaf", 1300, 1300, null, null, token,
            draftKey: "fixture", transport: client);
        Assert.Equal(new[] { gateway + "/models/" + NanoBanana.Model3, gateway + "/interactions" }, handler.Addresses);
    }

    private sealed class GatewayHandler : HttpMessageHandler
    {
        internal List<string> Addresses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Addresses.Add(request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            if (request.Method == HttpMethod.Get)
                return new(System.Net.HttpStatusCode.OK)
                    { Content = new StringContent("""{"name":"models/gemini-nano-banana-3"}""") };
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("2K", body.RootElement.GetProperty("response_format").GetProperty("image_size").GetString());
            using var bitmap = Pixels.NewColor(4, 4);
            bitmap.Erase(SKColors.Green);
            var image = Convert.ToBase64String(DirectImageEdit.EncodePng(bitmap));
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    status = "completed",
                    steps = new[] { new { type = "model_output", content = new[] { new { type = "image", data = image, mime_type = "image/png" } } } }
                }))
            };
        }
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(NanoBanana.ContextCrop, true, false)]
    [InlineData(null, false, true)]
    [InlineData(NanoBanana.ContextCrop, false, false)]
    public void Api_mask_and_source_use_the_same_full_or_cropped_frame(string? mode, bool gemini, bool full)
    {
        var session = EditorSession.NewCanvas(560, 420, SKColors.White);
        var selectionBounds = new SKRectI(372, 168, 394, 190);
        session.SelectRect(selectionBounds);
        var values = new Dictionary<string, object?>();
        if (mode != null) values[NanoBanana.MaskModeSetting] = mode;
        var request = new AiTaskRequest
        {
            Task = AiTaskKind.GenerativeFill, AlignMaskedEdits = false,
            Settings = new() { Values = values }
        };
        var generator = gemini ? Model(request.Task) : new DirectImageGenerator(ImageGenerationRoute.DirectApi, "",
            "https://openrouter.ai/api/v1", GeminiImageProfile.GatewayModel) { Task = request.Task };
        using var inputs = AiTaskInputPreparer.Prepare(session, request);
        using var edit = new DirectImageEdit(inputs, request, generator);
        var settings = edit.ResolutionSettings(generator, values, gemini);
        var frame = full ? session.Document.Bounds : AutomaticAiMask.Geometry(selectionBounds, session.Document.Bounds).Bounds;
        Assert.Equal(frame.Width, settings[ImageApiOptions.TargetWidth]);
        Assert.Equal(frame.Height, settings[ImageApiOptions.TargetHeight]);
        var files = edit.Encode(inputs, session.Selection, gemini, TestContext.Current.CancellationToken);
        using var source = SKBitmap.Decode(files.Images[0]);
        using var mask = SKBitmap.Decode(gemini ? files.Mask! : files.Images[^1]);
        Assert.Equal(source.Info.Size, mask.Info.Size);
        Assert.Equal(SKColors.Black, mask.GetPixel(0, 0));
        Assert.Contains(SKColors.White, mask.Pixels);
    }

    [Fact]
    public void Models_expose_operations_only_on_the_supported_connection()
    {
        var model = Model(AiTaskKind.DecomposeImage);
        Assert.Equal(Address + "/interactions", DirectImageApi.Parse(Address).CredentialEndpoint.AbsoluteUri);
        Assert.Equal(Address + "/models?pageSize=1000", DirectImageApi.Parse(Address).CatalogEndpoint.AbsoluteUri);
        var catalog = new[] { (NanoBanana.Model3, "Nano Banana 3"), ("another-model", "Another model") };
        Assert.Empty(ImageOperationModels.DirectChoices(model, catalog, null, apiEnabled: false));
        Assert.Empty(ImageOperationModels.DirectChoices(model with { ApiAddress = "https://polza.ai/api/v1" }, catalog, null, apiEnabled: true));
        Assert.Equal(NanoBanana.Model3, Assert.Single(ImageOperationModels.DirectChoices(model, catalog, null, apiEnabled: true)).Identifier);
        Assert.Contains(ImageOperationModels.DirectChoices(model with { Task = AiTaskKind.Upscale }, catalog, null, apiEnabled: true),
            engine => engine.Identifier == NanoBanana.Model3);
        Assert.Empty(ImageOperationModels.DirectChoices(model with { ModelFamily = ImageModelFamily.Basic }, catalog, null, apiEnabled: true));
        Assert.Equal("/v1/images/edits", DirectImageApi.Parse("https://openrouter.ai/v1", ImageApiProvider.OpenAiImages).Endpoint(true).AbsolutePath);
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.DarkNeutral, 1120, ImageApiProvider.Gemini, "Google Gemini", Address)]
    [InlineData("en", EditorTheme.Classic, 900, ImageApiProvider.Gemini, "Google Gemini", Address)]
    [InlineData("en", EditorTheme.LightNeutral, 1024, ImageApiProvider.Gemini, "Google Gemini", Address)]
    [InlineData("ru", EditorTheme.DarkNeutral, 1120, ImageApiProvider.OpenRouter, "OpenRouter", "https://openrouter.ai/api/v1")]
    public async Task Provider_and_family_are_selected_in_the_real_connection_settings(string language, EditorTheme theme, int width,
        ImageApiProvider providerSetting, string providerLabel, string address)
    {
        var previousLanguage = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        var owner = new Window { Width = width, Height = 830 };
        owner.Show();
        var settings = new Settings { ImageGenerationRoute = ImageGenerationRoute.DirectApi };
        settings.ImageOperationApiModels[AiTaskKind.GenerateImage] = NanoBanana.Model3;
        var engine = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            var pending = AiDialogs.SettingsDialog(owner, settings, engine, page: 5);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(owner.OwnedWindows);
            var disclosure = Assert.Single(dialog.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(), item =>
                Avalonia.Automation.AutomationProperties.GetName(item) == Locale.T("Provider and model profile") ||
                Avalonia.Automation.AutomationProperties.GetName(item) == "Провайдер и профиль модели");
            disclosure.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            var combos = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            var provider = Assert.Single(combos, field => field.Name == "ImageApiProvider");
            var family = Assert.Single(combos, field => field.Name == "ImageApiModelFamily");
            Assert.DoesNotContain("Polza AI", provider.Items.Cast<object>());
            Assert.Equal(Locale.T("Auto"), provider.SelectedItem);
            Assert.Equal(Locale.T("Auto"), family.SelectedItem);
            provider.SelectedItem = providerLabel;
            family.SelectedItem = "Nano Banana 3";
            Dispatcher.UIThread.RunJobs();
            var model = providerSetting == ImageApiProvider.Gemini ? NanoBanana.Model3 : GeminiImageProfile.GatewayModel;
            Assert.Equal(address, Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(),
                field => field.Name == "ImageGenerationApiUrl").Text);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBox>(), field => field.Text == model);
            if (providerSetting == ImageApiProvider.Gemini)
                Assert.True(Screenshots.Save(dialog, $"gemini-{language}-{theme}-connection"));
            if (language == "ru" && providerSetting == ImageApiProvider.Gemini)
            {
                provider.IsDropDownOpen = true;
                Assert.True(Screenshots.Save(dialog, "gemini-ru-connection-providers"));
                provider.IsDropDownOpen = false;
                family.IsDropDownOpen = true;
                Assert.True(Screenshots.Save(dialog, "gemini-ru-connection-families"));
                family.IsDropDownOpen = false;
            }
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Equal(providerSetting, settings.ImageApiProvider);
            Assert.Equal(ImageModelFamily.NanoBanana3, settings.ImageModelFamily);
            Assert.Equal(model, settings.ImageGenerationApiModel);
            var generator = DirectImageGenerator.For(settings, AiTaskKind.GenerateImage);
            Assert.Equal(model, generator.Model);
            Assert.Equal(providerSetting == ImageApiProvider.Gemini, generator.HasGeminiProfile);
            Assert.Equal(GeminiImageProfile.GatewayEngineId(providerSetting), generator.GatewayProfileId);
        }
        finally
        {
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
            owner.Close();
        }
    }

    [Theory]
    [InlineData(AiTaskKind.GenerativeFill, 900, "1K")]
    [InlineData(AiTaskKind.GenerativeFill, 1250, "2K")]
    [InlineData(AiTaskKind.GenerativeFill, 3100, "2K")]
    [InlineData(AiTaskKind.ImageEdit, 3100, "4K")]
    [InlineData(AiTaskKind.Upscale, 3100, "4K")]
    public void Native_auto_uses_the_tiers_for_each_operation(AiTaskKind task, int size, string expected)
    {
        var files = new DirectImageFiles([[1]], task == AiTaskKind.GenerativeFill ? [2] : null);
        var request = GeminiImageApi.CreateRequest(NanoBanana.Model3, task, "Edit", size, size, files, settings: null);
        Assert.Equal(expected, request["response_format"]!["image_size"]!.GetValue<string>());
    }

    [Fact]
    public void Native_mask_search_and_upscale_have_distinct_request_shapes()
    {
        var settings = new Dictionary<string, object?>
        {
            ["apiQuality"] = "2K", [GeminiImageProfile.BackgroundSetting] = "transparent",
            [GeminiImageProfile.WebSearchSetting] = true, [GeminiImageProfile.ImageSearchSetting] = true
        };
        var input = new DirectImageFiles([[1], [2]], [3]);
        var fill = GeminiImageApi.CreateRequest(NanoBanana.Model3, AiTaskKind.GenerativeFill, "Change the leaf", 1024, 1024, input, settings);
        Assert.Equal("base_image", fill["input"]![1]!["annotations"]![0]!["reference_type"]!.GetValue<string>());
        Assert.Equal("mask", fill["input"]![2]!["annotations"]![0]!["reference_type"]!.GetValue<string>());
        Assert.Null(fill["input"]![3]!["annotations"]);
        Assert.Null(fill["tools"]);
        Assert.Null(fill["response_format"]!["aspect_ratio"]);
        var generate = GeminiImageApi.CreateRequest(NanoBanana.Model3, AiTaskKind.GenerateImage, "A leaf", 640, 640, null, settings);
        Assert.Equal("transparent", generate["response_format"]!["background"]!.GetValue<string>());
        Assert.Equal(2, generate["tools"]![0]!["search_types"]!.AsArray().Count);
        var upscale = GeminiImageApi.CreateRequest(NanoBanana.Model3, AiTaskKind.Upscale, "", 0, 0, new([[1]]), settings);
        Assert.Equal("upscale", upscale["generation_config"]!["image_config"]!["task"]!.GetValue<string>());
        Assert.Equal("2K", upscale["response_format"]!["image_size"]!.GetValue<string>());
        Assert.Null(upscale["response_format"]!["aspect_ratio"]);
        Assert.Single(upscale["input"]!.AsArray());
    }

    [Fact]
    public void A_2k_generation_fitted_to_a_smaller_canvas_retains_pixels_when_reopened()
    {
        var session = EditorSession.NewCanvas(256, 256);
        using var original = Pixels.NewColor(2048, 2048);
        original.Erase(SKColors.CornflowerBlue);
        using (var draw = new SKCanvas(original))
        using (var ink = new SKPaint { Color = SKColors.Black })
            draw.DrawRect(1024, 1024, 1, 1, ink);
        var base64 = Convert.ToBase64String(DirectImageEdit.EncodePng(original));
        using var response = JsonDocument.Parse($$"""
            {"steps":[{"type":"model_output","content":[{"type":"image","mime_type":"image/png","data":"{{base64}}"}]}]}
            """);
        using var generated = GeminiImageApi.ReadResult(response.RootElement);
        var image = generated.TakeFirst();
        AiTaskService.Insert(new EditorCommandService(session), AiTaskKind.GenerateImage, AiOutputMode.NewLayer,
            [image], session.Document.Bounds);
        using var bytes = new MemoryStream();
        ProjectFile.Write(session.Document, bytes);
        bytes.Position = 0;
        var document = ProjectFile.Read(bytes);
        var layer = document.ActiveLayer!;
        Assert.Equal(2048, layer.Pixels!.Width);
        Assert.Equal(256, layer.Transform.Width);
        var restored = new EditorSession(document);
        restored.SetTransform(layer, layer.Transform with { Width = 2048, Height = 2048 });
        Assert.Equal(SKColors.Black, layer.Pixels.GetPixel(1024, 1024));
        Assert.Equal(SKColors.CornflowerBlue, layer.Pixels.GetPixel(1025, 1024));
        Assert.Equal(2048, layer.Transform.Width);
    }

    [Fact]
    public void Mixed_svg_import_keeps_text_and_groups_editable_with_the_embedded_source()
    {
        using var bitmap = Pixels.NewColor(4, 4);
        bitmap.Erase(SKColors.Red);
        var image = Convert.ToBase64String(DirectImageEdit.EncodePng(bitmap));
        var svg = Encoding.UTF8.GetBytes($"""
            <svg xmlns="http://www.w3.org/2000/svg" width="320" height="160">
              <g id="Poster">
                <rect width="320" height="160" fill="#fff"/>
                <image x="12" y="12" width="32" height="32" href="data:image/png;base64,{image}"/>
                <text x="52" y="42" font-size="18">Editable headline</text>
              </g>
            </svg>
            """);
        using var input = new MemoryStream(svg, writable: false);
        var design = Assert.IsType<Document>(SvgImporter.ReadVectors(input));
        var layers = Assert.Single(design.Layers).Children;
        Assert.NotNull(layers[0].Shape);
        Assert.Equal(4, layers[1].Pixels!.Width);
        Assert.Equal("Editable headline", layers[2].Text!.Text);
        var canvas = EditorSession.NewCanvas(256, 256);
        canvas.PlaceSmartObject(design, "Poster", originalSvg: svg);
        using var file = new MemoryStream();
        ProjectFile.Write(canvas.Document, file);
        file.Position = 0;
        var reopened = ProjectFile.Read(file);
        Assert.Equal(svg, reopened.ActiveLayer!.SmartObject!.OriginalSvg.ToArray());
    }

    [AvaloniaTheory]
    [InlineData("ru", EditorTheme.DarkNeutral, 720)]
    [InlineData("en", EditorTheme.Classic, 850)]
    [InlineData("en", EditorTheme.LightNeutral, 680)]
    public async Task Updated_settings_render_and_save(string language, EditorTheme theme, int width)
    {
        var oldLanguage = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var oldTheme = app.CurrentTheme;
        var window = new MainWindow { Width = width, Height = 670 };
        window.Settings.CheckForUpdates = false;
        window.Show();
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            var id = $"gemini-{language}-{theme}";
            var profile = new AiOperationSettings { ApiQuality = "2K", NanoBananaBackground = "transparent", GeminiWebSearch = true };
            AiOperationSettings? saved = null;
            var pending = AiDialogs.Advanced(window, window.Settings, task: AiTaskKind.GenerateImage,
                initialProfile: profile, acceptDraft: value => saved = value, deferSave: true,
                showImageSize: false, directEngine: Model(AiTaskKind.GenerateImage).PromptProfile());
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), item => item.Text == Locale.T("Google web search"));
            Assert.True(Screenshots.Save(dialog, id + "-generation"));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Equal("transparent", saved!.NanoBananaBackground);
            Assert.True(saved.GeminiWebSearch);

            var upscale = AiDialogs.Upscale(window, window.Settings, 1024, 1024, false,
                ImageOperationModels.DirectChoice(Model(AiTaskKind.Upscale)));
            Dispatcher.UIThread.RunJobs();
            dialog = Assert.Single(window.OwnedWindows);
            var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
            Assert.Equal(new[] { Locale.T("Auto"), "2K", "4K" }, picker.Items.OfType<string>());
            Assert.Equal(Locale.T("Auto"), picker.SelectedItem);
            if (language == "ru") Assert.True(Screenshots.Save(dialog, id + "-upscale"));
            picker.SelectedItem = "4K";
            dialog.Close(true);
            Assert.NotNull(await upscale);
            Assert.Equal("4K", window.Settings.OperationFor(GeminiImageProfile.EngineId, AiTaskKind.Upscale).ApiQuality);
        }
        finally
        {
            Locale.Language = oldLanguage;
            app.ApplyTheme(oldTheme);
            window.Close();
        }
    }
}
