using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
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
        if (target.SelectedFilterBlending != null) propertiesView.Offset = default;
        canvas.Focus();
    }

    private void ReturnToLayer(EditorSession target)
    {
        if (session != target) return;
        var blending = target.SelectedFilterBlending != null;
        target.ClearLayerDetail();
        target.NotifyLayersChanged();
        if (blending) propertiesView.Offset = default;
        canvas.Focus();
    }

    // The inspector stays bound to the object while one instance is edited beside its row.
    // A rebuild replaces the anchor and must not clear the selection when retiring the old card.
    private StackPanel? effectPopup;

    private void SyncEffectPopup(EditorSession target, StackPanel properties)
    {
        if (effectPopup != null)
        {
            var previous = effectPopup;
            effectPopup = null;
            if (InspectorPopupContent == previous) CloseInspectorPopup();
        }
        if (target.SelectedEffect is not { } effect || target.ActiveLayer is not { Effects: { } effects } layer ||
            effect.LayerId != layer.Id) return;
        var index = effects.IndexOf(effect.Kind, target.SelectedEffectIndex);
        if (index < 0) return;
        var anchor = properties.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "InspectEffect" + index);
        if (anchor == null) return;
        var card = new StackPanel { Name = "LayerEffectProperties", Spacing = 8 };
        effectPopup = card;
        BuildLayerDetail(card, target, layer);
        void Reveal()
        {
            if (effectPopup == card && propertiesView.Content == properties) anchor.BringIntoView();
        }
        Reveal();
        Avalonia.Threading.Dispatcher.UIThread.Post(Reveal, Avalonia.Threading.DispatcherPriority.Loaded);
        ShowInspectorPopup(anchor, card, 304, () =>
        {
            if (effectPopup != card) return;
            effectPopup = null;
            if (session == target && target.ActiveLayer == layer && target.SelectedEffect == effect &&
                layer.Effects?.IndexOf(effect.Kind, target.SelectedEffectIndex) == index)
            {
                target.ClearLayerDetail();
                target.NotifyLayersChanged();
            }
        }, keepCanvas: effect.Kind is LayerEffectKind.DropShadow or LayerEffectKind.InnerShadow);
    }

    // XY and angle/distance are two views of the same stored offset, in layer pixels.
    private Control ShadowSettings(EditorSession target, LayerEffectKind kind, Func<LayerEffects> read,
        Action<LayerEffects> set, Action<ColorSwatch, SKColor, Action<SKColor>> pick, StackPanel tools)
    {
        bool inner = kind == LayerEffectKind.InnerShadow;
        ShadowEffect Shadow() => (inner ? read().InnerShadow : read().Shadow)!;
        var initial = Shadow();
        var offset = initial.Offset;
        bool syncing = false;
        NumericUpDown? x = null, y = null, opacity = null;
        SliderField? angle = null, distance = null, opacityTrack = null;

        void Change(ShadowEffect next)
        {
            if (syncing) return;
            set(inner ? read() with { InnerShadow = next } : read() with { Shadow = next });
            var current = Shadow();
            syncing = true;
            try
            {
                x!.Value = (decimal)Math.Round(current.Offset.X, 2);
                y!.Value = (decimal)Math.Round(current.Offset.Y, 2);
                angle!.Value = current.Angle;
                distance!.Value = current.Distance;
                opacity!.Value = (decimal)Math.Round(current.Opacity * 100, 2);
                opacityTrack!.Value = current.Opacity * 100;
            }
            finally { syncing = false; }
        }
        void Position(double dx, double dy)
        {
            if (syncing) return;
            var length = Math.Sqrt(dx * dx + dy * dy);
            Change(Shadow() with
            {
                Distance = Math.Min(ShadowEffect.MaxDistance, length),
                Angle = length < .001 ? Shadow().Angle : Math.Atan2(dy, -dx) * 180 / Math.PI
            });
        }
        NumericUpDown Number(string name, double value, double min, double max, Action<double> changed)
        {
            var number = Ui.Number(Math.Round(value, 2), min, max, changed, format: "0.##", width: double.NaN);
            number.Name = "Effect" + name.Replace(" ", "");
            Avalonia.Automation.AutomationProperties.SetName(number, Locale.T(name));
            number.Background = Brushes.Transparent;
            number.BorderThickness = number.Padding = default;
            number.FontSize = 12.5;
            number.MinWidth = 0;
            number.HorizontalAlignment = HorizontalAlignment.Stretch;
            return number;
        }
        Border Box(Control content) => new()
        {
            Child = content, Background = Palette.Field, CornerRadius = Palette.FieldRadius,
            Height = PanelParameter.ControlHeight, Padding = new Thickness(7, 0), ClipToBounds = true
        };
        Control Axis(string label, NumericUpDown field) => Box(PaintLayout.Columns("Auto,*", 5, PaintLayout.Caption(label), field));
        x = Number("Offset X", offset.X, -ShadowEffect.MaxDistance, ShadowEffect.MaxDistance,
            v => Position(v, Shadow().Offset.Y));
        y = Number("Offset Y", offset.Y, -ShadowEffect.MaxDistance, ShadowEffect.MaxDistance,
            v => Position(Shadow().Offset.X, v));
        const int labelWidth = 94;
        var xy = PaintLayout.Columns("86,*,*", 8, PaintLayout.Caption(Locale.T("Offset")), Axis("X", x), Axis("Y", y));
        var blur = PanelParameter.Create("Blur", initial.Blur, 0, ShadowEffect.MaxBlur,
            v => Change(Shadow() with { Blur = v }), labelWidth: labelWidth, reset: initial.Blur, unit: " px", trackCeiling: 100);
        var color = PaintLayout.InlineColor(this, target.Document.Profile, "EffectColorHex", "Color", initial.Color,
            v => Change(Shadow() with { Color = v }), pick);
        opacity = Number("Opacity", initial.Opacity * 100, 0, 100, v => Change(Shadow() with { Opacity = v / 100 }));
        opacity.TextAlignment = Avalonia.Media.TextAlignment.Right;
        var rule = new Border { Width = 1, Height = 15, Background = Palette.Rule };
        var paint = Box(PaintLayout.Columns("*,Auto,38,Auto", 2, color, rule, opacity, PaintLayout.Caption("%")));
        var colorRow = PaintLayout.Columns("86,*", 8, PaintLayout.Caption(Locale.T("Color")), paint);
        angle = PanelParameter.Create("Angle", initial.Angle, -360, 360, v => Change(Shadow() with { Angle = v }),
            labelWidth: labelWidth, unit: "°", reset: initial.Angle);
        distance = PanelParameter.Create("Distance", initial.Distance, 0, ShadowEffect.MaxDistance,
            v => Change(Shadow() with { Distance = v }), labelWidth: labelWidth, unit: " px", reset: initial.Distance,
            trackCeiling: inner ? 50 : 100);
        opacityTrack = PanelParameter.Create("Opacity", initial.Opacity * 100, 0, 100,
            v => Change(Shadow() with { Opacity = v / 100 }), labelWidth: labelWidth, unit: "%", reset: initial.Opacity * 100);
        var extra = Ui.Column(6, angle, distance, opacityTrack);
        extra.IsVisible = false;
        var expand = Ui.IconButton(Icons.Sliders, "Advanced settings", () => extra.IsVisible = !extra.IsVisible);
        expand.Name = "ShadowAdvanced";
        Locale.Tip(expand, Locale.T("Angle") + " · " + Locale.T("Distance") + " · " + Locale.T("Opacity"));
        tools.Children.Insert(0, expand);
        return Ui.Column(7, xy, blur, colorRow, extra);
    }

    private void BuildLayerDetail(StackPanel body, EditorSession target, Layer layer)
    {
        var effect = target.SelectedEffect;
        var effectIndex = target.SelectedEffectIndex;
        var blending = target.SelectedFilterBlending;
        var filter = layer.SmartFilters.FirstOrDefault(f => f.Id == blending?.FilterId);
        var displayed = layer.Effects;
        bool Bound() => session == target && target.ActiveLayer == layer &&
            (effect != null ? effectPopup == body : propertiesView.Content == body) &&
            target.Document.SelectedLayerIds.Count == 1 && !target.IsEditingMask && !target.IsEditingChannel &&
            target.SelectedEffect == effect && target.SelectedEffectIndex == effectIndex && target.SelectedFilterBlending == blending;
        bool CanChange() => Bound() && !target.IsInteracting && !editingFilterProperties &&
            !(effect != null ? target.IsLocked(layer) : target.PixelsLocked(layer));
        var back = Ui.IconButton(effect != null ? Icons.Close : Icons.ChevronLeft, effect != null ? "Close" : "Back to layer", () => { if (Bound()) ReturnToLayer(target); });
        back.Name = "BackToLayer";
        var caption = Ui.Label(layer.Name, Palette.Secondary, 12);
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        if (effect == null) body.Children.Add(caption);

        // Keep the focused editor through its own notifications. Rebuild when a different
        // command replaces the values. Undo replaces the layer itself in DescribeOptions.
        bool updating = false;
        void RefreshDetail()
        {
            if (updating || !Bound()) return;
            caption.Text = layer.Name;
            if (effect != null ? displayed != layer.Effects : filter != layer.SmartFilters.FirstOrDefault(f => f.Id == blending?.FilterId))
                RebuildPropertyContent();
        }
        refreshOptions += RefreshDetail;
        if (effect != null) body.DetachedFromVisualTree += (_, _) =>
        {
            refreshOptions -= RefreshDetail;
            refreshPropertyOptions -= RefreshDetail;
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
            bool editable = !target.IsLocked(layer);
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
            reset.IsEnabled = remove.IsEnabled = editable;
            var title = Ui.Label(Locale.T(LayerEffects.DisplayName(kind)) + displayed.NumberSuffix(kind, index), Palette.Foreground, 13, FontWeight.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            body.Children.Add(PaintLayout.Columns("Auto,*,Auto", 6, Icons.Create(EffectSymbol(kind), 16, Palette.Subheading),
                title, Ui.Row(1, reset, remove, back)));
            body.Children.Add(InspectorRule());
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
            more.IsEnabled = toggle.IsEnabled = editable;
            var tools = Ui.Row(2, more);
            body.Children.Add(PaintLayout.Columns("*,Auto", 5, toggle, tools));
            if (kind is LayerEffectKind.DropShadow or LayerEffectKind.InnerShadow && enabled && target.Tool == Tool.Move && layer.Visible && editable)
                Locale.Tip(title, "Drag the shadow point on the canvas");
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
            void Set(LayerEffects next)
            {
                if (gradient?.PreviewingStop == true && Bound() && target.IsInteracting && layer.Effects is { } original)
                {
                    target.SetEffects(layer, original.ReplaceInstance(kind, index, next));
                    displayed = layer.Effects;
                }
                else Change(previous => target.ChangeEffect(layer, kind, next, previous, index));
            }
            var controls = kind is LayerEffectKind.DropShadow or LayerEffectKind.InnerShadow
                ? ShadowSettings(target, kind, Read, Set, Pick, tools)
                : EffectsDialog.BuildSettings(this, target.Document.Profile, kind, Read, Set, showPicker: Pick);
            controls.IsEnabled = editable;
            body.Children.Add(controls);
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
