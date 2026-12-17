using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class ClosedWarpMemoryTests
{
    private sealed record Probe(WeakReference<EditorSession> Session, WeakReference<Layer> Layer, WeakReference<SKBitmap> Source);
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Probe OpenClose(MainWindow window)
    {
        var s = EditorSession.NewCanvas(384, 256, SKColors.Coral); window.AddSession(s); Pump();
        var edit = s.BeginWarp(4, 4); edit.MovePoint(12, new(250, 170)); s.CommitWarp(); Pump();
        var probe = new Probe(new(s), new(s.ActiveLayer!), new(s.ActiveLayer!.Pixels!));
        s.MarkSaved("closed-warp-test.cmps", s.History.CurrentId);
        var close = (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [s])!;
        Assert.True(close.IsCompletedSuccessfully); Assert.True(close.Result); Pump();
        return probe;
    }

    [AvaloniaFact]
    public async Task Closed_warp_canvas_and_thumbnail_jobs_release_models_and_sources_across_reopening()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        try
        {
            for (var cycle = 0; cycle < 3; cycle++)
            {
                var probe = OpenClose(window); Assert.Empty(window.Sessions); Assert.Null(window.Canvas.Session);
                await Task.Delay(500); Pump();
                for (var pass = 0; pass < 3; pass++)
                { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Pump(); await Task.Delay(30); Pump(); }
                Assert.False(probe.Session.TryGetTarget(out _), "Closed editor retained");
                Assert.False(probe.Layer.TryGetTarget(out _), "Closed layer retained");
                Assert.False(probe.Source.TryGetTarget(out _), "Closed source bitmap retained");
            }
        }
        finally { window.Close(); Pump(); }
    }
}
