using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using Composa.Painting;

namespace Composa.App;

public sealed partial class MainWindow
{
    private PopupFlyoutBase? editorContextFlyout;
    private Key editorContextKey;

    private bool OpenEditorContextFromKeyboard(KeyEventArgs e, IInputElement? focused)
    {
        if (!(e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift || e.Key == Key.Apps && e.KeyModifiers == KeyModifiers.None))
            return false;
        var host = focused == canvas ? canvas as Control : (focused as Control)?
            .GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(control => control.ContextFlyout is MenuFlyout && control.FindAncestorOfType<Controls.LayersPanel>() != null);
        if (host == null) return false;
        editorContextKey = e.Key;
        host.RaiseEvent(new ContextRequestedEventArgs());
        return true;
    }

    private void OnEditorContextKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != editorContextKey) return;
        editorContextKey = Key.None;
        e.Handled = true;
    }

    private void CanvasContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (!canvas.CanOpenEditorContext || IsDragging || session is not { } current ||
            VisibleCamera != null || VisibleDepthEdit != null || VisibleSceneModel != null ||
            VisibleMockup != null || VisibleHarmonize != null || layoutProposal != null)
            return;

        Point? point = e.TryGetPosition(canvas, out var position) ? position : null;
        if (point is { } p && canvas.IsRulerPoint(p)) return;
        var onCanvas = point == null || canvas.IsCanvasPoint(point.Value);
        PopupFlyoutBase? flyout;
        Layer? highlight = null;
        if (current.TextEdit != null)
            flyout = onCanvas ? CanvasCommandFlyout(canvas.TextContextMenu()) : null;
        else if (onCanvas && current.Tool is Tool.Brush or Tool.Eraser or Tool.SpotHealing or Tool.HealingBrush or Tool.CloneStamp or Tool.Smear or Tool.Patch)
            flyout = StrokeContext(current);
        else
        {
            var transform = canvas.PreferTransformContext(point);
            var target = transform || current.Selection != null || current.IsEditingMask || current.IsEditingChannel
                ? current.ActiveLayer : canvas.ContextLayer(point);
            if (onCanvas && target != null && !current.Document.SelectedLayerIds.Contains(target.Id))
                highlight = target;
            flyout = CanvasCommandFlyout(CanvasCommands(current, target, transform, onCanvas));
        }
        if (flyout != null) ShowCanvasFlyout(current, flyout, point, highlight);
    }

    private void ChooseShapePaintTarget(Point point)
    {
        if (session is not { ActiveLayer: { Shape: not null } layer } target) return;
        var revision = target.Revision;
        var selection = target.Document.SelectedLayerIds.ToHashSet();
        MenuItem Option(string label, bool rasterize)
        {
            var item = new MenuItem { Header = Locale.T(label) };
            item.Click += (_, _) =>
            {
                if (session != target || target.Revision != revision || target.ActiveLayer != layer ||
                    !selection.SetEquals(target.Document.SelectedLayerIds) || target.Tool != Tool.Brush ||
                    target.IsEditingMask || target.IsEditingChannel || target.PixelsLocked(layer) ||
                    !target.Document.IsEffectivelyVisible(layer) || target.IsInteracting || IsDragging) return;
                try
                {
                    if (rasterize) target.RasterizeShape(layer);
                    else target.AddBlankLayer();
                }
                catch (InvalidOperationException error) { ShowProblem(error.Message); }
            };
            return item;
        }
        var menu = CanvasCommandFlyout([new MenuItem { Header = Locale.T("Paint on a shape"), IsEnabled = false },
            Option("Create layer above", false), Option("Rasterize Layer", true)]);
        ShowCanvasFlyout(target, menu!, point, null);
    }

    private void ShowCanvasFlyout(EditorSession current, PopupFlyoutBase flyout, Point? point, Layer? highlight)
    {
        editorContextFlyout?.Hide();
        editorContextFlyout = flyout;
        var previous = FocusManager?.GetFocusedElement();
        flyout.Closed += (_, _) =>
        {
            if (editorContextFlyout != flyout) return;
            if (flyout is Flyout) canvas.PreviewContextBrush(null);
            canvas.PreviewContextLayer(null);
            editorContextFlyout = null;
            Dispatcher.UIThread.Post(() =>
            {
                if (session != current || editorContextFlyout != null) return;
                var focused = FocusManager?.GetFocusedElement();
                if (focused is Visual visual && visual.IsAttachedToVisualTree() && focused != canvas) return;
                if (previous is Visual old && old.IsAttachedToVisualTree() && current.TextEdit == null)
                    previous.Focus();
                else
                    canvas.Focus();
            });
        };
        flyout.OverlayDismissEventPassThrough = false;
        flyout.HorizontalOffset = 8;
        flyout.VerticalOffset = 8;
        if (point == null) flyout.Placement = PlacementMode.Center;
        flyout.ShowAt(canvas, point != null);
        if (!flyout.IsOpen) editorContextFlyout = null;
        else if (flyout is Flyout && current.Tool != Tool.Patch) canvas.PreviewContextBrush(point);
        else if (highlight != null) canvas.PreviewContextLayer(highlight);
    }

    private static MenuFlyout? CanvasCommandFlyout(IEnumerable<object> entries)
    {
        var menu = new MenuFlyout();
        menu.FlyoutPresenterClasses.Add("editor-context");
        foreach (var entry in entries) menu.Items.Add(entry);
        return menu.Items.Count > 0 ? menu : null;
    }

    private IEnumerable<object> CanvasCommands(EditorSession current, Layer? target, bool transform, bool onCanvas)
    {
        var selected = target != null && current.Document.SelectedLayerIds.Contains(target.Id);
        var several = selected && current.Document.SelectedLayerIds.Count > 1;
        var targetId = target?.Id;
        var selection = current.Document.SelectedLayerIds.ToHashSet();
        bool StillCurrent() => session == current && canvas.CanOpenEditorContext && !IsDragging &&
            selection.SetEquals(current.Document.SelectedLayerIds) &&
            (targetId == null || ReferenceEquals(current.Document.Find(targetId.Value), target));

        MenuItem Item(string id, string? header = null, Func<bool>? enabled = null, Action? action = null, bool targetLayer = true)
        {
            var command = commands.First(c => c.Id == id);
            var result = new MenuItem
            {
                Header = header == null ? command.Item?.Header ?? Locale.T(command.Title) : Locale.T(header),
                InputGesture = command.Gesture,
                IsEnabled = (enabled?.Invoke() ?? (!targetLayer || selected || target == null ? command.Enabled?.Invoke() != false : true))
            };
            result.Click += (_, _) =>
            {
                if (!StillCurrent() || enabled?.Invoke() == false) return;
                if (targetLayer && targetId is { } layerId && !selected) current.SelectLayer(layerId);
                Execute(action == null ? command : new Shortcut(command.Id, command.Title, command.Group,
                    command.Gesture, action, viewOnly: command.ViewOnly));
            };
            return result;
        }
        bool CanTransform() => selected ? current.TransformTargets().Count > 0 || current.IndependentMaskTarget != null
            : target?.Pixels != null && !current.PositionLocked(target);
        bool CanMockup() => target != null && !several && CanStartSmartMockupFor(current, target);
        MenuItem Mockup() => Item("Smart Mockup", enabled: CanMockup, action: () => StartSmartMockup(target));

        if (!onCanvas || current.IsEditingChannel ||
            current.Selection == null && (target == null || current.IsEditingMask && !transform))
        {
            yield return Item("Fit Canvas", targetLayer: false);
            yield return Item("Actual Pixels", targetLayer: false);
            yield break;
        }

        if (transform)
        {
            yield return Item("Warp");
            yield return new Separator();
            foreach (var id in new[] { "Rotate Layer 90° Clockwise", "Rotate Layer 90° Counterclockwise", "Rotate Layer 180°" })
                yield return Item(id, enabled: CanTransform);
            yield return new Separator();
            yield return Item("Flip Layer Horizontal", enabled: CanTransform);
            yield return Item("Flip Layer Vertical", enabled: CanTransform);
            if (target != null && !several && !current.IsEditingMask && !current.IsEditingChannel)
            {
                yield return new Separator();
                yield return Mockup();
            }
            yield break;
        }

        if (current.Selection != null)
        {
            yield return Item("Copy", targetLayer: false);
            yield return Item("Duplicate Layer / Layer via Copy", enabled: () => target?.Pixels != null, targetLayer: false);
            yield return new Separator();
            yield return Item("Select and Mask", targetLayer: false);
            yield return Item("Add Layer Mask", enabled: () => target != null && current.CanAddMask(target), action: () => current.AddMask(target!), targetLayer: false);
            foreach (var id in new[] { "Feather", "Inverse", "Deselect" })
                yield return Item(id, targetLayer: false);
            yield return new Separator();
            yield return Item("Content-Aware Fill", targetLayer: false);
            yield return Item("Content-Aware Fill Workspace", targetLayer: false);
            yield break;
        }

        if (target == null) yield break;
        if (several)
        {
            yield return Item("Transform Layer", enabled: CanTransform);
            yield return Item("Duplicate Layer / Layer via Copy", "Duplicate Layers");
            yield return new Separator();
            yield return Item("Group Selected Layers");
            yield return Item("Merge Down", current.MergeTitle, () => current.CanMerge);
            yield return Item("Delete Layer", "Delete Selected Layers",
                () => current.SelectedRoots().Any(layer => !current.IsLocked(layer)), current.DeleteSelectedLayers);
            yield break;
        }

        if (target.Text != null)
        {
            yield return Item("Edit Text", enabled: () => !current.PixelsLocked(target));
            yield return new Separator();
        }
        if (target.Shape != null)
        {
            var properties = Item("Transform Layer", "Shape Properties…", () => true,
                () => { SelectTool(Tool.Shape); RevealPropertyPane(); });
            properties.InputGesture = null;
            yield return properties;
            if (target.Shape.Kind != ShapeKind.Line)
                yield return Item("Layer's Pixels", "Path to selection", () => true, () => current.PathToSelection(target));
            if (current.CanCreateTextOnPath(target))
                yield return Item("Edit Text", "Text on Path…", () => true,
                    () => { if (current.BeginTextOnPath(target) is { } layer) BeginTextEdit(layer); });
            if (target.Shape.Path?.IsFullyClosed == true)
            {
                var masks = new MenuItem { Header = Locale.T("Use path as vector mask") };
                foreach (var candidate in current.Document.AllLayers().Where(layer => layer != target && layer.Pixels != null))
                {
                    var entry = Item("Layer's Pixels", enabled: () => !current.PixelsLocked(candidate) && candidate.Matrix.TryInvert(out _),
                        action: () => current.ApplyPathAsVectorMask(target, candidate), targetLayer: false);
                    entry.Header = candidate.Name;
                    masks.Items.Add(entry);
                }
                masks.IsEnabled = masks.Items.Count > 0;
                yield return masks;
            }
            yield return new Separator();
        }
        yield return Item("Transform Layer", enabled: CanTransform);
        if (target.Shape == null)
        {
            yield return Item("Duplicate Layer / Layer via Copy");
            yield return Item("Rename Layer");
        }
        if (target.IsLive)
            yield return Item("Rasterize Layer", enabled: () => !current.PixelsLocked(target));
        else
        {
            yield return new Separator();
            yield return Item("Add Layer Mask", enabled: () => target.Mask == null && !current.PixelsLocked(target));
            yield return Item("Invert Layer Mask", enabled: () => target.Mask != null && !current.PixelsLocked(target));
            yield return Item("Layer's Pixels", enabled: () => target.Pixels != null);
            yield return new Separator();
            yield return Item("Merge Down", target.IsGroup ? "Merge Group" : "Merge Down",
                () => selected ? current.CanMerge : current.CanMergeLayer(target));
        }
        yield return new Separator();
        yield return Mockup();
        if (!target.IsLive)
        {
            yield return new Separator();
            yield return Item("Delete Layer", enabled: () => !current.IsLocked(target), action: current.DeleteSelectedLayers);
        }
    }

    private void RevealPropertyPane()
    {
        if (settings.CanvasOnly) SetCanvasOnly(false);
        var section = dock.Section("Properties");
        dock.SetVisible(section, true);
        dock.SetTemporaryCollapse(section, false);
        dock.Activate(section);
        RebuildPropertyContent();
    }

    private Flyout StrokeContext(EditorSession target)
    {
        var tool = target.Tool;
        var panel = Ui.Column(6);
        var flyout = new Flyout { Content = panel };
        flyout.FlyoutPresenterClasses.Add("editor-tool-context");
        panel.Width = 316;
        panel.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || FocusManager?.GetFocusedElement() is TextBox) return;
            flyout.Hide();
            e.Handled = true;
        });
        bool Current() => session == target && target.Tool == tool;
        void Update(BrushSettings value)
        {
            if (!Current()) return;
            target.Brush = value.ForEditor();
            canvas.InvalidateBrushCursor();
            refreshOptions?.Invoke();
            RememberToolSettings();
        }
        if (tool is Tool.CloneStamp or Tool.Patch)
        {
            var modes = Ui.Row(5);
            foreach (var mode in new[] { Tool.CloneStamp, Tool.Patch })
            {
                var button = Ui.TextButton(mode == Tool.CloneStamp ? "Clone Stamp" : "Patch", () =>
                {
                    flyout.Hide();
                    if (Current()) SelectTool(mode);
                });
                button.CornerRadius = new CornerRadius(15);
                if (tool == mode)
                {
                    button.Classes.Add("context-mode-selected");
                    button.Background = Palette.Foreground;
                    button.Foreground = Palette.Window;
                }
                modes.Children.Add(button);
            }
            panel.Children.Add(Ui.Row(7, Ui.Label(Locale.T("Stamp mode")), modes));
        }
        if (tool == Tool.Patch)
        {
            var deselect = commands.First(command => command.Id == "Deselect");
            var clear = Ui.TextButton("Deselect", () =>
            {
                flyout.Hide();
                if (Current()) Execute(deselect);
            });
            var label = new DockPanel { LastChildFill = true };
            if (deselect.Gesture != null)
            {
                var key = Ui.Label(Shortcut.Label(deselect.Gesture), Palette.Secondary);
                key.Margin = new Thickness(14, 0, 0, 0);
                DockPanel.SetDock(key, Dock.Right);
                label.Children.Add(key);
            }
            label.Children.Add(Ui.Label(Locale.T("Deselect")));
            clear.Content = label;
            clear.HorizontalAlignment = HorizontalAlignment.Stretch;
            clear.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            clear.Classes.Add("flat");
            clear.IsEnabled = target.Selection != null;
            panel.Children.Add(Ui.Separator(false));
            panel.Children.Add(clear);
            return flyout;
        }

        var name = tool switch
        {
            Tool.Brush => "Brush", Tool.Eraser => "Eraser", Tool.SpotHealing => "Spot Healing",
            Tool.CloneStamp => "Clone Stamp", Tool.HealingBrush => "Healing Brush", _ => "Smear"
        };
        if (tool != Tool.CloneStamp) panel.Children.Add(Ui.Label(Locale.T(name), weight: Avalonia.Media.FontWeight.SemiBold));
        var fields = new List<(Controls.SliderField Field, Func<double> Read)>();
        void Field(string caption, string unit, double min, double max,
            Func<BrushSettings, double> read, Func<BrushSettings, double, BrushSettings> edit)
        {
            var entry = Ui.SliderField(caption, read(target.Brush), min, max,
                value => Update(edit(target.Brush, value)));
            entry.Width = panel.Width;
            entry.SetValue(Palette.UpdatedControlsProperty, true);
            entry.AbsoluteTrack = true;
            entry.Unit = " " + unit;
            fields.Add((entry, () => read(target.Brush)));
            panel.Children.Add(entry);
        }
        Field("Size", "px", 1, BrushSettings.MaxEditorDiameter, brush => brush.Size, (brush, size) => brush with { Size = size });
        Field("Hardness", "%", 0, 100, brush => brush.Hardness * 100, (brush, value) => brush with { Hardness = value / 100 });
        if (tool != Tool.SpotHealing)
            Field(tool == Tool.Smear ? "Strength" : "Opacity", "%", 1, 100, brush => brush.Opacity * 100, (brush, value) => brush with { Opacity = value / 100 });
        if (tool is Tool.Brush or Tool.Eraser)
        {
            Field("Flow", "%", 1, 100, brush => brush.Flow * 100, (brush, value) => brush with { Flow = value / 100 });
            panel.Children.Add(Ui.Separator(false));
            panel.Children.Add(Ui.Label(Locale.T(tool == Tool.Brush ? "Brush presets" : "Eraser presets"), Palette.Secondary));
            panel.Children.Add(BuildContextBrushPresets(target, value =>
            {
                Update(value);
                foreach (var (field, read) in fields) field.Value = read();
            }));
        }
        if (tool is Tool.SpotHealing or Tool.CloneStamp or Tool.HealingBrush)
        {
            var sample = new ToggleSwitch { Name = "ContextSampleAllLayers", IsChecked = target.RetouchSampleAllLayers,
                OffContent = Locale.T("Sample all layers"), OnContent = Locale.T("Sample all layers") };
            sample.IsCheckedChanged += (_, _) =>
            {
                if (!Current()) return;
                target.RetouchSampleAllLayers = sample.IsChecked == true;
                refreshOptions?.Invoke();
                RememberToolSettings();
            };
            panel.Children.Add(Ui.Separator(false));
            panel.Children.Add(sample);
        }
        return flyout;
    }
}
