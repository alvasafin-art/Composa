using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.AI;
using Composa.App.AI;
using Composa.App.Controls;
using Composa.Rendering;
using Composa.Editing;

namespace Composa.App;

public sealed partial class MainWindow
{
    private readonly DockSection generationSection;
    private readonly List<(Control Editor, Border Floating, Border Docked)> generationSlots = [];
    private readonly TextBlock dockOperationName = Ui.Label("", weight: FontWeight.SemiBold);
    private Button dockOperation = null!;
    private Control? dockAiEditor;
    private bool editorInDock, editorInToolbar;
    private AiTaskKind automaticDockTask = AiTaskKind.GenerateImage;
    private AiTaskKind? manualDockTask;
    private EditorSession? floatingTaskSession;
    private AiTaskKind? manualFloatingTask;
    private AiTaskKind EditorTask => editorInToolbar && session != null ? ToolbarState.Task ?? automaticDockTask
        : editorInDock ? manualDockTask ?? automaticDockTask
        : manualFloatingTask ?? (session?.Selection == null && session?.Document.PromptRegions.Count > 0
            ? AiTaskKind.ImageEdit : AiTaskKind.GenerativeFill);
    // The icon minimizes the existing editor. Keep its controls in their slots while it is closed.
    private bool DockEditorVisible => session != null && !settings.CanvasOnly &&
        (dock.Presents(generationSection) || dock.IsMinimized(generationSection));
    private readonly Dictionary<(EditorSession Document, AiTaskKind Task), string> documentAiPrompts = [];
    private EditorSession? presentedPromptDocument;
    private AiTaskKind? presentedTask;

    private string DocumentAiPrompt(EditorSession? owner, AiTaskKind task) =>
        settings.RememberAiPrompts && owner != null ? documentAiPrompts.GetValueOrDefault((owner, task)) ?? "" : "";

    private void RememberDocumentAiPrompt(EditorSession? owner, AiTaskKind task, string prompt)
    {
        if (!settings.RememberAiPrompts || owner == null || !sessions.Contains(owner)) return;
        if (prompt.Length == 0) documentAiPrompts.Remove((owner, task));
        else documentAiPrompts[(owner, task)] = prompt;
    }

    private static string DockTaskName(AiTaskKind task) => task switch
    {
        AiTaskKind.GenerativeFill => "Gen Fill",
        AiTaskKind.GenerativeExpand => "Gen Expand",
        AiTaskKind.ImageEdit => "Edit Image",
        _ => task.DisplayName()
    };

    // All three presentations host the very same editor. This preserves the text selection,
    // undo buffer, ordered reference thumbnails and per-operation controls on a handoff.
    private Border DockSlot(Control editor)
    {
        var parent = (Panel)editor.Parent!;
        var floating = new Border();
        var docked = new Border();
        parent.Children[parent.Children.IndexOf(editor)] = floating;
        floating.Child = editor;
        floating.Bind(IsVisibleProperty, editor.GetObservable(IsVisibleProperty));
        docked.Bind(IsVisibleProperty, editor.GetObservable(IsVisibleProperty));
        generationSlots.Add((editor, floating, docked));
        return docked;
    }

    private Control BuildGenerationDock()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        PopulateDockOperations(menu);
        dockOperation = new Button { Flyout = menu };
        dockOperation.Name = "AiDockOperation";
        dockOperationName.FontSize = 14;
        dockOperation.Classes.Add("operation-heading");
        dockOperationName.TextTrimming = TextTrimming.CharacterEllipsis;
        dockOperationName.VerticalAlignment = VerticalAlignment.Center;
        dockOperation.Content = PaintLayout.Columns("*,Auto", 7, dockOperationName, Ui.DropArrow(Palette.Weak));
        dockOperation.Classes.Add("flat");
        dockOperation.Classes.Add("ai-panel-control");
        dockOperation.MinWidth = 0;
        dockOperation.Padding = new Thickness(4, 0, 8, 0);
        dockOperation.Height = 30;
        dockOperation.HorizontalAlignment = HorizontalAlignment.Left;
        Locale.Tip(dockOperation, "Choose AI operation");
        AttachPanelDrag(dockOperation, "AI Generation");
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(DockSlot(aiPriceBadge));
        AddAt(header, Ui.Row(0, DockSlot(aiHeaderReference!), DockSlot(aiEnhance), DockSlot(aiPixelAlignment), DockSlot(aiAdvanced)), 1);
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5 };
        actions.Children.Add(DockSlot(aiEngineCombo!));
        AddAt(actions, DockSlot(aiFloatingActions!), 1);
        var connect = DockSlot(aiConnectModels);
        Grid.SetColumnSpan(connect, 2);
        actions.Children.Add(connect);
        var body = Ui.Column(AiGenerationControls.EditorSpacing, header, DockSlot(aiFloatingPrompt), DockSlot(promptRegionList), actions, DockSlot(aiWorkflowLink),
            DockSlot(aiReferenceHost), DockSlot(aiFloatingVariants));
        body.Margin = new Thickness(AiGenerationControls.EditorSpacing);
        var view = new ScrollViewer { Name = "AiGenerationDock", Content = body, Background = Palette.Panel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dockAiEditor = view;
        BuildAiComposer();
        EnableAiReferenceDrop(view);
        aiFloatingPrompt.TextChanging += (_, _) =>
        {
            if (presentedTask is { } task) RememberDocumentAiPrompt(presentedPromptDocument, task, aiFloatingPrompt.Text ?? "");
        };
        aiFloatingPrompt.TextChanged += (_, _) =>
        {
            if (editorInToolbar || editorInDock && EditorTask == AiTaskKind.GenerateImage) RefreshAiFloatingUi();
        };
        return view;
    }

    private void RefreshGenerationDock()
    {
        if (!settings.RememberAiPrompts) documentAiPrompts.Clear();
        var useDock = DockEditorVisible;
        var useToolbar = ToolbarAiMode && session != null;
        var placementChanged = useDock != editorInDock || useToolbar != editorInToolbar;
        if (placementChanged)
        {
            foreach (var (editor, floating, docked) in generationSlots)
            {
                var source = editorInToolbar ? toolbarSlots[editor] : editorInDock ? docked : floating;
                var destination = useToolbar ? toolbarSlots[editor] : useDock ? docked : floating;
                source.Child = null;
                destination.Child = editor;
            }
            editorInToolbar = useToolbar;
            editorInDock = useDock;
            aiEngineCombo!.MaxWidth = double.PositiveInfinity;
            aiEngineCombo.Width = useDock || useToolbar ? double.NaN : AiGenerationControls.ModelPickerWidth;
            aiEngineCombo.HorizontalAlignment = useDock ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        }
        if ((useDock || useToolbar) && !session!.IsStroking && !session.IsPaintingSelection)
        {
            var automatic = session.Selection != null ? AiTaskKind.GenerativeFill :
                session.Document.AllLayers().Any(layer => layer.IsLive || layer.Pixels is { } pixels && Pixels.HasVisiblePixel(pixels))
                    ? AiTaskKind.ImageEdit : AiTaskKind.GenerateImage;
            if (useToolbar && ToolbarState.HasSelection != (session.Selection != null))
            {
                ToolbarState.HasSelection = session.Selection != null;
                if (ToolbarState.Task is AiTaskKind.GenerativeFill or AiTaskKind.ImageEdit) ToolbarState.Task = null;
            }
            if (automatic != automaticDockTask)
            {
                automaticDockTask = automatic;
                manualDockTask = null;
            }
        }
        if (session?.Selection == null || !ReferenceEquals(floatingTaskSession, session))
        {
            manualFloatingTask = null;
            floatingTaskSession = session?.Selection == null ? null : session;
        }
        var task = EditorTask;
        if (presentedTask == task && ReferenceEquals(presentedPromptDocument, session))
        {
            if (placementChanged) RefreshEditorModels();
            return;
        }
        presentedTask = task;
        presentedPromptDocument = session;
        RefreshPanelReferences();
        aiFloatingPrompt.Text = DocumentAiPrompt(session, task);
        dockOperationName.Text = Locale.T(DockTaskName(task));
        ToolTip.SetTip(aiFloatingMore!, $"{Locale.T("More AI operations")} · {Locale.T(task.DisplayName())}");
        AutomationProperties.SetName(dockOperation, Locale.Message("Choose AI operation · " + dockOperationName.Text));
        aiFloatingPrompt.PlaceholderText = Locale.T(task switch
        {
            AiTaskKind.GenerateImage => "Describe the image you want to create…",
            AiTaskKind.ChangeBackground => "Describe the background, surface and lighting",
            _ => "Describe the edit…"
        });
        RefreshEditorModels();
    }

    private void PopulateDockOperations(MenuFlyout menu)
    {
        foreach (var task in AiGenerationControls.VisibleOperations)
        {
            var item = new MenuItem { Header = Locale.T(DockTaskName(task)), ToggleType = MenuItemToggleType.Radio };
            ToolTip.SetShowOnDisabled(item, true);
            // Avalonia's presenter snapshots the items before Opening. Only update their state here.
            menu.Opening += (_, _) =>
            {
                var availability = AiAvailability(task);
                item.IsEnabled = HasPanelModels(task) && (GeminiImageProfile.IsLayered(task) || task == AiTaskKind.Upscale && HasGeminiUpscale()
                    ? CanChooseAiOperation(task) : CanRunAi(task));
                item.IsChecked = EditorTask == task;
                Locale.Tip(item, availability.Reason);
            };
            item.Click += (_, _) => ChooseAiOperation(task, fromModelPanel: true);
            menu.Items.Add(item);
        }
    }
}
