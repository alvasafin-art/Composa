using Avalonia.Controls;
using Avalonia;
using Composa.App.Controls;
using Composa.Filters;

namespace Composa.App.Dialogs;

public static partial class AdjustmentDialogs
{
    private static void AddLensControls(StackPanel panel, Func<LensEffectSettings> get, Action<LensEffectSettings> set)
    {
        var fields = new StackPanel { Spacing = 8 };
        panel.Children.Add(PanelParameter.Labeled("Style", Ui.Combo(Enum.GetValues<LensEffect>(), get().Effect,
            e => e == LensEffect.AnamorphicFlare ? "Anamorphic Flare" : e.ToString(), v =>
            {
                set(get() with { Effect = v });
                Rebuild();
            }, double.NaN)));
        panel.Children.Add(fields);
        Rebuild();
        void Rebuild()
        {
            fields.Children.Clear();
            var s = get();
            var defaults = new LensEffectSettings();
            void Field(string label, double value, double min, double max, double reset,
                Func<LensEffectSettings, double, LensEffectSettings> update, double step = 1) =>
                fields.Children.Add(PanelParameter.Create(label, value, min, max, v => set(update(get(), v)), step: step,
                    format: step < 1 ? "0.0" : "0", unit: label == "Angle" ? "°" : "", reset: reset));
            switch (s.Effect)
            {
                case LensEffect.AnamorphicFlare:
                    Field("Amount", s.FlareAmount, 0, 100, defaults.FlareAmount, (g, v) => g with { FlareAmount = v });
                    Field("Length", s.FlareLength, 1, 100, defaults.FlareLength, (g, v) => g with { FlareLength = v });
                    Field("Threshold", s.Threshold, 50, 100, defaults.Threshold, (g, v) => g with { Threshold = v });
                    Field("Blue", s.FlareBlue, 0, 100, defaults.FlareBlue, (g, v) => g with { FlareBlue = v });
                    break;
                case LensEffect.Starburst:
                    Field("Amount", s.StarAmount, 0, 100, defaults.StarAmount, (g, v) => g with { StarAmount = v });
                    Field("Length", s.StarLength, 2, 40, defaults.StarLength, (g, v) => g with { StarLength = v });
                    Field("Threshold", s.Threshold, 50, 100, defaults.Threshold, (g, v) => g with { Threshold = v });
                    Field("Angle", s.StarAngle, -180, 180, defaults.StarAngle, (g, v) => g with { StarAngle = v });
                    fields.Children.Add(PanelParameter.Labeled("Points", Ui.Combo(new[] { 4, 6, 8, 12, 14 }, s.StarPoints,
                        v => v.ToString(), v => set(get() with { StarPoints = v }), double.NaN)));
                    break;
                case LensEffect.Mist:
                    Field("Strength", s.MistStrength, 0, 100, defaults.MistStrength, (g, v) => g with { MistStrength = v });
                    Field("Size", s.MistSize, 0, 100, defaults.MistSize, (g, v) => g with { MistSize = v });
                    break;
                case LensEffect.Prism:
                    Field("Amount", s.PrismAmount, 0, 100, defaults.PrismAmount, (g, v) => g with { PrismAmount = v });
                    Field("Copies", s.PrismCopies, 1, 8, defaults.PrismCopies, (g, v) => g with { PrismCopies = (int)v });
                    Field("Offset", s.PrismOffset, 0, 50, defaults.PrismOffset, (g, v) => g with { PrismOffset = v });
                    Field("Angle", s.PrismAngle, -180, 180, defaults.PrismAngle, (g, v) => g with { PrismAngle = v });
                    Field("Blur", s.PrismBlur, 0, 100, defaults.PrismBlur, (g, v) => g with { PrismBlur = v });
                    Field("Fringe", s.PrismFringe, 0, 100, defaults.PrismFringe, (g, v) => g with { PrismFringe = v });
                    fields.Children.Add(Ui.Switch("Both Ways", s.PrismBothWays, v => set(get() with { PrismBothWays = v })));
                    break;
                case LensEffect.Bokeh:
                    Field("Size", s.BokehRadius, .5, 6, defaults.BokehRadius, (g, v) => g with { BokehRadius = v }, .1);
                    Field("Brightness", s.BokehBrightness, 0, 100, defaults.BokehBrightness, (g, v) => g with { BokehBrightness = v });
                    Field("Ring", s.BokehRing, 0, 100, defaults.BokehRing, (g, v) => g with { BokehRing = v });
                    fields.Children.Add(PanelParameter.Labeled("Shape", Ui.Combo(Enum.GetValues<BokehShape>(), s.BokehShape,
                        v => v == BokehShape.CatsEye ? "Cat's Eye" : v.ToString(), v => set(get() with { BokehShape = v }), double.NaN)));
                    break;
            }
        }
    }

    internal static void AddRgbSplitControls(StackPanel panel, RgbSplitSettings initial, Func<RgbSplitSettings> get, Action<RgbSplitSettings> set, bool compact = false)
    {
        Control Field(string label, double value, double min, double max, double reset, string unit, Action<double> changed) =>
            PanelParameter.Create(label, value, min, max, changed, unit: unit, reset: reset);
        var hint = Ui.Label(Locale.T("Click or drag on the canvas to move the center"), Palette.Secondary);
        var angle = Field("Angle", initial.Angle, -180, 180, 0, "°", v => set(get() with { Angle = v }));
        void SetShape(bool radial)
        {
            set(get() with { Radial = radial });
            hint.IsVisible = compact && radial;
            angle.IsVisible = !compact || !radial;
        }
        hint.IsVisible = compact && initial.Radial;
        angle.IsVisible = !compact || !initial.Radial;
        panel.Children.Add(PanelParameter.Choice("Shape", "Linear", "Radial", initial.Radial, SetShape));
        panel.Children.Add(hint);
        panel.Children.Add(Field("Distance", initial.Distance, 0, 200, 10, " px", v => set(get() with { Distance = v })));
        panel.Children.Add(Field("Blur", initial.Blur, 0, 400, 0, " px", v => set(get() with { Blur = v })));
        panel.Children.Add(angle);
    }

    private static void AddScreenControls(Window owner, StackPanel panel, FilterSettings start, Func<FilterSettings> get, Action<FilterSettings> set)
    {
        var dither = start.Kind == FilterKind.Dither;
        void D(Func<DitherSettings, DitherSettings> change) => set(get() with { Dither = change(get().Dither) });
        void S(Func<ScanlinesSettings, ScanlinesSettings> change) => set(get() with { Scanlines = change(get().Scanlines) });
        Controls.SliderField Field(string label, double value, double min, double max, Action<double> change, string unit = "")
        {
            var field = PanelParameter.Create(label, value, min, max, change, unit: unit, reset: value);
            panel.Children.Add(field);
            return field;
        }
        var pixelShape = PanelParameter.Choice("Pixel Shape", "Square", "Dot", start.Dither.DotPixels,
            v => D(s => s with { DotPixels = v }));
        var marks = Ui.Switch("Light on Dark", start.Dither.LightOnDark, v => D(s => s with { LightOnDark = v }));
        if (dither)
        {
            var d = start.Dither;
            string[] styles = ["Atkinson (Classic Mac)", "Floyd–Steinberg", "Bayer 2 × 2", "Bayer 4 × 4", "Bayer 8 × 8",
                "Halftone Dots", "Halftone Lines", "Halftone Diamonds", "Mac Patterns", "ASCII"];
            var style = Ui.Combo(Enum.GetValues<DitherStyle>(), d.Style, v => styles[(int)v], v => D(s => s with { Style = v }), double.NaN);
            panel.Children.Add(PanelParameter.Labeled("Style", style));
            var pixels = Field("Pixel Size", d.PixelSize, 1, 32, v => D(s => s with { PixelSize = (int)v }), " px");
            var textSize = Field("Text Size", d.TextSize, 6, 64, v => D(s => s with { TextSize = (int)v }), " px");
            var cell = Field("Cell Size", d.CellSize, 4, 64, v => D(s => s with { CellSize = (int)v }), " px");
            var angle = Field("Angle", d.Angle, -90, 90, v => D(s => s with { Angle = v }), "°");
            var characters = new TextBox { Text = d.Characters, MaxLength = 64, CornerRadius = Palette.FieldRadius, Padding = new Thickness(12, 3) };
            characters.TextChanged += (_, _) => D(s => s with { Characters = characters.Text ?? "" });
            var ascii = PanelParameter.Labeled("ASCII Characters", characters);
            panel.Children.Add(ascii);
            var tones = Field("Tones", d.Levels, 2, 8, v => D(s => s with { Levels = (int)v }));
            var diffusion = Field("Diffusion", d.Diffusion, 0, 100, v => D(s => s with { Diffusion = v }), "%");
            Field("Density", d.Density, -100, 100, v => D(s => s with { Density = v }));
            Field("Contrast", d.Contrast, -100, 100, v => D(s => s with { Contrast = v }));
            void Sync()
            {
                var value = get().Dither;
                bool hasTones = value.Style <= DitherStyle.Bayer8;
                pixels.IsVisible = value.Style != DitherStyle.Ascii;
                ascii.IsVisible = textSize.IsVisible = !pixels.IsVisible;
                angle.IsVisible = cell.IsVisible = value.Style is DitherStyle.Dots or DitherStyle.Lines or DitherStyle.Diamonds;
                tones.IsVisible = hasTones;
                diffusion.IsVisible = value.Style is DitherStyle.Atkinson or DitherStyle.FloydSteinberg;
                marks.IsVisible = !hasTones;
                pixelShape.IsVisible = pixels.IsVisible && value.PixelSize > 1;
            }
            style.SelectionChanged += (_, _) => Sync();
            pixels.Changed += _ => Sync();
            Sync();
        }
        else
        {
            var s = start.Scanlines;
            Field("Line Spacing", s.LineSpacing, 2, 32, v => S(g => g with { LineSpacing = (int)v }), " px");
            Field("Thickness", s.Thickness, 5, 100, v => S(g => g with { Thickness = v }), "%");
            Field("Glow", s.Glow, 0, 100, v => S(g => g with { Glow = v }), "%");
            Field("Dots", s.Dots, 0, 100, v => S(g => g with { Dots = v }), "%");
            Field("Displace", s.Displace, -100, 100, v => S(g => g with { Displace = v }), " px");
            Field("Smoothness", s.Smoothness, 0, 100, v => S(g => g with { Smoothness = v }), "%");
            Field("Threshold", s.Threshold, 0, 100, v => S(g => g with { Threshold = v }), "%");
            Field("Wobble", s.Wobble, 0, 64, v => S(g => g with { Wobble = v }), " px");
            Field("Color Split", s.Split, 0, 16, v => S(g => g with { Split = v }), " px");
            Field("Density", s.Density, -100, 100, v => S(g => g with { Density = v }));
            Field("Contrast", s.Contrast, -100, 100, v => S(g => g with { Contrast = v }));
            Field("Black Level", s.BlackLevel, 0, 100, v => S(g => g with { BlackLevel = v }), "%");
        }
        var profile = Ui.WorkingProfile(owner);
        var dark = PaintLayout.InlineColor(owner, profile, "FilterDarkHex", "Dark", dither ? start.Dither.Dark : start.Scanlines.Dark,
            v => { if (dither) D(s => s with { Dark = v }); else S(s => s with { Dark = v }); });
        var light = PaintLayout.InlineColor(owner, profile, "FilterLightHex", "Light Color", dither ? start.Dither.Light : start.Scanlines.Light,
            v => { if (dither) D(s => s with { Light = v }); else S(s => s with { Light = v }); });
        var colors = Ui.Column(6, PanelParameter.Labeled("Dark", dark), PanelParameter.Labeled("Light Color", light));
        var mode = dither ? start.Dither.Colors : start.Scanlines.Colors;
        colors.IsVisible = mode == ScreenColors.TwoColors;
        panel.Children.Add(PanelParameter.Labeled("Colors", Ui.Combo(Enum.GetValues<ScreenColors>(), mode,
            c => c == ScreenColors.BlackWhite ? "Black & White" : c == ScreenColors.TwoColors ? "Two Colors" : "Original",
            v =>
            {
                if (dither) D(s => s with { Colors = v }); else S(s => s with { Colors = v });
                colors.IsVisible = v == ScreenColors.TwoColors;
            }, double.NaN)));
        panel.Children.Add(colors);
        if (dither) panel.Children.AddRange([pixelShape, marks]);
    }

}
