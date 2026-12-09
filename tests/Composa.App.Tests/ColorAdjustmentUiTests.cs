using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class ColorAdjustmentUiTests
{
    [AvaloniaFact]
    public async Task Levels_hue_and_color_picker_share_the_canvas_and_capture_their_properties()
    {
        var language = Locale.Language;
        Locale.Language = "ru";
        var window = new MainWindow { Width = 1230, Height = 960 };
        var fixture = Path.GetFullPath(Path.Combine(Screenshots.Folder, "../../docs/design/auto-layout-library/assets/coffee.jpg"));
        using var photo = SKBitmap.Decode(fixture);
        Assert.NotNull(photo);
        var session = EditorSession.NewCanvas(photo.Width, photo.Height);
        session.AddImageLayer("Кофе", photo, fit: false);
        session.Foreground = new SKColor(205, 113, 57);
        window.Show();
        window.AddSession(session);
        try
        {
            Pump();
            var start = session.History.CurrentId;
            var canvas = Assert.Single(window.GetVisualDescendants().OfType<CanvasView>());
            void Sample(SKPoint point)
            {
                var screen = canvas.TranslatePoint(canvas.ToScreen(point), window)!.Value;
                window.MouseDown(screen, MouseButton.Left);
                window.MouseUp(screen, MouseButton.Left);
                Pump();
            }

            var pending = Invoke(window, "Adjust", AdjustmentKind.Levels);
            Pump();
            var panel = Find<Grid>(window, "FilterWorkspace");
            var blackSampler = Find<ToggleButton>(panel, "LevelsSampleBlack");
            var graySampler = Find<ToggleButton>(panel, "LevelsSampleGray");
            var whiteSampler = Find<ToggleButton>(panel, "LevelsSampleWhite");
            Assert.Same(blackSampler.Parent, graySampler.Parent);
            Click(graySampler);
            Click(blackSampler);
            Assert.True(blackSampler.IsChecked);
            Assert.False(graySampler.IsChecked);
            Assert.False(whiteSampler.IsChecked);
            Sample(new SKPoint(180, 150));
            var channels = Find<ComboBox>(panel, "LevelsChannel");
            channels.SelectedIndex = 1;
            Assert.True(Find<NumericUpDown>(panel, "LevelsInputblack").Value > 0);
            Click(panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Locale.T("Reset"))));
            Find<NumericUpDown>(panel, "LevelsGamma").Value = 1.13m;
            Find<NumericUpDown>(panel, "LevelsInputblack").Value = 13;
            Find<NumericUpDown>(panel, "LevelsInputwhite").Value = 236;
            Click(graySampler);
            Assert.True(graySampler.IsChecked);
            await Preview();
            Assert.True(Screenshots.Save(window, "color-controls-levels"));
            Click(graySampler);
            Assert.False(graySampler.IsChecked);
            Cancel(panel);
            await pending;
            Assert.Equal(start, session.History.CurrentId);

            pending = Invoke(window, "Adjust", AdjustmentKind.HueSaturation);
            Pump();
            panel = Find<Grid>(window, "FilterWorkspace");
            Find<ComboBox>(panel, "HueRangePicker").SelectedIndex = (int)HueRange.Reds;
            Pump();
            var band = Find<HueBandEditor>(panel, "HueBand");
            Click(Find<ToggleButton>(panel, "HueSampleReplace"));
            Sample(new SKPoint(210, 215));
            Assert.NotEqual(HueBand.Default(HueRange.Reds), band.Band);
            Click(Find<ToggleButton>(panel, "HueSampleReplace"));
            panel.GetVisualDescendants().OfType<SliderField>().First(field => field.Label == "Hue").Nudge(24);
            var outside = panel.GetVisualDescendants().OfType<CheckBox>().Single(box => Equals(box.Content, Locale.T("Apply outside this range")));
            outside.IsChecked = true;
            Assert.True(band.Inverted);
            outside.IsChecked = false;
            await Preview();
            Assert.True(Screenshots.Save(window, "color-controls-hue"));
            Cancel(panel);
            await pending;
            Assert.Equal(start, session.History.CurrentId);

            pending = Invoke(window, "PickColor", true);
            Pump();
            panel = Find<Grid>(window, "FilterWorkspace");
            var picker = Assert.Single(panel.GetVisualDescendants().OfType<WorkingColorPicker>());
            Assert.Equal(session.Foreground, picker.Color);
            Sample(new SKPoint(410, 336));
            Assert.NotEqual(session.Foreground, picker.Color);
            Assert.Equal(new[] { "ColorR", "ColorG", "ColorB", "ColorHex" },
                picker.GetVisualDescendants().OfType<PaintValueField>().Select(field => field.Name));
            Assert.Empty(picker.GetVisualDescendants().OfType<RadioButton>());
            var rgbHeight = Find<Control>(picker, "ColorSquare").Height;
            Assert.True(Screenshots.Save(window, "color-controls-picker"));
            var sampled = picker.Color;
            Click(panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Locale.T("Apply"))));
            await pending;
            Assert.Equal(sampled, session.Foreground);

            session.SetCanvasColorMode(CanvasColorMode.CMYK);
            pending = Invoke(window, "PickColor", true);
            Pump();
            panel = Find<Grid>(window, "FilterWorkspace");
            picker = Assert.Single(panel.GetVisualDescendants().OfType<WorkingColorPicker>());
            Assert.Empty(picker.GetVisualDescendants().OfType<RadioButton>());
            Assert.Equal(new[] { "ColorC", "ColorM", "ColorY", "ColorK", "ColorHex" },
                picker.GetVisualDescendants().OfType<PaintValueField>().Select(field => field.Name));
            Assert.Equal(sampled, picker.Color);
            Assert.True(Find<Control>(picker, "ColorSquare").Height > rgbHeight);
            Assert.All(picker.GetVisualDescendants().OfType<PaintValueField>(), field => Assert.Same(Avalonia.Media.Brushes.Transparent, field.Background));

            var key = Find<TextBox>(panel, "ColorK");
            Assert.True(key.Focus());
            key.Text = "20";
            Assert.True(Find<Control>(panel, "ColorSquare").Focus());
            Pump();
            Assert.Equal("20", key.Text);
            Assert.NotEqual(sampled, picker.Color);
            Assert.True(Screenshots.Save(window, "color-controls-picker-cmyk"));
            Cancel(panel);
            await pending;
            Assert.Equal(sampled, session.Foreground);
        }
        finally
        {
            Locale.Language = language;
            session.MarkSaved("color-controls.cmps");
            window.Close();
        }
    }

    private static Task Invoke(MainWindow window, string command, object argument) =>
        (Task)typeof(MainWindow).GetMethod(command, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [argument])!;

    private static T Find<T>(Control root, string name) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Cancel(Control panel) =>
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Locale.T("Cancel"))));

    private static void Pump() => Dispatcher.UIThread.RunJobs();
    private static async Task Preview()
    {
        await Task.Delay(60, TestContext.Current.CancellationToken);
        Pump();
    }
}
