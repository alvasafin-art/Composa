using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    private static void SaveWarpTestSessions(MainWindow window)
    {
        foreach (var s in window.Sessions) s.MarkSaved("warp-scheduler-test.cmps", s.History.CurrentId);
    }
    [AvaloniaFact]
    public async Task Actual_warp_drag_shows_coherent_prefixes_without_starvation_and_finishes_exactly_in_both_depths()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        try
        {
            foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
            {
                var s = Scene(SKColors.Coral); s.Document.Depth = depth; s.Document.Profile = RgbProfile.DisplayP3;
                var layer = s.Document.Layers[1];
                layer.Pixels = Pixels.NewWorkingColor(220, 180, depth, s.Document.Profile); layer.Pixels.Erase(new SKColor(20, 90, 210, 180));
                layer.Mask = Pixels.NewMask(210, 171, 197); layer.MaskLinked = false; layer.MaskFollowsWarp = false;
                layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 5, Distance = 3 } };
                s.Document.SetActive(layer.Id); window.AddSession(s); await Ready(window.Canvas);
                window.Canvas.ZoomTo(.7); await Ready(window.Canvas);
                window.Canvas.StartWarp(); window.Canvas.ChangeWarpGrid(4, 4);
                var edit = s.WarpEdit!; edit.MovePoint(7, new(100, 35)); await Ready(window.Canvas);
                var node = edit.Layer.WarpNodePosition(edit.Mesh.Points[12]);
                Point At(SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
                window.MouseDown(At(node), MouseButton.Left); await Ready(window.Canvas);
                var versions = new HashSet<long>(); var last = window.Canvas.DisplayedFrameVersion; var jobs = 0;
                window.Canvas.FramePresentedForDiagnostics = (version, image, size) =>
                { Assert.True(version >= last); last = version; versions.Add(version); Assert.True(size.Width > 0); Assert.NotEqual(IntPtr.Zero, image.GetPixels()); };
                window.Canvas.BeforeFrameRender = () => { Assert.False(Dispatcher.UIThread.CheckAccess()); Interlocked.Increment(ref jobs); Thread.Sleep(12); };
                for (var i = 1; i <= 48; i++)
                { window.MouseMove(At(node + new SKPoint(i, (float)Math.Sin(i / 8d) * 12)), RawInputModifiers.LeftMouseButton); Pump(); await Task.Delay(3); }
                Assert.True(versions.Count > 2, "Warp frames starved during continuous node input"); Assert.True(jobs > 2);
                window.MouseUp(At(node + new SKPoint(48, (float)Math.Sin(6) * 12)), MouseButton.Left);
                window.Canvas.FinishWarp(keep: true); window.Canvas.BeforeFrameRender = null; await Ready(window.Canvas);
                Assert.Equal(window.Canvas.RequestedFrameVersion, window.Canvas.DisplayedFrameVersion); Matches(window.Canvas, s);
                window.Canvas.FramePresentedForDiagnostics = null;
                s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s);
                s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
            }
        }
        finally { window.Canvas.FramePresentedForDiagnostics = null; window.Canvas.BeforeFrameRender = null; window.Canvas.FinishWarp(false); SaveWarpTestSessions(window); window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Warp_completion_cancel_tabs_zoom_and_close_reject_in_flight_generations()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        using var gate = new ManualResetEventSlim();
        try
        {
            foreach (var keep in new[] { false, true })
            {
                gate.Reset(); var s = Scene(SKColors.Coral); s.Document.SetActive(s.Document.Layers[1].Id); window.AddSession(s); await Ready(window.Canvas);
                window.Canvas.StartWarp(); await Ready(window.Canvas);
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Canvas.BeforeFrameRender = () => { Assert.False(Dispatcher.UIThread.CheckAccess()); started.TrySetResult(); gate.Wait(); };
                var edit = s.WarpEdit!; edit.MovePoint(4, new(75, 39)); Pump();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                window.Canvas.FinishWarp(keep); Assert.Null(s.WarpEdit);
                var other = Scene(SKColors.LimeGreen); window.AddSession(other); window.Canvas.ZoomTo(.63); Pump();
                gate.Set(); window.Canvas.BeforeFrameRender = null; await Ready(window.Canvas); Matches(window.Canvas, other);
                window.AddSession(s); await Ready(window.Canvas); Matches(window.Canvas, s);
                if (keep) { s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s); s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s); }
            }
            // Pending canvas work and pending thumbnails must not publish into a closed view.
            window.Canvas.StartWarp(); await Ready(window.Canvas); gate.Reset();
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Canvas.BeforeFrameRender = () => { closing.TrySetResult(); gate.Wait(); };
            window.Canvas.Session!.WarpEdit!.MovePoint(4, new(70, 31)); Pump(); await closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Canvas.FinishWarp(true); SaveWarpTestSessions(window);
            window.Close(); gate.Set(); window.Canvas.BeforeFrameRender = null;
            await Task.Delay(30); Pump(); Assert.False(window.IsVisible);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Canvas.FinishWarp(false); SaveWarpTestSessions(window); window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Warp_thumbnails_are_deferred_and_stale_session_or_profile_results_are_rejected()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        try
        {
            var s = Scene(SKColors.Coral); s.Document.SetActive(s.Document.Layers[1].Id); window.AddSession(s); await Ready(window.Canvas);
            window.Canvas.StartWarp(); var edit = s.WarpEdit!; edit.MovePoint(4, new(71, 29));
            window.Canvas.FinishWarp(true);
            var panels = window.GetVisualDescendants().OfType<LayersPanel>().ToArray(); Assert.NotEmpty(panels);
            foreach (var p in panels) p.DisplayProfile = RgbProfile.DisplayP3;
            var other = Scene(SKColors.LimeGreen); window.AddSession(other);
            await Ready(window.Canvas); Matches(window.Canvas, other);
            window.AddSession(s); await Ready(window.Canvas);
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (panels.Any(p => p.WarpThumbnailsPending) && timeout.Elapsed.TotalSeconds < 10) { Pump(); await Task.Delay(1); }
            Assert.All(panels, p => Assert.False(p.WarpThumbnailsPending)); Matches(window.Canvas, s);
        }
        finally { window.Canvas.FinishWarp(false); SaveWarpTestSessions(window); window.Close(); Pump(); }
    }
}
