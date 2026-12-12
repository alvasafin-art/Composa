using Composa.AI;
using Composa.App.AI;
using Composa.IO;
using Composa.Vision;

namespace Composa.App.Dialogs;

internal sealed partial class AiSetupWizard
{
    private readonly Settings destination = null!;
    private readonly AiTaskService live = null!;
    private readonly Action? back;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<AiTaskKind, ImageModelChoice[]> choices = [];
    private readonly Dictionary<AiTaskKind, ImageModelChoice> selectedTools = [];
    private IEnumerable<ImageModelChoice> Available(AiTaskKind task) => choices.GetValueOrDefault(task) ?? [];

    private void ReadServerModels()
    {
        choices.Clear();
        var files = destination.ComfyModelsFor(address);
        foreach (var task in AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled))
            choices[task] = ImageOperationModels.Choices(service, task, null, files, destination.Workflows,
                destination, true, true, [], null)
                .Where(c => c.Available && !c.BuiltIn && !c.AssignedWorkflow).ToArray();
        foreach (var (task, selected) in selectedTools.ToArray())
            if (!Available(task).Any(c => c.SelectionKey == selected.SelectionKey)) selectedTools.Remove(task);
    }

    private bool HasTools => new[] { AiTaskKind.Upscale, AiTaskKind.ObjectSelection }
        .Any(task => Available(task).Any(c => !c.Engine.PaidApi));
    internal static bool CanInstall => ManagedComfy.Packages.Length > 0 && !Directory.Exists(ManagedComfy.Folder);
    private string readToken = "";
    private string? checkedServer;
    private string? previousAddress;

    internal void PrepareInstallation()
    {
        previousAddress ??= address;
        address = ManagedComfy.Endpoint;
        folder = ManagedComfy.Folder;
        if (checkedServer == "install") return;
        checkedServer = "install";
        choices.Clear();
        chosen.Clear();
        selectedTools.Clear();
        cloudKey = "";
        paid = false;
        foreach (var task in AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled))
            choices[task] = service.Engines.ImageModels(task, null, new Dictionary<string, string>())
                .Where(c => c.Engine.PaidApi || c.Engine.Id is IdeogramWorkflow.EngineId or "z-image-turbo" or "krea-2-turbo").ToArray();
        if (Generators.Any(p => p.Id == IdeogramWorkflow.EngineId)) chosen.Add(IdeogramWorkflow.EngineId);
    }

    private async Task InstallServer(IProgress<TransferProgress> observer, CancellationToken cancel)
    {
        var package = Package(Device) ?? throw new PlatformNotSupportedException();
        var slots = SelectedProfiles.Where(p => !p.PaidApi).SelectMany(service.Engines.ModelSlots)
            .DistinctBy(s => (s.Kind, s.Default)).ToArray();
        await ManagedComfy.InstallAsync(package, observer, cancel);
        var installation = ManagedComfy.Installation ?? throw new IOException("ComfyUI was not installed.");
        foreach (var slot in slots)
        {
            var model = ComfyModelInstallation.KnownDownload(slot, slot.Default)
                ?? throw new IOException("No verified download for " + slot.Default);
            observer.Report(new("Downloading the ComfyUI model… · " + slot.Default));
            await ComfyModelInstallation.InstallLocalAsync(installation, slot, model, observer, cancel, readToken);
        }
        cancel.ThrowIfCancellationRequested();
        using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 8188);
        try { port.Start(); }
        catch (System.Net.Sockets.SocketException) { throw new IOException("A ComfyUI server already uses the local port."); }
        finally { port.Stop(); }
        observer.Report(new("ComfyUI is starting. Test the connection when it is ready."));
        ManagedComfy.Start(Device == 3);
        for (int attempt = 0; attempt < 90 && ManagedComfy.IsRunning; attempt++)
        {
            await Task.Delay(1000, cancel);
            using var client = new ComfyClient(ManagedComfy.Endpoint) { ConnectionTimeout = TimeSpan.FromSeconds(2) };
            try { await client.MemoryInfoAsync(cancel); return; }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !cancel.IsCancellationRequested) { }
        }
        throw new IOException("ComfyUI did not start. Check the device and installation in Settings.");
    }
    private bool editingEntry;

    internal AiSetupWizard(Settings settings, AiTaskService tasks, Action? back)
    {
        demo = false;
        destination = settings;
        live = tasks;
        this.back = back;
        draft = new Settings { ImageGenerationCodexPath = settings.ImageGenerationCodexPath };
        address = settings.ComfyServerUrl;
        if (!string.IsNullOrWhiteSpace(settings.ImageGenerationApiUrl))
        {
            endpoint = settings.ImageGenerationApiUrl;
            apiName = settings.ImageApiDisplayName;
            var generation = ImageOperationModels.GenerationOnly(settings);
            var upscalers = ImageOperationModels.ApiUpscalers(settings);
            foreach (var (id, name) in ImageOperationModels.ApiCatalog(settings))
                entries.Add(new Entry(id, string.IsNullOrWhiteSpace(name) ? id : name,
                    upscalers?.Contains(id) == true ? 2 : generation?.Contains(id) == true ? 1 : 0));
            if (entries.Count == 0 && !string.IsNullOrWhiteSpace(settings.ImageGenerationApiModel))
                entries.Add(new Entry(settings.ImageGenerationApiModel, settings.ImageGenerationApiModel, 0));
            if (settings.EffectiveEnhancerProvider() == "direct")
            {
                textAddress = settings.EnhancerApiUrl;
                textModel = settings.EnhancerApiModel;
                useImageService = TextEndpoint == textAddress;
                enhancePrompts = !string.IsNullOrWhiteSpace(textModel);
            }
        }
        if (address == ComfyServerAddress.Cloud) comfy = "cloud";
        service = live.SettingsPreview(() => address);
    }

    internal Task PendingStep { get; private set; } = Task.CompletedTask;

    private async Task Advance()
    {
        var cancel = lifetime.Token;
        try
        {
            if (step == "comfy" && comfy == "install")
            {
                PrepareInstallation();
                reviewing = false;
            }
            else if (step == "comfy")
            {
                if (comfy == "cloud")
                {
                    if (string.IsNullOrWhiteSpace(cloudKey)) throw new FormatException(T("Введите ключ Comfy Cloud.", "Enter a Comfy Cloud key."));
                    previousAddress ??= address;
                    address = ComfyServerAddress.Cloud;
                }
                else address = ComfyServerAddress.Parse(address).ToString();
                service.SessionApiKey = comfy == "cloud" ? cloudKey.Trim() : null;
                host.IsEnabled = actions.IsEnabled = left.IsEnabled = false;
                status.Text = T("Проверяем подключение…", "Checking connection…");
                await service.TestConnectionAsync(cancel);
                if (cancel.IsCancellationRequested) return;
                if (address != checkedServer)
                {
                    chosen.Clear();
                    selectedTools.Clear();
                    if (comfy != "cloud") cloudKey = "";
                    paid = comfy == "cloud";
                }
                ReadServerModels();
                chosen.IntersectWith(Available(AiTaskKind.GenerateImage).Select(c => c.Engine.Id));
                if (comfy != "cloud" && address != checkedServer && Generators.FirstOrDefault(p => !p.PaidApi) is { } first)
                    chosen.Add(first.Id);
                checkedServer = address;
                reviewing = false;
            }
            if (step == "models" && comfy == "install" && chosen.Contains(IdeogramWorkflow.EngineId) && string.IsNullOrWhiteSpace(readToken))
                throw new FormatException(T("Введите токен чтения Hugging Face или выберите другую модель.", "Enter a Hugging Face read token or select a different model."));
            if (step == "models" && SelectedProfiles.Any(p => p.PaidApi) && string.IsNullOrWhiteSpace(cloudKey))
            {
                paid = true;
                Render();
                throw new FormatException(T("Укажите ключ Comfy.org для платных моделей.", "Enter a Comfy.org key for paid models."));
            }
            if (step == "cli" && LocalCodex.FindExecutable(draft.ImageGenerationCodexPath) == null)
                throw new FormatException(T("Укажите исполняемый файл Codex CLI.", "Select the Codex CLI executable."));
            if (step == "api") ValidateApi();
            var next = reviewing ? "review" : steps[steps.IndexOf(step) + 1];
            reviewing = false;
            Go(next);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) { status.Text = Locale.Message(error.Message); }
        finally { if (!cancel.IsCancellationRequested) host.IsEnabled = actions.IsEnabled = left.IsEnabled = true; }
    }

    private bool ReusingApi => endpoint.Trim() == destination.ImageGenerationApiUrl && !string.IsNullOrWhiteSpace(endpoint);
    private DirectImageApi ImageApi() => DirectImageApi.Parse(endpoint.Trim(),
        ReusingApi ? destination.ImageApiProvider : ImageApiProvider.Automatic);

    private Dictionary<string, string?> ValidateApi()
    {
        if (editingEntry) throw new FormatException(T("Сохраните модель или отмените правку.", "Save or cancel the model edit."));
        if (string.IsNullOrWhiteSpace(apiName) || entries.Count == 0)
            throw new FormatException(T("Введите название и ключ сервиса. Добавьте модель по ID.", "Enter the service name and key and add a model by ID."));
        var changes = new Dictionary<string, string?>();
        void Credential(string type, Uri uri, string value, bool sameEndpoint)
        {
            var target = UserApiKeys.Target(type, uri);
            if (!string.IsNullOrWhiteSpace(value)) changes[target] = value.Trim();
            else if (!sameEndpoint || !Settings.Persist || string.IsNullOrWhiteSpace(UserApiKeys.Read(target)))
                throw new FormatException(T("Введите ключ API.", "Enter an API key."));
        }
        Credential("ImageApi", ImageApi().CredentialEndpoint, apiKey, ReusingApi);
        if (enhancePrompts)
        {
            if (!TextConfigured)
                throw new FormatException(T("Проверьте ID модели, адрес и ключ для текста.", "Check the text model ID, URL and key."));
            var chat = Assistant.ChatCompletionAssistantProvider.Endpoint(TextEndpoint);
            Credential("Direct", chat, useImageService ? apiKey : textKey, TextEndpoint.Trim() == destination.EnhancerApiUrl);
        }
        return changes;
    }

    private void Finish()
    {
        try
        {
            if (SettingsTransfer.IsBusy)
                throw new InvalidOperationException(T("Дождитесь завершения загрузки.", "Wait for the current download to finish."));
            var changes = source == "api" ? ValidateApi() : new Dictionary<string, string?>();
            if (source == "comfy" && (comfy == "cloud" || SelectedProfiles.Any(p => p.PaidApi)))
                changes[UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(address).HttpBase)] = cloudKey.Trim();
            if (Settings.Persist) UserApiKeys.Apply(changes);
            ApplyChoices();
            wizard.Close(true);
        }
        catch (Exception error) { status.Text = Locale.Message(error.Message); }
    }

    private void ApplyChoices()
    {
        var s = destination;
        if (source == "api")
        {
            var api = ImageApi();
            if (!ReusingApi)
            {
                s.ImageApiProvider = api.Provider;
                s.ImageModelFamily = ImageModelFamily.Automatic;
            }
            s.ImageGenerationApiUrl = endpoint.Trim();
            s.ImageApiDisplayName = apiName.Trim();
            var scope = api.CredentialEndpoint.AbsoluteUri;
            s.ImageApiCatalogs[scope] = entries.ToDictionary(e => e.Id, e => e.Name);
            s.ImageApiGenerationOnly[scope] = entries.Where(e => e.Role == 1).Select(e => e.Id).ToHashSet();
            s.ImageApiUpscalers[scope] = entries.Where(e => e.Role == 2).Select(e => e.Id).ToHashSet();
            if (TextConfigured)
            {
                s.EnhancerProvider = "direct";
                s.EnhancerUseCompatibleApi = true;
                s.EnhancerApiUrl = TextEndpoint.Trim();
                s.EnhancerApiModel = textModel;
                s.EnhancerApiDisplayName = useImageService ? s.ImageApiDisplayName : T("API для текста", "Text API");
            }
        }
        if (source == "cli") s.ImageGenerationCodexPath = draft.ImageGenerationCodexPath;
        if (source == "comfy") s.ComfyServerUrl = address;
        foreach (var task in DirectImageGenerator.Operations.Where(AiGenerationControls.IsOperationEnabled))
        {
            if (task == AiTaskKind.ObjectSelection) continue;
            if (source == "api")
            {
                var native = entries.FirstOrDefault(e => e.Role == 0 && GeminiImageProfile.Matches(s.ImageGenerationApiUrl, e.Id));
                var prior = s.ImageOperationApiModels.GetValueOrDefault(task);
                var entry = GeminiImageProfile.IsLayered(task) ? native :
                    task == AiTaskKind.Upscale ? entries.FirstOrDefault(e => e.Role == 2) ?? native :
                    entries.OrderByDescending(e => e.Id == prior).FirstOrDefault(e => e.Role == 0 || task == AiTaskKind.GenerateImage && e.Role == 1);
                if (entry == null) continue;
                s.ImageOperationApiModels[task] = entry.Id;
                if (task == AiTaskKind.GenerateImage) s.ImageGenerationApiModel = entry.Id;
                s.ImageOperationRoutes[task] = ImageGenerationRoute.DirectApi;
            }
            else if (source == "cli" && task != AiTaskKind.Upscale && !GeminiImageProfile.IsLayered(task))
                s.ImageOperationRoutes[task] = ImageGenerationRoute.LocalCodex;
            else if (source == "comfy" && SelectedProfiles.FirstOrDefault(p => Tasks(p).Contains(task)) is { } engine)
            {
                s.AiTaskEngineIds[task.ToString()] = engine.Id;
                s.AiTaskModelKeys[task.ToString()] = Available(task).First(c => c.Engine.Id == engine.Id).ModelKey;
                s.ImageOperationRoutes[task] = ImageGenerationRoute.ComfyWorkflow;
                if (task == AiTaskKind.GenerateImage) s.AiEngineId = engine.Id;
            }
        }
        if (source == "comfy")
        {
            if (comfy == "install") s.ComfyLocalInstallations[address] = ".";
            var files = new Dictionary<string, string>(s.ComfyModelsFor(address));
            foreach (var (task, choice) in selectedTools)
            {
                if (choice.FileSlot is { } slot) files[slot.Key] = choice.Identifier;
                s.ImageOperationRoutes[task] = ImageGenerationRoute.ComfyWorkflow;
                s.AiTaskEngineIds[task.ToString()] = choice.Engine.Id;
                s.AiTaskModelKeys[task.ToString()] = choice.ModelKey;
            }
            s.SetComfyModels(address, files);
            service.SelectedEngine = service.Engines.Find(s.AiEngineId);
            live.AcceptSettingsPreview(service, address);
            if (comfy == "cloud" || SelectedProfiles.Any(p => p.PaidApi)) live.SessionApiKey = cloudKey.Trim();
        }
        if (tools.Contains(Geometry)) s.DepthModel = MoGeVersion.MoGe2;
        if (tools.Contains(Light)) s.SceneLightModel = SceneLightNormalModel.Metric3D;
    }

    internal IEnumerable<BuiltInModels.Group> SelectedGroups => Selection.Concat(tools).Distinct()
        .Select(name => BuiltInModels.Groups.Single(group => group.Name == name));

    internal async Task<bool> InstallAsync()
    {
        bool install = source == "comfy" && comfy == "install";
        try
        {
            return await SettingsTransfer.Run("Downloading model…", async (observer, cancel) =>
            {
                await Task.Run(() => InstallComponents(observer, cancel, install), cancel);
                if (install && destination.ComfyServerUrl == address)
                    await live.TestConnectionAsync(cancel);
            });
        }
        finally { readToken = ""; }
    }

    private async Task InstallComponents(IProgress<TransferProgress> observer, CancellationToken cancel, bool install)
        {
            await BuiltInModels.Migration;
            var groups = SelectedGroups.ToArray();
            var present = groups.SelectMany(g => g.Files.Append(g.Compatible)).OfType<OnnxModel>().Distinct()
                .Where(file => file.Verify()).ToHashSet();
            var files = groups.SelectMany(group => group.MissingFiles(present)).Distinct().ToArray();
            var sum = files.Sum(file => file.Bytes);
            long completed = 0;
            foreach (var file in files)
            {
                cancel.ThrowIfCancellationRequested();
                var stage = "Downloading model… · " + file.Name;
                observer.Report(new(stage, completed, sum));
                await LocalModelStore.DownloadAsync(file, TransferProgress.CountBytes(observer, stage, sum, completed), cancel);
                File.Delete(BuiltInModels.RemovalMarker(file));
                completed += file.Bytes;
            }
            if (install) await InstallServer(observer, cancel);
        }
}
