namespace Composa.App;

public sealed partial class MainWindow
{
    private static readonly DockPanelState DefaultResourcePlacement = new(Visible: false, Height: 285, Column: 1, Standalone: true);

    internal EditorSetup ReadEditorSetup() => new(settings.Theme,
        dock.Section("Layers").State.Compact ? EditorLayoutPreset.Compact :
        dock.Section("Layers").State.Left ? EditorLayoutPreset.Modern : EditorLayoutPreset.Classic,
        generationSection.State.Visible ? AiPanelPlacement.Sidebar : settings.AiToolbar ? AiPanelPlacement.Toolbar : AiPanelPlacement.UnderSelection);

    internal void ApplyEditorArrangement(EditorLayoutPreset? layout, AiPanelPlacement? aiPanel, bool firstArrangement = false)
    {
        if (aiPanel.HasValue) settings.AiToolbar = aiPanel == AiPanelPlacement.Toolbar;
        if (layout is null)
        {
            if (aiPanel is { } placement)
            {
                dock.SetVisible(generationSection, placement == AiPanelPlacement.Sidebar);
                if (placement == AiPanelPlacement.Sidebar) dock.Activate(generationSection);
            }
            RefreshAiUi();
            PlaceTools(settings.ToolsPosition);
            RebuildOptions();
            return;
        }

        bool sideAi = (aiPanel ?? ReadEditorSetup().AiPanel) == AiPanelPlacement.Sidebar;
        ApplyWorkspace(BuiltinLayout(layout.Value, sideAi, firstArrangement ? null : dock.CaptureLayout())
            with { CanvasOnly = settings.CanvasOnly, TabbedPanels = settings.TabbedPanels });
    }

    internal const EditorLayoutPreset DefaultPreset = EditorLayoutPreset.Modern;

    internal static WorkspaceLayout BuiltinLayout(EditorLayoutPreset layout, bool sideAi = false,
        Dictionary<string, DockPanelState>? existing = null)
    {
        bool modern = layout == EditorLayoutPreset.Modern;
        bool compact = layout == EditorLayoutPreset.Compact;
        var tabs = modern ? Guid.NewGuid() : (Guid?)null;
        var panels = existing ?? new Dictionary<string, DockPanelState>();
        panels["Layers"] = new(Height: 420, Left: modern || compact, Order: -4, TabGroup: tabs, ActiveTab: modern, Compact: compact);
        panels["Resources"] = modern
            ? new(Height: 420, Left: true, Order: -3, TabGroup: tabs)
            : DefaultResourcePlacement;
        panels["Properties"] = new(Height: 320, Order: -2, Standalone: true, AutoHeight: layout == EditorLayoutPreset.Classic);
        panels["AI Generation"] = new(Visible: sideAi, Height: 198, Order: -1, Standalone: true, IconOnly: sideAi);
        if (compact) panels["Resources"] = new(Height: 285, Standalone: true, IconOnly: true);
        if (existing == null)
        {
            panels["History"] = new(Visible: false);
            panels["Channels"] = new(Visible: false, Height: 250);
            panels["Navigator"] = new(Visible: false);
            panels["Document Info"] = new(Height: 26, Order: int.MaxValue, Standalone: true);
        }
        return new(panels, false, false, modern || compact ? "Bottom" : "Left");
    }

    internal WorkspaceLayout CaptureWorkspace() => new(dock.CaptureLayout(), settings.CanvasOnly, dock.Tabbed, settings.ToolsPosition);
    internal void ApplyWorkspace(WorkspaceLayout layout)
    {
        canvas.PreserveFitForWorkspaceChange();
        dock.SetTabbed(layout.TabbedPanels);
        settings.TabbedPanels = layout.TabbedPanels;
        var panels = new Dictionary<string, DockPanelState>(layout.Panels ?? []);
        if (settings.AiToolbar) panels.Remove("AI Generation");
        panels.TryAdd("AI Generation", new(false, false, 164));
        panels.TryAdd("Properties", new DockPanelState(Height: 232));
        panels.TryAdd("Layers", new DockPanelState(Height: 285));
        panels.TryAdd("Resources", DefaultResourcePlacement);
        foreach (var title in new[] { "History", "Channels", "Navigator" })
            if (!panels.ContainsKey(title)) panels[title] = new DockPanelState(Visible: title == "History");
        dock.RestoreLayout(panels, persist: false);
        settings.Dock = dock.CaptureLayout();
        PlaceTools(layout.ToolsPosition);
        RefreshAiUi();
        settings.Save();
        SetCanvasOnly(layout.CanvasOnly);
        RebuildOptions();
        RefreshMenuState();
    }
}
