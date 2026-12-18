using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Dialogs;
using Composa.App.Controls;
using Composa.Model;
using Composa.Editing;
using Composa.IO;
using Composa.Rendering;
using Composa.Selections;
using SelectionMode = Composa.Selections.SelectionMode;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    internal AiTaskService AiTasks => aiTasks;
    internal bool AiFloatingVisible => aiFloatingHost.IsVisible;
    internal int AiReferenceCount => aiReferences.Count;
    internal Border AiFloatingPanel => aiFloatingHost;
    internal Task RunAiForTests(AiTaskKind task, string? prompt = null) => RunAi(task, prompt ?? "", useInlinePrompt: prompt != null);
    private SKBitmap? floatingBoundsMask;
    private SKRectI floatingBounds;
    private Point? aiFloatingPinnedPosition;
    private Point? aiFloatingDragStart;
    private Point aiFloatingDragPosition;
    private readonly Dictionary<AiTaskKind, ImageModelChoice> modelDrafts = [];
    private readonly HashSet<AiTaskKind> automaticModelDrafts = [];
    private Button aiEnhance = null!, aiAdvanced = null!;
    private ToggleButton aiPixelAlignment = null!;
    private ImageGenerationRoute PanelRoute(AiTaskKind task) =>
        modelDrafts.GetValueOrDefault(ImageOperationModels.ModelTask(task))?.Route ?? settings.ImageRouteFor(task);
    private DirectImageGenerator? DirectImageFor(AiTaskKind task)
    {
        if (modelDrafts.TryGetValue(ImageOperationModels.ModelTask(task), out var selected))
            return selected.Direct;
        return DirectImageGenerator.IsDirect(settings.ImageRouteFor(task)) ? DirectImageGenerator.For(settings, ImageOperationModels.ModelTask(task)) : null;
    }
    private EngineProfile? PanelEngine(AiTaskKind task) =>
        modelDrafts.GetValueOrDefault(ImageOperationModels.ModelTask(task))?.Engine ?? DirectImageFor(task)?.PromptProfile() ?? aiTasks.EngineFor(task);
    private ImageModelChoice? PanelChoice(AiTaskKind task)
    {
        task = ImageOperationModels.ModelTask(task);
        if (modelDrafts.TryGetValue(task, out var chosen)) return chosen;
        if (PanelRoute(task) == ImageGenerationRoute.BuiltIn) return ImageOperationModels.LocalSelection(settings);
        if (DirectImageFor(task) is { } direct) return ImageOperationModels.DirectChoice(direct,
            ImageOperationModels.ApiCatalog(settings).GetValueOrDefault(direct.Model) ?? "", settings.ImageApiDisplayName);
        return ImageOperationModels.ComfyDefault(aiTasks.Engines, task, aiTasks.EngineFor(task),
            settings.ComfyModelsFor(settings.ComfyServerUrl), settings.Workflows,
            aiTasks.ConnectionState == ComfyConnectionState.Connected &&
                aiTasks.ConnectedServerUrl == settings.ComfyServerUrl ? aiTasks.ServerCapabilities : null);
    }
    private bool? PanelUsesAssignedWorkflow(AiTaskKind task) =>
        modelDrafts.GetValueOrDefault(ImageOperationModels.ModelTask(task))?.AssignedWorkflow;
    private AiOperationSettings AiOptions(AiTaskKind task, EngineProfile? engine = null)
    {
        engine ??= PanelEngine(task);
        return settings.OperationFor(engine?.Id, task, engine?.PaidApi == true);
    }
    private Button aiTaskMenuButton = null!;
    private ComfyConnectionState? shownConnection;
    private ComfyServerCapabilities? modelListCapabilities;
    private RemoteCodexImage.Catalog? modelListRemote;
    private AiOperationState? shownProgress;
    private readonly StackPanel aiActionHost = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly StackPanel aiVariantStrip = new() { Orientation = Orientation.Horizontal, Spacing = 4, IsVisible = false };
    private readonly ContentControl aiFloatingVariants = new() { IsVisible = false };
    private readonly StackPanel aiProgressHost = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas aiFloatingLayer = new();
    private readonly Border aiFloatingHost = new()
    {
        IsVisible = false, Width = 520, Padding = new Thickness(AiGenerationControls.EditorSpacing), CornerRadius = new CornerRadius(14),
        Background = Palette.Panel, BorderBrush = Palette.Edge,
        BoxShadow = BoxShadows.Parse("0 3 12 0 #44000000"),
        BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
    };
    private readonly AiPromptField aiFloatingPrompt = AiGenerationControls.PromptField("Describe the edit…", inlinePanel: true);
    private readonly StackPanel aiReferenceHost = new() { Spacing = 5 };
    private readonly Dictionary<EditorSession, List<AiReferenceItem>> documentAiReferences = [];
    private List<AiReferenceItem>? ReferencesFor(EditorSession? owner) =>
        owner == null ? null : documentAiReferences.GetValueOrDefault(owner);
    private IReadOnlyList<AiReferenceItem> aiReferences => ReferencesFor(session) is { } list ? list : [];
    private AiReferenceEditor? aiDialogReferences;
    private EditorSession? aiDialogReferenceDocument;
    private List<AiReferenceItem>? aiDialogReferenceItems;
    private Control? lastAiEditor;

    private Control? AiEditorContaining(Visual? source)
    {
        if (!settings.CanvasOnly && source != null)
        {
            var docked = DockEditorVisible;
            var visible = docked ? dockAiEditor : aiComposer.IsVisible ? aiComposer : aiFloatingHost.IsVisible ? aiFloatingHost : null;
            if (visible != null && source.GetSelfAndVisualAncestors().Any(control => control == visible || docked && control == dockOperation))
                return visible;
        }
        return null;
    }

    private void TrackAiEditorInput(Visual? source)
    {
        lastAiEditor = AiEditorContaining(source);
        aiFloatingPrompt.EditorActive = lastAiEditor != null;
    }

    private bool AiEditorOwnsPaste(IInputElement? focused) =>
        (focused is not TextBox || focused == aiFloatingPrompt)
        && lastAiEditor != null && AiEditorContaining(lastAiEditor) != null;
    private bool refreshingAiEngine;
    private AiInlineRun? aiInlineRun;
    private Button aiConnectModels = null!;
    private readonly Dictionary<AiTaskKind, ImageModelChoice[]> panelModelChoices = [];
    private Grid? aiFloatingHeader;
    private Button? aiFloatingCollapse, aiHeaderReference;
    private AiTaskKind aiDialogReferenceTask;
    private Button? aiFloatingGenerate, aiFloatingMore;
    private ComboBox? aiEngineCombo;
    private StackPanel? aiFloatingActions;
    private readonly TextBlock aiApiCost = Ui.Label("", Palette.Secondary, 11);
    private StackPanel aiPriceBadge = null!;

    private sealed class AiReferenceItem(SKBitmap pixels, Bitmap preview, string name) : IDisposable
    {
        public Guid Key { get; } = Guid.NewGuid();
        public SKBitmap Pixels { get; } = pixels;
        public Bitmap Preview { get; private set; } = preview;
        public string Name { get; } = name;
        public void UpdateDisplay(Composa.ColorManagement.RgbProfile profile)
        { var next = Ui.ToAvaloniaBitmap(Pixels, 512, profile); var old = Preview; Preview = next; old.Dispose(); }
        public void Dispose() { Pixels.Dispose(); Preview.Dispose(); }
    }

    private Control BuildAiContextBar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        aiTaskMenuButton = BuildAiTaskMenu();
        aiActionHost.Children.Add(aiTaskMenuButton);
        aiActionHost.Children.Add(aiVariantStrip);
        row.Children.Add(aiActionHost);
        row.Children.Add(aiProgressHost);
        aiContextHost.Child = row;
        RefreshAiUi();
        return aiContextHost;
    }

    private bool CropExpands => session?.Tool == Tool.Crop && canvas.CropRect is { } crop &&
        (crop.Left < 0 || crop.Top < 0 || crop.Right > session.Document.Width || crop.Bottom > session.Document.Height);

    private bool CanRunAi(AiTaskKind task) =>
        AiAvailability(task).Available && aiTasks.Operation?.Status is not (AiOperationStatus.Queued or AiOperationStatus.Running);

    private AiTaskAvailability AiAvailability(AiTaskKind task, EditorSession? target = null)
    {
        target ??= session;
        if (!AiGenerationControls.IsOperationEnabled(task)) return new(task, false, "Unavailable");
        if (task is AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject && PanelRoute(task) == ImageGenerationRoute.BuiltIn)
            return new(task, target != null && !localSelectionBusy, target == null ? "Open a document first." : null);
        if (DirectImageFor(task) is { } direct)
        {
            if (direct.Route == ImageGenerationRoute.DirectApi && task is not (AiTaskKind.GenerateImage or AiTaskKind.Upscale or AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject)
                && ImageOperationModels.GenerationOnly(settings)?.Contains(direct.Model) == true)
                return new(task, false, "This API model generates images only. Choose an image editing model.");
            var reason = direct.Availability(task, ReferencesFor(target)?.Count ?? 0);
            return reason == null ? AiTaskAvailability.Resolve(target, direct.PromptProfile(), task, CropExpands)
                : new(task, false, reason);
        }
        var engine = PanelEngine(task);
        if ((PanelUsesAssignedWorkflow(task) ?? !settings.Workflows.FactoryDefaults.Contains(task)) && settings.Workflows.Assignments.ContainsKey(task))
        {
            if (target == null && task != AiTaskKind.GenerateImage) return new(task, false, "Open a document first.");
            if (task.RequiresSelection() && target?.Selection == null) return new(task, false, "Make a selection first.");
            return new(task, true, null);
        }
        return AiTaskAvailability.Resolve(target, engine, task, CropExpands);
    }

    private void ChooseAiOperation(AiTaskKind task, bool fromModelPanel = false)
    {
        if (ToolbarAiMode && session != null && task is not (AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject))
        {
            ChooseToolbarOperation(task);
            return;
        }
        if (!(DockEditorVisible || ShowSelectionPanel ? CanChooseAiOperation(task) : CanRunAi(task)) ||
            fromModelPanel && !HasPanelModels(task)) return;
        bool immediate = task is AiTaskKind.RemoveObject or AiTaskKind.GenerativeExpand;
        bool sceneEdit = task is AiTaskKind.Harmonize or AiTaskKind.ChangeBackground;
        if (IsPanelEdit(task) && ShowSelectionPanel)
        {
            manualFloatingTask = task;
            SetFloatingCollapsed(false);
            aiFloatingPrompt.Focus();
            return;
        }
        if (sceneEdit && !DockEditorVisible)
        {
            SetCanvasOnly(false);
            dock.SetVisible(generationSection, true);
            dock.Activate(generationSection);
        }
        if (DockEditorVisible && (IsPanelEdit(task) || immediate || task == AiTaskKind.GenerateImage ||
            fromModelPanel && task == AiTaskKind.Upscale && HasGeminiUpscale()))
        {
            manualDockTask = task;
            RefreshAiUi();
            if (!immediate)
            {
                if (dock.IsMinimized(generationSection)) dock.Activate(generationSection);
                aiFloatingPrompt.Focus();
                return;
            }
        }
        if (task == AiTaskKind.ObjectSelection) { SelectSubject(); return; }
        if (task == AiTaskKind.RemoveObject && session?.Selection == null) { SelectTool(Tool.RemoveObject); return; }
        _ = RunAi(task);
    }

    private static bool IsPanelEdit(AiTaskKind task) => task is AiTaskKind.GenerativeFill or AiTaskKind.ImageEdit
        or AiTaskKind.Harmonize or AiTaskKind.ChangeBackground or AiTaskKind.DecomposeImage or AiTaskKind.GenerateSvg;
    private bool HasGeminiUpscale() => PanelModels(AiTaskKind.Upscale).Any(choice => choice.Direct?.HasGeminiProfile == true);

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SKBitmap, Bitmap> variantPreviews = new();
    private Composa.ColorManagement.RgbProfile? variantDisplay;

    private Button CompareVariants(EditorSession target, Guid group)
    {
        var button = Ui.IconButton(Icons.Eye, "Hold to compare with the original", () => { });
        button.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            e.Pointer.Capture(button); target.CompareWithoutVariants(group); e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.PointerReleased += (_, e) => { target.CompareWithoutVariants(null); e.Pointer.Capture(null); };
        button.PointerCaptureLost += (_, _) => target.CompareWithoutVariants(null);
        button.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Space) { target.CompareWithoutVariants(group); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space) { target.CompareWithoutVariants(null); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.LostFocus += (_, _) => target.CompareWithoutVariants(null);
        button.DetachedFromVisualTree += (_, _) => target.CompareWithoutVariants(null);
        return button;
    }

    private void RefreshAiUi()
    {
        if (generativeExpandButton != null) generativeExpandButton.IsEnabled = CanRunAi(AiTaskKind.GenerativeExpand);
        if (aiContextHost.Child != null) RefreshGenerationDock();
        RefreshObjectModelChoices();
        RefreshAiContextBounds();
        if (toolButtons.TryGetValue(Tool.RemoveObject, out var removeTool)) removeTool.IsEnabled = canvas.AiToolsAvailable?.Invoke() == true;
        if (aiContextHost.Child == null) return;
        RefreshToolbarAi();
        aiTaskMenuButton.IsVisible = session != null && !ToolbarAiMode;
        shownConnection = aiTasks.ConnectionState;
        var variants = session?.AiVariantGroup;
        if (aiVariantStrip.Children.Count != 0) aiVariantStrip.Children.Clear();
        aiVariantStrip.IsVisible = variants != null && !editorInToolbar;
        aiFloatingVariants.IsVisible = variants != null && (DockEditorVisible || ShowSelectionPanel && !settings.AiFloatingCollapsed);
        if (aiFloatingVariants.IsVisible && aiFloatingVariants.Content == null)
        {
            aiActionHost.Children.Remove(aiVariantStrip);
            aiFloatingVariants.Content = aiVariantStrip;
        }
        else if (!aiFloatingVariants.IsVisible && aiFloatingVariants.Content != null)
        {
            aiFloatingVariants.Content = null;
            aiActionHost.Children.Add(aiVariantStrip);
        }
        if (variants != null && session != null && !editorInToolbar)
        {
            if (!Equals(variantDisplay, DisplayProfile)) { variantPreviews.Clear(); variantDisplay = DisplayProfile; }
            for (var i = 0; i < variants.Children.Count; i++)
            {
                var index = i;
                var button = Ui.TextButton((i + 1).ToString(), () => session?.SelectAiVariant(variants, index), accent: variants.Children[i].Visible);
                if (variants.Children[i].Pixels is { } pixels)
                    button.Content = new Image { Source = variantPreviews.GetValue(pixels, p => Ui.ToAvaloniaBitmap(p, 54, DisplayProfile)),
                        Width = 30, Height = 22, Stretch = Stretch.Uniform };
                Locale.Tip(button, $"Variant {i + 1}");
                Avalonia.Automation.AutomationProperties.SetName(button, Locale.Message($"Variant {i + 1}"));
                button.Padding = new Thickness(2);
                button.MinWidth = 28; button.IsEnabled = aiTasks.Operation?.Status is not (AiOperationStatus.Queued or AiOperationStatus.Running);
                aiVariantStrip.Children.Add(button);
            }
            aiVariantStrip.Children.Add(CompareVariants(session, variants.Id));
        }

        RefreshAiProgress();
        aiContextHost.IsVisible = session != null;
        RefreshAiFloatingUi();
    }

    private void RefreshAiState()
    {
        if (shownConnection != aiTasks.ConnectionState || !ReferenceEquals(modelListCapabilities, aiTasks.ServerCapabilities) ||
            !ReferenceEquals(modelListRemote, aiTasks.RemoteImageCatalog))
            RefreshEditorModels();
        if (shownProgress?.Status is AiOperationStatus.Queued or AiOperationStatus.Running &&
            aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running &&
            shownConnection == aiTasks.ConnectionState)
            RefreshAiProgress();
        else RefreshAiUi();
        if (VisibleCamera != null) SyncCamera();
    }

    private void RefreshAiProgress()
    {
        var operation = aiTasks.Operation;
        aiInlineRun?.Update(operation, operation?.DirectCharge);
        var active = operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running;
        var panelOwnsProgress = AiProgressInEditor;
        aiProgressHost.IsVisible = !panelOwnsProgress;
        if (shownProgress != operation)
        {
            shownProgress = operation;
            aiProgressHost.Children.Clear();
            if (operation != null && active) AddProgress(operation);
        }
    }

    private void AddProgress(AiOperationState operation)
    {
        var stage = operation.Error ?? operation.Stage ?? operation.Status.ToString();
        var detail = operation.TransferBytes is { } bytes
            ? " · " + (operation.Value is { } percent ? $"{percent}%" : string.Format(Locale.T("{0:0.0} MB"), bytes / 1_000_000d))
            : operation is { Value: { } step, Maximum: > 0 } ? $" · {step}/{operation.Maximum}"
            : operation.ElapsedSeconds is { } seconds ? $" · {TimeSpan.FromSeconds(seconds):m\\:ss}" : "";
        var label = Ui.Label(Locale.Message(stage) + detail, Palette.Secondary);
        label.MaxWidth = 190;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        aiProgressHost.Children.Add(label);
        aiProgressHost.Children.Add(new ProgressBar
        {
            Width = 110, IsIndeterminate = operation.IsIndeterminate,
            IsVisible = operation.TransferBytes == null || operation.Maximum > 0,
            Minimum = 0, Maximum = operation.Maximum ?? 1, Value = operation.Value ?? 0
        });
        var cancel = Ui.TextButton("Cancel", aiTasks.Cancel);
        cancel.MinWidth = 0;
        aiProgressHost.Children.Add(cancel);
    }

    private SKRectI? previewContext;
    private int previewRevision;
    private bool aiContextRefreshQueued;

    internal async Task PreviewAiContext(SKRectI bounds)
    {
        var revision = ++previewRevision;
        previewContext = bounds;
        RefreshAiContextBounds();
        aiFloatingHost.IsVisible = false;
        try { await Task.Delay(TimeSpan.FromSeconds(2)); }
        finally
        {
            if (revision == previewRevision)
            {
                previewContext = null;
                RefreshAiContextBounds();
                RefreshAiFloatingUi();
            }
        }
    }

    private void RefreshAiContextBounds()
    {
        if (previewContext is { } preview) { canvas.AiContextBounds = preview; return; }
        if (editorInToolbar && session != null && !aiToolsOpen && session.Tool != Tool.RemoveObject)
        {
            canvas.AiContextBounds = null;
            return;
        }
        SKRectI? context = null;
        // The toolbar changes to Fill on release. Preview its mask while the brush is still down.
        var contextTask = editorInToolbar && session?.IsPaintingSelection == true ? AiTaskKind.GenerativeFill : EditorTask;
        if ((contextTask is AiTaskKind.GenerativeFill or AiTaskKind.RemoveObject || contextTask == AiTaskKind.GenerativeExpand && session?.Tool != Tool.Crop) && settings.AiShowContextBounds
            && (DirectImageFor(contextTask) != null || aiTasks.ConnectionState == ComfyConnectionState.Connected)
            && session is { Selection: { } selection } && (!canvas.IsDragging || session.IsPaintingSelection))
        {
            var bounds = AutomaticAiMask.ContourBounds(selection);
            if (!bounds.IsEmpty)
                context = UsesFullNanoBananaFrame(contextTask) ? session.Document.Bounds
                    : AutomaticAiMask.Geometry(bounds, session.Document.Bounds, settings.AiSelectionContextPercent).Bounds;
        }
        canvas.AiContextBounds = context;
    }

    private void QueueAiContextBoundsRefresh()
    {
        if (aiContextRefreshQueued || !settings.AiShowContextBounds) return;
        aiContextRefreshQueued = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            aiContextRefreshQueued = false;
            if (session?.IsPaintingSelection == true) RefreshAiContextBounds();
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    private Button BuildAiTaskMenu()
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var task in AiGenerationControls.VisibleOperations)
        {
            var item = new MenuItem { Header = task.DisplayName() };
            flyout.Opening += (_, _) =>
            {
                item.IsEnabled = CanRunAi(task);
                Locale.Tip(item, AiAvailability(task).Reason);
            };
            item.Click += (_, _) => ChooseAiOperation(task);
            flyout.Items.Add(item);
        }
        var button = new Button { Name = "AiTaskMenu", Classes = { "header-action" },
            Content = Ui.Row(6, Icons.Create(Icons.Ai, 15), Ui.Label(Locale.T("AI")), Ui.DropArrow()), Flyout = flyout, MinWidth = 0 };
        Avalonia.Automation.AutomationProperties.SetName(button, Locale.T("AI"));
        Locale.Tip(button, "Choose AI operation");
        return button;
    }

    private Control BuildAiFloatingMenu()
    {
        aiFloatingHost.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(aiFloatingHost);
            var inner = new Rect(aiFloatingHost.Bounds.Size).Deflate(aiFloatingHost.Padding);
            if (!point.Properties.IsLeftButtonPressed || inner.Contains(point.Position)) return;
            aiFloatingDragStart = e.GetPosition(aiFloatingLayer);
            aiFloatingDragPosition = new Point(Avalonia.Controls.Canvas.GetLeft(aiFloatingHost), Avalonia.Controls.Canvas.GetTop(aiFloatingHost));
            e.Pointer.Capture(aiFloatingHost);
            e.Handled = true;
        };
        aiFloatingHost.PointerMoved += (_, e) =>
        {
            if (aiFloatingDragStart is not { } start) return;
            aiFloatingPinnedPosition = aiFloatingDragPosition + (e.GetPosition(aiFloatingLayer) - start);
            RefreshAiFloatingPosition(); e.Handled = true;
        };
        aiFloatingHost.PointerReleased += (_, e) =>
        { if (aiFloatingDragStart == null) return; aiFloatingDragStart = null; e.Pointer.Capture(null); e.Handled = true; };
        aiFloatingHost.PointerCaptureLost += (_, _) => aiFloatingDragStart = null;
        aiHeaderReference = AiGenerationControls.IconAction(Icons.Image, "AiAddReference",
            "Add reference image · paste with Ctrl+V or drag files and layers here", () => _ = PickAiReferences());
        aiEnhance = AiDialogs.EnhanceButton(aiFloatingPrompt, settings, aiTasks, () => EditorTask, () => PanelEngine(EditorTask),
            () => aiReferences.Count);
        aiAdvanced = AiGenerationControls.IconAction(Icons.Gear, "AiAdvanced", "Generation settings", () => _ = ShowAiAdvanced());
        aiAdvanced.MinWidth = 0;
        aiPixelAlignment = AiGenerationControls.AlignmentToggle(settings.AiAlignMaskedEdits, align =>
        {
            settings.AiAlignMaskedEdits = align;
            settings.Save();
        });
        foreach (var control in new Button[] { aiHeaderReference, aiEnhance, aiPixelAlignment, aiAdvanced })
            control.Classes.Add("ai-panel-control");
        void ToggleCollapsed() => SetFloatingCollapsed(!settings.AiFloatingCollapsed);
        var close = aiFloatingCollapse = Ui.TextButton("Edit selection", ToggleCollapsed);
        close.Classes.Add("flat");
        close.Name = "AiFloatingExpand";
        Locale.Tip(close, "Expand panel");
        aiFloatingHost.DoubleTapped += (_, e) =>
        {
            if (e.Source is not Visual visual || visual.GetSelfAndVisualAncestors().TakeWhile(v => v != aiFloatingHost)
                .Any(v => v is Button or TextBox or ComboBox)) return;
            ToggleCollapsed();
            e.Handled = true;
        };

        void Launch(int count)
        {
            if (aiInlineRun?.Holding != false || !HasPanelModels(EditorTask)) return;
            if (editorInToolbar) _ = LaunchToolbarAi(count);
            else _ = RunAi(EditorTask, aiFloatingPrompt.Text ?? "", useInlinePrompt: true, runCount: count);
        }
        aiFloatingGenerate = Ui.TextButton(AiInlineRun.RunLabel, () =>
        {
            if (editorInToolbar && aiInlineRun?.Busy == true) aiInlineRun.CancelToolbarRun();
            else Launch(1);
        }, accent: true);
        ToolTip.SetShowOnDisabled(aiFloatingGenerate, true);
        aiFloatingMore = AiGenerationControls.IconAction(Icons.MoreActions, "AiMore", "More AI operations", () => { });
        aiFloatingMore.Flyout = BuildAiFloatingTaskMenu();
        aiInlineRun = new AiInlineRun(aiFloatingGenerate, Launch, aiTasks.Cancel, RefreshAiFloatingUi);
        var run = aiInlineRun.View;
        aiConnectModels = Ui.TextButton("Connect models", () => _ = ShowAiSettings(0, operation: EditorTask));
        aiConnectModels.Name = "ConnectAiModels";
        aiConnectModels.HorizontalAlignment = HorizontalAlignment.Stretch;
        aiConnectModels.Height = 28;
        aiConnectModels.IsVisible = false;
        aiEngineCombo = new ComboBox { Width = AiGenerationControls.ModelPickerWidth };
        aiEngineCombo.Name = "AiModelPicker";
        aiEngineCombo.Classes.Add("ai-panel-control");
        aiEngineCombo.Resources["ComboBoxBackgroundDisabled"] = Brushes.Transparent;
        aiEngineCombo.Resources["ComboBoxBorderBrushDisabled"] = Brushes.Transparent;
        aiEngineCombo.Resources["ComboBoxForegroundDisabled"] = Palette.Secondary;
        aiEngineCombo.Resources["ComboBoxDropDownGlyphForegroundDisabled"] = Palette.Secondary;
        aiEngineCombo.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<PathIcon>("DropDownGlyph") is { } arrow)
                arrow.Margin += new Thickness(0, 0, 4, 0);
            if (e.NameScope.Find<Popup>("PART_Popup") is not { } popup) return;
            popup.Placement = PlacementMode.BottomEdgeAlignedLeft;
            popup.PlacementTarget = aiEngineCombo;
        };
        RefreshEditorModels();
        aiEngineCombo.SelectionChanged += (_, _) =>
        {
            if (refreshingAiEngine || aiEngineCombo.SelectedItem is not ImageModelChoice model) return;
            var task = ImageOperationModels.ModelTask(EditorTask);
            automaticModelDrafts.Remove(task);
            modelDrafts[task] = model;
            RefreshAiUi();
        };
        Locale.Tip(aiEngineCombo, "Image model for this operation");
        RefreshAiReferenceUi();
        var coin = Icons.Create(Icons.Coin, 13, Palette.Secondary);
        coin.VerticalAlignment = aiApiCost.VerticalAlignment = VerticalAlignment.Center;
        aiPriceBadge = Ui.Row(4, coin, aiApiCost);
        aiApiCost.MaxWidth = 78;
        aiApiCost.TextTrimming = TextTrimming.CharacterEllipsis;
        aiPriceBadge.Name = "AiCreditEstimate";
        aiPriceBadge.Margin = new Thickness(3, 0);
        aiPriceBadge.VerticalAlignment = VerticalAlignment.Center;
        aiPriceBadge.IsVisible = false;
        aiFloatingHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        aiFloatingHeader.Children.Add(aiPriceBadge);
        AddAt(aiFloatingHeader, Ui.Row(0, aiHeaderReference, aiEnhance, aiPixelAlignment, aiAdvanced), 1);
        aiFloatingActions = run;
        var bar = new AiPromptToolbar(Ui.Row(0, aiEngineCombo), Ui.Row(3, aiFloatingMore, close, run));
        aiFloatingPrompt.HorizontalAlignment = HorizontalAlignment.Stretch;
        return Ui.Column(AiGenerationControls.EditorSpacing, aiFloatingHeader, aiFloatingPrompt, promptRegionList,
            bar, aiConnectModels, aiReferenceHost, aiFloatingVariants);
    }

    private void RefreshEditorModels()
    {
        if (aiEngineCombo == null) return;
        panelModelChoices.Clear();
        modelListCapabilities = aiTasks.ServerCapabilities;
        modelListRemote = aiTasks.RemoteImageCatalog;
        var task = ImageOperationModels.ModelTask(EditorTask);
        if (automaticModelDrafts.Remove(task)) modelDrafts.Remove(task);
        var selected = PanelChoice(task);
        var choices = PanelModels(task);
        var choice = choices.FirstOrDefault(candidate => candidate.SelectionKey == selected?.SelectionKey) ?? choices.FirstOrDefault();
        if (choice != null)
        {
            if (choice.SelectionKey != selected?.SelectionKey) automaticModelDrafts.Add(task);
            modelDrafts[task] = choice;
        }
        else modelDrafts.Remove(task);
        refreshingAiEngine = true;
        try
        {
            AiGenerationControls.PresentImageModels(aiEngineCombo, choices, compactSelection: true);
            aiEngineCombo.SelectedItem = choice;
        }
        finally { refreshingAiEngine = false; }
    }

    private bool HasPanelModels(AiTaskKind task) => PanelModels(ImageOperationModels.ModelTask(task)).Length > 0;

    private ImageModelChoice[] PanelModels(AiTaskKind task)
    {
        if (!settings.ExternalModelsEnabled)
            return task == AiTaskKind.ObjectSelection ? [ImageOperationModels.LocalSelection(settings)] : [];
        if (panelModelChoices.TryGetValue(task, out var cached)) return cached;
        if (!AiGenerationControls.IsOperationEnabled(task)) return panelModelChoices[task] = [];
        var selected = PanelChoice(task);
        var direct = DirectImageGenerator.For(settings, task) with { Route = ImageGenerationRoute.DirectApi };
        bool comfyConfigured, credits, apiEnabled;
        try { _ = ComfyServerAddress.Parse(settings.ComfyServerUrl); comfyConfigured = true; }
        catch (FormatException) { comfyConfigured = false; }
        try { credits = !string.IsNullOrWhiteSpace(aiTasks.Credential); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { credits = false; }
        try
        {
            apiEnabled = !string.IsNullOrWhiteSpace(DirectImageGenerator.ReadKey(direct.Api.CredentialEndpoint));
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { apiEnabled = false; }
        var connected = comfyConfigured && aiTasks.ConnectionState == ComfyConnectionState.Connected && aiTasks.ServerCapabilities != null &&
            (aiTasks.ConnectedServerUrl == null || aiTasks.ConnectedServerUrl == ComfyServerAddress.Parse(settings.ComfyServerUrl).ToString());
        var localPath = ImageOperationModels.IsUtility(task) ? direct.UtilityPath : direct.CodexPath;
        var choices = ImageOperationModels.Choices(aiTasks, task, aiTasks.EngineFor(task), settings.ComfyModelsFor(settings.ComfyServerUrl),
            settings.Workflows, settings, connected, credits,
            ImageOperationModels.DirectChoices(direct, ImageOperationModels.ApiCatalog(settings).Select(pair => (pair.Key, pair.Value)),
                settings.ImageApiDisplayName, apiEnabled, ImageOperationModels.GenerationOnly(settings), ImageOperationModels.ApiUpscalers(settings),
                localConfigured: !string.IsNullOrWhiteSpace(localPath) || settings.ImageRouteFor(task) == ImageGenerationRoute.LocalCodex,
                remoteReady: connected && ImageOperationModels.RemoteReady(direct, aiTasks.RemoteImageCatalog), cutouts: ImageOperationModels.ApiCutouts(settings)), selected);
        // Keep the selected NB3 route actionable so launch can report the live provider check.
        if (selected != null && ChecksNanoBananaAtLaunch(task, selected) &&
            !choices.Any(choice => choice.SelectionKey == selected.SelectionKey))
            choices = [selected, ..choices];
        return panelModelChoices[task] = choices;
    }

    private MenuFlyout BuildAiFloatingTaskMenu()
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var task in AiGenerationControls.VisibleOperations)
        {
            var item = new MenuItem
            {
                Header = Locale.T(task.DisplayName()),
                ToggleType = IsPanelEdit(task) ? MenuItemToggleType.Radio : MenuItemToggleType.None
            };
            flyout.Opening += (_, _) =>
            {
                item.IsChecked = EditorTask == task;
                item.IsEnabled = HasPanelModels(task) && CanChooseAiOperation(task);
                Locale.Tip(item, AiAvailability(task).Reason);
            };
            ToolTip.SetShowOnDisabled(item, true);
            item.Click += (_, _) => ChooseAiOperation(task, fromModelPanel: true);
            flyout.Items.Add(item);
        }
        return flyout;
    }

    private static bool ChecksNanoBananaAtLaunch(AiTaskKind task, ImageModelChoice? choice) =>
        choice != null && GeminiImageProfile.IsSpecialOperation(task) &&
        (choice.Direct?.IsNanoBanana3 == true || choice.Direct == null && !choice.AssignedWorkflow &&
            PartnerNodes.IsNanoBananaUtility(choice.Engine, task));

    private bool CanChooseAiOperation(AiTaskKind task)
    {
        if (aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running) return false;
        // Selectable editor modes can be chosen before the user supplies a selection or prompt.
        return session != null && (IsPanelEdit(task) || task == AiTaskKind.GenerateImage ||
            task == AiTaskKind.Upscale && HasGeminiUpscale()) || CanRunAi(task);
    }

    private void SetFloatingCollapsed(bool collapsed)
    {
        if (settings.AiFloatingCollapsed != collapsed)
        {
            settings.AiFloatingCollapsed = collapsed;
            settings.Save();
        }
        RefreshAiUi();
    }

    private bool AiProgressInEditor => aiComposer.IsVisible || aiFloatingHost.IsVisible && !settings.AiFloatingCollapsed ||
        DockEditorVisible && dock.Presents(generationSection);

    private bool ShowSelectionPanel => !ToolbarAiMode && !settings.CanvasOnly && !DockEditorVisible && previewContext == null && session != null && (session.Selection != null || session.Document.PromptRegions.Count > 0) && !session.IsPaintingSelection
        && session.Tool != Tool.RemoveObject && !(session.Tool == Tool.Wand && session.WandMode == WandMode.Object && canvas.IsDragging)
        && (DirectImageFor(EditorTask) != null || DirectImageFor(AiTaskKind.GenerativeFill) != null || aiTasks.ConnectionState == ComfyConnectionState.Connected);

    private void RefreshAiFloatingUi()
    {
        RefreshPromptRegions();
        var visible = ShowSelectionPanel;
        aiFloatingHost.IsVisible = visible;
        aiProgressHost.IsVisible = !AiProgressInEditor;
        if (lastAiEditor != null && AiEditorContaining(lastAiEditor) == null) TrackAiEditorInput(null);
        var expanded = editorInToolbar || DockEditorVisible || !settings.AiFloatingCollapsed;
        var task = EditorTask;
        var hasModels = aiEngineCombo?.SelectedItem is ImageModelChoice;
        var fillEngine = PanelEngine(task);
        var acceptsReferences = aiTasks.SupportsReferenceImages(task, fillEngine, PanelUsesAssignedWorkflow(task));
        if (aiHeaderReference != null)
        {
            aiHeaderReference.IsVisible = expanded && acceptsReferences;
            aiHeaderReference.IsEnabled = hasModels && acceptsReferences && aiReferences.Count < AiReferenceEditor.Capacity;
        }
        aiReferenceHost.IsVisible = expanded && acceptsReferences && aiReferences.Count > 0;
        aiFloatingPrompt.SetImages(acceptsReferences ? AiImageMentions(task, aiReferences.Count) : []);
        aiFloatingPrompt.IsVisible = expanded && EditorTask is not (AiTaskKind.GenerativeExpand or AiTaskKind.Upscale)
            && !(editorInToolbar && EditorTask is AiTaskKind.Harmonize or AiTaskKind.RemoveObject or AiTaskKind.DecomposeImage);
        aiPixelAlignment.IsChecked = settings.AiAlignMaskedEdits;
        aiPixelAlignment.IsVisible = expanded && AiGenerationControls.SupportsAlignment(EditorTask);
        if (aiEnhance != null) aiEnhance.IsVisible = settings.HasEnhancerModel() && settings.ExternalModelsEnabled && aiFloatingPrompt.IsVisible;
        if (aiFloatingActions != null) aiFloatingActions.IsVisible = expanded && (hasModels || aiInlineRun?.Holding == true);
        if (aiConnectModels != null)
            aiConnectModels.IsVisible = expanded && !hasModels && aiInlineRun?.Holding != true;
        if (aiEngineCombo != null) aiEngineCombo.IsVisible = expanded && aiEngineCombo.ItemCount > 0;

        if (aiFloatingHeader != null) aiFloatingHeader.IsVisible = !settings.AiFloatingCollapsed;
        if (aiFloatingMore != null) aiFloatingMore.IsVisible = !settings.AiFloatingCollapsed;
        if (aiFloatingCollapse != null) aiFloatingCollapse.IsVisible = settings.AiFloatingCollapsed && !DockEditorVisible;
        if (!visible && !DockEditorVisible && !editorInToolbar) return;
        var busy = aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running;
        aiPixelAlignment.IsEnabled = hasModels && !busy;
        aiFloatingPrompt.IsEnabled = hasModels && !busy;
        if (aiEnhance != null) aiEnhance.IsEnabled = hasModels && !busy;
        aiAdvanced.IsEnabled = hasModels && !busy;
        aiReferenceHost.IsEnabled = hasModels && !busy;
        promptRegionList.IsEnabled = hasModels && !busy;
        foreach (var region in listedRegions)
            regionPromptLabels[region.Number].Opacity = promptRegionList.IsEnabled ? (region.Enabled ? 1 : .6) : .48;
        if (aiHeaderReference != null) aiHeaderReference.IsEnabled &= !busy;
        if (dockOperation != null) dockOperation.IsEnabled = !busy &&
            (hasModels || AiGenerationControls.VisibleOperations.Any(taskKind =>
                taskKind is not (AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject) && HasPanelModels(taskKind)));
        var direct = DirectImageFor(task);
        var fillProfile = AiOptions(task, fillEngine);

        if (aiEngineCombo != null)
        {
            aiEngineCombo.IsEnabled = !busy && aiEngineCombo.ItemCount > 0;
        }
        var incomplete = editorInToolbar && RegionPrompt.Supports(task) &&
            listedRegions.Any(r => r.Enabled && string.IsNullOrWhiteSpace(r.Prompt) &&
                !(r.Flux?.Role == FluxRegionRole.Source && RegionRoleEngine() == Flux3Workflow.EngineId));
        var canStart = hasModels && !busy && !incomplete && AiAvailability(task).Available &&
            (!(DockEditorVisible || editorInToolbar) || task != AiTaskKind.GenerateImage ||
            !string.IsNullOrWhiteSpace(aiFloatingPrompt.Text) || listedRegions.Any(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Prompt)));
        if (editorInToolbar) UpdateToolbarAvailability(incomplete, busy);
        aiInlineRun?.Configure(canStart, AiGenerationControls.SupportsVariants(task), editorInToolbar ? Locale.T(RunTask(task)) : null);
        if (aiFloatingMore != null) aiFloatingMore.IsEnabled = hasModels && !busy;
        var operation = aiTasks.Operation;
        var status = aiWarning ?? (busy ? operation?.Stage : AiAvailability(task).Reason)
            ?? (direct == null && DockEditorVisible && aiTasks.ConnectionState != ComfyConnectionState.Connected ? "ComfyUI · " + aiTasks.ConnectionState.ToString().ToLowerInvariant() : null) ?? (operation?.Status switch
        {
            AiOperationStatus.Queued or AiOperationStatus.Running => operation.Stage ?? "Working…",
            AiOperationStatus.Cancelled => "Cancelled",
            _ => ""
        });
        if (aiFloatingGenerate != null && aiInlineRun?.Holding != true)
            Locale.Tip(aiFloatingGenerate, incomplete ? "Describe every enabled region" : string.IsNullOrEmpty(status) ? "Run one variant" : status);
        var activeWorkflow = settings.Workflows.Active(task, fillEngine?.Id, PanelUsesAssignedWorkflow(task));
        var directApi = direct is { Route: ImageGenerationRoute.DirectApi };
        aiPriceBadge.IsVisible = expanded && hasModels && !busy && aiInlineRun?.Holding != true && (directApi || direct == null &&
            (activeWorkflow == null ? fillEngine?.PaidApi == true : ComfyClient.UsesApiCredits(activeWorkflow.Graph)));
        PartnerPriceEstimate? estimate = null;
        if (aiPriceBadge.IsVisible && directApi)
        {
            var previous = aiTasks.LastDirectImageCharge;
            var charge = previous is { } last && last.Generator.Task == direct!.Task &&
                last.Generator.ApiAddress == direct.ApiAddress && last.Generator.Model == direct.Model ? last.Rate : null;
            var catalogRate = ImageOperationModels.ApiRate(settings, direct!);
            var rate = charge ?? catalogRate;
            aiApiCost.Text = rate == null ? "—" : (charge == null ? "≈" : "") + rate.RoundedMaximum;
            var tip = charge != null ? "Last API request" : catalogRate != null ? "API catalog price per image or request" :
                "The image API has not provided a price.";
            var detail = rate == null ? Locale.T(tip) : $"{Locale.T(tip)}\n{rate.Label}";
            ToolTip.SetTip(aiPriceBadge, detail);
            Avalonia.Automation.AutomationProperties.SetName(aiPriceBadge, detail);
        }
        else if (aiPriceBadge.IsVisible)
        {
            var count = NanoBanana.ImageSlots(fillEngine?.ApiModel, task) + aiReferences.Count;
            if (activeWorkflow == null)
                estimate = PartnerPricing.EstimateForTask(task, aiTasks.ServerCapabilities, fillEngine!.ApiModel!, fillProfile.ApiQuality, count, 1, fillProfile.NanoBananaThinkingLevel);
            aiApiCost.Text = estimate?.RoundedCredits(1) ?? "—";
            var tip = estimate == null ? "Paid API · estimate unavailable" : $"One variant · {estimate.Label} (ComfyUI credits)";
            Locale.Tip(aiPriceBadge, tip);
            Avalonia.Automation.AutomationProperties.SetName(aiPriceBadge, tip);
        }
        if (editorInToolbar)
        {
            // Keep the footer measured while Run is displaying progress or the actual charge.
            if (busy || aiInlineRun?.Holding == true)
                aiPriceBadge.IsVisible = toolbarPriceReserved;
            else toolbarPriceReserved = aiPriceBadge.IsVisible;
            aiPriceBadge.Opacity = busy || aiInlineRun?.Holding == true ? 0 : 1;
        }
        else aiPriceBadge.Opacity = 1;
        aiInlineRun?.SetVariantEstimates(estimate);
        if (DockEditorVisible)
        {
            const int thumbnailsPerRow = 4;
            var rows = (aiReferences.Count + thumbnailsPerRow - 1) / thumbnailsPerRow;
            var referencesHeight = rows * (ReferenceTileSize + AiGenerationControls.EditorSpacing);
            dock.SetExtraHeight(generationSection, referencesHeight + Math.Min(180, listedRegions.Length * 32 + (listedRegions.Length > 0 ? 24 : 0)) + (aiFloatingVariants.IsVisible ? 34 : 0));
        }
        if (visible) Avalonia.Threading.Dispatcher.UIThread.Post(RefreshAiFloatingPosition);
    }

    private void RefreshAiFloatingPosition()
    {
        if (!aiFloatingHost.IsVisible || session == null) return;
        var selection = session.Selection;
        if (selection != null && !ReferenceEquals(selection, floatingBoundsMask))
        {
            floatingBounds = SelectionMask.Bounds(selection);
            floatingBoundsMask = selection;
        }
        var bounds = selection != null ? floatingBounds : session.Document.PromptRegions.LastOrDefault(r => r.Enabled)?.Bounds ?? session.Document.Bounds;
        if (bounds.IsEmpty) return;
        var topLeft = canvas.ToScreen(new SKPoint(bounds.Left, bounds.Top));
        var bottomRight = canvas.ToScreen(new SKPoint(bounds.Right, bounds.Bottom));
        var width = Math.Min(settings.AiFloatingCollapsed ? 210 : 520, Math.Max(1, canvas.Bounds.Width - 16));
        aiFloatingHost.Width = width;
        var height = (aiFloatingHost.Bounds.Height > 0 ? aiFloatingHost.Bounds.Height : settings.AiFloatingCollapsed ? 44 : 82);
        var maxLeft = Math.Max(8, canvas.Bounds.Width - width - 8);
        var left = Math.Clamp((topLeft.X + bottomRight.X - width) / 2, 8, maxLeft);
        var below = bottomRight.Y + 10;
        // Always anchor below, never jump to an unrelated side of the selection. Only
        // constrain to the viewport at its edges, and retain the user's drag offset.
        left = Math.Clamp(aiFloatingPinnedPosition?.X ?? left, 8, maxLeft);
        var top = aiFloatingPinnedPosition?.Y ?? below;
        top = Math.Clamp(top, 8, Math.Max(8, canvas.Bounds.Height - height - 8));
        Avalonia.Controls.Canvas.SetLeft(aiFloatingHost, left);
        Avalonia.Controls.Canvas.SetTop(aiFloatingHost, top);
    }

    private Task PickAiReferences() => PickAiReferences(ReferencesFor(session), this);

    private async Task PickAiReferences(List<AiReferenceItem>? references, Window owner)
    {
        if (references == null) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Locale.T("Choose Reference Images"), AllowMultiple = true, FileTypeFilter = [ImageType]
        });
        AddAiReferencePaths(references, files.Select(file => file.TryGetLocalPath()).OfType<string>());
    }

    private const double ReferenceTileSize = 60;

    private static AiImageMention[] AiImageMentions(AiTaskKind task, int count)
    {
        var first = AiImageMention.FirstReference(task);
        return Enumerable.Range(first, count).Select(number => new AiImageMention(number)).ToArray();
    }

    private void RefreshPanelReferences()
    {
        BuildAiReferenceUi(aiReferenceHost, EditorTask, session, aiReferences, aiFloatingPrompt.CornerRadius);
    }

    private void RefreshAiReferenceUi()
    {
        RefreshPanelReferences();
        if (aiDialogReferences?.View is StackPanel dialogHost && aiDialogReferenceItems is { } items)
            BuildAiReferenceUi(dialogHost, aiDialogReferenceTask, aiDialogReferenceDocument, items);
        aiDialogReferences?.NotifyChanged();
        RefreshAiFloatingUi();

    }

    private void RemoveAiReference(EditorSession? owner, AiReferenceItem item)
    {
        var references = owner == null ? aiDialogReferenceItems : ReferencesFor(owner);
        if (references == null) return;
        var index = references.IndexOf(item);
        if (index < 0) return;
        references.RemoveAt(index);
        item.Dispose();
        foreach (var (key, text) in documentAiPrompts.Where(pair => pair.Key.Document == owner).ToArray())
            RememberDocumentAiPrompt(key.Document, key.Task, AiPromptField.AfterRemoval(text, AiImageMention.FirstReference(key.Task) + index));
        if (owner != null && ReferenceEquals(presentedPromptDocument, owner) && presentedTask is { } task)
        {
            var current = aiFloatingPrompt.Text ?? "";
            var updated = AiPromptField.AfterRemoval(current, AiImageMention.FirstReference(task) + index);
            if (updated != current) aiFloatingPrompt.Text = updated;
        }
        if (ReferenceEquals(references, aiDialogReferenceItems)) aiDialogReferences?.NotifyRemoved(index);
        RefreshAiReferenceUi();
    }

    private void BuildAiReferenceUi(StackPanel host, AiTaskKind task, EditorSession? owner, IReadOnlyList<AiReferenceItem> references,
        CornerRadius? cornerRadius = null)
    {
        host.Children.Clear();
        Avalonia.Automation.AutomationProperties.SetName(host, Locale.Message($"Reference images ({references.Count}/{AiReferenceEditor.Capacity})"));
        var items = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            ItemSpacing = AiGenerationControls.EditorSpacing, LineSpacing = AiGenerationControls.EditorSpacing,
            IsVisible = references.Count > 0 };
        var mentions = AiImageMentions(task, references.Count);
        for (var index = 0; index < references.Count; index++)
        {
            var item = references[index];
            var mention = mentions[index];
            const double side = ReferenceTileSize;
            var preview = new Image { Source = item.Preview, Width = side, Height = side, Stretch = Stretch.UniformToFill };
            var remove = new Button
            {
                Content = Icons.Create(Icons.Close, 13, Brushes.White), MinWidth = 0, MinHeight = 0,
                Width = 18, Height = 18, Padding = new Thickness(0), Margin = new Thickness(0, 3, 3, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Color.Parse("#D9222326")), Foreground = Brushes.White
            };
            Avalonia.Automation.AutomationProperties.SetName(remove, Locale.Message("Remove reference: " + item.Name));
            remove.Click += (_, e) => { e.Handled = true; RemoveAiReference(owner, item); };
            remove.ZIndex = 1;
            Locale.Tip(remove, "Remove reference");
            var caption = Ui.Label(mention.Label, Palette.Window, 11, weight: FontWeight.SemiBold);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            var badge = new Border { Background = mention.Color, Height = 17, VerticalAlignment = VerticalAlignment.Bottom, Child = caption };
            var thumbnail = new Grid { Children = { preview, badge } };
            var show = new Button
            {
                Classes = { "flat" }, Content = thumbnail, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                Width = side, Height = side, BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
            };
            Avalonia.Automation.AutomationProperties.SetName(show, $"{mention.Label} · {item.Name}");
            show.Click += (_, _) => _ = ShowAiReferencePreview(item, TopLevel.GetTopLevel(host) as Window);
            Locale.Tip(show, $"{mention.Label} · {item.Name}");
            var cell = new Border { Width = side, Height = side, CornerRadius = cornerRadius ?? new CornerRadius(6), ClipToBounds = true,
                Child = new Grid { Children = { show, remove } } };
            items.Children.Add(cell);
        }
        host.Children.Add(items);
    }

    private async Task ShowAiReferencePreview(AiReferenceItem item, Window? owner = null)
    {
        // Hold a separate image while the preview is open: removing a reference must not
        // dispose pixels still being rendered by another window.
        using var preview = Ui.ToAvaloniaBitmap(item.Pixels, 1040, DisplayProfile);
        var target = owner ?? this;
        var canvasCenter = canvas.PointToScreen(new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2));
        var previewScale = Math.Max(1, 220d / Math.Max(item.Pixels.Width, item.Pixels.Height));
        var scale = Math.Min(previewScale, Math.Min(Math.Max(64, canvas.Bounds.Width - 48) / item.Pixels.Width,
            Math.Max(64, canvas.Bounds.Height - 48) / item.Pixels.Height));
        var width = Math.Max(32, item.Pixels.Width * scale);
        var height = Math.Max(32, item.Pixels.Height * scale);
        var dialog = new Window { Title = item.Name, Width = width, Height = height,
            WindowDecorations = WindowDecorations.None, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent] };
        var dpi = target.RenderScaling;
        dialog.Position = new PixelPoint(canvasCenter.X - (int)(width * dpi / 2), canvasCenter.Y - (int)(height * dpi / 2));
        var close = Ui.IconButton(Icons.Close, "Close preview", dialog.Close, 16);
        close.Width = close.Height = 26; close.MinWidth = close.MinHeight = 0; close.Padding = new Thickness(4);
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(6); close.CornerRadius = Palette.FieldRadius;
        close.Background = Palette.Panel; close.Foreground = Palette.Foreground;
        dialog.Content = new Border
        {
            CornerRadius = StudioWindow.FrameRadius, ClipToBounds = true,
            Child = new Grid { Children = { new Image { Source = preview, Stretch = Stretch.Uniform }, close } }
        };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); } };
        await dialog.ShowDialog(target);
    }

    private bool IsOpenAiReferenceList(List<AiReferenceItem> references) =>
        ReferenceEquals(references, aiDialogReferenceItems) || documentAiReferences.ContainsValue(references);

    private void AddAiReferencePaths(List<AiReferenceItem>? references, IEnumerable<string> paths)
    {
        if (references == null || !IsOpenAiReferenceList(references)) return;
        foreach (var path in paths)
        {
            if (references.Count >= AiReferenceEditor.Capacity) break;
            try { AddAiReference(references, ImageFiles.Load(path), Path.GetFileName(path)); }
            catch (Exception error) { ShowProblem($"Couldn't add {Path.GetFileName(path)}: {error.Message}"); }
        }
        RefreshAiReferenceUi();
    }

    private bool AddAiReference(List<AiReferenceItem>? references, SKBitmap pixels, string name)
    {
        if (references == null || !IsOpenAiReferenceList(references) || references.Count >= AiReferenceEditor.Capacity)
        { pixels.Dispose(); return false; }
        try
        {
            references.Add(new AiReferenceItem(pixels, Ui.ToAvaloniaBitmap(pixels, 512, DisplayProfile), name));
            return true;
        }
        catch { pixels.Dispose(); throw; }
    }

    internal void AddAiReferenceForTests(SKBitmap pixels)
    {
        if (AddAiReference(ReferencesFor(session), pixels, "Test reference")) RefreshAiReferenceUi();
    }

    private async Task PasteAiReference(List<AiReferenceItem>? references)
    {
        if (references == null || references.Count >= AiReferenceEditor.Capacity) return;
        try
        {
            bool added;
            if (await ExternalClipboardBitmap() is { } bitmap)
            {
                using (bitmap)
                {
                    using var stream = new MemoryStream();
                    bitmap.Save(stream, PngBitmapEncoderOptions.Default);
                    stream.Position = 0;
                    added = AddAiReference(references, ImageFiles.Load(stream, "clipboard"), "Clipboard image");
                }
            }
            else if (EditorSession.Clipboard is { } internalImage)
                added = AddAiReference(references, Pixels.Clone(internalImage.Pixels), "Clipboard image");
            else return;
            if (added) RefreshAiReferenceUi();
        }
        catch (Exception error) { ShowProblem("Couldn't paste the reference: " + error.Message); }
    }

    private Task PasteAiReferenceOrText(TextBox? textBox) => PasteAiReferenceOrText(textBox, ReferencesFor(session));

    private async Task PasteAiReferenceOrText(TextBox? textBox, List<AiReferenceItem>? references)
    {
        if (textBox == null || Clipboard == null) { await PasteAiReference(references); return; }
        try
        {
            var text = await Clipboard.TryGetTextAsync();
            if (string.IsNullOrEmpty(text)) { await PasteAiReference(references); return; }
            if (ReferenceEquals(textBox, aiFloatingPrompt) && !ReferenceEquals(references, ReferencesFor(session))) return;
            var current = textBox.Text ?? "";
            var start = Math.Min(textBox.SelectionStart, textBox.SelectionEnd);
            var end = Math.Max(textBox.SelectionStart, textBox.SelectionEnd);
            textBox.Text = current[..start] + text + current[end..];
            textBox.CaretIndex = start + text.Length;
        }
        catch { /* A clipboard that changed mid-paste is harmless. */ }
    }

    internal void EnableAiReferenceDrop(Control host)
    {
        DragDrop.SetAllowDrop(host, true);
        host.AddHandler(DragDrop.DropEvent, OnAiReferenceDrop);
        host.AddHandler(DragDrop.DragOverEvent, (sender, e) =>
        {
            var supported = e.DataTransfer.TryGetValue(LayersPanel.ReferenceDragFormat) != null || e.DataTransfer.TryGetFiles()?.Any() == true;
            if (!supported) return;
            var references = sender == aiDialogReferences?.Owner ? aiDialogReferenceItems : ReferencesFor(session);
            e.DragEffects = references is { Count: < AiReferenceEditor.Capacity } ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
    }

    private void OnAiReferenceDrop(object? sender, DragEventArgs e)
    {
        var inDialog = sender == aiDialogReferences?.Owner;
        var owner = inDialog ? aiDialogReferenceDocument : session;
        var references = inDialog ? aiDialogReferenceItems : ReferencesFor(owner);
        if (e.DataTransfer.TryGetValue(LayersPanel.ReferenceDragFormat) is { } id)
        {
            e.Handled = true;
            if (owner is { } source && layers.GetDraggedReference(id, source) is { } layer && !IsDragging &&
                !source.IsStroking && references is { Count: < AiReferenceEditor.Capacity })
                _ = AddAiLayerReference(source.Document, layer, references);
            return;
        }
        if (e.DataTransfer.TryGetFiles() is not { } files || !files.Any()) return;
        AddAiReferencePaths(references, files.Select(file => file.TryGetLocalPath()).OfType<string>());
        e.Handled = true;
    }

    private async Task AddAiLayerReference(Document document, Layer layer, List<AiReferenceItem>? references)
    {
        try
        {
            var snapshot = layer.Clone();
            snapshot.Visible = true;
            snapshot.Clipped = false;
            var bounds = SKRectI.Empty;
            foreach (var item in Document.Flatten([snapshot]))
                bounds = Composa.Model.Geometry.Union(bounds, Composa.Model.Geometry.RoundOut(item.VisibleBounds));
            if (bounds.IsEmpty) throw new InvalidOperationException("The layer has no image content.");
            var bytesPerPixel = document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4;
            if (!DocumentLimits.FitsSurface(bounds.Width, bounds.Height, bytesPerPixel))
                bounds = SKRectI.Intersect(bounds, document.Bounds);
            if (!DocumentLimits.FitsSurface(bounds.Width, bounds.Height, bytesPerPixel))
                throw new InvalidOperationException("The layer is too large to use as a reference.");
            var renderDocument = new Document(document.Width, document.Height) { Depth = document.Depth, Profile = document.Profile };
            var name = snapshot.Name;
            var pixels = await Task.Run(() => DocumentRenderer.RenderLayers(renderDocument, [snapshot], bounds));
            if (AddAiReference(references, pixels, name)) RefreshAiReferenceUi();
        }
        catch (Exception ex) { ShowProblem(ex.Message); }
    }

    private static void DisposeAiReferences(List<AiReferenceItem> references)
    {
        foreach (var reference in references) reference.Dispose();
        references.Clear();
    }

    private async Task InstallFirstRunModels(AiSetupWizard setup)
    {
        SettingsTransfer.Changed += UpdateStatus;
        try
        {
            if (!await setup.InstallAsync()) ShowProblem(SettingsTransfer.Status);
            else
            {
                modelDrafts.Clear();
                automaticModelDrafts.Clear();
                RefreshEditorModels();
                RefreshAiUi();
                RefreshObjectModelChoices();
            }
        }
        catch (Exception error) { ShowProblem(error.Message); }
        finally
        {
            SettingsTransfer.Changed -= UpdateStatus;
            UpdateStatus();
        }
    }

    private void WarmNanoBananaConnections(bool comfy)
    {
        if (!settings.ExternalModelsEnabled) return;
        var configured = DirectImageGenerator.From(settings) with { Route = ImageGenerationRoute.DirectApi };
        var generators = DirectImageGenerator.Operations.Where(GeminiImageProfile.IsSpecialOperation)
            .Select(task => DirectImageGenerator.For(settings, task)).Append(configured)
            .Where(generator => generator.IsNanoBanana3).DistinctBy(generator => generator.Model).ToArray();
        _ = aiTasks.WarmNanoBananaConnectionsAsync(generators, comfy);
    }

    internal async Task ShowAiSettings(int page = 6, string? field = null, AiTaskKind? operation = null,
        bool firstRun = false, Action? firstRunBack = null)
    {
        try
        {
            var previousServer = settings.ComfyServerUrl;
            if (firstRun)
            {
                var setup = new AiSetupWizard(settings, aiTasks, firstRunBack);
                if (Settings.Persist) await setup.ReadInstallationAsync();
                if (!await setup.CreateWindow(this).Ask(this)) return;
                settings.Save();
                _ = InstallFirstRunModels(setup);
            }
            else if (!await AiDialogs.SettingsDialog(this, settings, aiTasks, page, field, operation)) return;
            dock.SetTabbed(settings.TabbedPanels);
            aiTasks.ConnectionTimeoutSeconds = settings.ComfyConnectionTimeoutSeconds;
            aiTasks.SelectedEngine = aiTasks.Engines.Find(settings.AiEngineId);
            modelDrafts.Clear();
            automaticModelDrafts.Clear();
            RefreshEditorModels();
            RefreshAiUi();
            RefreshObjectModelChoices();
            var discoverComfy = Settings.Persist && previousServer != settings.ComfyServerUrl &&
                aiTasks.ConnectionState == ComfyConnectionState.Disconnected;
            WarmNanoBananaConnections(comfy: !discoverComfy);
            if (discoverComfy)
            {
                try { await aiTasks.TestConnectionAsync(); }
                catch (Exception error) when (error is InvalidOperationException or FormatException) { }
            }
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private async Task ShowAiAdvanced()
    {
        var previous = aiTasks.SelectedEngine;
        var task = editorInToolbar || DockEditorVisible || session?.Selection != null ? EditorTask : AiTaskKind.ImageEdit;
        if (DirectImageFor(task) is { } direct)
        {
            await AiDialogs.Advanced(this, settings, task: task, initialProfile: AiOptions(task) with { AlignPixels = settings.AiAlignMaskedEdits },
                acceptDraft: profile =>
                {
                    settings.SetOperation(direct.Id, task, profile);
                    if (profile.AlignPixels is { } align) settings.AiAlignMaskedEdits = align;
                    settings.Save();
                }, showImageSize: direct.SupportsCustomSize, directEngine: direct.PromptProfile());
            RefreshAiUi();
            return;
        }
        aiTasks.SelectedEngine = PanelEngine(task);
        try { await AiDialogs.Advanced(this, settings, aiTasks, task, useAssigned: PanelUsesAssignedWorkflow(task)); }
        finally { aiTasks.SelectedEngine = previous; RefreshEditorModels(); RefreshAiUi(); }
    }

    private async Task EditLayerTags(Composa.Model.Layer layer)
    {
        if (session == null) return;
        if (await AiDialogs.LayerTags(this, layer, settings) is { } tags) session.SetLayerTags(layer, tags);
    }

    private async Task RunAi(AiTaskKind task, string initialPrompt = "", bool useInlinePrompt = false, SKRectI? selectionRegion = null, SelectionMode selectionOperation = SelectionMode.Replace, int runCount = 1, SKPointI? selectionPoint = null, bool collectVariants = false, Guid? appendTo = null, Guid? sourceLayer = null,
        EditorSession? assistantSelectionTarget = null, CancellationToken cancellation = default)
    {
        if (task == AiTaskKind.GenerativeExpand) initialPrompt = "";
        ClearAiWarning();
        var target = assistantSelectionTarget ?? session;
        var references = ReferencesFor(target) ?? [];
        var modelTask = ImageOperationModels.ModelTask(task);
        var chosenModel = modelDrafts.GetValueOrDefault(modelTask);
        var panelEngine = PanelEngine(task);
        var useAssigned = PanelUsesAssignedWorkflow(task);
        var direct = DirectImageFor(task);
        var availability = AiAvailability(task, target);
        if (!availability.Available)
        {
            var reason = availability.Reason ?? "This AI task is unavailable.";
            if (assistantSelectionTarget != null) throw new InvalidOperationException(reason);
            AiFailed(reason);
            if (GeminiImageProfile.IsSpecialOperation(task))
                await Prompts.Alert(this, "AI operation unavailable", reason);
            return;
        }
        if (aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running)
        {
            const string message = "Another AI operation is already running.";
            if (assistantSelectionTarget != null) throw new InvalidOperationException(message);
            AiFailed(message);
            return;
        }
        if (task == AiTaskKind.Upscale && session is { } upscaleSession)
        {
            var area = upscaleSession.Selection == null ? upscaleSession.Document.Bounds : SelectionMask.Bounds(upscaleSession.Selection);
            var models = PanelModels(task).Where(model => model.Available).ToArray();
            if (await AiDialogs.Upscale(this, settings, area.Width, area.Height, upscaleSession.Selection != null,
                PanelChoice(task), models) is not { } selected || session != target ||
                aiTasks.Operation?.Status is AiOperationStatus.Queued or AiOperationStatus.Running) return;
            chosenModel = modelDrafts[modelTask] = selected;
            automaticModelDrafts.Remove(modelTask);
            panelEngine = selected.Engine;
            direct = selected.Direct;
            useAssigned = selected.AssignedWorkflow;
            RefreshEditorModels();
        }
        var aspect = assistantSelectionTarget is { } subject ? (subject.Document.Width, subject.Document.Height) : AiAspect(task);
        var profile = AiOptions(task, panelEngine);
        var localFrame = settings.AiAlignMaskedEdits && AiGenerationControls.SupportsAlignment(task)
            && PixelPerfectFrame.UsesLocalFrame(panelEngine?.Id);
        var fallback = profile.OriginalSize
            ? localFrame || task is AiTaskKind.Upscale or AiTaskKind.ObjectSelection or AiTaskKind.SelectSubject ? aspect : AiDimensions.OriginalGenerationSize(aspect.Width, aspect.Height)
            : AiDimensions.FromMegapixels(profile.Megapixels, aspect.Width, aspect.Height);
        AiPromptResult? options = null;
        if (useInlinePrompt || task == AiTaskKind.RemoveObject && session?.Selection != null || task is AiTaskKind.GenerativeExpand or AiTaskKind.SelectSubject or AiTaskKind.ObjectSelection or AiTaskKind.Upscale or AiTaskKind.DecomposeImage)
            options = new(initialPrompt, fallback.Width, fallback.Height, profile.Seed, Variants: runCount);
        else
        {
            var host = new StackPanel { Name = "AiDialogReferences" };
            aiDialogReferenceTask = task;
            aiDialogReferenceDocument = target;
            aiDialogReferenceItems = references;
            aiDialogReferences = new AiReferenceEditor(host, () => references.Count,
                text => PasteAiReferenceOrText(text, references),
                () => PickAiReferences(references, TopLevel.GetTopLevel(host) as Window ?? this),
                () => AiImageMentions(task, references.Count));
            BuildAiReferenceUi(host, task, target, references);
            var startingPrompt = initialPrompt.Length == 0 ? DocumentAiPrompt(target, task) : initialPrompt;
            try { options = await AiDialogs.Prompt(this, task, settings, aspect.Width, aspect.Height, startingPrompt, aiTasks, references.Count,
                session?.Selection != null && !(task == AiTaskKind.GenerativeExpand && session.Tool == Tool.Crop), aiDialogReferences,
                session?.Document.Bounds, session?.Selection is { } selected ? AutomaticAiMask.ContourBounds(selected) : null,
                chosenModel?.Engine.Id, direct?.PromptProfile(), direct?.SupportsCustomSize ?? true,
                rememberPrompt: draft => RememberDocumentAiPrompt(target, task, draft)); }
            finally
            {
                aiDialogReferences = null;
                aiDialogReferenceDocument = null;
                aiDialogReferenceItems = null;
                if (target == null && options == null) DisposeAiReferences(references);
            }
            if (presentedTask == task && ReferenceEquals(presentedPromptDocument, target)
                && settings.RememberAiPrompts && DocumentAiPrompt(target, task) != (aiFloatingPrompt.Text ?? ""))
                aiFloatingPrompt.Text = DocumentAiPrompt(target, task);
        }
        RefreshAiUi();
        if (options == null) return;
        if (target != null && !sessions.Contains(target))
        {
            if (assistantSelectionTarget != null) throw new OperationCanceledException("The selection document was closed.");
            return;
        }
        if (target == null)
        {
            if (task != AiTaskKind.GenerateImage) return;
            target = EditorSession.NewCanvas(options.Width, options.Height);
            documentAiReferences.Add(target, references);
            AddSession(target);
            RememberDocumentAiPrompt(target, task, options.Prompt);
            if (presentedTask == task && ReferenceEquals(presentedPromptDocument, target))
                aiFloatingPrompt.Text = DocumentAiPrompt(target, task);
        }
        var seed = options.Seed < 0 ? Random.Shared.NextInt64(long.MaxValue) : options.Seed;
        var engine = direct?.PromptProfile() ?? (options.EngineId == null ? panelEngine : aiTasks.EngineFor(task, options.EngineId));
        if (direct == null && options.EngineId != null && engine != null && engine.Id != panelEngine?.Id)
        {
            chosenModel = aiTasks.Engines.ModelFor(engine, task, settings.ComfyModelsFor(settings.ComfyServerUrl));
            automaticModelDrafts.Remove(modelTask);
            modelDrafts[modelTask] = chosenModel;
            useAssigned = false;
            RefreshEditorModels();
        }
        profile = AiOptions(task, engine);
        try
        {
            var values = new Dictionary<string, object?>
            {
                ["apiQuality"] = profile.ApiQuality,
                ["apiSize"] = "Custom", ["imageOriginalSize"] = profile.OriginalSize,
                [NanoBanana.ThinkingSetting] = profile.NanoBananaThinkingLevel, [NanoBanana.MaskModeSetting] = profile.NanoBananaMaskMode,
                [GeminiImageProfile.BackgroundSetting] = profile.NanoBananaBackground,
                [GeminiImageProfile.WebSearchSetting] = profile.GeminiWebSearch,
                [GeminiImageProfile.ImageSearchSetting] = profile.GeminiImageSearch
            };
            if (aiTasks.ActiveWorkflow(task, engine, useAssigned) != null)
            {
                if (profile.WorkflowSteps is { } steps) values["steps"] = steps;
                if (profile.WorkflowSampler is { } sampler) values["sampler"] = sampler;
            }
            var targetSession = target!;
            var cropAtStart = ReferenceEquals(session, targetSession) && targetSession.Tool == Tool.Crop ? canvas.CropRect : null;
            var referenceImages = aiTasks.SupportsReferenceImages(task, engine, useAssigned)
                ? references.Select(item => item.Pixels).ToArray() : [];
            var delivery = settings.RegionMode(direct == null ? engine?.Id ?? "" : ImageOperationModels.DirectChoice(direct).SelectionKey);
            var regions = RegionPrompt.Supports(task) ? targetSession.Document.PromptRegions.Where(r => r.Enabled).ToArray() : [];
            // A blank canvas needs coordinates even in overlay mode. Do not revive hidden native roles.
            if (collectVariants && task == AiTaskKind.GenerateImage && delivery == RegionDelivery.Overlay)
            {
                delivery = RegionDelivery.Coordinates;
                regions = regions.Select(r => r with { IsText = false, Flux = null }).ToArray();
            }
            var request = new AiTaskRequest
            {
                Task = task, CollectVariants = collectVariants, AppendToVariants = appendTo, VariantSourceLayer = sourceLayer,
                Regions = regions,
                RegionDelivery = delivery,
                Scene=profile.Scene.Normalized(),
                AlignMaskedEdits = !AiGenerationControls.SupportsAlignment(task) || settings.AiAlignMaskedEdits,
                EngineId = engine?.Id,
                UseAssignedWorkflow = useAssigned,
                ModelFileOverrides = chosenModel is { FileSlot: { } slot } model
                    ? new Dictionary<string, string> { [slot.Key] = model.Identifier } : null,
                SelectionRegion = selectionRegion, SelectionOperation = selectionOperation, SelectionPoint = selectionPoint,
                Prompt = task == AiTaskKind.GenerativeExpand ? AiPromptDefaults.Expand
                    : AiPromptField.ForModel(options.Prompt, AiImageMention.FirstReference(task), referenceImages.Length),
                ExpansionMode = profile.ExpansionMode,
                ExpansionMinimumSide = profile.ExpansionMode == AiExpansionMode.WholeImage ? profile.WholeExpansionMinimumSide : profile.ExpansionMinimumSide,
                ReferenceImages = referenceImages,
                ReferenceKeys = references.Select(item => item.Key).ToArray(),
                ReferenceMegapixels = settings.AiReferenceMegapixels,
                ExpansionBounds = task == AiTaskKind.GenerativeExpand && cropAtStart is { } crop
                    ? new SKRectI((int)Math.Floor(crop.Left), (int)Math.Floor(crop.Top), (int)Math.Ceiling(crop.Right), (int)Math.Ceiling(crop.Bottom)) : null,
                Settings = new AiGenerationSettings
                {
                    Width = options.Width, Height = options.Height, Seed = seed,
                    Variants = Math.Clamp(options.Variants, 1, 3), VariantMode = settings.AiVariantMode,
                    Loras = profile.ActiveLoras(engine),
                    IdeogramMagicPrompt = profile.IdeogramMagicPrompt,
                    UpscaleLayerOnly = profile.UpscaleLayerOnly,
                    UpscaleFactor = profile.UpscaleFactor == 4 ? 4 : 2,
                    Values = values
                }
            };
            bool TargetAvailable() => sessions.Contains(targetSession);
            bool ExpansionFrameUnchanged() => !ReferenceEquals(session, targetSession) ||
                (targetSession.Tool == Tool.Crop && !IsDragging && canvas.CropRect == cropAtStart);
            var editor = new EditorCommandService(targetSession);
            var canvasExpanded = direct != null
                ? await aiTasks.RunDirectImageAsync(editor, direct, request, TargetAvailable, cancellation, ExpansionFrameUnchanged,
                    allowTransaction: assistantSelectionTarget != null)
                : await aiTasks.RunAsync(editor, request, TargetAvailable, cancellation, ExpansionFrameUnchanged,
                    allowTransaction: assistantSelectionTarget != null);
            if (task == AiTaskKind.GenerateImage && direct == null && engine?.Binding(AiTaskKind.ImageEdit) != null &&
                modelDrafts.ContainsKey(task) && !modelDrafts.ContainsKey(AiTaskKind.ImageEdit))
            {
                modelDrafts[AiTaskKind.ImageEdit] = aiTasks.Engines.ModelFor(engine, AiTaskKind.ImageEdit, settings.ComfyModelsFor(settings.ComfyServerUrl));
                RefreshEditorModels();
            }
            if (canvasExpanded && ReferenceEquals(session, targetSession) && targetSession.Tool == Tool.Crop)
                canvas.ResetCropToCanvas();
        }
        catch (AiArtboardChangedException error) when (assistantSelectionTarget == null) { if (target == session) AiFailed(error.Message); }
        catch (OperationCanceledException) when (assistantSelectionTarget == null) { }
        catch (AiOperationUnavailableException error) when (assistantSelectionTarget == null)
        {
            if (target != session) return;
            AiFailed(error.Message);
            await Prompts.Alert(this, "AI operation unavailable", error.Message);
        }
        catch (Exception error) when (assistantSelectionTarget == null) { if (target == session) AiFailed(error.Message); }
    }

    private void AiFailed(string message)
    {
        ClearAiWarning();
        aiWarning = message;
        UpdateStatus();
        RefreshAiUi();
        aiWarningTimer = DispatcherTimer.RunOnce(() =>
        {
            ClearAiWarning();
            RefreshAiUi();
        }, TimeSpan.FromSeconds(6));
    }

    private void ClearAiWarning()
    {
        aiWarningTimer?.Dispose();
        aiWarningTimer = null;
        if (aiWarning == null) return;
        aiWarning = null;
        UpdateStatus();
    }

    private bool UsesFullNanoBananaFrame(AiTaskKind task) => task == AiTaskKind.GenerativeFill && DirectImageFor(task) == null
        && PanelEngine(task) is { ApiModel: NanoBanana.Model3 } engine
        && aiTasks.ActiveWorkflow(task, engine, PanelUsesAssignedWorkflow(task)) == null
        && AiOptions(task, engine).NanoBananaMaskMode == NanoBanana.FullImage;

    private (int Width, int Height) AiAspect(AiTaskKind task)
    {
        if(task is AiTaskKind.MatchToScene or AiTaskKind.Harmonize or AiTaskKind.Relight or AiTaskKind.ChangeBackground && session!=null)
            return (session.Document.Width,session.Document.Height);
        if (task == AiTaskKind.GenerativeExpand && session?.Tool == Tool.Crop && canvas.CropRect is { Width: > 0, Height: > 0 } crop)
            return (Math.Max(1, (int)Math.Round(crop.Width)), Math.Max(1, (int)Math.Round(crop.Height)));
        if (task is AiTaskKind.GenerativeFill or AiTaskKind.RemoveObject or AiTaskKind.Harmonize or AiTaskKind.Relight or AiTaskKind.GenerativeExpand
            && session?.Selection is { } selection && AutomaticAiMask.ContourBounds(selection) is { IsEmpty: false } bounds)
        {
            var context = UsesFullNanoBananaFrame(task) ? session.Document.Bounds
                : AutomaticAiMask.Geometry(bounds, session.Document.Bounds, settings.AiSelectionContextPercent).Bounds;
            return (context.Width, context.Height);
        }
        return session == null ? AiDimensions.FromMegapixels(settings.AiMegapixels, 1, 1) : (session.Document.Width, session.Document.Height);
    }

    private static bool IsEmpty(SKBitmap bitmap) => bitmap.GetPixelSpan().IndexOfAnyExcept((byte)0) < 0;
}
