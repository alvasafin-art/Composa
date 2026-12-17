using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Tests;

public class ClosedStyleTemplateTests
{
    private sealed record Probe(object Template, WeakReference<EditorSession> Session,
        WeakReference<Layer> Layer, WeakReference<SKBitmap> Pixels);
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Probe OpenClose(MainWindow window)
    {
        var session = EditorSession.NewCanvas(96, 64, SKColors.Coral);
        window.AddSession(session); window.SelectTool(Tool.Move); Pump();
        var layer = session.ActiveLayer!;
        var picker = window.GetVisualDescendants().OfType<Button>()
            .Single(p => p.Name == "SharedAppearanceStylePicker");
        picker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        var template = window.GetVisualDescendants().OfType<ListBox>().Single(p => p.Name == "DocumentStyles").ItemTemplate!;
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
        Pump();
        window.SelectTool(Tool.Brush);
        Assert.True(session.BeginStroke(new SKPoint(20, 20), out _));
        session.ContinueStroke(new SKPoint(35, 27)); session.EndStroke(); session.Undo(); session.Redo(); Pump();
        var probe = new Probe(template, new(session), new(layer), new(session.ActiveLayer!.Pixels!));
        session.MarkSaved("closed-memory-test.cmps", session.History.CurrentId);
        var close = (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [session])!;
        Assert.True(close.IsCompletedSuccessfully); Assert.True(close.Result); Pump();
        return probe;
    }

    [AvaloniaFact]
    public async Task Detached_style_template_does_not_own_a_closed_layer_or_its_pixels_after_reopening()
    {
        Settings.Persist = false; Locale.Language = "en";
        var window = new MainWindow { Width = 1280, Height = 840 }; window.Show();
        try
        {
            for (var cycle = 0; cycle < 3; cycle++)
            {
                // Deliberately retain exactly the template that Avalonia's composition tree
                // can keep after detaching the picker. The test itself keeps only weak models.
                var probe = OpenClose(window);
                Assert.Empty(window.Sessions); Assert.Null(window.Canvas.Session);
                await Task.Delay(500); Pump();
                for (var pass = 0; pass < 3; pass++)
                { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Pump(); await Task.Delay(30); Pump(); }
                Assert.False(probe.Session.TryGetTarget(out _));
                Assert.False(probe.Layer.TryGetTarget(out _));
                Assert.False(probe.Pixels.TryGetTarget(out _));
                GC.KeepAlive(probe.Template);
            }
        }
        finally { window.Close(); Pump(); }
    }
}
