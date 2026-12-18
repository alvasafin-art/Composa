using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class UnifiedInspectorTests
{
    private static Task Run(MainWindow window, string method, params object[] args) =>
        (Task)typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args)!;
    private static T Named<T>(Control owner, string id) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => c.Name == id);
    private static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Close(MainWindow window, EditorSession session)
    {
        session.MarkSaved("inspector.cmps", session.History.CurrentId);
        window.Close();
    }

    [AvaloniaFact]
    public void Draft_text_uses_geometry_inside_text_undo_step()
    {
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Show();
        var s = EditorSession.NewCanvas(720, 480, SKColors.White);
        window.AddSession(s);
        try
        {
            window.SelectTool(Tool.Text);
            var history = s.History.CurrentId;
            var editor = s.BeginText(new SKPoint(80, 140));
            editor.Insert("Composa");
            Dispatcher.UIThread.RunJobs();
            var geometry = Named<StackPanel>(window, "InspectorGeometry");
            var x = Named<NumericUpDown>(geometry, "ObjectTransformX");
            var before = s.ActiveLayer!.Transform.X;
            x.Value += 24;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(before + 24, s.ActiveLayer.Transform.X, 2);
            Assert.Same(editor, s.TextEdit);
            Assert.Equal(history, s.History.CurrentId);
            Assert.True(Screenshots.Save(window, "draft-text-geometry"));
            s.FinishText();
            s.Undo();
            Assert.Equal(history, s.History.CurrentId);
        }
        finally { s.FinishText(); Close(window, s); }
    }

    [AvaloniaFact]
    public void Property_search_focuses_visible_geometry_and_layer_actions_resolve_the_current_target()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        var s = EditorSession.NewCanvas(400, 300, SKColors.White);
        window.AddSession(s);
        try
        {
            window.SelectTool(Tool.Move);
            Dispatcher.UIThread.RunJobs();
            Click(Named<Button>(window, "LayerActions"));
            var layer = s.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)SKColors.Red, 16), new SKRect(10, 10, 210, 110))!;
            Dispatcher.UIThread.RunJobs();
            var width = Named<NumericUpDown>(window, "TransformW");
            Assert.True(width.IsEffectivelyVisible);
            typeof(MainWindow).GetMethod("FocusProperty", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(window, ["TransformW", true]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(width.IsEffectivelyVisible);
            Assert.Contains("property-result", width.Classes);
            Assert.True(width.IsKeyboardFocusWithin);
            Assert.Equal(layer, s.ActiveLayer);
        }
        finally { Close(window, s); }
    }

    [AvaloniaFact]
    public async Task Pixel_and_editable_previews_keep_settings_cancel_repeat_and_respect_selection()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        var s = EditorSession.NewCanvas(96, 72, SKColors.Coral);
        window.AddSession(s);
        var source = s.ActiveLayer!.Pixels;
        try
        {
            var original = s.History.CurrentId;
            foreach (var apply in new[] { false, true })
            {
                var edit = Run(window, "StartFilter", FilterKind.GaussianBlur, false);
                var panel = PropertiesTest.Open(window);
                var mode = Named<CheckBox>(panel, "KeepFilterEditable");
                var field = panel.GetVisualDescendants().OfType<SliderField>().First();
                var radius = field.Value;
                mode.IsChecked = true;
                mode.IsChecked = false;
                mode.IsChecked = true;
                Assert.Equal(radius, field.Value);
                Assert.Same(source, s.ActiveLayer!.Pixels);
                Assert.Empty(s.ActiveLayer.SmartFilters);
                Assert.Contains(PropertiesTest.Actions(panel).GetVisualAncestors().OfType<Grid>(), g => g.Name == "PreviewOptions");
                PropertiesTest.Press(panel, apply ? "Apply" : "Cancel");
                await edit.WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);
                if (!apply) Assert.Equal(original, s.History.CurrentId);
            }
            Assert.Single(s.ActiveLayer!.SmartFilters);
            Assert.Same(source, s.ActiveLayer.FilterSource);
            Assert.False(s.CanEditPixels);
            await Run(window, "RepeatFilter");
            Assert.Equal(2, s.ActiveLayer.SmartFilters.Length);
            s.Undo();
            s.Undo();
            Assert.Same(source, s.ActiveLayer!.Pixels);
            Assert.Equal(original, s.History.CurrentId);
            s.SelectRect(new SKRect(5, 5, 22, 32));
            var selected = Run(window, "StartFilter", FilterKind.GaussianBlur, false);
            var selectionPanel = PropertiesTest.Open(window);
            Assert.DoesNotContain(selectionPanel.GetVisualDescendants().OfType<Control>(), c => c.Name == "KeepFilterEditable");
            PropertiesTest.Press(selectionPanel, "Cancel");
            await selected;
            Assert.NotNull(s.Selection);
            Assert.Empty(s.ActiveLayer!.SmartFilters);
        }
        finally { Close(window, s); }
    }

    [AvaloniaFact]
    public void Visible_dimensions_link_both_axes_and_leave_an_unchanged_vector_after_cancel()
    {
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        var s = EditorSession.NewCanvas(400, 300, SKColors.White);
        window.AddSession(s);
        try
        {
            var layer = s.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)SKColors.Red, 16), new SKRect(10, 10, 210, 110))!;
            window.SelectTool(Tool.Move);
            Dispatcher.UIThread.RunJobs();
            var geometry = Named<StackPanel>(window, "InspectorGeometry");
            Assert.True(Named<NumericUpDown>(geometry, "TransformX").IsEffectivelyVisible);
            var height = Named<NumericUpDown>(geometry, "TransformH");
            Assert.True(height.IsEffectivelyVisible);
            height.Value = 120;
            Assert.Equal(240m, Named<NumericUpDown>(window, "TransformW").Value);
            var link = Named<ToggleButton>(window, "LinkObjectSize");
            link.IsChecked = false;
            Click(link);
            Named<NumericUpDown>(window, "TransformW").Value = 230;
            Assert.Equal(120m, height.Value);
            var corners = Named<ToggleButton>(window, "LinkRectangleCorners");
            Assert.True(Named<NumericUpDown>(window, "CommonCornerRadius").IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<NumericUpDown>(),
                field => field.Name == "CornerTopRight" && field.IsEffectivelyVisible);
            corners.IsChecked = false;
            Click(corners);
            Assert.True(Named<NumericUpDown>(window, "CornerTopRight").IsEffectivelyVisible);
            var saved = s.History.CurrentId;
            Assert.True(s.BeginFilteredSmartObject().IsSmartObject);
            s.Cancel();
            Assert.Equal(saved, s.History.CurrentId);
            Assert.Equal(layer.Id, s.ActiveLayer!.Id);
            Assert.NotNull(s.ActiveLayer.Shape);
            window.SelectTool(Tool.Shape);
            Dispatcher.UIThread.RunJobs();
            var shapeGeometry = Named<StackPanel>(window, "InspectorGeometry");
            Assert.Equal(230m, Named<NumericUpDown>(shapeGeometry, "ObjectTransformW").Value);
            Assert.Equal(120m, Named<NumericUpDown>(shapeGeometry, "ObjectTransformH").Value);
        }
        finally { Close(window, s); }
    }
}
