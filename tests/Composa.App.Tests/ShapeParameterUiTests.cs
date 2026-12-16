using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.IO;
using SkiaSharp;

namespace Composa.App.Tests;

public class ShapeParameterUiTests
{
    [AvaloniaFact]
    public void Brush_toolbar_keeps_secondary_sliders_and_toggles_in_the_advanced_flyout()
    {
        var window = new MainWindow { Width = 1750, Height = 850 };
        window.Show();
        var session = EditorSession.NewCanvas(640, 480);
        window.AddSession(session);
        try
        {
            Locale.Apply("ru", window, null);
            window.SelectTool(Tool.Brush);
            void CheckLayout(bool narrow)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var bar = window.GetVisualDescendants().OfType<ToolOptionsPanel>().Single(p => p.Classes.Contains("options"));
                Assert.Empty(bar.GetVisualDescendants().OfType<CheckBox>());
                var fields = bar.GetVisualDescendants().OfType<SliderField>().ToArray();
                Assert.Equal(new[] { "Size", "Hardness", "Flow", "Opacity" }, fields.Select(f => f.Label));
                Assert.Equal("Непрозрачность", Avalonia.Automation.AutomationProperties.GetName(fields[3]));
                var dynamics = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "BrushDynamics");
                Assert.Equal(narrow, bar.More.IsEffectivelyVisible);
                if (!dynamics.IsEffectivelyVisible)
                {
                    Assert.True(narrow);
                    bar.More.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(dynamics.IsEffectivelyVisible);
                var flyout = Assert.IsType<Avalonia.Controls.Flyout>(dynamics.Flyout);
                flyout.ShowAt(dynamics);
                var advanced = Assert.IsType<StackPanel>(flyout.Content);
                var sliders = advanced.Children.OfType<SliderField>().ToArray();
                Assert.Equal(new[] { "Spacing", "Smoothing" }, sliders.Select(field => field.Label));
                sliders[0].Nudge(1);
                sliders[1].Nudge(1);
                Assert.Equal(sliders[0].Value / 100, session.Brush.Spacing, 4);
                Assert.Equal(sliders[1].Value, session.Brush.Smoothing);
                var checks = advanced.Children.OfType<CheckBox>().ToArray();
                Assert.Equal(3, checks.Length);
                Assert.Equal("Размер от нажима", checks[0].Content);
                checks[0].IsChecked = !session.Brush.PressureSize;
                Assert.Equal(checks[0].IsChecked, session.Brush.PressureSize);
                flyout.Hide();
                var bounds = bar.Children.Where(c => c.IsVisible).Select(c => c.Bounds).ToArray();
                Assert.All(bounds, b => Assert.InRange(b.Right, 0, bar.Bounds.Width + 1));
                Assert.All(bounds, b => Assert.InRange(b.Bottom, 0, bar.Bounds.Height + 1));
                Assert.InRange(bar.Bounds.Height, 1, 44);
                Assert.True(Screenshots.Save(window, narrow ? "brush-options-ru-narrow" : "brush-options-ru-wide"));
            }
            CheckLayout(false);
            window.Width = 760;
            CheckLayout(true);
        }
        finally { Locale.Apply("en", window, null); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Click_configures_star_then_canvas_handles_and_opacity_update_the_same_object()
    {
        var window=new MainWindow { Width=1550,Height=900 }; window.Show();
        var session=EditorSession.NewCanvas(640,480); window.AddSession(session);
        try
        {
            session.ShapeKind=ShapeKind.Star; window.SelectTool(Tool.Shape); Dispatcher.UIThread.RunJobs();
            Point At(SKPoint doc) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(doc),window)!.Value;
            var point=At(new(100,100)); window.MouseDown(point,MouseButton.Left); window.MouseUp(point,MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var dialog=Assert.Single(window.OwnedWindows);
            var count=dialog.GetVisualDescendants().OfType<SliderField>().Single(f=>f.Label=="Points");
            count.Focus();
            for(int i=0;i<2;i++) {dialog.KeyPressQwerty(PhysicalKey.ArrowRight,RawInputModifiers.None); dialog.KeyReleaseQwerty(PhysicalKey.ArrowRight,RawInputModifiers.None);}
            Assert.Equal(7,count.Value);
            var create=dialog.GetVisualDescendants().OfType<Button>().Single(b=>b.IsDefault);
            create.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for(int i=0;i<80 && session.ActiveLayer?.Shape==null;i++) {await Task.Delay(10); Dispatcher.UIThread.RunJobs();}
            var layer=session.ActiveLayer!;
            Assert.Equal(7, layer.Shape!.Points); Assert.Equal(ShapeKind.Star, layer.Shape.Kind);
            var alpha=window.GetVisualDescendants().OfType<NumericUpDown>().Single(c=>c.Name=="LayerOpacity");
            alpha.Value=37; Assert.Equal(.37,layer.Opacity,4);
            var mid=At(layer.Matrix.MapPoint(layer.Pixels!.Width,layer.Pixels.Height/2));
            var handle=mid-new Vector(14,0); var end=handle+new Vector(16,0);
            window.MouseDown(handle,MouseButton.Left); window.MouseMove(end,RawInputModifiers.LeftMouseButton); window.MouseUp(end,MouseButton.Left);
            Assert.Equal(9,layer.Shape.Points);
            using var file=new MemoryStream(); ProjectFile.Write(session.Document,file); file.Position=0;
            Assert.Equal(layer.Shape,ProjectFile.Read(file).Layers.Last().Shape);
            window.SelectTool(Tool.Move); Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window,"shape-star-properties"));
        }
        finally {session.MarkSaved("shape.cmps",session.History.CurrentId);window.Close();}
    }
}
