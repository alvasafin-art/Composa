using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class ChannelMixerHighPassUiTests
{
    [AvaloniaFact]
    public async Task Mixer_presets_gray_and_RGB_rows_stay_independent_and_commit_one_edit_or_cancel()
    {
        var window = new MainWindow { Width = 1280, Height = 860 }; window.Show(); var session = Scene();
        var original = new ChannelMixerAdjustment(); var layer = session.AddAdjustmentLayer(original); window.AddSession(session); var state = session.History.CurrentId;
        try
        {
            var task = Invoke(window, "EditAdjustmentLayer", layer, false); var dialog = PropertiesTest.Open(window);
            Combo(dialog, "MixerPreset").SelectedItem = "Swap Red / Blue"; await Tick(); Assert.Equal(new ChannelMix(0, 0, 100), ((ChannelMixerAdjustment)layer.Adjustment!).Red);
            var mono = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "MixerMonochrome"); mono.IsChecked = true; Dispatcher.UIThread.RunJobs();
            Assert.Equal("Gray", Combo(dialog, "MixerOutput").SelectedItem); Assert.Equal(40, Field(dialog, "Red").Value);
            Number(window, dialog, "Constant", "10"); await Tick(); Assert.Equal(10, ((ChannelMixerAdjustment)layer.Adjustment!).Gray.Constant); Assert.Equal("Custom", Combo(dialog, "MixerPreset").SelectedItem);
            mono.IsChecked = false; Dispatcher.UIThread.RunJobs(); Combo(dialog, "MixerOutput").SelectedItem = "Blue"; Dispatcher.UIThread.RunJobs();
            Assert.Equal(100, Field(dialog, "Red").Value); Assert.Equal(0, Field(dialog, "Blue").Value); Assert.Equal($"Total: {100:0.0}%", dialog.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "MixerTotal").Text);
            Assert.Equal(state, session.History.CurrentId); Assert.True(Screenshots.Save(window, "channel-mixer-rgb16")); PropertiesTest.Press(dialog, "Apply"); await Finish(task); Assert.Equal("Edit Adjustment", session.History.UndoName);
            var accepted = Assert.IsType<ChannelMixerAdjustment>(layer.Adjustment); Assert.False(accepted.Monochrome); Assert.Equal(10, accepted.Gray.Constant); session.Undo(); Assert.True(original.ContentEquals(session.Document.Find(layer.Id)!.Adjustment!));
            layer = session.Document.Find(layer.Id)!; task = Invoke(window, "EditAdjustmentLayer", layer, false); dialog = PropertiesTest.Open(window); Combo(dialog, "MixerPreset").SelectedItem = "Monochrome red filter"; await Tick();
            PropertiesTest.Press(dialog, "Cancel"); await Finish(task); Assert.True(original.ContentEquals(session.Document.Find(layer.Id)!.Adjustment!)); Assert.Equal(state, session.History.CurrentId);
        }
        finally { session.MarkSaved("mixer-ui.cmps", session.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public async Task High_pass_smart_filter_radius_is_editable_and_cancel_restores_the_committed_stack()
    {
        var window = new MainWindow { Width = 1280, Height = 860 }; window.Show(); var session = Scene(); window.AddSession(session); var layer = session.ActiveLayer!; var source = layer.Pixels!; var bytes = source.Bytes; var state = session.History.CurrentId;
        try
        {
            var task = Invoke(window, "SmartFilter", FilterKind.HighPass, null, null);
            var panel = Properties(window);
            Assert.Equal(2, Field(panel, "Radius").Value);
            Number(window, panel, "Radius", "3.5"); Assert.Equal(3.5, Field(panel, "Radius").Value);
            await AwaitRadius(session, 3.5);
            Assert.Equal(state, session.History.CurrentId); Assert.Same(source, layer.Pixels); Assert.Empty(layer.SmartFilters); Assert.Equal(bytes, source.Bytes);
            Press(panel, "Apply"); await Finish(task); Assert.Equal("Add Smart Filter", session.History.UndoName); var filter = layer.SmartFilters[0];
            Assert.Same(source, layer.FilterSource); Assert.Equal(3.5, filter.Settings.Radius); Assert.Equal(bytes, source.Bytes);
            var applied = layer.Pixels;
            Assert.True(Screenshots.Save(window, "high-pass-rgb16"));
            task = Invoke(window, "SmartFilter", FilterKind.HighPass, layer, filter); panel = Properties(window);
            Number(window, panel, "Radius", "12"); Assert.Equal(12, Field(panel, "Radius").Value);
            await AwaitRadius(session, 12);
            Assert.Same(applied, layer.Pixels); Assert.Equal(3.5, Assert.Single(layer.SmartFilters).Settings.Radius);
            Press(panel, "Cancel"); await Finish(task); layer = session.ActiveLayer!; Assert.Equal(3.5, layer.SmartFilters[0].Settings.Radius); Assert.Same(source, layer.FilterSource);
            session.Undo(); Assert.Empty(session.ActiveLayer!.SmartFilters); Assert.Same(source, session.ActiveLayer.Pixels); Assert.Equal(state, session.History.CurrentId);
        }
        finally { session.MarkSaved("high-pass-ui.cmps", session.History.CurrentId); window.Close(); }
    }

    private static EditorSession Scene()
    {
        var document = new Document(360, 240) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var image = Pixels.NewWorkingColor(360, 240, document.Depth, document.Profile);
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = SKColors.CornflowerBlue.WithAlpha(150) })
        { canvas.DrawRect(10, 10, 340, 220, paint); paint.Color = SKColors.Gold.WithAlpha(180); for (var x = 35; x < 330; x += 35) canvas.DrawRect(x, 35, 12, 170, paint); }
        document.InsertAboveActive(Layer.Raster("Texture", image)); return new(document);
    }
    private static Grid Properties(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        return window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
    }
    private static void Press(Control panel, string action) => panel.GetVisualDescendants().OfType<Button>()
        .Single(button => Equals(button.Content, action)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static SliderField Field(Control editor, string label) => editor.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == label);
    private static ComboBox Combo(Control dialog, string name) => dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == name);
    private static void Number(Window window, Control editor, string label, string value)
    { var field = Field(editor, label); field.BeginEdit(); Dispatcher.UIThread.RunJobs(); field.GetVisualDescendants().OfType<TextBox>().Single().Text = value; window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); Dispatcher.UIThread.RunJobs(); }
    private static Task Invoke(MainWindow window, string name, params object?[] args) => (Task)typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args)!;
    private static async Task Tick() { await Task.Delay(60); Dispatcher.UIThread.RunJobs(); }
    private static async Task AwaitRadius(EditorSession session, double expected)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (FilterPreviewAssertions.DisplayedLayer(session)?.SmartFilters.SingleOrDefault()?.Settings.Radius != expected &&
            deadline.Elapsed < TimeSpan.FromSeconds(6))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
        }
        var preview = Assert.IsType<Layer>(FilterPreviewAssertions.DisplayedLayer(session));
        Assert.Equal(expected, Assert.Single(preview.SmartFilters).Settings.Radius);
        Assert.NotNull(preview.FilterSource);
        Assert.NotSame(session.ActiveLayer!.Pixels, preview.Pixels);
        Assert.Equal(SKColorType.RgbaF32, preview.Pixels!.ColorType);
    }
    private static async Task Finish(Task task)
    { for (var i = 0; i < 300 && !task.IsCompleted; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); } Assert.True(task.IsCompleted); await task; }
}
