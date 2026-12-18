using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.AI;
using Composa.Model;
using Composa.Painting;
using Composa.Selections;
using SkiaSharp;
using TextAlignment = Composa.Model.TextAlignment;

namespace Composa.App;

public sealed partial class MainWindow
{
    private IBrush PaintSwatchBrush(EditorSession target, uint color, VectorGradient? gradient)
    {
        var solid = new SKColor(color);
        if (gradient == null) return new SolidColorBrush(solid.ToDisplay(target.Document.Profile, DisplayProfile));
        GradientBrush brush = gradient.Angular ? new ConicGradientBrush() : gradient.Radial ? new RadialGradientBrush() :
            new LinearGradientBrush { StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative), EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative) };
        brush.Opacity = solid.Alpha / 255.0;
        foreach (var stop in gradient.Ramp.Colors.Select(x => x.Position).Concat(gradient.Ramp.Opacities.Select(x => x.Position)).Distinct().Order())
            brush.GradientStops.Add(new GradientStop(gradient.Ramp.Sample(stop).ToDisplay(target.Document.Profile, DisplayProfile), stop));
        return brush;
    }

    private static ShapeKind? InspectorShapeKind(ShapeStyle? style) => style?.IsRectangle() == true ? ShapeKind.Rectangle : style?.Kind;
    private Action? refreshTransformFields;
    private ObjectGeometry? moveCoordinates;
    private bool constrainObjectSize = true;
    private bool transformRefreshPending;
    private sealed class OptionsTarget(Guid? layerId)
    {
        public Guid? LayerId = layerId;
    }

    private OptionsTarget optionsTarget = new(null);
    private OptionsTarget transformTarget = new(null);
    private Action? refreshToolOptions;
    private Action? refreshPropertyOptions;
    private OptionsPresentation optionsPresentation;
    private LayoutInspector optionsLayoutInspector => optionsPresentation.Layout;

    private readonly record struct OptionsPresentation(Tool Tool, Guid? Board, LayerKind? Kind, ShapeKind? Shape,
        SceneDepthKind? Depth, bool HasPixels, bool IsLive, bool HasText, bool HasTextPath, bool HasGradient,
        bool Warp, bool EditingText, bool LayerMask, bool Mask, bool Channel, bool Component, bool IndependentMask,
        bool MoveDimensions, LayoutInspector Layout, LayoutDirection? ParentDirection, bool ImageFrame,
        bool ReplaceImage, bool SharedText, bool SharedShape, bool SharedShapeStroke, bool SharedShapeHasLine, bool SharedLocked,
        int SelectionCount, bool Locked, bool SmartObject, bool SmartMask, string? Alpha, RgbChannels Components,
        bool VectorMask, (bool Shape, bool Mask, bool FirstMask) PathOperations,
        Layer? DetailLayer, LayerEffectKind? Effect, int EffectIndex, Guid? Blending);

    private OptionsPresentation DescribeOptions(EditorSession editor)
    {
        var layer = editor.ActiveLayer;
        var layout = LayoutInspectorFor(editor);
        if (editor.SelectedEffect != null || editor.SelectedFilterBlending != null)
        {
            if (layer == null || editor.Document.SelectedLayerIds.Count != 1 || editor.IsEditingMask ||
                editor.IsEditingChannel || editor.IsEditingText || editor.WarpEdit != null ||
                editor.SelectedEffect is { } effect && (effect.LayerId != layer.Id || layer.Effects?.Instance(effect.Kind, editor.SelectedEffectIndex) == null) ||
                editor.SelectedFilterBlending is { } blend && (blend.LayerId != layer.Id || !layer.SmartFilters.Any(f => f.Id == blend.FilterId)))
                editor.ClearLayerDetail();
        }
        bool sharedText = false, sharedShape = false, sharedShapeStroke = false, sharedShapeHasLine = false, sharedLocked = false;
        if ((layer?.Text != null || layer?.Shape != null) && editor.Document.SelectedLayerIds.Count > 1 &&
            !editor.IsEditingMask && !editor.IsEditingComponent && !editor.IsEditingText && layout != LayoutInspector.Preview)
        {
            var selected = editor.SelectedRoots();
            sharedText = layer.Text != null && selected.Count > 1 && selected.All(l => l.Text != null);
            sharedShape = layer.Shape != null && selected.Count > 1 && selected.All(l => l.Shape != null);
            sharedShapeStroke = sharedShape && selected.All(l => l.Shape!.Kind == layer.Shape!.Kind);
            sharedShapeHasLine = sharedShape && selected.Any(l => l.Shape!.Kind == ShapeKind.Line);
            sharedLocked = (sharedText || sharedShape) && selected.Any(editor.PixelsLocked);
        }
        return new(editor.Tool, editor.ActiveArtboard?.Id, layer?.Kind, InspectorShapeKind(layer?.Shape), layer?.SceneDepth?.Kind,
            HasPixels: layer?.Pixels != null, IsLive: layer?.IsLive == true, HasText: layer?.Text != null,
            HasTextPath: layer?.Text?.Path != null, HasGradient: layer?.PlacedGradient != null,
            Warp: editor.WarpEdit != null, EditingText: editor.IsEditingText, LayerMask: editor.EditingMask && layer?.Mask != null,
            Mask: editor.IsEditingMask, Channel: editor.IsEditingChannel, Component: editor.IsEditingComponent,
            IndependentMask: editor.IndependentMaskTarget != null, MoveDimensions: CanShowMoveDimensions(editor), Layout: layout,
            ParentDirection: layout == LayoutInspector.Child && layer != null ? editor.AutoLayoutParent(layer)?.AutoLayout?.Direction : null,
            ImageFrame: layout == LayoutInspector.Child && layer?.SupportsLayoutImageFrame == true,
            ReplaceImage: layout == LayoutInspector.Child && layer != null && editor.CanReplaceLayoutImage(layer),
            SharedText: sharedText, SharedShape: sharedShape, SharedShapeStroke: sharedShapeStroke,
            SharedShapeHasLine: sharedShapeHasLine, SharedLocked: sharedLocked,
            SelectionCount: editor.Document.SelectedLayerIds.Count, Locked: layer != null && (editor.SelectedEffect != null ? editor.IsLocked(layer) : editor.PixelsLocked(layer)),
            SmartObject: layer?.IsSmartObject == true, SmartMask: editor.IsEditingSmartFilterMask,
            Alpha: editor.EditingAlphaChannel, Components: editor.EditingRgbChannels,
            VectorMask: layer?.VectorMask != null, PathOperations: PathOperationState(editor),
            DetailLayer: editor.SelectedEffect != null || editor.SelectedFilterBlending != null ? layer : null,
            Effect: editor.SelectedEffect?.Kind, EffectIndex: editor.SelectedEffectIndex, Blending: editor.SelectedFilterBlending?.FilterId);
    }

    private bool CanRetargetProperties(OptionsPresentation state) =>
        state is { Kind: LayerKind.Raster, Shape: null, HasText: false, HasGradient: false, Mask: false, Channel: false,
            Warp: false, Layout: LayoutInspector.None } && upscaleChoice == null;

    private bool HasStandardOptions =>
        VisibleSceneModel == null && VisibleHarmonize == null && VisibleCamera == null && VisibleDepthEdit == null &&
        VisibleMockup == null;

    private bool CanKeepToolOptions(OptionsPresentation old, OptionsPresentation next, bool layerChanged)
    {
        if (!HasStandardOptions || old.Tool != next.Tool || old.Warp || next.Warp) return false;
        return next.Tool switch
        {
            Tool.Move => !old.Channel && !next.Channel && old.IndependentMask == next.IndependentMask &&
                old.HasGradient == next.HasGradient && (old.SelectionCount == 1) == (next.SelectionCount == 1) &&
                (old.Shape != null) == (next.Shape != null) && HasGeometry(old) == HasGeometry(next) &&
                (HasGeometry(next) || old.Kind == next.Kind) && (next.Shape == null || old.Mask == next.Mask),
            Tool.Shape or Tool.Text or Tool.VerticalText or Tool.TextOnPath => !layerChanged && old == next,
            _ => true
        };

        static bool HasGeometry(OptionsPresentation state) => state.HasPixels || state.IndependentMask;
    }

    private bool UpdateLayerOptions(bool refreshToolbar = true)
    {
        if (editingFilterProperties || session is not { } editor) return false;
        ClearStaleLayoutProposal();
        var presentation = DescribeOptions(editor);
        var id = editor.Document.ActiveLayerId;
        var boardChanged = presentation.Board != optionsPresentation.Board;
        var layerChanged = id != optionsTarget.LayerId || boardChanged;
        // Move's raster inspector resolves the current layer through its binding. A board change alone
        // leaves these controls compatible, even though the editable document was replaced.
        var retargetArtboard = editor.IsChangingArtboardFocus && presentation.Tool == Tool.Move && CanRetargetProperties(presentation) &&
            presentation with { Board = optionsPresentation.Board } == optionsPresentation;
        var presentationChanged = !retargetArtboard && presentation != optionsPresentation;
        // A local effect card can close on pointer-down over another inspector
        // control. Keep that control attached until its click has been delivered.
        if (!layerChanged && optionsPresentation.Effect != null && presentation.Effect == null &&
            optionsPresentation.DetailLayer == editor.ActiveLayer &&
            optionsPresentation with { Effect = null, DetailLayer = null, EffectIndex = presentation.EffectIndex } == presentation)
        {
            optionsPresentation = presentation;
            CloseInspectorPopup();
            refreshOptions?.Invoke();
            return false;
        }
        if ((presentationChanged || layerChanged) && !CanKeepToolOptions(optionsPresentation, presentation, layerChanged))
        {
            RebuildOptions(updateLayout: false);
            return true;
        }
        if (layerChanged || presentation.Blending != optionsPresentation.Blending)
            propertiesView.Offset = default;
        if (layerChanged)
        {
            // A partially typed coordinate belongs to the old layer. End the edit before rebinding.
            if (FocusManager?.GetFocusedElement() is Control focused &&
                focused.FindAncestorOfType<NumericUpDown>(includeSelf: true) is { } field &&
                (toolOptionsHost.IsVisualAncestorOf(field) || inspectorHost.IsVisualAncestorOf(field))) canvas.Focus();
            transformTarget.LayerId = id;
        }
        optionsPresentation = presentation;
        var rebuildProperties = presentationChanged || layerChanged && !CanRetargetProperties(presentation);
        if (rebuildProperties)
        {
            optionsTarget = new(id);
            refreshToolOptions?.Invoke();
            RebuildPropertyContent();
        }
        else
        {
            optionsTarget.LayerId = id;
            if (refreshToolbar) refreshOptions?.Invoke();
            else refreshPropertyOptions?.Invoke();
        }
        return rebuildProperties;
    }

    private void QueueTransformFields()
    {
        if (transformRefreshPending || refreshTransformFields == null) return;
        transformRefreshPending = true;
        RequestAnimationFrame(_ =>
        {
            transformRefreshPending = false;
            if (session?.Transform != null) refreshTransformFields?.Invoke();
        });
    }
    private Button? generativeExpandButton;

    private void RebuildPropertyContent()
    {
        if (editingFilterProperties) return;
        syncMockupProperties = null;
        syncDepthProperties = null;
        syncHarmonize = null;
        syncModel = null;
        syncCameraProperties = null;
        refreshOptions = null;
        var propertiesPanel = dock.Section("Properties");
        if (session == null || !propertiesPanel.State.Visible) propertiesView.Content = null;
        BuildObjectProperties();
        refreshPropertyOptions = refreshOptions;
        refreshOptions = refreshToolOptions + refreshPropertyOptions;
    }

    private readonly Canvas optionOverlay = new() { IsVisible = false };
    private WrapPanel optionSheet = null!;
    private Controls.ToolOptionsPanel? expandedOptions;

    private void CloseExtraOptions()
    {
        if (expandedOptions is not { } owner) return;
        expandedOptions = null;
        owner.Restore(optionSheet);
        optionOverlay.Children.Clear();
        optionOverlay.IsVisible = false;
    }

    private void ToggleOptions(Controls.ToolOptionsPanel owner)
    {
        if (expandedOptions != null) { CloseExtraOptions(); canvas.Focus(); return; }
        if (owner.More.TranslatePoint(new Point(owner.More.Bounds.Width, 0), optionOverlay) is not { } a) return;
        var y = optionsHost.TranslatePoint(new Point(0, optionsHost.Bounds.Height), optionOverlay)?.Y ?? a.Y + 36;
        var area = ((Control)optionOverlay.Parent!).Bounds.Size;
        var width = Math.Min(472, area.Width - 16);
        optionSheet = new WrapPanel { LineSpacing = 10, ItemSpacing = 6, Classes = { "options" } };
        var scroll = new ScrollViewer
        {
            Content = optionSheet, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(1, area.Height - y - 40)
        };
        var card = new Border
        {
            Name = "ExtraToolOptions", Padding = new Thickness(12), CornerRadius = Palette.MenuRadius,
            Background = Palette.Panel,
            BoxShadow = Palette.PopupShadow, Width = width, Child = scroll
        };
        expandedOptions = owner;
        owner.ShowExtra(optionSheet);
        optionOverlay.Children.Add(card);
        Avalonia.Controls.Canvas.SetLeft(card, Math.Clamp(a.X - width, 8, Math.Max(8, area.Width - width - 8)));
        Avalonia.Controls.Canvas.SetTop(card, y + 3);
        optionOverlay.IsVisible = true;
    }

    private void DismissOptions(object? sender, PointerPressedEventArgs e)
    {
        if (expandedOptions is not { } owner || finishColor != null || e.Source is not Visual source ||
            optionOverlay.IsVisualAncestorOf(source) || source == owner.More || owner.More.IsVisualAncestorOf(source)) return;
        CloseExtraOptions();
    }

    private Action? syncShapeColors;
    private Button? showProperties;

    private void RefreshPropertiesAccess()
    {
        if (showProperties == null) return;
        var properties = dock.Section("Properties");
        showProperties.IsVisible = !dock.Presents(properties) || properties.TemporarilyCollapsed;
        toolActions.IsVisible = toolActions.Children.Any(c => c.IsVisible);
    }

    private void InstallToolOptions(Control? control)
    {
        CloseExtraOptions();
        toolOptionsHost.Child = control;
        refreshToolOptions = refreshOptions;
        RebuildPropertyContent();
    }

    /// <summary>Rebuilds the bar under the tabs with the current tool's settings.</summary>
    private void RebuildOptions(bool updateLayout = true)
    {
        if (editingFilterProperties) return;
        syncCameraToolbar = null;
        refreshOptions = null;
        refreshTransformFields = null;
        moveCoordinates = null;
        showProperties = null;
        toolActions.Children.Clear();
        toolActions.IsVisible = false;
        syncShapeColors = null;
        optionsHost.Height = session == null || !HasStandardOptions ? double.NaN : 44;
        optionsHost.MinHeight = 40;
        ClearStaleLayoutProposal();
        optionsPresentation = session is { } current ? DescribeOptions(current) : default;
        var nextLayer = session?.Document.ActiveLayerId;
        if (nextLayer != optionsTarget.LayerId) propertiesView.Offset = default;
        optionsTarget = new(nextLayer);
        transformTarget = new(nextLayer);
        generativeExpandButton = null;
        if (session == null) { InstallToolOptions(null); return; }
        var s = session;
        StackPanel? inspector = null;
        var disabledFields = new HashSet<Control>();
        var wrap = new Controls.ToolOptionsPanel(ToggleOptions) { Classes = { "options" } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = s.Tool is Tool.Move or Tool.Brush or Tool.Eraser or Tool.Pen ? 8 : 14, VerticalAlignment = VerticalAlignment.Center, Classes = { "options" } };
        void Add(params Control[] controls) => row.Children.AddRange(controls);
        if (VisibleSceneModel is { } model)
        {
            ModelToolbar(row, model);
            InstallToolOptions(row);
            return;
        }
        if (VisibleHarmonize is { } shadow)
        {
            BuildHarmonizeToolbar(row, shadow);
            InstallToolOptions(row);
            return;
        }
        if (VisibleCamera is { } camera)
        {
            BuildCameraToolbar(row, camera);
            InstallToolOptions(row);
            return;
        }
        if (VisibleDepthEdit is { } depth)
        {
            var apply = Ui.TextButton("Apply", () => FinishSceneDepth(depth, true), accent: true);
            apply.Name = "DepthApply";
            depth.ApplyButton = apply;
            apply.IsEnabled = depth.ReadyToApply;
            var cancel = Flat("Cancel", () => FinishSceneDepth(depth, false));
            cancel.Name = "DepthCancel";
            Add(Ui.Label(Locale.T(DepthName(depth.Draft.Kind)), weight: Avalonia.Media.FontWeight.SemiBold),
                Flat("Properties", ShowSceneDepthProperties));
            if (depth.Draft.Kind == SceneDepthKind.SceneLight) Add(Flat("Linked Draft", () => LinkDepth(depth)));
            Add(cancel, apply);
            InstallToolOptions(row);
            return;
        }
        if (VisibleMockup is { } mockup)
        {
            Add(Ui.Label(Locale.T("Smart Mockup"), weight: Avalonia.Media.FontWeight.SemiBold));
            var props = Flat("Properties", ShowSmartMockupProperties);
            props.Name = "MockupShowProperties";
            var cancel = Flat("Cancel", () => FinishSmartMockup(mockup, false));
            cancel.Name = "MockupCompactCancel";
            var apply = Ui.TextButton("Apply", () => FinishSmartMockup(mockup, true), accent: true);
            apply.Name = "MockupCompactApply";
            Add(props, cancel, apply);
            InstallToolOptions(row);
            return;
        }
        void AddFindObject()
        {
            var find = Flat("Find object", SelectSubject);
            find.Name = "FindObjectInSelection";
            Locale.Tip(find, "Use the bounds of your current selection to find the object and refine its edges.");
            void Refresh() => find.IsEnabled = s.Selection != null && canvas.ObjectSelectionAvailable?.Invoke() == true;
            refreshOptions += Refresh;
            Refresh();
            Add(find);
        }
        Control Title(string text)
        {
            var label = Ui.Label(Locale.T(text), Palette.Foreground, weight: Avalonia.Media.FontWeight.SemiBold);
            label.Classes.Add("tool-title");
            Locale.Tip(label, Hint(s));
            return label;
        }
        if (embeddedTabs.TryGetValue(s, out var embedded))
        {
            Add(Ui.TextButton(embedded.Source.Link != null ? "Save source ↗" : "Save contents ↗", () => _ = Save(s, false), accent: true),
                Ui.TextButton("Back to parent", () => SetSession(embedded.Parent)));
        }
        // A tool that comes in a group is picked from its rail button, so the bar only names the one in use.
        ComboBox StampMode()
        {
            var mode = Ui.Combo(new[] { Tool.CloneStamp, Tool.Patch }, s.Tool,
                tool => tool == Tool.Patch ? "Patch" : "Clone", SelectTool, 105);
            mode.Name = "StampMode";
            Locale.Tip(mode, "Clone from a source point or drag a selection to a donor");
            return mode;
        }
        string Chosen() => RailButton(s.Tool).Current!.Name;

        switch (s.Tool)
        {
            case Tool.Move:
                if (s.WarpEdit is { } warp)
                {
                    Add(Title("Warp"));
                    var grids = new[] { (Columns: 3, Rows: 3), (Columns: 4, Rows: 4), (Columns: 5, Rows: 5), (warp.Mesh.Columns, warp.Mesh.Rows) }.Distinct().ToArray();
                    var grid = Ui.Combo(grids, (warp.Mesh.Columns, warp.Mesh.Rows), v => $"{v.Columns} × {v.Rows}", v => canvas.ChangeWarpGrid(v.Columns, v.Rows), 94);
                    grid.Name = "WarpGrid"; grid.IsEnabled = warp.Mesh.IsIdentity;
                    Locale.Tip(grid, "Reset the deformation to choose a different grid. The source pixels stay intact.");
                    toolActions.Children.AddRange([Flat("Cancel", () => canvas.FinishWarp(keep: false)),
                        Ui.TextButton("Apply", () => canvas.FinishWarp(keep: true), accent: true)]);
                    Add(grid, Flat("Reset", canvas.ResetWarp), Flat("Undo point", () => canvas.UndoWarpPoint()),
                        Ui.Label(Locale.T("Drag nodes · Shift locks direction · Enter applies · Esc cancels"), Palette.Secondary));
                    break;
                }
                Add(Title("Move"));
                BuildMoveOptions(row);
                if (s.IsEditingChannel) { BuildTransformFields(row); break; }
                var geometry = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Classes = { "options" } };
                BuildTransformFields(geometry);
                if (geometry.Children.Count == 5 && s.IndependentMaskTarget == null && s.ActiveLayer?.PlacedGradient == null &&
                    s.ActiveLayer?.IsAdjustment != true && (s.Document.SelectedLayerIds.Count == 1 || SupportsMixedGeometry(s)))
                    moveCoordinates = CoordinateGrid(geometry);
                else if (geometry.Children.Count > 0) inspector = geometry;
                if (!s.IsEditingMask && s.ActiveLayer?.Shape != null)
                    Add(Flat("Edit points", () => { canvas.EditVectorMask = false; SelectTool(Tool.Pen); }));
                var warpButton = Flat("Warp", StartWarp);
                warpButton.Name = "StartWarp";
                warpButton.Classes.Add("alignment");
                refreshOptions += () => warpButton.IsEnabled = s.CanWarp;
                Add(warpButton);
                BuildAlignmentFields(row);
                break;
            case Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.CloneStamp or Tool.HealingBrush or Tool.Smear:
                Add(Title(s.Tool switch { Tool.SpotHealing => "Spot Healing", Tool.Brush => "Brush", Tool.Eraser => "Eraser", Tool.CloneStamp => "Clone Stamp", Tool.HealingBrush => "Healing Brush", _ => Chosen() }));
                if (s.Tool == Tool.CloneStamp) Add(StampMode());
                Action? refreshTip = null;
                if (s.Tool is Tool.Brush or Tool.Eraser)
                {
                    Add(BrushLibrary(s, out var updateTip));
                    refreshTip = updateTip;
                    refreshOptions += updateTip;
                }
                var size = Ui.SliderField("Size", s.Brush.Size, 1, BrushSettings.MaxEditorDiameter, v =>
                {
                    s.Brush = s.Brush with { Size = v };
                    refreshTip?.Invoke();
                    canvas.InvalidateBrushCursor();
                });
                size.Unit = " px";
                var hardness = Ui.SliderField("Hardness", s.Brush.Hardness * 100, 0, 100, v =>
                {
                    s.Brush = s.Brush with { Hardness = v / 100 };
                    if (s.Tool == Tool.HealingBrush)
                    {
                        settings.HealingBrushHardness = s.HealingBrushHardness;
                        settings.ToolBrushes = new(s.ToolBrushes);
                        settings.SaveInBackground();
                    }
                    refreshTip?.Invoke();
                    canvas.InvalidateBrushCursor();
                });
                hardness.Unit = " %";
                const double brushParameterWidth = 148;
                size.Width = hardness.Width = brushParameterWidth;
                Add(size, hardness);
                if (s.Tool is Tool.Brush or Tool.Eraser)
                {
                    var flow = Ui.SliderField("Flow", s.Brush.Flow * 100, 1, 100, v => { s.Brush = s.Brush with { Flow = v / 100 }; refreshTip?.Invoke(); }, width: 100);
                    flow.Width = brushParameterWidth;
                    flow.Unit = " %";
                    Add(flow);
                    refreshOptions += () => flow.Value = s.Brush.Flow * 100;
                }
                Action<double>? setOpacity = null;
                if (s.Tool != Tool.SpotHealing)
                {
                    var opacity = Ui.SliderField(s.Tool == Tool.Smear ? "Strength" : "Opacity", s.Brush.Opacity * 100, 1, 100, v => { s.Brush = s.Brush with { Opacity = v / 100 }; refreshTip?.Invoke(); });
                    opacity.Width = brushParameterWidth;
                    opacity.Unit = " %";
                    Avalonia.Automation.AutomationProperties.SetName(opacity, Locale.T(opacity.Label));
                    setOpacity = v => opacity.Value = v;
                    Add(opacity);
                }
                if (s.Tool is Tool.Brush or Tool.Eraser)
                    Add(BrushAdvanced(s));
                if (s.Tool is Tool.CloneStamp or Tool.HealingBrush)
                    Add(Ui.Switch("Aligned", s.CloneAligned, v => s.CloneAligned = v));
                if (s.Tool is Tool.CloneStamp or Tool.HealingBrush or Tool.SpotHealing)
                    Add(Ui.Switch("Sample all layers", s.RetouchSampleAllLayers, v => { s.RetouchSampleAllLayers = v; RememberToolSettings(); }));
                if (s.Tool == Tool.Smear && s.SmearMode == SmearMode.Liquify)
                {
                    var workspace = Ui.TextButton("Freeze / Reconstruct…", () => _ = Liquify()); workspace.Name = "LiquifyWorkspace";
                    workspace.IsEnabled = s.CanLiquify; Add(workspace); refreshOptions += () => workspace.IsEnabled = s.CanLiquify;
                }
                refreshOptions += () =>
                {
                    size.Value = Math.Min(BrushSettings.MaxEditorDiameter, s.Brush.Size);
                    hardness.Value = s.Brush.Hardness * 100;
                    setOpacity?.Invoke(s.Brush.Opacity * 100);
                };
                break;
            case Tool.Patch:
                Add(Title("Clone Stamp"), StampMode(), Ui.Label(Locale.T("Select with a marquee or lasso, then drag the selected area to a clean donor · Esc cancels"), Palette.Secondary));
                break;
            case Tool.Pen:
                var maskToggle = Ui.Switch("Edit vector mask", canvas.EditVectorMask, v => { canvas.EditVectorMask = v; canvas.InvalidateCanvas(); });
                void RefreshMaskToggle()
                {
                    maskToggle.IsEnabled = s.ActiveLayer?.VectorMask != null;
                    maskToggle.IsChecked = canvas.EditVectorMask;
                }
                refreshOptions += RefreshMaskToggle;
                RefreshMaskToggle();
                var contourActions = Ui.Row(4, Flat("Finish path", () => canvas.FinishPen()),
                    Flat("Close path", () => canvas.FinishPen(closed: true)));
                Add(BuildPenModes(), Ui.Separator(true), contourActions,
                    maskToggle,
                    Flat("Path to selection", () => { if (s.ActiveLayer is { } path) s.PathToSelection(path); }));
                break;
            case Tool.Marquee or Tool.Lasso or Tool.Wand:
                Add(Title(Chosen()));
                if (s.Tool == Tool.Wand)
                {
                    if (s.WandMode == WandMode.Wand)
                        Add(Ui.SliderField("Tolerance", s.WandTolerance, 0, 255, v => s.WandTolerance = (int)v, width: 130), Ui.Switch("Contiguous", s.WandContiguous, v => s.WandContiguous = v));
                    else
                    {
                        Add(ObjectSelectionModelMenu());
                        var edge = Ui.Number(s.ObjectEdgeOffset, -10, 10, v => s.ObjectEdgeOffset = (int)v, 1, "0", 52);
                        Locale.Tip(edge, "Positive values tighten the detected outline inward; negative values loosen it outward");
                        Add(Ui.Row(5, Ui.Label(Locale.T("Edge"), Palette.Secondary), edge, Ui.Label(Locale.T("px"), Palette.Secondary)));
                    }
                    Add(Ui.Switch("Sample all layers", s.SampleAllLayers, v => { s.SampleAllLayers = v; RememberToolSettings(); }));
                    if (s.WandMode == WandMode.Object)
                    {
                        Add(SelectionModifyMenu(), Flat("Deselect", s.Deselect), Ui.Label(Locale.T("Click or draw a rectangle"), Palette.Secondary));
                        break;
                    }
                }
                else
                {
                    var featherSelection = Flat("Feather Current Selection", () => s.FeatherSelection((float)s.Feather));
                    void RefreshFeatherSelection() => featherSelection.IsEnabled = s.Selection != null && s.Feather > 0;
                    var feather = Ui.SliderField("Feather", s.Feather, 0, 100, v =>
                    {
                        s.Feather = v;
                        RefreshFeatherSelection();
                    });
                    refreshOptions += RefreshFeatherSelection;
                    Add(feather, featherSelection);
                }
                AddFindObject();
                Add(Ui.Separator());
                // Selection modifications require a current selection.
                Control Modify(string title, Func<int> get, Action<int> set, int max, Action apply)
                {
                    var button = Flat(title, apply);
                    var amount = Ui.Number(get(), 1, max, v => set((int)v), 1, "0", 50);
                    var pair = Ui.Row(3, button, amount);
                    refreshOptions += () => button.IsEnabled = amount.IsEnabled = s.Selection != null;
                    return pair;
                }
                Add(Modify("Expand", () => s.SelectionExpandAmount, v => s.SelectionExpandAmount = v, 500, () => s.ExpandSelection(s.SelectionExpandAmount)),
                    Modify("Contract", () => s.SelectionContractAmount, v => s.SelectionContractAmount = v, 500, () => s.ContractSelection(s.SelectionContractAmount)));
                if (s.Tool == Tool.Wand)
                    Add(Modify("Feather", () => s.SelectionFeatherAmount, v => s.SelectionFeatherAmount = v, 250, () => s.FeatherSelection(s.SelectionFeatherAmount)));
                Add(Ui.Separator(), Flat("Select All", s.SelectAll), Flat("Deselect", s.Deselect), Flat("Inverse", s.InvertSelection));
                refreshOptions?.Invoke();
                break;
            case Tool.SelectionBrush or Tool.RemoveObject:
                Add(Title(s.Tool == Tool.RemoveObject ? "Remove Object AI" : "Selection Brush"),
                    Ui.SliderField("Size", s.SelectionBrushSize, 1, 1000, value => s.SelectionBrushSize = value),
                    Ui.SliderField("Feather", s.SelectionBrushFeather, 0, 250, value => s.SelectionBrushFeather = value),
                    Ui.Label(s.Tool == Tool.RemoveObject ? Locale.T("Release to remove with AI") : Locale.Message("Shift adds · Alt subtracts"), Palette.Secondary));
                if (s.Tool == Tool.SelectionBrush)
                {
                    Add(Ui.Combo(new[] { Composa.Selections.SelectionMode.Add, Composa.Selections.SelectionMode.Subtract }, s.SelectionBrushMode,
                        value => value.ToString(), value => s.SelectionBrushMode = value, 100));
                    AddFindObject();
                }
                Add(Ui.Separator(), SelectionModifyMenu(), Flat("Deselect", s.Deselect));
                break;
            case Tool.Bucket:
                Add(Title("Paint Bucket"), Ui.SliderField("Tolerance", s.WandTolerance, 0, 255, value => s.WandTolerance = (int)value),
                    Ui.Label(Locale.T("Fills connected pixels with the foreground color"), Palette.Secondary));
                break;
            case Tool.Gradient:
                Add(Title("Gradient"));
                break;
            case Tool.Shape:
                Add(Title(Chosen()));
                var shapeStart = row.Children.Count;
                if (s.ActiveLayer?.Shape != null && !s.IsEditingMask && !s.IsEditingChannel)
                {
                    var shared = optionsPresentation.SharedShape;
                    BuildShapeFields(row, toolbar: true, paintOnly: shared && !optionsPresentation.SharedShapeStroke);
                    if (optionsPresentation.Locked || optionsPresentation.SharedLocked ||
                        optionsPresentation.SelectionCount > 1 && !shared)
                        disabledFields.UnionWith(row.Children.Skip(shapeStart));
                }
                else
                    BuildShapeFields(row, initial: s.CurrentShapeStyle, toolbar: true,
                        draftChanged: style => { s.CurrentShapeStyle = style; UpdateColors(); });
                break;
            case Tool.Text or Tool.TextOnPath or Tool.VerticalText:
                Add(Title(s.Tool == Tool.TextOnPath ? "Text on Path" : s.Tool == Tool.VerticalText ? "Vertical Type" : "Type"));
                var typeStart = row.Children.Count;
                BuildTextFields(row);
                if (s.ActiveLayer?.Text != null && (s.IsEditingMask || s.IsEditingChannel || optionsPresentation.Locked ||
                    optionsPresentation.SharedLocked || optionsPresentation.SelectionCount > 1 && !optionsPresentation.SharedText))
                    disabledFields.UnionWith(row.Children.Skip(typeStart));
                break;
            case Tool.PromptRegion:
                Add(Title("AI region"), Flat(canvas.ShowPromptRegions ? "Hide regions" : "Show regions", TogglePromptRegions));
                if (ToolbarAiMode)
                {
                    var done = Ui.TextButton("Done", FinishAiRegions, accent: true);
                    done.Name = "AiRegionsDone";
                    done.Height = Controls.SliderField.DefaultHeight;
                    done.Padding = Palette.CompactCapsulePadding;
                    toolActions.Children.Add(done);
                }
                break;
            case Tool.Artboard:
                Add(Title("Artboard"));
                AddArtboardOptions(row, s);
                break;
            case Tool.Crop:
                var cropTitle = Title("Crop");
                var cropIcon = Icons.Create(Icons.Crop, 18);
                cropIcon.IsVisible = false;
                Locale.Tip(cropIcon, Locale.T("Crop"));
                // Keep the ratio in the row when the title and confirmation actions compete for space.
                wrap.SizeChanged += (_, e) =>
                {
                    cropIcon.IsVisible = e.NewSize.Width < 310;
                    cropTitle.IsVisible = !cropIcon.IsVisible;
                };
                Add(new Grid { Classes = { "tool-title" }, Children = { cropTitle, cropIcon } });
                var ratio = Ui.Combo(EditorSession.CropRatios, s.CropRatio, Locale.T, r => { s.CropRatio = r; canvas.ChangeCropRatio(); }, 116);
                Locale.Tip(ratio, "The shape the crop box keeps while you drag it");
                ratio.Name = "CropRatio";
                Avalonia.Automation.AutomationProperties.SetName(ratio, Locale.T("Ratio"));
                var expand = Ui.TextButton(ToolbarAiMode ? "AI expand" : "Generative expand", () => _ = RunAi(AiTaskKind.GenerativeExpand));
                expand.Name = "AiExpandConfirm";
                generativeExpandButton = expand;
                Locale.Tip(expand, "Generate image content inside the extended crop frame");
                Add(ratio);
                if (!ToolbarAiMode) Add(expand);
                var readout = Ui.Label(Locale.T("Drag on the canvas to choose the area to keep"), Palette.Secondary);
                var apply = Ui.TextButton("Apply", canvas.ApplyCrop, accent: true);
                var cancel = Ui.TextButton("Cancel", canvas.CancelCrop);
                foreach (var action in new[] { cancel, apply, expand })
                {
                    action.Height = Controls.SliderField.DefaultHeight;
                    action.MinWidth = 0;
                    action.Padding = Palette.CompactCapsulePadding;
                }
                if (ToolbarAiMode) toolActions.Children.Add(expand);
                toolActions.Children.AddRange([cancel, apply]);
                Add(readout, Ui.Separator(), Flat("Trim transparent edges", () => { if (!s.Trim()) ShowProblem("Nothing to trim: no edge is transparent."); else canvas.Fit(); }));
                refreshOptions = () =>
                {
                    apply.IsEnabled = cancel.IsEnabled = canvas.HasCrop;
                    expand.IsEnabled = CanRunAi(AiTaskKind.GenerativeExpand);
                    readout.Text = canvas.CropRect is { } crop ? Locale.Message($"{Math.Round(crop.Width)} × {Math.Round(crop.Height)} px") : Locale.T("Drag on the canvas to choose the area to keep");
                };
                refreshOptions();
                break;
            case Tool.Eyedropper:
                Add(Title("Eyedropper"), Ui.Label(Locale.T("Samples the merged image"), Palette.Secondary));
                break;
            case Tool.Hand or Tool.Zoom:
                Add(Title(s.Tool == Tool.Hand ? "Hand" : "Zoom"), Flat("Fit", canvas.Fit), Flat("100%", () => canvas.ZoomTo(1)), Flat("200%", () => canvas.ZoomTo(2)));
                break;
        }
        showProperties = Flat("Properties", RevealPropertyPane);
        showProperties.Name = "ShowObjectProperties";
        toolActions.Children.Add(showProperties);
        RefreshPropertiesAccess();
        foreach (var group in new[] { row, inspector })
        {
            if (group == null) continue;
            Control? previous = null;
            foreach (var control in group.Children.ToArray())
            {
                group.Children.Remove(control);
                if (control is Controls.EditorSwitch toggle)
                {
                    toggle.Inline = true;
                    toggle.Padding = default;
                    toggle.VerticalAlignment = VerticalAlignment.Center;
                    toggle.Height = 28;
                }
                if (control is Button action && action.Classes.Contains("text-action") && action.Classes.Contains("flat"))
                {
                    action.Classes.Add("tool-command");
                    action.Height = 28;
                    action.FontSize = UiTypography.Body;
                    action.VerticalContentAlignment = VerticalAlignment.Center;
                    action.Padding = new Thickness(9, 0);
                }
                static bool IsSwitchOption(Control option) => option is CheckBox || option.Name == "MoveSelectionTarget";
                var boundary = previous != null && (previous.Classes.Contains("tool-title") ||
                    IsSwitchOption(control) != IsSwitchOption(previous) ||
                    control.Name is "AlignmentReference" or "TransformActions" or "ToolTextAlignment" or "ToolTextLeading");
                var gap = control is Controls.SliderField ? 16 : IsSwitchOption(control) ? 14 : 7;
                Control item = control;
                Border? line = null;
                if (boundary)
                {
                    line = new Border { Width = 1, Height = 18, Background = Palette.Divider,
                        Margin = new Thickness(5, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                    item = Ui.Row(0, line, control);
                }
                wrap.Children.Add(new Controls.ToolOptionsPanel.Field { Divider = line,
                    IsEnabled = !disabledFields.Contains(control), Padding = new Thickness(0, 0, gap, 0),
                    Child = item, VerticalAlignment = VerticalAlignment.Center });
                previous = control;
            }
        }
#if CANVAS_PERFORMANCE
        var propertiesStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        InstallToolOptions(wrap);
#if CANVAS_PERFORMANCE
        Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Options properties build", propertiesStarted);
#endif
        if (updateLayout)
        {
#if CANVAS_PERFORMANCE
            var layoutStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            UpdateLayout();
#if CANVAS_PERFORMANCE
            Composa.Rendering.CanvasPerformanceTrace.StageCompleted("Options forced layout", layoutStarted);
#endif
        }
    }

    /// <summary>The selected live shape's properties, alongside the tool's controls.</summary>
    private void BuildShapeFields(StackPanel row, StackPanel? quick = null, ShapeStyle? initial = null, Action<ShapeStyle>? draftChanged = null,
        Func<Window>? owner = null, bool includeStrokeControls = false, bool paintOnly = false, bool toolbar = false)
    {
        var s = session!;
        var id = s.ActiveLayer?.Id;
        var style = initial ?? s.ActiveLayer!.Shape!;
        var prefixName = toolbar ? "Tool" : "";
        var binding = transformTarget;
        var draft = initial;
        Action? refresh = null;
        var updating = false;
        var multi = initial == null && s.SelectedRoots() is { Count: > 1 } targets && targets.All(l => l.Shape != null);
        var hasLine = multi && s.SelectedRoots().Any(l => l.Shape!.Kind == ShapeKind.Line);
        var inProperties = (includeStrokeControls || paintOnly) && row.Orientation == Orientation.Vertical;
        Layer? Current() => draft == null && id is { } selected ? s.Document.Find(selected) : null;
        ShapeStyle? ReadStyle() => toolbar && binding != transformTarget ? null : draft ?? Current()?.Shape;
        void Change(Func<ShapeStyle, ShapeStyle> change, bool merge = true)
        {
            if (updating || canvas.IsDragging || ReadStyle() is not {} live) return;
            if (multi) s.ChangeSelectedShapes(change);
            else if (draft == null && Current() is {} layer) s.ChangeShapeStyle(layer, change(live), merge: merge);
            else { draft = change(live).Clamped(); draftChanged?.Invoke(draft); Sync(); }
        }
        Controls.ColorSwatch Swatch(string label, Func<ShapeStyle, uint> get, Func<ShapeStyle, uint, ShapeStyle> set)
        {
            var swatch = new Controls.ColorSwatch { Width = 28, CornerRadius = new CornerRadius(3), Cursor = new Cursor(StandardCursorType.Hand) };
            Locale.Tip(swatch, label + " color");
            swatch.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed || canvas.IsDragging || ReadStyle() is not {} original) return;
                bool stroke = label == "Stroke";
                var result = original;
                ShapeStyle ApplyPaint(ShapeStyle st)
                {
                    var gradient = stroke ? result.StrokeGradient : result.FillGradient;
                    var painted = set(st, get(result));
                    return label != "Fill" && st.Kind != ShapeKind.Line
                        ? painted with { StrokeGradient = gradient }
                        : painted with { FillGradient = gradient };
                }
                void Preview(uint color, VectorGradient? gradient)
                {
                    var changed = set(original, color);
                    result = stroke ? changed with { StrokeGradient = gradient } : changed with { FillGradient = gradient };
                    if (multi) s.ChangeSelectedShapes(ApplyPaint, preview: true);
                    else if (Current() is {} current) s.ChangeShapeStyle(current, result, preview: true);
                }
                var initialGradient = stroke ? original.StrokeGradient : original.FillGradient;
                if (owner != null || editingFilterProperties && draft == null)
                {
                    if (await Dialogs.VectorPaintDialog.Edit(owner?.Invoke() ?? this, label, get(original), initialGradient, Preview))
                        Change(ApplyPaint);
                    refresh?.Invoke();
                    return;
                }
                var nestedDraft = editingFilterProperties && draft != null && finishColor == null && finishPropertiesSubEditor == null;
                if ((!nestedDraft && !CanPickColor) || session != s || draft == null && (s.IsInteracting || s.ActiveLayer?.Id != id)) return;
                e.Handled = true;
                var edit = new ColorEdit(this, s, draft == null ? "Shape Properties" : null);
                var content = Dialogs.VectorPaintDialog.Build(this, label, get(original), initialGradient, (color, gradient) =>
                    edit.Preview(() =>
                    {
                        Preview(color, gradient);
                        if (draft != null) Change(ApplyPaint);
                    }), true, out var sample);
                await ShowLocalColor(swatch, label + " color", content, sample, edit, accept =>
                {
                    if (draft != null && !accept) Change(_ => original);
                }, Controls.PaintLayout.Width);
            };
            refresh += () =>
            {
                if (ReadStyle() is not {} live) return;
                var gradient = label == "Stroke" ? live.StrokeGradient : live.FillGradient;
                swatch.Background = PaintSwatchBrush(s, get(live), gradient);
            };
            return swatch;
        }
        Control PaintRow(string label,bool stroke)
        {
            bool IsStroke(ShapeStyle st) => label == "Stroke" && st.Kind != ShapeKind.Line;
            bool Visible(ShapeStyle st) => st.Kind == ShapeKind.Line ? st.StrokeEnabled :
                IsStroke(st) ? st.Stroke != null && st.StrokeEnabled : st.FillEnabled;
            uint Color(ShapeStyle st) => IsStroke(st) ? st.Stroke ?? 0xff000000 : st.Fill;
            ShapeStyle SetColor(ShapeStyle st, uint color) => IsStroke(st)
                ? st with { Stroke = color, StrokeEnabled = Visible(st) } : st with { Fill = color };
            VectorGradient? Gradient(ShapeStyle st) => IsStroke(st) ? st.StrokeGradient : st.FillGradient;
            var swatch=Swatch(stroke ? "Stroke" : style.Kind==ShapeKind.Line ? "Line" : "Fill",Color,SetColor);
            swatch.Width=18; swatch.Height=18;
            var hex=new Controls.PaintValueField(prefixName+label+"Hex",65,text=>
            {
                if(!Controls.PaintValueField.TryRgb(text,out var rgb)) return;
                Change(st=>
                {
                    if(Gradient(st) is not {} gradient) return SetColor(st,(Color(st)&0xff000000)|rgb);
                    var stops=gradient.Ramp.Colors.ToArray();
                    stops[0]=stops[0] with { Color=0xff000000|rgb };
                    var next=gradient with { Ramp=gradient.Ramp with { Colors=stops } };
                    return IsStroke(st) ? st with { StrokeGradient=next } : st with { FillGradient=next };
                });
            });
            var opacity=new Controls.PaintValueField(prefixName+label+"Opacity",28,text=>
            {
                if(Controls.PaintValueField.TryNumber(text,100,out var value))
                    Change(st=>SetColor(st,(Color(st)&0xffffff)|((uint)Math.Round(value*255/100)<<24)));
            });
            Locale.Tip(hex,label+" HEX · first color stop for gradients"); Locale.Tip(opacity,label+" opacity");
            void TogglePaint()
            {
                if (ReadStyle() is not { } current) return;
                var enable = !Visible(current);
                Change(st => st.Kind == ShapeKind.Line ? st with { StrokeEnabled = enable } :
                    IsStroke(st) ? st with { Stroke = Color(st), StrokeEnabled = enable } : st with { FillEnabled = enable });
            }
            var eye = Ui.IconButton(Icons.Eye, label + " visibility", TogglePaint, 14);
            eye.Name=prefixName+label+"Visibility"; eye.Width=24; eye.Padding=new Thickness(2);
            var prefix = Controls.PaintLayout.Caption("#");
            prefix.Margin = new Thickness(4, 0, 0, 0);
            opacity.TextAlignment = Avalonia.Media.TextAlignment.Right;
            opacity.Padding = new Thickness(1, 0);
            var paint = Ui.Row(1, swatch, prefix, hex, opacity, Controls.PaintLayout.Caption("%"));
            var field = new Border { Background = inProperties ? Brushes.Transparent : Palette.PanelRaised,
                CornerRadius = Palette.FieldRadius, Padding = Palette.CompactCapsulePadding, Child = paint };
            bool? shown=null;
            if (inProperties)
            {
                field.Background = Palette.Field;
                field.Padding = new Thickness(6, 3);
                paint.Children.Insert(3, new Border { Width = 1, Height = 14, Background = Palette.Rule });
            }
            else paint.Children.Insert(3, new Border { Width = 1, Height = 14, Background = Palette.Edge });
            refresh+=()=>
            {
                if(ReadStyle() is not {} st) return;
                var visible=Visible(st);
                if(shown!=visible) eye.Content=Icons.Create(visible ? Icons.Eye : Icons.EyeOff,14,Palette.Secondary);
                shown=visible;
                hex.Show($"{(Gradient(st)?.Ramp.Colors[0].Color ?? Color(st))&0xffffff:X6}");
                opacity.Show(Math.Round((Color(st)>>24)*100d/255).ToString("0"));
                field.Opacity=visible ? 1 : .65;
            };
            var caption = Ui.Label(Locale.T(label), inProperties ? Palette.Subheading : Palette.Secondary);
            if (row.Orientation == Orientation.Horizontal) return Ui.Row(4, caption, field, eye);
            if (inProperties && initial == null)
            {
                var palette = DocumentColors(s, rgb =>
                {
                    hex.Text = $"{rgb & 0xffffff:X6}";
                    hex.CommitValue();
                }, stroke || style.Kind == ShapeKind.Line ? LayerStyleKind.Stroke : LayerStyleKind.Fill);
                var area = Ui.Column(6, InspectorHeading(label, palette), InspectorRail(field, eye));
                if (multi && row.Children.Count == 0 && SupportsMixedGeometry(s)) return area;
                return Ui.Column(6, InspectorRule(), area);
            }
            var paintRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,26"), ColumnSpacing = 6 };
            caption.VerticalAlignment = VerticalAlignment.Center;
            paintRow.Children.Add(caption); AddAt(paintRow, field, 1); AddAt(paintRow, eye, 2);
            return paintRow;
        }
        Control RectangleCorners()
        {
            var link = new ToggleButton
            {
                Name = "LinkRectangleCorners", Classes = { "layout-toggle" },
                Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, Padding = default,
                CornerRadius = Palette.FieldRadius, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(link, Locale.T("Link corner radii"));
            link.Click += (_, _) =>
            {
                Change(st => st with { LinkCorners = link.IsChecked == true }, merge: false);
                Sync();
            };
            var common = Ui.Number(style.RadiusAt(0), 0, DocumentLimits.MaxSide,
                v => Change(st => st.WithRadius(v)), width: double.NaN, format: "0.##");
            common.Name = "CommonCornerRadius";
            common.PlaceholderText = Locale.T("Mixed");
            var radiusIcon = new Icons.Icon("M4 20v-7a9 9 0 0 1 9-9h7");
            var radius = Ui.Column(4, Controls.PaintLayout.Caption(Locale.T("Corner radius")),
                PropertyNumber(common, radiusIcon, "Corner radius", new Border { IsVisible = false }));
            var withOpacity = inProperties && initial == null;
            link.VerticalAlignment = VerticalAlignment.Bottom;
            var header = InspectorRail(withOpacity ? PropertyPair(OpacityField(s, compact: true), radius, 190) : radius, link);
            var fields = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
                ColumnSpacing = 8, RowSpacing = 8
            };
            (int Index, string Name, string Label)[] corners =
                [(0, "CornerTopLeft", "Top left"), (1, "CornerTopRight", "Top right"),
                 (3, "CornerBottomLeft", "Bottom left"), (2, "CornerBottomRight", "Bottom right")];
            for (var i = 0; i < corners.Length; i++)
            {
                var (index, name, label) = corners[i];
                var caption = Locale.T(label);
                var number = Ui.Number(style.RadiusAt(index), 0, DocumentLimits.MaxSide,
                    value => Change(st => st.AreCornersLinked() ? st.WithRadius(value) : st.WithCorner(index, value)),
                    width: double.NaN, format: "0.##");
                number.Name = name;
                number.MinWidth = 0;
                number.Height = 28;
                number.Padding = Palette.CompactCapsulePadding;
                number.VerticalContentAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(number, caption);
                var icon = new Icons.Icon(i switch
                {
                    0 => "M4 20v-7a9 9 0 0 1 9-9h7",
                    1 => "M4 4h7a9 9 0 0 1 9 9v7",
                    2 => "M4 4v7a9 9 0 0 0 9 9h7",
                    _ => "M20 4v7a9 9 0 0 1-9 9H4"
                });
                var cell = PropertyNumber(number, icon, caption, new Border { IsVisible = false });
                Locale.Tip(cell, label);
                Grid.SetRow(cell, i / 2);
                AddAt(fields, cell, i % 2);
                refresh += () => { if (ReadStyle() is { } live) number.Value = (decimal)live.RadiusAt(index); };
            }
            bool? shownLinked = null;
            refresh += () =>
            {
                if (ReadStyle() is not { } live) return;
                bool linked = live.AreCornersLinked();
                link.IsChecked = linked;
                // Keep distinct corner values until an explicit common edit.
                common.Value = Enumerable.Range(1, 3).All(i => live.RadiusAt(i) == live.RadiusAt(0))
                    ? (decimal)live.RadiusAt(0) : null;
                fields.IsVisible = !linked;
                if (shownLinked == linked) return;
                link.Content = Icons.Create(linked ? Icons.Link : new Icons.Icon("M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5"), 15);
                Locale.Tip(link, linked ? "Unlink corner radii" : "Link corner radii");
                shownLinked = linked;
            };
            var section = Ui.Column(8, header, InspectorRail(fields));
            if (inProperties) section.Margin = new Thickness(0, 5, 0, 0);
            section.Name = "RectangleCornerRadii";
            return section;
        }
        bool showCornersFirst = inProperties && initial == null && !paintOnly && style.IsRectangle();
        if (showCornersFirst)
        {
            row.Children.Add(RectangleCorners());
        }
        var paints=quick ?? row;
        if (!hasLine && style.Kind!=ShapeKind.Line) paints.Children.Add(PaintRow("Fill",false));
        paints.Children.Add(PaintRow("Stroke",style.Kind!=ShapeKind.Line));
        if (includeStrokeControls && style.Kind is ShapeKind.Line or ShapeKind.Path)
        {
            refresh += AddStrokeProperties(row, style, ReadStyle, Change);
        }
        else if (style.Kind == ShapeKind.Line)
        {
            var width = Ui.SliderField("Width", style.LineWidth, 1, 500, v => Change(st => st.Kind == ShapeKind.Line ? st with { LineWidth = v } : st with { StrokeWidth = v }), width: 115);
            row.Children.Add(width);
            refresh += () => { if (ReadStyle() is { } live) { width.Value = live.LineWidth; width.IsEnabled = live.StrokeEnabled; } };
        }
        else
        {
            void ChangeWidth(double value) => Change(st => st.Kind == ShapeKind.Line ? st with { LineWidth = value } : st with { StrokeWidth = value });
            var width = inProperties
                ? Dialogs.PanelParameter.Create("Stroke width", style.StrokeWidth, 0, 500, ChangeWidth, step: .01, format: "0.##", unit: " px", trackCeiling: 20)
                : Ui.SliderField("Stroke width", style.StrokeWidth, 0, 500, ChangeWidth, width: toolbar ? 175 : 115);
            refresh += () =>
            {
                if (ReadStyle() is not { } live) return;
                width.Value = live.StrokeWidth;
                width.IsEnabled = live.Stroke != null && live.StrokeEnabled;
            };
            if (inProperties && !hasLine && (multi ? s.SelectedRoots().All(EditorSession.HasClosedOutline) : style.Kind != ShapeKind.Path || style.Path?.IsFullyClosed == true))
                refresh += AddStrokeAlignment(row, width, ReadStyle, Change, () => multi &&
                    s.SelectedRoots().Select(l => l.Shape?.StrokeOptions?.Position ?? StrokePosition.Center).Distinct().Skip(1).Any());
            else row.Children.Add(inProperties ? InspectorRail(width) : width);
            if (toolbar && !paintOnly && style.IsRectangle())
            {
                var radius = Ui.SliderField("Corner radius", style.RadiusAt(0), 0, DocumentLimits.MaxSide,
                    v => Change(st => st.WithRadius(v)), width: 175);
                radius.DragUnitsPerPixel = 1;
                row.Children.Add(radius);
                refresh += () => { if (ReadStyle() is { } live) radius.Value = live.RadiusAt(0); };
            }
            else if (!showCornersFirst && !paintOnly && style.IsRectangle())
            {
                var corners = RectangleCorners();
                if (row.Orientation == Orientation.Vertical)
                    row.Children.Add(corners);
                else
                {
                    corners.Width = 224;
                    row.Children.Add(new Button
                    {
                        Content = Ui.Row(7, Ui.Label(Locale.T("Corner radii")), Ui.DropArrow()),
                        Flyout = new Flyout { Content = corners }, MinHeight = 28, Padding = Palette.CapsuleTextPadding
                    });
                }
            }
            if (!paintOnly && style.IsRadial())
            {
                var radius = Ui.SliderField("Corner radius", style.RadiusAt(0), 0, DocumentLimits.MaxSide, v => Change(st => st.WithRadius(v)), width: 140);
                if (inProperties) radius.TrackStartsAtZero = true;
                else radius.DragUnitsPerPixel = 1;
                row.Children.Add(radius);
                refresh += () => { if (ReadStyle() is {} live) radius.Value = live.RadiusAt(0); };
                var count = Ui.SliderField(style.Kind == ShapeKind.Star ? "Points" : "Sides", style.Points,3,64,v=>Change(st=>st with {Points=(int)v}));
                row.Children.Add(count); refresh += () => { if (ReadStyle() is {} live) count.Value=live.Points; };
                if (style.Kind == ShapeKind.Star) { var ratio=Ui.SliderField("Inner radius %",style.InnerRatio*100,5,95,v=>Change(st=>st with {InnerRatio=v/100})); row.Children.Add(ratio); refresh += () => { if(ReadStyle() is {} live) ratio.Value=live.InnerRatio*100; }; }
            }
        }
        if (!paintOnly && row.Orientation == Orientation.Vertical)
            foreach (var field in row.Children.OfType<Controls.SliderField>().ToArray())
            {
                if (inProperties)
                {
                    UseSceneSlider(field);
                    var index = row.Children.IndexOf(field);
                    row.Children.RemoveAt(index);
                    row.Children.Insert(index, InspectorRail(field));
                }
                else { field.Width = double.NaN; field.HorizontalAlignment = HorizontalAlignment.Stretch; }
            }
        void Sync()
        {
            if (toolbar && initial != null) draft = s.CurrentShapeStyle;
            updating = true;
            try { refresh?.Invoke(); } finally { updating = false; }
        }
        if (toolbar && initial != null) syncShapeColors = Sync;
        if (initial == null || toolbar) refreshOptions += Sync;
        Sync();
    }

    private async Task CreateShapeAt(SKPoint at)
    {
        if (session is not {} target) return;
        var style = target.CurrentShapeStyle;
        var body = new StackPanel { Width = 320, Spacing = 10 };
        double width = 120, height = style.Kind == ShapeKind.Line ? 0 : 120, opacity = 100;
        var w = Ui.Number(width, 1, DocumentLimits.MaxSide, v => width=v);
        var h = Ui.Number(height, style.Kind == ShapeKind.Line ? 0 : 1, DocumentLimits.MaxSide, v => height=v);
        w.Width = h.Width = double.NaN;
        body.Children.Add(PropertyPair(Ui.Column(4,Ui.Label(Locale.T("Width (px)"),Palette.Secondary),w),
            Ui.Column(4,Ui.Label(Locale.T("Height (px)"),Palette.Secondary),h)));
        var dialog = new Dialogs.DialogWindow(ShapeStyle.DisplayName(style.Kind), body, "Create");
        BuildShapeFields(body, initial:style, draftChanged:v=>style=v, owner:()=>dialog);
        var alpha=Ui.SliderField("Opacity",100,0,100,v=>opacity=v); alpha.Width=double.NaN; alpha.HorizontalAlignment=HorizontalAlignment.Stretch;
        body.Children.Add(alpha);
        if (!await dialog.Ask(this) || session != target) return;
        if (style.Kind == ShapeKind.Line) target.AddLine(at, new SKPoint(at.X+(float)width,at.Y+(float)height),style,opacity/100);
        else target.AddShape(style,SKRect.Create(at.X,at.Y,(float)width,(float)height),opacity/100);
    }

    private void BuildTextFields(StackPanel row, bool properties = false)
    {
        var s = session!;
        var updating = false;
        void Change(Func<TextStyle, TextStyle> change)
        {
            if (!updating) s.FormatText(change);
        }
        var style = s.InspectedTextStyle;
        var families = EditorSession.FontFamilies;
        var family = families.Contains(style.FontFamily) ? style.FontFamily : families.FirstOrDefault(f => f.Contains("Sans", StringComparison.OrdinalIgnoreCase)) ?? families.FirstOrDefault() ?? style.FontFamily;
        // A long font name is cut off rather than widening the bar.
        // While typing, the family and installed style land on the selected letters only, as the color does.
        void ChangeFace(Func<TextFace, TextFace> change) { if (!updating) s.SetTextFace(change); }
        var font = new ComboBox { Width = 170, MaxWidth = 170 };
        Locale.Tip(font, "Type to find a font · use the arrow keys to preview");
        var refreshFont = EnableFontSamples(font, s, families, f => ChangeFace(face => Composa.Text.FontCatalog.Closest(f, face).Face));
        var size = Ui.Number(s.CurrentTextSize, 1, 2000, v => { if (!updating) s.SetTextSize(v); }, 1, "0.#", 64);
        size.Name = properties ? "TextSize" : "ToolTextSize";
        Locale.Tip(size, Locale.T("Font size of the selected characters; select text on the canvas to change a fragment"));
        static string FaceLabel(Composa.Text.FontCatalog.Choice choice)
        {
            if (choice.Face.FontStyle != null) return choice.Name;
            return (choice.Face.Bold, choice.Face.Italic, Locale.Language == "ru") switch
            {
                (true, true, true) => "Полужирный курсив", (true, false, true) => "Полужирный",
                (false, true, true) => "Курсив", (false, false, true) => "Обычный",
                (true, true, false) => "Bold Italic", (true, false, false) => "Bold",
                (false, true, false) => "Italic", _ => "Regular"
            };
        }
        var faceChoices = Composa.Text.FontCatalog.ForFamily(family);
        var stylesFamily = family;
        // Keep the installed face names as selection values. Localize only their presentation.
        static void SetFaces(ComboBox picker, IReadOnlyList<Composa.Text.FontCatalog.Choice> choices)
        {
            picker.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((name, _) =>
                new TextBlock
                {
                    Margin = new Thickness(0, 0, -6, 0),
                    Text = choices.FirstOrDefault(c => c.Name == name) is { } face ? FaceLabel(face) : name,
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
                });
            picker.ItemsSource = choices.Select(c => c.Name).ToArray();
        }
        var faceMenu = new ComboBox { Width = 145, MaxWidth = 145 };
        SetFaces(faceMenu, faceChoices);
        Locale.Tip(faceMenu, Locale.T("Font style"));
        faceMenu.SelectionChanged += (_, _) =>
        {
            if (!updating && faceMenu.SelectedIndex >= 0 && faceMenu.SelectedIndex < faceChoices.Count)
            {
                var selected = faceChoices[faceMenu.SelectedIndex].Face;
                ChangeFace(face => face with { Bold = selected.Bold, Italic = selected.Italic, FontStyle = selected.FontStyle });
            }
        };
        var swatch = new Controls.ColorSwatch { Width = 34, Height = 22, CornerRadius = new Avalonia.CornerRadius(3), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
        Locale.Tip(swatch, Locale.T("Text color"));
        void ApplyTextColor(SKColor color)
        {
            if (updating || session != s) return;
            s.SetTextColor((uint)color | 0xFF000000);
            s.Foreground = color;
            UpdateColors();
            refreshOptions?.Invoke();
        }
        swatch.Name = properties ? "TextColorSwatch" : "ToolTextColorSwatch";
        swatch.PointerPressed += (_, e) =>
        {
            if (!updating && s == session && e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
                _ = PickToolColor(swatch, foreground: true, textSwatch: true);
        };
        var pathAlignments = new Dictionary<TextPathAlignment, ToggleButton>();
        var pathAlignmentRow = new Grid
        {
            Name = "TextPathAlignment",
            ColumnDefinitions = new ColumnDefinitions(properties ? "*,*,*,*" : "Auto,Auto,Auto,Auto"),
            ColumnSpacing = 1
        };
        Avalonia.Automation.AutomationProperties.SetName(pathAlignmentRow, Locale.T("Align to Path"));
        foreach (var (mode, icon, label) in new[]
        {
            (TextPathAlignment.Ascender, Icons.PathAscender, "Ascender"),
            (TextPathAlignment.Center, Icons.PathCenter, "Center"),
            (TextPathAlignment.Baseline, Icons.PathBaseline, "Path Baseline"),
            (TextPathAlignment.Descender, Icons.PathDescender, "Descender")
        })
        {
            var button = new ToggleButton
            {
                Classes = { "tool" }, Width = properties ? double.NaN : 30, Height = 28, MinWidth = 0,
                Padding = default, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, Content = Icons.Create(icon, 18)
            };
            var caption = Locale.T(label);
            Locale.Tip(button, caption);
            Avalonia.Automation.AutomationProperties.SetName(button, caption);
            button.Click += (_, _) =>
            {
                s.ChangeTextStyle(st => st.Path is { } path ? st with { Path = path with { Alignment = mode } } : st);
                refreshOptions?.Invoke();
            };
            pathAlignments.Add(mode, button);
            AddAt(pathAlignmentRow, button, pathAlignments.Count - 1);
        }
        var editCurve = new Button { Classes = { "tool" }, Width = 34, Height = 28, MinWidth = 0,
            Padding = default, Content = Icons.Create(Icons.Pen, 16) };
        Locale.Tip(editCurve, "Edit Text Curve");
        Avalonia.Automation.AutomationProperties.SetName(editCurve, Locale.T("Edit Text Curve"));
        editCurve.Click += (_, _) => { SelectTool(Tool.Pen); canvas.Focus(); };
        Control pathControls = properties
            ? PropertyPair(pathAlignmentRow, new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { editCurve } })
            : Ui.Row(5, pathAlignmentRow, editCurve);
        var alignments = new Dictionary<TextAlignment, ToggleButton>();
        foreach (var (alignment, icon) in new[] { (TextAlignment.Left, Icons.AlignLeft), (TextAlignment.Center, Icons.AlignCenter), (TextAlignment.Right, Icons.AlignRight), (TextAlignment.Justify, Icons.Packed("justify")) })
        {
            var button = new ToggleButton { Content = Icons.Create(icon, 15), IsChecked = style.Alignment == alignment };
            Locale.Tip(button, Locale.T(style.Path != null || style.IsVertical ? alignment switch
            {
                TextAlignment.Left => "Align to start", TextAlignment.Right => "Align to end", _ => "Align center"
            } : alignment switch
            {
                TextAlignment.Left => "Align left", TextAlignment.Right => "Align right",
                TextAlignment.Justify => "Justify", _ => "Align center"
            }));
            if (style.Path != null || style.IsVertical) button.IsVisible = alignment != TextAlignment.Justify;
            button.Click += (_, _) => { s.FormatText(st => st with { Alignment = alignment }, paragraph: true); refreshOptions?.Invoke(); };
            alignments[alignment] = button;
        }
        var alignmentGroup = Ui.Segments(alignments.Values.Where(button => button.IsVisible).ToArray());
        alignmentGroup.ColumnSpacing = 3;
        foreach (var alignment in alignments.Values) alignment.CornerRadius = Palette.FieldRadius;
        if (!properties) alignmentGroup.Width = alignmentGroup.Children.Count * 31;
        var tracking = Ui.Number(style.Tracking, -100, 1000, v => Change(st => st with { Tracking = v }), 1, "0.##", 58);
        if (properties) tracking.Name = "InspectorTracking";
        Locale.Tip(tracking, Locale.T("Letter spacing · px or % of each character’s size"));
        var leading = Ui.Number(style.Leading, 0, 5000, v => Change(st => st with { Leading = v }), 1, $"0.##;-0.##;'{Locale.T("Auto")}'", 58);
        Locale.Tip(leading, Locale.T("Baseline to baseline · 0 is Auto (120% of font size)"));
        TextBlock? trackingUnit = null, leadingUnit = null;
        ToggleButton? underline = null, strike = null;
        Controls.PaintValueField? colorHex = null;
        font.Name = properties ? "FontFamilyPicker" : "ToolFontFamilyPicker";
        faceMenu.Name = properties ? "FontStylePicker" : "ToolFontStylePicker";
        if (properties)
        {
            font.Width = faceMenu.Width = double.NaN;
            font.MaxWidth = faceMenu.MaxWidth = double.PositiveInfinity;
            font.HorizontalAlignment = faceMenu.HorizontalAlignment = HorizontalAlignment.Stretch;
            font.Height = faceMenu.Height = 30;
            font.VerticalContentAlignment = faceMenu.VerticalContentAlignment = VerticalAlignment.Center;
            font.Padding = new Thickness(12, 0, 30, 0);
            faceMenu.Padding = new Thickness(7, 0, 0, 0);
            font.FontSize = 14;
            faceMenu.FontSize = 12.5;
            faceMenu.FontWeight = FontWeight.Normal;
            font.TemplateApplied += (_, e) =>
            {
                if (e.NameScope.Find<TextBox>("PART_EditableTextBox") is { } editor)
                {
                    editor.VerticalContentAlignment = VerticalAlignment.Center;
                    editor.Padding = new Thickness(12, 0, 4, 0);
                }
            };
            var sizeUnit = PropertyUnit("Font size", out _);
            sizeUnit.Background = Brushes.Transparent;
            const double compactWidth = 193;
            var active = s.ActiveLayer;
            var styles = active != null && s.Document.SelectedLayerIds.Count == 1 && EditorSession.SupportsStyle(active, LayerStyleKind.Text)
                ? StylePicker(s, InspectorLayerTarget(s, active.Id, optionsTarget), LayerStyleKind.Text) : null;
            row.Children.Add(InspectorHeading("Typography", styles));
            var faceAndSize = PropertyPair(faceMenu, PropertyNumber(size, Icons.FontSize, "Font size", sizeUnit), minPairedWidth: compactWidth);
            var typeface = Ui.Column(6, font, faceAndSize);
            typeface.Name = "TextTypefaceGroup";
            row.Children.Add(InspectorRail(typeface));
            var lineUnit = PropertyUnit("Line height", out leadingUnit, () => Change(st =>
            {
                bool percent = !st.Type.PercentLeading;
                double leadingValue = percent ? st.Leading * 100 / st.Size : st.LineHeight;
                return st with { Leading = st.Leading == 0 ? 0 : leadingValue, Type = st.Type with { PercentLeading = percent } };
            }));
            var letterUnit = PropertyUnit("Letter spacing", out trackingUnit, () => Change(st =>
            {
                bool percent = !st.Type.PercentTracking;
                double value = percent ? st.Tracking * 100 / st.Size : st.Tracking * st.Size / 100;
                return st with { Tracking = value, Type = st.Type with { PercentTracking = percent } };
            }));
            ToggleButton Decoration(Icons.Icon icon, string name, Func<Typography,Typography> toggle)
            {
                var button = new ToggleButton
                {
                    Classes = { "tool" }, Content = Icons.Create(icon, 17), Width = 24, Height = 28, MinWidth = 0, Padding = default,
                    HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
                };
                Locale.Tip(button, Locale.T(name)); Avalonia.Automation.AutomationProperties.SetName(button, name);
                button.Click += (_,_) => Change(st => st with { Type = toggle(st.Type) });
                return button;
            }
            underline = Decoration(new Icons.Icon("M6 3V11A6 6 0 0 0 18 11V3 M4 21H20"),
                "Underline", t => t with { Underline = !s.InspectedTextStyle.Type.Underline });
            strike = Decoration(new Icons.Icon("M18 6.5C16 1.5 6 2 6 7C6 9.5 8 10.5 12 12C16 13.5 18 14.5 18 17C18 22 8 22.5 6 17.5 M3 12H21"),
                "Strikethrough", t => t with { Strike = !s.InspectedTextStyle.Type.Strike });
            var layerId = s.ActiveLayer?.Id;
            colorHex = new Controls.PaintValueField("TextColorHex", 49, value =>
            {
                if (s.ActiveLayer?.Id == layerId && Controls.PaintValueField.TryRgb(value, out var rgb))
                    ApplyTextColor(new SKColor(rgb | 0xFF000000));
            }) { Padding = new Thickness(1, 0), FontWeight = FontWeight.Normal, Height = 28 };
            AutomationProperties.SetName(colorHex, Locale.Message($"{Locale.T("Text color")} (HEX)"));
            swatch.Width = swatch.Height = 24;
            swatch.CornerRadius = new CornerRadius(5);
            swatch.VerticalAlignment = VerticalAlignment.Center;
            var prefix = Controls.PaintLayout.Caption("#");
            prefix.Margin = new Thickness(4, 0, 0, 0);
            // Keep fill strength on the layer so changing it
            // cannot flatten a selection of differently coloured letters or fade its effects.
            var alpha = new Controls.PaintValueField("TextFillOpacity", 33, value =>
            {
                if (session != s || s.ActiveLayer is not { } layer || layer.Id != layerId || s.IsInteracting ||
                    s.IsEditingText || s.Document.SelectedLayerIds.Count != 1 || !Controls.PaintValueField.TryNumber(value, 100, out var n)) return;
                if (Math.Abs(layer.FillOpacity - n / 100) > .00001) s.SetBlending(layer, n / 100, layer.BlendIf);
            }) { TextAlignment = Avalonia.Media.TextAlignment.Right, Padding = new Thickness(1, 0) };
            var marker = Controls.PaintLayout.Caption("%");
            var divider = new Border { Height = 15, Background = Palette.Rule };
            refreshOptions += () =>
            {
                alpha.IsVisible = marker.IsVisible = divider.IsVisible = s.Document.SelectedLayerIds.Count == 1 && !s.IsEditingText;
                alpha.Show(Math.Round((s.ActiveLayer?.FillOpacity ?? 1) * 100).ToString("0"));
            };
            var color = Controls.PaintLayout.Columns("Auto,Auto,*,1,Auto,Auto", 2, swatch, prefix, colorHex,
                divider, alpha, marker);
            var gradientLabel = Controls.PaintLayout.Caption("");
            gradientLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            gradientLabel.Cursor = swatch.Cursor;
            gradientLabel.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(gradientLabel).Properties.IsLeftButtonPressed)
                {
                    e.Handled = true;
                    _ = PickToolColor(swatch, foreground: true, textSwatch: true);
                }
            };
            Grid.SetColumn(gradientLabel, 2);
            color.Children.Add(gradientLabel);
            void RefreshFillLabel()
            {
                var fill = s.CurrentTextGradient;
                prefix.IsVisible = colorHex.IsVisible = fill == null;
                gradientLabel.IsVisible = fill != null;
                if (fill != null) gradientLabel.Text = Locale.T(fill.Angular ? "Angular" : fill.Radial ? "Radial" : "Linear");
            }
            refreshOptions += RefreshFillLabel;
            RefreshFillLabel();
            colorHex.HorizontalAlignment = HorizontalAlignment.Left;
            var decoration = Ui.Segments(underline, strike);
            underline.Width = strike.Width = double.NaN;
            underline.HorizontalAlignment = strike.HorizontalAlignment = HorizontalAlignment.Stretch;
            var lineHeight = Ui.Column(4, Controls.PaintLayout.Caption(Locale.T("Line height")),
                PropertyNumber(leading, Icons.LineHeight, "Line height", lineUnit));
            var letterSpacing = Ui.Column(4, Controls.PaintLayout.Caption(Locale.T("Letter spacing")),
                PropertyNumber(tracking, Icons.LetterSpacing, "Letter spacing", letterUnit));
            var spacing = PropertyPair(lineHeight, letterSpacing, compactWidth);
            spacing.Name = "TextSpacingGroup";
            spacing.Margin = new Thickness(0, 5, 0, 0);
            alignmentGroup.ColumnSpacing = 1;
            foreach (var alignment in alignments.Values) alignment.Padding = default;
            row.Children.Add(InspectorRail(spacing));
            BuildTypography(row, s, alignmentGroup, decoration);
            row.Children.Add(pathControls);
            row.Children.Add(InspectorRule());
            row.Children.Add(InspectorHeading("Fill", DocumentColors(s, rgb => ApplyTextColor(new SKColor(rgb)))));
            row.Children.Add(InspectorRail(new Border
            {
                Background = Palette.Field, CornerRadius = Palette.FieldRadius,
                Padding = new Thickness(5, 3), Child = color
            }));
        }
        else
        {
            font.Height = faceMenu.Height = size.Height = tracking.Height = leading.Height = 28;
            font.VerticalContentAlignment = faceMenu.VerticalContentAlignment = VerticalAlignment.Center;
            alignmentGroup.Name = "ToolTextAlignment";
            var spacing = Ui.Row(5, Ui.Label(Locale.T("Line height"), Palette.Secondary, UiTypography.Caption), leading);
            spacing.Name = "ToolTextLeading";
            spacing.Margin = new Thickness(0, 0, 7, 0);
            row.Children.AddRange([font, faceMenu, Ui.Row(4, size, Ui.Label(Locale.T("px"), Palette.Secondary)), swatch, alignmentGroup,
                spacing, Ui.Row(5, Ui.Label(Locale.T("Letter spacing"), Palette.Secondary, UiTypography.Caption), tracking)]);
            row.Children.Add(pathControls);
            if (s.IsEditingText)
            {
                var done = Ui.TextButton("Done", () => { s.FinishText(); canvas.Focus(); }, accent: true);
                done.Name = "FinishText";
                var cancel = Ui.TextButton("Cancel", () => { s.CancelText(); canvas.Focus(); });
                cancel.Name = "CancelText";
                done.MinWidth = cancel.MinWidth = 0;
                done.Height = cancel.Height = Controls.SliderField.DefaultHeight;
                done.Padding = cancel.Padding = Palette.CompactCapsulePadding;
                Locale.Tip(done, "Ctrl+Enter");
                Locale.Tip(cancel, "Esc");
                toolActions.Children.AddRange([cancel, done]);
            }
            else if (s.ActiveLayer is { Text: not null } && !s.IsEditingMask && !s.IsEditingChannel)
            {
                var edit = Flat("Edit Text", () => { if (s.ActiveLayer is { Text: not null } layer) BeginTextEdit(layer); });
                edit.IsEnabled = !optionsPresentation.Locked && optionsPresentation.SelectionCount == 1;
                toolActions.Children.Add(edit);
            }
        }
        void RefreshText()
        {
            var current = s.InspectedTextStyle;
            updating = true;
            pathControls.IsVisible = current.Path != null;
            foreach (var (mode, button) in pathAlignments) button.IsChecked = current.Path?.Alignment == mode;
            if (leadingUnit != null) leadingUnit.Text = current.Type.PercentLeading ? "%" : current.Leading == 0 ? "" : Locale.T("px");
            if (trackingUnit != null) trackingUnit.Text = current.Type.PercentTracking ? "%" : Locale.T("px");
            if (underline != null) underline.IsChecked = current.Type.Underline;
            if (strike != null) strike.IsChecked = current.Type.Strike;
            size.Value = (decimal)s.CurrentTextSize;
            tracking.Value = (decimal)current.Tracking;
            leading.Value = (decimal)current.Leading;
            var face = s.CurrentTextFace;
            // Selected letters in more than one family: the menu says so instead of naming one.
            var uniform = s.CurrentUniformTextFamily;
            refreshFont(uniform);
            if (stylesFamily != face.FontFamily)
            {
                stylesFamily = face.FontFamily;
                faceChoices = Composa.Text.FontCatalog.ForFamily(stylesFamily);
                SetFaces(faceMenu, faceChoices);
            }
            var uniformFace = s.CurrentUniformTextFace;
            faceMenu.IsEnabled = uniform != null;
            faceMenu.PlaceholderText = uniformFace == null ? Locale.T("(Multiple)") : FaceLabel(Composa.Text.FontCatalog.Closest(face.FontFamily, face));
            var faceIndex = uniformFace == null ? -1 : faceChoices.ToList().IndexOf(Composa.Text.FontCatalog.Closest(face.FontFamily, face));
            if (faceMenu.SelectedIndex != faceIndex) faceMenu.SelectedIndex = faceIndex;
            ToolTip.SetTip(faceMenu, faceIndex >= 0 ? FaceLabel(faceChoices[faceIndex]) : Locale.T("Font style"));
            var color = s.CurrentTextColor;
            swatch.Background = PaintSwatchBrush(s, color, s.CurrentTextGradient);
            colorHex?.Show($"{color & 0xFFFFFF:X6}");
            foreach (var (alignment, button) in alignments)
            {
                button.IsChecked = current.Alignment == alignment;
                button.Resources["ComposaForeground"] = button.IsChecked == true ? Palette.SegmentText : Palette.Foreground;
            }
            updating = false;
        }
        refreshOptions += RefreshText;
        RefreshText();
    }

    private static Button Flat(string text, Action action)
    {
        var button = Ui.TextButton(text, action);
        button.Classes.Add("flat");
        button.Padding = Palette.CompactCapsulePadding;
        button.MinWidth = 0;
        return button;
    }

    private Control SelectionModifyMenu()
    {
        var s = session!;
        var button = Ui.TextButton("Modify", () => { });
        button.Content = Ui.Row(6, Ui.Label(Locale.T("Modify")), Ui.DropArrow());
        Avalonia.Automation.AutomationProperties.SetName(button, Locale.T("Modify"));
        button.Name = "SelectionModify"; button.MinWidth = 0;
        button.Click += (_, _) =>
        {
            var flyout = new MenuFlyout();
            void Item(string label, Func<Task> apply)
            {
                var item = new MenuItem { Header = Locale.T(label) };
                item.Click += (_, _) => _ = apply(); flyout.Items.Add(item);
            }
            Item("Expand…", () => ModifySelection("Expand Selection", "Expand by", () => s.SelectionExpandAmount, 500, v => { s.SelectionExpandAmount = v; s.ExpandSelection(v); }));
            Item("Contract…", () => ModifySelection("Contract Selection", "Contract by", () => s.SelectionContractAmount, 500, v => { s.SelectionContractAmount = v; s.ContractSelection(v); }));
            Item("Feather…", () => ModifySelection("Feather Selection", "Feather by", () => s.SelectionFeatherAmount, 250, v => { s.SelectionFeatherAmount = v; s.FeatherSelection(v); }));
            flyout.ShowAt(button);
        };
        refreshOptions += () => button.IsEnabled = s.Selection != null;
        button.IsEnabled = s.Selection != null;
        return button;
    }

    private void BuildMoveOptions(StackPanel row)
    {
        var s = session!;
        var target = Ui.Combo(new[] { false, true }, canvas.PickIndividualLayers,
            layer => Locale.T(layer ? "Layer" : "Group"),
            layer => { canvas.PickIndividualLayers = layer; RememberToolSettings(); }, 96);
        target.Name = "MoveSelectionTarget";
        target.IsEnabled = canvas.AutoSelect && !s.IsEditingChannel && s.IndependentMaskTarget == null;
        Locale.Tip(target, "Select a group or pick a layer inside it with one click.");
        var autoSelect = Ui.Switch("Auto Select", canvas.AutoSelect, enabled =>
        {
            canvas.AutoSelect = enabled;
            target.IsEnabled = enabled && s.IndependentMaskTarget == null && !s.IsEditingChannel;
            RememberToolSettings();
        });
        autoSelect.IsEnabled = !s.IsEditingChannel;
        Locale.Tip(autoSelect, "Click a layer's pixels to select it. Off, a drag moves the current layer from anywhere; Ctrl-click still picks.");
        row.Children.Add(autoSelect);
        row.Children.Add(target);
        row.Children.Add(Ui.Switch("Controls", canvas.ShowTransformControls, v => { canvas.ShowTransformControls = v; canvas.InvalidateCanvas(); RememberToolSettings(); }));
        if (s.IndependentMaskTarget != null) row.Children.Add(Ui.Label(Locale.T("Mask"), Palette.Secondary));
    }

    private void BuildTransformFields(StackPanel row, bool properties = false)
    {
        var s = session!;
        var target = transformTarget;
        var layer = s.IsEditingChannel ? s.ChannelControlLayer : s.ActiveLayer;
        if (layer == null || layer.Pixels == null && s.IndependentMaskTarget != layer)
        {
            if (layer != null) row.Children.Add(Ui.Label(Locale.T(layer.IsGroup ? "Moves every layer in the folder" : "This layer has no pixels"), Palette.Secondary));
            return;
        }
        // A detached inspector can outlive the document. Keep only immutable geometry
        // and resolve the active edit through the current tool binding in each callback.
        var independent = s.IsEditingChannel || s.IndependentMaskTarget != null;
        var initialGeometry = s.EditingControlTransform(layer);
        var numberWidth = layer.Shape != null ? 55 : 74;
        var objectField = properties && s.Tool != Tool.Move;
        var transformFields = new List<NumericUpDown>();
        var updating = false;
        TransformEdit? inspectorTransform = null;
        Layer? CurrentLayer() => target == transformTarget && session is { } editor && target.LayerId == editor.Document.ActiveLayerId
            ? editor.IsEditingChannel ? editor.ChannelControlLayer : editor.ActiveLayer : null;
        void FinishChannelInspector(bool keep)
        {
            var edit = inspectorTransform; inspectorTransform = null;
            if (edit == null || session is not { } editor || !ReferenceEquals(editor.Transform, edit)) return;
            if (keep) editor.CommitTransform(); else editor.CancelTransform();
        }
        NumericUpDown Field(string label, Func<LayerTransform, double> get, Func<LayerTransform, double, LayerTransform> set, double min, double max, string format)
        {
            var box = Ui.Number(get(initialGeometry), min, max, v =>
            {
                var live = CurrentLayer();
                if (updating || live == null || session is not { } editor) return;
                if (!independent && SupportsMixedGeometry(editor))
                {
                    editor.SetSelectedControlFrames(frame => set(frame, v));
                    return;
                }
                var transform = set(editor.EditingControlTransform(live), v);
                if (editor.IsEditingChannel) { editor.PreviewChannelControlTransform(transform); inspectorTransform = editor.Transform; }
                else editor.SetControlTransform(live, transform);
            }, 1, format, numberWidth);
            box.LostFocus += (_, _) =>
            {
                var expected = inspectorTransform;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                { if (expected != null && inspectorTransform == expected && !transformFields.Any(field => field.IsKeyboardFocusWithin)) FinishChannelInspector(keep: true); });
            };
            box.KeyUp += (_, e) => { if (e.Key == Key.Enter) FinishChannelInspector(keep: true); };
            box.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Escape && inspectorTransform != null) { FinishChannelInspector(keep: false); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            box.Padding = Palette.CompactCapsulePadding;
            box.Height = 28;
            box.MinHeight = 0;
            box.VerticalAlignment = VerticalAlignment.Center;
            box.VerticalContentAlignment = VerticalAlignment.Center;
            Control caption = Ui.Label(Locale.T(label), Palette.Secondary);
            box.Name = label == "Rotation (degrees)" ? "TransformRotation" : "Transform" + label;
            if (objectField) box.Name = "Object" + box.Name;
            if (label == "Rotation (degrees)")
            {
                Avalonia.Automation.AutomationProperties.SetName(box, label);
                Locale.Tip(box, label);
                caption = new Border
                {
                    Name = "TransformRotationIcon", Background = Brushes.Transparent,
                    Child = Icons.Create(Icons.Angle, 17, Palette.Secondary)
                };
                Locale.Tip(caption, label);
            }
            if (!independent)
            {
                // Commit once on release. Each pointer sample must not become an Undo entry.
                caption.Cursor = new Cursor(StandardCursorType.SizeWestEast);
                Point? start = null;
                decimal? before = null;
                decimal next = 0;
                caption.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(caption).Properties.IsLeftButtonPressed || box.Value == null) return;
                    before = next = box.Value.Value;
                    start = e.GetPosition(this);
                    e.Pointer.Capture(caption);
                    e.Handled = true;
                };
                caption.PointerMoved += (_, e) =>
                {
                    if (start == null || before == null) return;
                    var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1m : 1m;
                    next = Math.Clamp(before.Value + (decimal)Math.Round(e.GetPosition(this).X - start.Value.X) * step, box.Minimum, box.Maximum);
                    updating = true;
                    try { box.Value = next; } finally { updating = false; }
                };
                caption.PointerReleased += (_, e) =>
                {
                    if (start == null) return;
                    var original = before;
                    start = null;
                    e.Pointer.Capture(null);
                    updating = true;
                    try { box.Value = original; } finally { updating = false; }
                    box.Value = next;
                    e.Handled = true;
                };
                caption.PointerCaptureLost += (_, _) =>
                {
                    if (start == null) return;
                    start = null;
                    updating = true;
                    try { box.Value = before; } finally { updating = false; }
                };
            }
            transformFields.Add(box);
            row.Children.Add(Ui.Row(5, caption, box));
            return box;
        }
        var x = Field("X", t => t.X, (t, v) => t with { X = v }, -100000, 100000, "0.#");
        var y = Field("Y", t => t.Y, (t, v) => t with { Y = v }, -100000, 100000, "0.#");
        var w = Field("W", t => t.Width, (t, v) => t with { Width = v, Height = independent || constrainObjectSize ? Math.Max(1, t.Height * v / Math.Max(1e-6, t.Width)) : t.Height }, 1, 100000, "0.#");
        var h = Field("H", t => t.Height, (t, v) => t with { Height = v, Width = !independent && constrainObjectSize ? Math.Max(1, t.Width * v / Math.Max(1e-6, t.Height)) : t.Width }, 1, 100000, "0.#");
        var angle = Field("Rotation (degrees)", t => t.Rotation, (t, v) => t with { Rotation = v }, -360, 360, "0.##");
        void UpdateGeometry()
        {
            var live = CurrentLayer();
            if (live == null) return;
            updating = true;
            if (session != null && SupportsMixedGeometry(session))
            {
                var frames = session.SelectedRoots().Select(l => l.ControlTransform).ToArray();
                decimal? Common(Func<LayerTransform, double> get) =>
                    frames.All(t => Math.Abs(get(t) - get(frames[0])) < .0001) ? (decimal)get(frames[0]) : null;
                foreach (var field in transformFields) field.PlaceholderText = Locale.T("Mixed");
                x.Value = Common(t => t.X); y.Value = Common(t => t.Y);
                w.Value = Common(t => t.Width); h.Value = Common(t => t.Height);
                angle.Value = Common(t => t.Rotation);
                updating = false;
                return;
            }
            var control = session!.EditingControlTransform(live);
            x.Value = (decimal)control.X; y.Value = (decimal)control.Y;
            w.Value = (decimal)control.Width; h.Value = (decimal)control.Height;
            angle.Value = (decimal)control.Rotation;
            updating = false;
        }
        if (s.Tool == Tool.Move) refreshTransformFields = UpdateGeometry;
        refreshOptions += UpdateGeometry;
    }
}
