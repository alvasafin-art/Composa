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

    [AvaloniaFact]
    public async Task Paused_blur_stroke_matches_a_full_redraw_of_each_live_prefix_without_the_pointer_overlay()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(false, false);
        var s = StrokeScene();
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        var canvas = window.Canvas;
        s.ActiveLayer!.Effects = null;
        try
        {
            window.SelectTool(Tool.Brush);
            s.Brush = new BrushSettings { Size = 46, Hardness = .55, Opacity = .9 };
            s.Foreground = SKColors.Coral;
            s.View = s.View with { ShowGrid = false, ShowRulers = false, ShowGuides = false };
            canvas.ZoomTo(.85);
            await Ready(canvas);
            var sampled = new SKRect(107, 113, 449, 285);
            var before = CanvasRegion(window, sampled);
            foreach (var start in new[] { new SKPoint(220, 180), new SKPoint(220, 227) })
            {
                var haloPoint = new SKPoint(start.X + 31, start.Y);
                var beforeHalo = CanvasPixel(window, haloPoint);
                Assert.True(s.BeginStroke(start, out _, backgroundFrames: true));
                for (var i = 0; i <= 6; i++)
                {
                    if (i > 0) s.ContinueStroke(new SKPoint(start.X + i * 22, start.Y + 6 * MathF.Sin(i)));
                    // No further events arrive during the pause, including after the press.
                    await Ready(canvas);
                    Assert.Equal(canvas.RequestedFrameVersion, canvas.DisplayedFrameVersion);
                    var live = CanvasRegion(window, sampled);
                    if (i == 0)
                    {
                        Assert.False(before.AsSpan().SequenceEqual(live), "The first dab needs no move event to appear.");
                        Assert.NotEqual(beforeHalo, CanvasPixel(window, haloPoint));
                    }
                    s.InvalidateAll();
                    await Ready(canvas);
                    Assert.Equal(live, CanvasRegion(window, sampled));
                    Matches(canvas, s);
                }
                s.EndStroke();
                await Ready(canvas);
                before = CanvasRegion(window, sampled);
            }
        }
        finally
        {
            s.CancelStroke(); s.MarkSaved("paused-brush.cmps", s.History.CurrentId); window.Close(); Pump();
        }
    }

    [AvaloniaFact]
    public async Task The_first_dab_and_the_next_tile_can_display_while_all_backing_buffers_have_readers()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(false, false);
        var s = StrokeScene();
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        var canvas = window.Canvas;
        var readers = new List<object>();
        void ReleaseReaders()
        {
            foreach (var image in readers) image.GetType().GetMethod("Release")!.Invoke(image, null);
            readers.Clear();
        }

        try
        {
            window.SelectTool(Tool.Brush);
            s.Brush = new BrushSettings { Size = 36, Hardness = .6 };
            s.Foreground = SKColors.Coral;
            s.View = s.View with { ShowGrid = false, ShowRulers = false, ShowGuides = false };
            canvas.ZoomTo(.85);
            await Ready(canvas);
            for (var i = 0; i < 2; i++)
            {
                var field = typeof(Composa.App.Controls.CanvasView).GetField("viewportImage",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var image = field.GetValue(canvas)!;
                image.GetType().GetMethod("Retain")!.Invoke(image, null);
                readers.Add(image);
                s.SetOpacity(s.Document.Layers[1], .8 - i * .1);
                await Ready(canvas);
            }
            Assert.Equal(3, canvas.FrameBufferCount);
            var start = new SKPoint(210, 175);
            var next = new SKPoint(291, 187);
            var before = CanvasPixel(window, start);
            var beforeNext = CanvasPixel(window, next);
            var tiledFrames = canvas.StrokeTileFrames;
            Assert.True(s.BeginStroke(start, out _, backgroundFrames: true));
            await Ready(canvas);
            Assert.Equal(tiledFrames + 1, canvas.StrokeTileFrames);
            Assert.NotEqual(before, CanvasPixel(window, start));

            s.ContinueStroke(next);
            await Ready(canvas);
            Assert.Equal(tiledFrames + 2, canvas.StrokeTileFrames);
            Assert.NotEqual(beforeNext, CanvasPixel(window, next));
            Assert.Equal(3, canvas.FrameBufferCount);

            ReleaseReaders();
            s.EndStroke();
            await Ready(canvas);
            Matches(canvas, s);
        }
        finally
        {
            ReleaseReaders();
            s.CancelStroke(); s.MarkSaved("retained-viewport.cmps", s.History.CurrentId); window.Close(); Pump();
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Native_fractional_pan_presents_local_stroke_tiles_with_the_backing_sample_phase(bool blurred, bool styled)
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(false, false);
        var s = StrokeScene();
        if (!blurred) s.Document.Layers.RemoveAt(s.Document.Layers.Count - 1);
        if (!styled) s.ActiveLayer!.Effects = null;
        var window = new MainWindow { Width = 1240, Height = 820 };
        window.Show(); window.AddSession(s);
        var canvas = window.Canvas;
        try
        {
            window.SelectTool(Tool.Brush);
            s.Brush = new BrushSettings { Size = 18, Hardness = .65, Opacity = .7 };
            s.Foreground = SKColors.Red;
            s.View = s.View with { ShowGrid = false, ShowRulers = false, ShowGuides = false };
            canvas.ZoomTo(1);
            await Ready(canvas);
            // Use a real canvas pan with a half-pixel origin so the test exercises
            // presentation at the phase that previously required a new backing frame.
            var displayOrigin = canvas.ToScreen(SKPoint.Empty);
            var pan = typeof(Composa.App.Controls.CanvasView).GetMethod("PanBy",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            pan.Invoke(canvas, [new Vector(Math.Floor(displayOrigin.X) + .5 - displayOrigin.X,
                Math.Floor(displayOrigin.Y) + .5 - displayOrigin.Y)]);
            await Ready(canvas);
            Assert.Equal(.5, canvas.ToScreen(SKPoint.Empty).X - Math.Floor(canvas.ToScreen(SKPoint.Empty).X), 6);

            var copied = canvas.FrameCopiedPixels;
            var rendered = canvas.FrameRenderedPixels;
            var tiles = canvas.StrokeTileFrames;
            var point = new SKPoint(211, 170);
            Assert.True(s.BeginStroke(point, out _, backgroundFrames: true));
            await Ready(canvas);
            s.ContinueStroke(new SKPoint(238, 177));
            await Ready(canvas);
            Assert.Equal(tiles + 2, canvas.StrokeTileFrames);
            Assert.Equal(copied, canvas.FrameCopiedPixels);
            if (!blurred && !styled) Assert.InRange(canvas.FrameRenderedPixels - rendered, 1, 64 * 64);
            var region = new SKRect(97, 110, 391, 240);
            var live = CanvasRegion(window, region);
            s.InvalidateAll();
            await Ready(canvas);
            Matches(canvas, s);
            Assert.Equal(live, CanvasRegion(window, region));

            s.ContinueStroke(new SKPoint(263, 183));
            await Ready(canvas);
            var reused = canvas.ReusedStrokeFrames;
            s.EndStroke();
            await Ready(canvas);
            Assert.Equal(reused + 1, canvas.ReusedStrokeFrames);
            Matches(canvas, s);
            var committed = CanvasRegion(window, region);
            s.InvalidateAll();
            await Ready(canvas);
            Assert.Equal(committed, CanvasRegion(window, region));
        }
        finally
        {
            s.CancelStroke(); s.MarkSaved("fractional-stroke.cmps", s.History.CurrentId); window.Close(); Pump();
        }
    }

    private static byte[] CanvasRegion(MainWindow window, SKRect region)
    {
        using var frame = window.GetLastRenderedFrame() ?? throw new InvalidOperationException("No canvas presentation");
        var topLeft = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(region.Left, region.Top)), window)!.Value;
        var bottomRight = window.Canvas.TranslatePoint(window.Canvas.ToScreen(new SKPoint(region.Right, region.Bottom)), window)!.Value;
        var scaling = window.RenderScaling;
        var left = (int)(topLeft.X * scaling);
        var top = (int)(topLeft.Y * scaling);
        var width = (int)(bottomRight.X * scaling) - left;
        var height = (int)(bottomRight.Y * scaling) - top;
        using var pixels = Pixels.NewColor(width, height);
        frame.CopyPixels(new PixelRect(left, top, width, height), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
        return pixels.Bytes;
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
