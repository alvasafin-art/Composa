using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class NumericFieldInputTests
{
    private readonly MainWindow window;
    private readonly EditorSession session;

    public NumericFieldInputTests()
    {
        window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        session = EditorSession.NewCanvas(600, 400, SKColors.White);
        window.AddSession(session);
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBlock Label(Visual root, string text) => root.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == text);

    private static void Drag(Window on, Control label, double dx, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var start = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), on)!.Value;
        on.MouseDown(start, MouseButton.Left, modifiers);
        on.MouseMove(start + new Vector(dx, 0), RawInputModifiers.LeftMouseButton | modifiers);
        on.MouseUp(start + new Vector(dx, 0), MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Dragging_a_transform_label_is_one_edit_while_dragging_the_number_preserves_it()
    {
        var layer = session.AddImageLayer("box", Rendering.Pixels.NewColor(80, 60), new SKPoint(300, 200));
        var x = layer.Transform.X;
        window.SelectTool(Tool.Move);
        Dispatcher.UIThread.RunJobs();
        var label = Label(window, "X");
        var number = ((Panel)label.Parent!).Children.OfType<NumericUpDown>().Single();
        var history = session.History.CurrentId;
        Drag(window, label, 40);
        Assert.Equal(x + 40, session.Document.Find(layer.Id)!.Transform.X);
        var moved = session.History.CurrentId;
        Assert.NotEqual(history, moved);
        Drag(window, number, -40);
        Drag(window, number, 40, RawInputModifiers.Alt);
        Assert.Equal(x + 40, session.Document.Find(layer.Id)!.Transform.X);
        Assert.Equal(moved, session.History.CurrentId);
        session.Undo();
        Assert.Equal(x, session.Document.Find(layer.Id)!.Transform.X);
        Assert.Equal(history, session.History.CurrentId);
    }

    [AvaloniaFact]
    public void Dragging_the_units_preserves_the_text_size()
    {
        var layer = session.AddText(new SKPoint(100, 100), new TextStyle { Text = "Hello", Size = 73, FontFamily = session.TextDefaults.FontFamily });
        window.SelectTool(Tool.Text);
        Dispatcher.UIThread.RunJobs();
        var field = window.GetVisualDescendants().OfType<NumericUpDown>().Single(c => c.Name == "TextSize");
        var label = Label((Grid)field.Parent!, "px");
        label.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Drag(window, label, 10);
        Assert.Equal(73, session.Document.Find(layer.Id)!.Text!.Size);
        Assert.False(session.IsEditingText);
    }

    [AvaloniaFact]
    public void Dragging_dialog_labels_and_numbers_preserves_the_dimensions()
    {
        _ = CanvasDialogs.NewCanvas(window, SKColors.White);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last();
        try
        {
            var width = dialog.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "NewCanvasWidth");
            var height = dialog.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.Name == "NewCanvasHeight");
            Assert.Equal(1080m, width.Value);
            Assert.Equal(1350m, height.Value);
            Drag(dialog, Label(dialog, "Width"), -20);
            Drag(dialog, height, 20);
            Assert.Equal(1080m, width.Value);
            Assert.Equal(1350m, height.Value);
        }
        finally
        {
            dialog.Close(false);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
