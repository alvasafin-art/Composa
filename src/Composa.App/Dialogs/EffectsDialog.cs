using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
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
        var rows = new StackPanel { Spacing = 10 };
        const double fieldWidth = 330;
        Control Slider(string label, double value, double min, double max, Action<double> changed, double step = 1, string format = "0", double? trackCeiling = null) =>
            showFloating != null ? PanelParameter.Create(label, value, min, max, changed, 300, 74, step, format,
                label is "Opacity" or "Scale" ? "%" : label == "Angle" ? "°" : " px", trackCeiling: trackCeiling)
                : Ui.SliderField(label, value, min, max, changed, step, format, fieldWidth);
        // Photoshop's dial for the light's direction, with the field beside it for an exact number; each follows the other.
        Control Angle(double value, Action<double> changed) => showFloating != null ? Slider("Angle", value, -180, 180, changed)
            : Ui.AngleField("Angle", value, -180, 180, changed, fieldWidth);
        Control Swatch(string label = "Color", Func<uint>? get = null, Action<uint>? set = null)
        {
            get ??= () => effects.ColorOf(kind) ?? 0xFF000000;
            set ??= color => Set(effects.WithColor(kind, color));
            var swatch = new Controls.ColorSwatch { Width = 44, Height = 24, CornerRadius = new CornerRadius(3), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
            void Paint() => swatch.Background = new SolidColorBrush(new SKColor(get()).ToDisplay(profile, Ui.DisplayProfile(owner)));
            Paint();
            Locale.Tip(swatch, LayerEffects.DisplayName(kind) + " " + label.ToLowerInvariant());
            swatch.PointerPressed += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(swatch) is not Window window) return;
                var original = new SKColor(get());
                void Preview(SKColor color)
                {
                    var opaque = (uint)color | 0xFF000000;
                    if (get() == opaque) return;
                    set(opaque);
                    Paint();
                }
                Preview(await Prompts.Color(window, LayerEffects.DisplayName(kind) + " " + label, original, Preview, profile) ?? original);
            };
            if (showFloating != null)
            {
                var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                heading.Children.Add(Ui.Label(Locale.T(LayerEffects.DisplayName(kind)), weight: FontWeight.SemiBold));
                Grid.SetColumn(swatch, 1);
                heading.Children.Add(swatch);
                return heading;
            }
            return Ui.Row(10, Width(Ui.Label(Locale.T(label), Palette.Secondary), 70), swatch);
        }

        switch (kind)
        {
            case LayerEffectKind.Stroke:
                var stroke = effects.Stroke!;
                Control position = showFloating != null
                    ? PanelParameter.Choice("Position", "Outside", "Inside", stroke.Inside,
                        inside => Set(effects with { Stroke = effects.Stroke! with { Inside = inside } }))
                    : Ui.Row(10, Width(Ui.Label(Locale.T("Position"), Palette.Secondary), 70),
                    Ui.Combo(new[] { "Outside", "Inside" }, stroke.Inside ? "Inside" : "Outside", v => v,
                        v => Set(effects with { Stroke = effects.Stroke! with { Inside = v == "Inside" } }), 120));
                if (showFloating == null) rows.Children.Add(position);
                rows.Children.Add(Swatch());
                rows.Children.Add(Slider("Size", stroke.Size, 0, StrokeEffect.MaxSize, v => Set(effects with { Stroke = effects.Stroke! with { Size = v } }), trackCeiling: 20));
                rows.Children.Add(Slider("Opacity", stroke.Opacity * 100, 0, 100, v => Set(effects with { Stroke = effects.Stroke! with { Opacity = v / 100 } })));
                if (showFloating != null) rows.Children.Add(position);
                break;
            case LayerEffectKind.DropShadow:
            case LayerEffectKind.InnerShadow:
                var inner = kind == LayerEffectKind.InnerShadow;
                var shadow = inner ? effects.InnerShadow! : effects.Shadow!;
                void SetShadow(Func<ShadowEffect, ShadowEffect> change) => Set(inner ? effects with { InnerShadow = change(effects.InnerShadow!) } : effects with { Shadow = change(effects.Shadow!) });
                rows.Children.Add(Swatch());
                rows.Children.Add(Slider("Opacity", shadow.Opacity * 100, 0, 100, v => SetShadow(s => s with { Opacity = v / 100 })));
                rows.Children.Add(Angle(shadow.Angle, v => SetShadow(s => s with { Angle = v })));
                rows.Children.Add(Slider("Distance", shadow.Distance, 0, ShadowEffect.MaxDistance, v => SetShadow(s => s with { Distance = v }), trackCeiling: inner ? 50 : 100));
                rows.Children.Add(Slider("Blur", shadow.Blur, 0, ShadowEffect.MaxBlur, v => SetShadow(s => s with { Blur = v }), trackCeiling: 100));
                break;
            case LayerEffectKind.ColorOverlay:
                rows.Children.Add(Swatch());
                rows.Children.Add(Slider("Opacity", effects.ColorOverlay!.Opacity * 100, 0, 100, v => Set(effects with { ColorOverlay = effects.ColorOverlay! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.GradientOverlay:
                var gradient = effects.GradientOverlay!;
                rows.Children.Add(new Controls.GradientEditor(owner, gradient.Ramp ?? GradientRamp.Between(gradient.StartColor, gradient.EndColor),
                    ramp => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Ramp = ramp } })));
                rows.Children.Add(Ui.Row(10, Width(Ui.Label(Locale.T("Style"), Palette.Secondary), 70),
                    Ui.Combo(new[] { "Linear", "Radial" }, gradient.Radial ? "Radial" : "Linear", Locale.T,
                        v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Radial = v == "Radial" } }), 120)));
                rows.Children.Add(Slider("Opacity", gradient.Opacity * 100, 0, 100, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Opacity = v / 100 } })));
                rows.Children.Add(Angle(gradient.Angle, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Angle = v } })));
                rows.Children.Add(Slider("Scale", gradient.Scale, 1, 1000, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Scale = v } })));
                rows.Children.Add(Ui.Check("Reverse", gradient.Reverse, v => Set(effects with { GradientOverlay = effects.GradientOverlay! with { Reverse = v } })));
                break;
            case LayerEffectKind.OuterGlow:
                var glow = effects.OuterGlow!;
                rows.Children.Add(Swatch());
                rows.Children.Add(Slider("Size", glow.Size, 0, OuterGlowEffect.MaxSize, v => Set(effects with { OuterGlow = effects.OuterGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", glow.Opacity * 100, 0, 100, v => Set(effects with { OuterGlow = effects.OuterGlow! with { Opacity = v / 100 } })));
                break;
            case LayerEffectKind.InnerGlow:
                var innerGlow = effects.InnerGlow!;
                rows.Children.Add(Swatch());
                rows.Children.Add(Slider("Size", innerGlow.Size, 0, InnerGlowEffect.MaxSize, v => Set(effects with { InnerGlow = effects.InnerGlow! with { Size = v } }), trackCeiling: 100));
                rows.Children.Add(Slider("Opacity", innerGlow.Opacity * 100, 0, 100, v => Set(effects with { InnerGlow = effects.InnerGlow! with { Opacity = v / 100 } })));
                break;
        }
        var dialog = new DialogWindow(LayerEffects.DisplayName(kind), rows);
        if (showFloating != null) dialog.UseToolPanel(340, 20);
        return await (showFloating == null ? dialog.Ask(owner) : showFloating(dialog)) ? effects : null;
    }

    private static Control Width(TextBlock label, double width)
    {
        label.Width = width;
        return label;
    }
}
