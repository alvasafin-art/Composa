using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Buffers.Binary;
using Composa.AI;
using Composa.IO;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

/// <summary>HTTP and WebSocket transport for any ComfyUI server URL; it never starts or owns the server process.</summary>
public sealed partial class ComfyClient : IComfyConnection
{
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private Func<string?> apiKey;
    internal Func<string?> Credential { set => apiKey = value; }
    internal IProgress<TransferProgress>? Transfer { get; set; }
    public ComfyServerAddress Address { get; }
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public ComfyClient(string serverUrl, HttpClient? httpClient = null, Func<string?>? apiKey = null)
    {
        Address = ComfyServerAddress.Parse(serverUrl);
        http = httpClient ?? new HttpClient(new HttpClientHandler { UseProxy = ComfyServerAddress.UseProxy(Address.HttpBase), AllowAutoRedirect = false });
        ownsHttp = httpClient == null;
        this.apiKey = apiKey ?? (() => null);
    }

    private string CloudKey()
    {
        if (Address.IsCloud && apiKey()?.Trim() is { Length: > 0 } key) return key;
        throw new InvalidOperationException("Enter a Comfy Cloud API key.");
    }

    private async Task<HttpResponseMessage> Send(string path, HttpContent? body, CancellationToken token,
        HttpCompletionOption mode = HttpCompletionOption.ResponseContentRead)
    {
        var target = Address.Api((Address.IsCloud ? "api/" : "") + path);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, target) { Content = body };
        if (Address.IsCloud) request.Headers.Add("X-API-Key", CloudKey());
        var response = await http.SendAsync(request, mode, token).ConfigureAwait(false);
        // Cloud signs an external URL for a single result. Never forward the account header.
        if (Address.IsCloud && path.StartsWith("view?", StringComparison.Ordinal) && (int)response.StatusCode is 302 or 307
            && response.Headers.Location is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } signed
            && !signed.IsLoopback && signed.UserInfo.Length == 0)
        {
            response.Dispose();
            return await http.GetAsync(signed, mode, token).ConfigureAwait(false);
        }
        return response;
    }

    public async Task<(ComfyServerInfo Info, ComfyServerCapabilities Capabilities)> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectionTimeout);
        using var stats = await GetJson(Address.IsCloud ? "user" : "system_stats", timeout.Token);
        if (stats.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException(InvalidStats);
        var info = Address.IsCloud ? new ComfyServerInfo(null, "Comfy Cloud", null, []) : ParseInfo(stats.RootElement);
        using var objects = await GetJson("object_info", timeout.Token).ConfigureAwait(false);
        // Empty catalogs are supported. A populated one must describe at least one node.
        if (objects.RootElement.ValueKind == JsonValueKind.Object &&
            objects.RootElement.EnumerateObject().Any() &&
            !objects.RootElement.EnumerateObject().Any(node => node.Value.ValueKind == JsonValueKind.Object &&
                ((node.Value.TryGetProperty("input", out var inputs) && inputs.ValueKind == JsonValueKind.Object) ||
                 (node.Value.TryGetProperty("output", out var outputs) && outputs.ValueKind == JsonValueKind.Array))))
            throw new JsonException(InvalidNodes);
        var capabilities = ParseCapabilities(objects.RootElement) with { Version = info.Version };
        if (!Address.IsCloud) await ReadModelFolders(capabilities, timeout.Token).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (info, capabilities);
    }

    // The stock loaders read these same folders. Custom loader lists remain scoped to object_info.
    private static readonly (string Folder, EngineAssetKind Kind, string[] Loaders)[] StockModelFolders =
    [
        ("checkpoints", EngineAssetKind.Checkpoint, ["CheckpointLoaderSimple.ckpt_name"]),
        ("diffusion_models", EngineAssetKind.DiffusionModel, ["UNETLoader.unet_name"]),
        ("text_encoders", EngineAssetKind.TextEncoder, ["CLIPLoader.clip_name", "DualCLIPLoader.clip_name1", "DualCLIPLoader.clip_name2"]),
        ("vae", EngineAssetKind.Vae, ["VAELoader.vae_name"]),
        ("loras", EngineAssetKind.Lora, ["LoraLoader.lora_name", "LoraLoaderModelOnly.lora_name"]),
        ("upscale_models", EngineAssetKind.Upscaler, ["UpscaleModelLoader.model_name"]),
        ("background_removal", EngineAssetKind.BackgroundRemoval, ["LoadBackgroundRemovalModel.bg_removal_name"])
    ];

    private async Task ReadModelFolders(ComfyServerCapabilities capabilities, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var requested = StockModelFolders.Where(group =>
            group.Loaders.Any(loader => capabilities.NodeTypes.Contains(loader[..loader.IndexOf('.')]))).ToArray();
        var results = await Task.WhenAll(requested.Select(group => ReadFolder(group.Folder))).ConfigureAwait(false);
        for (var i = 0; i < requested.Length; i++)
        {
            if (results[i] is not { Count: > 0 } files) continue;
            var (_, kind, loaders) = requested[i];
            if (!capabilities.Assets.TryGetValue(kind, out var assets))
                capabilities.Assets[kind] = assets = new(StringComparer.OrdinalIgnoreCase);
            assets.UnionWith(files);
            foreach (var loader in loaders)
            {
                if (!capabilities.NodeTypes.Contains(loader[..loader.IndexOf('.')])) continue;
                // A folder response can be partial. Preserve every choice the loader itself accepts.
                var merged = (capabilities.ModelChoices.GetValueOrDefault(loader) ?? []).ToHashSet(StringComparer.Ordinal);
                var paths = merged.Select(PathKey).ToHashSet(StringComparer.Ordinal);
                foreach (var file in files)
                    if (paths.Add(PathKey(file))) merged.Add(file);
                capabilities.ModelChoices[loader] = merged;
            }
        }

        static string PathKey(string file) => file.Replace('\\', '/');

        async Task<HashSet<string>?> ReadFolder(string folder)
        {
            try
            {
                using var response = await GetJson("models/" + folder, deadline.Token).ConfigureAwait(false);
                return response.RootElement.ValueKind == JsonValueKind.Array
                    ? response.RootElement.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString()!).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.Ordinal)
                    : null;
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Older or proxied servers may expose only object_info.
                return null;
            }
        }
    }

    public async Task<ComfyQueueState> QueueAsync(string? promptId = null, CancellationToken cancellationToken = default)
    {
        using var queue = await GetJson("queue", cancellationToken);
        var root = queue.RootElement;
        var running = root.TryGetProperty("queue_running", out var r) && r.ValueKind == JsonValueKind.Array ? r.GetArrayLength() : 0;
        var pending = root.TryGetProperty("queue_pending", out var p) && p.ValueKind == JsonValueKind.Array ? p.GetArrayLength() : 0;
        int? position = null;
        if (promptId != null && p.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in p.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 1 && item[1].GetString() == promptId) { position = index + 1; break; }
                index++;
            }
        }
        var active = promptId != null && r.ValueKind == JsonValueKind.Array && r.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 1 && item[1].GetString() == promptId);
        return new ComfyQueueState(running, pending, position, active);
    }

    public async Task<ComfyServerInfo?> MemoryInfoAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(ConnectionTimeout);
        if (Address.IsCloud) return null;
        using var stats = await GetJson("system_stats", timeout.Token); return ParseInfo(stats.RootElement);
    }

    public async Task<string> UploadPngAsync(string semanticName, SKBitmap bitmap, CancellationToken cancellationToken = default)
    {
        var bytes = await Task.Run(() => EncodeUploadPng(bitmap), cancellationToken).ConfigureAwait(false);
        return await UploadPngAsync(semanticName, bytes, cancellationToken);
    }

    internal async Task<string> UploadPngAsync(string semanticName, byte[] bytes, CancellationToken cancellationToken)
    {
        var filename = $"composa-{semanticName}-{Guid.NewGuid():N}.png";
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("image/png");
        form.Add(content, "image", filename);
        form.Add(new StringContent("input"), "type");
        using var measured = Transfer is { } progress ? new MeasuredHttpContent(form, progress) : null;
        using var response = await Send("upload/image", (HttpContent?)measured ?? form, cancellationToken);
        await EnsureSuccess(response, cancellationToken);
        if (Address.IsCloud)
        {
            using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken);
            if (result?.RootElement.TryGetProperty("name", out var uploaded) == true && uploaded.GetString() is { Length: > 0 } name)
            {
                var folder = result.RootElement.TryGetProperty("subfolder", out var sub) ? sub.GetString() : "";
                return string.IsNullOrEmpty(folder) ? name : folder + "/" + name;
            }
            throw new InvalidDataException("Comfy Cloud did not return an uploaded filename.");
        }
        return filename;
    }

    /// <summary>Comfy image-mask workflows read RGB channels; Alpha8 must therefore be uploaded as opaque grayscale.</summary>
    internal static byte[] EncodeUploadPng(SKBitmap bitmap)
    {
        if (bitmap.ColorType != SKColorType.Alpha8)
        {
            if (!Pixels.IsSrgb8(bitmap))
            {
                using var modelInput = Pixels.DisplayCopy(bitmap);
                return ImageFiles.Encode(modelInput, ExportFormat.Png);
            }
            return ImageFiles.Encode(bitmap, ExportFormat.Png);
        }
        using var gray = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        var source = bitmap.GetPixelSpan();
        var target = gray.GetPixelSpan();
        for (var y = 0; y < bitmap.Height; y++)
            source.Slice(y * bitmap.RowBytes, bitmap.Width).CopyTo(target.Slice(y * gray.RowBytes, bitmap.Width));
        return ImageFiles.Encode(gray, ExportFormat.Png);
    }

    internal static bool UsesApiCredits(JsonObject workflow) =>
        workflow.Any(node => node.Value?["class_type"]?.GetValue<string>() is "OpenAIGPTImageNodeV2" or "GeminiNanoBanana2V2" or NanoBanana.Node3 or PartnerNodes.NanoBananaSvg or "OpenAIChatNode" or PartnerNodes.SeedreamNode or PartnerNodes.RemoveBackground or PartnerNodes.Upscale or PartnerNodes.NanoBananaUpscale or PartnerNodes.Topaz or PartnerNodes.Bria);

    public async Task<string> SubmitAsync(JsonObject workflow, Guid clientId, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject { ["prompt"] = workflow, ["client_id"] = clientId.ToString("N") };
        if (UsesApiCredits(workflow))
        {
            var key = apiKey()?.Trim();
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Add a Comfy.org API key in AI → ComfyUI Settings. Browser login alone does not authorize external requests.");
            payload["extra_data"] = new JsonObject { ["api_key_comfy_org"] = key };
        }
        using var response = await Send("prompt", JsonContent.Create(payload), cancellationToken);
        await EnsureSuccess(response, cancellationToken);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        if (!result.RootElement.TryGetProperty("prompt_id", out var id) || string.IsNullOrWhiteSpace(id.GetString()))
            throw new InvalidDataException("ComfyUI accepted the request without returning a prompt id.");
        return id.GetString()!;
    }

    public async Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Send("interrupt", new StringContent("{}", Encoding.UTF8, "application/json"), cancellationToken);
        await EnsureSuccess(response, cancellationToken);
    }

    public Task<ComfyExecutionResult> ExecuteAsync(JsonObject workflow, IProgress<AiOperationState>? progress = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(workflow, progress, cancellationToken, interruptOnCancel: true);

    internal async Task<ComfyExecutionResult> ExecuteAsync(JsonObject workflow, IProgress<AiOperationState>? progress, CancellationToken cancellationToken, bool interruptOnCancel)
    {
        var clientId = Guid.NewGuid();
        using var socket = new ClientWebSocket();
        using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connecting.CancelAfter(ConnectionTimeout);
        // The socket must use the same transport and proxy policy as upload, queue and history.
        var socketUri = Address.Socket(clientId);
        JsonObject? cloudOutputs = null;
        if (Address.IsCloud)
        {
            cloudOutputs = new();
            socketUri = new Uri(socketUri.AbsoluteUri + "&token=" + Uri.EscapeDataString(CloudKey()));
        }
        try { await socket.ConnectAsync(socketUri, http, connecting.Token); }
        catch (WebSocketException) when (Address.IsCloud) { throw new IOException("Could not connect to Comfy Cloud."); }
        var promptId = await SubmitAsync(workflow, clientId, cancellationToken);
        var submitted = System.Diagnostics.Stopwatch.StartNew();
        var queue = await QueueAsync(promptId, cancellationToken);
        var state = FromQueue(new AiOperationState { PromptId = promptId, Stage = "Submitted" }, queue);
        progress?.Report(state);
        try
        {
            var buffer = new byte[64 * 1024];
            var activePrompt = false;
            var lastPoll = Environment.TickCount64;
            while (state.Status is not (AiOperationStatus.Completed or AiOperationStatus.Failed or AiOperationStatus.Cancelled))
            {
                if (state.Status == AiOperationStatus.Queued && Environment.TickCount64 - lastPoll >= 2000)
                {
                    state = FromQueue(state, await QueueAsync(promptId, cancellationToken));
                    progress?.Report(state);
                    lastPoll = Environment.TickCount64;
                }
                using var message = new MemoryStream();
                var discardBinary = false;
                WebSocketReceiveResult? part = null;
                do
                {
                    var receive = socket.ReceiveAsync(buffer, cancellationToken);
                    while (true)
                    {
                        try { part = await receive.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); break; }
                        catch (TimeoutException)
                        {
                            if (Address.IsCloud)
                            {
                                using var status = await GetJson("job/" + Uri.EscapeDataString(promptId) + "/status", cancellationToken);
                                var phase = status.RootElement.GetProperty("status").GetString();
                                if (phase is "error" or "non_retryable_error" or "lost" or "cancelled")
                                    throw new IOException("Comfy Cloud job ended: " + phase);
                                if (phase == "success" && cloudOutputs!.Count > 0)
                                {
                                    state = state with { Status = AiOperationStatus.Completed };
                                    socket.Abort();
                                    try { await receive; } catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
                                    break;
                                }
                                if (phase == "success") throw new IOException("Comfy Cloud returned no output. Check your job history.");
                                continue;
                            }
                            using var recorded = await HistoryAsync(promptId, cancellationToken);
                            var terminal = ComfyEventParser.FromHistory(recorded.RootElement, promptId, state);
                            if (terminal == null)
                            {
                                if (state.Status == AiOperationStatus.Queued)
                                {
                                    state = FromQueue(state, await QueueAsync(promptId, cancellationToken));
                                }
                                if (state.Status == AiOperationStatus.Running)
                                    state = state with { ElapsedSeconds = (int)submitted.Elapsed.TotalSeconds };
                                progress?.Report(state);
                                continue;
                            }
                            state = terminal;
                            socket.Abort();
                            try { await receive; } catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException) { }
                            break;
                        }
                    }
                    if (state.Status is AiOperationStatus.Completed or AiOperationStatus.Failed or AiOperationStatus.Cancelled) break;
                    if (part!.MessageType == WebSocketMessageType.Close)
                    {
                        if (Address.IsCloud) throw new IOException("Comfy Cloud closed the progress connection. Check your job history.");
                        using var recorded = await HistoryAsync(promptId, cancellationToken);
                        state = ComfyEventParser.FromHistory(recorded.RootElement, promptId, state)
                            ?? throw new IOException("ComfyUI closed the progress connection before completion.");
                        break;
                    }
                    if (part.MessageType == WebSocketMessageType.Text) message.Write(buffer, 0, part.Count);
                    else if (!discardBinary)
                    {
                        // Do not retain large preview images just to read the small TEXT billing/progress event.
                        if (message.Length + part.Count > 8192) discardBinary = true;
                        else
                        {
                            message.Write(buffer, 0, part.Count);
                            if (message.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(message.GetBuffer().AsSpan(0, 4)) != 3) discardBinary = true;
                        }
                        if (discardBinary) message.SetLength(0);
                    }
                } while (!part.EndOfMessage);
                if (state.Status is AiOperationStatus.Completed or AiOperationStatus.Failed or AiOperationStatus.Cancelled) break;
                var previous = state;
                if (part!.MessageType == WebSocketMessageType.Binary)
                {
                    if (!activePrompt || discardBinary) continue;
                    state = ComfyEventParser.ParseBinary(message.ToArray(), state);
                }
                else
                {
                    var json = Encoding.UTF8.GetString(message.ToArray());
                    using var eventData = JsonDocument.Parse(json);
                    if (eventData.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("prompt_id", out var eventId)
                        && eventData.RootElement.TryGetProperty("type", out var eventType) && eventType.GetString() is "execution_start" or "executing")
                        activePrompt = eventId.GetString() == promptId;
                    if (cloudOutputs != null && data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("prompt_id", out var job) && job.GetString() == promptId &&
                        data.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.String &&
                        data.TryGetProperty("output", out var output))
                        cloudOutputs[node.GetString()!] = JsonNode.Parse(output.GetRawText());
                    state = ComfyEventParser.Parse(json, promptId, state);
                }
                if (state.Status == AiOperationStatus.Running && state.NodeId is {} nodeId
                    && state.Stage == "Running node " + nodeId && workflow[nodeId]?["class_type"]?.GetValue<string>() is {} nodeName)
                    state = state with { Stage = nodeName, QueuePosition = null };
                if (previous != state) progress?.Report(state);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (interruptOnCancel) try
            {
                if (Address.IsCloud)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var cancelled = await Send("queue", JsonContent.Create(new { delete = new[] { promptId } }), timeout.Token);
                }
                else await InterruptAsync(CancellationToken.None);
            }
            catch { }
            progress?.Report(state with { Status = AiOperationStatus.Cancelled, Stage = "Cancelled" });
            throw;
        }
        if (state.Status == AiOperationStatus.Failed) throw new InvalidOperationException(state.Error ?? "ComfyUI execution failed.");
        if (state.Status == AiOperationStatus.Cancelled) throw new OperationCanceledException("ComfyUI execution was cancelled.");
        if (cloudOutputs != null)
        {
            var result = JsonDocument.Parse(new JsonObject { [promptId] = new JsonObject { ["outputs"] = cloudOutputs } }.ToJsonString());
            return new ComfyExecutionResult(promptId, result, FindImages(result.RootElement, promptId)) { CreditsUsed = state.CreditsUsed };
        }
        // The success WebSocket event can beat persistence of the history record, especially for a fully cached
        // prompt. Wait briefly for its outputs instead of reporting a false "completed without an image" error.
        JsonDocument? history = null;
        var attempts = Math.Max(2, (int)Math.Ceiling(ConnectionTimeout.TotalMilliseconds / 100));
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            history?.Dispose();
            history = await HistoryAsync(promptId, cancellationToken);
            var images = FindImages(history.RootElement, promptId);
            if (images.Count > 0 || workflow.ContainsKey("enhanced_prompt") && AiTaskService.EnhancedText(history.RootElement, promptId) != null || attempt == attempts - 1) return new ComfyExecutionResult(promptId, history, images) { CreditsUsed = state.CreditsUsed };
            await Task.Delay(100, cancellationToken);
        }
        throw new InvalidOperationException("ComfyUI history polling ended unexpectedly.");
    }

    private static AiOperationState FromQueue(AiOperationState state, ComfyQueueState queue) =>
        queue.PromptRunning ? state with { Status = AiOperationStatus.Running, Stage = "Generating", QueuePosition = null }
        : queue.Position is {} position ? state with { QueuePosition = position, Stage = $"Queued ({position})" } : state;

    public Task<JsonDocument> HistoryAsync(string promptId, CancellationToken cancellationToken = default) => GetJson("history/" + Uri.EscapeDataString(promptId), cancellationToken);

    private static string ResultPath(ComfyImageReference image) =>
        $"view?filename={Uri.EscapeDataString(image.Filename)}&subfolder={Uri.EscapeDataString(image.Subfolder)}&type={Uri.EscapeDataString(image.Type)}";

    public async Task<byte[]> DownloadSvgAsync(ComfyImageReference image, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        var token = deadline.Token;
        using var response = await Send(ResultPath(image), null, token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await EnsureSuccess(response, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        await TransferProgress.CopyAsync(stream, output, "Downloading SVG…", response.Content.Headers.ContentLength,
            Transfer, token, Composa.Model.SmartObjectSource.MaxOriginalSvgBytes).ConfigureAwait(false);
        return output.ToArray();
    }

    public async Task<SKBitmap> DownloadAsync(ComfyImageReference image, CancellationToken cancellationToken = default)
    {
        var query = ResultPath(image);
        var progress = Transfer;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        var token = deadline.Token;
        using var response = await Send(query, null, token, progress == null
            ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await EnsureSuccess(response, token).ConfigureAwait(false);
        await using var stream = await MeasuredHttpContent.ReadResultAsync(response.Content, progress,
            http.MaxResponseContentBufferSize, token).ConfigureAwait(false);
        return ImageFiles.Load(stream, image.Filename, Composa.Model.ColorDepth.Eight);
    }

    public async Task<ComfyServerCapabilities> ReadCapabilitiesAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ConnectionTimeout);
        using var objects = await GetJson("object_info", timeout.Token).ConfigureAwait(false);
        return ParseCapabilities(objects.RootElement);
    }

    private async Task<JsonDocument> GetJson(string path, CancellationToken cancellationToken)
    {
        using var response = await Send(path, null, cancellationToken);
        await EnsureSuccess(response, cancellationToken);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    private async Task EnsureSuccess(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (apiKey() is { Length: > 0 } credential) body = body.Replace(credential, "[redacted]", StringComparison.Ordinal);
        throw new HttpRequestException($"ComfyUI returned {(int)response.StatusCode} {response.ReasonPhrase}: {body}", null, response.StatusCode);
    }

    private const string InvalidStats = "The server did not return ComfyUI system information. Check the server address.";
    private const string InvalidNodes = "The server did not return a valid ComfyUI node catalog. Check the server address.";

    internal static ComfyServerInfo ParseInfo(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("system", out var system)
            || system.ValueKind != JsonValueKind.Object) throw new JsonException(InvalidStats);
        static string? Field(JsonElement item, string name)
        {
            if (!item.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
            return field.ValueKind == JsonValueKind.String ? field.GetString() : throw new JsonException(InvalidStats);
        }
        var version = Field(system, "comfyui_version");
        var os = Field(system, "os");
        var python = Field(system, "python_version");
        if (string.IsNullOrWhiteSpace(version) && string.IsNullOrWhiteSpace(os) && string.IsNullOrWhiteSpace(python))
            throw new JsonException(InvalidStats);
        var devices = new List<string>();
        var memory = new List<ComfyDeviceMemory>();
        if (root.TryGetProperty("devices", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array) throw new JsonException(InvalidStats);
            foreach (var device in list.EnumerateArray())
            {
                if (device.ValueKind != JsonValueKind.Object) throw new JsonException(InvalidStats);
                var name = Field(device, "name") ?? "Device";
                devices.Add(name);
                long Number(string key) => device.TryGetProperty(key, out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt64(out var v) ? Math.Max(0, v) : 0;
                memory.Add(new(name, Field(device, "type") ?? "", (int)Number("index"), Number("vram_total"), Number("vram_free")));
            }
        }
        return new(version, os, python, devices) { Memory = memory };
    }

    internal static ComfyServerCapabilities ParseCapabilities(JsonElement root)
    {
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        var assets = new Dictionary<EngineAssetKind, HashSet<string>>();
        var modelChoices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var definitions = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException(InvalidNodes);
        foreach (var node in root.EnumerateObject())
        {
            if (node.Value.ValueKind != JsonValueKind.Object) throw new JsonException(InvalidNodes);
            nodes.Add(node.Name);
            if ((node.Name is "OpenAIGPTImageNodeV2" or "GeminiNanoBanana2V2" or NanoBanana.Node3 or PartnerNodes.NanoBananaSvg or "OpenAIChatNode" or "OpenAIChatConfig" or PartnerNodes.SeedreamNode || node.Name.StartsWith("SeedVR2", StringComparison.Ordinal))
                && JsonNode.Parse(node.Value.GetRawText()) is JsonObject definition) definitions[node.Name] = definition;
            if (!node.Value.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) continue;
            foreach (var sectionName in new[] { "required", "optional" })
            {
                if (!input.TryGetProperty(sectionName, out var section) || section.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in section.EnumerateObject())
                {
                    if (!AssetKind(entry.Name, node.Name, out var kind) || entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() == 0) continue;
                    var choices = entry.Value[0];
                    // ComfyUI historically returned choices directly as the first array item. Current releases
                    // describe a COMBO there and put its choices in the second item's options array.
                    if (choices.ValueKind != JsonValueKind.Array && entry.Value.GetArrayLength() > 1
                        && entry.Value[1].ValueKind == JsonValueKind.Object
                        && entry.Value[1].TryGetProperty("options", out var options)) choices = options;
                    if (choices.ValueKind != JsonValueKind.Array) continue;
                    if (!assets.TryGetValue(kind, out var names)) assets[kind] = names = new(StringComparer.OrdinalIgnoreCase);
                    var loaderNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var choice in choices.EnumerateArray()) if (choice.ValueKind == JsonValueKind.String && choice.GetString() is { } name)
                    { names.Add(name); loaderNames.Add(name); }
                    modelChoices[node.Name + "." + entry.Name] = loaderNames;
                }
            }
        }
        return new() { NodeTypes = nodes, Assets = assets, ModelChoices = modelChoices, NodeDefinitions = definitions };
    }

    internal static bool AssetKind(string input, string node, out EngineAssetKind kind)
    {
        var key = input.ToLowerInvariant();
        if (input == "model" && node == "SeedVR2LoadDiTModel") kind = EngineAssetKind.DiffusionModel;
        else if (input == "model" && node == "SeedVR2LoadVAEModel") kind = EngineAssetKind.Vae;
        else if (key.Contains("bg_removal") || key.Contains("background_removal") ||
            node.Contains("BackgroundRemoval", StringComparison.OrdinalIgnoreCase) && key is "model" or "model_name" or "weights")
            kind = EngineAssetKind.BackgroundRemoval;
        else if (key.Contains("lora")) kind = EngineAssetKind.Lora;
        else if (key.Contains("vae")) kind = EngineAssetKind.Vae;
        else if (key.Contains("clip") || key.Contains("text_encoder")) kind = EngineAssetKind.TextEncoder;
        else if (key.Contains("ckpt") || key.Contains("checkpoint")) kind = EngineAssetKind.Checkpoint;
        else if (key.Contains("unet") || key.Contains("diffusion")) kind = EngineAssetKind.DiffusionModel;
        else if (node.Contains("Upscale", StringComparison.OrdinalIgnoreCase) && key.Contains("model")) kind = EngineAssetKind.Upscaler;
        else { kind = default; return false; }
        return true;
    }

    internal static IReadOnlyList<ComfyImageReference> FindImages(JsonElement root, string promptId)
    {
        if (root.TryGetProperty(promptId, out var prompt)) root = prompt;
        if (!root.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Object) return [];
        var result = new List<ComfyImageReference>();
        foreach (var node in outputs.EnumerateObject())
        {
            if (!node.Value.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array) continue;
            foreach (var image in images.EnumerateArray())
            {
                var filename = image.TryGetProperty("filename", out var f) ? f.GetString() : null;
                if (filename == null) continue;
                result.Add(new(filename,
                    image.TryGetProperty("subfolder", out var s) ? s.GetString() ?? "" : "",
                    image.TryGetProperty("type", out var t) ? t.GetString() ?? "output" : "output",
                    node.Name));
            }
        }
        return result;
    }

    public void Dispose() { if (ownsHttp) http.Dispose(); }
}
