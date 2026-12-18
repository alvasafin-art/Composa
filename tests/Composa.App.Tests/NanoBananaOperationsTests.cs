using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;

using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class NanoBananaOperationsTests
{
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="48" height="32"><rect x="2" y="2" width="20" height="20" fill="red"/></svg>""";

    [Theory]
    [InlineData(AiTaskKind.GenerateSvg, PartnerNodes.NanoBananaSvg)]
    [InlineData(AiTaskKind.DecomposeImage, NanoBanana.Node3)]
    [InlineData(AiTaskKind.Upscale, PartnerNodes.NanoBananaUpscale)]
    public async Task Comfy_checks_the_current_server_before_uploading_and_applies_the_native_output(AiTaskKind task, string neededNode)
    {
        var connection = new ComfyConnection(task);
        var service = new AiTaskService(() => "http://localhost:8188",
            Path.Combine(AppContext.BaseDirectory, "ai", "engines"), _ => connection) { ApiKey = () => "test" };
        var session = EditorSession.NewCanvas(48, 32, SKColors.White);
        var request = new AiTaskRequest
        {
            Task = task, EngineId = "nano-banana-3", Prompt = "A red square",
            Settings = new AiGenerationSettings { Values = new() { ["apiQuality"] = "2K" } }
        };
        var token = TestContext.Current.CancellationToken;
        await service.TestConnectionAsync(token);
        connection.Nodes.Remove(neededNode);
        var editor = new EditorCommandService(session);
        var failure = await Assert.ThrowsAsync<AiOperationUnavailableException>(() => service.RunAsync(editor, request, token));
        Assert.Contains(neededNode, failure.Message);
        Assert.Equal(0, connection.Uploads);
        Assert.Null(connection.Graph);
        Assert.Equal(0, session.History.Count);

        connection.Nodes.Add(neededNode);
        await service.RunAsync(editor, request, token);
        Assert.NotNull(connection.Graph);
        Assert.Equal(1, connection.Uploads);
        Assert.Equal(1, session.History.Count);
        if (task == AiTaskKind.GenerateSvg)
        {
            Assert.Equal("SaveSVGNode", connection.Graph["saveSvg"]!["class_type"]!.ToString());
            Assert.Equal(Svg, Encoding.UTF8.GetString(session.ActiveLayer!.SmartObject!.OriginalSvg.Span));
        }
        else if (task == AiTaskKind.DecomposeImage)
        {
            Assert.Contains("background first", connection.Graph["gpt"]!["inputs"]!["prompt"]!.ToString());
            var group = session.Document.Layers.First(layer => layer.Children.Count > 0);
            Assert.Equal(new[] { "Layer 2", "Layer 1", "Background" }, group.Children.Select(layer => layer.Name));
        }
        else
        {
            Assert.Equal("2K", connection.Graph["upscale"]!["inputs"]!["resolution"]!.ToString());
            Assert.Equal((96, 64), (session.Document.Width, session.Document.Height));
        }
    }

    [Fact]
    public async Task Direct_preflight_queries_the_selected_model_and_never_posts_a_generation()
    {
        using var handler = new CapabilityHandler();
        using var client = new HttpClient(handler);
        var token = TestContext.Current.CancellationToken;
        var google = DirectImageApi.Parse("https://generativelanguage.googleapis.com");
        foreach (var task in new[] { AiTaskKind.GenerateSvg, AiTaskKind.DecomposeImage, AiTaskKind.Upscale })
            await NanoBananaApiCapabilities.VerifyAsync(google, NanoBanana.Model3, task, "fixture", token, client);
        Assert.Equal("/v1beta/models/gemini-nano-banana-3", handler.Path);
        Assert.Equal("fixture", handler.Key);
        handler.Body = """{"name":"models/another-model"}""";
        await Assert.ThrowsAsync<AiOperationUnavailableException>(() =>
            NanoBananaApiCapabilities.VerifyAsync(google, NanoBanana.Model3, AiTaskKind.GenerateSvg, "fixture", token, client));

        handler.Body = """{"id":"google/gemini-nano-banana-3","endpoints":[{"supported_parameters":{"resolution":{"values":["1K","8K"]}}}]}""";
        var openRouter = DirectImageApi.Parse("https://openrouter.ai/api/v1");
        await Assert.ThrowsAsync<AiOperationUnavailableException>(() =>
            NanoBananaApiCapabilities.VerifyAsync(openRouter, GeminiImageProfile.GatewayModel, AiTaskKind.Upscale, "fixture", token, client));
        Assert.Equal("/api/v1/images/models/google/gemini-nano-banana-3/endpoints", handler.Path);
        Assert.Equal("fixture", handler.Key);
    }

    [AvaloniaTheory]
    [InlineData("en", "AI operation unavailable")]
    [InlineData("ru", "Операция ИИ недоступна")]
    public async Task Launch_shows_the_standard_warning_when_the_selected_server_loses_svg(string language, string title)
    {
        var previousLanguage = Locale.Language;
        Locale.Language = language;
        var connection = new ComfyConnection(AiTaskKind.GenerateSvg);
        var window = new MainWindow(null, _ => connection) { Width = 900, Height = 650 };
        try
        {
            window.Settings.ComfyServerUrl = connection.Address.ToString();
            window.Settings.AiTaskEngineIds[AiTaskKind.GenerateSvg.ToString()] = "nano-banana-3";
            window.AiTasks.ApiKey = () => "fixture";
            window.Show();
            var session = EditorSession.NewCanvas(48, 32, SKColors.White);
            window.AddSession(session);
            var token = TestContext.Current.CancellationToken;
            await window.AiTasks.TestConnectionAsync(token);
            connection.Nodes.Remove(PartnerNodes.NanoBananaSvg);

            var launch = window.RunAiForTests(AiTaskKind.GenerateSvg, "A red square");
            for (var attempt = 0; !window.OwnedWindows.Any() && !launch.IsCompleted && attempt < 60; attempt++)
                await Task.Delay(15, token);
            var warning = Assert.Single(window.OwnedWindows);
            Assert.IsType<Composa.App.Dialogs.DialogWindow>(warning);
            Assert.Equal(title, warning.Title);
            Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text?.Contains(PartnerNodes.NanoBananaSvg, StringComparison.Ordinal) == true);
            Assert.Null(connection.Graph);
            Assert.Equal(0, connection.Uploads);
            warning.Close();
            await launch;
        }
        finally
        {
            foreach (var warning in window.OwnedWindows.ToArray()) warning.Close();
            window.Close();
            Locale.Language = previousLanguage;
        }
    }

    private sealed class CapabilityHandler : HttpMessageHandler
    {
        internal string Body { get; set; } = """{"name":"models/gemini-nano-banana-3"}""";
        internal string? Path { get; private set; }
        internal string? Key { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Path = request.RequestUri!.AbsolutePath;
            Key = request.Headers.Authorization?.Parameter ??
                request.Headers.GetValues("x-goog-api-key").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ComfyConnection(AiTaskKind task) : IComfyConnection
    {
        internal readonly HashSet<string> Nodes = ["LoadImage", "SaveImage", "SaveSVGNode",
            PartnerNodes.NanoBananaSvg, NanoBanana.Node3, PartnerNodes.NanoBananaUpscale];
        internal JsonObject? Graph { get; private set; }
        internal int Uploads { get; private set; }
        public ComfyServerAddress Address { get; } = ComfyServerAddress.Parse("http://localhost:8188");
        public TimeSpan ConnectionTimeout { get; set; }

        public Task<(ComfyServerInfo, ComfyServerCapabilities)> TestConnectionAsync(CancellationToken cancellationToken) =>
            Task.FromResult((new ComfyServerInfo("0.50.0", "Windows", null, []), Schema()));

        private ComfyServerCapabilities Schema()
        {
            using var json = JsonDocument.Parse("""
                {"GeminiNanoBanana3":{"input":{"required":{"resolution":["COMBO",{"options":["1K","2K","4K","8K"]}],
                "thinking_level":["COMBO",{"options":["MINIMAL","MEDIUM","HIGH"]}]}}}}
                """);
            return ComfyClient.ParseCapabilities(json.RootElement) with { NodeTypes = [..Nodes] };
        }

        public Task<string> UploadPngAsync(string semantic, SKBitmap image, CancellationToken cancellationToken)
        {
            Uploads++;
            return Task.FromResult("source.png");
        }

        public Task<ComfyExecutionResult> ExecuteAsync(JsonObject workflow, IProgress<AiOperationState>? progress, CancellationToken cancellationToken)
        {
            Graph = workflow;
            IReadOnlyList<ComfyImageReference> files = task switch
            {
                AiTaskKind.GenerateSvg => [new("output.svg", "", "output", "saveSvg"), Image(0)],
                AiTaskKind.DecomposeImage => [Image(0), Image(1), Image(2)],
                _ => [Image(0)]
            };
            return Task.FromResult(new ComfyExecutionResult("prompt", JsonDocument.Parse("{}"), files));
        }

        private static ComfyImageReference Image(int index) => new($"image-{index}.png", "", "output", "save");

        public Task<SKBitmap> DownloadAsync(ComfyImageReference image, CancellationToken cancellationToken) =>
            Task.FromResult(Pixels.NewColor(96, 64));

        public Task<byte[]> DownloadSvgAsync(ComfyImageReference image, CancellationToken cancellationToken) =>
            Task.FromResult(Encoding.UTF8.GetBytes(Svg));

        public void Dispose() { }
    }
}
