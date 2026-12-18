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
        var files = ServerFiles;
        foreach (var task in AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled))
            choices[task] = ImageOperationModels.Choices(service, task, null, files, destination.Workflows,
                destination, true, true, [], null)
                .Where(c => c.Available && !c.BuiltIn && !c.AssignedWorkflow).ToArray();
        foreach (var (task, selected) in selectedTools.ToArray())
            if (!Available(task).Any(c => c.SelectionKey == selected.SelectionKey)) selectedTools.Remove(task);
    }

    private bool UsesCredits => comfy == "cloud" || SelectedProfiles.Any(p => p.PaidApi);
    private bool HasTools => comfy == "install" || new[] { AiTaskKind.Upscale, AiTaskKind.ObjectSelection }
        .Any(task => Available(task).Any());
    internal static bool CanInstall => ManagedComfy.Packages.Length > 0 && !Directory.Exists(ManagedComfy.Folder);
    private string readToken = "";
    private Dictionary<string, string?>? pendingPortableCredentials;
    private string? checkedServer;
    private string? previousAddress;

    internal void PrepareInstallation()
    {
        previousAddress ??= address;
        address = ManagedComfy.Endpoint;
        folder = ManagedComfy.Folder;
        if (checkedServer == "install") return;
        checkedServer = "install";
        extra.Clear();
        choices.Clear();
        chosen.Clear();
        selectedTools.Clear();
        cloudKey = "";
        paid = false;
        foreach (var task in AiGenerationControls.VisibleOperations.Where(AiGenerationControls.IsOperationEnabled))
            choices[task] = service.Engines.ImageModels(task, null, new Dictionary<string, string>())
                .Where(c => c.Engine.PaidApi || Order.Contains(c.Engine.Id)).ToArray();
        manualModels = false;
        suggestedId = IdeogramWorkflow.EngineId;
        if (Generators.Any(p => p.Id == suggestedId)) chosen.Add(suggestedId);
    }

    private IEnumerable<(WorkflowModelSlot Slot, string File)> Plan(EngineProfile engine, string? variant = null)
    {
        foreach (var slot in service.Engines.ModelSlots(engine))
            yield return (slot, variant != null && slot.Kind is EngineAssetKind.BackgroundRemoval or EngineAssetKind.Upscaler
                ? variant : ComfyModelInstallation.PortableFile(slot.Default));
    }

    private EngineProfile ToolEngine(Tool tool) => service.Engines.Find(tool.Background ? "composa-selection" :
        tool.Key == "SeedVR2" ? "seedvr2-native" : "composa-upscale")!;

    internal IEnumerable<(WorkflowModelSlot Slot, string File)> PortablePlan =>
        SelectedProfiles.Where(p => !p.PaidApi).SelectMany(p => Plan(p))
            .Concat(Additional.SelectMany(tool => Plan(ToolEngine(tool), tool.File)));

    private static long DownloadBytes(IEnumerable<(WorkflowModelSlot Slot, string File)> plan) =>
        plan.DistinctBy(p => p.File).Sum(item => ComfyModelInstallation.Weights[item.File].Bytes);

    private long RequiredBytes => MissingBytes(Selection.Concat(tools)) +
        (source == "comfy" && comfy == "install" ? (Package(Device)?.Size ?? 0) * 4 + DownloadBytes(PortablePlan) : 0);

    private bool MayNeedExtraRuntime => tools.Contains(Geometry) && MoGeDepth.RequiresGeometryRuntime(DepthChoice) ||
        tools.Contains(Light) && lightChoice > 0;

    private static long FreeBytes => new DriveInfo(Path.GetPathRoot(AiStorage.Root)!).AvailableFreeSpace;

    private async Task InstallServer(IProgress<TransferProgress> observer, CancellationToken cancel)
    {
        var package = Package(Device) ?? throw new PlatformNotSupportedException();
        if (!ManagedComfy.IsRunning) ManagedComfy.CheckPortAvailable(8188);
        await ManagedComfy.InstallAsync(package, observer, cancel);
        var installation = ManagedComfy.Installation ?? throw new IOException("ComfyUI was not installed.");
        foreach (var (slot, file) in PortablePlan.DistinctBy(item => item.File))
        {
            var model = ComfyModelInstallation.KnownDownload(slot, file)
                ?? throw new IOException("No verified download for " + file);
            observer.Report(new("Downloading the ComfyUI model… · " + file));
            await ComfyModelInstallation.InstallLocalAsync(installation, slot, model, observer, cancel, readToken);
        }
        cancel.ThrowIfCancellationRequested();
        observer.Report(new("ComfyUI is starting…"));
        ManagedComfy.SetProcessor(Device == 3);
        await ManagedComfy.EnsureReadyAsync(cancel);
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
                    ImageOperationModels.ApiCutouts(settings)?.Contains(id) == true ? 3 : upscalers?.Contains(id) == true ? 2 : generation?.Contains(id) == true ? 1 : 0));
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
        if (address == ComfyServerAddress.Cloud) { comfy = "cloud"; previousAddress = settings.RegularComfyUrl; }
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
                    if (string.IsNullOrWhiteSpace(cloudKey) && Settings.Persist)
                        cloudKey = UserApiKeys.Read(UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(ComfyServerAddress.Cloud).HttpBase)) ?? "";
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
                    extra.Clear();
                    selectedTools.Clear();
                    if (comfy != "cloud") cloudKey = "";
                    paid = comfy == "cloud";
                }
                if (comfy != "cloud" && Settings.Persist && string.IsNullOrEmpty(cloudKey))
                    cloudKey = UserApiKeys.Read(UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(address).HttpBase)) ?? "";
                ReadServerModels();
                chosen.IntersectWith(Available(AiTaskKind.GenerateImage).Select(c => c.Engine.Id));
                if (address != checkedServer)
                {
                    var ready = Available(AiTaskKind.GenerateImage).Where(c => !c.Engine.PaidApi &&
                        !destination.HiddenImageModels.Contains(ImageOperationModels.VisibilityKey(address, c.SelectionKey)));
                    var suggested = ready.OrderByDescending(c => c.Engine.Id == destination.AiEngineId)
                        .ThenByDescending(c => c.Engine.Id == IdeogramWorkflow.EngineId)
                        .ThenByDescending(c => Tasks(c.Engine).Contains(AiTaskKind.ImageEdit)).FirstOrDefault();
                    suggestedId = suggested?.Engine.Id;
                    manualModels = false;
                    if (suggestedId != null) chosen.Add(suggestedId);
                    paid = comfy == "cloud" && !Generators.Any(p => !p.PaidApi);
                }
                checkedServer = address;
                reviewing = false;
            }
            if (step == "models" && comfy == "install" && PortablePlan.Any(item => ComfyModelInstallation.Weights[item.File].Gated) && string.IsNullOrWhiteSpace(readToken))
                throw new FormatException(T("Введите токен чтения Hugging Face или выберите другую модель.", "Enter a Hugging Face read token or select a different model."));
            if (step == "tools" && SelectedProfiles.Any(p => p.PaidApi) && string.IsNullOrWhiteSpace(cloudKey))
                throw new FormatException(T("Укажите ключ Comfy.org для платных моделей.", "Enter a Comfy.org key for paid models."));
            if (step == "models" && SelectedProfiles.Any(p => p.PaidApi) && string.IsNullOrWhiteSpace(cloudKey))
            {
                paid = true;
                Render();
                throw new FormatException(T("Укажите ключ Comfy.org для платных моделей.", "Enter a Comfy.org key for paid models."));
            }
            if (step == "cli")
            {
                host.IsEnabled = actions.IsEnabled = left.IsEnabled = false;
                status.Text = T("Проверяем Codex CLI и вход…", "Checking Codex CLI and login…");
                await LocalCodex.CheckInstallationAsync(draft.ImageGenerationCodexPath, cancel);
            }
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
    private ImageApiProvider? providerOverride;
    private DirectImageApi ImageApi() => DirectImageApi.Parse(endpoint.Trim(),
        providerOverride ?? (ReusingApi ? destination.ImageApiProvider : ImageApiProvider.Automatic));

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

    private HashSet<OnnxModel> presentFiles = [];
    private readonly HashSet<string> existingTools = [], removals = [];
    private long MissingBytes(IEnumerable<string> names) => BuiltInModels.Groups.Where(g => names.Contains(g.Name))
        .SelectMany(g => g.MissingFiles(presentFiles)).DistinctBy(f => f.Sha256).Sum(f => f.Bytes);
    private MoGeVersion DepthChoice => geometryChoice == 1 ? MoGeVersion.MoGe3 : MoGeVersion.MoGe2;
    private SceneLightNormalModel LightChoice => lightChoice switch { 1 => SceneLightNormalModel.MarigoldW4A16,
        2 => SceneLightNormalModel.MarigoldInt8, _ => SceneLightNormalModel.Metric3D };

    internal async Task ReadInstallationAsync()
    {
        await BuiltInModels.Migration;
        LoadInventory(await Task.Run(() => BuiltInModels.Files.Where(model => model.Verify()).ToHashSet()));
    }

    internal void LoadInventory(HashSet<OnnxModel> present)
    {
        presentFiles = present;
        existingTools.Clear();
        tools.Clear();
        removals.Clear();
        foreach (var group in BuiltInModels.Groups)
            if (!IsBaseSelection(group.Name) && !group.MissingFiles(present).Any()) existingTools.Add(group.Name);
        int Preferred(string[] variants, int preferred) => existingTools.Contains(variants[preferred]) ? preferred :
            Math.Max(0, Array.FindIndex(variants, existingTools.Contains));
        geometryChoice = Preferred(GeometryModels, destination.DepthModel == MoGeVersion.MoGe3 ? 1 : 0);
        lightChoice = Preferred(LightModels, destination.SceneLightModel switch { SceneLightNormalModel.MarigoldW4A16 => 1, SceneLightNormalModel.MarigoldInt8 => 2, _ => 0 });
        tools.UnionWith(existingTools.Where(n => n == Light || n == Geometry || !LightModels.Contains(n) && !GeometryModels.Contains(n)));
    }

    internal IEnumerable<OnnxModel> RemovalPlan()
    {
        var retained = BuiltInModels.Groups.Where(g => !removals.Contains(g.Name) &&
            (IsBaseSelection(g.Name) || tools.Contains(g.Name) || existingTools.Contains(g.Name)))
            .SelectMany(g => g.Files.Append(g.Compatible)).OfType<OnnxModel>().Select(f => f.File).ToHashSet();
        return BuiltInModels.Groups.Where(g => removals.Contains(g.Name) && !IsBaseSelection(g.Name))
            .SelectMany(g => g.Files.Append(g.Compatible)).OfType<OnnxModel>().Distinct()
            .Where(f => presentFiles.Contains(f) && !retained.Contains(f.File));
    }

    private async void Finish()
    {
        try
        {
            if (SettingsTransfer.IsBusy)
                throw new InvalidOperationException(T("Дождитесь завершения загрузки.", "Wait for the current download to finish."));
            if (RequiredBytes > 0 && RequiredBytes > FreeBytes)
                throw new IOException(T("Недостаточно места. Требуется ", "Not enough disk space. Required ") + Size(RequiredBytes));
            if (removals.Count > 0 && !await Prompts.Confirm(wizard, T("Удалить установленные модели?", "Remove installed models?"),
                T("После установки будут удалены выбранные файлы. Общие компоненты сохранятся.", "Selected files will be removed after installation. Shared files will be kept.") +
                "\n" + string.Join("\n", removals), Locale.T("Delete"))) return;
            if (tools.Contains(Light) && lightChoice > 0 && !destination.AcceptedMarigoldTerms)
            {
                if (!await Prompts.Confirm(wizard, "Marigold model license",
                    T("Для загрузки примите условия CreativeML Open RAIL++-M, включая раздел 5 и приложение A.",
                        "Accept the CreativeML Open RAIL++-M license including Section 5 and Attachment A.") + "\n" + SceneLightModels.Release,
                    T("Принять", "Accept"))) return;
                destination.AcceptedMarigoldTerms = true;
            }
            var changes = source == "api" ? ValidateApi() : new Dictionary<string, string?>();
            if (source == "comfy" && UsesCredits)
                changes[UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(address).HttpBase)] = cloudKey.Trim();
            AcceptChoices(changes, source == "comfy" && comfy == "install");
            wizard.Close(true);
        }
        catch (Exception error) { status.Text = Locale.Message(error.Message); }
    }

    internal void AcceptChoices(Dictionary<string, string?> credentials, bool installPortable)
    {
        if (installPortable) pendingPortableCredentials = credentials;
        else CommitChoices(credentials);
    }

    private void CommitChoices(Dictionary<string, string?> credentials)
    {
        if (Settings.Persist) UserApiKeys.Apply(credentials);
        ApplyChoices();
    }

    private void ApplyChoices()
    {
        var s = destination;
        s.ExternalModelsEnabled = source != "none";
        if (!s.ExternalModelsEnabled)
        {
            s.ImageOperationRoutes[AiTaskKind.ObjectSelection] = ImageGenerationRoute.BuiltIn;
            s.EnhancerModel = "";
        }
        if (source == "api")
        {
            var api = ImageApi();
            if (!ReusingApi || providerOverride.HasValue)
            {
                s.ImageApiProvider = api.Provider;
                s.ImageModelFamily = ImageModelFamily.Automatic;
            }
            s.ImageGenerationApiUrl = endpoint.Trim();
            s.ImageGenerationApiModel = "";
            s.ImageApiDisplayName = apiName.Trim();
            var scope = api.CredentialEndpoint.AbsoluteUri;
            s.ImageApiCatalogs[scope] = entries.ToDictionary(e => e.Id, e => e.Name);
            s.ImageApiGenerationOnly[scope] = entries.Where(e => e.Role == 1).Select(e => e.Id).ToHashSet();
            s.ImageApiCutouts[scope] = entries.Where(e => e.Role == 3).Select(e => e.Id).ToHashSet();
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
        if (source == "comfy")
        {
            if (s.ComfyServerUrl != ComfyServerAddress.Cloud) s.RegularComfyUrl = s.ComfyServerUrl;
            s.ComfyServerUrl = address;
        }
        foreach (var task in DirectImageGenerator.Operations.Where(AiGenerationControls.IsOperationEnabled))
        {
            if (task == AiTaskKind.ObjectSelection && source != "api") continue;
            if (source == "api")
            {
                var native = entries.FirstOrDefault(e => e.Role == 0 &&
                    (DirectImageGenerator.From(s) with { Route = ImageGenerationRoute.DirectApi, ApiModel = e.Id }).HasGeminiProfile);
                var prior = s.ImageOperationApiModels.GetValueOrDefault(task);
                var entry = task == AiTaskKind.ObjectSelection ? entries.FirstOrDefault(e => e.Role == 3) :
                    GeminiImageProfile.IsLayered(task) ? native :
                    task == AiTaskKind.Upscale ? native ?? entries.FirstOrDefault(e => e.Role == 2) :
                    entries.Where(e => e.Role == 0 || task == AiTaskKind.GenerateImage && e.Role == 1)
                        .OrderByDescending(e => e.Id == prior)
                        .ThenBy(e => ImageOperationModels.DefaultPriority("", e.Id, paid: true)).FirstOrDefault();
                if (entry == null)
                {
                    s.ImageOperationApiModels.Remove(task);
                    if (s.ImageRouteFor(task) == ImageGenerationRoute.DirectApi)
                        s.ImageOperationRoutes[task] = task == AiTaskKind.ObjectSelection ? ImageGenerationRoute.BuiltIn : ImageGenerationRoute.ComfyWorkflow;
                    continue;
                }
                s.ImageOperationApiModels[task] = entry.Id;
                if (task == AiTaskKind.GenerateImage) s.ImageGenerationApiModel = entry.Id;
                s.ImageOperationRoutes[task] = ImageGenerationRoute.DirectApi;
            }
            else if (source == "cli" && task != AiTaskKind.Upscale && !GeminiImageProfile.IsLayered(task))
                s.ImageOperationRoutes[task] = ImageGenerationRoute.LocalCodex;
            else if (source == "comfy" && SelectedProfiles.Where(p => Tasks(p).Contains(task))
                .MinBy(p => ImageOperationModels.DefaultPriority(p.Id, p.ApiModel, p.PaidApi)) is { } engine)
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
            var files = new Dictionary<string, string>(comfy == "install" ? s.ComfyModelsFor(address) : ServerFiles);
            if (comfy == "install")
            {
                foreach (var (slot, file) in PortablePlan) files[slot.Key] = file;
                foreach (var tool in Additional.Reverse())
                {
                    var task = tool.Background ? AiTaskKind.ObjectSelection : AiTaskKind.Upscale;
                    var engine = ToolEngine(tool);
                    foreach (var (slot, file) in Plan(engine, tool.File)) files[slot.Key] = file;
                    if (selectedTools.GetValueOrDefault(task)?.Engine.PaidApi != true)
                        selectedTools[task] = service.Engines.ModelFor(engine, task, files);
                }
                foreach (var task in AiGenerationControls.VisibleOperations.Where(t => !ImageOperationModels.IsUtility(t)))
                    if (SelectedProfiles.Where(p => Tasks(p).Contains(task))
                        .MinBy(p => ImageOperationModels.DefaultPriority(p.Id, p.ApiModel, p.PaidApi)) is { PaidApi: false } pack)
                        s.AiTaskModelKeys[task.ToString()] = service.Engines.ModelFor(pack, task, files).ModelKey;
            }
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
            if (UsesCredits) live.SessionApiKey = cloudKey.Trim();
        }
        if (tools.Contains(Geometry)) s.DepthModel = DepthChoice;
        if (tools.Contains(Light)) s.SceneLightModel = LightChoice;
    }

    internal IEnumerable<BuiltInModels.Group> SelectedGroups => Selection.Concat(tools).Distinct()
        .Select(name => BuiltInModels.Groups.Single(group => group.Name == name));

    internal async Task<bool> InstallAsync(Func<IProgress<TransferProgress>, CancellationToken, Task>? install = null)
    {
        var pending = pendingPortableCredentials;
        var previousServer = destination.ComfyServerUrl;
        var committed = false;
        try
        {
            var succeeded = await SettingsTransfer.Run("Downloading model…", async (observer, cancel) =>
            {
                await Task.Run(() => install?.Invoke(observer, cancel) ?? InstallComponents(observer, cancel, pending != null), cancel);
                cancel.ThrowIfCancellationRequested();
                if (pending == null) return;
                if (destination.ComfyServerUrl != previousServer)
                    throw new IOException("The ComfyUI server setting changed during installation. Select the installed server in AI Settings.");
                CommitChoices(pending);
                destination.Save();
                committed = true;
            });
            if (committed) await live.TestConnectionAsync();
            return succeeded;
        }
        finally
        {
            pendingPortableCredentials = null;
            readToken = "";
        }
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
            if (tools.Contains(Geometry) && MoGeDepth.RequiresGeometryRuntime(DepthChoice) && !PanoramaSetup.Runtime(destination, DepthChoice).IsAvailable)
            {
                var backend = PanoramaSetup.DepthBackend(destination, DepthChoice);
                if (backend == GeometryBackend.Vulkan) backend = GeometryBackend.Cpu;
                if (await LocalPython.ResolveAsync(destination, backend, cancel) == null)
                    await LocalGeometryRuntime.InstallAsync(AiStorage.Root, backend, cancel, observer);
            }
            if (tools.Contains(Light) && lightChoice > 0)
            {
                var backend = PanoramaSetup.LightBackend(destination);
                if (!MarigoldNormals.IsInstalled(AiStorage.Root, destination.UseSelectionGpu, backend, PanoramaSetup.LightPython(destination)) &&
                    await LocalPython.ResolveAsync(destination, backend, cancel, marigold: true) == null)
                    await MarigoldNormals.InstallAsync(AiStorage.Root, destination.UseSelectionGpu, cancel, backend, observer);
            }
            if (install) await InstallServer(observer, cancel);
            if (OnnxModels.UserDirectory != null && OnnxModels.Directory == OnnxModels.UserDirectory)
                foreach (var file in RemovalPlan())
                {
                    cancel.ThrowIfCancellationRequested();
                    if (file.Path != Path.Combine(OnnxModels.Directory, file.File) || !file.Verify()) continue;
                    File.WriteAllText(BuiltInModels.RemovalMarker(file), "");
                    File.Delete(file.Path);
                }
        }
}
