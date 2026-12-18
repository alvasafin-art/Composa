using System.Net;
using System.Net.Sockets;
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
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class ImageConnectionTests
{
    [AvaloniaFact]
    public async Task Configured_API_upscaler_sends_the_model_and_source_and_inserts_the_returned_image()
    {
        const string model = "example/custom-upscaler";
        const string key = "test-upscale-key";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1";
        var beforeKey = Environment.GetEnvironmentVariable("COMPOSA_IMAGE_API_KEY");
        Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", key);
        var reply = Reply();
        try
        {
            var scope = DirectImageGenerator.Endpoint(address).AbsoluteUri;
            var settings = new Settings { ImageGenerationApiUrl = address };
            settings.ImageOperationRoutes[AiTaskKind.Upscale] = ImageGenerationRoute.DirectApi;
            settings.ImageOperationApiModels[AiTaskKind.Upscale] = model;
            settings.ImageApiCatalogs[scope] = new() { [model] = "My upscaler", ["example/image-edit"] = "Image editor" };
            settings.ImageApiUpscalers[scope] = [model];
            settings = Settings.FromJson(JsonSerializer.Serialize(settings));
            var generator = DirectImageGenerator.For(settings, AiTaskKind.Upscale);
            var choices = ImageOperationModels.DirectChoices(generator, ImageOperationModels.ApiCatalog(settings).Select(pair => (pair.Key, pair.Value)),
                "Example API", true, upscalers: ImageOperationModels.ApiUpscalers(settings));
            Assert.Contains(choices, choice => choice.Name == "My upscaler" && choice.Identifier == model);
            Assert.DoesNotContain(choices, choice => choice.Identifier == "example/image-edit");
            var service = new AiTaskService(() => "http://127.0.0.1:1", Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
            var session = EditorSession.NewCanvas(48, 32, SKColors.CornflowerBlue);
            await service.RunDirectImageAsync(new EditorCommandService(session), generator,
                new AiTaskRequest { Task = AiTaskKind.Upscale, Settings = new() { UpscaleFactor = 2 } }, () => true, timeout.Token);
            await reply;
            Assert.Equal(AiOperationStatus.Completed, service.Operation?.Status);
            Assert.Equal(96, session.Document.Width);
            Assert.Equal(64, session.Document.Height);
            Assert.Equal(new ImageApiRate(0.42m, 0.42m, "EUR"), service.LastDirectImageCharge?.Rate);
        }
        finally
        {
            timeout.Cancel();
            Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", beforeKey);
        }

        async Task Reply()
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
            Assert.Equal("POST /v1/images/edits HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
            {
                var split = line.IndexOf(':');
                headers.Add(line[..split], line[(split + 1)..].Trim());
            }
            Assert.Equal("Bearer " + key, headers["Authorization"]);
            var body = new char[int.Parse(headers["Content-Length"])];
            Assert.Equal(body.Length, await reader.ReadBlockAsync(body.AsMemory(), timeout.Token));
            var multipart = new string(body);
            Assert.Contains(model, multipart);
            Assert.Contains("96x64", multipart);
            Assert.Contains("image[]", multipart);
            Assert.Contains("\u0089PNG", multipart);
            using var pixels = new SKBitmap(96, 64);
            pixels.Erase(SKColors.CornflowerBlue);
            var payload = JsonSerializer.Serialize(new { data = new[] { new { b64_json = Convert.ToBase64String(DirectImageEdit.EncodePng(pixels)) } },
                usage = new { cost = 0.42m, currency = "EUR" } });
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n{payload}");
            await stream.WriteAsync(response, timeout.Token);
        }
    }

    [Fact]
    public void Catalog_price_retains_the_currency_and_range_of_reported_image_tiers()
    {
        using var catalog = JsonDocument.Parse("""{"top_provider":{"pricing":{"currency":"RUB","tiers":[{"cost_rub":"4.80"},{"cost_rub":"10.80"}]}}}""");
        Assert.Equal(new ImageApiRate(4.8m, 10.8m, "RUB"), ImageApiRate.FromCatalog(catalog.RootElement));
        using var response = JsonDocument.Parse("""{"usage":{"cost":0.0123}}""");
        Assert.Equal(new ImageApiRate(0.0123m, 0.0123m, "USD"), ImageApiRate.FromResponse(response.RootElement, "USD"));
        Assert.Null(ImageApiRate.FromResponse(response.RootElement, null));
    }

    [Fact(Skip = "Requires the signed-in local Codex CLI.", SkipUnless = nameof(CheckLocalCatalog))]
    public async Task Local_codex_lists_models_and_supported_efforts_without_a_generation_request()
    {
        var models = await LocalCodex.DiscoverModelsAsync("", TestContext.Current.CancellationToken);
        Assert.NotEmpty(models);
        Assert.Contains(models, model => model.Efforts.Length > 0);
    }

    public static bool CheckLocalCatalog => Environment.GetEnvironmentVariable("COMPOSA_CHECK_CODEX_CATALOG") == "1";

    [Fact]
    public void The_image_runner_uses_its_own_Codex_model_and_effort_without_overriding_the_CLI_defaults()
    {
        var settings = Settings.FromJson(JsonSerializer.Serialize(new Settings
        {
            ImageGenerationRoute = ImageGenerationRoute.LocalCodex, ImageCodexLanguageModel = "catalog-image-agent",
            ImageCodexReasoningEffort = "high", EnhancerCodexModel = "separate-prompt-model", EnhancerEffort = "low"
        }));
        var runner = DirectImageGenerator.For(settings, AiTaskKind.ImageEdit);
        Assert.Equal("gpt-image-2", runner.Model);
        var args = LocalCodex.ImageArguments(runner.CodexLanguageModel, runner.CodexReasoningEffort);
        Assert.Equal("catalog-image-agent", args[args.IndexOf("--model") + 1]);
        Assert.Contains("model_reasoning_effort=\"high\"", args);
        Assert.DoesNotContain("separate-prompt-model", args);
        args = LocalCodex.ImageArguments("", "default");
        Assert.DoesNotContain("--model", args);
        Assert.DoesNotContain("-c", args);
    }

    [AvaloniaFact(Skip = "Requires a signed-in local Codex CLI.", SkipUnless = nameof(CheckLocalCatalog))]
    public async Task CLI_image_settings_load_models_and_only_the_selected_models_efforts_from_Codex()
    {
        var settings = new Settings { UpscaleCliPath = "saved-esrgan", SegmentationCliPath = "saved-rembg", SegmentationCliModel = "saved-mask" };
        var service = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var owner = new Window { Width = 1200, Height = 900 };
        owner.Show();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(32));
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 11);
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(owner.OwnedWindows);
            var combos = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
            var models = Assert.Single(combos, box => box.Name == "ImageCodexLanguageModel");
            var reasoning = Assert.Single(combos, box => box.Name == "ImageCodexReasoningEffort");
            while (models.ItemCount == 0)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(30, deadline.Token);
            }
            var selected = models.Items.OfType<LocalCodex.TextModel>().First(row => row.Efforts.Length > 0);
            models.SelectedItem = selected;
            Assert.Equal(selected.Efforts.Prepend("default").Distinct(StringComparer.Ordinal), reasoning.Items.OfType<string>());
            var effort = selected.Efforts.Last();
            reasoning.SelectedItem = effort;
            var executable = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), field => field.Name == "ImageCodexExecutable");
            var originalPath = executable.Text;
            executable.Text = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "codex.exe");
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(models.Items);
            Assert.False(models.IsEnabled);
            executable.Text = originalPath;
            while (models.ItemCount == 0)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(30, deadline.Token);
            }
            Assert.Equal(selected.Id, Assert.IsType<LocalCodex.TextModel>(models.SelectedItem).Id);
            Assert.Equal(effort, reasoning.SelectedItem);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBox>(), field => field.Text is "saved-esrgan" or "saved-rembg" or "saved-mask");
            Assert.True(Screenshots.Save(dialog, "studio-settings-cli-image-model"));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Equal(selected.Id, settings.ImageCodexLanguageModel);
            Assert.Equal(effort, settings.ImageCodexReasoningEffort);
            Assert.Equal("saved-esrgan", settings.UpscaleCliPath);
            Assert.Equal("saved-rembg", settings.SegmentationCliPath);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task Codex_connection_configures_text_model_and_reasoning_independently_of_images()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var host = ServeCodexCatalogs(server, requests, deadline.Token);
        var settings = new Settings
        {
            ComfyServerUrl = address, ImageGenerationRoute = ImageGenerationRoute.RemoteCodex,
            ImageRemoteCodexModel = "image-catalog", ImageRemoteCodexEffort = "medium",
            EnhancerProvider = "direct", EnhancerApiModel = "previous-api-model"
        };
        var service = new AiTaskService(() => address, Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var previousLanguage = Locale.Language;
        Locale.Language = "ru";
        var owner = new Window { Width = 1280, Height = 940 };
        owner.Show();
        try
        {
            Assert.NotEmpty((await RemoteCodexImage.DiscoverAsync(address, deadline.Token)).Models);
            Assert.NotEmpty(await AiTaskService.DiscoverServerModels(address, "codex", "", deadline.Token));
            var pending = AiDialogs.SettingsDialog(owner, settings, service, page: 11);
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.Height = 1000;
            ComboBox Field(string name) => Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), box => box.Name == name);
            var textModel = Field("CliTextModel");
            var textEffort = Field("CliTextReasoningEffort");
            var imageModel = Field("RemoteImageCodexLanguageModel");
            var imageEffort = Field("RemoteImageCodexReasoningEffort");
            var checks = dialog.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible &&
                Equals(button.Content, Locale.T("Check connection"))).ToArray();
            Assert.Equal(2, checks.Length);
            foreach (var check in checks) check.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 200 && (textModel.ItemCount == 0 || imageModel.ItemCount == 0); i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(25, deadline.Token);
            }
            Assert.True(textModel.ItemCount > 0 && imageModel.ItemCount > 0,
                string.Join(" | ", requests) + " :: " + string.Join(" | ", dialog.GetVisualDescendants().OfType<TextBlock>().Where(item => item.IsEffectivelyVisible).Select(item => item.Text)));
            Assert.Null(textModel.SelectedItem);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "Улучшение текста");
            textModel.SelectedItem = Assert.Single(textModel.Items.OfType<LocalCodex.TextModel>());
            Assert.Equal(new[] { "default", "low", "high" }, textEffort.Items.OfType<string>());
            Assert.Equal(new[] { "default", "medium" }, imageEffort.Items.OfType<string>());
            textEffort.SelectedItem = "low";
            Assert.Equal("image-catalog", Assert.IsType<RemoteCodexImage.Model>(imageModel.SelectedItem).Id);
            Assert.Equal("medium", imageEffort.SelectedItem);
            Assert.Equal(textModel.TranslatePoint(default, dialog)!.Value.X, imageModel.TranslatePoint(default, dialog)!.Value.X, precision: 1);
            Assert.Equal(textEffort.TranslatePoint(default, dialog)!.Value.X, imageEffort.TranslatePoint(default, dialog)!.Value.X, precision: 1);
            Assert.True(Screenshots.Save(dialog, "studio-settings-cli-text-and-image-ru"));
            dialog.Close(true);
            Assert.True(await pending);
            Assert.Equal("codex", settings.EffectiveEnhancerProvider());
            Assert.Equal("text-catalog", settings.EnhancerServerModels["codex"]);
            Assert.Equal("low", settings.EnhancerEffort);
            Assert.Equal("previous-api-model", settings.EnhancerApiModel);
            Assert.Equal("image-catalog", settings.ImageRemoteCodexModel);
            Assert.Equal("medium", settings.ImageRemoteCodexEffort);
        }
        finally
        {
            owner.Close();
            Locale.Language = previousLanguage;
            deadline.Cancel();
            await host;
        }
    }

    private static async Task ServeCodexCatalogs(TcpListener server, System.Collections.Concurrent.ConcurrentQueue<string> requests, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await server.AcceptTcpClientAsync(token).ConfigureAwait(false);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                var request = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (request == null) continue;
                requests.Enqueue(request);
                int length = 0;
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } header)
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
                if (length > 0) await reader.ReadBlockAsync(new char[length], token).ConfigureAwait(false);
                var payload = request.Split(' ')[1] switch
                {
                    "/system_stats" => """{"system":{"comfyui_version":"1.0"},"devices":[]}""",
                    "/object_info" => """{"AVSPromptHelper":{"input":{"required":{}}}}""",
                    "/avs-prompt/image-cli" => """{"protocol":1,"version":"0.4.3","adapter":"codex","models":[{"id":"image-catalog","name":"Image model","reasoning":["medium"],"is_default":true}]}""",
                    "/avs-prompt/test" => """{"models":[{"id":"text-catalog","reasoning":["low","high"]}]}""",
                    _ => throw new InvalidOperationException($"Unexpected catalogue request: {request}")
                };
                var response = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(payload)}\r\n\r\n{payload}");
                await stream.WriteAsync(response, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [AvaloniaFact]
    public async Task Connection_page_fetches_api_catalogs_only_on_request_and_updates_both_status_lights()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var root = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        var settings = new Settings { EnhancerProvider = "direct", EnhancerApiUrl = root + "/text/v1", EnhancerApiModel = "text-example",
            ImageGenerationApiUrl = root + "/image/v1" };
        var owner = new Window { Width = 1280, Height = 850 };
        owner.Show();
        try
        {
            var pending = AiDialogs.SettingsDialog(owner, settings,
                new AiTaskService(() => "http://127.0.0.1:1", Path.Combine(AppContext.BaseDirectory, "ai", "engines")), page: 5);
            if (pending.IsFaulted) await pending;
            var dialog = Assert.Single(owner.OwnedWindows);
            await Task.Delay(850, timeout.Token);
            Assert.False(server.Pending());
            var fetchButtons = FetchButtons();
            Assert.Equal(2, fetchButtons.Length);
            foreach (var button in fetchButtons) button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var requests = new[] { await Reply(), await Reply() };
            Assert.Contains("GET /text/v1/models HTTP/1.1", requests);
            Assert.Contains("GET /image/v1/models HTTP/1.1", requests);
            await WaitFor(() => Lights().Count(light => ReferenceEquals(light.Background, Palette.SettingsSuccessText)) >= 3);
            var pages = Assert.Single(dialog.GetVisualDescendants().OfType<StudioSettingsPages>());
            pages.SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog.GetVisualDescendants().OfType<ComboBox>(), field => field.IsEnabled && field.Items.Contains("high"));
            dialog.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(button =>
                Avalonia.Automation.AutomationProperties.GetName(button) == Locale.T("Connection details")).IsChecked = true;
            Assert.True(Screenshots.Save(dialog, "studio-settings-followup-prompt-details"));
            pages.SelectedIndex = 5;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible &&
                (Equals(button.Content, Locale.T("Check connection")) || Equals(button.Content, Locale.T("Add"))));
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), label =>
                label.IsEffectivelyVisible && label.Text == Locale.T("Selected model"));
            var protocols = Fields(Locale.Language == "ru" ? "Формат API для изображений" : "Image API format")
                .Concat(Fields(Locale.Language == "ru" ? "Формат API для текста" : "Text API format")).ToArray();
            var modelIds = Fields("Model ID");
            var modelNames = Fields("Display name").Where(box => string.IsNullOrEmpty(box.PlaceholderText)).ToArray();
            var keys = Fields("API key");
            Assert.Equal(2, protocols.Length);
            Assert.Equal(2, modelNames.Length);
            for (var i = 0; i < protocols.Length; i++)
            {
                Assert.Equal(Position(protocols[i]).X, Position(keys[i]).X, precision: 2);
                Assert.True(Position(keys[i]).X > Position(modelIds[i]).X);
                Assert.True(Position(modelIds[i]).Y > Position(keys[i]).Y);
                Assert.Equal(Position(modelIds[i]).Y, Position(modelNames[i]).Y, precision: 2);
                Assert.Equal(34, modelIds[i].Bounds.Height, precision: 2);
            }
            Assert.Equal(Position(protocols[0]).X, Position(protocols[1]).X, precision: 2);
            Assert.True(Screenshots.Save(dialog, "studio-settings-followup-api"));
            var imageKey = dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "ImageApiKey");
            imageKey.Text = "rejected";
            await Task.Delay(850, timeout.Token);
            Assert.False(server.Pending());
            Assert.Single(FetchButtons(), button => button.Name == "FetchImageApiModels")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("GET /image/v1/models HTTP/1.1", await Reply("401 Unauthorized"));
            await WaitFor(() => Lights().Count(light => ReferenceEquals(light.Background, Palette.SettingsConnectionError)) >= 2);
            dialog.Close(false);
            Assert.False(await pending);

            Button[] FetchButtons() => dialog.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible &&
                Equals(button.Content, Locale.T("Get available models"))).ToArray();
            IEnumerable<Border> Lights() => dialog.GetVisualDescendants().OfType<Border>().Where(border => border.IsEffectivelyVisible);
            TextBox[] Fields(string label) => dialog.GetVisualDescendants().OfType<TextBox>().Where(box => box.IsEffectivelyVisible &&
                Avalonia.Automation.AutomationProperties.GetName(box) == Locale.T(label)).OrderBy(box => Position(box).Y).ToArray();
            Avalonia.Point Position(Control control) => control.TranslatePoint(default, dialog)!.Value;
            async Task WaitFor(Func<bool> ready)
            {
                while (!ready())
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(25, timeout.Token);
                }
            }
        }
        finally { owner.Close(); }

        async Task<string?> Reply(string status = "200 OK")
        {
            using var client = await server.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            using var request = new StreamReader(stream, leaveOpen: true);
            var method = await request.ReadLineAsync(timeout.Token);
            while (await request.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            var data = method?.Contains("/text/", StringComparison.Ordinal) == true
                ? """{"data":[{"id":"text-example","supported_reasoning_efforts":["medium","high"]}]}"""
                : """{"data":[{"id":"image-example","name":"Example image model"}]}""";
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n{data}");
            await stream.WriteAsync(response, timeout.Token);
            return method;
        }
    }

    private const string CupPrompt = "Product photograph of a cobalt-blue ceramic cup on a pale gray background.";
    public static bool LiveLocalCodex => Environment.GetEnvironmentVariable("COMPOSA_LIVE_CODEX") == "1";
    public static bool LiveComfyUI => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COMPOSA_LIVE_COMFY"));

    [AvaloniaFact]
    public async Task Direct_api_inserts_in_the_starting_tab_and_undo_removes_only_the_result()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(LiveLocalCodex ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(20));
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var payload = JsonSerializer.Serialize(new { data = new[] { new { b64_json = Convert.ToBase64String(png.ToArray()) } } });
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/v1";
        var contacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = ServeAsync(server, "/v1/images/generations", "test-image-key", payload, contacted, respond.Task, timeout.Token);
        var previous = Environment.GetEnvironmentVariable("COMPOSA_IMAGE_API_KEY");
        Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", "test-image-key");
        var window = new MainWindow();
        try
        {
            window.Show();
            var original = EditorSession.NewCanvas(256, 256);
            window.AddSession(original);
            window.Settings.ComfyServerUrl = "http://127.0.0.1:1";
            window.Settings.EnhancerProvider = "local-codex";
            window.Settings.ImageGenerationRoute = ImageGenerationRoute.DirectApi;
            window.Settings.ImageGenerationApiUrl = endpoint;
            window.Settings.ImageGenerationApiModel = "gpt-image-2";
            var before = original.History.CurrentId;
            var prompt = CupPrompt;
            if (LiveLocalCodex)
            {
                var engine = DirectImageGenerator.From(window.Settings).PromptProfile();
                prompt = await window.AiTasks.EnhanceAsync(window.Settings, engine, AiTaskKind.GenerateImage, CupPrompt, TestContext.Current.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
            }
            var run = window.RunAiForTests(AiTaskKind.GenerateImage, prompt);
            await contacted.Task.WaitAsync(timeout.Token);
            var other = EditorSession.NewCanvas(256, 256);
            window.AddSession(other);
            var otherBefore = other.History.CurrentId;
            respond.SetResult();
            await run.WaitAsync(timeout.Token);
            await reply;
            Assert.Same(other, window.Session);
            Assert.Equal(otherBefore, other.History.CurrentId);
            Assert.Equal("local-codex", window.Settings.EffectiveEnhancerProvider());
            Assert.Equal(AiOperationStatus.Completed, window.AiTasks.Operation?.Status);
            Assert.Contains(original.Document.AllLayers(), layer => layer.Tags.Contains("ai-generated"));
            original.Undo();
            Assert.Equal(before, original.History.CurrentId);
            Assert.DoesNotContain(original.Document.AllLayers(), layer => layer.Tags.Contains("ai-generated"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", previous);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_the_image_api_preserves_the_document()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/v1";
        var contacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = ServeAsync(server, "/v1/images/generations", "test-image-key", "", contacted, respond.Task, timeout.Token);
        var previous = Environment.GetEnvironmentVariable("COMPOSA_IMAGE_API_KEY");
        Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", "test-image-key");
        var window = new MainWindow();
        try
        {
            window.Show();
            var target = EditorSession.NewCanvas(256, 256);
            window.AddSession(target);
            window.Settings.ImageGenerationRoute = ImageGenerationRoute.DirectApi;
            window.Settings.ImageGenerationApiUrl = endpoint;
            window.Settings.ImageGenerationApiModel = "gpt-image-2";
            var before = target.History.CurrentId;
            var run = window.RunAiForTests(AiTaskKind.GenerateImage, CupPrompt);
            await contacted.Task.WaitAsync(timeout.Token);
            window.AiTasks.Cancel();
            await run.WaitAsync(timeout.Token);
            Assert.Equal(AiOperationStatus.Cancelled, window.AiTasks.Operation?.Status);
            Assert.Equal(before, target.History.CurrentId);
            Assert.DoesNotContain(target.Document.AllLayers(), layer => layer.Tags.Contains("ai-generated"));
        }
        finally
        {
            timeout.Cancel();
            try { await reply; }
            catch (OperationCanceledException) { }
            Environment.SetEnvironmentVariable("COMPOSA_IMAGE_API_KEY", previous);
            window.Close();
        }
    }

    [AvaloniaFact(Skip = "Requires a signed-in local Codex CLI.", SkipUnless = nameof(LiveLocalCodex))]
    public async Task Local_codex_can_generate_on_the_canvas_and_undo_without_comfyui()
    {
        var window = new MainWindow();
        try
        {
            window.Show();
            var target = EditorSession.NewCanvas(720, 480);
            window.AddSession(target);
            window.Settings.ComfyServerUrl = "http://127.0.0.1:1";
            window.Settings.ImageGenerationRoute = ImageGenerationRoute.LocalCodex;
            window.Settings.EnhancerProvider = "local-codex";
            var before = target.History.CurrentId;
            var profile = DirectImageGenerator.From(window.Settings).PromptProfile();
            var prompt = await window.AiTasks.EnhanceAsync(window.Settings, profile, AiTaskKind.GenerateImage, CupPrompt, TestContext.Current.CancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(prompt));
            await window.RunAiForTests(AiTaskKind.GenerateImage, prompt);
            Assert.True(window.AiTasks.Operation?.Status == AiOperationStatus.Completed, window.AiTasks.Operation?.Error);
            Assert.Contains(target.Document.AllLayers(), layer => layer.Tags.Contains("ai-generated") && layer.Pixels is { Width: > 0, Height: > 0 });
            Assert.True(Screenshots.Save(window, "direct-codex-image"));
            target.Undo();
            Assert.Equal(before, target.History.CurrentId);
            Assert.DoesNotContain(target.Document.AllLayers(), layer => layer.Tags.Contains("ai-generated"));
        }
        finally { window.Close(); }
    }

    [Fact(Skip = "Requires a selected ComfyUI instance with AVS Prompt Helper.", SkipUnless = nameof(LiveComfyUI))]
    public async Task Remote_codex_connection_check_works_without_a_discoverable_local_cli()
    {
        var server = Environment.GetEnvironmentVariable("COMPOSA_LIVE_COMFY")!;
        var previous = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "");
            Assert.Null(LocalCodex.FindExecutable());
            var service = new AiTaskService(() => server, Path.Combine(AppContext.BaseDirectory, "ai", "engines"))
            {
                ConnectionTimeoutSeconds = 15
            };
            var settings = new Settings { EnhancerProvider = "codex", EnhancerServerModels = new() { ["codex"] = "gpt-6.2-sol" } };
            await service.TestEnhancerAsync(settings, TestContext.Current.CancellationToken, null);
        }
        finally { Environment.SetEnvironmentVariable("PATH", previous); }
    }

    [AvaloniaFact(Skip = "Requires a selected ComfyUI instance with a FLUX.2 Klein workflow and model.", SkipUnless = nameof(LiveComfyUI))]
    public async Task Existing_comfy_workflow_can_generate_after_using_a_direct_route()
    {
        var server = Environment.GetEnvironmentVariable("COMPOSA_LIVE_COMFY")!;
        var window = new MainWindow();
        try
        {
            window.Show();
            var target = EditorSession.NewCanvas(720, 480);
            window.AddSession(target);
            window.Settings.ComfyServerUrl = server;
            window.Settings.ImageGenerationRoute = ImageGenerationRoute.LocalCodex;
            window.Settings.EnhancerProvider = "local-codex";
            var engine = window.AiTasks.Engines.Find("flux2-klein-intel-xpu")!;
            if (Environment.GetEnvironmentVariable("COMPOSA_LIVE_FLUX_MODEL") is { Length: > 0 } model)
            {
                var slot = window.AiTasks.Engines.ModelSlots(engine).First(item => item.Default == "flux-2-klein-9b_int8_convrot.safetensors");
                window.Settings.SetComfyModels(server, new Dictionary<string, string> { [slot.Key] = model });
            }
            window.Settings.AiTaskEngineIds[nameof(AiTaskKind.GenerateImage)] = engine.Id;
            window.Settings.ImageGenerationRoute = ImageGenerationRoute.ComfyWorkflow;
            var before = target.History.CurrentId;
            await window.RunAiForTests(AiTaskKind.GenerateImage, CupPrompt);
            Assert.True(window.AiTasks.Operation?.Status == AiOperationStatus.Completed, window.AiTasks.Operation?.Error);
            Assert.Equal("local-codex", window.Settings.EffectiveEnhancerProvider());
            Assert.True(Screenshots.Save(window, "existing-comfy-image"));
            target.Undo();
            Assert.Equal(before, target.History.CurrentId);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task Direct_text_legacy_flag_keeps_using_the_chat_api_without_comfyui()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/v1";
        var payload = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "An improved product prompt." } } } });
        var contacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = ServeAsync(server, "/v1/chat/completions", "test-text-key", payload, contacted, Task.CompletedTask, timeout.Token);
        var service = new AiTaskService(() => "http://127.0.0.1:1", Path.Combine(AppContext.BaseDirectory, "ai", "engines"));
        var settings = new Settings { EnhancerUseCompatibleApi = true, EnhancerApiUrl = endpoint, EnhancerApiModel = "test-text" };
        var engine = new EngineProfile { Id = "test-image", DisplayName = "Image Test" };
        var result = await service.EnhanceAsync(settings, engine, AiTaskKind.GenerateImage, CupPrompt, timeout.Token, "test-text-key");
        await reply;
        Assert.Equal("direct", settings.EffectiveEnhancerProvider());
        Assert.Equal("An improved product prompt.", result);
    }

    private static async Task ServeAsync(TcpListener server, string path, string key, string payload, TaskCompletionSource contacted,
        Task respond, CancellationToken token)
    {
        using var client = await server.AcceptTcpClientAsync(token);
        await using var stream = client.GetStream();
        using var input = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal($"POST {path} HTTP/1.1", await input.ReadLineAsync(token));
        var headers = new List<string>();
        while (await input.ReadLineAsync(token) is { Length: > 0 } line) headers.Add(line);
        Assert.Contains(headers, header => header.Equals($"Authorization: Bearer {key}", StringComparison.OrdinalIgnoreCase));
        contacted.SetResult();
        await respond.WaitAsync(token);
        var data = Encoding.UTF8.GetBytes(payload);
        var headerBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headerBytes, token);
        await stream.WriteAsync(data, token);
    }
}
