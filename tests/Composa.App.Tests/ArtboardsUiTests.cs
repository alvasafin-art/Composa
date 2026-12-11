using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.App.Tests;

public class ArtboardsUiTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Settle(CanvasView canvas)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            Pump();
            if (!canvas.FramePending && canvas.ArtboardPreviewReady) break;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 12) throw new TimeoutException("The artboard viewport did not settle.");
            await Task.Delay(1);
        } while (true);
        Pump();
        Assert.Null(canvas.FrameError);
    }

    private static EditorSession Setup(int neighbors, bool spread)
    {
        var session = EditorSession.NewCanvas(360, 260, SKColors.White);
        var paint = Layer.Raster("Painting", Pixels.NewColor(420, 310), -24, -12);
        session.Document.Layers.Add(paint);
        session.SelectLayer(paint.Id);
        if (neighbors < 0) return session;
        session.ConvertToArtboards("Card");
        var card = session.ActiveArtboard!.Id;
        for (var i = 0; i < neighbors; i++)
        {
            var x = spread ? 10_000 + i * 1000 : 390 * ((i + 1) % 4);
            var y = spread ? -12_000 : 290 * ((i + 1) / 4);
            session.AddArtboard($"Layout {i + 1}", SKRectI.Create(x, y, 360, 260));
            var picture = Pixels.NewColor(410, 280);
            picture.Erase(new SKColor(44, (byte)(80 + i), 138));
            var layer = Layer.Raster("Photo", picture, -18, -10);
            layer.Mask = Pixels.NewMask(410, 280);
            layer.Mask.Erase(SKColors.White);
            layer.Effects = new LayerEffects { Shadow = new ShadowEffect { Distance = 7, Blur = 4, Opacity = .5 } };
            session.Document.Layers.Add(layer);
            var outside = Pixels.NewColor(48, 48);
            outside.Erase(SKColors.Red);
            session.Document.Layers.Add(Layer.Raster("Outside", outside, 500, 0));
            session.SelectLayer(layer.Id);
        }
        if (session.ActiveArtboard!.Id != card) session.SelectArtboard(card);
        session.History.Clear();
        return session;
    }

    [AvaloniaFact]
    public async Task Neighbor_artboards_stay_visible_during_a_stroke_and_title_switches_target()
    {
        Settings.Persist = false;
        Locale.Language = "en";
        var window = new MainWindow { Width = 1440, Height = 900 };
        var session = Setup(3, spread: false);
        window.Show();
        try
        {
            window.AddSession(session);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            Assert.Equal(3, window.Canvas.VisibleNeighborArtboards);
            Assert.True(window.Canvas.ArtboardPreviewBytes > 0);
            var first = session.ActiveArtboard!.Id;
            var other = session.Artboards[1];
            window.SelectTool(Tool.Brush);
            session.Foreground = SKColors.Blue;
            await Settle(window.Canvas);
            var before = window.Canvas.ArtboardPreviewsRendered;
            Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
            window.MouseDown(At(350, 100), MouseButton.Left);
            window.MouseMove(At(420, 100), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(422, 100), MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(first, session.ActiveArtboard.Id);
            Assert.Equal(SKColors.Blue, session.Composite().GetPixel(350, 100));
            Assert.Equal(before, window.Canvas.ArtboardPreviewsRendered);
            Assert.Equal(new SKColor(44, 80, 138), other.Contents.Layers[0].Pixels!.GetPixel(50, 100));
            var label = At(other.X, other.Y) + new Vector(8, -9);
            window.MouseDown(label, MouseButton.Left);
            window.MouseUp(label, MouseButton.Left);
            await Settle(window.Canvas);
            Assert.Equal(other.Id, session.ActiveArtboard.Id);
            Assert.True(Screenshots.Save(window, "artboards-three-visible"));
        }
        finally { session.MarkEmbeddedSaved(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "en")]
    [InlineData(EditorTheme.DarkNeutral, "ru")]
    [InlineData(EditorTheme.LightNeutral, "ru")]
    public async Task Artboard_names_and_properties_fit_the_smallest_window(EditorTheme theme, string language)
    {
        Settings.Persist = false;
        var app = Assert.IsType<App>(Application.Current);
        Locale.Language = language;
        var window = new MainWindow { Width = 800, Height = 520 };
        app.ApplyTheme(theme);
        var session = Setup(2, spread: false);
        session.SetArtboard(language == "ru" ? "Вертикальный макет" : "Vertical layout", session.ActiveArtboard!.Bounds);
        session.ClearLayerSelection();
        window.Show();
        try
        {
            Assert.Equal(theme == EditorTheme.LightNeutral ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark,
                window.ActualThemeVariant);
            window.AddSession(session);
            window.Canvas.FitAllArtboards();
            await Settle(window.Canvas);
            Assert.Equal(2, window.Canvas.VisibleNeighborArtboards);
            Assert.True(Screenshots.Save(window, $"artboards-narrow-{theme}-{language}"));
        }
        finally
        {
            session.MarkEmbeddedSaved();
            window.Close();
            Locale.Language = "en";
            app.ApplyTheme(EditorTheme.Classic);
        }
    }

    [AvaloniaFact]
    public async Task MeasureArtboardScenarios()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_PERF") is not { } output) return;
        Settings.Persist = false;
        Locale.Language = "en";
        var gpu = Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_GPU") == "1";
        GpuAcceleration.Configure(filters: false, editor: gpu);
        if (gpu)
        {
            GpuAcceleration.ProbeOpenCl();
            var probe = Stopwatch.GetTimestamp();
            while (!GpuAcceleration.OpenCl.Probed && Stopwatch.GetElapsedTime(probe).TotalSeconds < 10) await Task.Delay(20);
        }
        var reports = new List<object>();
        foreach (var (scenario, count, spread) in new[]
        {
            ("plain", -1, false), ("one", 0, false), ("eight-visible", 7, false),
            ("forty-offscreen-near", 39, false), ("forty-offscreen-far", 39, true)
        })
        {
            if (Environment.GetEnvironmentVariable("COMPOSA_ARTBOARD_SCENARIO") is { } only && scenario != only) continue;
            var editor = Setup(count, spread || count > 7); 
            if (count > 7 && !spread)
                for (var i = 1; i < editor.Artboards.Count; i++)
                {
                    var board = editor.Artboards[i];
                    editor.SelectArtboard(board.Id);
                    editor.SetArtboard(board.Name, SKRectI.Create(1200 + i * 420, 0, 360, 260));
                }
            if (count > 7 && !spread)
            {
                editor.SelectArtboard(editor.Artboards[0].Id);
                editor.History.Clear();
            }
            var window = new MainWindow { Width = 1440, Height = 900 };
            window.Show();
            try
            {
                var start = Stopwatch.GetTimestamp();
                window.AddSession(editor);
                if (count == 7) window.Canvas.FitAllArtboards();
                await Settle(window.Canvas);
                var firstFrameMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                window.SelectTool(Tool.Brush);
                editor.Foreground = SKColors.Blue;
                editor.Brush = editor.Brush with { Size = 32, Hardness = .7 };
                await Settle(window.Canvas);
                var inputs = new List<double>();
                var frame = new List<double>();
                var pixels = window.Canvas.FrameRenderedPixels;
                var preview = window.Canvas.ArtboardPreviewsRendered;
                using var process = Process.GetCurrentProcess();
                long peakPrivateBytes = 0;
                for (var i = 0; i < 21; i++)
                {
                    Point At(float x, float y) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(new(x, y)), window)!.Value;
                    var down = At(22, 30 + i * 8);
                    var at = Stopwatch.GetTimestamp();
                    window.MouseDown(down, MouseButton.Left);
                    await Settle(window.Canvas);
                    if (i > 0) inputs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                    var end = At(250, 42 + i * 8);
                    at = Stopwatch.GetTimestamp();
                    window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(end, MouseButton.Left);
                    await Settle(window.Canvas);
                    if (i > 0) frame.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                    process.Refresh();
                    peakPrivateBytes = Math.Max(peakPrivateBytes, process.PrivateMemorySize64);
                }
                Assert.Equal(preview, window.Canvas.ArtboardPreviewsRendered);
                Assert.Equal(count == 7 ? count : 0, window.Canvas.VisibleNeighborArtboards);
                var localRenderedPixels = window.Canvas.FrameRenderedPixels - pixels;
                var neighborPreviewBytes = window.Canvas.ArtboardPreviewBytes;
                start = Stopwatch.GetTimestamp();
                window.Canvas.ZoomTo(window.Canvas.Zoom * 1.15);
                await Settle(window.Canvas);
                var zoomMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var panStart = window.Canvas.TranslatePoint(new Point(window.Canvas.Bounds.Width / 2, window.Canvas.Bounds.Height / 2), window)!.Value;
                var panMs = new List<double>();
                for (var i = 0; i < 6; i++)
                {
                    var at = Stopwatch.GetTimestamp();
                    var end = panStart + new Vector(i % 2 == 0 ? -140 : 140, 0);
                    window.MouseDown(panStart, MouseButton.Middle);
                    window.MouseMove(end, RawInputModifiers.MiddleMouseButton);
                    window.MouseUp(end, MouseButton.Middle);
                    await Settle(window.Canvas);
                    panMs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                }
                reports.Add(new { scenario, gpu, device = GpuAcceleration.EditorDevice, firstFrameMs, firstDabMs = inputs,
                    strokeToSettledMs = frame, zoomMs, panMs, peakPrivateBytes, localRenderedPixels, neighborPreviewBytes,
                    activeBufferBytes = window.Canvas.FrameBufferBytes, storedRasterBytes = editor.CaptureProject().RasterPixels() * 4 });
            }
            finally { editor.MarkEmbeddedSaved(); window.Close(); Pump(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
        GpuAcceleration.Configure(filters: false, editor: false);
    }
}
