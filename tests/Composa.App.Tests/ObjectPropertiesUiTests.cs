using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class ObjectPropertiesUiTests
{
    [AvaloniaFact]
    public void Layer_opacity_stays_in_sync_between_layers_and_appearance()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var session = EditorSession.NewCanvas(200, 100, SKColors.LightBlue);
            window.AddSession(session);
            Check();
            session.AddLine(new SKPoint(10, 25), new SKPoint(180, 70), SKColors.Red, 3);
            Check();
            void Check()
            {
                Dispatcher.UIThread.RunJobs();
                var controls = window.GetVisualDescendants().OfType<NumericUpDown>().ToArray();
                var inspector = Assert.Single(controls, field => field.Name == "InspectorLayerOpacity");
                var layers = Assert.Single(controls, field => field.Name == "LayerOpacity");
                Assert.Equal(layers.Value, inspector.Value);
                inspector.Value = 65;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(.65, session.ActiveLayer!.Opacity, 4);
                Assert.Equal(65m, layers.Value);
                layers.Value = 48;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(.48, session.ActiveLayer!.Opacity, 4);
                Assert.Equal(48m, inspector.Value);
                session.Undo();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(65m, inspector.Value);
            }
        }
        finally { window.Close(); }
    }

    private static void Click(Window window, Control control)
    {
        control.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Selected_shape_properties_are_inline_and_consecutive_edits_undo_together()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        var session = EditorSession.NewCanvas(600, 400, SKColors.White); window.AddSession(session);
        var layer = session.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)new SKColor(0xFF, 0x8A, 0x3D), 20), new SKRect(150, 100, 450, 300))!;
        window.SelectTool(Tool.Move); Dispatcher.UIThread.RunJobs();
        NumericUpDown Corner() => window.GetVisualDescendants().OfType<NumericUpDown>().Single(f => f.Name == "CommonCornerRadius");
        Button Eye(string label) => window.GetVisualDescendants().OfType<Button>().Single(c => c.Name == label+"Visibility");
        Assert.Empty(window.OwnedWindows);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(20, Corner().Value);
        Assert.Equal(2, window.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Stroke width").Value);
        Assert.True(Corner().TranslatePoint(new Point(Corner().Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width);
        Corner().Value = 21;
        Corner().Value = 22;
        Assert.Equal(22, session.ActiveLayer!.Shape!.CornerRadius);
        Click(window, Eye("Stroke")); Assert.NotNull(session.ActiveLayer.Shape.Stroke);
        Screenshots.Save(window, "shape-properties-inline-move");
        Assert.Equal("Shape Properties", session.History.UndoName);
        Assert.False(session.IsInteracting);
        session.Undo();
        Assert.Equal("Rectangle", session.History.UndoName);
        Assert.Equal(20, session.ActiveLayer!.Shape!.CornerRadius); Assert.Null(session.ActiveLayer.Shape.Stroke);
        Assert.Equal(20, Corner().Value); Assert.Null(session.ActiveLayer.Shape.Stroke);
        session.Redo(); Assert.Equal(22, session.ActiveLayer!.Shape!.CornerRadius);
        window.SelectTool(Tool.Shape); Dispatcher.UIThread.RunJobs();
        Assert.Equal(22, Corner().Value);
        Click(window, Eye("Fill")); Assert.False(session.ActiveLayer.Shape.FillEnabled);
        Screenshots.Save(window, "shape-properties-inline-shape");
        session.SelectLayer(session.Document.Layers[0].Id); Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), c => c.Name == "StrokeVisibility");
        window.Close();
    }

    [AvaloniaFact]
    public void Rectangle_corner_link_is_per_layer_and_survives_project_save()
    {
        var window = new MainWindow { Width = 1280, Height = 800 };
        var session = EditorSession.NewCanvas(300, 240, SKColors.White);
        window.Show();
        window.AddSession(session);
        try
        {
            var style = new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Red, 0);
            var first = session.AddShape(style, new SKRect(20, 20, 120, 120))!;
            var second = session.AddShape(style, new SKRect(140, 20, 240, 120))!;
            session.SelectLayer(first.Id);
            window.SelectTool(Tool.Move);
            Dispatcher.UIThread.RunJobs();

            ToggleButton Link() => window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "LinkRectangleCorners");
            NumericUpDown Common() => window.GetVisualDescendants().OfType<NumericUpDown>().Single(f => f.Name == "CommonCornerRadius");
            NumericUpDown Corner(string name) => window.GetVisualDescendants().OfType<NumericUpDown>().Single(f => f.Name == "Corner" + name);
            double[] Radii() => Enumerable.Range(0, 4).Select(session.ActiveLayer!.Shape!.RadiusAt).ToArray();
            void ToggleLink() => Click(window, Link());
            Assert.True(Link().IsChecked);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<SliderField>(), f => f.Label == "Corner radius");
            Assert.True(Common().IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<NumericUpDown>(),
                field => field.Name == "CornerTopRight" && field.IsEffectivelyVisible);
            Common().Value = 24;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new double[] { 24, 24, 24, 24 }, Radii());
            Assert.Equal(24, Common().Value);

            ToggleLink();
            Assert.False(Link().IsChecked);
            foreach (var name in new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" })
            {
                Assert.True(Corner(name).IsEffectivelyVisible);
                Assert.Equal(24, Corner(name).Value);
            }
            Corner("BottomLeft").Value = 12;
            Assert.Equal(new double[] { 24, 24, 24, 12 }, Radii());
            session.SelectLayer(second.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.True(Link().IsChecked);
            session.SelectLayer(first.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Link().IsChecked);

            using var file = new MemoryStream();
            ProjectFile.Write(session.Document, file);
            file.Position = 0;
            var restored = ProjectFile.Read(file);
            Assert.False(restored.Find(first.Id)!.Shape!.AreCornersLinked());
            Assert.True(restored.Find(second.Id)!.Shape!.AreCornersLinked());

            ToggleLink();
            Assert.True(Link().IsChecked);
            Assert.Equal(new double[] { 24, 24, 24, 12 }, Radii());
            Assert.True(Common().IsEffectivelyVisible);
            Assert.False(Corner("BottomRight").IsEffectivelyVisible);
            Common().Value = 18;
            Assert.Equal(new double[] { 18, 18, 18, 18 }, Radii());
            session.Undo();
            Assert.True(Link().IsChecked);
            Assert.Equal(new double[] { 24, 24, 24, 12 }, Radii());
            session.Undo();
            Assert.False(Link().IsChecked);
        }
        finally { session.MarkSaved("rectangle-link.cmps", session.History.CurrentId); window.Close(); }
    }

    [AvaloniaFact]
    public void Shape_color_picker_previews_and_cancel_restores_the_original_pixels()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        var session = EditorSession.NewCanvas(600, 400, SKColors.White); window.AddSession(session);
        var layer = session.AddShape(new ShapeStyle(ShapeKind.Rectangle, (uint)SKColors.Red, 0), new SKRect(150, 100, 450, 300))!;
        window.SelectTool(Tool.Move); Dispatcher.UIThread.RunJobs();
        var pixels = layer.Pixels;
        var swatch = window.GetVisualDescendants().OfType<ColorSwatch>().Single(b => ToolTip.GetTip(b) as string == "Fill color");
        Click(window, swatch); var dialog = PropertiesTest.Color(window);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Fill color");
        var picker = dialog.GetVisualDescendants().OfType<TextBox>().Single(c=>c.Name=="ColorHex");
        picker.Focus(); picker.Text="0000FF"; Dispatcher.UIThread.RunJobs();
        Assert.Equal((uint)SKColors.Blue, session.ActiveLayer!.Shape!.Fill);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); Dispatcher.UIThread.RunJobs();
        Assert.Equal((uint)SKColors.Red, session.ActiveLayer!.Shape!.Fill);
        Assert.Same(pixels, session.ActiveLayer.Pixels); Assert.Equal("Rectangle", session.History.UndoName);
        Assert.False(session.IsInteracting);
        window.Close();
    }

    [AvaloniaFact]
    public void Vector_paint_modes_preview_commit_and_cancel_independently()
    {
        var window=new MainWindow { Width=1280,Height=800 }; window.Show();
        var session=EditorSession.NewCanvas(600,400,SKColors.White); window.AddSession(session);
        var layer=session.AddShape(new ShapeStyle(ShapeKind.Ellipse,0xffa04025,0) { Stroke=0xff254086,StrokeWidth=12 },new SKRect(100,50,480,300))!;
        window.SelectTool(Tool.Shape); Dispatcher.UIThread.RunJobs();
        void Open(string name) => Click(window,window.GetVisualDescendants().OfType<ToolOptionsPanel>().Single().GetVisualDescendants()
            .OfType<ColorSwatch>().Single(b=>ToolTip.GetTip(b) as string==name+" color"));
        void Mode(Control dialog,string mode)
        {
            dialog.GetVisualDescendants().OfType<ComboBox>().Single(c=>c.Items.Contains("Linear")).SelectedItem=mode;
            Dispatcher.UIThread.RunJobs();
        }
        Open("Fill"); var fill=PropertiesTest.Color(window); Mode(fill,"Linear");
        Assert.False(session.ActiveLayer!.Shape!.FillGradient!.Radial);
        var strip = fill.GetVisualDescendants().OfType<Control>().Single(c => c.GetType().Name == "RampPreview");
        Point StripAt(double fraction) => strip.TranslatePoint(new Point(7+(strip.Bounds.Width-14)*fraction,8),window)!.Value;
        window.MouseDown(StripAt(.36),MouseButton.Left);
        window.MouseMove(StripAt(.64),RawInputModifiers.LeftMouseButton);
        window.MouseUp(StripAt(.64),MouseButton.Left); Dispatcher.UIThread.RunJobs();
        var stops=session.ActiveLayer!.Shape!.FillGradient!.Ramp.Colors;
        Assert.Equal(3,stops.Length); Assert.InRange(stops[1].Position,.63,.65);
        var alpha=fill.GetVisualDescendants().OfType<TextBox>().Single(x=>x.Name=="PaintAlpha");
        alpha.Focus(); alpha.Text="75"; window.GetVisualDescendants().OfType<Control>().Single(c=>c.Name=="ColorSquare").Focus(); Dispatcher.UIThread.RunJobs();
        Assert.InRange(session.ActiveLayer.Shape.FillGradient.Ramp.Opacities[1].Opacity,.747,.752);
        Screenshots.Save(window,"vector-paint-stops");
        PropertiesTest.Press(fill, "Apply");
        var accepted=session.ActiveLayer!.Shape;
        Open("Stroke"); var stroke=PropertiesTest.Color(window); Mode(stroke,"Radial");
        Assert.True(session.ActiveLayer!.Shape!.StrokeGradient!.Radial);
        PropertiesTest.Press(stroke, "Cancel"); Dispatcher.UIThread.RunJobs(); Assert.Equal(accepted,session.ActiveLayer!.Shape);
        session.Undo(); Assert.Null(session.ActiveLayer!.Shape!.FillGradient); window.Close();
    }

    [AvaloniaFact]
    public void Hex_rgb_cmyk_and_visibility_edit_the_same_paint_and_preserve_hidden_stroke()
    {
        var w=new MainWindow { Width=1280,Height=820 }; w.Show();
        var session=EditorSession.NewCanvas(500,400,SKColors.White); w.AddSession(session);
        var style=new ShapeStyle(ShapeKind.Rectangle,0xff204060,0) { Stroke=0xffaa3300, StrokeWidth=14, StrokeGradient=new(GradientRamp.Presets["Sunset"]) };
        session.AddShape(style,new SKRect(30,30,250,210)); w.SelectTool(Tool.Shape); Dispatcher.UIThread.RunJobs();
        TextBox Field(Window window,string name)=>window.GetVisualDescendants().OfType<TextBox>().Single(x=>x.Name==name);
        void Enter(MainWindow window,string name,string value)
        {
            var box=Field(window,name); box.Focus();box.Text=value;
            if (PropertiesTest.FindColor(window) is { } picker)
                picker.GetVisualDescendants().OfType<Control>().Single(c=>c.Name=="ColorSquare").Focus();
            else window.KeyPress(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter,null);
            Dispatcher.UIThread.RunJobs();
        }
        var eye=w.GetVisualDescendants().OfType<Button>().Single(b=>b.Name=="StrokeVisibility");
        Click(w,eye);Assert.False(session.ActiveLayer!.Shape!.StrokeEnabled);
        Assert.Equal(style.StrokeGradient,session.ActiveLayer.Shape.StrokeGradient);
        Click(w,eye);Assert.Equal(style,session.ActiveLayer.Shape);
        Assert.Contains(Field(w,"FillHex").GetVisualDescendants(),v=>v is Avalonia.Controls.Presenters.TextPresenter);
        Assert.Equal("204060",Field(w,"FillHex").Text); Enter(w,"FillHex","#f00"); Enter(w,"FillOpacity","50");
        Assert.Equal(0x80ff0000u,session.ActiveLayer.Shape.Fill);
        Click(w,w.GetVisualDescendants().OfType<SideDock>().Single().GetVisualDescendants()
            .OfType<ColorSwatch>().Single(b=>ToolTip.GetTip(b) as string=="Fill color"));
        var local = PropertiesTest.Color(w);
        var dialog=w;Assert.Equal("255",Field(dialog,"ColorR").Text);
        Assert.Equal("50",Field(dialog,"PaintAlpha").Text);
        Enter(dialog,"PaintAlpha","25");
        Assert.Equal(0x40ff0000u,session.ActiveLayer.Shape.Fill);
        Enter(dialog,"PaintAlpha","50");
        var alphaPosition=Field(dialog,"PaintAlpha").TranslatePoint(default,dialog);
        var space=dialog.GetVisualDescendants().OfType<ComboBox>().Single(c=>c.Name=="PaintChannels");
        var modelWidth=space.Bounds.Width;
        Screenshots.Save(dialog,"vector-paint-rgb");
        space.SelectedItem="CMYK"; Dispatcher.UIThread.RunJobs();
        Assert.Equal(modelWidth,space.Bounds.Width);
        Assert.Equal(alphaPosition,Field(dialog,"PaintAlpha").TranslatePoint(default,dialog));
        Assert.Equal("100",Field(dialog,"ColorM").Text);Enter(dialog,"ColorM","0");
        Assert.Equal("FFFF00",Field(dialog,"ColorHex").Text);
        Screenshots.Save(dialog,"vector-paint-cmyk");
        PropertiesTest.Press(local, "Apply");
        Assert.Equal(0x80ffff00u,session.ActiveLayer.Shape.Fill);
        Screenshots.Save(w,"vector-paint-toolbar"); w.Close();
    }

    [AvaloniaFact]
    public void Gradient_effect_uses_existing_fields_and_preview_cancels_with_the_dialog()
    {
        var window = new MainWindow { Width = 1280, Height = 800 }; window.Show();
        var session = EditorSession.NewCanvas(600, 400, SKColors.White); window.AddSession(session);
        var layer = session.AddShape(new ShapeStyle(ShapeKind.RoundedRectangle, (uint)SKColors.Red, 20), new SKRect(150, 100, 450, 300))!;
        session.AddEffect(layer, LayerEffectKind.GradientOverlay, commit: false);
        _ = EffectsDialog.Edit(window, session, layer, LayerEffectKind.GradientOverlay); Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Last(); Assert.Equal("Gradient Overlay", dialog.Title);
        Assert.Equal(3, dialog.GetVisualDescendants().OfType<SliderField>().Count());
        Assert.Single(dialog.GetVisualDescendants().OfType<AngleDial>());
        var stops = dialog.GetVisualDescendants().OfType<GradientEditor>().Single();
        var hex = stops.GetVisualDescendants().OfType<PaintValueField>().First(field => field.Name == "GradientStopHex");
        hex.Focus(); hex.Text = "862727";
        dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(0xFF862727u, layer.Effects!.GradientOverlay!.Ramp!.Colors[0].Color);
        var opacity = stops.GetVisualDescendants().OfType<NumericUpDown>()
            .First(field => Avalonia.Automation.AutomationProperties.GetName(field) == "Opacity");
        var opacityEditor = opacity.GetVisualDescendants().OfType<TextBox>().Single();
        opacityEditor.Focus();
        opacityEditor.Text = "43 %";
        hex.Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(.43, layer.Effects.GradientOverlay.Ramp.Opacities[0].Opacity, 3);
        NumericUpDown[] ColorOpacities() => stops.GetVisualDescendants().OfType<NumericUpDown>()
            .Where(field => Avalonia.Automation.AutomationProperties.GetName(field) == "Opacity at this stop").ToArray();
        Assert.Equal(43, ColorOpacities()[0].Value);
        var addColor = stops.GetVisualDescendants().OfType<Button>()
            .Single(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Add color stop");
        Click(dialog, addColor);
        Assert.Equal(3, layer.Effects.GradientOverlay.Ramp!.Colors.Length);
        var midpoint = ColorOpacities()[^1];
        midpoint.Value = 25;
        var ramp = layer.Effects.GradientOverlay.Ramp!;
        Assert.Equal(.25, ramp.OpacityAt(.5));
        Assert.Equal(.43, ramp.OpacityAt(0), 3);
        Assert.Equal(1, ramp.OpacityAt(1));
        Assert.Contains(stops.GetVisualDescendants().OfType<NumericUpDown>(), field =>
            Avalonia.Automation.AutomationProperties.GetName(field) == "Opacity" && field.Value == 25);
        Dispatcher.UIThread.RunJobs();
        var radial = dialog.GetVisualDescendants().OfType<RadioButton>().Single(c => Equals(c.Content, "Radial"));
        radial.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Click(dialog, radial);
        Assert.True(layer.Effects!.GradientOverlay!.Radial);
        var reverse = stops.GetVisualDescendants().OfType<ToggleButton>().Single(c => c.Name == "ReverseGradient");
        reverse.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        Click(dialog, reverse);
        Assert.True(layer.Effects.GradientOverlay.Reverse);
        Assert.True(reverse.IsChecked);
        Assert.Equal(ramp, layer.Effects.GradientOverlay.Ramp);
        var preview = stops.GetVisualDescendants().OfType<GradientEditor.RampPreview>().Single();
        Assert.Equal(1, preview.Position(7));
        Assert.Equal(0, preview.Position(preview.Bounds.Width - 7));
        Screenshots.Save(dialog, "gradient-overlay-dialog");
        dialog.Close(false); Dispatcher.UIThread.RunJobs(); session.Cancel();
        Assert.Null(session.ActiveLayer!.Effects); Assert.False(session.IsInteracting);
        session.AddEffect(session.ActiveLayer, LayerEffectKind.GradientOverlay);
        Assert.Contains(session.ActiveLayer.Effects!.Kinds, k => k == LayerEffectKind.GradientOverlay);
        Screenshots.Save(window, "gradient-overlay-layer-row");
        window.Close();
    }
}
