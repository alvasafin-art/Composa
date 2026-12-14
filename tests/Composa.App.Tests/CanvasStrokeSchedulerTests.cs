using System.Diagnostics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    private static EditorSession StrokeScene(bool selected = false)
    {
        var s = EditorSession.NewCanvas(700, 420, SKColors.White);
        for (var i = 0; i < 8; i++)
        {
            var pixels = Pixels.NewColor(700, 420);
            using (var canvas = new SKCanvas(pixels))
            using (var paint = new SKPaint { Color = new SKColor(110, 130, (byte)(150 + i * 10), 90) })
                canvas.DrawRect(21 + i * 29, 18 + i * 17, 400, 254, paint);
            s.Document.Layers.Add(Layer.Raster("Backdrop", pixels));
        }
        var layer = Layer.Raster("Paint", Pixels.NewColor(700, 420));
        layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 5, Distance = 7, Opacity = .8 } };
        s.Document.Layers.Add(layer);
        s.Document.Layers.Add(Layer.ForAdjustment(new GaussianBlurAdjustment { Radius = 12 }));
        s.Document.SetActive(layer.Id);
        if (selected) s.SelectRect(new SKRect(105, 110, 375, 290));
        return s;
    }

    [AvaloniaFact]
    public async Task Stroke_tiles_present_the_first_dab_and_coalesce_queued_input_with_layers_and_blur()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(filters: false, editor: false);
        var s = StrokeScene();
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        try
        {
            window.SelectTool(Tool.Brush);
            s.Foreground = new SKColor(210, 48, 30);
            s.Brush = new BrushSettings { Size = 38, Hardness = .6, Spacing = .10, Smoothing = 19 };
            s.View = s.View with { ShowRulers = false, ShowGuides = false, ShowGrid = false };
            window.Canvas.ZoomTo(.85);
            await Ready(window.Canvas);
            var c = window.Canvas;
            var start = new SKPoint(155, 180);
            var firstPixel = CanvasPixel(window, start);
            Point At(SKPoint p) => c.TranslatePoint(c.ToScreen(p), window)!.Value;
            var platform = window.PlatformImpl!;
            var raw = platform.GetType().GetInterface("Avalonia.Headless.IHeadlessWindow")!;
            var move = raw.GetMethod("MouseMove")!.CreateDelegate<Action<Point, RawInputModifiers>>(platform);
            var first = Stopwatch.GetTimestamp();
            window.MouseDown(At(start), MouseButton.Left);
            await Ready(c);
            Assert.True(s.IsStroking);
            Assert.NotEqual(firstPixel, CanvasPixel(window, start));
            Assert.True(c.StrokeTileFrames > 0);
            var firstMs = Stopwatch.GetElapsedTime(first).TotalMilliseconds;

            c.BeforeFrameRender = () =>
            {
                Assert.False(Dispatcher.UIThread.CheckAccess());
                if (Interlocked.Increment(ref runs) != 1) return;
                entered.TrySetResult();
                if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Stroke renderer gate was not released");
            };
            SKPoint Sample(int i) => new(155 + i * 1.3f, 180 + 22 * MathF.Sin(i * .035f));
            window.MouseMove(At(Sample(22)), RawInputModifiers.LeftMouseButton);
            Pump();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var burst = Stopwatch.GetTimestamp();
            var samplesDelivered = 0;
            await Task.Run(() =>
            {
                // Queue the samples from another thread, independently of rendering.
                for (var i = 23; i <= 155; i++)
                {
                    var p = Sample(i);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!window.IsVisible) return;
                        move(At(p), RawInputModifiers.LeftMouseButton);
                        samplesDelivered++;
                    }, DispatcherPriority.Input);
                }
                Dispatcher.UIThread.Post(() => delivered.SetResult(), DispatcherPriority.Input);
            });
            Pump();
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref runs));
            Assert.Equal(133, samplesDelivered);
            Assert.True(c.FramePending);
            Assert.True(s.LastStrokeEnd!.Value.X > 300);
            var burstMs = Stopwatch.GetElapsedTime(burst).TotalMilliseconds;

            var released = Stopwatch.GetTimestamp();
            gate.Set();
            await Ready(c);
            Assert.InRange(runs, 2, 3);
            Assert.Equal(c.RequestedFrameVersion, c.DisplayedFrameVersion);
            var catchupMs = Stopwatch.GetElapsedTime(released).TotalMilliseconds;
            var probes = Enumerable.Range(10, 24).Select(i => Sample(i * 4)).ToArray();
            var tiled = probes.Select(p => CanvasPixel(window, p)).ToArray();
            s.InvalidateAll();
            await Ready(c);
            Assert.Equal(tiled, probes.Select(p => CanvasPixel(window, p)).ToArray());

            // Release is a separate position and must flush the smoothed endpoint.
            var last = Sample(175);
            window.MouseUp(At(last), MouseButton.Left);
            await Ready(c);
            Assert.False(s.IsStroking);
            Assert.InRange((s.LastStrokeEnd!.Value - last).Length, 0, 1.5f);
            Assert.True(s.ActiveLayer!.Pixels!.GetPixel((int)last.X, (int)last.Y).Alpha > 0);
            Assert.Equal(1, s.History.Count);
            Matches(c, s);
            s.Undo();
            await Ready(c);
            Assert.Equal(firstPixel, CanvasPixel(window, start));
            Matches(c, s);
            s.Redo();
            await Ready(c);
            Matches(c, s);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"First displayed dab {firstMs:F2} ms, queued input burst {burstMs:F2} ms, display catch-up {catchupMs:F2} ms.");
        }
        finally
        {
            gate.Set(); window.Canvas.BeforeFrameRender = null;
            s.CancelStroke(); s.MarkSaved("stroke-scheduler.cmps", s.History.CurrentId); window.Close(); Pump();
        }
    }

    [AvaloniaFact]
    public async Task Selection_mask_stroke_cancellation_and_tab_close_retire_pending_worker_frames()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(filters: false, editor: false);
        var s = StrokeScene(selected: true);
        s.ActiveLayer!.Mask = Pixels.NewMask(700, 420, 255);
        s.EditingMask = true;
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        using var gate = new ManualResetEventSlim();
        try
        {
            window.SelectTool(Tool.Brush);
            s.Brush = new BrushSettings { Size = 38 };
            window.Canvas.ZoomTo(.8);
            await Ready(window.Canvas);
            var c = window.Canvas;
            var point = new SKPoint(210, 210);
            var history = s.History.CurrentId;
            var original = s.ActiveLayer!.Mask;
            Task Block()
            {
                gate.Reset();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                c.BeforeFrameRender = () =>
                {
                    entered.TrySetResult();
                    if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Mask renderer gate was not released");
                };
                return entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var blocked = Block();
            Assert.True(s.BeginStroke(point, out _));
            Pump(); await blocked;
            s.ContinueStrokeSamples([(new(300, 225), .7f), (new(350, 260), .9f), (new(410, 270), 1)]);
            Assert.True(s.ActiveLayer!.Mask!.GetPixel(220, 210).Alpha < 255);
            Assert.Equal(255, s.ActiveLayer.Mask.GetPixel(420, 270).Alpha);
            s.CancelStroke();
            Assert.Same(original, s.ActiveLayer!.Mask);
            Assert.Equal(history, s.History.CurrentId);
            c.BeforeFrameRender = null;
            gate.Set();
            await Ready(c);
            Matches(c, s);

            blocked = Block();
            var at = c.TranslatePoint(c.ToScreen(point), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            Pump(); await blocked;
            Assert.True(s.IsStroking);
            s.MarkSaved("stroke-scheduler.cmps", s.History.CurrentId);
            window.Close();
            Pump();
            Assert.False(s.IsStroking);
            Assert.False(c.FramePending);
            c.BeforeFrameRender = null;
            gate.Set();
            await Ready(c);
            Assert.False(c.FrameWorkPending);
        }
        finally
        {
            gate.Set(); window.Canvas.BeforeFrameRender = null;
            s.CancelStroke(); s.MarkSaved("stroke-scheduler.cmps", s.History.CurrentId); window.Close(); Pump();
        }
    }

    [AvaloniaFact]
    public async Task Layer_property_preview_can_keep_editing_while_effects_and_blur_are_compositing()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(filters: false, editor: false);
        var s = StrokeScene();
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas);
            var layer = s.Document.Layers[2];
            window.Canvas.BeforeFrameRender = () =>
            {
                Assert.False(Dispatcher.UIThread.CheckAccess());
                entered.TrySetResult();
                if (!gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Property preview gate was not released");
            };
            s.BeginCanvasPropertyEdit("Opacity");
            s.SetOpacity(layer, .21);
            Pump(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 22; i <= 65; i++) s.SetOpacity(layer, i / 100d);
            Assert.True(s.IsInteracting);
            window.Canvas.BeforeFrameRender = null;
            gate.Set();
            await Ready(window.Canvas);
            Matches(window.Canvas, s);
            s.Cancel();
            await Ready(window.Canvas);
            Assert.Equal(1, s.Document.Find(layer.Id)!.Opacity);
            Matches(window.Canvas, s);
        }
        finally
        {
            gate.Set(); window.Canvas.BeforeFrameRender = null;
            s.Cancel(); window.Close(); Pump();
        }
    }

    private static SKColor CanvasPixel(MainWindow window, SKPoint point)
    {
        using var frame = window.GetLastRenderedFrame() ?? throw new InvalidOperationException("No canvas presentation");
        var position = window.Canvas.TranslatePoint(window.Canvas.ToScreen(point), window)!.Value;
        using var pixel = Pixels.NewColor(1, 1);
        frame.CopyPixels(new PixelRect((int)(position.X * window.RenderScaling), (int)(position.Y * window.RenderScaling), 1, 1),
            pixel.GetPixels(), pixel.ByteCount, pixel.RowBytes);
        return pixel.GetPixel(0, 0);
    }
}
