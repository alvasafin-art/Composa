using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal static class VectorPaintDialog
{
    internal static async Task<bool> Edit(Window owner, string label, uint color, VectorGradient? current,
        Action<uint, VectorGradient?> preview)
    {
        var content = Build(owner, label, color, current, preview, false, out var sample);
        var scroll = new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Max(140, (owner.Screens.ScreenFromWindow(owner)?.WorkingArea.Height ?? 800) / owner.RenderScaling - 212)
        };
        var body = Ui.Column(8, scroll);
        body.Width = PaintLayout.Width + 16;
        DialogCanvasSampler.Attach(owner, body, label + " Color", Ui.WorkingProfile(owner), sample);
        return await new DialogWindow(label + " Color", body).Ask(owner);
    }

    internal static Control Build(Window owner, string label, uint color, VectorGradient? current,
        Action<uint, VectorGradient?> preview, bool local, out Action<SKColor> sample)
    {
        var body = new StackPanel { Spacing = 12, Width = PaintLayout.Width };
        var initial = new SKColor(color);
        uint other = Math.Min(initial.Red, Math.Min(initial.Green, initial.Blue)) > 215 ? 0xff222222 : 0xffffffff;
        var gradient = current ?? new VectorGradient(GradientRamp.Between(color | 0xff000000, other));
        var mode = current == null ? "Solid" : current.Angular ? "Angular" : current.Radial ? "Radial" : "Linear";
        var rgb = new SKColor(color);
        var opacity = rgb.Alpha;
        void Update() => preview((uint)rgb.WithAlpha(opacity), mode == "Solid" ? null : gradient);
        var profile = Ui.WorkingProfile(owner); var display = Ui.DisplayProfile(owner);
        var stops = new VectorStopsEditor(gradient.Ramp, profile, display, value =>
        {
            gradient = gradient with { Ramp = value };
            Update();
        });
        void ChangeColor(SKColor value)
        {
            if (mode == "Solid") { rgb = value; Update(); }
            else stops.SetColor(value);
        }
        void ChangeAlpha(byte value)
        {
            if (mode == "Solid") { opacity = value; Update(); }
            else stops.SetOpacity(value);
        }
        var pickerHost = new Border();
        WorkingColorPicker? picker = null;
        PaintValueField? alpha = null;
        alpha = new PaintValueField("PaintAlpha", 42, text =>
        {
            if (PaintValueField.TryNumber(text, 100, out var percent))
            {
                ChangeAlpha((byte)Math.Round(percent * 255 / 100));
                alpha!.Show(Math.Round(percent).ToString("0"));
            }
        });
        void Show(SKColor value)
        {
            picker?.ShowColor(value);
            alpha.Show(Math.Round(value.Alpha * 100d / 255).ToString("0"));
        }
        stops.SelectedColorChanged += Show;
        sample = value => picker?.Set(value);
        alpha.TextAlignment = Avalonia.Media.TextAlignment.Right;
        var opacityHost = new Border();
        PaintValueField? overall = null;
        void SetOverall(string text)
        {
            if (!PaintValueField.TryNumber(text, 100, out var percent)) return;
            opacity = (byte)Math.Round(percent * 255 / 100);
            overall!.Show(Math.Round(percent).ToString("0"));
            Update();
        }
        overall = new PaintValueField("GradientOpacity", 42, SetOverall) { TextAlignment = Avalonia.Media.TextAlignment.Right };
        var angle = Ui.SliderField("Angle °", gradient.Angle, -180, 180, value =>
        { gradient = gradient with { Angle = value, Endpoints = null }; Update(); }, width: double.NaN);
        var scale = Ui.SliderField("Scale %", gradient.Scale * 100, 1, 400, value =>
        { gradient = gradient with { Scale = value / 100, Endpoints = null }; Update(); }, width: double.NaN);
        var geometry = PaintLayout.Columns("*,*", 18, angle, scale);
        var rule = new Border { Height = 1, Background = Palette.Rule, Margin = new Avalonia.Thickness(0, 1) };
        var controls = Ui.Column(8, geometry, stops, rule);
        Grid? paintHeader = null;
        void ShowMode()
        {
            var solid = mode == "Solid";
            if (label == "Text" && paintHeader != null)
            {
                paintHeader.Children[2].IsVisible = !solid;
                paintHeader.ColumnDefinitions = new ColumnDefinitions(solid ? "*,86,0" : "*,86,105");
            }
            controls.IsVisible = !solid;
            angle.IsVisible = mode is "Linear" or "Angular";
            scale.IsVisible = mode != "Angular";
            geometry.ColumnDefinitions = new ColumnDefinitions(mode == "Linear" ? "*,*" : "*");
            Grid.SetColumn(scale, mode == "Linear" ? 1 : 0);
            stops.AlphaHost.Child = null;
            opacityHost.Child = solid ? alpha : overall;
            if (!solid) stops.AlphaHost.Child = alpha;
            overall.Show(Math.Round(opacity * 100d / 255).ToString("0"));
            Show(solid ? rgb.WithAlpha(opacity) : stops.SelectedColor);
        }
        var type = Ui.Combo(new[] { "Solid", "Linear", "Radial", "Angular" }, mode, Locale.T, value =>
        {
            mode = value;
            gradient = gradient with
            {
                Radial = value == "Radial", Angular = value == "Angular",
                Endpoints = value == "Angular" ? null : gradient.Endpoints
            };
            ShowMode();
            Update();
        }, double.NaN);
        type.Name = "PaintType";
        PaintLayout.FormatInput(type);
        var editorSession = DialogCanvasSampler.Editor(owner)?.Session;
        {
            var model = editorSession?.Document.ColorMode ?? CanvasColorMode.RGB;
            void SetModel(string name)
            {
                var value = mode == "Solid" ? rgb.WithAlpha(opacity) : stops.SelectedColor;
                var next = new WorkingColorPicker(value, profile, display, compact: true,
                    colorMode: name == "CMYK" ? CanvasColorMode.CMYK : CanvasColorMode.RGB, showSampleHint: false, vectorPaint: true);
                next.Changed += value => { if (picker == next) ChangeColor(value); };
                picker = next;
                pickerHost.Child = next;
            }
            var name = model == CanvasColorMode.CMYK ? "CMYK" : "RGB";
            var channels = Ui.Combo(new[] { "RGB", "CMYK" }, name, Locale.T, SetModel, double.NaN);
            channels.Name = "PaintChannels";
            PaintLayout.FormatInput(channels);
            Locale.Tip(channels, "RGB uses the document profile. CMYK values use a mathematical RGB conversion without a printing profile.");
            SetModel(name);
            var alphaField = PaintLayout.Input(PaintLayout.Columns("*,42,14", 1, new Border(), opacityHost, PaintLayout.Caption("%")));
            alphaField.Name = "PaintOpacityField";
            Locale.Tip(alphaField, "Opacity");
            paintHeader = PaintLayout.Columns("*,86,105", 8,
                Ui.Column(4, PaintLayout.Caption(Locale.T(label == "Text" ? "Fill type" : label + " type")), type),
                Ui.Column(4, PaintLayout.Caption(Locale.T("Model")), channels), Ui.Column(4, PaintLayout.Caption(Locale.T("Opacity")), alphaField));
            body.Children.Add(paintHeader);
        }
        body.Children.Add(controls);
        body.Children.Add(pickerHost);
        if (editorSession is { } editor)
        {
            static IEnumerable<uint> PaintColors(ShapeStyle shape)
            {
                if (shape.FillGradient is { } fill)
                    foreach (var stop in fill.Ramp.Colors) yield return stop.Color;
                else yield return shape.Fill;
                if (shape.StrokeGradient is { } stroke)
                    foreach (var stop in stroke.Ramp.Colors) yield return stop.Color;
                else if (shape.Stroke is { } solid) yield return solid;
            }
            var palette = Ui.Row(4);
            foreach (var swatch in Document.Flatten(editor.Document.Layers).Where(l => l.Shape != null)
                .SelectMany(l => PaintColors(l.Shape!)).Select(c => c | 0xff000000).Distinct().Take(10))
            {
                var colorValue = new SKColor(swatch);
                var chip = new Button
                {
                    Width = 20,
                    Height = 20,
                    MinHeight = 0,
                    Padding = new Avalonia.Thickness(0),
                    Classes = { "flat" },
                    Content = new ColorSwatch { Width = 20, Height = 20, CornerRadius = new Avalonia.CornerRadius(3),
                        Background = new Avalonia.Media.SolidColorBrush(colorValue.ToDisplay(profile, display)) }
                };
                Locale.Tip(chip, $"#{swatch & 0xffffff:X6}");
                chip.Click += (_, _) =>
                {
                    if (mode == "Solid") { rgb = colorValue; Show(rgb.WithAlpha(opacity)); Update(); }
                    else { stops.SetColor(colorValue); Show(stops.SelectedColor); }
                };
                palette.Children.Add(chip);
            }
            if (palette.Children.Count > 0)
                body.Children.Add(Ui.Column(6, PaintLayout.Caption(Locale.T("Document colors")), palette));
        }
        ShowMode();
        return body;
    }
}
