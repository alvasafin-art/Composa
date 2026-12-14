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
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class ProfessionalToolsUiTests
{
    private static Task Invoke(MainWindow window, string name) => (Task)typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
    private static Point At(MainWindow window, CanvasView canvas, float x, float y) => canvas.TranslatePoint(canvas.ToScreen(new SKPoint(x, y)), window)!.Value;
    private static void Click(MainWindow window, CanvasView canvas, float x, float y)
    {
        var p = At(window, canvas, x, y); window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Dispatcher.UIThread.RunJobs();
    }
    [AvaloniaFact]
    public void Brush_flow_stays_inline_and_spacing_uses_the_advanced_flyout()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(300, 200, SKColors.White); window.AddSession(session);
        window.SelectTool(Tool.Brush); Dispatcher.UIThread.RunJobs();
        var fields = window.GetVisualDescendants().OfType<SliderField>().ToArray();
        var flow = fields.Single(f => f.Label == "Flow"); var size = fields.Single(f => f.Label == "Size");
        Assert.Equal(size.TranslatePoint(default, window)!.Value.Y, flow.TranslatePoint(default, window)!.Value.Y);
        Assert.DoesNotContain(fields, field => field.Label == "Spacing");
        flow.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None); Assert.Equal(.99, session.Brush.Flow, 2);
        var advanced = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "BrushDynamics");
        var flyout = Assert.IsType<Flyout>(advanced.Flyout);
        flyout.ShowAt(advanced);
        var spacing = Assert.IsType<StackPanel>(flyout.Content).Children.OfType<SliderField>().Single(field => field.Label == "Spacing");
        spacing.Nudge(1);
        Assert.Equal(spacing.Value / 100, session.Brush.Spacing, 4);
        flyout.Hide();
        Screenshots.Save(window, "professional-brush-options"); window.Close();
    }
    [AvaloniaFact]
    public void Pen_mouse_clicks_and_drag_handles_create_a_closed_editable_curve()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(300, 200, SKColors.White); window.AddSession(session);
        window.SelectTool(Tool.Pen); Dispatcher.UIThread.RunJobs(); var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
        Click(window, canvas, 40, 40);
        window.MouseDown(At(window, canvas, 240, 40), MouseButton.Left); window.MouseMove(At(window, canvas, 270, 70)); window.MouseUp(At(window, canvas, 270, 70), MouseButton.Left);
        Click(window, canvas, 200, 160); Click(window, canvas, 40, 40);
        Assert.NotNull(session.ActiveLayer!.Shape?.Path); Assert.True(session.ActiveLayer.Shape!.Path!.Closed);
        Assert.Equal(3, session.ActiveLayer.Shape.Path.Nodes.Length); Assert.NotEqual(session.ActiveLayer.Shape.Path.Nodes[1].X, session.ActiveLayer.Shape.Path.Nodes[1].OutX);
        Assert.False(session.IsInteracting); Screenshots.Save(window, "professional-pen-curve");
        var shape = session.ActiveLayer.Shape; var node = shape.Path.Nodes[0];
        var point = session.ActiveLayer.Matrix.MapPoint((float)node.X * session.ActiveLayer.Pixels!.Width, (float)node.Y * session.ActiveLayer.Pixels.Height);
        window.MouseDown(At(window, canvas, point.X, point.Y), MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(At(window, canvas, point.X, point.Y), MouseButton.Left, RawInputModifiers.Control);
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Assert.Equal(2, session.ActiveLayer.Shape!.Path!.Nodes.Length); session.Undo(); Assert.Equal(3, session.ActiveLayer!.Shape!.Path!.Nodes.Length);
        session.Undo(); Assert.Null(session.ActiveLayer!.Shape); window.Close();
    }
    [AvaloniaFact]
    public async Task Content_aware_workspace_and_mask_refinement_cancel_without_changing_pixels()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(160, 100, SKColors.White); window.AddSession(session);
        session.SelectRect(new SKRect(30, 25, 70, 65)); var original = session.ActiveLayer!.Pixels; var state = session.History.CurrentId;
        var fill = Invoke(window, "ContentAwareFillWorkspace"); Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.OfType<DialogWindow>().Single(); Assert.Equal("Content-Aware Fill", dialog.Title); Assert.True(session.IsPreviewing);
        Assert.True(dialog.CanResize); Assert.True(dialog.Width >= 900); Assert.True(dialog.Height >= 560);
        Screenshots.Save(dialog, "professional-content-aware-workspace"); dialog.Close(false); await fill;
        Assert.False(session.IsInteracting); Assert.Same(original, session.ActiveLayer!.Pixels); Assert.Equal(state, session.History.CurrentId);
        var refine = Invoke(window, "RefineSelection"); Dispatcher.UIThread.RunJobs();
        dialog = window.OwnedWindows.OfType<DialogWindow>().Single(); Assert.Equal("Select and Mask", dialog.Title);
        Screenshots.Save(dialog, "professional-select-mask"); dialog.Close(false); await refine;
        Assert.Equal(state, session.History.CurrentId); Assert.Same(original, session.ActiveLayer.Pixels); window.Close();
    }
    [AvaloniaFact]
    public void Object_selection_offers_only_SAM_Quality_while_disconnected()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); window.AddSession(EditorSession.NewCanvas(160, 100, SKColors.White));
        window.Session!.WandMode = WandMode.Object; window.SelectTool(Tool.Wand); Dispatcher.UIThread.RunJobs();
        var choice = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ObjectSelectionModel");
        Assert.Equal("Automatic · Local", choice.SelectedItem);
        Assert.Equal(ObjectSelectionSource.EfficientSamS, window.Settings.ObjectSelectionModel);
        Screenshots.Save(window, "professional-object-selection-models"); window.Close();
    }
    [AvaloniaFact]
    public async Task Shift_F5_fills_the_selection_without_a_settings_dialog()
    {
        var window = new MainWindow(); window.Show();
        var session = EditorSession.NewCanvas(80, 60, SKColors.White); window.AddSession(session);
        session.SelectRect(new SKRect(25, 15, 45, 35)); session.Fill(SKColors.Black);
        var original = session.ActiveLayer!;
        window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.Shift);
        for (int i = 0; i < 500 && session.Document.Layers.Count == 1; i++)
        {
            Assert.Empty(window.OwnedWindows.OfType<DialogWindow>());
            await Task.Delay(10); Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(2, session.Document.Layers.Count);
        using var rendered = session.Flatten();
        Assert.Equal(SKColors.White, rendered.GetPixel(35, 25));
        Assert.Equal(SKColors.Black, session.Document.Find(original.Id)!.Pixels!.GetPixel(35, 25));
        session.Undo(); Assert.Single(session.Document.Layers);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Content_aware_preview_accepts_a_repair_layer_and_undo_restores_the_original_stack()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(80, 60, SKColors.White); window.AddSession(session);
        session.SelectRect(new SKRect(25, 15, 45, 35)); session.Fill(SKColors.Black); var original = session.ActiveLayer!; var pixels = original.Pixels;
        var fill = Invoke(window, "ContentAwareFillWorkspace"); Dispatcher.UIThread.RunJobs(); var dialog = window.OwnedWindows.OfType<DialogWindow>().Single();
        var accept = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "OK");
        bool Ready() => dialog.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Full-resolution result");
        for (var i = 0; i < 500 && !Ready(); i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Assert.True(Ready());
        Assert.True(accept.IsEnabled); Screenshots.Save(dialog, "professional-content-aware-result");
        dialog.Close(true); for (var i = 0; i < 500 && !fill.IsCompleted; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); } await fill;
        Assert.Equal(2, session.Document.Layers.Count); Assert.Same(pixels, session.Document.Find(original.Id)!.Pixels);
        using var rendered = session.Flatten(); Assert.Equal(SKColors.White, rendered.GetPixel(35, 25));
        Assert.Equal("New Retouch Layer", session.History.UndoName); session.Undo(); Assert.Single(session.Document.Layers); Assert.Same(pixels, session.ActiveLayer!.Pixels); window.Close();
    }
    [AvaloniaFact]
    public async Task Smart_filter_properties_preview_and_cancel_restores_the_unfiltered_source()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(80, 60, SKColors.Red); window.AddSession(session);
        session.SelectRect(new SKRect(40, 0, 80, 60));
        session.Fill(SKColors.Blue);
        session.Deselect();
        var source = session.ActiveLayer!.Pixels;
        SKColor ViewportPixel()
        {
            using var output = Composa.Rendering.Pixels.NewColor(80, 60);
            session.RenderView(output, output.Info.Rect, Composa.Rendering.RenderView.Identity);
            return output.GetPixel(39, 30);
        }
        var before = ViewportPixel();
        var history = session.History.CurrentId;
        Layer? Preview() => FilterPreviewAssertions.DisplayedLayer(session);
        var method = typeof(MainWindow).GetMethod("SmartFilter", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var edit = (Task)method.Invoke(window, new object?[] { Composa.Filters.FilterKind.GaussianBlur, null, null })!; Dispatcher.UIThread.RunJobs();
        var panel = window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
        var radius = panel.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Radius");
        radius.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); Dispatcher.UIThread.RunJobs();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (Preview()?.SmartFilters.FirstOrDefault()?.Settings.Radius != radius.Value && deadline.Elapsed < TimeSpan.FromSeconds(10))
        { await Task.Delay(10, TestContext.Current.CancellationToken); Dispatcher.UIThread.RunJobs(); }
        // The viewport owns the preview. Its layer must have the complete stack while
        // the document, history and export still refer to the committed source.
        var preview = Assert.IsType<Layer>(Preview());
        Assert.NotNull(preview.FilterSource); Assert.Single(preview.SmartFilters); Assert.NotSame(source, preview.Pixels);
        Assert.Equal(radius.Value, preview.SmartFilters.Single().Settings.Radius);
        Assert.NotEqual(before, ViewportPixel());
        Assert.Equal(before, session.Composite().GetPixel(39, 30));
        Assert.Same(source, session.ActiveLayer.Pixels); Assert.Empty(session.ActiveLayer.SmartFilters);
        using (var exported = session.Flatten()) Assert.Equal(before, exported.GetPixel(39, 30));
        Assert.Equal(history, session.History.CurrentId);
        Screenshots.Save(window, "professional-smart-filter-preview");
        panel.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Cancel"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await edit;
        Assert.Null(Preview()); Assert.Equal(before, ViewportPixel()); Assert.Equal(history, session.History.CurrentId);
        Assert.Same(source, session.ActiveLayer!.Pixels); Assert.Null(session.ActiveLayer.FilterSource); Assert.False(session.IsInteracting);
        session.MarkSaved("preview.cmps", session.History.CurrentId); window.Close();
    }
    [AvaloniaFact]
    public void Healing_tool_opens_its_bar_and_requires_a_donor_before_painting()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var session = EditorSession.NewCanvas(80, 60, SKColors.White); window.AddSession(session);
        window.SelectTool(Tool.HealingBrush); Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Healing Brush");
        Assert.False(session.BeginStroke(new SKPoint(35, 25), out var problem)); Assert.Contains("Alt", problem!);
        Screenshots.Save(window, "professional-healing-brush"); window.Close();
    }
    [AvaloniaFact]
    public void Pen_draft_stays_in_its_document_and_ctrl_does_not_start_an_extra_path()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show(); var first = EditorSession.NewCanvas(100, 80, SKColors.White); window.AddSession(first);
        window.SelectTool(Tool.Pen); Dispatcher.UIThread.RunJobs(); var canvas = window.GetVisualDescendants().OfType<CanvasView>().Single();
        var transform = first.ActiveLayer!.Transform; var p = At(window, canvas, 20, 20);
        window.MouseDown(p, MouseButton.Left, RawInputModifiers.Control); window.MouseUp(p, MouseButton.Left, RawInputModifiers.Control);
        Click(window, canvas, 20, 20); Click(window, canvas, 70, 50);
        Assert.Equal(transform, first.ActiveLayer.Transform); Assert.Single(first.Document.Layers);
        var second = EditorSession.NewCanvas(120, 90, SKColors.Black); window.AddSession(second); Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, first.Document.Layers.Count); Assert.NotNull(first.ActiveLayer!.Shape?.Path); Assert.Single(second.Document.Layers); window.Close();
    }
}
