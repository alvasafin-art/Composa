using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using Composa.Selections;
using SkiaSharp;

namespace Composa.App.Tests;

public class SelectionAndShapeBarTests
{
    private readonly MainWindow window;
    private readonly EditorSession session;

    public SelectionAndShapeBarTests()
    {
        window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        session = EditorSession.NewCanvas(600, 400, SKColors.White);
        window.AddSession(session);
        Dispatcher.UIThread.RunJobs();
    }

    private Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(x, y)), window)!.Value;

    [AvaloniaFact]
    public async Task Tab_switches_the_magic_tool_to_object_mode_and_a_click_selects_the_object()
    {
        window.Settings.ObjectSelectionModel = ObjectSelectionSource.Local;
        session.AddImageLayer("box", Rendering.Pixels.NewColor(80, 60), new SKPoint(300, 200));
        session.ActiveLayer!.Pixels!.Erase(SKColors.Red);
        session.InvalidateAll();
        session.SampleAllLayers = true;
        window.SelectTool(Tool.Wand);
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(WandMode.Object, session.WandMode);
        Assert.Equal(Tool.Wand, session.Tool);
        window.MouseDown(At(300, 200), MouseButton.Left);
        window.MouseUp(At(300, 200), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var selection = await WaitForSelection();
        var bounds = SelectionMask.Bounds(selection, 128);
        Assert.InRange(bounds.Left, 252, 268); Assert.InRange(bounds.Top, 162, 178);
        Assert.InRange(bounds.Right, 332, 348); Assert.InRange(bounds.Bottom, 222, 238);

        // Marquee and lasso retain the expanded selection controls.
        window.SelectTool(Tool.Lasso);
        var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
        var expand = buttons.Single(b => b.Content as string == "Expand");
        Assert.True(expand.IsEnabled);
        session.SelectionExpandAmount = 5;
        expand.Command?.Execute(null);
        var point = expand.TranslatePoint(new Point(expand.Bounds.Width / 2, expand.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new SKRectI(bounds.Left-5,bounds.Top-5,bounds.Right+5,bounds.Bottom+5), SelectionMask.Bounds(session.Selection!, 128));

        window.KeyPressQwerty(PhysicalKey.D, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control | RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
        Assert.False(SelectionMask.IsEmpty(await WaitForSelection()));
        Assert.Equal("Object Selection", session.History.UndoName);

        async Task<SKBitmap> WaitForSelection()
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (session.Selection == null && elapsed.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
            }
            return Assert.IsType<SKBitmap>(session.Selection);
        }
    }

    [AvaloniaFact]
    public void Shift_U_reaches_the_line_shape_and_dragging_draws_one()
    {
        window.SelectTool(Tool.Shape);
        session.ShapeKind = ShapeKind.Ellipse;
        window.KeyPressQwerty(PhysicalKey.U, RawInputModifiers.Shift);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ShapeKind.Line, session.ShapeKind);
        session.Foreground = SKColors.Blue;
        session.ShapeLineWidth = 8;
        window.MouseDown(At(100, 100), MouseButton.Left);
        window.MouseMove(At(300, 110), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
        window.MouseUp(At(300, 110), MouseButton.Left, RawInputModifiers.Shift);
        Dispatcher.UIThread.RunJobs();
        var line = Assert.Single(session.Document.Layers, l => l.Shape?.Kind == ShapeKind.Line);
        Assert.Equal(8, line.Shape!.LineWidth);
        // Shift snapped the slight slope away: a flat line 8 pixels tall.
        Assert.Equal(8, line.Transform.Height);
        TestColor(SKColors.Blue, session.Composite().GetPixel(200, 100));
        Screenshots.Save(window, "24-line-shape");
    }

    private static void TestColor(SKColor expected, SKColor actual) =>
        Assert.True(Math.Abs(expected.Red - actual.Red) < 3 && Math.Abs(expected.Green - actual.Green) < 3 && Math.Abs(expected.Blue - actual.Blue) < 3, $"expected {expected}, found {actual}");
}
