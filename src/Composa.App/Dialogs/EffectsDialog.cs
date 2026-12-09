using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>One effect's controls, bound to the layer that opened the panel. Changes preview on the canvas.</summary>
public static class EffectsDialog
{
    /// <summary>
    /// Edits one effect of a layer. Every change is written to the layer at once so the canvas follows; the caller
    /// wraps the call in Begin/Commit (or Cancel), so the whole dialog undoes as one step.
    /// </summary>
    public static async Task<bool> Edit(Window owner, EditorSession session, Layer layer, LayerEffectKind kind,
        Func<DialogWindow, Task<bool>>? showFloating = null) =>
        await EditSettings(owner, session.Document.Profile, layer.Effects ?? LayerEffects.Empty, kind, next => session.SetEffects(layer, next), showFloating) != null;

    internal static async Task<LayerEffects?> EditSettings(Window owner, RgbProfile profile, LayerEffects effects, LayerEffectKind kind,
        Action<LayerEffects>? preview = null, Func<DialogWindow, Task<bool>>? showFloating = null)
    {
        if (!effects.Contains(kind)) return null;
        void Set(LayerEffects next) { effects = next; preview?.Invoke(next); }
        var rows = new StackPanel { Spacing = 8 };
        const double fieldWidth = 304, labelWidth = 114, inset = 20;
        Control? headerColor = null;
        SliderField Slider(string label, double value, double min, double max, Action<double> changed, double? trackCeiling = null)
        {
            var field = new SliderField(label, value, min, max)
            {
                Width = double.NaN, Height = 28, AbsoluteTrack = true, PanelLabelWidth = labelWidth,
                TrackCeiling = trackCeiling, Unit = label is "Opacity" or "Scale" ? "%" : label == "Angle" ? "°" : " px"
            };
            AutomationProperties.SetName(field, Locale.T(label));
            field.Changed += changed;
            return field;
        }
        Control Angle(double value, Action<double> changed)
        {
            if (showFloating != null) return Slider("Angle", value, -180, 180, changed);
            var row = Ui.AngleField("Angle", value, -180, 180, changed, fieldWidth);
            var number = ((StackPanel)row).Children.OfType<SliderField>().Single();
            number.Width = fieldWidth - AngleDial.DefaultSize - 10;
            number.PanelLabelWidth = labelWidth - AngleDial.DefaultSize - 10;
            number.Unit = "°";
            number.AbsoluteTrack = true;
            return row;
        }
        Control Labeled(string label, Control control, string columns) =>
            PaintLayout.Columns(columns, 8, Ui.Label(Locale.T(label), Palette.Secondary, 11), control);

        Control Choice(string label, string first, string second, bool secondSelected, Action<bool> changed)
        {
            var group = Guid.NewGuid().ToString();
            var left = new RadioButton { GroupName = group, Content = Locale.T(first), IsChecked = !secondSelected };
            var right = new RadioButton { GroupName = group, Content = Locale.T(second), IsChecked = secondSelected };
            left.IsCheckedChanged += (_, _) => { if (left.IsChecked == true) changed(false); };
            right.IsCheckedChanged += (_, _) => { if (right.IsChecked == true) changed(true); };
            return Labeled(label, Ui.Segments(left, right), "106,*");
        }

        if (kind != LayerEffectKind.GradientOverlay && effects.ColorOf(kind) is { } initialColor)
        {
            var swatch = new ColorSwatch
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(3), Cursor = new Cursor(StandardCursorType.Hand)
            };
            PaintValueField? hex = null;
            hex = new PaintValueField("EffectColorHex", 53, value =>
            {
                if (PaintValueField.TryRgb(value, out var rgb)) ApplyColor(new SKColor(rgb | 0xFF000000));
            });
            void Paint(uint color)
            {
                swatch.Background = new SolidColorBrush(new SKColor(color).ToDisplay(profile, Ui.DisplayProfile(owner)));
                hex?.Show($"{color & 0xFFFFFF:X6}");
            }
            void ApplyColor(SKColor color)
            {
                var opaque = (uint)color | 0xFF000000;
                if (effects.ColorOf(kind) == opaque) return;
                Set(effects.WithColor(kind, opaque));
                Paint(opaque);
            }
            Paint(initialColor);
            AutomationProperties.SetName(hex, $"{Locale.T("Color")} (HEX)");
            Locale.Tip(swatch, "Color");
            swatch.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed || TopLevel.GetTopLevel(swatch) is not Window window) return;
                e.Handled = true;
                var original = new SKColor(effects.ColorOf(kind) ?? initialColor);
                ApplyColor(await Prompts.Color(window, "Color", original, ApplyColor, profile) ?? original);
            };
            var prefix = PaintLayout.Caption("#");
            prefix.Margin = new Thickness(3, 0, 0, 0);
            var color = Ui.Row(1, swatch, prefix, hex);
            if (showFloating != null) headerColor = color;
            else rows.Children.Add(Labeled("Color", color, "*,Auto"));
        }

        switch (kind)
        {
            case LayerEffectKind.Stroke:
                var stroke = effects.Stroke!;
                rows.Children.Add(Slider("Size", stroke.Size, 0, StrokeEffect.MaxSize, v => Set(effects with { Stroke = effects.Stroke! with { Size = v } }), trackCeiling: 20));
                rows.Children.Add(Slider("Opacity", stroke.Opacity * 100, 0, 100, v => Set(effects with { Stroke = effects.Stroke! with { Opacity = v / 100 } })));
                rows.Children.Add(Choice("Position", "Outside", "Inside", stroke.Inside,
                    inside => Set(effects with { Stroke = effects.Stroke! with { Inside = inside } })));
                break;
            case LayerEffectKind.DropShadow:
            case LayerEffectKind.InnerShadow:
                var inner = kind == LayerEffectKind.InnerShadow;
                var shadow = inner ? effects.InnerShadow! : effects.Shadow!;
                void SetShadow(Func<ShadowEffect, ShadowEffect> change) => Set(inner ? effects with { InnerShadow = change(effects.InnerShadow!) } : effects with { Shadow = change(effects.Shadow!) });
                rows.Children.Add(Slider("Opacity", shadow.Opacity * 100, 0, 100, v => SetShadow(s => s with { Opacity = v / 100 })));
                rows.Children.Add(Angle(shadow.Angle, v => SetShadow(s => s with { Angle = v })));
                rows.Children.Add(Slider("Distance", shadow.Distance, 0, ShadowEffect.MaxDistance, v => SetShadow(s => s with { Distance = v }), trackCeiling: inner ? 50 : 100));
                rows.Children.Add(Slider("Blur", shadow.Blur, 0, ShadowEffect.MaxBlur, v => SetShadow(s => s with { Blur = v }), trackCeiling: 100));
                break;
            case LayerEffectKind.ColorOverlay:
                rows.Children.Add(Slider("Opacity", effects.ColorOverlay!.Opacity * 100, 0, 100, v => Set(effects with { ColorOverlay = effects.ColorOverlay! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.GradientOverlay:
                var gradient = effects.GradientOverlay!;
                rows.Children.Add(new Controls.GradientEditor(owner, gradient.Ramp ?? GradientRamp.Between(gradient.StartColor, gradient.EndColor),
                    ramp => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Ramp = ramp } })));
                rows.Children.Add(Choice("Style", "Linear", "Radial", gradient.Radial,
                    radial => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Radial = radial } })));
                rows.Children.Add(Slider("Opacity", gradient.Opacity * 100, 0, 100, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Opacity = v / 100 } })));
                rows.Children.Add(Angle(gradient.Angle, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Angle = v } })));
                rows.Children.Add(Slider("Scale", gradient.Scale, 1, 1000, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Scale = v } })));
                rows.Children.Add(Ui.Switch("Reverse", gradient.Reverse, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Reverse = v } })));
                break;
            case LayerEffectKind.OuterGlow:
                var glow = effects.OuterGlow!;
                rows.Children.Add(Slider("Size", glow.Size, 0, OuterGlowEffect.MaxSize, v => Set(effects with { OuterGlow = effects.OuterGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", glow.Opacity * 100, 0, 100, v => Set(effects with { OuterGlow = effects.OuterGlow! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.InnerGlow:
                var innerGlow = effects.InnerGlow!;
                rows.Children.Add(Slider("Size", innerGlow.Size, 0, InnerGlowEffect.MaxSize, v => Set(effects with { InnerGlow = effects.InnerGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", innerGlow.Opacity * 100, 0, 100, v => Set(effects with { InnerGlow = effects.InnerGlow! with { Opacity = v / 100 } })));
                break;
        }
        var panel = new ScrollViewer
        {
            Width = fieldWidth, MaxHeight = Math.Max(180, owner.Bounds.Height - 140),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = rows
        };
        var dialog = new DialogWindow(LayerEffects.DisplayName(kind), panel);
        if (showFloating != null) dialog.UseToolPanel(fieldWidth + 2 * inset, inset, modernControls: true, headerAccessory: headerColor);
        return await (showFloating == null ? dialog.Ask(owner) : showFloating(dialog)) ? effects : null;
    }
}
