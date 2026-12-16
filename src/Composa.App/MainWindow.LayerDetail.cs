using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.LogicalTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Task NewEffect(LayerEffectKind kind)
    {
        if (session?.ActiveLayer is not { Pixels: not null } layer)
            ShowProblem("Select a layer with pixels to add an effect to.");
        else if (session.CanAddEffect && !IsDragging && !editingFilterProperties && HasStandardOptions)
        {
            session.FinishText();
            if (!session.IsInteracting && session.ActiveLayer == layer)
            {
                session.ClearLayerDetail();
                if (session.AddEffect(layer, kind)) ShowLayerDetail(session);
            }
        }
        return Task.CompletedTask;
    }

    private bool SelectDetailLayer(Layer layer)
    {
        if (session is not { } target || target.Document.Find(layer.Id) != layer ||
            IsDragging || editingFilterProperties || !HasStandardOptions) return false;
        target.FinishText();
        if (target.IsInteracting) return false;
        target.SelectLayer(layer.Id);
        if (target.IsEditingMask || target.IsEditingChannel) target.EditRgbChannels(changeView: false);
        return target.ActiveLayer == layer;
    }

    private Task EditEffect(Layer layer, LayerEffectKind kind, int index = -1)
    {
        if (layer.Effects?.Instance(kind, index) != null && SelectDetailLayer(layer))
        {
            session!.SelectEffect(layer, kind, index);
            ShowLayerDetail(session);
        }
        return Task.CompletedTask;
    }

    private Task SmartFilterBlending(Layer layer, SmartFilter filter)
    {
        if (layer.SmartFilters.Any(f => f.Id == filter.Id) && SelectDetailLayer(layer))
        {
            session!.SelectedFilterBlending = (layer.Id, filter.Id);
            ShowLayerDetail(session);
        }
        return Task.CompletedTask;
    }

    private void ShowLayerDetail(EditorSession target)
    {
        target.NotifyLayersChanged();
        RevealPropertyPane();
        propertiesView.Offset = default;
        canvas.Focus();
    }

    private void ReturnToLayer(EditorSession target)
    {
        if (session != target) return;
        target.ClearLayerDetail();
        target.NotifyLayersChanged();
        propertiesView.Offset = default;
        canvas.Focus();
    }

    private void BuildLayerDetail(StackPanel body, EditorSession target, Layer layer)
    {
        var effect = target.SelectedEffect;
        var effectIndex = target.SelectedEffectIndex;
        var blending = target.SelectedFilterBlending;
        var filter = layer.SmartFilters.FirstOrDefault(f => f.Id == blending?.FilterId);
        var displayed = layer.Effects;
        bool Bound() => session == target && target.ActiveLayer == layer && propertiesView.Content == body &&
            target.Document.SelectedLayerIds.Count == 1 && !target.IsEditingMask && !target.IsEditingChannel &&
            target.SelectedEffect == effect && target.SelectedEffectIndex == effectIndex && target.SelectedFilterBlending == blending;
        bool CanChange() => Bound() && !target.IsInteracting && !editingFilterProperties &&
            !(effect != null ? target.IsLocked(layer) : target.PixelsLocked(layer));
        var back = Ui.IconButton(Icons.ChevronLeft, "Back to layer", () => { if (Bound()) ReturnToLayer(target); });
        back.Name = "BackToLayer";
        var caption = Ui.Label(layer.Name, Palette.Secondary, 12);
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Children.Add(caption);

        // Keep the focused editor through its own notifications. Rebuild when a different
        // command replaces the values. Undo replaces the layer itself in DescribeOptions.
        bool updating = false;
        refreshOptions += () =>
        {
            if (updating || !Bound()) return;
            caption.Text = layer.Name;
            if (effect != null ? displayed != layer.Effects : filter != layer.SmartFilters.FirstOrDefault(f => f.Id == blending?.FilterId))
                RebuildPropertyContent();
        };
        bool scrubbing = false;
        long? sample = null;
        GradientEditor? gradient = null;
        void Change(Action<long?> change)
        {
            if (updating || !CanChange()) return;
            var before = target.History.CurrentId;
            updating = true;
            try
            {
                change(scrubbing || gradient?.MergeChange == true ? sample : null);
                if (before != target.History.CurrentId) sample = target.History.CurrentId;
                displayed = layer.Effects;
                filter = layer.SmartFilters.FirstOrDefault(f => f.Id == blending?.FilterId);
            }
            catch (InvalidOperationException error) { ShowProblem(error.Message); }
            finally { updating = false; }
        }

        if (effect is { Kind: var kind } && displayed != null)
        {
            body.Name = "LayerEffectProperties";
            body.Spacing = 6;
            body.IsEnabled = !target.IsLocked(layer);
            var index = displayed.IndexOf(kind, effectIndex);
            if (index < 0) return;
            LayerEffects Read() => displayed!.Instance(kind, index)!;
            var enabled = Read().IsEnabled(kind);
            var reset = PanelParameter.ResetButton("ResetEffect", "Reset", () =>
            {
                if (!CanChange() || layer.Effects is not { } current) return;
                var defaults = EditorSession.AddDefaultStyleEffect(LayerEffects.Empty, kind, (uint)target.Foreground, (uint)target.Background | 0xFF000000);
                target.ChangeEffect(layer, kind, defaults.WithEnabled(kind, enabled), index: index);
            });
            var remove = Ui.IconButton(Icons.Trash, "Delete Effect", () =>
            {
                if (CanChange()) target.RemoveEffect(layer, kind, index);
            });
            remove.Name = "RemoveEffect";
            reset.IsEnabled = remove.IsEnabled = body.IsEnabled;
            SetPropertiesHeading(Locale.T(LayerEffects.DisplayName(kind)) + displayed.NumberSuffix(kind, index), Ui.Row(3, back, reset, remove));
            var toggle = Ui.Switch("Enabled", enabled, _ => { if (CanChange()) target.ToggleEffect(layer, kind, index); });
            toggle.Name = "EffectEnabled";
            var more = Ui.IconButton(Icons.MoreActions, "Layer Effects", () => { });
            more.Name = "EffectActions";
            var actions = new ContextMenu();
            void AddCommand(string name, bool available, Action run)
            {
                var command = new MenuItem { Header = Locale.T(name), IsEnabled = available };
                command.Click += (_, _) => { if (CanChange()) run(); };
                actions.Items.Add(command);
            }
            AddCommand("Duplicate", displayed.Count < LayerEffects.MaxInstances, () => target.DuplicateEffect(layer, kind, index));
            AddCommand("Move Up", index > 0, () => target.MoveEffect(layer, kind, index, -1));
            AddCommand("Move Down", index + 1 < displayed.Count, () => target.MoveEffect(layer, kind, index, 1));
            more.ContextMenu = actions;
            more.Click += (_, _) => actions.Open(more);
            var resolve = InspectorLayerTarget(target, layer.Id);
            body.Children.Add(PaintLayout.Columns("*,Auto,Auto", 5, toggle, AddEffectButton(resolve), more));
            if (kind is LayerEffectKind.DropShadow or LayerEffectKind.InnerShadow && enabled && target.Tool == Tool.Move && layer.Visible && body.IsEnabled)
                body.Children.Add(Ui.Label(Locale.T("Drag the shadow point on the canvas"), Palette.Secondary, 12));
            void Pick(ColorSwatch anchor, SKColor initial, Action<SKColor> update)
            {
                if (!CanChange() || !CanPickColor || layer.Effects is not { } original) return;
                var edit = new ColorEdit(this, target, "Edit " + LayerEffects.DisplayName(kind));
                var picker = ColorPicker(target, initial);
                picker.Changed += value => edit.Preview(() =>
                {
                    target.SetEffects(layer, original.ReplaceInstance(kind, index, original.Instance(kind, index)!.WithColor(kind, (uint)value.WithAlpha(initial.Alpha))));
                    displayed = layer.Effects;
                    update(value);
                });
                _ = ShowLocalColor(anchor, "Color", picker, picker.Set, edit);
            }
            var controls = EffectsDialog.BuildSettings(this, target.Document.Profile, kind, Read,
                next =>
                {
                    if (gradient?.PreviewingStop == true && Bound() && target.IsInteracting && layer.Effects is { } original)
                    {
                        target.SetEffects(layer, original.ReplaceInstance(kind, index, next));
                        displayed = layer.Effects;
                    }
                    else Change(previous => target.ChangeEffect(layer, kind, next, previous, index));
                }, showPicker: Pick);
            body.Children.Add(controls);
            if (displayed.Count > 1) AddEffectList(body, resolve, index);
            gradient = controls.GetLogicalDescendants().OfType<GradientEditor>().FirstOrDefault();
            if (gradient != null) gradient.PickStop = (anchor, initial, apply) =>
            {
                if (CanChange()) PickGradientStop(target, anchor, initial, apply, "Edit " + LayerEffects.DisplayName(kind));
            };
        }
        else if (filter != null)
        {
            body.Name = "SmartFilterBlendingProperties";
            body.IsEnabled = !target.PixelsLocked(layer);
            SetPropertiesHeading("Smart Filter Blending", back);
            body.Children.Add(Ui.Label(Locale.T(FilterSettings.DisplayName(filter.Settings.Kind)), Palette.Subheading, 13, FontWeight.SemiBold));
            void Blend(BlendMode? mode, double? opacity)
            {
                if (filter == null || !layer.SmartFilters.Contains(filter) ||
                    (mode ?? filter.Blend) == filter.Blend && (opacity ?? filter.Opacity) == filter.Opacity) return;
                Change(previous => Busy(() => target.ChangeSmartFilter(layer, filter.Id, blend: mode, opacity: opacity, previousSample: previous)));
            }
            body.Children.Add(PanelParameter.Labeled("Blend Mode", Ui.Combo(BlendModeExtensions.Groups.SelectMany(g => g)
                .Where(b => b != BlendMode.PassThrough).ToArray(), filter.Blend, b => b.DisplayName(), b => Blend(b, null), double.NaN)));
            body.Children.Add(PanelParameter.Create("Opacity", filter.Opacity * 100, 0, 100, v => Blend(null, v / 100), unit: "%", reset: 100));
        }

        foreach (var field in body.GetLogicalDescendants().OfType<SliderField>())
            field.ScrubStateChanged += active => { scrubbing = active; sample = null; };
    }
}
