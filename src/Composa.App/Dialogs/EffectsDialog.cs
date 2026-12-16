using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;

namespace Composa.App.Dialogs;

/// <summary>One effect's controls, bound to the layer that opened the panel. Changes preview on the canvas.</summary>
public static class EffectsDialog
{
    /// <summary>
    /// Edits one effect of a layer. Every change is written to the layer at once so the canvas follows; the caller
    /// wraps the call in Begin/Commit (or Cancel), so the whole dialog undoes as one step.
    /// </summary>
    public static async Task<bool> Edit(Window owner, EditorSession session, Layer layer, LayerEffectKind kind,
        Func<string, Control, Task<bool>>? showProperties = null)
    {
        var effects = layer.Effects ?? LayerEffects.Empty;
        if (!effects.Contains(kind)) return false;
        var rows = BuildSettings(owner, session.Document.Profile, kind, () => effects, next =>
        {
            effects = next;
            session.SetEffects(layer, next);
        }, showProperties != null);
        var title = LayerEffects.DisplayName(kind);
        if (showProperties != null) return await showProperties(title, rows);
        var panel = new ScrollViewer
        {
            Width = DialogWidth, MaxHeight = Math.Max(180, owner.Bounds.Height - 140),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = rows
        };
        var dialog = new DialogWindow(title, panel);
        return await dialog.Ask(owner);
    }

    private const double DialogWidth = 304;

    internal static Control BuildSettings(Window owner, RgbProfile profile, LayerEffectKind kind, Func<LayerEffects> read,
        Action<LayerEffects> set, bool inProperties = true,
        Action<ColorSwatch, SkiaSharp.SKColor, Action<SkiaSharp.SKColor>>? showPicker = null)
    {
        var effects = read();
        void Update(Func<LayerEffects, LayerEffects> change) => set(change(read()));
        var rows = new StackPanel { Spacing = inProperties ? 5 : 8 };
        const double labelWidth = PanelParameter.LabelWidth;
        SliderField Slider(string label, double value, double min, double max, Action<double> changed, double? trackCeiling = null)
        {
            var field = new SliderField(label, value, min, max)
            {
                Width = double.NaN, Height = PanelParameter.ControlHeight, AbsoluteTrack = true, PanelLabelWidth = labelWidth,
                Reset = value,
                TrackCeiling = trackCeiling, Unit = label is "Opacity" or "Scale" ? "%" : label == "Angle" ? "°" : " px"
            };
            AutomationProperties.SetName(field, Locale.T(label));
            field.Changed += changed;
            return field;
        }
        Control Angle(double value, Action<double> changed)
        {
            if (inProperties) return Slider("Angle", value, -180, 180, changed);
            var row = Ui.AngleField("Angle", value, -180, 180, changed, DialogWidth);
            var number = ((StackPanel)row).Children.OfType<SliderField>().Single();
            number.Width = DialogWidth - AngleDial.DefaultSize - 10;
            number.PanelLabelWidth = labelWidth - AngleDial.DefaultSize - 10;
            number.Unit = "°";
            number.AbsoluteTrack = true;
            return row;
        }
        Control Labeled(string label, Control control)
        {
            var caption = PaintLayout.Caption(Locale.T(label));
            caption.Margin = new Thickness(2, 0, 0, 0);
            return PaintLayout.Columns($"{labelWidth - 8},*", 8, caption, control);
        }

        Control Choice(string label, string first, string second, bool secondSelected, Action<bool> changed)
        {
            var group = Guid.NewGuid().ToString();
            var left = new RadioButton { GroupName = group, Content = Locale.T(first), IsChecked = !secondSelected };
            var right = new RadioButton { GroupName = group, Content = Locale.T(second), IsChecked = secondSelected };
            left.IsCheckedChanged += (_, _) => { if (left.IsChecked == true) changed(false); };
            right.IsCheckedChanged += (_, _) => { if (right.IsChecked == true) changed(true); };
            return Labeled(label, PanelParameter.Segments(left, right));
        }

        if (kind != LayerEffectKind.GradientOverlay && effects.ColorOf(kind) is { } initialColor)
        {
            var color = PaintLayout.InlineColor(owner, profile, "EffectColorHex", "Color", initialColor,
                value => Update(current => current.WithColor(kind, value)), showPicker);
            rows.Children.Add(Labeled("Color", color));
        }

        switch (kind)
        {
            case LayerEffectKind.Stroke:
                var stroke = effects.Stroke!;
                rows.Children.Add(Slider("Size", stroke.Size, 0, StrokeEffect.MaxSize, v => Update(current => current with { Stroke = current.Stroke! with { Size = v } }), trackCeiling: 20));
                rows.Children.Add(Slider("Opacity", stroke.Opacity * 100, 0, 100, v => Update(current => current with { Stroke = current.Stroke! with { Opacity = v / 100 } })));
                rows.Children.Add(Choice("Position", "Outside", "Inside", stroke.Inside,
                    inside => Update(current => current with { Stroke = current.Stroke! with { Inside = inside } })));
                break;
            case LayerEffectKind.DropShadow:
            case LayerEffectKind.InnerShadow:
                var inner = kind == LayerEffectKind.InnerShadow;
                var shadow = inner ? effects.InnerShadow! : effects.Shadow!;
                void SetShadow(Func<ShadowEffect, ShadowEffect> change)
                {
                    var current = read();
                    set(inner ? current with { InnerShadow = change(current.InnerShadow!) } : current with { Shadow = change(current.Shadow!) });
                }
                rows.Children.Add(Slider("Opacity", shadow.Opacity * 100, 0, 100, v => SetShadow(s => s with { Opacity = v / 100 })));
                var direction = Angle(shadow.Angle, v => SetShadow(s => s with { Angle = v }));
                direction.Margin = new Thickness(0, 7, 0, 0);
                rows.Children.Add(direction);
                rows.Children.Add(Slider("Distance", shadow.Distance, 0, ShadowEffect.MaxDistance, v => SetShadow(s => s with { Distance = v }), trackCeiling: inner ? 50 : 100));
                rows.Children.Add(Slider("Blur", shadow.Blur, 0, ShadowEffect.MaxBlur, v => SetShadow(s => s with { Blur = v }), trackCeiling: 100));
                break;
            case LayerEffectKind.ColorOverlay:
                rows.Children.Add(Slider("Opacity", effects.ColorOverlay!.Opacity * 100, 0, 100, v => Update(current => current with { ColorOverlay = current.ColorOverlay! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.GradientOverlay:
                var gradient = effects.GradientOverlay!;
                rows.Children.Add(new Controls.GradientEditor(owner, gradient.Ramp ?? GradientRamp.Between(gradient.StartColor, gradient.EndColor),
                    ramp => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Ramp = ramp } }),
                    inline: showPicker != null, reverse: gradient.Reverse, reverseChanged: v => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Reverse = v } }))
                {
                    Width = inProperties ? double.NaN : DialogWidth,
                    Margin = new Thickness(0, 0, 0, 12)
                });
                rows.Children.Add(Choice("Style", "Linear", "Radial", gradient.Radial,
                    radial => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Radial = radial } })));
                rows.Children.Add(Slider("Opacity", gradient.Opacity * 100, 0, 100, v => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Opacity = v / 100 } })));
                rows.Children.Add(Angle(gradient.Angle, v => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Angle = v } })));
                rows.Children.Add(Slider("Scale", gradient.Scale, 1, 1000, v => Update(current => current with { GradientOverlay = current.GradientOverlay! with { Scale = v } })));
                break;
            case LayerEffectKind.OuterGlow:
                var glow = effects.OuterGlow!;
                rows.Children.Add(Slider("Size", glow.Size, 0, OuterGlowEffect.MaxSize, v => Update(current => current with { OuterGlow = current.OuterGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", glow.Opacity * 100, 0, 100, v => Update(current => current with { OuterGlow = current.OuterGlow! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.InnerGlow:
                var innerGlow = effects.InnerGlow!;
                rows.Children.Add(Slider("Size", innerGlow.Size, 0, InnerGlowEffect.MaxSize, v => Update(current => current with { InnerGlow = current.InnerGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", innerGlow.Opacity * 100, 0, 100, v => Update(current => current with { InnerGlow = current.InnerGlow! with { Opacity = v / 100 } })));
                break;
        }
        return rows;
    }
}
