using System.Text.Json;
using Composa.AI;
using Composa.Editing;
using Composa.Painting;
using Composa.Vision;

namespace Composa.App;

public enum EditorTheme { Classic, DarkNeutral, LightNeutral }

public enum ObjectSelectionSource { AnySubject, Person, PlainBackdrop, ComfyUI, MobileSam = 5, EfficientSamTi = 6, Local = 7 }

/// <summary>Preferences remembered between launches, stored in the platform's config directory (<see cref="AppPaths.Config"/>).</summary>
public sealed class Settings
{
    public Dictionary<string, Composa.AI.RegionDelivery> RegionModes { get; set; } = [];
    public Composa.AI.RegionDelivery RegionMode(string engineId) => RegionModes.GetValueOrDefault(engineId,
        engineId is "flux3-image-klein" or AI.IdeogramWorkflow.EngineId ? Composa.AI.RegionDelivery.Coordinates : Composa.AI.RegionDelivery.Overlay);

    public List<string> RecentFiles { get; set; } = [];
    public List<Dialogs.CanvasPreset> RecentCanvasPresets { get; set; } = [];
    public List<Dialogs.CanvasPreset> UserCanvasPresets { get; set; } = [];
    public AI.WorkflowPreferences Workflows { get; set; } = new();
    public string? SceneCameraRepairModelKey { get; set; }
    public MoGeVersion DepthModel { get; set; }
    public SceneLightNormalModel SceneLightModel { get; set; }
    public GeometryBackend? OnnxGeometryBackend { get; set; }
    public GeometryBackend? MoGe3Backend { get; set; }
    public GeometryBackend? MarigoldBackend { get; set; }
    public string? MoGe3VulkanRunner { get; set; }
    public bool AcceptedMarigoldTerms { get; set; }
    public string? PanoramaPythonPath { get; set; }
    public string? PanoramaComfyRoot { get; set; }
    public string? AiStorageDirectory { get; set; }
    public bool StartManagedComfy { get; set; } = true;
    public Dictionary<string, string> ComfyLocalInstallations { get; set; } = [];
    public Dictionary<string, string> ComfyLocalLibraries { get; set; } = [];
    public bool RememberAiPrompts { get; set; } = true;
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 820;
    public bool Maximized { get; set; }
    public string Language { get; set; } = "en";
    public string InterfaceAccent { get; set; } = "neutral";
    public EditorTheme Theme { get; set; } = EditorTheme.Classic;
    public IconStyle IconStyle { get; set; }
    public bool EditorWelcomeSeen { get; set; }
    public bool CanvasOnly { get; set; }
    public Dictionary<string, WorkspaceLayout> Workspaces { get; set; } = [];
    public int JpegQuality { get; set; } = 90;
    public bool ShowPixelGrid { get; set; } = true;
    /// <summary>Toggles that belong to the person rather than to a document, kept the way Photoshop keeps its tool options.</summary>
    public bool ShowTransformControls { get; set; } = true;
    public bool AutoSelect { get; set; } = true;
    public bool PickIndividualLayers { get; set; }
    public bool AutoUpdateLinkedSources { get; set; } = true;
    public DisplayColorMode DisplayColorMode { get; set; } = DisplayColorMode.Automatic;
    public string? DisplayProfilePath { get; set; }
    public ObjectSelectionSource ObjectSelectionModel { get; set; } = ObjectSelectionSource.Local;
    public bool ObjectSelectionQuickOutline { get; set; }
    public ObjectSelectionProfile LocalSelectionProfile { get; set; }
    public string ToolsPosition { get; set; } = "Left";
    public ToolPaletteSettings? ToolPalette { get; set; }
    public int PromptSelectionRevision { get; set; } = 1;
    public string? ObjectSelectionComfyModel { get; set; }
    public Composa.Editing.ViewOptions View { get; set; } = new();
    public BrushSettings Brush { get; set; } = BrushSettings.PaintDefaults;
    public bool BrushSpacingDefaultsUpdated { get; init; } = true;
    public bool SelectionSampleAllLayers { get; set; }
    public bool RetouchSampleAllLayers { get; set; }
    public Composa.Painting.BrushSettings? EraserBrush { get; set; }
    public double HealingBrushHardness { get; set; } = 1;
    public Dictionary<string, Composa.Painting.BrushSettings> ToolBrushes { get; set; } = [];
    public Dictionary<Composa.Editing.Tool, bool> RetouchSampleAllLayersByTool { get; set; } = [];
    public Dictionary<Composa.Editing.Tool, bool> CloneAlignedByTool { get; set; } = [];
    public Dictionary<Composa.Editing.Tool, double> FeatherByTool { get; set; } = [];
    public Dictionary<string, Composa.Painting.BrushSettings> EraserPresets { get; set; } = [];
    public Dictionary<string, Composa.Painting.BrushSettings> BrushPresets { get; set; } = [];
    /// <summary>The panels under the Layers panel by title: whether each is shown, collapsed to its header, and how tall it is.</summary>
    public bool TabbedPanels { get; set; }
    public Dictionary<string, DockPanelState> Dock { get; set; } = [];
    /// <summary>Rebound shortcuts by command id: a gesture string, or empty for none. Missing entries keep the default.</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = [];
    public List<string> DisabledScriptPlugins { get; set; } = [];

    /// <summary>ComfyUI is always addressed as a server URL, whether it runs on this computer or another one.</summary>
    public string RegularComfyUrl { get; set; } = "http://127.0.0.1:8188";
    public string ComfyServerUrl { get; set; } = "http://127.0.0.1:8188";
    public int ComfyConnectionTimeoutSeconds { get; set; } = 5;
    /// <summary>Only the environment variable NAME is persisted, never the API credential.</summary>
    public string ComfyApiKeyEnvironment { get; set; } = "COMPOSA_COMFY_API_KEY";
    public string AiApiQuality { get; set; } = "low";
    public string AiApiSize { get; set; } = "auto";
    public bool AiLorasEnabled { get; set; }
    public bool UseSelectionGpu { get; set; } = true;
    public bool UseRasterFilterGpu { get; set; } = Composa.Rendering.GpuAcceleration.CanEnable;
    public bool UseEditorGpu { get; set; } = Composa.Rendering.GpuAcceleration.CanEnable;
    public bool AiShowContextBounds { get; set; } = true;
    public int AiSelectionContextPercent { get; set; } = Composa.AI.AutomaticAiMask.DefaultContextPercent;
    public bool AiFloatingCollapsed { get; set; }
    // Placement isn't a user preference anymore. Never restore a stale false value from a profile.
    internal bool AiToolbar { get; set; } = true;
    public bool AiToolbarLabels { get; set; }
    public bool AiResultsBelow { get; set; }
    public bool AiKeepPrompt { get; set; } = true;
    public bool AiShiftCanvas { get; set; } = true;
    public int AiDefaultsRevision { get; set; } = 1;
    /// <summary>Server-side loader identifiers per normalized endpoint; never filesystem paths on the client.</summary>
    public HashSet<string> HiddenImageModels { get; set; } = [];
    public Dictionary<string, Dictionary<string, string>> ComfyModelSelections { get; set; } = [];

    public IReadOnlyDictionary<string, string> ComfyModelsFor(string serverUrl)
    {
        try
        {
            if (ComfyModelSelections.TryGetValue(AI.ComfyServerAddress.Parse(serverUrl).ToString(), out var choices)) return choices;
        }
        catch (FormatException) { /* An invalid saved address can be corrected in Connection settings. */ }
        return new Dictionary<string, string>();
    }

    public void SetComfyModels(string serverUrl, IReadOnlyDictionary<string, string> choices) =>
        ComfyModelSelections[AI.ComfyServerAddress.Parse(serverUrl).ToString()] = new(choices, StringComparer.Ordinal);

    public void MigrateComfyUpscaler(string serverUrl, IEnumerable<AI.WorkflowModelSlot> slots)
    {
        var address = AI.ComfyServerAddress.Parse(serverUrl).ToString();
        if (ComfyModelSelections.ContainsKey(address) || string.IsNullOrWhiteSpace(AiUpscalerModel) || AiUpscalerModel == DefaultUpscalerModel) return;
        var choices = slots.Where(slot => slot.Kind == Composa.AI.EngineAssetKind.Upscaler)
            .ToDictionary(slot => slot.Key, _ => AiUpscalerModel, StringComparer.Ordinal);
        if (choices.Count > 0) SetComfyModels(address, choices);
    }
    public string? AiEngineId { get; set; }
    /// <summary>Generation pixel budget; the actual dimensions follow the selection/document aspect ratio.</summary>
    public double AiMegapixels { get; set; } = 1;
    public bool AiOriginalSize { get; set; } = true;
    public Composa.AI.AiExpansionMode AiExpansionMode { get; set; } = Composa.AI.AiExpansionMode.MaskedRegion;
    public int AiExpansionMinimumSide { get; set; } = 1024;
    public int AiWholeExpansionMinimumSide { get; set; }
    /// <summary>Pixel budget for each AI reference image; null keeps the original dimensions.</summary>
    public double? AiReferenceMegapixels { get; set; } = 1;
    // Legacy edge controls roundtrip for older builds; TEST generation ignores them.
    public int AiMaskGrow { get; set; } = 16;
    public int AiMaskBlend { get; set; } = 48;
    public int AiMaskBlur { get; set; } = 16;
    /// <summary>FLUX Fill keeps its smaller context and soft edge independently of other operations.</summary>
    public int AiFluxFillMaskGrow { get; set; } = 4;
    public int AiFluxFillMaskBlend { get; set; } = 8;
    public int AiFluxFillMaskBlur { get; set; } = 4;
    public double AiFluxFillMaskContext { get; set; } = 1.2;
    public string AiColorMatch { get; set; } = "off";
    public int AiGptMaskGrow { get; set; } = 4;
    public int AiGptMaskBlend { get; set; } = 8;
    public bool ComfyAdditionalPromptEnabled { get; set; } = true;
    public string ComfyAdditionalPrompt { get; set; } = Composa.AI.AiPromptDefaults.PreserveAppearance;
    public bool AiAlignMaskedEdits { get; set; } = true;
    public bool ExternalModelsEnabled { get; set; } = true;
    public string? EnhancerProvider { get; set; }
    public string EnhancerRemoteCli { get; set; } = "codex";
    public string EnhancerCodexPath { get; set; } = "";
    public string EnhancerCodexModel { get; set; } = "";
    public AI.ImageGenerationRoute ImageGenerationRoute { get; set; }
    public string ImageRemoteCodexModel { get; set; } = "";
    public string ImageRemoteCodexEffort { get; set; } = "default";
    public Dictionary<Composa.AI.AiTaskKind, AI.ImageGenerationRoute> ImageOperationRoutes { get; set; } = [];
    public string UpscaleCliPath { get; set; } = "";
    public string SegmentationCliPath { get; set; } = "";
    public string SegmentationCliModel { get; set; } = "";

    internal AI.ImageGenerationRoute ImageRouteFor(Composa.AI.AiTaskKind task)
    {
        if (task == Composa.AI.AiTaskKind.SelectSubject) task = Composa.AI.AiTaskKind.ObjectSelection;
        if (ImageOperationRoutes.TryGetValue(task, out var route) &&
            (route is AI.ImageGenerationRoute.ComfyWorkflow or AI.ImageGenerationRoute.LocalCodex or AI.ImageGenerationRoute.DirectApi
                || route == AI.ImageGenerationRoute.BuiltIn && task == Composa.AI.AiTaskKind.ObjectSelection
                || route == AI.ImageGenerationRoute.RemoteCodex && !AI.ImageOperationModels.IsUtility(task))) return route;
        if (task == Composa.AI.AiTaskKind.ObjectSelection)
            return ObjectSelectionModel == ObjectSelectionSource.ComfyUI ? AI.ImageGenerationRoute.ComfyWorkflow : AI.ImageGenerationRoute.BuiltIn;
        if (AI.GeminiImageProfile.IsSpecialOperation(task) &&
            ImageRouteFor(Composa.AI.AiTaskKind.ImageEdit) == AI.ImageGenerationRoute.DirectApi &&
            (ImageOperationApiModels.GetValueOrDefault(Composa.AI.AiTaskKind.ImageEdit) ?? ImageGenerationApiModel)
                is AI.NanoBanana.Model3 or AI.GeminiImageProfile.GatewayModel)
            return AI.ImageGenerationRoute.DirectApi;
        return task is Composa.AI.AiTaskKind.GenerateImage or Composa.AI.AiTaskKind.ImageEdit or Composa.AI.AiTaskKind.GenerativeFill
            ? ImageGenerationRoute : AI.ImageGenerationRoute.ComfyWorkflow;
    }
    public string ImageGenerationCodexPath { get; set; } = "";
    public string ImageGenerationApiUrl { get; set; } = "";
    public string ImageGenerationApiModel { get; set; } = "";
    public AI.ImageApiProvider ImageApiProvider { get; set; }
    public AI.ImageModelFamily ImageModelFamily { get; set; }
    public string ImageApiDisplayName { get; set; } = "";
    public string ImageCodexDisplayName { get; set; } = "";
    public string ImageCodexLanguageModel { get; set; } = "";
    public string ImageCodexReasoningEffort { get; set; } = "default";
    public Dictionary<Composa.AI.AiTaskKind, string> ImageOperationApiModels { get; set; } = [];
    public Dictionary<string, Dictionary<string, string>> ImageApiCatalogs { get; set; } = [];
    public Dictionary<string, HashSet<string>> ImageApiGenerationOnly { get; set; } = [];
    public Dictionary<string, HashSet<string>> ImageApiCutouts { get; set; } = [];
    public Dictionary<string, HashSet<string>> ImageApiUpscalers { get; set; } = [];
    public Dictionary<string, Dictionary<string, AI.ImageApiRate>> ImageApiRates { get; set; } = [];
    public Dictionary<string, Dictionary<string, Dictionary<string, string[]>>> ImageApiParameters { get; set; } = [];
    public Dictionary<string, string> EnhancerServerModels { get; set; } = [];
    public string EnhancerServerApiUrl { get; set; } = "";
    public string EnhancerServerApiMode { get; set; } = "auto";
    internal bool HasEnhancerModel() => !string.IsNullOrWhiteSpace(EffectiveEnhancerProvider() switch
    {
        "direct" => EnhancerApiModel,
        "local-codex" => EnhancerCodexModel,
        "comfy" => EnhancerModel,
        var provider => EnhancerServerModels.GetValueOrDefault(provider)
    });
    public string EffectiveEnhancerProvider() => EnhancerProvider ?? (EnhancerUseCompatibleApi ? "direct" : "comfy");
    public bool EnhancerUseCompatibleApi { get; set; }
    public string EnhancerApiUrl { get; set; } = "http://127.0.0.1:1234/v1";
    public string EnhancerApiModel { get; set; } = "";
    public string EnhancerApiDisplayName { get; set; } = "";
    public Dictionary<string, Dictionary<string, string>> EnhancerApiCatalogs { get; set; } = [];
    public string EnhancerModel { get; set; } = "gpt-6-luna";
    public int EnhancerMaxTokens { get; set; } = 4096;
    public string EnhancerEffort { get; set; } = "default";
    public Dictionary<string, string> EnhancerInstructions { get; set; } = [];
    public Dictionary<string, AiPromptSetting> AiPackPrompts { get; set; } = [];
    public AiPromptSetting PromptFor(string engineId) => AiPackPrompts.GetValueOrDefault(engineId)
        ?? new(ComfyAdditionalPromptEnabled, ComfyAdditionalPrompt);
    public double AiMaskContext { get; set; } = 2;
    /// <summary>GPT crop context in source pixels, independent of FLUX context and final mask feathering.</summary>
    public int AiGptContextPadding { get; set; } = AI.PartnerImageInputs.DefaultContextPadding;
    public Dictionary<string, Dictionary<string, AiOperationSettings>> GenerationPresets { get; set; } = [];
    // The model key identifies an API model or a checkpoint. Engine ids remain routing hints for installed workflows.
    public Dictionary<string, string> AiModelRoutes { get; set; } = [];
    public Dictionary<string, string> AiTaskModelKeys { get; set; } = [];
    public Dictionary<string, string> AiTaskEngineIds { get; set; } = [];
    internal bool HasExplicitImageModel(Composa.AI.AiTaskKind task) =>
        Workflows.Assignments.ContainsKey(task) ||
        (ImageRouteFor(task) switch
        {
            AI.ImageGenerationRoute.DirectApi => ImageOperationApiModels.ContainsKey(task),
            AI.ImageGenerationRoute.LocalCodex or AI.ImageGenerationRoute.RemoteCodex => true,
            _ => AiTaskEngineIds.TryGetValue(task.ToString(), out var engineId) &&
                (engineId is not ("chatgpt-image-2.5" or "flux2-klein-intel-xpu") || AiTaskModelKeys.ContainsKey(task.ToString()))
        });

    public string? EngineForTask(Composa.AI.AiTaskKind task)
    {
        if (AiTaskEngineIds.TryGetValue((task == Composa.AI.AiTaskKind.SelectSubject ? Composa.AI.AiTaskKind.ObjectSelection : task).ToString(), out var id))
            return string.IsNullOrEmpty(id) ? null : id;
        return task switch
        {
            Composa.AI.AiTaskKind.GenerateImage => "chatgpt-image-2.5",
            Composa.AI.AiTaskKind.GenerateSvg or Composa.AI.AiTaskKind.DecomposeImage => "nano-banana-3",
            Composa.AI.AiTaskKind.Upscale => "composa-upscale",
            Composa.AI.AiTaskKind.ObjectSelection or Composa.AI.AiTaskKind.SelectSubject => "composa-selection",
            _ => "flux2-klein-intel-xpu"
        };
    }
    private const string DefaultUpscalerModel = "4x-UltraSharpV2.safetensors";
    public string AiUpscalerModel { get; set; } = DefaultUpscalerModel;
    public long AiSeed { get; set; } = -1;
    public int AiVariants { get; set; } = 1;
    public Composa.AI.AiVariantMode AiVariantMode { get; set; } = Composa.AI.AiVariantMode.List;
    public int AiUpscaleFactor { get; set; } = 2;
    public List<AiLoraSetting> AiLoras { get; set; } = [];
    /// <summary>Advanced/generation preferences are independent for every workflow and editor task.</summary>
    public Dictionary<string, AiOperationSettings> AiOperations { get; set; } = [];

    private static string OperationKey(string? engineId, Composa.AI.AiTaskKind task) =>
        (engineId ?? "default") + "/" + (task == Composa.AI.AiTaskKind.SelectSubject ? Composa.AI.AiTaskKind.ObjectSelection : task);

    public AiOperationSettings OperationFor(string? engineId, Composa.AI.AiTaskKind task, bool paid = false, string? fallbackEngine = null)
    {
        if (AiOperations.TryGetValue(OperationKey(engineId, task), out var saved) ||
            fallbackEngine != null && AiOperations.TryGetValue(OperationKey(fallbackEngine, task), out saved))
            return saved with { Loras = [..saved.Loras] };
        // Legacy fields are a read-only migration seed. Editing one profile never changes another seed.
        var fill = engineId == "flux2-klein-intel-xpu" && task == Composa.AI.AiTaskKind.GenerativeFill;
        var resolutionTiers = engineId is "nano-banana-2" or "nano-banana-3" or AI.GeminiImageProfile.EngineId
            || AI.GeminiImageProfile.IsGatewayEngine(engineId);
        var profile = new AiOperationSettings
        {
            Scene = task==Composa.AI.AiTaskKind.ChangeBackground ? new() {Denoise=.95} : new(),
            OriginalSize = AiOriginalSize, Megapixels = AiMegapixels, ReferenceMegapixels = AiReferenceMegapixels,
            MaskGrow = paid ? AiGptMaskGrow : fill ? AiFluxFillMaskGrow : AiMaskGrow,
            MaskBlend = paid ? AiGptMaskBlend : fill ? AiFluxFillMaskBlend : AiMaskBlend,
            MaskBlur = fill ? AiFluxFillMaskBlur : AiMaskBlur, MaskContext = fill ? AiFluxFillMaskContext : AiMaskContext,
            ColorMatch = AiColorMatch, GptContextPadding = AiGptContextPadding,
            Seed = AiSeed, Variants = AiVariants, VariantMode = AiVariantMode,
            LorasEnabled = AiLorasEnabled, Loras = [..AiLoras],
            ApiQuality = resolutionTiers ? AI.NanoBanana.AutoResolution : AiApiQuality, UpscaleFactor = AiUpscaleFactor,
            ExpansionMode = AiExpansionMode, ExpansionMinimumSide = AiExpansionMinimumSide, WholeExpansionMinimumSide = AiWholeExpansionMinimumSide
        };
        return engineId == "flux2-klein-intel-xpu" && task == Composa.AI.AiTaskKind.GenerativeExpand
            ? profile with { OriginalSize = true, ReferenceMegapixels = 1, VariantMode = Composa.AI.AiVariantMode.List,
                MaskGrow = 16, MaskBlend = 48, MaskBlur = 16, MaskContext = 2, ColorMatch = "subtle", Seed = -1 }
            : profile;
    }

    public void SetOperation(string? engineId, Composa.AI.AiTaskKind task, AiOperationSettings profile) =>
        AiOperations[OperationKey(engineId, task)] = profile with { Loras = [..profile.Loras] };
    public List<string> CustomLayerTags { get; set; } = [];

    public string AssistantServerUrl { get; set; } = "http://127.0.0.1:8080";
    public string AssistantServerExecutable { get; set; } = Environment.GetEnvironmentVariable("COMPOSA_LLAMA_SERVER") ?? "";
    public string AssistantModelPath { get; set; } = Environment.GetEnvironmentVariable("COMPOSA_LLAMA_MODEL") ?? "";
    public int AssistantContextSize { get; set; } = 16384;
    public int AssistantMaxTokens { get; set; } = 4096;
    public string AssistantReasoning { get; set; } = "medium";
    public double AssistantTemperature { get; set; } = 0.15;
    public int AssistantGpuLayers { get; set; } = -1;
    public string AssistantProjectorPath { get; set; } = "";
    public List<string> AssistantReadFolders { get; set; } = [];
    public string AssistantMode { get; set; } = "auto";
    public bool AssistantAutoStart { get; set; } = true;
    public string AssistantProvider { get; set; } = "local";
    public string AssistantApiUrl { get; set; } = "";
    public string AssistantApiModel { get; set; } = "";
    public string AssistantApiKeyEnvironment { get; set; } = "COMPOSA_ASSISTANT_API_KEY";
    public bool AssistantVision { get; set; }
    public bool AssistantJsonResponse { get; set; }
    public bool AssistantApplyEdits { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public string AssistantApiKey { get; set; } = "";

    /// <summary>Whether the MCP server runs, so an AI agent can drive the editor. Off until someone switches it on.</summary>
    public bool AllowAiControl { get; set; }

    /// <summary>Whether to look for a newer version at launch. The manual check in the Help menu ignores this.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>When the release lookup last failed, so rapid relaunches don't repeat a failing request.</summary>
    public DateTime? LastFailedUpdateCheck { get; set; }
    /// <summary>A version the user dismissed. Only that one stays quiet; the next is announced.</summary>
    public string? SkippedVersion { get; set; }

    private static string FilePath => Path.Combine(AppPaths.Config, "settings.json");

    /// <summary>Tests and other hosts switch persistence off so they never touch the user's files.</summary>
    public static bool Persist { get; set; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? StorageNotice { get; private set; }

    public static Settings Load()
    {
        return Persist ? LoadFrom(FilePath) : new Settings();
    }

    internal static Settings LoadFrom(string path)
    {
        try
        {
            Settings settings;
            try { settings = File.Exists(path) || File.Exists(path + ".bak") ? FromJson(File.ReadAllText(path)) : new Settings(); }
            catch (Exception) when (File.Exists(path + ".bak"))
            {
                settings = FromJson(File.ReadAllText(path + ".bak"));
                settings.StorageNotice = "Preferences restored from the last backup.";
                settings.recoveredPreferences = true;
            }
            // Explicit launch overrides must win over paths remembered on another computer.
            if (Environment.GetEnvironmentVariable("COMPOSA_LLAMA_SERVER") is { Length: > 0 } server) settings.AssistantServerExecutable = server;
            if (Environment.GetEnvironmentVariable("COMPOSA_LLAMA_MODEL") is { Length: > 0 } model) settings.AssistantModelPath = model;
            if (Environment.GetEnvironmentVariable("COMPOSA_LLAMA_URL") is { Length: > 0 } url) settings.AssistantServerUrl = url;
            return settings;
        }
        catch { return new Settings { StorageNotice = "Preferences could not be read. Using defaults.", recoveredPreferences = true }; }
    }

    private static readonly JsonSerializerOptions PreferencesJson = new() { MaxDepth = 128, WriteIndented = true };

    internal Settings CopyPreferences() => FromJson(JsonSerializer.Serialize(this, PreferencesJson));

    internal static Settings FromJson(string json)
    {
        var value = JsonSerializer.Deserialize<Settings>(json, PreferencesJson) ?? new Settings();
        if (value.Language is not ("en" or "ru")) value.Language = "en";
        if (value.OnnxGeometryBackend is { } onnx && !Enum.IsDefined(onnx)) value.OnnxGeometryBackend = null;
        if (value.MoGe3Backend is { } moge && !Enum.IsDefined(moge)) value.MoGe3Backend = null;
        if (value.MarigoldBackend is { } marigold && !Enum.IsDefined(marigold)) value.MarigoldBackend = null;
        // Older preferences stored the retired MoGe-3 Wide INT8 choice as 2.
        if ((int)value.DepthModel == 2) value.DepthModel = MoGeVersion.MoGe3;
        else if (!Enum.IsDefined(value.DepthModel)) value.DepthModel = MoGeVersion.MoGe2;
        if (!Enum.IsDefined(value.SceneLightModel)) value.SceneLightModel = SceneLightNormalModel.Metric3D;
        value.ImageOperationApiModels ??= [];
        value.ImageApiCatalogs ??= [];
        value.ImageApiParameters ??= [];
        value.ImageApiGenerationOnly ??= [];
        value.ImageApiUpscalers ??= [];
        value.ImageApiCutouts ??= [];
        value.ImageApiRates ??= [];
        value.EnhancerApiCatalogs ??= [];
        value.EraserPresets ??= [];
        value.BrushPresets ??= [];
        value.RecentCanvasPresets ??= [];
        value.UserCanvasPresets ??= [];
        value.DisabledScriptPlugins ??= [];
        value.HiddenImageModels ??= [];
        if (!EditorSetup.Themes.Contains(value.Theme)) value.Theme = EditorTheme.Classic;
        value.Dock ??= [];
        if (value.Dock.TryGetValue("AI Generation", out var retired) && retired != null)
            value.Dock["AI Generation"] = retired with { Visible = false };

        // Slot keys include the factory filename. Keep selections scoped to their original server.
        foreach (var choices in value.ComfyModelSelections.Values)
        foreach (var (engine, node, type, input, oldDefault, newDefault) in new[]
        {
            ("seedvr2-native", "model", "UNETLoader", "unet_name", "seedvr2_3b_fp16.safetensors", "seedvr2_7b_int8_convrot.safetensors"),
            ("seedvr2-native", "vae", "VAELoader", "vae_name", "ema_vae_fp16.safetensors", "seedvr2_ema_vae_fp16.safetensors"),
            ("composa-upscale", "model", "UpscaleModelLoader", "model_name", "4x-UltraSharpV2.safetensors", "4x_NMKD-Siax_200k.pth"),
            ("composa-selection", "model", "LoadBackgroundRemovalModel", "bg_removal_name", "birefnet.safetensors", "birefnet_v2_lite_dis5k_bf16.safetensors")
        })
        {
            var oldKey = JsonSerializer.Serialize(new[] { engine, type, node, input, oldDefault });
            if (choices.Remove(oldKey, out var selected))
                choices.TryAdd(JsonSerializer.Serialize(new[] { engine, type, node, input, newDefault }), selected);
        }
        MigrateFactoryModelKey("Upscale", "4x-UltraSharpV2.safetensors",
            new AI.WorkflowModelSlot("composa-upscale", "model", "UpscaleModelLoader", "model_name",
                "4x_NMKD-Siax_200k.pth", Composa.AI.EngineAssetKind.Upscaler));
        MigrateFactoryModelKey("ObjectSelection", "birefnet.safetensors",
            new AI.WorkflowModelSlot("composa-selection", "model", "LoadBackgroundRemovalModel", "bg_removal_name",
                "birefnet_v2_lite_dis5k_bf16.safetensors", Composa.AI.EngineAssetKind.BackgroundRemoval));
        void MigrateFactoryModelKey(string task, string oldFile, AI.WorkflowModelSlot slot)
        {
            var engineId = value.AiTaskEngineIds.GetValueOrDefault(task);
            if (value.AiTaskModelKeys.GetValueOrDefault(task) != "server:" + oldFile ||
                engineId != null && engineId != slot.EngineId) return;
            var selectedFile = value.ComfyModelsFor(value.ComfyServerUrl).GetValueOrDefault(slot.Key) ?? slot.Default;
            value.AiTaskModelKeys[task] = "server:" + selectedFile.Replace('\\', '/');
        }
        // Keep the saved ComfyUI choice and migrate older local routes.
        if (value.ObjectSelectionModel is not (ObjectSelectionSource.Local or ObjectSelectionSource.ComfyUI)
            || value.ObjectSelectionModel == ObjectSelectionSource.ComfyUI && value.ObjectSelectionComfyModel is { } model
                && !model.Contains("birefnet", StringComparison.OrdinalIgnoreCase))
            value.ObjectSelectionModel = ObjectSelectionSource.Local;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = PreferencesJson.MaxDepth });
        if (!document.RootElement.TryGetProperty(nameof(BrushSpacingDefaultsUpdated), out _))
        {
            // The old settings writer stored the factory spacing alongside the customized tip values.
            static BrushSettings UpdateSpacing(BrushSettings brush) => brush.Spacing == BrushSettings.DefaultStampSpacing
                ? brush with { Spacing = BrushSettings.DefaultPaintSpacing } : brush;

            value.Brush = UpdateSpacing(value.Brush);
            if (value.EraserBrush is { } eraser) value.EraserBrush = UpdateSpacing(eraser);
            foreach (var tool in new[] { nameof(Tool.Brush), nameof(Tool.Eraser) })
                if (value.ToolBrushes.TryGetValue(tool, out var brush))
                    value.ToolBrushes[tool] = UpdateSpacing(brush);
        }
        // Older releases recorded the build version when the welcome dialog closed.
        if (document.RootElement.TryGetProperty("SeenWelcomeVersions", out var seenVersions)
            && seenVersions.ValueKind == JsonValueKind.Array
            && seenVersions.EnumerateArray().Any(version => version.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(version.GetString())))
            value.EditorWelcomeSeen = true;
        // A migrated profile can have already seen Welcome but never saved a panel layout.
        if (value.EditorWelcomeSeen && value.Dock.Count == 0)
        {
            var layout = MainWindow.BuiltinLayout(MainWindow.DefaultPreset);
            value.Dock = layout.Panels;
            if (!document.RootElement.TryGetProperty(nameof(ToolsPosition), out _)) value.ToolsPosition = layout.ToolsPosition;
        }
        if (!document.RootElement.TryGetProperty(nameof(PromptSelectionRevision), out _))
        {
            if (value.ObjectSelectionModel is ObjectSelectionSource.MobileSam or ObjectSelectionSource.EfficientSamTi)
                value.ObjectSelectionModel = ObjectSelectionSource.Local;
            value.PromptSelectionRevision = 1;
        }
        if (!document.RootElement.TryGetProperty(nameof(AiDefaultsRevision), out _))
        {
            // One-time adoption of the requested preview defaults. Afterwards keep all custom values.
            value.AiOriginalSize = true; value.AiLorasEnabled = false;
            value.AiMaskGrow = 16; value.AiMaskBlend = 48; value.AiMaskBlur = 16; value.AiColorMatch = "off"; value.AiMaskContext = 2;
            value.AiGptMaskGrow = 4; value.AiGptMaskBlend = 8; value.AiGptContextPadding = 0;
            foreach (var task in new[] { Composa.AI.AiTaskKind.GenerativeFill, Composa.AI.AiTaskKind.GenerativeExpand, Composa.AI.AiTaskKind.GenerateImage })
                if (!value.AiTaskEngineIds.TryGetValue(task.ToString(), out var id) || id is "" or "chatgpt-image-2.5" or "flux2-klein-intel-xpu")
                    value.AiTaskEngineIds[task.ToString()] = task == Composa.AI.AiTaskKind.GenerateImage ? "chatgpt-image-2.5" : "flux2-klein-intel-xpu";
            value.AiDefaultsRevision = 1;
        }
        // Older releases stored the independent utility graphs in the FLUX 2 pack.
        foreach (var (loader, engine, task) in new[]
        {
            ("UpscaleModelLoader", "composa-upscale", "Upscale"),
            ("LoadBackgroundRemovalModel", "composa-selection", "ObjectSelection")
        })
        {
            if (value.AiTaskEngineIds.GetValueOrDefault(task) == "flux2-klein-intel-xpu")
                value.AiTaskEngineIds[task] = engine;
            var prefix = $"[\"flux2-klein-intel-xpu\",\"{loader}\",";
            foreach (var files in value.ComfyModelSelections.Values)
            foreach (var key in files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            {
                files.TryAdd($"[\"{engine}\",\"{loader}\"," + key[prefix.Length..], files[key]);
                files.Remove(key);
            }
        }
        return value;
    }

    private bool recoveredPreferences;
    private readonly object saveGate = new();
    private long saveVersion;

    public void Save()
    {
        if (Persist) SaveTo(FilePath);
    }

    internal void SaveInBackground()
    {
        if (Persist) _ = SaveInBackgroundTo(FilePath);
    }

    internal Task SaveInBackgroundTo(string path)
    {
        // Capture mutable preferences on the calling thread. Skip any queued snapshot
        // superseded by a newer request, including the synchronous save on window close.
        var json = JsonSerializer.Serialize(this, PreferencesJson);
        var version = Interlocked.Increment(ref saveVersion);
        return Task.Run(() =>
        {
            lock (saveGate)
                if (version == Volatile.Read(ref saveVersion)) WritePreferences(path, json);
        });
    }

    internal void SaveWithWorkflows(AI.WorkflowPreferences workflows)
    {
        var previous = Workflows;
        Workflows = workflows;
        if (!Persist || SaveTo(FilePath)) return;
        Workflows = previous;
        throw new IOException(StorageNotice);
    }

    internal bool SaveTo(string path)
    {
        var json = JsonSerializer.Serialize(this, PreferencesJson);
        Interlocked.Increment(ref saveVersion);
        lock (saveGate) return WritePreferences(path, json);
    }

    private bool WritePreferences(string path, string json)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, json);
            if (File.Exists(path) && !recoveredPreferences) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path, true);
            recoveredPreferences = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StorageNotice = "Preferences could not be saved: " + error.Message;
            return false;
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public void AddRecent(string path)
    {
        RecentFiles.Remove(path);
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 12) RecentFiles.RemoveRange(12, RecentFiles.Count - 12);
        Save();
    }
}

/// <summary>How one panel of the side dock was left: shown or not, collapsed to its header or not, and its height when open.</summary>
public sealed record DockPanelState(bool Visible = true, bool Collapsed = false, double Height = 220, bool Left = false,
    int Order = 0, int Column = 0, double ColumnWeight = 1, Guid? TabGroup = null, bool ActiveTab = false, bool Standalone = false,
    bool IconOnly = false, bool Compact = false, bool AutoHeight = false);

/// <summary>View chrome only. Documents, pixels, tool options and shortcuts never belong to a workspace.</summary>
public sealed record WorkspaceLayout(Dictionary<string, DockPanelState> Panels, bool CanvasOnly, bool TabbedPanels = false, string ToolsPosition = "Left");

public sealed record AiLoraSetting(string Name = "", double Strength = 1, bool Enabled = true);
public sealed record AiPromptSetting(bool Enabled, string Text);

public sealed record AiOperationSettings
{
    public bool? AlignPixels { get; init; }
    public Composa.AI.SceneEditSettings Scene { get; init; } = new();
    public bool OriginalSize { get; init; } = true;
    public double Megapixels { get; init; } = 1;
    public double? ReferenceMegapixels { get; init; } = 1;
    public int MaskGrow { get; init; } = 16;
    public int MaskBlend { get; init; } = 48;
    public int MaskBlur { get; init; } = 16;
    public double MaskContext { get; init; } = 2;
    public string ColorMatch { get; init; } = "off";
    public int GptContextPadding { get; init; }
    public long Seed { get; init; } = -1;
    public int? WorkflowSteps { get; init; }
    public string? WorkflowSampler { get; init; }
    public int Variants { get; init; } = 1;
    public Composa.AI.AiVariantMode VariantMode { get; init; } = Composa.AI.AiVariantMode.List;
    internal IReadOnlyList<Composa.AI.AiLora> ActiveLoras(Composa.AI.EngineProfile? engine) =>
        engine?.Lora.Supported == true && LorasEnabled
            ? Loras.Take(3).Select(lora => new Composa.AI.AiLora(lora.Name, lora.Strength, lora.Enabled)).ToArray() : [];
    public bool LorasEnabled { get; init; }
    public bool IdeogramMagicPrompt { get; init; }
    public List<AiLoraSetting> Loras { get; init; } = [];
    public string ApiQuality { get; init; } = "low";
    public string NanoBananaBackground { get; init; } = "";
    public string ApiResolution { get; init; } = "auto";
    public string ApiImageQuality { get; init; } = "auto";
    public string ApiReasoning { get; init; } = "auto";
    public bool GeminiWebSearch { get; init; }
    public bool GeminiImageSearch { get; init; }
    public string NanoBananaThinkingLevel { get; init; } = "MINIMAL";
    public string NanoBananaMaskMode { get; init; } = AI.NanoBanana.FullImage;
    public bool UpscaleLayerOnly { get; init; }
    public int UpscaleFactor { get; init; } = 2;
    public Composa.AI.AiExpansionMode ExpansionMode { get; init; } = Composa.AI.AiExpansionMode.MaskedRegion;
    public int ExpansionMinimumSide { get; init; } = 1024;
    public int WholeExpansionMinimumSide { get; init; }
}
