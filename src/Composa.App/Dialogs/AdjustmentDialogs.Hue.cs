using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

public static partial class AdjustmentDialogs
{
    private enum HueSampling { Replace, Add, Remove, Target }

    private static Control HueEditor(Window owner, HueSaturationAdjustment hue, Action<Adjustment> update, AdjustmentSample? sample)
    {
        var range = HueRange.Master;
        HueSampling? mode = null;
        var rows = new StackPanel { Spacing = 8 };
        var bandOptions = new StackPanel { Spacing = 8 };
        var tools = Ui.Row(4);
        var tip = PaintLayout.Caption(Locale.T("Click the canvas to sample"));
        tip.Margin = new Thickness(0, 2, 0, 0);
        tip.IsVisible = false;
        tip.TextWrapping = TextWrapping.Wrap;
        Action<HueBand>? syncBand = null;
        Action<HslShift>? syncSliders = null;
        var choices = Enum.GetValues<HueSampling>().Select(value =>
        {
            var label = value switch
            {
                HueSampling.Add => "Add sampled hue",
                HueSampling.Remove => "Remove sampled hue",
                HueSampling.Target => "Targeted adjustment",
                _ => "Sample hue"
            };
            var icon = Icons.Create(value == HueSampling.Target ? Icons.Hand : Icons.Eyedropper, 15);
            var button = new ToggleButton
            {
                Name = "HueSample" + value, Classes = { "layout-toggle" },
                Width = 36, Height = 28, MinWidth = 0, MinHeight = 0,
                Padding = default, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = value is HueSampling.Add or HueSampling.Remove
                    ? Ui.Row(2, icon, Ui.Label(value == HueSampling.Add ? "+" : "−", size: 10)) : icon
            };
            AutomationProperties.SetName(button, Locale.T(label));
            Locale.Tip(button, Locale.T(label));
            tools.Children.Add(button);
            return (Value: value, Button: button);
        }).ToArray();
        foreach (var item in choices)
            item.Button.Click += (_, _) => SelectSample(mode == item.Value ? null : item.Value);

        void SelectSample(HueSampling? next)
        {
            mode = next;
            foreach (var item in choices) item.Button.IsChecked = item.Value == next;
            tip.IsVisible = next != null;
            tip.Text = Locale.T(next == HueSampling.Target ? "Drag to change saturation · Alt for hue" : "Click the canvas to sample");
            sample?.Canvas.SetFilterPicker(next != null);
        }

        var picker = Ui.Combo(Enum.GetValues<HueRange>(), HueRange.Master, r => r.ToString(), value =>
        {
            range = value;
            if (range == HueRange.Master && mode is not HueSampling.Target) SelectSample(null);
            Build();
        }, double.NaN);
        picker.Name = "HueRangePicker";
        picker.MinWidth = 0;
        picker.HorizontalAlignment = HorizontalAlignment.Stretch;
        picker.Height = PanelParameter.ControlHeight;
        picker.MinHeight = 0;
        var colorize = Ui.Switch("Colorize", hue.Colorize, value =>
        {
            var master = hue.Shifts[0];
            hue = (hue with { Colorize = value }).WithShift(HueRange.Master, master with
            {
                Hue = value ? Math.Max(0, master.Hue) : Math.Min(180, master.Hue)
            });
            if (value)
            {
                range = HueRange.Master;
                picker.SelectedIndex = 0;
                SelectSample(null);
            }
            picker.IsEnabled = !value;
            update(hue);
            Build();
        });
        colorize.Name = "HueColorize";
        var reset = Capsule("Reset", () =>
        {
            SelectSample(null);
            update(hue = new HueSaturationAdjustment { Colorize = hue.Colorize });
            Build();
        });

        void Build()
        {
            rows.Children.Clear();
            bandOptions.Children.Clear();
            syncBand = null;
            bool hasBand = range != HueRange.Master && !hue.Colorize;
            foreach (var item in choices)
            {
                item.Button.IsVisible = !hue.Colorize && (item.Value == HueSampling.Target || hasBand);
                item.Button.IsEnabled = sample != null;
            }
            var shift = hue.Shifts[(int)range];
            var center = Math.Max(0, (int)range - 1) * 60d;
            SliderField saturation = null!;
            HueBandEditor? editor = null;
            void Set(HslShift next)
            {
                shift = next;
                update(hue = hue.WithShift(range, next));
                if (editor != null) editor.Shift = shift.Hue;
                if (hue.Colorize) saturation.Track = SliderTracks.Saturation(shift.Hue);
            }
            double SaturationInput(double value) => hue.Colorize
                ? value < 0 ? (100 + value) / 4 : 25 + value * .75 : value;
            double SaturationModel(double value) => hue.Colorize
                ? value < 25 ? value * 4 - 100 : (value - 25) / .75 : value;
            var hueField = PanelParameter.Create("Hue", shift.Hue, hue.Colorize ? 0 : -180, hue.Colorize ? 360 : 180,
                v => Set(shift with { Hue = v }), unit: "°", track: SliderTracks.Spectrum(hue.Colorize ? 180 : center), reset: 0);
            saturation = PanelParameter.Create("Saturation", SaturationInput(shift.Saturation), hue.Colorize ? 0 : -100, 100,
                v => Set(shift with { Saturation = SaturationModel(v) }), track: SliderTracks.Saturation(hue.Colorize ? shift.Hue : center),
                reset: hue.Colorize ? 25 : 0);
            var lightness = PanelParameter.Create("Lightness", shift.Lightness, -100, 100, v => Set(shift with { Lightness = v }),
                track: SliderTracks.Lightness, reset: 0);
            rows.Children.AddRange([hueField, saturation, lightness]);
            syncSliders = next =>
            {
                Set(next);
                hueField.Value = next.Hue;
                saturation.Value = SaturationInput(next.Saturation);
                lightness.Value = next.Lightness;
            };
            bandOptions.IsVisible = hasBand;
            if (!hasBand) return;

            var band = hue.BandFor(range);
            var defaults = HueBand.Default(range);
            editor = new HueBandEditor(band, Ui.WorkingProfile(owner), Ui.DisplayProfile(owner))
            { Name = "HueBand", Shift = shift.Hue, Inverted = hue.IsRangeInverted(range) };
            var angles = PaintLayout.Caption("");
            angles.HorizontalAlignment = HorizontalAlignment.Center;
            var fields = new List<SliderField>();
            void UpdateBand(HueBand next)
            {
                band = next.Normalized();
                update(hue = hue.WithBand(range, band));
                ShowBand();
            }
            void ShowBand()
            {
                editor.Band = band;
                var values = new[] { band.Start, band.FadeIn, band.Width, band.FadeOut };
                for (var i = 0; i < fields.Count; i++) fields[i].Value = values[i];
                var fullStart = band.Start + band.FadeIn;
                var fullEnd = fullStart + band.Width;
                angles.Text = string.Join("   ", new[] { band.Start, fullStart, fullEnd, fullEnd + band.FadeOut }
                    .Select(angle => $"{Math.Round(HueBand.Wrap(angle)) % 360:0}°"));
            }
            editor.Changed += UpdateBand;
            syncBand = UpdateBand;
            var labels = new[] { "Range start", "Fade in", "Full range", "Fade out" };
            var resetValues = new[] { defaults.Start, defaults.FadeIn, defaults.Width, defaults.FadeOut };
            for (var i = 0; i < labels.Length; i++)
            {
                var index = i;
                fields.Add(PanelParameter.Create(labels[i], 0, 0, 360, v => UpdateBand(index switch
                {
                    0 => band with { Start = v },
                    1 => band with { FadeIn = v },
                    2 => band with { Width = v },
                    _ => band with { FadeOut = v }
                }), step: .1, format: "0.0", unit: "°", reset: resetValues[i]));
            }
            var details = Ui.Column(6, [.. fields, Capsule("Reset hue range", () => UpdateBand(defaults))]);
            details.IsVisible = false;
            var arrow = Ui.DropArrow(Palette.Secondary);
            var exact = new Button
            {
                Name = "HueRangeDetails", Classes = { "flat" }, MinHeight = 0, Height = PanelParameter.ControlHeight,
                Padding = new Thickness(0, 0, 5, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
                Content = PaintLayout.Columns("*,Auto", 8, Ui.Label(Locale.T("Hue range boundaries")), arrow)
            };
            AutomationProperties.SetName(exact, Locale.T("Hue range boundaries"));
            exact.Click += (_, _) =>
            {
                details.IsVisible = !details.IsVisible;
                arrow.RenderTransform = details.IsVisible ? new RotateTransform(180) : null;
            };
            var invert = Ui.Switch("Apply outside this range", editor.Inverted, value =>
            {
                editor.Inverted = value;
                update(hue = hue.WithRangeInverted(range, value));
            });
            bandOptions.Children.AddRange([Heading("Hue range and feathering"), editor, angles, invert, exact, details]);
            ShowBand();
        }

        if (sample != null)
        {
            SKPoint dragStart = default;
            HslShift before = default;
            bool targeting = false;
            sample.Canvas.StartFilterPointer = point =>
            {
                if (mode == null || sample.Read(point) is not { } color) return false;
                ColorMath.RgbToHsl(color.Red, color.Green, color.Blue, out var degrees, out var chroma, out _);
                if (chroma < .02) return false;
                if (mode == HueSampling.Target)
                {
                    if (range == HueRange.Master)
                        picker.SelectedIndex = 1 + (int)Math.Round(degrees / 60) % 6;
                    dragStart = point;
                    before = hue.Shifts[(int)range];
                    targeting = true;
                    return true;
                }
                if (range != HueRange.Master)
                    syncBand?.Invoke(SampledBand(hue.BandFor(range), degrees, mode.Value));
                return false;
            };
            sample.Canvas.MoveFilterPointer = point =>
            {
                if (!targeting) return;
                var x = sample.Canvas.ToScreen(point).X - sample.Canvas.ToScreen(dragStart).X;
                var next = sample.Canvas.FilterPointerAlt
                    ? hue.Shifts[(int)range] with { Hue = Math.Clamp(before.Hue + x, -180, 180) }
                    : hue.Shifts[(int)range] with { Saturation = Math.Clamp(before.Saturation + x / 2, -100, 100) };
                syncSliders?.Invoke(next);
            };
            sample.Canvas.EndFilterPointer = cancelled =>
            {
                if (targeting && cancelled) syncSliders?.Invoke(before);
                targeting = false;
            };
        }
        picker.IsEnabled = !hue.Colorize;
        Build();
        return Ui.Column(13, PaintLayout.Columns("*,Auto", 5, picker, tools), tip, rows, bandOptions,
            PaintLayout.Columns("*,Auto", 7, colorize, reset));
    }

    private static HueBand SampledBand(HueBand band, double degrees, HueSampling mode)
    {
        if (mode == HueSampling.Replace) return band with { Start = HueBand.Wrap(degrees - band.FadeIn - band.Width / 2) };
        var fullStart = band.Start + band.FadeIn;
        if (mode == HueSampling.Add)
        {
            if (band.Weight(degrees) >= 1) return band;
            var left = HueBand.Wrap(fullStart - degrees);
            var right = HueBand.Wrap(degrees - fullStart - band.Width);
            return (left <= right
                ? band with { Start = band.Start - left, Width = band.Width + left }
                : band with { Width = band.Width + right }).Normalized();
        }
        var span = band.FadeIn + band.Width + band.FadeOut;
        var offset = HueBand.Wrap(degrees - band.Start);
        if (offset >= span) return band;
        if (offset < span / 2)
        {
            var trim = Math.Min(span, offset + 1);
            var fade = Math.Min(band.FadeIn, span - trim);
            var width = Math.Max(0, span - trim - fade - band.FadeOut);
            return new HueBand(band.Start + trim, fade, width, span - trim - fade - width).Normalized();
        }
        var end = Math.Max(0, offset - 1);
        var leading = Math.Min(band.FadeIn, end);
        var trailing = Math.Min(band.FadeOut, end - leading);
        return new HueBand(band.Start, leading, end - leading - trailing, trailing).Normalized();
    }
}
