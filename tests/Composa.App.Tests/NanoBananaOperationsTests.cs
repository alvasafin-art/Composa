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
    public async Task Comfy_reuses_cached_capabilities_and_applies_the_native_output(AiTaskKind task, string neededNode)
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
        connection.Nodes.Remove(neededNode);
        await service.TestConnectionAsync(token);
        var editor = new EditorCommandService(session);
        var failure = await Assert.ThrowsAsync<AiOperationUnavailableException>(() => service.RunAsync(editor, request, token));
        Assert.Contains(neededNode, failure.Message);
        Assert.Equal(0, connection.Uploads);
        Assert.Null(connection.Graph);
        Assert.Equal(0, session.History.Count);

        Assert.Equal(1, connection.Probes);
        connection.Nodes.Add(neededNode);
        await service.TestConnectionAsync(token);
        await service.RunAsync(editor, request, token);
        Assert.Equal(2, connection.Probes);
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
    public async Task Direct_preflight_reuses_the_selected_models_cache_across_app_launches()
    {
        using var handler = new CapabilityHandler();
        using var client = new HttpClient(handler);
        var token = TestContext.Current.CancellationToken;
        var google = DirectImageApi.Parse("https://generativelanguage.googleapis.com");
        var folder = Directory.CreateTempSubdirectory("composa-nb3-cache-");
        try
        {
            var providerKey = NanoBananaCapabilityCache.Key("Gemini", google.CredentialEndpoint.AbsoluteUri, NanoBanana.Model3, "fixture");
            async Task<NanoBananaCapabilities> Probe(CancellationToken check) =>
                new(default, await NanoBananaApiCapabilities.ReadAsync(google, NanoBanana.Model3, "fixture", check, client));
            var cache = new NanoBananaCapabilityCache(folder.FullName);
            Assert.True((await cache.GetAsync(providerKey, Probe, token)).Available);
            Assert.Equal("/v1beta/models/gemini-nano-banana-3", handler.Path);
            Assert.Equal("fixture", handler.Key);
            Assert.Equal(1, handler.Requests);

            var restored = new NanoBananaCapabilityCache(folder.FullName);
            Assert.True((await restored.GetAsync(providerKey, Probe, token)).Available);
            Assert.Equal(1, handler.Requests);
            handler.Body = """{"name":"models/another-model"}""";
            Assert.False((await restored.RefreshAsync(providerKey, Probe)).Available);
            Assert.False((await restored.GetAsync(providerKey, Probe, token)).Available);
            Assert.Equal(2, handler.Requests);

            var otherKey = NanoBananaCapabilityCache.Key("Gemini", google.CredentialEndpoint.AbsoluteUri, NanoBanana.Model3, "different-key");
            Assert.False((await restored.GetAsync(otherKey, Probe, token)).Available);
            Assert.Equal(3, handler.Requests);
            Assert.All(folder.GetFiles(), file => Assert.DoesNotContain("fixture", File.ReadAllText(file.FullName)));
        }
        finally { folder.Delete(recursive: true); }

        handler.Body = """{"id":"google/gemini-nano-banana-3","endpoints":[{"supported_parameters":{"resolution":{"values":["1K","8K"]}}}]}""";
        var openRouter = DirectImageApi.Parse("https://openrouter.ai/api/v1");
        Assert.False(await NanoBananaApiCapabilities.ReadAsync(openRouter, GeminiImageProfile.GatewayModel, "fixture", token, client));
        Assert.Equal("/api/v1/images/models/google/gemini-nano-banana-3/endpoints", handler.Path);
        Assert.Equal("fixture", handler.Key);
    }

    [Fact]
    public async Task Expired_cache_entries_recheck_and_concurrent_starts_share_the_probe()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        var cache = new NanoBananaCapabilityCache(clock: clock);
        var ready = new TaskCompletionSource<NanoBananaCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        Task<NanoBananaCapabilities> Probe(CancellationToken _)
        {
            Interlocked.Increment(ref probes);
            return ready.Task;
        }
        using var cancelled = new CancellationTokenSource();
        var abandoned = cache.GetAsync("model", Probe, cancelled.Token);
        var waiter = cache.GetAsync("model", Probe, token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        ready.SetResult(new(default, true));
        Assert.True((await waiter).Available);
        Assert.True((await cache.GetAsync("model", Probe, token)).Available);
        Assert.Equal(1, probes);

        clock.Now += TimeSpan.FromHours(25);
        Assert.True((await cache.GetAsync("model", Probe, token)).Available);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task Gemini_rejection_refreshes_the_connection_without_reposting()
    {
        var token = TestContext.Current.CancellationToken;
        const string keyName = "COMPOSA_IMAGE_API_KEY";
        var previous = Environment.GetEnvironmentVariable(keyName);
        Environment.SetEnvironmentVariable(keyName, "fixture");
        using var handler = new RejectingGeminiHandler();
        using var client = new HttpClient(handler);
        try
        {
            var service = new AiTaskService(() => "http://localhost:8188",
                Path.Combine(AppContext.BaseDirectory, "ai", "engines")) { NanoBananaTransport = client };
            var generator = new DirectImageGenerator(ImageGenerationRoute.DirectApi, "",
                "https://generativelanguage.googleapis.com", NanoBanana.Model3) { Task = AiTaskKind.GenerateSvg };
            var request = new AiTaskRequest { Task = AiTaskKind.GenerateSvg, Prompt = "A red square" };
            var session = EditorSession.NewCanvas(48, 32, SKColors.White);
            var editor = new EditorCommandService(session);

            await service.WarmNanoBananaConnectionsAsync([generator], comfy: false);
            Assert.Equal(1, handler.Checks);
            var rejection = await Assert.ThrowsAsync<AiOperationUnavailableException>(() =>
                service.RunDirectImageAsync(editor, generator, request, () => true, token));
            Assert.Contains("SVG endpoint unavailable", rejection.Message);

            // The next launch joins the refresh, sees the revoked model and never posts again.
            await Assert.ThrowsAsync<AiOperationUnavailableException>(() =>
                service.RunDirectImageAsync(editor, generator, request, () => true, token));
            Assert.Equal(2, handler.Checks);
            Assert.Equal(1, handler.Submissions);
            Assert.Equal(0, session.History.Count);
        }
        finally { Environment.SetEnvironmentVariable(keyName, previous); }
    }

    private sealed class RejectingGeminiHandler : HttpMessageHandler
    {
        internal int Checks { get; private set; }
        internal int Submissions { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            if (request.Method == HttpMethod.Post)
            {
                Submissions++;
                return Response(HttpStatusCode.Forbidden, """{"error":{"message":"SVG endpoint unavailable"}}""");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Checks++;
            return Submissions == 0
                ? Response(HttpStatusCode.OK, """{"name":"models/gemini-nano-banana-3"}""")
                : Response(HttpStatusCode.NotFound, "{}");
        }

        private static Task<HttpResponseMessage> Response(HttpStatusCode status, string body) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [AvaloniaTheory]
    [InlineData("en", "AI operation unavailable")]
    [InlineData("ru", "Операция ИИ недоступна")]
    public async Task Rejection_shows_the_standard_warning_then_refreshes_the_server_cache(string language, string title)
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
            Assert.Equal(1, connection.Uploads);
            warning.Close();
            await launch;

            var retry = window.RunAiForTests(AiTaskKind.GenerateSvg, "A red square");
            for (var attempt = 0; !window.OwnedWindows.Any() && !retry.IsCompleted && attempt < 60; attempt++)
                await Task.Delay(15, token);
            Assert.Single(window.OwnedWindows).Close();
            await retry;
            Assert.Equal(1, connection.Uploads);
            Assert.Equal(2, connection.Probes);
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
        internal int Requests { get; private set; }
        internal string? Path { get; private set; }
        internal string? Key { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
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
        internal int Probes { get; private set; }
        public ComfyServerAddress Address { get; } = ComfyServerAddress.Parse("http://localhost:8188");
        public TimeSpan ConnectionTimeout { get; set; }

        public Task<(ComfyServerInfo, ComfyServerCapabilities)> TestConnectionAsync(CancellationToken cancellationToken)
        {
            Probes++;
            return Task.FromResult((new ComfyServerInfo("0.50.0", "Windows", null, []), Schema()));
        }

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
            var missing = workflow.Select(node => node.Value!["class_type"]!.GetValue<string>()).FirstOrDefault(type => !Nodes.Contains(type));
            if (missing != null) throw new InvalidOperationException("The ComfyUI server rejected the workflow. Missing " + missing);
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
