using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;
public class MoveSelectionLayoutTests
{
    private static void Pump(){Dispatcher.UIThread.RunJobs();AvaloniaHeadlessPlatform.ForceRenderTimerTick();Dispatcher.UIThread.RunJobs();}
    private static (MainWindow Window,EditorSession Session,Guid Child,Guid Group) Setup()
    {
        Settings.Persist=false;Locale.Language="en";
        var window=new MainWindow{Width=1280,Height=840};window.Show();
        var session=EditorSession.NewCanvas(800,600,SKColors.White);
        var pixels=Pixels.NewColor(300,200);pixels.Erase(SKColors.Coral);
        var child=Layer.Raster("Child",pixels,200,150);var group=Layer.Group("Group");group.Children.Add(child);
        session.Document.Layers.Add(group);window.AddSession(session);window.SelectTool(Tool.Move);
        session.View=session.View with {Snap=false};session.SelectLayer(child.Id);
        window.Canvas.AutoSelect=true;window.Canvas.Fit();Pump();
        return(window,session,child.Id,group.Id);
    }
    private static NumericUpDown X(MainWindow window)
    {
        var rotation=window.GetVisualDescendants().OfType<NumericUpDown>().Single(n=>n.Name=="TransformRotation");
        return ((StackPanel)rotation.Parent!.Parent!).Children.OfType<StackPanel>().SelectMany(row=>row.Children.OfType<NumericUpDown>()).First();
    }

    [AvaloniaFact]
    public void Move_press_selects_group_and_preserves_window_drag_delta_focus_and_undo()
    {
        var (window,s,child,group)=Setup();
        try
        {
            var events=new List<Guid?>();s.LayersChanged+=()=>events.Add(s.Document.ActiveLayerId);
            var at=window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(300,230)),window)!.Value;
            window.MouseMove(at);window.MouseDown(at,MouseButton.Left);
            Assert.Equal(group,s.ActiveLayer!.Id);Assert.NotNull(s.Transform);
            Assert.Single(events);Assert.Equal(group,events[0]);
            Assert.Same(window.Canvas,window.FocusManager?.GetFocusedElement());
            var units=window.Canvas.Zoom/window.RenderScaling;
            var destination=at+new Vector(56*units,45*units);
            window.MouseMove(destination,RawInputModifiers.LeftMouseButton);window.MouseUp(destination,MouseButton.Left);Pump();
            Assert.Null(s.Transform);
            Assert.InRange(s.Document.Find(child)!.Transform.X,255,257);
            Assert.InRange(s.Document.Find(child)!.Transform.Y,194,196);
            var moved=s.Document.Find(child)!.Transform;
            s.Undo();Pump();Assert.Equal(200,s.Document.Find(child)!.Transform.X);Assert.Equal(150,s.Document.Find(child)!.Transform.Y);
            s.Redo();Pump();Assert.Equal(moved,s.Document.Find(child)!.Transform);
        }
        finally{s.MarkEmbeddedSaved();window.Close();}
    }

    [AvaloniaFact]
    public async Task Programmatic_selection_fields_edit_focus_refresh_and_return_to_tab_stay_current()
    {
        var (window,s,child,group)=Setup();
        var path=Path.Combine(Path.GetTempPath(),"move-tab-"+Guid.NewGuid().ToString("N")+".cmps");
        s.MarkSaved(path);
        try
        {
            s.SelectLayer(group);Pump();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<NumericUpDown>(),n=>n.Name=="TransformRotation");
            s.SelectLayer(child);Pump();
            var x=X(window);Assert.Equal((decimal)s.EditingControlTransform(s.Document.Find(child)!).X,x.Value);
            x.Focus();Pump();Assert.True(x.IsKeyboardFocusWithin);
            x.Value+=11;Pump();Assert.Equal(211,s.Document.Find(child)!.Transform.X);
            s.NotifyLayersChanged();Pump();Assert.True(x.IsKeyboardFocusWithin);Assert.Equal(211,x.Value);
            s.Undo();Pump();Assert.Equal(200,X(window).Value);
            s.Redo();Pump();Assert.Equal(211,X(window).Value);
            var other=EditorSession.NewCanvas(100,80,SKColors.Blue);window.AddSession(other);Pump();
            Assert.Same(s,await window.OpenPath(path));Pump();
            Assert.Equal(child,s.ActiveLayer!.Id);Assert.Equal(211,X(window).Value);
            Assert.Equal(SKColors.Blue,other.ActiveLayer!.Pixels!.GetPixel(20,20));
        }
        finally{s.MarkEmbeddedSaved();window.Close();}
    }
}
