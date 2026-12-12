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
                destination, true, true, false, [], null)
                .Where(c => c.Available && !c.BuiltIn && !c.AssignedWorkflow).ToArray();
        foreach (var (task, selected) in selectedTools.ToArray())
            if (!Available(task).Any(c => c.SelectionKey == selected.SelectionKey)) selectedTools.Remove(task);
    }

    private bool HasTools => new[] { AiTaskKind.Upscale, AiTaskKind.ObjectSelection }
        .Any(task => Available(task).Any(c => !c.Engine.PaidApi));
    private string? checkedServer;
    private bool editingEntry;

    internal AiSetupWizard(Settings settings, AiTaskService tasks, Action? back)
    {
        demo = false;
        destination = settings;
        live = tasks;
        this.back = back;
        draft = new Settings { ImageGenerationCodexPath = settings.ImageGenerationCodexPath };
        address = settings.ComfyServerUrl;
        service = live.SettingsPreview(() => address);
    }

    internal Task PendingStep { get; private set; } = Task.CompletedTask;

    private async Task Advance()
    {
        var cancel = lifetime.Token;
        try
        {
            if (step == "comfy")
            {
                address = ComfyServerAddress.Parse(address).ToString();
                host.IsEnabled = actions.IsEnabled = left.IsEnabled = false;
                status.Text = T("Проверяем подключение…", "Checking connection…");
                await service.TestConnectionAsync(cancel);
                if (cancel.IsCancellationRequested) return;
                if (address != checkedServer)
                {
                    chosen.Clear();
                    selectedTools.Clear();
                    cloudKey = "";
                    paid = false;
                }
                ReadServerModels();
                chosen.IntersectWith(Available(AiTaskKind.GenerateImage).Select(c => c.Engine.Id));
                if (address != checkedServer && Generators.FirstOrDefault(p => !p.PaidApi) is { } first)
                    chosen.Add(first.Id);
                checkedServer = address;
                reviewing = false;
            }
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

    private Dictionary<string, string?> ValidateApi()
    {
        if (editingEntry) throw new FormatException(T("Сохраните модель или отмените правку.", "Save or cancel the model edit."));
        if (string.IsNullOrWhiteSpace(apiName) || string.IsNullOrWhiteSpace(apiKey) || entries.Count == 0)
            throw new FormatException(T("Введите название и ключ сервиса. Добавьте модель по ID.", "Enter the service name and key and add a model by ID."));
        var uri = DirectImageGenerator.Endpoint(endpoint);
        var changes = new Dictionary<string, string?> { [UserApiKeys.Target("ImageApi", uri)] = apiKey.Trim() };
        if (enhancePrompts)
        {
            if (!TextConfigured || !useImageService && string.IsNullOrWhiteSpace(textKey))
                throw new FormatException(T("Проверьте ID модели, адрес и ключ для текста.", "Check the text model ID, URL and key."));
            var chat = Assistant.ChatCompletionAssistantProvider.Endpoint(TextEndpoint);
            changes[UserApiKeys.Target("Direct", chat)] = (useImageService ? apiKey : textKey).Trim();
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
            if (source == "comfy" && SelectedProfiles.Any(p => p.PaidApi))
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
            s.ImageGenerationApiUrl = endpoint.Trim();
            s.ImageApiDisplayName = apiName.Trim();
            var scope = DirectImageGenerator.Endpoint(endpoint).AbsoluteUri;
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
                var entry = entries.FirstOrDefault(e => task == AiTaskKind.Upscale ? e.Role == 2 :
                    e.Role == 0 || task == AiTaskKind.GenerateImage && e.Role == 1);
                if (entry == null) continue;
                s.ImageOperationApiModels[task] = entry.Id;
                if (task == AiTaskKind.GenerateImage) s.ImageGenerationApiModel = entry.Id;
                s.ImageOperationRoutes[task] = ImageGenerationRoute.DirectApi;
            }
            else if (source == "cli" && task != AiTaskKind.Upscale)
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
            if (SelectedProfiles.Any(p => p.PaidApi)) live.SessionApiKey = cloudKey.Trim();
        }
        if (tools.Contains(Geometry)) s.DepthModel = MoGeVersion.MoGe2;
        if (tools.Contains(Light)) s.SceneLightModel = SceneLightNormalModel.Metric3D;
    }

    internal IEnumerable<BuiltInModels.Group> SelectedGroups => Selection.Concat(tools).Distinct()
        .Select(name => BuiltInModels.Groups.Single(group => group.Name == name));

    internal Task<bool> InstallAsync() => SettingsTransfer.Run("Downloading model…", (observer, cancel) =>
        Task.Run(async () =>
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
        }, cancel));
}
