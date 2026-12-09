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
using SkiaSharp;

namespace Composa.App.Tests;

public class HueBandUiTests
{
    [AvaloniaFact]
    public async Task Circular_handles_numeric_fields_reset_and_cancelled_drag_remain_one_adjustment_edit()
    {
        var window = new MainWindow { Width = 1280, Height = 860 }; window.Show();
        var session = EditorSession.NewCanvas(400, 300, SKColors.Red); session.ChangeColorDepth(ColorDepth.Sixteen); session.AssignColorProfile(RgbProfile.DisplayP3);
        var initial = new HueSaturationAdjustment().WithShift(HueRange.Reds, new(50, 0, 0)); var layer = session.AddAdjustmentLayer(initial); window.AddSession(session); var state = session.History.CurrentId;
        try
        {
            var task = Edit(window, layer); Dispatcher.UIThread.RunJobs();
            if (task.IsFaulted) await task;
            var dialog = Panel(window); Dispatcher.UIThread.RunJobs();
            Range(dialog).SelectedItem = "Reds"; Dispatcher.UIThread.RunJobs(); var editor = Band(dialog);
            Drag(window, editor, 345, 330); Assert.InRange(editor.Band.FadeIn, 14.99, 15.01); Assert.InRange(editor.Band.Width, 44.99, 45.01);
            Drag(window, editor, 180, 210); Assert.InRange(editor.Band.Start, 344.99, 345.01);
            editor.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            Assert.InRange(editor.Band.Start, 345.89, 345.91);
            var beforeDrag = editor.Band; window.MouseDown(At(window, editor, beforeDrag.Start), MouseButton.Left);
            window.MouseMove(At(window, editor, beforeDrag.Start - 10), RawInputModifiers.LeftMouseButton); Assert.NotEqual(beforeDrag, editor.Band);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); window.MouseUp(At(window, editor, beforeDrag.Start - 10), MouseButton.Left); Assert.Equal(beforeDrag, editor.Band); Assert.Same(dialog, Panel(window));
            dialog.GetVisualDescendants().OfType<Button>().Single(e => e.Name == "HueRangeDetails").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reset hue range").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(HueBand.Default(HueRange.Reds), editor.Band);
            var numeric = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Fade in"); numeric.BeginEdit(); Dispatcher.UIThread.RunJobs();
            var input = numeric.GetVisualDescendants().OfType<TextBox>().Single();
            input.Text = "21.5";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await Tick();
            Assert.Equal(21.5, editor.Band.FadeIn); Assert.Equal(21.5, ((HueSaturationAdjustment)layer.Adjustment!).BandFor(HueRange.Reds).FadeIn); Assert.Equal(state, session.History.CurrentId);
            Assert.True(Screenshots.Save(window, "hsl-custom-band-rgb16")); Accept(dialog); await Finish(task); Assert.Equal("Edit Adjustment", session.History.UndoName);
            session.Undo(); Assert.True(initial.ContentEquals(session.Document.Find(layer.Id)!.Adjustment!)); Assert.Equal(state, session.History.CurrentId);
        }
        finally { session.MarkSaved("hsl-ui.cmps", session.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Colorize_returns_to_master_and_cancelling_restores_all_custom_ranges()
    {
        var window = new MainWindow { Width = 1280, Height = 860 }; window.Show(); var session = EditorSession.NewCanvas(300, 200, SKColors.Cyan);
        var initial = new HueSaturationAdjustment().WithShift(HueRange.Reds, new(20, 0, 0)).WithBand(HueRange.Reds, new(160, 10, 20, 10)); var layer = session.AddAdjustmentLayer(initial); window.AddSession(session); var state = session.History.CurrentId;
        try
        {
            var task = Edit(window, layer); Dispatcher.UIThread.RunJobs();
            if (task.IsFaulted) await task;
            var dialog = Panel(window); Range(dialog).SelectedItem = "Reds"; Dispatcher.UIThread.RunJobs();
            Assert.Equal(initial.BandFor(HueRange.Reds), Band(dialog).Band);
            var colorize = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content as string == "Colorize"); colorize.IsChecked = true; Dispatcher.UIThread.RunJobs(); await Tick();
            Assert.Equal("Master", Range(dialog).SelectedItem); Assert.False(Range(dialog).IsEnabled); Assert.Empty(dialog.GetVisualDescendants().OfType<HueBandEditor>()); Assert.True(((HueSaturationAdjustment)layer.Adjustment!).Colorize);
            dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Cancel")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Finish(task); Assert.Equal(state, session.History.CurrentId); Assert.True(initial.ContentEquals(session.Document.Find(layer.Id)!.Adjustment!));
        }
        finally { session.MarkSaved("hsl-ui.cmps", session.History.CurrentId); window.Close(); }
    }

    private static Grid Panel(Window window) => window.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "FilterWorkspace");
    private static ComboBox Range(Control dialog) => dialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.Cast<object>().Contains("Reds"));
    private static HueBandEditor Band(Control dialog) => dialog.GetVisualDescendants().OfType<HueBandEditor>().Single();
    private static Point At(Window dialog, HueBandEditor editor, double hue) => editor.TranslatePoint(new(6 + hue / 360 * (editor.Bounds.Width - 12), 20), dialog)!.Value;
    private static void Drag(Window window, HueBandEditor editor, double from, double to)
    { window.MouseDown(At(window, editor, from), MouseButton.Left); window.MouseMove(At(window, editor, to), RawInputModifiers.LeftMouseButton); window.MouseUp(At(window, editor, to), MouseButton.Left); Dispatcher.UIThread.RunJobs(); }
    private static Task Edit(MainWindow window, Layer layer) => (Task)typeof(MainWindow).GetMethod("EditAdjustmentLayer", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [layer, false])!;
    private static void Accept(Control dialog) => dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Apply")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task Tick() { await Task.Delay(40); Dispatcher.UIThread.RunJobs(); }
    private static async Task Finish(Task task)
    { for (var i = 0; i < 300 && !task.IsCompleted; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); } Assert.True(task.IsCompleted); await task; }
}
