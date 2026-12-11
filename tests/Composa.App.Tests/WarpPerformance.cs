#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class WarpPerformance
{
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static string Hash(SKBitmap bitmap) => Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));
    private static SKBitmap Frame(MainWindow window) => (SKBitmap)typeof(CanvasView).GetField("viewCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Canvas)!;

    private static object Cache(Layer layer)
    {
        var cache = typeof(Layer).GetField("warpCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(layer)!;
        object? Entry(string name)
        {
            var entry = cache.GetType().GetField(name)!.GetValue(cache);
            if (entry == null) return null;
            object? Get(string property) => entry.GetType().GetProperty(property)!.GetValue(entry);
            int Id(string property) => Get(property) is { } value ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value) : 0;
            return new { scale = Get("Scale"), interactive = Get("Interactive"), crop = Get("Crop")?.ToString(), geometry = Id("Geometry"), source = Id("Source"), mask = Id("Mask"), original = Id("Original") };
        }
        return new { native = Entry("Native"), preview = Entry("Preview"), viewport = Entry("Viewport"), width = layer.Pixels?.Width, height = layer.Pixels?.Height, matrix = layer.WarpMatrix.ToString() };
    }
    [AvaloniaFact]
    public void Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_WARP_PERF") is not { } output) return;
        Settings.Persist = false; Locale.Language = "en"; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 1440, Height = 900 }; window.Show(); Pump();
        var rows = new List<object>();
        try
        {
            foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
            {
                var source = Pixels.NewWorkingColor(4608, 3072, depth, RgbProfile.DisplayP3);
                using (var canvas = new SKCanvas(source))
                {
                    canvas.Clear(SKColors.Transparent);
                    using var shader = SKShader.CreateLinearGradient(new(0, 0), new(4608, 3072), [new SKColor(23, 80, 199, 191), new SKColor(220, 113, 33, 230)], null, SKShaderTileMode.Clamp);
                    using var paint = new SKPaint { Shader = shader };
                    canvas.DrawRect(17, 13, 4578, 3040, paint);
                    using var line = new SKPaint { Color = SKColors.White.WithAlpha(130), StrokeWidth = 2 };
                    for (var x = 50; x < 4600; x += 97) canvas.DrawLine(x, 14, x, 3052, line);
                }
                var original = Hash(source);
                var document = new Document(4608, 3072) { Depth = depth, Profile = RgbProfile.DisplayP3 };
                document.InsertAboveActive(Layer.Raster("Warp material", source));
                var session = new EditorSession(document); window.AddSession(session); session.View = session.View with { Snap = false };
                Pump(); window.Canvas.ZoomTo(1); Pump(); Assert.Equal(1, window.Canvas.Zoom);
                var platform = window.PlatformImpl!;
                var headless = platform.GetType().GetInterface("Avalonia.Headless.IHeadlessWindow")!;
                var move = headless.GetMethod("MouseMove")!.CreateDelegate<Action<Point, RawInputModifiers>>(platform);
                var down = headless.GetMethod("MouseDown")!.CreateDelegate<Action<Point, MouseButton, RawInputModifiers>>(platform);
                var up = headless.GetMethod("MouseUp")!.CreateDelegate<Action<Point, MouseButton, RawInputModifiers>>(platform);
                Point At(SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
                for (var round = 0; round < (int.TryParse(Environment.GetEnvironmentVariable("COMPOSA_WARP_ROUNDS"), out var rounds) ? rounds : 3); round++)
                {
                    window.Canvas.StartWarp(); window.Canvas.ChangeWarpGrid(4, 4); Pump();
                    var edit = session.WarpEdit!; var node = edit.Layer.WarpNodePosition(edit.Mesh.Points[12]);
                    down(At(node), MouseButton.Left, RawInputModifiers.None); Pump();
                    for (var i = 1; i <= 18; i++)
                    {
                        var point = node + new SKPoint(140f * i / 18, 60f * i / 18);
                        Measure("move", i, () => move(At(point), RawInputModifiers.LeftMouseButton));
                    }
                    Measure("release", 0, () => up(At(node + new SKPoint(140, 60)), MouseButton.Left, RawInputModifiers.None));

                    Measure("commit", 0, () => window.Canvas.FinishWarp(keep: true));
                    // Warp toolbar closure can change the viewport dimensions. Compare each phase across builds.
                    var committedHash = Hash(Frame(window));
                    using (var final = session.Flatten()) rows.Add(new { depth = depth.ToString(), round, phase = "final", hash = Hash(final), width = final.Width, height = final.Height });
                    session.Undo(); Pump(); Assert.Same(source, session.ActiveLayer!.Pixels); Assert.Null(session.ActiveLayer.Warp);
                    session.Redo(); Pump(); Assert.Equal(committedHash, Hash(Frame(window)));
                    session.Undo(); Pump();
                    void Measure(string phase, int iteration, Action action)
                    {
                        var cacheBefore = Cache(session.ActiveLayer!);
                        CanvasPerformanceTrace.Reset(); var start = Stopwatch.GetTimestamp();
                        action(); var input = Stopwatch.GetElapsedTime(start).TotalMilliseconds; Pump();
                        var frame = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        rows.Add(new { depth = depth.ToString(), round, phase, iteration, inputMs = input, frameMs = frame, hash = Hash(Frame(window)), width = Frame(window).Width, height = Frame(window).Height, cacheBefore, cacheAfter = Cache(session.ActiveLayer!), trace = CanvasPerformanceTrace.Snapshot() });
                    }
                }
                window.Canvas.StartWarp(); session.WarpEdit!.MovePoint(12, new(2400, 1600)); Pump(); window.Canvas.FinishWarp(keep: false); Pump();
                Assert.Null(session.ActiveLayer!.Warp); Assert.Equal(original, Hash(source));
                session.MarkSaved("warp-perf.cmps", session.History.CurrentId);
            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); Pump(); }
    }
}
#endif
