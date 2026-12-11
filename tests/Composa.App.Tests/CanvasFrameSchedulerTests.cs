using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    private static readonly FieldInfo Cache = typeof(CanvasView).GetField("viewCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static async Task Ready(CanvasView canvas)
    {
        var timeout = Stopwatch.StartNew();
        do { Pump(); Assert.Null(canvas.FrameError); if (!canvas.FramePending && !canvas.FrameWorkPending) return; await Task.Delay(1); } while (timeout.Elapsed < TimeSpan.FromSeconds(15));
        throw new TimeoutException("Canvas did not present the current pixels");
    }
    private static EditorSession Scene(SKColor color)
    {
        var s = EditorSession.NewCanvas(384, 256, color);
        var top = Pixels.NewColor(220, 180); top.Erase(new SKColor(20, 90, 210, 180));
        s.Document.Layers.Add(Layer.Raster("Top", top, 15, 19));
        return s;
    }
    private static void Matches(CanvasView canvas, EditorSession s)
    {
        var actual = (SKBitmap)Cache.GetValue(canvas)!;
        var key = ((float Scale, SKPoint Origin, int Width, int Height))typeof(CanvasView).GetField("viewKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas)!;
        var offset = (Avalonia.Point?)typeof(CanvasView).GetField("reducedCacheOffset", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas);
        var view = new RenderView(key.Scale, key.Origin) { OutputOffset = offset is { } p ? new SKPoint((float)-p.X, (float)-p.Y) : null };
        using var expected = Pixels.NewWorkingColor(actual.Width, actual.Height, ColorDepth.Eight, canvas.DisplayProfile);
        s.RenderViewportFrame(expected, new SKRectI(0, 0, key.Width, key.Height), view);
        for (var y = 0; y < key.Height; y++)
            Assert.True(expected.GetPixelSpan().Slice(y * expected.RowBytes, key.Width * 4).SequenceEqual(actual.GetPixelSpan().Slice(y * actual.RowBytes, key.Width * 4)), $"Different row {y}");
    }

    [AvaloniaFact]
    public async Task Cpu_composition_runs_off_UI_coalesces_and_presents_the_last_edit_without_losing_damage()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        try
        {
            await Ready(window.Canvas);
            window.Canvas.BeforeFrameRender = () => { Assert.False(Dispatcher.UIThread.CheckAccess()); if (Interlocked.Increment(ref runs) == 1) { started.SetResult(); gate.Wait(); } };
            for (var i = 0; i < 24; i++)
            { s.Apply("Opacity", () => s.Document.Layers[1].Opacity = .4 + i / 100d); s.InvalidateAll(); Pump(); }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(window.Canvas.FramePending); Assert.Equal(1, runs);
            gate.Set(); await Ready(window.Canvas);
            Assert.InRange(runs, 2, 3); Matches(window.Canvas, s);
            s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s);
            s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Undo_zoom_tab_switch_and_close_reject_incompatible_work_and_errors_do_not_retry_forever()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var first = Scene(SKColors.Coral); window.AddSession(first);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas);
            window.Canvas.BeforeFrameRender = () => { started.TrySetResult(); gate.Wait(); };
            first.Apply("Opacity", () => first.Document.Layers[1].Opacity = .2); first.InvalidateAll(); Pump();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Undo(); window.Canvas.ZoomTo(.7); Pump();
            var second = Scene(SKColors.LimeGreen); window.AddSession(second); Pump();
            window.Canvas.BeforeFrameRender = null; gate.Set(); await Ready(window.Canvas);
            Assert.Same(second, window.Canvas.Session); Matches(window.Canvas, second);
            window.AddSession(first); await Ready(window.Canvas); Matches(window.Canvas, first);
            window.Canvas.BeforeFrameRender = () => throw new InvalidOperationException("frame test failure");
            first.InvalidateAll();
            var timeout = Stopwatch.StartNew();
            while (window.Canvas.FrameError == null && timeout.Elapsed.TotalSeconds < 5) { Pump(); await Task.Delay(1); }
            Assert.NotNull(window.Canvas.FrameError);
            window.Canvas.BeforeFrameRender = null; first.InvalidateAll(); await Ready(window.Canvas); Matches(window.Canvas, first);
            window.Close(); Pump(); await Task.Delay(50); Pump();
            Assert.False(window.IsVisible);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }
    [AvaloniaFact]
    public async Task Continuous_input_presents_monotonic_prefixes_and_then_the_exact_latest_frame()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        try
        {
            await Ready(window.Canvas);
            window.Canvas.BeforeFrameRender = () => Thread.Sleep(12);
            var shown = new HashSet<long>(); var last = window.Canvas.DisplayedFrameVersion;
            for (var i = 0; i < 90; i++)
            {
                s.Apply("Continuous opacity", () => s.Document.Layers[1].Opacity = .3 + i / 150d); s.InvalidateAll(); Pump();
                var presented = window.Canvas.DisplayedFrameVersion;
                Assert.True(presented >= last); last = presented; shown.Add(presented);
                await Task.Delay(3);
            }
            Assert.True(shown.Count > 3, "The worker starved while input was continuous");
            window.Canvas.BeforeFrameRender = null; await Ready(window.Canvas);
            Assert.Equal(window.Canvas.RequestedFrameVersion, window.Canvas.DisplayedFrameVersion); Matches(window.Canvas, s);
        }
        finally { window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }
    [AvaloniaFact]
    public async Task Damage_accumulated_during_a_grid_change_is_not_acknowledged_by_an_older_prefix()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas);
            window.Canvas.ZoomTo(.5); await Ready(window.Canvas);
            var original = s.Document.Layers[1].Pixels!; var before = original.Bytes;
            var runs = 0;
            window.Canvas.BeforeFrameRender = () => { if (Interlocked.Increment(ref runs) == 1) { started.SetResult(); gate.Wait(); } };
            window.Canvas.ZoomTo(4); Pump(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 3; i++)
            {
                var x = 175 + i * 5; var y = 90 + i * 8;
                s.Apply("Local patch", () =>
                {
                    var layer = s.Document.Layers[1]; var copy = Pixels.Clone(layer.Pixels!);
                    copy.SetPixel(x, y, SKColors.Yellow); Pixels.Invalidate(copy); layer.Pixels = copy;
                });
                s.Invalidate(new SKRectI(x + 15, y + 19, x + 17, y + 21)); Pump();
            }
            gate.Set(); await Ready(window.Canvas); Matches(window.Canvas, s);
            Assert.Equal(before, original.Bytes);
            s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s);
            s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Offscreen_damage_is_acknowledged_without_composing_and_is_visible_when_panned_into_view()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        try
        {
            await Ready(window.Canvas); window.Canvas.ZoomTo(.5); await Ready(window.Canvas);
            window.Canvas.ZoomTo(4); await Ready(window.Canvas);
            var runs = 0; window.Canvas.BeforeFrameRender = () => Interlocked.Increment(ref runs);
            s.Apply("Offscreen pixel", () =>
            {
                var background = s.Document.Layers[0]; var copy = Pixels.Clone(background.Pixels!);
                copy.SetPixel(5, 5, SKColors.Blue); Pixels.Invalidate(copy); background.Pixels = copy;
            });
            s.Invalidate(new SKRectI(4, 4, 7, 7)); await Ready(window.Canvas); Matches(window.Canvas, s);
            Assert.Equal(0, runs);
            window.Canvas.CenterOn(new SKPoint(15, 15)); await Ready(window.Canvas); Matches(window.Canvas, s);
            Assert.True(runs > 0);
        }
        finally { window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Closing_while_work_is_in_flight_never_publishes_pixels_or_reports_an_obsolete_error()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas);
            window.Canvas.BeforeFrameRender = () => { started.SetResult(); gate.Wait(); throw new InvalidOperationException("obsolete after close"); };
            s.InvalidateAll(); Pump(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close(); Pump(); Assert.False(window.Canvas.FramePending);
            gate.Set();
            var work = typeof(CanvasView).GetField("frameWork", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var timeout = Stopwatch.StartNew();
            while (work.GetValue(window.Canvas) != null && timeout.Elapsed.TotalSeconds < 5) { Pump(); await Task.Delay(1); }
            Assert.Null(work.GetValue(window.Canvas)); Assert.Null(Cache.GetValue(window.Canvas)); Assert.Null(window.Canvas.FrameError);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }
    [AvaloniaFact]
    public async Task A_live_brush_cancels_the_old_snapshot_without_losing_dabs_or_mutating_history()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas);
            var original = s.ActiveLayer!.Pixels!; var before = original.Bytes;
            var runs = 0;
            window.Canvas.BeforeFrameRender = () => { if (Interlocked.Increment(ref runs) == 1) { started.SetResult(); gate.Wait(); } };
            s.Apply("Opacity", () => s.Document.Layers[1].Opacity = .83); s.InvalidateAll(); Pump();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.SelectTool(Tool.Brush); s.Brush = new() { Size = 24, Opacity = .6 };
            Assert.True(s.BeginStroke(new SKPoint(110, 100), out _));
            for (var i = 0; i < 20; i++) { s.ContinueStroke(new SKPoint(110 + i * 3, 100 + i)); Pump(); }
            s.EndStroke(); gate.Set(); await Ready(window.Canvas);
            Assert.Equal(before, original.Bytes); Assert.NotSame(original, s.ActiveLayer!.Pixels); Matches(window.Canvas, s);
            s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s);
            s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }
    [AvaloniaFact]
    public async Task Local_updates_reuse_only_released_buffers_and_wait_when_all_three_have_readers()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); window.AddSession(s);
        var held = new List<(object Image, SKBitmap Pixels, byte[] Bytes)>();
        void Hold()
        {
            var image = typeof(CanvasView).GetField("viewportImage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Canvas)!;
            image.GetType().GetMethod("Retain")!.Invoke(image, null);
            var pixels = (SKBitmap)Cache.GetValue(window.Canvas)!; held.Add((image, pixels, pixels.Bytes));
        }
        void ReleaseFirst()
        { var h = held[0]; held.RemoveAt(0); h.Image.GetType().GetMethod("Release")!.Invoke(h.Image, null); }
        void Edit(int i)
        {
            var layer = s.Document.Layers[1]; var p = Pixels.NewColor(12, 10); p.Erase(new SKColor((byte)(70 + i), 120, 180, 190));
            var old = s.AffectedArea(layer); s.Apply("Local", () => { layer.Pixels = p; layer.Transform = new() { Width = 12, Height = 10, X = 50, Y = 60 }; });
            s.Invalidate(Composa.Model.Geometry.Union(old, s.AffectedArea(layer)));
        }
        try
        {
            await Ready(window.Canvas);
            for (var i = 0; i < 2; i++) { Hold(); Edit(i); await Ready(window.Canvas); }
            Assert.Equal(3, window.Canvas.FrameBufferCount);
            Edit(3); Pump(); await Task.Delay(20); Pump(); Assert.True(window.Canvas.FramePending);
            Assert.All(held, h => Assert.Equal(h.Bytes, h.Pixels.Bytes));
            ReleaseFirst(); await Ready(window.Canvas); Matches(window.Canvas, s);
            ReleaseFirst();
            // The first two repairs warm both free buffers. Repeated damage then
            // overwrites the only stale pixels and requires no baseline copies.
            for (var i = 4; i < 8; i++) { Edit(i); await Ready(window.Canvas); }
            var copied = window.Canvas.FrameCopiedPixels;
            for (var i = 8; i < 24; i++) { Edit(i); await Ready(window.Canvas); Matches(window.Canvas, s); }
            Assert.Equal(copied, window.Canvas.FrameCopiedPixels);
            Assert.InRange(window.Canvas.FrameBufferCount, 2, 3);
            s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s); s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { while (held.Count != 0) ReleaseFirst(); window.Close(); Pump(); }
    }

    [AvaloniaTheory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Native_pan_reuses_overlap_and_transforms_publish_off_UI_through_cancel_and_history(ColorDepth depth)
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var doc = new Document(1700, 1300) { Depth = depth, Profile = Composa.ColorManagement.RgbProfile.DisplayP3 };
        var bottom = Pixels.NewWorkingColor(1700, 1300, depth, doc.Profile); bottom.Erase(SKColors.Coral);
        var top = Pixels.NewWorkingColor(700, 600, depth, doc.Profile); top.Erase(new SKColor(21, 79, 198, 160));
        doc.Layers.Add(Layer.Raster("Base", bottom)); var layer = Layer.Raster("Moving", top, 440, 320); doc.Layers.Add(layer); doc.SetActive(layer.Id);
        var s = new EditorSession(doc); window.AddSession(s);
        try
        {
            await Ready(window.Canvas); window.Canvas.ZoomTo(1); await Ready(window.Canvas);
            window.Canvas.CenterOn(new(800, 600)); await Ready(window.Canvas); Matches(window.Canvas, s);
            var rendered = window.Canvas.FrameRenderedPixels;
            window.Canvas.CenterOn(new(910, 675)); await Ready(window.Canvas); Matches(window.Canvas, s);
            var key = ((float, SKPoint, int, int))typeof(CanvasView).GetField("viewKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Canvas)!;
            Assert.InRange(window.Canvas.FrameRenderedPixels - rendered, 1, (long)key.Item3 * key.Item4 - 1);
            var runs = 0; window.Canvas.BeforeFrameRender = () => { Assert.False(Dispatcher.UIThread.CheckAccess()); Interlocked.Increment(ref runs); };
            var edit = s.BeginTransform(); Assert.NotNull(edit); Assert.True(s.CanCaptureCanvasFrame);
            for (var i = 0; i < 24; i++) { edit.MoveBy(i * 3, i % 7 * 4); Pump(); await Task.Delay(1); }
            await Ready(window.Canvas); Matches(window.Canvas, s); Assert.True(runs > 0);
            s.CancelTransform(); await Ready(window.Canvas); Matches(window.Canvas, s);
            edit = s.BeginTransform(); Assert.NotNull(edit); edit.MoveBy(37, -21); s.CommitTransform(); await Ready(window.Canvas); Matches(window.Canvas, s);
            s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s); s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Coalesced_sparse_damage_and_journal_overflow_keep_all_changes_at_fractional_zoom()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral);
        var small = Pixels.NewColor(17, 19); small.Erase(SKColors.Gold);
        var first = Layer.Raster("Left", small, 11, 13); var second = Layer.Raster("Right", small, 340, 218);
        s.Document.Layers.AddRange([first, second]); window.AddSession(s);
        using var gate = new ManualResetEventSlim(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Ready(window.Canvas); window.Canvas.ZoomTo(.65); await Ready(window.Canvas);
            var runs = 0;
            window.Canvas.BeforeFrameRender = () => { if (Interlocked.Increment(ref runs) == 1) { started.SetResult(); gate.Wait(); } };
            void Change(Layer layer, int i)
            {
                var p = Pixels.NewColor(17, 19); p.Erase(new SKColor((byte)(80 + i), 137, 201, 151));
                s.Apply("Dab", () => layer.Pixels = p); s.Invalidate(s.AffectedArea(layer));
            }
            Change(first, 0); Pump(); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 1; i <= 90; i++) { Change(i % 2 == 0 ? first : second, i); Pump(); }
            Assert.Equal(1, runs); gate.Set(); await Ready(window.Canvas); Matches(window.Canvas, s);
            Assert.InRange(runs, 2, 3);
            for (var i = 0; i < 6; i++) { s.Undo(); await Ready(window.Canvas); Matches(window.Canvas, s); }
            for (var i = 0; i < 6; i++) { s.Redo(); await Ready(window.Canvas); Matches(window.Canvas, s); }
        }
        finally { gate.Set(); window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Tiny_warm_moves_present_in_one_tick_without_cloning_the_front_and_cold_styles_stay_on_worker()
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = Scene(SKColors.Coral); var p = Pixels.NewColor(17, 19); p.Erase(SKColors.Gold);
        var layer = Layer.Raster("Small", p, 41, 39); s.Document.Layers.Add(layer); s.Document.SetActive(layer.Id); window.AddSession(s);
        try
        {
            await Ready(window.Canvas); window.Canvas.ZoomTo(1); await Ready(window.Canvas);
            var edit = s.BeginTransform(); Assert.NotNull(edit);
            var cached = window.Canvas.CachedLocalFrames;
            for (var i = 0; i < 24; i++)
            {
                edit.MoveBy(i % 7 * 2, i % 5); Pump();
                Assert.False(window.Canvas.FramePending); Assert.Equal(window.Canvas.RequestedFrameVersion, window.Canvas.DisplayedFrameVersion);
                Matches(window.Canvas, s);
            }
            Assert.True(window.Canvas.CachedLocalFrames >= cached + 23);
            var copies = window.Canvas.FrameCopiedPixels;
            for (var i = 0; i < 8; i++) { edit.MoveBy(i % 7 * 2, i % 5); Pump(); }
            Assert.InRange(window.Canvas.FrameCopiedPixels - copies, 0, 8 * 32 * 32);
            s.CommitTransform(); await Ready(window.Canvas);
            s.Document.Layers[0].Effects = new() { Shadow = new() { Blur = 5, Distance = 3 } }; s.InvalidateAll(); await Ready(window.Canvas);
            LayerEffectsRenderer.ClearCache();
            var jobs = 0; window.Canvas.BeforeFrameRender = () => { Assert.False(Dispatcher.UIThread.CheckAccess()); Interlocked.Increment(ref jobs); };
            s.BeginTransform()!.MoveBy(3, 2); await Ready(window.Canvas); Assert.True(jobs > 0); Matches(window.Canvas, s);
            s.CancelTransform(); await Ready(window.Canvas); Matches(window.Canvas, s);
        }
        finally { window.Canvas.BeforeFrameRender = null; window.Close(); Pump(); }
    }
}
