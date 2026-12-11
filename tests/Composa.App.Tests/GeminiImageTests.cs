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

    [Fact]
    public void Models_expose_operations_only_on_the_supported_connection()
    {
        var model = Model(AiTaskKind.DecomposeImage);
        Assert.Equal(GeminiImageApi.Endpoint, DirectImageApi.Parse(Address).CredentialEndpoint);
        Assert.Equal(GeminiImageApi.Models, DirectImageApi.Parse(Address).CatalogEndpoint);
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
    [InlineData("ru", EditorTheme.DarkNeutral, 1120)]
    [InlineData("en", EditorTheme.Classic, 900)]
    [InlineData("en", EditorTheme.LightNeutral, 1024)]
    public async Task Provider_and_family_are_selected_in_the_real_connection_settings(string language, EditorTheme theme, int width)
    {
        var previousLanguage = Locale.Language;
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        var owner = new Window { Width = width, Height = 830 };
        owner.Show();
        var settings = new Settings { ImageGenerationRoute = ImageGenerationRoute.DirectApi };
        var engine = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        try
        {
            Locale.Language = language;
            app.ApplyTheme(theme);
            var pending = AiDialogs.SettingsDialog(owner, settings, engine, page: 5);
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(owner.OwnedWindows);
            var combos = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            var provider = Assert.Single(combos, field => field.Name == "ImageApiProvider");
            var family = Assert.Single(combos, field => field.Name == "ImageApiModelFamily");
            Assert.Equal(Locale.T("Auto"), provider.SelectedItem);
            Assert.Equal(Locale.T("Auto"), family.SelectedItem);
            provider.SelectedItem = "Google Gemini";
            family.SelectedItem = "Nano Banana 3";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Address, Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(),
                field => field.Name == "ImageGenerationApiUrl").Text);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBox>(), field => field.Text == NanoBanana.Model3);
            Assert.True(Screenshots.Save(dialog, $"gemini-{language}-{theme}-connection"));
            if (language == "ru")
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
            Assert.Equal(ImageApiProvider.Gemini, settings.ImageApiProvider);
            Assert.Equal(ImageModelFamily.NanoBanana3, settings.ImageModelFamily);
            Assert.Equal(NanoBanana.Model3, settings.ImageGenerationApiModel);
            Assert.True(DirectImageGenerator.For(settings, AiTaskKind.GenerateImage).HasGeminiProfile);
        }
        finally
        {
            Locale.Language = previousLanguage;
            app.ApplyTheme(previousTheme);
            owner.Close();
        }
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
                Model(AiTaskKind.Upscale).PromptProfile());
            Dispatcher.UIThread.RunJobs();
            dialog = Assert.Single(window.OwnedWindows);
            var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
            Assert.Equal(new[] { "2K", "4K", "8K" }, picker.Items.OfType<string>());
            if (language == "ru") Assert.True(Screenshots.Save(dialog, id + "-upscale"));
            picker.SelectedItem = "4K";
            dialog.Close(true);
            Assert.True(await upscale);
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
