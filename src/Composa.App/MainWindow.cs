using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using Composa.App.AI;
using Composa.App.Assistant;
using Composa.App.Automation;
using Composa.App.Controls;
using Composa.AI;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow : StudioWindow
{
    private readonly List<EditorSession> sessions = [];
    private EditorSession? session;
    private readonly CanvasView canvas = new();
    private readonly LayersPanel layers = new();
    private readonly HistoryPanel history = new();
    private readonly ChannelsPanel channels = new();
    private readonly NavigatorPanel navigator;
    /// <summary>The right-hand column: the Layers panel with the panels of the Window menu under it.</summary>
    private readonly SideDock dock;
    private readonly List<Control> canvasChrome = [];
    private readonly Control documentBar;
    private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private Grid documentTabBar = null!;
    private ScrollViewer documentTabScroll = null!;
    private readonly TextBlock documentInfo = new() { Name = "DocumentInfo", FontSize = 12, Foreground = Palette.Secondary,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border optionsHost = new() { Height = 40, Background = Palette.Panel, Padding = new Thickness(12, 0) };
    private readonly Border toolOptionsHost = new() { Name = "ToolOptions" };
    private readonly StackPanel toolActions = Ui.Row(5);
    private readonly Grid combinedOptions = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
    private readonly Dictionary<Tool, ToolButton> toolButtons = [];
    private readonly TextBlock zoomText = new() { FontSize = UiTypography.Caption, Foreground = Palette.Secondary };
    private readonly Border commandNotice = new() { Background = Palette.PanelRaised, CornerRadius = new CornerRadius(5),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
        Padding = new Thickness(12,6), Margin = new Thickness(10,8), IsVisible = false };
    private readonly TextBlock hintText = new() { Foreground = Palette.Secondary, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel exportActions = Ui.Row(4);
    private readonly TextBlock warningText = new() { Foreground = Palette.SettingsWarningText, TextWrapping = TextWrapping.Wrap };
    private readonly Border canvasWarning;
    private readonly TextBlock aiText = new() { Foreground = Palette.Accent };
    private readonly Border aiContextHost = new() { Background = Brushes.Transparent, Padding = new Thickness(8, 0, 0, 0), IsVisible = false };
    private readonly AiTaskService aiTasks;
    private readonly LlamaServerHost assistantServer;
    private readonly JavaScriptRuntime scriptRuntime = new();
    private Mcp.McpHost? aiControl;
    private Mcp.McpHost? imageExchange;
    private readonly ColorSwatch foregroundSwatch = new() { Width = 26, Height = 26, CornerRadius = new CornerRadius(3) };
    private readonly ColorSwatch backgroundSwatch = new() { Width = 26, Height = 26, CornerRadius = new CornerRadius(3) };
    private readonly Panel welcome;
    private readonly UpdateNotice updateNotice = new();
    private Action? refreshOptions;
    private readonly Settings settings = Settings.Load();
    private readonly Recovery? recovery = Settings.Persist ? new Recovery() : null;
    // The status bar shows a problem in orange, or a note in the hint's color, in place of the tool hint until the next command.
    private string? problem, note;
    private string? aiWarning;
    private IDisposable? aiWarningTimer;

    public MainWindow(string? automationDirectory = null)
        : this(automationDirectory, url => new ComfyClient(url)) { }

    internal MainWindow(string? automationDirectory, Func<string, IComfyConnection> comfyClientFactory, string? libraryFolder = null,
        string? installationScripts = null)
    {
        if (Settings.Persist) settings.AiStorageDirectory ??= AiStorage.Preference(AiStorage.Root);
        (Application.Current as App)?.ApplyTheme(settings.Theme, settings.InterfaceAccent);
        selectionTool = settings.ToolPalette?.SelectionTool is Tool.SelectionBrush ? Tool.SelectionBrush : Tool.Wand;
        stampUsesPatch = settings.ToolPalette?.Patch ?? false;
        stampGroupTool = SavedStampTool(settings.ToolPalette);
        gradientShowsBucket = settings.ToolPalette?.Bucket ?? false;
        automation = new AutomationCatalog(automationDirectory ?? (Settings.Persist ? Path.Combine(AppPaths.Config, "automation") : null),
            installationScripts ?? (Settings.Persist ? Path.Combine(AppContext.BaseDirectory, "scripts") : null));
        aiTasks = new AiTaskService(() => settings.ComfyServerUrl, Path.Combine(AppContext.BaseDirectory, "ai", "engines"), comfyClientFactory)
        {
            ValidateServer = url =>
            {
                if (ManagedComfy.OwnsEndpoint(settings) && ComfyServerAddress.Parse(url) == ComfyServerAddress.Parse(ManagedComfy.Endpoint) &&
                    !ManagedComfy.IsRunning)
                    throw new IOException("ComfyUI Portable is unavailable. Start the managed installation or select a different server in AI Settings.");
            },
            ConnectionTimeoutSeconds = settings.ComfyConnectionTimeoutSeconds,
            ModelSelections = settings.ComfyModelsFor,
            WorkflowSettings = () => settings.Workflows,
            SelectionContextPercent = () => settings.AiSelectionContextPercent,
            EngineIdForTask = settings.EngineForTask,
            PreferredModelRoutes = () => settings.AiModelRoutes,
            ModelKeyForTask = task => settings.AiTaskModelKeys.GetValueOrDefault((task == AiTaskKind.SelectSubject ? AiTaskKind.ObjectSelection : task).ToString()),
            AdditionalPromptForPack = id => settings.PromptFor(id) is { Enabled: true } value ? value.Text : "",
            ApiKey = () => (Settings.Persist ? UserApiKeys.Read(UserApiKeys.Target("Comfy", ComfyServerAddress.Parse(settings.ComfyServerUrl).HttpBase)) : null)
                ?? (string.IsNullOrWhiteSpace(settings.ComfyApiKeyEnvironment) ? null : Environment.GetEnvironmentVariable(settings.ComfyApiKeyEnvironment)),
            RequestApiKey = token => Dialogs.AiDialogs.ApiKey(this, token, settings.ComfyServerUrl)
        };
        aiTasks.SelectedEngine = aiTasks.Engines.Find(settings.AiEngineId);
        if (aiTasks.SelectedEngine is { } engine)
        {
            try { settings.MigrateComfyUpscaler(settings.ComfyServerUrl, aiTasks.Engines.ModelSlots(engine)); }
            catch (Exception error) when (error is FormatException or IOException or System.Text.Json.JsonException) { /* Settings can still repair a broken URL/pack. */ }
        }
        aiTasks.StateChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(RefreshAiState);
        assistantServer = new LlamaServerHost(settings);
        Title = "Composa";
        Width = Math.Clamp(settings.WindowWidth, 560, 10000);
        Height = Math.Clamp(settings.WindowHeight, 280, 10000);
        FitWorkspace(Screens.Primary);
        ScalingChanged += (_, _) => FitWorkspace(Screens.ScreenFromWindow(this) ?? Screens.Primary);
        if (settings.Maximized) WindowState = WindowState.Maximized;
        canvas.ShowPixelGrid = settings.ShowPixelGrid;
        canvas.ShowTransformControls = settings.ShowTransformControls;
        canvas.AutoSelect = settings.AutoSelect;
        canvas.PickIndividualLayers = settings.PickIndividualLayers;
        jpegQuality = Math.Clamp(settings.JpegQuality, 1, 100);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://composa/Assets/icon.png")));

        welcome = BuildWelcome();
        aiFloatingHost.Child = BuildAiFloatingMenu();
        layers.CanDragReference = layer => !settings.CanvasOnly && (DockEditorVisible || aiFloatingHost.IsVisible || aiComposer.IsVisible)
            && aiReferences.Count < AiReferenceEditor.Capacity && Document.Flatten([layer]).Any(item => item.Pixels != null);
        EnableAiReferenceDrop(aiFloatingHost);
        aiFloatingHost.SizeChanged += (_, _) => RefreshAiFloatingPosition();
        aiFloatingLayer.Children.Add(aiFloatingHost);
        commandNotice.Child = PaintLayout.Columns("*,Auto", 0, hintText, exportActions);
        canvasWarning = Ui.Warning(warningText);
        canvasWarning.Name = "CanvasWarning";
        canvasWarning.HorizontalAlignment = HorizontalAlignment.Center;
        canvasWarning.VerticalAlignment = VerticalAlignment.Top;
        canvasWarning.Margin = new Thickness(10, 8);
        canvasWarning.MaxWidth = 560;
        canvasWarning.IsHitTestVisible = false;
        canvasWarning.IsVisible = false;
        var canvasHost = new Panel { Children = { canvas, welcome, aiFloatingLayer, aiToolbarOverlay, regionCardLayer, commandNotice, canvasWarning } };
        elementLibrary = new ElementLibrary(libraryFolder ?? AppPaths.Library);
        libraryPanel = BuildResourceLibrary();
        workspaceGrid.ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto,Auto");
        var center = workspaceGrid;
        toolSurface.Child = BuildToolRail();
        toolChrome = Chrome(toolSurface);
        center.Children.Add(toolChrome);
        var leftDivider = Ui.Separator(); leftDivider.Margin = new Thickness(0); AddAt(center, Chrome(leftDivider), 2);
        AddAt(center, canvasHost, 3);
        var rightDivider = Ui.Separator(); rightDivider.Margin = new Thickness(0); AddAt(center, Chrome(rightDivider), 4);
        var historySection = new DockSection("History", history, new());
        var channelsSection = new DockSection("Channels", channels, new(Visible: false, Height: 250));
        // The column has the Layers panel's width, so a long step name is cut off rather than widening it.
        navigator = new NavigatorPanel(canvas);
        var navigatorSection = new DockSection("Navigator", navigator, new(Visible: false, Height: 220));
        generationSection = new DockSection("AI Generation", BuildGenerationDock(), new(Visible: false, Height: 198))
        {
            MinimumExpandedHeight = 198,
            HeadingControl = dockOperation
        };
        var properties = new DockSection("Properties", BuildInspectorHost(), new(Height: 232));
        var documentInfoPanel = new Border
        {
            Name = "DocumentInfoPanel", Height = 26, Background = Palette.Panel, BorderBrush = Palette.Divider,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 0), Child = documentInfo
        };
        dock = new SideDock((header, title) => AttachPanelDrag(header, title), new DockSection("Layers", layers, new(Height: 285)),
            properties, navigatorSection, channelsSection, generationSection, historySection,
            new DockSection("Resources", libraryPanel, DefaultResourcePlacement),
            new DockSection("Document Info", documentInfoPanel, new(Height: 26, Order: int.MaxValue, Standalone: true), compactHeight: 26));
        dock.RestoreLayout(settings.Dock, persist: false);
        dock.LayoutChanged += () => { if (!editingFilterProperties) { settings.Dock = dock.CaptureLayout(); settings.Save(); } };
        AddAt(center, Chrome(dock.LeftHost), 1);
        AttachPanelDrag(toolSurface, "Tools", topOnly: true);
        PlaceTools(settings.ToolsPosition);
        SizeChanged += (_, _) => dock.UpdateWidths();
        dock.PresentationChanged += RefreshAiUi;
        dock.PresentationChanged += RefreshPropertiesAccess;
        dock.SetTabbed(settings.TabbedPanels);
        AddAt(center, Chrome(dock), 5);
        var dockOverlay = Chrome(dock.Overlay);
        dockOverlay.ZIndex = 5;
        Grid.SetColumnSpan(dockOverlay, center.ColumnDefinitions.Count);
        center.Children.Add(dockOverlay);
        history.GoToRequested += GoToHistory;

        // The update notice sits under the menu, where it is visible without covering anything.
        BuildAiContextBar();
        combinedOptions.Children.Add(toolOptionsHost);
        AddHandler(PointerPressedEvent, DismissOptions, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => CloseExtraOptions();
        Deactivated += (_, _) => CloseExtraOptions();
        aiText.IsVisible = false;
        var intelligentTools = Ui.Row(8, aiContextHost, aiText);
        toolActions.HorizontalAlignment = HorizontalAlignment.Right;
        var optionsEnd = Ui.Row(8, intelligentTools, toolActions);
        optionsEnd.VerticalAlignment = VerticalAlignment.Center;
        AddAt(combinedOptions, optionsEnd, 1);
        optionsHost.Child = combinedOptions;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*") };
        root.Children.Add(BuildCommandBar());
        AddRow(root, Chrome(updateNotice), 1);
        documentBar = BuildTabBar();
        AddRow(root, Chrome(documentBar), 2);
        AddRow(root, Chrome(optionsHost), 3);
        AddRow(root, center, 4);
        Grid.SetRowSpan(inspectorOverlay, 5);
        root.Children.Add(inspectorOverlay);
        Closed += (_, _) => CloseInspectorPopup();
        Grid.SetRowSpan(optionOverlay, 5);
        root.Children.Add(optionOverlay);
        Grid.SetRowSpan(colorOverlay, 5);
        root.Children.Add(colorOverlay);
        Content = root;
        aiFloatingLayer.IsVisible = !settings.CanvasOnly;

        ConfigureUpdates();

        canvas.ViewChanged += () => { UpdateZoomStatus(); RefreshAiFloatingPosition(); };
        canvas.CreateShapeRequested += at => _ = CreateShapeAt(at);
        canvas.PaintShapeRequested += ChooseShapePaintTarget;
        canvas.Problem += message => { problem = message; UpdateStatus(); };
        canvas.TransformPreviewChanged += QueueTransformFields;
        canvas.ToolStateChanged += () => { if (session?.WarpEdit != null || optionsPresentation.Warp) RebuildOptions(); else refreshOptions?.Invoke(); UpdateColors(); RefreshAiUi(); UpdateStatus(); };
        canvas.CanCreateArtboard = () => session != null && !embeddedTabs.ContainsKey(session);
        canvas.AiToolsAvailable = () => settings.ImageRouteFor(AiTaskKind.RemoveObject) == ImageGenerationRoute.ComfyWorkflow
            ? aiTasks.ConnectionState == ComfyConnectionState.Connected && CanRunAi(AiTaskKind.RemoveObject)
            : CanRunAi(AiTaskKind.RemoveObject);
        canvas.ObjectSelectionAvailable = () => !localSelectionBusy && (settings.ImageRouteFor(AiTaskKind.ObjectSelection) switch
        {
            ImageGenerationRoute.BuiltIn => true,
            ImageGenerationRoute.ComfyWorkflow => aiTasks.ConnectionState == ComfyConnectionState.Connected && CanRunAi(AiTaskKind.ObjectSelection),
            _ => CanRunAi(AiTaskKind.ObjectSelection)
        });
        canvas.AiSelectionCompleted += task => _ = RunAi(task, useInlinePrompt: true);
        canvas.PromptRegionEditRequested += OpenRegionPrompt;
        canvas.AiObjectSelectionRequested += (region, mode) => _ = RunObjectSelection(region, mode);
        canvas.ObjectSelectionPointRequested += (x, y, mode) => _ = RunObjectSelection(null, mode, new SkiaSharp.SKPointI(x, y));
        // Opening text from the canvas with another tool switches to the Type tool, so the toolbar has to follow.
        canvas.TextEditingChanged += () => { if (session != null) ShowTool(session.Tool); RebuildOptions(); UpdateStatus(); };
        canvas.ContextRequested += CanvasContextRequested;
        layers.LayerPicked += canvas.EnterSelectedLayerGroup;
        layers.EditTextRequested += BeginTextEdit;
        layers.AutoLayoutRequested += () => _ = PrepareAutoLayout();
        layers.EditShapeRequested += layer =>
        {
            session?.SelectLayer(layer.Id);
            SelectTool(layer.PlacedGradient != null ? Tool.Gradient : Tool.Shape);
        };
        layers.TransformRequested += () => Execute(commands.First(c => c.Id == "Transform Layer"));
        layers.ContextGesture = id => commands.FirstOrDefault(c => c.Id == id)?.Gesture;
        layers.CanOpenLayerContext = () => canvas.CanOpenEditorContext && session?.IsEditingText == false && !IsDragging && layoutProposal == null;
        layers.CanMockupLayer = (layer, fromPhoto) => session != null && (fromPhoto
            ? CanStartSmartMockup && SmartMockupDraft.CanReceive(layer) && session.Document.IsEffectivelyVisible(layer)
            : CanStartSmartMockupFor(session, layer));
        layers.EditAdjustmentRequested += layer => _ = EditAdjustmentLayer(layer, isNew: false);
        layers.NewAdjustmentRequested += kind => _ = NewAdjustmentLayer(kind);
        layers.EditEffectRequested += (layer, kind, index) => _ = EditEffect(layer, kind, index);
        layers.NewEffectRequested += kind => _ = NewEffect(kind);
        layers.EditTagsRequested += layer => _ = EditLayerTags(layer);
        layers.EditBlendingRequested += layer => _ = EditBlending(layer);
        layers.EditMaskPropertiesRequested += EditMaskProperties;
        layers.EditSmartObjectRequested += layer => OpenSmartObject(layer);
        layers.UpscaleRequested += layer => _ = UpscaleLocal(layer);
        layers.SmartMockupRequested += (layer, fromPhoto) => StartSmartMockup(layer, fromPhoto);
        SizeChanged += (_, _) =>
        {
            if (VisibleDepthEdit != null) FitDepthDock();
            if (VisibleCamera != null) UpdateCameraDock();
            else FitSmartMockupDock();
        };
        canvas.ModelPlace = SceneModelPlace;
        canvas.ModelChanged = SceneModelChange;
        canvas.ModelEnded = apply => { if (VisibleSceneModel is { } model) _ = FinishSceneModel(model, apply); };
        canvas.DepthPicked = PickDepth;
        canvas.DepthLightPoint = ChangeLightPoint;
        canvas.DepthLightAdded = AddLightPoint;
        canvas.DepthLightSelected = index =>
        {
            if (VisibleDepthEdit is not { } state) return;
            state.LightIndex = index;
            RefreshDepthPresentation();
        };
        canvas.HarmonizePoint = HarmonizeClicked;
        canvas.HarmonizeRestore = value => ChangeHarmonize(value);
        canvas.HarmonizeFinished = apply => { if (VisibleHarmonize is { } state) _ = FinishHarmonize(state, apply); };
        canvas.HarmonizeSettled = () => { if (VisibleHarmonize is { } state) QueueHarmonize(state, true); };
        canvas.CameraPoint = SetCameraPoint;
        canvas.CameraChanged = ChangeCameraPose;
        canvas.CameraGestureChanged = ChangeCameraGesture;
        canvas.CameraFinished = apply =>
        {
            if (VisibleCamera is not { } camera) return;
            if (apply) _ = ApplyCameraFrame(camera);
            else FinishSceneCamera(camera, false);
        };
        canvas.DepthDraftChanged = area => { if (VisibleDepthEdit is { } depth) RepaintDepth(depth, area); };
        canvas.DepthFinished = apply => { if (VisibleDepthEdit is { } depth) FinishSceneDepth(depth, apply); };
        layers.SceneDepthRequested += (layer, kind) => StartSceneDepth(kind, layer);
        canvas.MockupChanged = SmartMockupChanged;
        canvas.MockupPickPlane = point => _ = SuggestSmartMockup(point);
        canvas.MockupFitSurface = point => _ = FitSmartMockupSurface(point);
        canvas.MockupFinish = apply => { if (VisibleMockup is { } state) FinishSmartMockup(state, apply); };
        layers.SceneModelRequested += layer => EditSceneModel(layer);
        layers.ReplaceSmartObjectRequested += (layer, relink) => _ = ChooseSmartObjectFile(relink, layer, relink);
        layers.UpdateLinkedSmartObjectRequested += layer => _ = UpdateLinkedFromUi(layer);
        layers.LinkedSourceInfoRequested += layer => _ = LinkedSourceInfo(layer);
        channels.NewRequested += fromSelection => _ = NewAlphaChannel(fromSelection);
        channels.RenameRequested += name => _ = RenameAlphaChannel(name);
        channels.Problem += ShowProblem;
        layers.EditSmartFilterRequested += (layer, filter) => _ = SmartFilter(filter.Settings.Kind, layer, filter);
        layers.EditSmartFilterBlendingRequested += (layer, filter) => _ = SmartFilterBlending(layer, filter);

        AddHandler(PointerPressedEvent, LocalColorPointer, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (sender, e) =>
        {
            if (finishColor == null && ToolbarAiKey(e)) return;
            if (finishColor == null && InspectorPopupOpen && !IsDragging && e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseInspectorPopup();
                return;
            }
            if (finishColor == null && inspectorOverlay.IsKeyboardFocusWithin && e.KeyModifiers == KeyModifiers.None &&
                e.Key is Key.Enter or Key.Tab or Key.Space or Key.Left or Key.Right or Key.Up or Key.Down)
                return;
            if (finishColor == null) { OnWindowKeyDown(sender, e); return; }
            LocalColorKey(e);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnEditorContextKeyUp, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            CommitRegionPromptOutside(e.Source as Visual);
            TrackAiEditorInput(e.Source as Visual);
            libraryPanel.TrackInput(e.Source as Visual);
            if (lastAiEditor == null && aiFloatingPrompt.IsFocused) canvas.Focus();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            TrackAiEditorInput(e.Source as Visual);
            libraryPanel.TrackInput(e.Source as Visual);
        },
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.Source == aiFloatingPrompt || e.NavigationMethod is Avalonia.Input.NavigationMethod.Tab or Avalonia.Input.NavigationMethod.Directional)
                TrackAiEditorInput(e.Source as Visual);
            if (e.NavigationMethod is Avalonia.Input.NavigationMethod.Tab or Avalonia.Input.NavigationMethod.Directional)
                libraryPanel.TrackInput(e.Source as Visual);
        }, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, e) => canvas.ModifierKeyChanged(e.Key, e.KeyModifiers, down: true), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => canvas.ModifierKeyChanged(e.Key, e.KeyModifiers, down: false), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => { if (!SwallowAlt(e)) canvas.HandleKeyUp(e); }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragEnterEvent, OnFileDragOver);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DragDrop.SetAllowDrop(this, true);
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            ClearAiWarning();
            CancelProjectOpening();
            automationCancellation?.Cancel(); assistantServer.Dispose(); aiControl?.Dispose(); imageExchange?.Dispose();
            foreach (var references in documentAiReferences.Values) DisposeAiReferences(references);
            documentAiReferences.Clear();
        };
        if (Settings.Persist)
            Opened += async (_, _) =>
            {
                try
                {
                    using var startup = new CancellationTokenSource();
                    void StopStartup(object? sender, EventArgs args) => startup.Cancel();
                    Closed += StopStartup;
                    try
                    {
                        if (!settings.ExternalModelsEnabled) return;
                        WarmNanoBananaConnections(comfy: false);
                        // Normal ComfyUI discovery also refreshes the NB3 cache.
                        if (ManagedComfy.OwnsEndpoint(settings))
                        {
                            if (!settings.StartManagedComfy && !ManagedComfy.IsRunning) return;
                            await ManagedComfy.EnsureReadyAsync(startup.Token);
                        }
                        await aiTasks.TestConnectionAsync(startup.Token);
                    }
                    finally { Closed -= StopStartup; }
                }
                catch (IOException error) { ShowProblem(error.Message); }
                catch { /* ComfyUI is optional; the menu becomes active when a later connection test succeeds. */ }
            };

        SetSession(null);
        if (settings.AllowAiControl) _ = SetAiControl(true);
        // Image exchange is independent of full AI control. Headless tests use isolated hosts.
        if (Settings.Persist) _ = StartImageExchange(Mcp.McpPipe.ExchangeName);

        if (recovery != null)
        {
            var autosave = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            autosave.Tick += async (_, _) => { await recovery.Save(sessions); UpdateStatus(); };
            Closed += (_, _) => autosave.Stop();
            autosave.Start();
        }
        Opened += async (_, _) =>
        {
            if (Settings.Persist) _ = DiscoverStartupScripts();
            if (settings.StorageNotice is { } notice) ShowNote(notice);
            if (recovery != null) await OfferRecovery();
            if (Settings.Persist && IsVisible) await ShowEditorWelcome();
        };
        InitializeDisplayColor();
        InitializeLinkedSources();
    }

    private async Task OfferRecovery()
    {
        List<Recovery.Entry> abandoned;
        try { abandoned = await Task.Run(recovery!.FindAbandoned); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowProblem("Couldn't read recovery copies: " + error.Message); return; }
        if (abandoned.Count == 0) return;
        var choices = abandoned.Select(entry => (Entry: entry, Check: new Controls.EditorSwitch
        {
            Content = $"{entry.Title} · {entry.SavedAt:g}", IsChecked = true
        })).ToArray();
        var selected = Ui.Column(4, choices.Select(choice => (Control)choice.Check).ToArray());
        var dialog = new Dialogs.DialogWindow("Recover unsaved work",
            Ui.Column(8, Ui.Label(Locale.T("Choose the documents to recover.")), new ScrollViewer { Content = selected, MaxHeight = 300 }), "Recover selected");
        dialog.SetCancelLabel("Later");
        bool deleting = false;
        dialog.AddSecondaryAction("Delete selected…", async () =>
        {
            if (await Dialogs.Prompts.Confirm(dialog, "Delete recovery copies?", "Permanently delete the selected recovery copies?", "Delete"))
            { deleting = true; dialog.Close(false); }
        });
        var recover = await dialog.Ask(this);
        if (!recover && !deleting) return;
        foreach (var (entry, check) in choices.Where(choice => choice.Check.IsChecked == true))
        {
            if (recover)
            {
                try
                {
                    var restored = new EditorSession(await Task.Run(() => Composa.IO.ProjectFile.Load(entry.ProjectPath))) { SuggestedName = entry.Title + " (recovered)" };
                    restored.History.BaseName = "Recovered";
                    restored.MarkModified();
                    AddSession(restored);
                    recovery.Adopt(restored, entry);
                    continue;
                }
                catch (Exception error)
                {
                    await Dialogs.Prompts.Alert(this, "Couldn't recover " + entry.Title, error.Message + "\n\nThe autosaved copy was kept at " + entry.ProjectPath);
                    continue;
                }
            }
            recovery.Discard(entry);
        }
    }

    private static T AddAt<T>(Grid grid, T control, int column) where T : Control
    {
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
        return control;
    }

    private void FitWorkspace(Avalonia.Platform.Screen? screen)
    {
        var area = screen?.WorkingArea;
        var scale = screen?.Scaling ?? 1;
        // Leave room for the window frame, as in StudioSettingsLayout.
        var width = area is { Width: > 0 } w ? Math.Max(1, w.Width / scale - 18) : 10000;
        var height = area is { Height: > 0 } h ? Math.Max(1, h.Height / scale - 54) : 10000;
        MinWidth = Math.Min(560, width);
        MinHeight = Math.Min(280, height);
        if (WindowState != WindowState.Normal) return;
        if (Width > width) Width = width;
        if (Height > height) Height = height;
    }

    private static void AddRow(Grid grid, Control control, int row)
    {
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    public EditorSession? Session => session;
    /// <summary>Every open document, in tab order.</summary>
    public IReadOnlyList<EditorSession> Sessions => sessions;
    /// <summary>Whether a drag on the canvas is mutating a bitmap in place, when nothing else may touch the document.</summary>
    internal bool IsDragging => canvas.IsDragging;
    /// <summary>The remembered preferences; tests read them back without anything reaching disk.</summary>
    public Settings Settings => settings;
    public CanvasView Canvas => canvas;
    /// <summary>The tool rail's button for a tool.</summary>
    public ToolButton RailButton(Tool tool) => toolButtons[RailTool(tool)];

    private static Tool RailTool(Tool tool) => tool switch
    {
        Tool.SelectionBrush or Tool.ObjectSelectionAi => Tool.Wand,
        Tool.Bucket => Tool.Gradient,
        Tool.TextOnPath or Tool.VerticalText => Tool.Text,
        Tool.Patch or Tool.HealingBrush or Tool.SpotHealing => Tool.CloneStamp,
        _ => tool
    };

    // ---- Sessions and tabs --------------------------------------------------------------------------------------

    public void AddSession(EditorSession added)
    {
        // Reopening an editor already owned by this window activates its tab.
        // One tab owns exactly one set of subscriptions until it closes.
        if (detachSessionHandlers.ContainsKey(added))
        {
            if (session != added) SetSession(added);
            return;
        }
        // The first document starts from the remembered view options; later ones inherit them from the current tab.
        if (lastToolSource == null)
        {
            added.View = settings.View; added.PaintBrush = settings.Brush.ForEditor();
            added.EraserBrush = (settings.EraserBrush ?? settings.Brush).ForEditor();
            added.HealingBrushHardness = settings.HealingBrushHardness;
            added.SampleAllLayers = settings.SelectionSampleAllLayers;
            added.RetouchSampleAllLayersByTool = new(settings.RetouchSampleAllLayersByTool);
            // Retouch dabs have their own buildup and source sampling cadence.
            var retouchBrush = settings.Brush.ForEditor() with { Spacing = BrushSettings.DefaultStampSpacing };
            foreach (var brushTool in new[] { Tool.SpotHealing, Tool.CloneStamp, Tool.HealingBrush, Tool.RemoveObject })
            {
                added.RetouchSampleAllLayersByTool.TryAdd(brushTool, settings.RetouchSampleAllLayers);
                added.ToolBrushes.TryAdd(brushTool.ToString(), retouchBrush);
            }
            foreach (var mode in Enum.GetValues<SmearMode>())
                added.ToolBrushes[$"{Tool.Smear}.{mode}"] = retouchBrush;
            foreach (var (key, brush) in settings.ToolBrushes) added.ToolBrushes[key] = brush.ForEditor();
            added.CloneAlignedByTool = new(settings.CloneAlignedByTool);
            added.FeatherByTool = new(settings.FeatherByTool);
            if (settings.ToolPalette is { } palette)
            {
                if (Enum.IsDefined(palette.Marquee)) added.MarqueeKind = palette.Marquee;
                if (Enum.IsDefined(palette.Lasso)) added.LassoKind = palette.Lasso;
                if (Enum.IsDefined(palette.Wand)) added.WandMode = palette.Wand;
                if (Enum.IsDefined(palette.Smear)) added.SmearMode = palette.Smear;
                if (Enum.IsDefined(palette.Shape)) added.ShapeKind = palette.Shape;
                selectionTool = palette.SelectionTool switch
                {
                    Tool.Wand or Tool.SelectionBrush => palette.SelectionTool,
                    _ when palette.SelectionBrush => Tool.SelectionBrush,
                    _ => Tool.Wand
                };
                if (palette.ObjectAi || palette.Active == Tool.ObjectSelectionAi) added.WandMode = WandMode.Object;
                added.EraserMode = palette.Eraser || palette.Active == Tool.Eraser;
                stampUsesPatch = palette.Patch;
                stampGroupTool = SavedStampTool(palette);
                gradientShowsBucket = palette.Bucket;
            }
            added.Tool = Tool.Move;
        }
        sessions.Add(added);
        documentAiReferences.TryAdd(added, []);
        void HistoryChanged()
        {
            UpdateTabTitle(added);
            if (added == session && !listedRegions.SequenceEqual(added.Document.PromptRegions))
                Avalonia.Threading.Dispatcher.UIThread.Post(RefreshAiUi);
        }
        void Problem(string message) { if (added == session) ShowProblem(message); }
        void LayersChanged()
        {
            if (added != session) return;
            if (workspaceShowsArtboard != (added.ActiveArtboard != null))
            {
                if (added.Tool is Tool.Crop or Tool.Artboard)
                {
                    added.Tool = WorkspaceTool;
                    canvas.ToolChanged();
                }
                ShowTool(added.Tool);
            }
            if (added.IsChangingArtboardFocus) floatingBoundsMask = null;
            OnSessionLayersChanged();
            UpdateStatus();
        }
        void ChannelsChanged()
        {
            if (added != session || added.IsChangingArtboardFocus) return;
            UpdateStatus();
            UpdateLayerOptions();
        }
        void TextChanged()
        {
            if (added != session) return;
            refreshOptions?.Invoke();
            UpdateStatus();
        }
        var wasPaintingSelection = false;
        void SelectionChanged()
        {
            if (added != session) return;
            var paintingSelection = added.IsPaintingSelection;
            if (paintingSelection && wasPaintingSelection)
            {
                QueueAiContextBoundsRefresh();
                return;
            }
            wasPaintingSelection = paintingSelection;
            floatingBoundsMask = null;
            RefreshOpeningsButton();
            // The final target was already refreshed by LayersChanged during artboard navigation.
            if (added.IsChangingArtboardFocus) return;
            if (added.IsMovingPixels)
            {
                RefreshAiFloatingPosition();
                return;
            }
            refreshOptions?.Invoke();
            RefreshAiUi();
        }
        added.HistoryChanged += HistoryChanged;
        added.Problem += Problem;
        added.LayersChanged += LayersChanged;
        added.ChannelsChanged += ChannelsChanged;
        added.TextChanged += TextChanged;
        added.SelectionChanged += SelectionChanged;
        detachSessionHandlers.Add(added, () =>
        {
            added.HistoryChanged -= HistoryChanged;
            added.Problem -= Problem;
            added.LayersChanged -= LayersChanged;
            added.ChannelsChanged -= ChannelsChanged;
            added.TextChanged -= TextChanged;
            added.SelectionChanged -= SelectionChanged;
        });
        SetSession(added);
    }

    private void SetSession(EditorSession? next)
    {
#if CANVAS_PERFORMANCE
        var sessionStart = Stopwatch.GetTimestamp();
#endif
        if (session != null && session != next)
        {
            finishColor?.Invoke(true);
            finishFilterWorkspace?.Invoke(false);
            editorContextFlyout?.Hide();
            upscaleChoice?.TrySetResult(0);
            finishDockRegionEdit?.Invoke(true);
            session.CommitChannelControlEdit();
            if (!CommitWarp(session)) return;
            canvas.CancelInteraction();
            if (session.IsPreviewing) session.CancelPreview();
            if (session.IsEditingText) session.FinishText();
            if (session.ColorRange != null) session.CommitColorRange();
        }
        var tool = session?.Tool ?? Tool.Move;
        previewRevision++;
        previewContext = null;
        if (session != next && MockupFor(session) is { } previousDraft)
        {
            session?.ShowMockupViewport(null);
            if (MockupFor(next) != previousDraft && previousDraft.Analysis != null)
            {
                CancelSmartMockupAnalysis(previousDraft);
                previousDraft.Status = "Analysis canceled. Manual corners are available.";
            }
        }
        if (session != next && DepthFor(session) is { } previousDepth)
        {
            session?.ShowMockupViewport(null);
            if (DepthFor(next) != previousDepth && previousDepth.Analysis != null)
            {
                CancelDepthAnalysis(previousDepth);
                previousDepth.Status = "Depth analysis canceled.";
            }
        }
        if (session != next && ModelFor(session) is { } oldModel)
        {
            session?.ShowMockupViewport(null);
            if (ModelFor(next) != oldModel) oldModel.Analysis?.Cancel();
        }
        if (session != next && HarmonizeFor(session) is { } shadow)
        {
            session?.ShowMockupViewport(null);
            if (HarmonizeFor(next) != shadow) shadow.Analysis?.Cancel();
        }
        if (session != next && CameraFor(session) is { } previousCamera) StopCameraWork(previousCamera);
        if (session != next) ClearAiWarning();
        session = next;
        TrackAiEditorInput(null);
        libraryPanel.TrackInput(null);
        floatingBoundsMask = null;
        manualDockTask = null;
        aiFloatingPinnedPosition = null;
        if (session != null) CarryToolState(session, tool);
        else
        {
            foreach (var (key, button) in toolButtons) button.IsChecked = key == Tool.Move;
            RefreshWorkspaceToolSlot();
        }
        canvas.Session = session;
#if CANVAS_PERFORMANCE
        var panelsStart = Stopwatch.GetTimestamp();
#endif
        layers.Session = session;
        RefreshLibraryActions();
        history.Session = session;
        channels.Session = session;
        navigator.Session = session;
        RefreshSmartMockupPresentation();
        RefreshDepthPresentation();
        RefreshCameraPresentation();
        RefreshHarmonize();
        RefreshSceneModel();
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Switch tab panels", panelsStart);
#endif
        welcome.IsVisible = session == null;
        if (session == null) dock.DismissFlyout();
        dock.LeftHost.IsVisible = dock.IsVisible = session != null;
        RebuildTabs();
        RebuildOptions();
        RefreshCanvasLayoutView();
        UpdateColors();
        UpdateStatus();
        RefreshAiUi();
        if (session != null) canvas.Focus();
#if CANVAS_PERFORMANCE
        CanvasPerformanceTrace.StageCompleted("Set session", sessionStart);
#endif
    }

    private EditorSession? lastToolSource;

    /// <summary>Tool choice, colors and brush settings follow the user from tab to tab.</summary>
    private void CarryToolState(EditorSession target, Tool tool)
    {
        target.Detect = LocalDetect;
        if (lastToolSource is { } from && from != target)
        {
            target.CopyBrushColorsFrom(from);
            target.ToolBrushes = new(from.ToolBrushes);
            target.RetouchSampleAllLayersByTool = new(from.RetouchSampleAllLayersByTool);
            target.CloneAlignedByTool = new(from.CloneAlignedByTool);
            target.FeatherByTool = new(from.FeatherByTool);
            target.GradientRamp = from.GradientRamp;
            target.SmearMode = from.SmearMode; target.MarqueeKind = from.MarqueeKind; target.LassoKind = from.LassoKind;
            target.WandTolerance = from.WandTolerance; target.WandContiguous = from.WandContiguous;
            target.SampleAllLayers = from.SampleAllLayers;
            target.CopyShapeDefaultsFrom(from);
            target.GradientRadial = from.GradientRadial; target.GradientToTransparent = from.GradientToTransparent; target.TextDefaults = from.TextDefaults;
            target.WandMode = from.WandMode; target.ObjectEdgeOffset = from.ObjectEdgeOffset; target.View = from.View;
            target.SelectionExpandAmount = from.SelectionExpandAmount; target.SelectionContractAmount = from.SelectionContractAmount; target.SelectionFeatherAmount = from.SelectionFeatherAmount;
            target.CropRatio = from.CropRatio;
            target.SelectionBrushSize = from.SelectionBrushSize; target.SelectionBrushFeather = from.SelectionBrushFeather; target.SelectionBrushMode = from.SelectionBrushMode;
            target.Tool = tool;
        }
        lastToolSource = target;
        if (target.Tool is Tool.Crop or Tool.Artboard) target.Tool = WorkspaceTool;
        ShowTool(target.Tool);
    }

    private readonly Dictionary<EditorSession, Action> detachSessionHandlers = [];
    private readonly Dictionary<EditorSession, (TextBlock Title, TextBlock Mode, MenuItem Folder)> tabTitles = [];
    private (int Width, int Height, double Resolution, string Language)? shownDocumentInfo;

    private void UpdateDocumentInfo()
    {
        var document = session?.Document;
        (int Width, int Height, double Resolution, string Language)? info = document == null ? null :
            (document.Width, document.Height, document.Resolution, Locale.Language);
        if (shownDocumentInfo == info) return;
        shownDocumentInfo = info;
        documentInfo.Text = info is { } value
            ? Locale.Message($"{value.Width} × {value.Height} px · {value.Resolution:0.##} PPI") : "";
        ToolTip.SetTip(documentInfo, documentInfo.Text);
    }

    private void UpdateTabTitle(EditorSession item)
    {
        if (tabTitles.TryGetValue(item, out var controls))
        {
            var (title, mode, folder) = controls;
            title.Text = DocumentCaption(item);
            mode.Text = $"(RGB/{(int)item.Document.WorkingDepth})";
            var profile = item.Document.Profile.Name;
            if (!Equals(ToolTip.GetTip(mode), profile)) ToolTip.SetTip(mode, profile);
            folder.IsEnabled = item.FilePath != null;
        }
        if (session == item) UpdateWindowTitle();
    }

    private void UpdateTabTitles()
    {
        foreach (var item in tabTitles.Keys) UpdateTabTitle(item);
        if (session == null) UpdateWindowTitle();
    }

    private void UpdateWindowTitle()
    {
        UpdateDocumentInfo();
        var appTitle = "Composa";
        Title = session == null ? appTitle : $"{DocumentCaption(session)} - {appTitle}";
    }

    private static string DocumentCaption(EditorSession item) =>
        (item.FilePath == null && item.SuggestedName == null ? Locale.T("Untitled") : item.Title) + (item.IsModified ? " •" : "");

    private void RebuildTabs()
    {
        tabs.Children.Clear();
        tabTitles.Clear();
        foreach (var item in sessions)
        {
            var label = Ui.Label("", item == session ? Palette.Foreground : Palette.Secondary,
                weight: item == session ? FontWeight.SemiBold : FontWeight.Normal);
            var mode = Ui.Label("", Palette.Weak, UiTypography.Caption);
            var close = new Button { Classes = { "flat" }, Padding = new Thickness(3), Content = Icons.Create(Icons.Close, 11, Palette.Secondary), VerticalAlignment = VerticalAlignment.Center };
            close.Width = close.Height = 24;
            close.MinHeight = close.MinWidth = 0;
            close.Click += (_, e) => { _ = CloseSession(item); e.Handled = true; };
            var tab = new Border
            {
                Tag = item,
                Child = Ui.Row(5, label, mode, close), Padding = new Thickness(11, 0, 7, 0), Height = 28, CornerRadius = Palette.FieldRadius,
                Background = item == session ? Palette.ActiveTab : Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand)
            };
            if (item != session)
            {
                tab.PointerEntered += (_, _) => tab.Background = Palette.Hover;
                tab.PointerExited += (_, _) => tab.Background = Brushes.Transparent;
            }
            tab.PointerPressed += (_, e) =>
            {
                // A right-click opens the tab's menu without switching to it, as browsers do.
                var pressed = e.GetCurrentPoint(tab).Properties;
                if (pressed.IsMiddleButtonPressed) _ = CloseSession(item);
                else if (pressed.IsLeftButtonPressed && item != session) SetSession(item);
            };
            tab.ContextMenu = TabMenu(item, out var folder);
            DragDrop.SetAllowDrop(tab, true);
            tabTitles.Add(item, (label, mode, folder));
            tabs.Children.Add(tab);
            if (item == session)
                Dispatcher.UIThread.Post(() => { if (ReferenceEquals(tab.Parent, tabs)) tab.BringIntoView(); }, DispatcherPriority.Loaded);
        }
        UpdateTabTitles();
    }

    /// <summary>A click or a scrub in the History panel. Like any command it waits for a drag on the canvas to end.</summary>
    private void GoToHistory(int index)
    {
        if (session == null || canvas.IsDragging) return;
        var typing = session.IsEditingText;
        problem = note = null;
        session.GoToHistory(index);
        // Going to another state commits the text being typed, which the Type bar has to hear about.
        if (typing) RebuildOptions();
        UpdateStatus();
    }

    /// <summary>What a right-click on a tab offers, for that document whether or not it is the current one.</summary>
    private ContextMenu TabMenu(EditorSession item, out MenuItem folder)
    {
        MenuItem Entry(string header, Action run, bool enabled = true)
        {
            var entry = new MenuItem { Header = Locale.T(header), IsEnabled = enabled };
            entry.Click += (_, _) => run();
            return entry;
        }
        folder = Entry("Open Containing Folder", () => _ = OpenContainingFolder(item.FilePath!), item.FilePath != null);
        return new ContextMenu
        {
            Items =
            {
                Entry("Copy Image", () => _ = CopyImage(item)),
                Entry("Duplicate", () => AddSession(item.Duplicate())),
                new Separator(),
                folder,
                new Separator(),
                Entry("Close", () => _ = CloseSession(item)),
                Entry("Close Others", () => _ = CloseOthers(item), sessions.Count > 1)
            }
        };
    }

    /// <summary>Closes every other document, each asking about unsaved changes as Close does; a Cancel stops there.</summary>
    private async Task CloseOthers(EditorSession keep)
    {
        foreach (var other in sessions.Where(s => s != keep).ToList())
            if (!await CloseSession(other)) return;
        if (session != keep && sessions.Contains(keep)) SetSession(keep);
    }

    private async Task OpenContainingFolder(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder == null || !Directory.Exists(folder) || !await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
            ShowProblem("Couldn't open the folder " + (folder ?? path) + ".");
    }

    private IDisposable? closeCollection;

    private async Task<bool> CloseSession(EditorSession item)
    {
        if (!sessions.Contains(item)) return true;
        if (item == session) finishColor?.Invoke(true);
        canvas.CommitGradientForSave(item);
        if (item == session && finishFilterWorkspace is { } finish)
        {
            finish(false);
            item.CancelPreview();
        }
        if (ModelFor(item) is { } model)
        {
            if (model.Linked == item) { model.Linked = null; if (session == item) SetSession(model.Draft.Parent); }
            else if (!await ReviewSceneModelClose(model)) return false;
        }
        if (HarmonizeFor(item) is { } shadow)
        {
            if (shadow.Linked == item) { shadow.Linked = null; if (session == item) SetSession(shadow.Draft.Parent); }
            else if (!await CloseHarmonize(shadow)) return false;
        }
        if (CameraFor(item) is { } camera && !await ReviewCameraClose(camera)) return false;
        if (DepthFor(item) is { } depth)
        {
            if (depth.Linked == item) { depth.Linked = null; if (session == item) SetSession(depth.Draft.Parent); }
            else if (!await ReviewDepthClose(depth)) return false;
        }
        if (depthMaskClipboard is { } clipboard && clipboard.Owner == item) depthMaskClipboard = null;
        if (MockupFor(item) is { } draft)
        {
            if (draft.Linked == item)
            {
                draft.Linked = null;
                if (session == item) SetSession(draft.Draft.Parent);
            }
            else if (!await ReviewSmartMockupClose(draft)) return false;
        }
        item.CommitChannelControlEdit();
        if (!CommitWarp(item)) return false;
        // Contents must be resolved before the parent's save prompt, including nested tabs.
        foreach (var child in embeddedTabs.Where(pair => pair.Value.Parent == item).Select(pair => pair.Key).ToArray())
            if (!await CloseSession(child)) return false;
        // A save still writing finishes first, so its file is never cut short and the prompt knows whether it is needed.
        await WaitForSave(item);
        // Text still being typed is an open edit: commit it so it counts as a change and is in what gets saved.
        if (item.IsEditingText) item.FinishText();
        if (item.IsModified)
        {
            if (item != session) SetSession(item);
            var answer = await Dialogs.Prompts.SaveChanges(this, item.Title);
            if (answer == null) return false;
            if (answer == true)
            {
                if (!await Save(item, saveAs: false)) return false;
                if (item.IsModified) { ShowNote("Newer edits are still open. Save again to close."); return false; }
            }
        }
        if (item == session) RememberToolSettings();
        var index = sessions.IndexOf(item);
        sessions.Remove(item);
        if (documentAiReferences.Remove(item, out var references)) DisposeAiReferences(references);
        aiToolbarStates.Remove(item);
        foreach (var key in documentAiPrompts.Keys.Where(key => ReferenceEquals(key.Document, item)).ToArray())
            documentAiPrompts.Remove(key);
        fileVersions.Remove(item);
        foreach (var key in linkedObservations.Keys.Where(key => key.Parent == item).ToArray()) linkedObservations.Remove(key);
        embeddedTabs.Remove(item);
        recovery?.Forget(item);
        if (detachSessionHandlers.Remove(item, out var detach)) detach();
        if (item == session) SetSession(sessions.Count == 0 ? null : sessions[Math.Clamp(index, 0, sessions.Count - 1)]);
        else RebuildTabs();
        if (lastToolSource == item) lastToolSource = null;
        item.ReleaseClosedResources(sessions);
        GpuAcceleration.ReleaseCanvasCache();
        // Let the close call and the detached controls release their last references before
        // collecting native raster wrappers. Closing several tabs only schedules one collection.
        closeCollection?.Dispose();
        closeCollection = DispatcherTimer.RunOnce(
            static () => GC.Collect(2, GCCollectionMode.Forced, blocking: false),
            TimeSpan.FromMilliseconds(250), DispatcherPriority.Background);
        return true;
    }

    private bool closingConfirmed, finishingRecoveryClose;

    private void RememberWindow()
    {
        settings.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { settings.WindowWidth = Width; settings.WindowHeight = Height; }
        settings.JpegQuality = jpegQuality;
        RememberToolSettings();
    }

    /// <summary>
    /// Auto Select, the transform controls, the pixel grid, rulers, guides, the grid and the snapping switches keep
    /// whatever they were last set to, across tabs and across launches, the way Photoshop's tool options do.
    /// </summary>
    private void RememberToolSettings()
    {
        settings.ShowPixelGrid = canvas.ShowPixelGrid;
        settings.ShowTransformControls = canvas.ShowTransformControls;
        settings.AutoSelect = canvas.AutoSelect;
        settings.PickIndividualLayers = canvas.PickIndividualLayers;
        if (session != null)
        {
            settings.View = session.View; settings.Brush = session.PaintBrush; settings.EraserBrush = session.EraserBrush;
            settings.HealingBrushHardness = session.HealingBrushHardness;
            settings.SelectionSampleAllLayers = session.SampleAllLayers;
            settings.ToolBrushes = new(session.ToolBrushes);
            settings.RetouchSampleAllLayersByTool = new(session.RetouchSampleAllLayersByTool);
            settings.CloneAlignedByTool = new(session.CloneAlignedByTool);
            settings.FeatherByTool = new(session.FeatherByTool);
            RememberToolPalette();
        }
        settings.Save();
    }

    /// <summary>Whether the MCP server is running, so an AI agent can connect and drive the editor.</summary>
    public bool AiControl => aiControl != null;

    internal async Task<bool> StartImageExchange(string pipeName)
    {
        if (imageExchange != null) return true;
        var host = new Mcp.McpHost(this, pipeName, exchangeOnly: true);
        if (!await host.StartAsync()) { host.Dispose(); return false; }
        imageExchange = host; return true;
    }

    public async Task SetAiControl(bool on)
    {
        if (on == AiControl) return;
        settings.AllowAiControl = on;
        settings.Save();
        if (on)
        {
            var host = new Mcp.McpHost(this);
            host.ConnectionsChanged += UpdateAiText;
            if (await host.StartAsync()) aiControl = host;
            else ShowProblem("Another Composa window already allows AI control; agents reach that one.");
        }
        else
        {
            aiControl!.Dispose();
            aiControl = null;
        }
        UpdateAiText();
    }

    private void UpdateAiText()
    {
        var connected = aiControl?.Connections ?? 0;
        aiText.IsVisible = connected > 0;
        aiText.Text = connected == 1 ? Locale.T("AI connected") : Locale.Message($"{connected} AIs connected");
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (finishingRecoveryClose) { e.Cancel = true; return; }
        finishColor?.Invoke(true);
        if (session != null) canvas.CommitGradientForSave(session);
        if (finishFilterWorkspace is { } finish)
        {
            finish(false);
            session?.CancelPreview();
        }
        var applyUpdate = restartForUpdate;
        restartForUpdate = false;
        if (Content is Control { IsEnabled: false })
        {
            e.Cancel = true; automationCancellation?.Cancel();
            ShowProblem("Stop the running script before closing the editor."); return;
        }
        if (modelWorkspaces.Count > 0 && !closingConfirmed)
        {
            e.Cancel = true;
            if (reviewingModel) return;
            reviewingModel = true;
            try
            {
                foreach (var model in modelWorkspaces.Values.ToArray()) if (!await ReviewSceneModelClose(model)) return;
                restartForUpdate = applyUpdate;
                Close();
            }
            finally { reviewingModel = false; }
            return;
        }
        if (geometricHarmonize.Count > 0 && !closingConfirmed)
        {
            e.Cancel = true;
            if (reviewingHarmonize) return;
            reviewingHarmonize = true;
            try
            {
                foreach (var state in geometricHarmonize.Values.ToArray()) if (!await CloseHarmonize(state)) return;
                restartForUpdate = applyUpdate;
                Close();
            }
            finally { reviewingHarmonize = false; }
            return;
        }
        if (cameraWorkspaces.Count > 0 && !closingConfirmed)
        {
            e.Cancel = true;
            if (reviewingCameraClose) return;
            reviewingCameraClose = true;
            try
            {
                foreach (var camera in cameraWorkspaces.Values.ToArray())
                    if (!await ReviewCameraClose(camera)) return;
                restartForUpdate = applyUpdate;
                Close();
            }
            finally { reviewingCameraClose = false; }
            return;
        }
        if (depthWorkspaces.Count > 0 && !closingConfirmed)
        {
            e.Cancel = true;
            if (reviewingDepthClose) return;
            reviewingDepthClose = true;
            try
            {
                foreach (var depth in depthWorkspaces.Values.ToArray())
                    if (!await ReviewDepthClose(depth)) return;
                restartForUpdate = applyUpdate;
                Close();
            }
            finally { reviewingDepthClose = false; }
            return;
        }
        if (mockups.Count > 0 && !closingConfirmed)
        {
            e.Cancel = true;
            if (reviewingMockupClose) return;
            reviewingMockupClose = true;
            try
            {
                foreach (var draft in mockups.Values.ToArray())
                    if (!await ReviewSmartMockupClose(draft)) return;
                restartForUpdate = applyUpdate;
                Close();
            }
            finally { reviewingMockupClose = false; }
            return;
        }
        RememberWindow();
        foreach (var item in sessions)
        {
            item.CommitChannelControlEdit();
            if (!CommitWarp(item)) { e.Cancel = true; return; }
        }
        if (session?.IsEditingText == true) session.FinishText();
        if (closingConfirmed || (saving.Count == 0 && sessions.All(s => !s.IsModified)))
        {
            if (recovery?.ForgetAll() is { IsCompleted: false } cleanup)
            {
                e.Cancel = true;
                finishingRecoveryClose = true;
                try { await cleanup; }
                finally { finishingRecoveryClose = false; }
                restartForUpdate = applyUpdate;
                Close();
                return;
            }
            if (applyUpdate && preparedUpdate != null)
            {
                try { deltaUpdates!.RestartForInstall(preparedUpdate, allowRetry: true); }
                catch (Exception error) { e.Cancel = true; await Dialogs.Prompts.Alert(this, "Update", error.Message); }
            }
            return;
        }
        e.Cancel = true;
        // Saves still writing finish before the window goes, so no file is cut short.
        while (saving.Count > 0) await WaitForSave(saving.Keys.First());
        while (sessions.FirstOrDefault(s => s.IsModified) is { } item)
            if (!await CloseSession(item)) return;
        closingConfirmed = true;
        restartForUpdate = applyUpdate;
        Close();
    }

    // ---- Chrome -------------------------------------------------------------------------------------------------

    internal const double ScrollArrowWidth = 24;

    private static Grid ScrollStrip(ScrollViewer scroll, string left, string right, string namePrefix, bool pages = false)
    {
        var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(6, 0) };
        Button Arrow(int direction, Icons.Icon icon, string tooltip, string name)
        {
            var button = Ui.IconButton(icon, tooltip, () =>
            {
                var width = Math.Max(1, scroll.Viewport.Width);
                var next = scroll.Offset.X + direction * Math.Max(32, width * .75);
                if (pages)
                    next = direction > 0 ? (Math.Floor((scroll.Offset.X + .5) / width) + 1) * width
                        : (Math.Ceiling((scroll.Offset.X - .5) / width) - 1) * width;
                var end = Math.Max(0, scroll.Extent.Width - width);
                scroll.Offset = new Vector(Math.Clamp(next, 0, end), 0);
            }, 14);
            button.Name = name;
            button.Classes.Add("flat");
            button.Width = ScrollArrowWidth;
            button.MinWidth = 0;
            button.Padding = new Thickness(0);
            button.IsVisible = false;
            return button;
        }
        var before = Arrow(-1, Icons.ChevronLeft, left, namePrefix + "Left");
        var after = Arrow(1, Icons.ChevronRight, right, namePrefix + "Right");
        strip.Children.Add(before);
        AddAt(strip, scroll, 1);
        AddAt(strip, after, 2);
        scroll.ScrollChanged += (_, _) =>
        {
            var overflow = scroll.Extent.Width > strip.Bounds.Width + .5;
            before.IsVisible = after.IsVisible = overflow;
            before.IsEnabled = scroll.Offset.X > .5;
            after.IsEnabled = scroll.Offset.X + scroll.Viewport.Width < scroll.Extent.Width - .5;
        };
        return strip;
    }

    private Control BuildTabBar()
    {
        var newButton = Ui.IconButton(Icons.Plus, "New canvas (Ctrl+N)", () => _ = NewCanvas());
        var scroll = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        documentTabScroll = scroll;
        zoomText.Name = "DocumentZoom";
        zoomText.Margin = new Thickness(6, 0);
        zoomText.Width = 48;
        zoomText.TextAlignment = Avalonia.Media.TextAlignment.Right;
        var zoomControls = Ui.Row(2, LayoutViewButtons(), zoomText,
            Ui.TextButton("Fit", () => canvas.Fit()), Ui.TextButton("100%", () => canvas.ZoomTo(1)),
            Ui.IconButton(Icons.ZoomOut, "Zoom out (Ctrl+-)", canvas.ZoomOut), Ui.IconButton(Icons.ZoomIn, "Zoom in (Ctrl++)", canvas.ZoomIn));
        foreach (var button in zoomControls.Children.OfType<Button>()) { button.MinWidth = 0; button.Classes.Add("flat"); }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Background = Palette.Window, Margin = new Thickness(6, 2) };
        // The tab strip must not resize the viewport when UI font metrics change.
        grid.MinHeight = 28;
        foreach (var action in zoomControls.Children.OfType<Button>().Where(b => b.Content is string))
        {
            action.Padding = new Thickness(6, 0);
            action.MinHeight = 0;
            action.Height = 28;
            action.VerticalContentAlignment = VerticalAlignment.Center;
        }
        documentTabBar = grid;
        grid.Children.Add(newButton);
        var strip = ScrollStrip(scroll, "Scroll document tabs left", "Scroll document tabs right", "DocumentTabs");
        AddAt(grid, strip, 1);
        AddAt(grid, zoomControls, 2);
        grid.Name = "DocumentTabBar";
        DragDrop.SetAllowDrop(grid, true);
        grid.AddHandler(DragDrop.DropEvent, OnTabDrop, handledEventsToo: true);
        return grid;
    }

    private static readonly (Tool Tool, Icons.Icon Icon, string Tip)[] ToolList =
    [
        (Tool.Move, Icons.Move, "Move / Transform (V)"), (Tool.Marquee, Icons.Marquee, "Marquee (M)"),
        (Tool.Lasso, Icons.Lasso, "Lasso (L)"), (Tool.Wand, Icons.Wand, "Magic Wand (W)"),
        (Tool.PromptRegion, Icons.PromptRegion, "AI region"), (Tool.Crop, Icons.Crop, "Crop (C)"), (Tool.Artboard, Icons.Artboard, "Artboard (C)"), (Tool.Brush, Icons.Brush, "Brush (B)"), (Tool.Eraser, Icons.Eraser, "Eraser (E)"),
        (Tool.RemoveObject, Icons.RemoveObject, "Remove Object · paint an area to remove with AI"),
        (Tool.CloneStamp, Icons.Stamp, "Clone Stamp (S) · Alt-click sets the source"),
        (Tool.Smear, Icons.Drop, "Smear (R)"), (Tool.Gradient, Icons.Gradient, "Gradient (G)"), (Tool.Shape, Icons.Shape, "Shape (U)"),
        (Tool.Text, Icons.Text, "Type (T) · click for point text, drag a paragraph box, click text to edit it"), (Tool.Eyedropper, Icons.Eyedropper, "Eyedropper (I)"),
        (Tool.Pen, Icons.Pen, "Pen (P) · drag points on the selected vector layer · double-click a segment to add a point · click away from the contour to draw · Enter finishes"),
        (Tool.Hand, Icons.Hand, "Hand (H) · hold Space with any tool"), (Tool.Zoom, Icons.Zoom, "Zoom (Z)")
    ];
    private static readonly (Tool Tool, Icons.Icon Icon, string Tip)[] StandardTools =
        ToolList.Where(t => t.Tool is not (Tool.RemoveObject or Tool.PromptRegion)).ToArray();

    private bool workspaceShowsArtboard;
    private Tool WorkspaceTool => session?.ActiveArtboard != null ? Tool.Artboard : Tool.Crop;
    private bool CanShowTool(Tool tool) => tool is not (Tool.Crop or Tool.Artboard) || tool == WorkspaceTool;

    private void RefreshWorkspaceToolSlot()
    {
        var showsArtboard = WorkspaceTool == Tool.Artboard;
        if (workspaceShowsArtboard != showsArtboard && ToolOverflow.IsOpen) ToolOverflow.Hide();
        workspaceShowsArtboard = showsArtboard;
        if (moreTools.Parent is StackPanel { Orientation: Orientation.Horizontal } rail && canvas.Bounds.Width > 0)
            FitBottomTools(rail);
        else
        {
            toolButtons[Tool.Artboard].IsVisible = workspaceShowsArtboard;
            toolButtons[Tool.Crop].IsVisible = !workspaceShowsArtboard;
        }
    }

    /// <summary>
    /// The tools a rail button holds, which it offers beside itself when held down, as Photoshop groups its tools. Empty for a
    /// tool on its own. The keys are looked up when the group opens, so a rebound key shows as it is now.
    /// </summary>
    private Tool? selectionTool;
    private bool stampUsesPatch;
    private Tool stampGroupTool;
    private static Tool SavedStampTool(ToolPaletteSettings? palette) => palette?.Choices?.GetValueOrDefault(nameof(Tool.CloneStamp)) switch
    {
        "Healing Brush" => Tool.HealingBrush,
        "Spot Healing Brush" => Tool.SpotHealing,
        _ => Tool.CloneStamp
    };
    private Tool StampPaintingTool => stampUsesPatch ? Tool.Patch : Tool.CloneStamp;
    private bool gradientShowsBucket;
    private Tool typeTool = Tool.Text;
    private static readonly Icons.Icon PathTypeIcon = new("M6 4h12 M12 4v10 M3 21Q12 12 21 21");
    private static readonly Icons.Icon VerticalTypeIcon = new("M3 4h10 M8 4v15 M18 5v14 m-3-3 3 3 3-3");
    private IReadOnlyList<ToolChoice> ToolGroup(Tool tool)
    {
        ToolChoice Choice(string name, Icons.Icon icon, string key, Func<EditorSession, bool> isCurrent, Action<EditorSession> apply, Tool? member = null) => new(
            name, icon, () => toolKeys.FirstOrDefault(k => k.Id == key)?.Gesture,
            () => (session ?? lastToolSource) is { } current ? isCurrent(current) : settings.ToolPalette?.Choices?.GetValueOrDefault(tool.ToString()) == name,
            () =>
            {
                if (session == null) return;
                apply(session);
                SelectTool(member ?? tool);
                canvas.Focus();
            });
        ToolChoice[] Kinds<T>(string key, Func<EditorSession, T> get, Action<EditorSession, T> set, params (T Kind, string Name, Icons.Icon Icon)[] kinds) where T : struct, Enum =>
            kinds.Select(k => Choice(k.Name, k.Icon, key, s => get(s).Equals(k.Kind), s => set(s, k.Kind))).ToArray();
        return tool switch
        {
            Tool.Marquee => Kinds(MarqueeKey, s => s.MarqueeKind, (s, v) => s.MarqueeKind = v,
                (MarqueeKind.Rectangle, "Rectangle Marquee", Icons.Marquee), (MarqueeKind.Ellipse, "Ellipse Marquee", Icons.MarqueeEllipse)),
            Tool.Lasso => Kinds(LassoKey, s => s.LassoKind, (s, v) => s.LassoKind = v,
                (LassoKind.Freehand, "Freehand Lasso", Icons.Lasso), (LassoKind.Polygonal, "Polygonal Lasso", Icons.PolygonLasso)),
            Tool.Wand =>
            [
                Choice("Magic Wand", Icons.Wand, MagicKey, s => selectionTool == Tool.Wand && s.WandMode == WandMode.Wand, s => s.WandMode = WandMode.Wand, Tool.Wand),
                Choice("Object Selection", Icons.ObjectSelect, MagicKey, s => selectionTool == Tool.Wand && s.WandMode == WandMode.Object, s => s.WandMode = WandMode.Object, Tool.Wand),
                Choice("Selection Brush", Icons.SelectionBrush, "Selection Brush", s => selectionTool == Tool.SelectionBrush, _ => { }, Tool.SelectionBrush)
            ],
            Tool.CloneStamp =>
            [
                new ToolChoice("Clone Stamp", stampUsesPatch ? Icons.Patch : Icons.Stamp, () => toolKeys.FirstOrDefault(k => k.Id == "Clone Stamp")?.Gesture,
                    () => stampGroupTool == Tool.CloneStamp, () => { SelectTool(StampPaintingTool); canvas.Focus(); }),
                Choice("Healing Brush", Icons.HealingBrush, "Clone Stamp", _ => stampGroupTool == Tool.HealingBrush, _ => { }, Tool.HealingBrush),
                Choice("Spot Healing Brush", Icons.Heal, "Spot Healing Brush", _ => stampGroupTool == Tool.SpotHealing, _ => { }, Tool.SpotHealing)
            ],
            Tool.Gradient =>
            [
                new ToolChoice("Gradient", Icons.Gradient, () => toolKeys.FirstOrDefault(k => k.Id == "Gradient tool")?.Gesture,
                    () => !gradientShowsBucket, () => { SelectTool(Tool.Gradient); canvas.Focus(); }),
                new ToolChoice("Paint Bucket", Icons.Bucket, () => toolKeys.FirstOrDefault(k => k.Id == "Gradient tool")?.Gesture,
                    () => gradientShowsBucket, () => { SelectTool(Tool.Bucket); canvas.Focus(); })
            ],
            Tool.Text =>
            [
                Choice("Type", Icons.Text, "Type tool", _ => typeTool == Tool.Text, _ => { }, Tool.Text),
                Choice("Text on Path", PathTypeIcon, "", _ => typeTool == Tool.TextOnPath, _ => { }, Tool.TextOnPath),
                Choice("Vertical Type", VerticalTypeIcon, "", _ => typeTool == Tool.VerticalText, _ => { }, Tool.VerticalText)
            ],
            Tool.Smear => Kinds(SmearKey, s => s.SmearMode, (s, v) => s.SmearMode = v,
                (SmearMode.Liquify, "Liquify", Icons.Liquify), (SmearMode.Blur, "Blur", Icons.Drop), (SmearMode.Smudge, "Smudge", Icons.Smudge),
                (SmearMode.Dodge, "Dodge", Icons.Dodge), (SmearMode.Burn, "Burn", Icons.Burn)),
            Tool.Shape => Kinds(ShapeKey, s => s.ShapeKind == ShapeKind.RoundedRectangle ? ShapeKind.Rectangle : s.ShapeKind, (s, v) => s.ShapeKind = v,
                (ShapeKind.Rectangle, ShapeStyle.DisplayName(ShapeKind.Rectangle), Icons.Rectangle),
                (ShapeKind.Polygon, "Polygon", Icons.Packed("polygon")),
                (ShapeKind.Star, "Star", Icons.Packed("star")),
                (ShapeKind.Ellipse, ShapeStyle.DisplayName(ShapeKind.Ellipse), Icons.Ellipse), (ShapeKind.Line, ShapeStyle.DisplayName(ShapeKind.Line), Icons.Line)),
            _ => []
        };
    }

    private Control BuildToolRail()
    {
        var rail = new StackPanel { Spacing = 2, Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (tool, icon, tip) in ToolList)
        {
            var button = new ToolButton(icon, tip, ToolGroup(tool));
            if (tool is Tool.Artboard or Tool.Crop)
            {
                button.Name = "Tool" + tool;
                button.IsVisible = CanShowTool(tool);
                Avalonia.Automation.AutomationProperties.SetName(button, Locale.T(tool.ToString()));
            }
            button.Click += (_, _) => { if (button.Current is { } current) current.Choose(); else SelectTool(tool); };
            toolButtons[tool] = button;
            button.Refresh();
            rail.Children.Add(button);
        }

        moreTools = Ui.IconButton(Icons.MoreActions, "More tools", OpenToolOverflow, 17);
        moreTools.Name = "MoreTools";
        moreTools.MinWidth = moreTools.MinHeight = 0;
        moreTools.Height = 32;
        moreTools.Padding = default;
        moreTools.IsVisible = false;
        rail.Children.Add(moreTools);

        foregroundSwatch.Cursor = backgroundSwatch.Cursor = new Cursor(StandardCursorType.Hand);
        Locale.Tip(foregroundSwatch, Locale.T("Foreground color"));
        Locale.Tip(backgroundSwatch, Locale.T("Background color"));
        foregroundSwatch.PointerPressed += (_, e) => { if (e.GetCurrentPoint(foregroundSwatch).Properties.IsLeftButtonPressed) _ = PickColor(true); };
        backgroundSwatch.PointerPressed += (_, e) => { if (e.GetCurrentPoint(backgroundSwatch).Properties.IsLeftButtonPressed) _ = PickColor(false); };
        backgroundSwatch.Margin = new Thickness(14, 14, 0, 0);
        foregroundSwatch.HorizontalAlignment = backgroundSwatch.HorizontalAlignment = HorizontalAlignment.Left;
        foregroundSwatch.VerticalAlignment = backgroundSwatch.VerticalAlignment = VerticalAlignment.Top;
        var swatches = new Panel { Width = 42, Height = 42, Margin = new Thickness(0, 8, 0, 0), Children = { backgroundSwatch, foregroundSwatch } };
        var colors = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        colors.Children.Add(swatches);
        var swap = Ui.IconButton(Icons.Swap, "Swap colors (X) · D resets to black and white", () => { session?.SwapColors(); UpdateColors(); }, 14);
        swap.HorizontalAlignment = HorizontalAlignment.Center;
        colors.Children.Add(swap);

        colors.Children.Add(BuildAiTools());
        rail.Children.Add(colors);
        var tools = new ScrollViewer
        {
            Content = rail, Width = 56, Background = Palette.Panel, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        canvas.SizeChanged += (_, _) => { FitBottomTools(rail); ArrangeAiTools(); };
        ScalingChanged += (_, _) => FitBottomTools(rail);
        // Side rails keep their original vertical scrolling in very short windows.
        tools.SizeChanged += (_, e) =>
        {
            if (rail.Orientation == Orientation.Horizontal) return;
            var height = Math.Clamp((e.NewSize.Height - 92) / ToolList.Length - rail.Spacing, 22, 33);
            foreach (var button in rail.Children.OfType<ToolButton>()) button.Height = height;
        };
        return tools;
    }

    private Panel BuildWelcome()
    {
        var content = Ui.Column(12);
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center;
        content.Width = 390;
        content.Children.Add(Ui.Label("Composa", size: 30, weight: FontWeight.SemiBold));
        content.Children.Add(Ui.Row(8, Ui.TextButton("Open…", () => _ = Open(), accent: true),
            Ui.TextButton("New Canvas…", () => _ = NewCanvas())));
        var recent = new StackPanel { Spacing = 2, Margin = new Thickness(0, 12, 0, 0) };
        void RefreshRecent()
        {
            foreach (var image in recent.GetVisualDescendants().OfType<Image>())
                if (image.Source is IDisposable bitmap) { image.Source = null; bitmap.Dispose(); }
            recent.Children.Clear();
            if (availableRecentPaths.Length == 0) { recent.Children.Add(Ui.Label(Locale.T("Drop an image or project here"), Palette.Secondary)); return; }
            recent.Children.Add(Ui.Label(Locale.T("Recent files"), Palette.Secondary, 12, FontWeight.SemiBold));
            foreach (var path in availableRecentPaths.Take(5))
            {
                var tile = new Border { Width = 42, Height = 36, Child = Icons.Create(Icons.Layers, 18, Palette.Secondary),
                    CornerRadius = new CornerRadius(4), Background = Palette.PanelRaised };
                var name = Ui.Label(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)), weight: FontWeight.SemiBold);
                var folder = Ui.Label(Path.GetDirectoryName(path) ?? "", Palette.Secondary, 11);
                name.TextTrimming = folder.TextTrimming = TextTrimming.CharacterEllipsis;
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,12,*") };
                row.Children.Add(tile); AddAt(row, Ui.Column(2, name, folder), 2);
                var open = new Button { Classes = { "flat" }, Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Stretch };
                ToolTip.SetTip(open, path); open.Click += (_, _) => _ = OpenPaths([path]);
                recent.Children.Add(open);
                if (Settings.Persist) _ = LoadPreview(tile, path);
            }
        }
        async Task LoadPreview(Border tile, string path)
        {
            var preview = await Task.Run(() => RecentPreviews.Load(path));
            if (preview == null) return;
            if (TopLevel.GetTopLevel(tile) == this && tile.IsEffectivelyVisible)
                tile.Child = new Image { Source = preview, Stretch = Stretch.Uniform };
            else preview.Dispose();
        }
        content.Children.Add(recent);
        var panel = new Panel { Children = { content } };
        void ShowRecent()
        {
            RefreshRecent();
            _ = RefreshRecentPaths();
        }
        RecentPathsChanged += () => { if (panel.IsEffectivelyVisible) RefreshRecent(); };
        panel.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && panel.IsVisible) ShowRecent(); };
        panel.AttachedToVisualTree += (_, _) => { if (panel.IsVisible) ShowRecent(); };
        return panel;
    }

    private void UpdateColors()
    {
        if (session == null) return;
        foregroundSwatch.Background = new SolidColorBrush(session.Foreground.ToDisplay(session.Document.Profile, DisplayProfile));
        backgroundSwatch.Background = new SolidColorBrush(session.Background.ToDisplay(session.Document.Profile, DisplayProfile));
        syncBrushColor?.Invoke();
        syncGradientColors?.Invoke();
        syncShapeColors?.Invoke();
    }

    /// <summary>Opens a text layer for typing on the canvas.</summary>
    private void BeginTextEdit(Layer layer)
    {
        if (session == null || layer.Text is not { } text) return;
        var tool = text.Path != null ? Tool.TextOnPath : text.IsVertical ? Tool.VerticalText : Tool.Text;
        if (session.Tool != tool) SelectTool(tool);
        canvas.EditText(layer);
        RebuildOptions();
        UpdateStatus();
    }

    public void SelectTool(Tool tool)
    {
        finishColor?.Invoke(true);
        if (session == null) return;
        session.Tool = tool;
        problem = note = null;
        ShowTool(session.Tool);
        canvas.ToolChanged();
        if (tool == Tool.Artboard)
        {
            if (session.ActiveArtboard is { IsPasteboard: false } board && !session.CanMakeArtboardFromSelection)
                session.FocusArtboard(board.Id);
            propertiesView.Offset = default;
        }
        RebuildOptions(updateLayout: false);
        UpdateStatus();
        // Settle the viewport before the next pointer event maps its coordinates.
        UpdateLayout();
    }

    /// <summary>Marks the tool's button and shows each group's current tool on its button.</summary>
    private void ShowTool(Tool tool)
    {
        if (session == null) return;
        if (RailTool(tool) == Tool.Wand) selectionTool = tool == Tool.SelectionBrush ? tool : Tool.Wand;
        if (tool is Tool.CloneStamp or Tool.Patch) stampUsesPatch = tool == Tool.Patch;
        if (RailTool(tool) == Tool.CloneStamp) stampGroupTool = tool == Tool.Patch ? Tool.CloneStamp : tool;
        if (tool is Tool.Gradient or Tool.Bucket) gradientShowsBucket = tool == Tool.Bucket;
        if (RailTool(tool) == Tool.Text) typeTool = tool;
        foreach (var (key, button) in toolButtons)
        {
            button.IsChecked = key == RailTool(tool);
            button.Refresh();
        }
        RefreshWorkspaceToolSlot();
        RememberToolPalette();
        settings.SaveInBackground();
    }

    private void RememberToolPalette()
    {
        if ((session ?? lastToolSource) is not { } s) return;
        settings.ToolPalette = new()
        {
            Active = s.Tool, Marquee = s.MarqueeKind, Lasso = s.LassoKind, Wand = s.WandMode,
            Smear = s.SmearMode, Shape = s.ShapeKind, Eraser = s.EraserMode,
            SelectionTool = selectionTool, Patch = stampUsesPatch, Bucket = gradientShowsBucket,
            Choices = toolButtons.Where(pair => pair.Value.Current != null)
                .ToDictionary(pair => pair.Key.ToString(), pair => pair.Value.Current!.Name)
        };
    }

    internal void RefreshLanguage()
    {
        RebuildOptions();
        UpdateTabTitles();
        UpdateStatus();
        RefreshToolTips();
    }

    private void UpdateStatus()
    {
        var warning = problem ?? aiWarning ?? recovery?.Warning ?? TextFrameWarning();
        warningText.Text = Locale.Message(warning ?? "");
        canvasWarning.IsVisible = !string.IsNullOrEmpty(warningText.Text);
        hintText.Text = Locale.Message((saving.Count > 0
            ? "Saving " + string.Join(", ", saving.Values.Select(w => Path.GetFileName(w.Path))) + "…" : Dialogs.SettingsTransfer.IsBusy ? Dialogs.SettingsTransfer.Status : note) ?? "");
        commandNotice.IsVisible = !canvasWarning.IsVisible && !string.IsNullOrEmpty(hintText.Text);
        UpdateZoomStatus();
    }

    private double? shownZoom;

    private void UpdateZoomStatus()
    {
        double? zoom = session == null ? null : canvas.Zoom;
        if (zoom == shownZoom) return;
        shownZoom = zoom;
        zoomText.Text = zoom is not { } value ? "" : value >= 0.1 ? $"{value * 100:0.#}%" : $"{value * 100:0.##}%";
    }

    private static string Hint(EditorSession s) => s.WarpEdit != null ? "Drag Warp nodes · Shift locks direction · Arrows nudge selected node · Ctrl+Z undoes a point · Enter applies · Esc cancels"
        : s.IsEditingAlphaChannel || s.IsEditingComponent
        ? (s.IsEditingAlphaChannel ? "Alpha channel · " : "RGB component · ") + (s.Tool == Tool.Move ? "Drag channel contents · Handles transform · A selection limits the edit · Alt-drag duplicates" : "White adds · Black removes · Gray sets partial intensity · Other channels stay unchanged")
        : s.Tool is Tool.Move or Tool.Artboard ? ToolHint(s) : ToolHint(s) + " · Ctrl-drag moves the layer";

    private static string ToolHint(EditorSession s) => s.Tool switch
    {
        Tool.Move when s.ActiveLayer is { } item && s.AutoLayoutParent(item) != null =>
            "Drag the selected layout item to reorder it · Ctrl-click picks a layer",
        Tool.Move when s.ActiveLayer?.AutoLayout != null =>
            "Drag to move the whole layout group · Ctrl-click picks an item · Drag the gap label to adjust spacing",
        Tool.Move => "Drag to move · Handles resize (Shift free, Alt from center) · Outside a corner rotates · Ctrl-drag a handle distorts · Ctrl-click picks a layer · 1–0 opacity",
        Tool.Marquee => "Drag to select · Shift add · Alt subtract · Shift+Alt intersect · Drag inside to move · Delete clears · Ctrl+D deselect",
        Tool.Lasso => s.LassoKind == LassoKind.Freehand ? "Drag to select · Shift add · Alt subtract · Drag inside to move" : "Click corners · Click the start, double-click or Enter to close · Backspace removes a corner · Escape cancels",
        Tool.Wand => s.WandMode == WandMode.Object ? "Click an object or drag a rectangle · Tab for Wand · Shift add · Alt subtract" : "Click to select similar colors · Tab for Object · Shift add · Alt subtract",
        Tool.SelectionBrush => "Paint the selection mask · Shift adds · Alt subtracts · [ ] changes size · Ctrl+D deselects",
        Tool.RemoveObject => "Paint over the object · release to remove with AI · [ ] changes size",
        Tool.Bucket => "Click to fill connected pixels with the foreground color",
        Tool.Artboard when s.ActiveArtboard == null => "Choose a preset or drag to draw · Drag the title to move the canvas",
        Tool.Artboard => "Drag outside an artboard to draw · Drag inside to move · Alt-drag to duplicate",
        Tool.Crop => "Drag to crop · Shift keeps proportions · Alt symmetric · Enter applies · Escape cancels",
        Tool.Brush or Tool.Eraser => (s.EraserMode ? "Drag to erase" : "Drag to paint · Alt-click picks a color") + " · Shift-click draws a line · [ ] size · { } hardness · 1–0 opacity",
        Tool.SpotHealing => "Drag over blemishes to heal · [ ] size",
        Tool.CloneStamp => "Alt-click sets the source · Drag to clone · [ ] size · 1–0 opacity",
        Tool.HealingBrush => "Alt-click sets the texture source · Drag to heal · [ ] size",
        Tool.Patch => "Select an area, then drag it to the donor · Escape cancels",
        Tool.Smear => "Drag to " + (s.SmearMode == SmearMode.Liquify ? "push pixels" : s.SmearMode.ToString().ToLowerInvariant()) + " · [ ] size · 1–0 strength",
        Tool.Gradient when s.IsEditingMask || s.IsEditingComponent =>
            "Drag to draw from foreground to " + (s.GradientToTransparent ? "transparent" : "background") + " · Drag an end to adjust · Shift snaps to 90° · Enter applies · Escape cancels",
        Tool.Gradient => "Drag to draw a gradient · Drag an end to adjust · Shift snaps to 90°",
        Tool.Shape => s.ShapeKind == ShapeKind.Line ? "Drag to draw a line on a new layer · Shift snaps to 90° · Tab for the next shape" : "Click for dimensions · Drag to draw a shape on a new layer · Shift square · Alt from center · Tab for the next shape",
        Tool.Text => s.IsEditingText ? "Type · Drag the box's handles to resize it · Alt+arrows tracking and leading · Ctrl+Enter finishes · Escape cancels" : "Click for point text · Drag a box for paragraph text · Click text to edit it",
        Tool.TextOnPath => s.IsEditingText ? "Drag the start handle · Enter finishes · Escape cancels" : "Click a vector contour where the text should begin",
        Tool.VerticalText => "Click for vertical type · Drag a box for vertical columns",
        Tool.Eyedropper => "Click to pick the foreground color · Alt-click for the background",
        Tool.Hand => "Drag to pan · Ctrl+wheel zooms",
        _ => "Click to zoom in · Alt-click to zoom out · Drag right or left to zoom smoothly"
    };

    private bool reportingFailure;

    /// <summary>Tells the user about an unexpected error, once at a time, after putting the editor back into a sane state.</summary>
    public void ReportFailure(Exception error)
    {
        try { canvas.CancelInteraction(); }
        catch (Exception secondary) { Console.Error.WriteLine(secondary); }
        if (reportingFailure) return;
        reportingFailure = true;
        _ = Show();

        async Task Show()
        {
            try
            {
                await Dialogs.Prompts.Alert(this, "Something went wrong",
                    $"{error.GetType().Name}: {error.Message}\n\nThe last action may not have completed. Your document is still open; saving a copy now (File > Save As) is a good idea.");
            }
            finally { reportingFailure = false; }
        }
    }

    public void ShowProblem(string message)
    {
        problem = message;
        UpdateStatus();
    }

    private void ShowNote(string message)
    {
        note = message;
        UpdateStatus();
    }
}
