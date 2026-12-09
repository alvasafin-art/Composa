using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;
using Composa.Filters;

namespace Composa.App.Dialogs;

public static partial class AdjustmentDialogs
{
    private enum LevelSample { Black, Gray, White }

    private static Control LevelsEditor(LevelsAdjustment levels, Histogram? histogram, Action<Adjustment> update, AdjustmentSample? sample)
    {
        var channel = 0;
        bool syncing = false;
        Action? syncFields = null;
        LevelSample? mode = null;
        var graph = new HistogramView { Histogram = histogram, Height = 124, Margin = new Thickness(LevelsHandles.Inset, 0) };
        var input = new LevelsHandles(levels.Ranges[0], false) { Name = "LevelsInputHandles" };
        var output = new LevelsHandles(levels.Ranges[0], true) { Name = "LevelsOutputHandles" };
        var gradient = new Border
        {
            Height = 13, Margin = new Thickness(LevelsHandles.Inset, 0), CornerRadius = new CornerRadius(3),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.White, 1) }
            }
        };

        LevelsRange Current() => levels.Ranges[channel];
        void Set(LevelsRange range)
        {
            if (syncing) return;
            if (range != Current()) update(levels = levels.WithRange(channel, range));
            syncFields?.Invoke();
        }
        var black = Number("Input black", 0, 253, value => Set(Current() with { InputBlack = Math.Min(value, Math.Max(0, Current().InputWhite - 2)) }));
        var gamma = Number("Gamma", .1, 9.99, value => Set(Current() with { Gamma = value }), .01, "0.00");
        var white = Number("Input white", 2, 255, value => Set(Current() with { InputWhite = Math.Max(value, Math.Min(255, Current().InputBlack + 2)) }));
        var lower = Number("Output black", 0, 255, value => Set(Current() with { OutputBlack = value }));
        var upper = Number("Output white", 0, 255, value => Set(Current() with { OutputWhite = value }));
        input.Changed += Set;
        output.Changed += Set;
        void Refresh()
        {
            syncing = true;
            var range = Current();
            input.Range = output.Range = range;
            black.Value = (decimal)range.InputBlack;
            white.Value = (decimal)range.InputWhite;
            gamma.Value = (decimal)range.Gamma;
            lower.Value = (decimal)range.OutputBlack;
            upper.Value = (decimal)range.OutputWhite;
            syncing = false;
        }

        syncFields = Refresh;

        var channelPicker = Ui.Combo(Channels, "RGB", text => text, text =>
        {
            channel = Array.IndexOf(Channels, text);
            graph.Channel = channel == 0 ? 3 : channel - 1;
            Refresh();
        }, 86);
        channelPicker.Name = "LevelsChannel";
        channelPicker.Height = PanelParameter.ControlHeight;
        channelPicker.MinHeight = 0;

        var sampleButtons = Enum.GetValues<LevelSample>().Select(value =>
        {
            var label = value switch
            {
                LevelSample.Black => "Black point", LevelSample.Gray => "Gray point", _ => "White point"
            };
            var button = new ToggleButton
            {
                Name = "LevelsSample" + value
            };
            var caption = Locale.T(label);
            void RefreshButton()
            {
                var ink = button.IsChecked == true ? Palette.SegmentText : Palette.Foreground;
                button.Content = Ui.Row(4, Icons.Create(Icons.Eyedropper, 13, ink), Ui.Label(caption, ink));
            }
            RefreshButton();
            button.IsCheckedChanged += (_, _) => RefreshButton();
            AutomationProperties.SetName(button, caption);
            return (Value: value, Button: button);
        }).ToArray();
        var hint = PaintLayout.Caption(Locale.T("Click the canvas to sample"));
        hint.IsVisible = false;
        hint.TextWrapping = TextWrapping.Wrap;
        void SelectSample(LevelSample? next)
        {
            mode = next;
            foreach (var item in sampleButtons) item.Button.IsChecked = item.Value == mode;
            hint.IsVisible = mode != null;
            sample?.Canvas.SetFilterPicker(mode != null);
        }

        foreach (var item in sampleButtons)
            item.Button.Click += (_, _) => SelectSample(mode == item.Value ? null : item.Value);

        if (sample != null)
            sample.Canvas.StartFilterPointer = p =>
            {
                if (mode is not { } active || sample.Read(p) is not { } rgb) return false;
                var next = levels.WithRange(0, new LevelsRange());
                var values = new[] { rgb.Red, rgb.Green, rgb.Blue };
                for (var i = 0; i < values.Length; i++)
                {
                    var range = levels.Ranges[i + 1];
                    var value = Math.Round(values[i] * 255);
                    var fraction = (value - range.InputBlack) / Math.Max(1, range.InputWhite - range.InputBlack);
                    var corrected = active switch
                    {
                        LevelSample.Black => range with { InputBlack = Math.Clamp(value, 0, Math.Max(0, range.InputWhite - 2)) },
                        LevelSample.White => range with { InputWhite = Math.Clamp(value, Math.Min(255, range.InputBlack + 2), 255) },
                        _ when fraction > 0 && fraction < 1 => range with { Gamma = Math.Clamp(Math.Log(fraction) / Math.Log(.5), .1, 9.99) },
                        _ => range
                    };
                    next = next.WithRange(i + 1, corrected);
                }
                update(levels = next);
                Refresh();
                return false;
            };

        void Automatic(LevelsAuto kind)
        {
            if (histogram == null) return;
            SelectSample(null);
            update(levels = LevelsAdjustment.Auto(histogram, kind));
            Refresh();
        }

        var reset = Capsule("Reset", () =>
        {
            SelectSample(null);
            update(levels = new LevelsAdjustment());
            channelPicker.SelectedIndex = 0;
            Refresh();
        });
        var auto = Ui.Column(6, Heading("Auto"), PaintLayout.Columns("*,*", 6,
            Capsule("Contrast", () => Automatic(LevelsAuto.Contrast)), Capsule("Color", () => Automatic(LevelsAuto.Color))),
            Capsule("Color + neutral midtones", () => Automatic(LevelsAuto.Neutral)));
        auto.IsEnabled = histogram != null;
        var rows = Ui.Column(14,
            PaintLayout.Columns("*,Auto", 8, Ui.Row(6, PaintLayout.Caption(Locale.T("Channel")), channelPicker), reset),
            Ui.Column(3, graph, input, PaintLayout.Columns("*,*,*", 7, Field("Input black", black), Field("Gamma", gamma), Field("Input white", white))),
            Ui.Column(3, gradient, output, PaintLayout.Columns("*,*", 8, Field("Output black", lower, 15), Field("Output white", upper, 15))),
            Ui.Column(6, Heading("Sample"), Ui.Segments(sampleButtons.Select(item => (Button)item.Button).ToArray()), hint), auto);
        foreach (var item in sampleButtons) item.Button.IsEnabled = sample != null;
        Refresh();
        return rows;
    }

    private static NumericUpDown Number(string label, double min, double max, Action<double> changed, double step = 1, string format = "0")
    {
        var field = Ui.Number(min, min, max, changed, step, format, double.NaN);
        field.Name = "Levels" + label.Replace(" ", "");
        field.MinWidth = field.MinHeight = 0;
        field.Height = PanelParameter.ControlHeight;
        field.Padding = new Thickness(8, 0);
        field.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(field, Locale.T(label));
        return field;
    }

    private static Control Field(string label, NumericUpDown field, double captionHeight = 28) =>
        Ui.Column(4, new TextBlock { Text = Locale.T(label), Foreground = Palette.Secondary, FontSize = 11, TextWrapping = TextWrapping.Wrap, MinHeight = captionHeight, VerticalAlignment = VerticalAlignment.Top }, field);

    private static TextBlock Heading(string title) => Ui.Label(Locale.T(title), weight: FontWeight.SemiBold);

    private static Button Capsule(string text, Action click)
    {
        var button = Ui.TextButton(text, click);
        button.MinWidth = button.MinHeight = 0;
        button.Height = PanelParameter.ControlHeight;
        button.Padding = new Thickness(10, 0);
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }
}
