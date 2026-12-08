using Avalonia.Controls;
using Avalonia.Media;
using Composa.ColorManagement;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

public static partial class AdjustmentDialogs
{
    private static void AddLensControls(StackPanel panel, Func<LensEffectSettings> get, Action<LensEffectSettings> set, bool compact)
    {
        var fields = new StackPanel { Spacing = 8 };
        panel.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Style")), Ui.Combo(Enum.GetValues<LensEffect>(), get().Effect,
            e => e == LensEffect.AnamorphicFlare ? "Anamorphic Flare" : e.ToString(), v =>
            {
                set(get() with { Effect = v });
                Rebuild();
            }, 175)));
        panel.Children.Add(fields);
        Rebuild();
        void Rebuild()
        {
            fields.Children.Clear();
            var s = get();
            var defaults = new LensEffectSettings();
            void Field(string label, double value, double min, double max, double reset,
                Func<LensEffectSettings, double, LensEffectSettings> update, double step = 1) =>
                fields.Children.Add(compact
                    ? PanelParameter.Create(label, value, min, max, v => set(update(get(), v)), 332, 92, step,
                        step < 1 ? "0.0" : "0", label == "Angle" ? "°" : "", reset: reset)
                    : Ui.SliderField(label, value, min, max, v => set(update(get(), v)), step,
                    step < 1 ? "0.0" : "0", 320, reset: reset));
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
                    fields.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Points")), Ui.Combo(new[] { 4, 6, 8, 12, 14 }, s.StarPoints,
                        v => v.ToString(), v => set(get() with { StarPoints = v }), 110)));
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
                    fields.Children.Add(Ui.Check("Both Ways", s.PrismBothWays, v => set(get() with { PrismBothWays = v })));
                    break;
                case LensEffect.Bokeh:
                    Field("Size", s.BokehRadius, .5, 6, defaults.BokehRadius, (g, v) => g with { BokehRadius = v }, .1);
                    Field("Brightness", s.BokehBrightness, 0, 100, defaults.BokehBrightness, (g, v) => g with { BokehBrightness = v });
                    Field("Ring", s.BokehRing, 0, 100, defaults.BokehRing, (g, v) => g with { BokehRing = v });
                    fields.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Shape")), Ui.Combo(Enum.GetValues<BokehShape>(), s.BokehShape,
                        v => v == BokehShape.CatsEye ? "Cat's Eye" : v.ToString(), v => set(get() with { BokehShape = v }), 135)));
                    break;
            }
        }
    }

    internal static void AddRgbSplitControls(StackPanel panel, RgbSplitSettings initial, Func<RgbSplitSettings> get, Action<RgbSplitSettings> set, bool compact = false)
    {
        Control Field(string label, double value, double min, double max, double reset, string unit, Action<double> changed) =>
            compact ? PanelParameter.Create(label, value, min, max, changed, 332, 92, unit: unit, reset: reset)
                : Ui.SliderField(label, value, min, max, changed, width: 320, reset: reset);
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
        panel.Children.Add(compact ? PanelParameter.Choice("Shape", "Linear", "Radial", initial.Radial, SetShape)
            : Ui.Check("Radial", initial.Radial, SetShape));
        panel.Children.Add(hint);
        panel.Children.Add(Field("Distance", initial.Distance, 0, 200, 10, " px", v => set(get() with { Distance = v })));
        panel.Children.Add(Field("Blur", initial.Blur, 0, 400, 0, " px", v => set(get() with { Blur = v })));
        panel.Children.Add(angle);
    }

    private static void AddScreenControls(Window owner, StackPanel panel, FilterSettings start, Func<FilterSettings> get, Action<FilterSettings> set, bool compact)
    {
        var dither = start.Kind == FilterKind.Dither;
        void D(Func<DitherSettings, DitherSettings> change) => set(get() with { Dither = change(get().Dither) });
        void S(Func<ScanlinesSettings, ScanlinesSettings> change) => set(get() with { Scanlines = change(get().Scanlines) });
        Controls.SliderField Field(string label, double value, double min, double max, Action<double> change, string unit = "")
        {
            var field = compact ? PanelParameter.Create(label, value, min, max, change, 332, 92, unit: unit, reset: value)
                : Ui.SliderField(label, value, min, max, change, width: 320, reset: value);
            panel.Children.Add(field);
            return field;
        }
        var ditherShape = Ui.Combo(new[] { "Square", "Dot" }, start.Dither.DotPixels ? "Dot" : "Square", Locale.T,
            v => D(s => s with { DotPixels = v == "Dot" }), 108);
        var pixelShape = Ui.Row(8, Ui.Label(Locale.T("Pixel Shape")), ditherShape);
        var marks = Ui.Check("Light on Dark", start.Dither.LightOnDark, v => D(s => s with { LightOnDark = v }));
        if (dither)
        {
            var d = start.Dither;
            string[] styles = ["Atkinson (Classic Mac)", "Floyd–Steinberg", "Bayer 2 × 2", "Bayer 4 × 4", "Bayer 8 × 8",
                "Halftone Dots", "Halftone Lines", "Halftone Diamonds", "Mac Patterns", "ASCII"];
            var style = Ui.Combo(Enum.GetValues<DitherStyle>(), d.Style, v => styles[(int)v], v => D(s => s with { Style = v }), 190);
            panel.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Style")), style));
            var pixels = Field("Pixel Size", d.PixelSize, 1, 32, v => D(s => s with { PixelSize = (int)v }), " px");
            var textSize = Field("Text Size", d.TextSize, 6, 64, v => D(s => s with { TextSize = (int)v }), " px");
            var cell = Field("Cell Size", d.CellSize, 4, 64, v => D(s => s with { CellSize = (int)v }), " px");
            var angle = Field("Angle", d.Angle, -90, 90, v => D(s => s with { Angle = v }), "°");
            var characters = new TextBox { Text = d.Characters, MaxLength = 64, Width = 185 };
            characters.TextChanged += (_, _) => D(s => s with { Characters = characters.Text ?? "" });
            var ascii = Ui.Row(8, Ui.Label(Locale.T("ASCII Characters")), characters);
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
        var dark = ColorButton(owner, "Dark", () => dither ? get().Dither.Dark : get().Scanlines.Dark,
            v => { if (dither) D(s => s with { Dark = v }); else S(s => s with { Dark = v }); });
        var light = ColorButton(owner, "Light", () => dither ? get().Dither.Light : get().Scanlines.Light,
            v => { if (dither) D(s => s with { Light = v }); else S(s => s with { Light = v }); });
        var colors = Ui.Row(8, dark, light);
        var mode = dither ? start.Dither.Colors : start.Scanlines.Colors;
        colors.IsVisible = mode == ScreenColors.TwoColors;
        panel.Children.Add(Ui.Row(8, Ui.Label(Locale.T("Colors")), Ui.Combo(Enum.GetValues<ScreenColors>(), mode,
            c => c == ScreenColors.BlackWhite ? "Black & White" : c == ScreenColors.TwoColors ? "Two Colors" : "Original",
            v =>
            {
                if (dither) D(s => s with { Colors = v }); else S(s => s with { Colors = v });
                colors.IsVisible = v == ScreenColors.TwoColors;
            }, 145)));
        panel.Children.Add(colors);
        if (dither) panel.Children.AddRange([pixelShape, marks]);
    }

    private static Button ColorButton(Window owner, string title, Func<uint> read, Action<uint> write)
    {
        var profile = Ui.WorkingProfile(owner);
        var display = Ui.DisplayProfile(owner);
        var sample = new Controls.ColorSwatch { Width = 22, Height = 18 };
        void Paint(SKColor color) => sample.Background = new SolidColorBrush(color.ToDisplay(profile, display));
        Paint(new(read()));
        var button = new Button { Content = Ui.Row(6, sample, Ui.Label(Locale.T(title))) };
        button.Click += async (_, _) =>
        {
            var original = new SKColor(read());
            void Preview(SKColor color)
            {
                if ((uint)color == read()) return;
                write((uint)color);
                Paint(color);
            }
            var window = TopLevel.GetTopLevel(button) as Window ?? owner;
            Preview(await Prompts.Color(window, title, original, Preview, profile) ?? original);
        };
        return button;
    }
}
