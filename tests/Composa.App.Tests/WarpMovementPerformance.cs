#if CANVAS_PERFORMANCE
using System.Collections.Concurrent;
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

public class WarpMovementPerformance
{
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object? Metric(CanvasView c, string name) => typeof(CanvasView).GetProperty(name, Private)?.GetValue(c);
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static async Task<double> Ready(CanvasView c, long start)
    {
        do
        {
            Pump(); if (Metric(c, "FrameError") is Exception error) throw error;
            if (Metric(c, "FramePending") is not true && Metric(c, "FrameWorkPending") is not true) return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await Task.Delay(1); if (Stopwatch.GetElapsedTime(start).TotalSeconds > 120) throw new TimeoutException("Warp frame did not settle");
        } while (true);
    }
    private static (SKBitmap Pixels, SKSizeI Size) Front(CanvasView c)
    {
        var image = (SKBitmap)typeof(CanvasView).GetField("viewCache", Private)!.GetValue(c)!;
        var key = ((float, SKPoint, int, int))typeof(CanvasView).GetField("viewKey", Private)!.GetValue(c)!;
        return (image, new(key.Item3, key.Item4));
    }
    private static string Hash(SKBitmap image, SKSizeI size)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var y = 0; y < size.Height; y++) hash.AppendData(image.GetPixelSpan().Slice(y * image.RowBytes, size.Width * image.BytesPerPixel));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static string FrontHash(CanvasView c) { var f = Front(c); return Hash(f.Pixels, f.Size); }
    private sealed record Draw(long Version, string Hash, long At);

    [AvaloniaFact]
    public async Task Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_WARP_MOVE_PERF") is not { } output) return;
        using var clock = new CanvasPerformanceClock();
        Settings.Persist = false; Locale.Language = "en"; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 1440, Height = 900 }; window.Show(); Pump();
        var rows = new List<object>();
        try
        {
            foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
            foreach (var masked in new[] { false, true })
            {
                int width = masked ? 2048 : 4608, height = masked ? 1536 : 3072;
                var source = Pixels.NewWorkingColor(width, height, depth, RgbProfile.DisplayP3);
                using (var canvas = new SKCanvas(source))
                using (var shader = SKShader.CreateLinearGradient(new(0, 0), new(width, height), [new SKColor(23, 80, 199, 191), new SKColor(220, 113, 33, 230)], null, SKShaderTileMode.Clamp))
                using (var paint = new SKPaint { Shader = shader })
                {
                    canvas.DrawRect(17, 13, width - 31, height - 32, paint);
                    paint.Shader = null; paint.Color = new SKColor(255, 255, 255, 130); paint.StrokeWidth = 2;
                    for (var x = 50; x < width - 10; x += 97) canvas.DrawLine(x, 14, x, height - 20, paint);
                }
                var original = Hash(source, source.Info.Size);
                var references = new Dictionary<int, string>();
                foreach (var continuous in new[] { false, true })
                {
                    var doc = new Document(width, height) { Depth = depth, Profile = RgbProfile.DisplayP3 };
                    var layer = Layer.Raster("Warp material", source);
                    if (masked)
                    {
                        layer.Mask = Pixels.NewMask(width, height, 191); layer.MaskLinked = false; layer.MaskFollowsWarp = false;
                        layer.Effects = new() { Shadow = new() { Blur = 5, Distance = 7 } };
                    }
                    doc.InsertAboveActive(layer); var s = new EditorSession(doc); s.View = s.View with { Snap = false };
                    window.AddSession(s); await Ready(window.Canvas, Stopwatch.GetTimestamp());
                    window.Canvas.ZoomTo(masked ? .37 : 1); await Ready(window.Canvas, Stopwatch.GetTimestamp());
                    var pulseGaps = new List<double>(); var previous = Stopwatch.GetTimestamp();
                    var pulse = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(4) };
                    pulse.Tick += (_, _) => { var now = Stopwatch.GetTimestamp(); pulseGaps.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds); previous = now; }; pulse.Start();
                    var start = Stopwatch.GetTimestamp(); window.Canvas.StartWarp(); window.Canvas.ChangeWarpGrid(4, 4);
                    var edit = s.WarpEdit!;
                    edit.MovePoint(7, edit.Layer.WarpNodePosition(edit.Mesh.Points[7]) + new SKPoint(-45, -81));
                    var startMs = await Ready(window.Canvas, start);
                    rows.Add(new { depth = depth.ToString(), masked, mode = continuous ? "burst-start" : "start", currentMs = startMs });
                    Point At(SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
                    var platform = window.PlatformImpl!;
                    var rawWindow = platform.GetType().GetInterface("Avalonia.Headless.IHeadlessWindow")!;
                    var rawUp = rawWindow.GetMethod("MouseUp")!.CreateDelegate<Action<Point, MouseButton, RawInputModifiers>>(platform);
                    var node = edit.Layer.WarpNodePosition(edit.Mesh.Points[12]);
                    window.MouseDown(At(node), MouseButton.Left); await Ready(window.Canvas, Stopwatch.GetTimestamp());
                    var observer = typeof(CanvasView).GetProperty("FramePresentedForDiagnostics", Private);
                    var draws = new ConcurrentQueue<Draw>(); var inputs = new Dictionary<long, (int Index, long At)>();
                    var recording = 0;
                    observer?.SetValue(window.Canvas, (Action<long, SKBitmap, SKSizeI>)((version, image, size) =>
                    { if (Volatile.Read(ref recording) != 0) draws.Enqueue(new(version, Hash(image, size), Stopwatch.GetTimestamp())); }));
                    var pauses = new List<double>(); var inputMs = new List<double>(); var ages = new List<double>();
                    var burstAt = Stopwatch.GetTimestamp(); recording = continuous ? 1 : 0;
                    for (var i = 1; i <= 24; i++)
                    {
                        var point = node + new SKPoint(140f * i / 24, (float)(50 * Math.Sin(i * Math.PI / 24) + 30f * i / 24));
                        var at = Stopwatch.GetTimestamp(); window.MouseMove(At(point), RawInputModifiers.LeftMouseButton);
                        inputMs.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                        inputs[(long?)Metric(window.Canvas, "RequestedFrameVersion") ?? i] = (i, at);
                        var pumpAt = Stopwatch.GetTimestamp(); Pump(); pauses.Add(Stopwatch.GetElapsedTime(pumpAt).TotalMilliseconds);
                        if (continuous)
                        {
                            if (observer == null) draws.Enqueue(new((long?)Metric(window.Canvas, "DisplayedFrameVersion") ?? i, FrontHash(window.Canvas), Stopwatch.GetTimestamp()));
                            ages.Add((double?)Metric(window.Canvas, "DisplayedFrameAgeMs") ?? 0); await Task.Delay(3);
                        }
                        else
                        {
                            var current = await Ready(window.Canvas, at); var hash = FrontHash(window.Canvas); references[i] = hash;
                            rows.Add(new { depth = depth.ToString(), masked, mode = "isolated", i, inputMs = inputMs[^1], uiMs = pauses[^1], currentMs = current, hash });
                        }
                    }
                    var tail = Stopwatch.GetTimestamp(); var tailMs = await Ready(window.Canvas, tail); recording = 0;
                    observer?.SetValue(window.Canvas, null);
                    if (continuous)
                    {
                        var shown = draws.Where(d => inputs.ContainsKey(d.Version)).Select(d => new { i = inputs[d.Version].Index, d.Hash, ageMs = Stopwatch.GetElapsedTime(inputs[d.Version].At, d.At).TotalMilliseconds }).ToArray();
                        Assert.NotEmpty(shown); foreach (var frame in shown) Assert.Equal(references[frame.i], frame.Hash);
                        Assert.Equal(references[24], FrontHash(window.Canvas));
                        rows.Add(new { depth = depth.ToString(), masked, mode = "burst", durationMs = Stopwatch.GetElapsedTime(burstAt).TotalMilliseconds, tailMs, inputMs, pauses, ages, shown, hash = FrontHash(window.Canvas) });
                    }
                    start = Stopwatch.GetTimestamp();
                    if (continuous)
                    {
                        rawUp(At(node + new SKPoint(140, 30)), MouseButton.Left, RawInputModifiers.None);
                        window.Canvas.FinishWarp(keep: true);
                        var endInput = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        var endMs = await Ready(window.Canvas, start);
                        rows.Add(new { depth = depth.ToString(), masked, mode = "immediate-end", inputMs = endInput, currentMs = endMs, hash = FrontHash(window.Canvas) });
                    }
                    else
                    {
                    window.MouseUp(At(node + new SKPoint(140, 30)), MouseButton.Left);
                    var releaseInput = Stopwatch.GetElapsedTime(start).TotalMilliseconds; var releaseMs = await Ready(window.Canvas, start);
                    rows.Add(new { depth = depth.ToString(), masked, mode = continuous ? "burst-release" : "release", inputMs = releaseInput, currentMs = releaseMs, hash = FrontHash(window.Canvas) });
                    start = Stopwatch.GetTimestamp(); window.Canvas.FinishWarp(keep: true);
                    var commitInput = Stopwatch.GetElapsedTime(start).TotalMilliseconds; var commitMs = await Ready(window.Canvas, start);
                    rows.Add(new { depth = depth.ToString(), masked, mode = continuous ? "burst-commit" : "commit", inputMs = commitInput, currentMs = commitMs, hash = FrontHash(window.Canvas) });
                    }
                    if (continuous)
                    { using var flat = s.Flatten(); rows.Add(new { depth = depth.ToString(), masked, mode = "final", hash = Hash(flat, flat.Info.Size) }); }
                    s.Undo(); await Ready(window.Canvas, Stopwatch.GetTimestamp()); Assert.Same(source, s.ActiveLayer!.Pixels);
                    s.Redo(); await Ready(window.Canvas, Stopwatch.GetTimestamp()); rows.Add(new { depth = depth.ToString(), masked, mode = continuous ? "burst-redo" : "redo", hash = FrontHash(window.Canvas) });
                    pulse.Stop(); rows.Add(new { depth = depth.ToString(), masked, mode = continuous ? "burst-pulse" : "pulse", gaps = pulseGaps });
                    s.MarkSaved("warp-movement-probe.cmps", s.History.CurrentId);
                    var close = (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", Private)!.Invoke(window, [s])!; Assert.True(await close); Pump();
                }
                Assert.Equal(original, Hash(source, source.Info.Size));
            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); Pump(); }
    }
}
#endif
