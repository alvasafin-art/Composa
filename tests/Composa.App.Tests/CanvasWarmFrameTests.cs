using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class CanvasFrameSchedulerTests
{
    [AvaloniaFact]
    public async Task Reduced_rgb16_zoom_coalesces_queued_input_before_warm_composition()
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 };
        var session = EditorSession.NewCanvas(2400, 1800, SKColors.Coral, ColorDepth.Sixteen);
        window.Show();
        window.AddSession(session);
        try
        {
            await Ready(window.Canvas);
            window.Canvas.ZoomTo(.55);
            await Ready(window.Canvas);
            var before = window.Canvas.CachedLocalFrames;
            long atLastInput = -1;
            for (var i = 1; i <= 8; i++)
            {
                var step = i;
                Dispatcher.UIThread.Post(() =>
                {
                    window.Canvas.ZoomTo(.55 + .004 * step);
                    atLastInput = window.Canvas.CachedLocalFrames;
                }, DispatcherPriority.Input);
            }
            await Ready(window.Canvas);
            Assert.Equal(before, atLastInput);
            Assert.Equal(before + 1, window.Canvas.CachedLocalFrames);
            Assert.Equal(.582, window.Canvas.Zoom, 8);
            Matches(window.Canvas, session);
        }
        finally
        {
            session.MarkSaved("queued-zoom.cmps", session.History.CurrentId);
            window.Close();
            Pump();
        }
    }

    [AvaloniaTheory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Warm_styled_zoom_and_global_edits_present_exactly_without_self_rescheduling_or_extra_buffers(ColorDepth depth)
    {
        Settings.Persist = false; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 900, Height = 700 }; window.Show();
        var s = EditorSession.NewCanvas(1400, 1000, SKColors.Coral);
        s.ChangeColorDepth(depth);
        var layer = s.ActiveLayer!; layer.Effects = new() { Shadow = new() { Blur = 5, Distance = 3 } };
        var group = Layer.Group("Faded pass through"); group.Blend = BlendMode.PassThrough; group.Opacity = .73;
        s.Document.Layers.Remove(layer); group.Children.AddRange([layer, Layer.Raster("Second", layer.Pixels!)]); s.Document.Layers.Add(group); window.AddSession(s);
        try
        {
            await Ready(window.Canvas); window.Canvas.ZoomTo(.55); await Ready(window.Canvas);
            var cached = window.Canvas.CachedLocalFrames;
            for (var i = 1; i <= 12; i++)
            {
                window.Canvas.ZoomTo(.55 + .004 * i);
                s.Apply("Opacity", () => layer.Opacity = .6 + i * .01); s.InvalidateAll();
                await Ready(window.Canvas); Matches(window.Canvas, s);
                Assert.InRange(window.Canvas.FrameBufferCount, 1, 3);
            }
            Assert.True(window.Canvas.CachedLocalFrames >= cached + 12);
            var stable = window.Canvas.CachedLocalFrames; Pump(); Pump();
            Assert.Equal(stable, window.Canvas.CachedLocalFrames);
        }
        finally { s.MarkSaved("warm-frame.cmps", s.History.CurrentId); window.Close(); Pump(); }
    }
}
