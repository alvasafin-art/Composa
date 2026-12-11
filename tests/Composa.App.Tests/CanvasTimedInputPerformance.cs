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
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

// The producer has its own clock and thread. A busy UI cannot slow the next
// event's arrival; queued-event delay is included in input-to-visible latency.
public class CanvasTimedInputPerformance
{
    private static readonly Dictionary<string, (int Width, int Height, byte[] Bytes)> diagnosticPixels = [];
    private static CanvasNativeFrameProbe? nativeProbe;
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static object? Metric(CanvasView c, string name) => typeof(CanvasView).GetProperty(name, Private)?.GetValue(c);
    private static bool Pending(CanvasView c) => Metric(c, "FramePending") is true || Metric(c, "FrameWorkPending") is true;
    private static async Task Ready(CanvasView c)
    {
        var at = Stopwatch.GetTimestamp(); long nativeAt = 0;
        do { Pump(); if (Metric(c, "FrameError") is Exception error) throw error;
            if (!Pending(c))
            {
                if (nativeProbe == null) return;
                if (nativeAt == 0) { nativeAt = Stopwatch.GetTimestamp(); nativeProbe.InvalidateVisual(); }
                if (Interlocked.Read(ref nativeProbe.LastAt) >= nativeAt) return;
            }
            else nativeAt = 0;
            await Task.Delay(1);
            if (Stopwatch.GetElapsedTime(at).TotalSeconds > 90) throw new TimeoutException("Timed-input frame did not settle"); } while (true);
    }
    private static string Hash(SKBitmap image, SKSizeI size)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var y = 0; y < size.Height; y++) h.AppendData(image.GetPixelSpan().Slice(y * image.RowBytes, size.Width * image.BytesPerPixel));
        return Convert.ToHexString(h.GetHashAndReset());
    }
    private static string Front(CanvasView c)
    {
        var image = (SKBitmap)typeof(CanvasView).GetField("viewCache", Private)!.GetValue(c)!;
        var key = ((float, SKPoint, int, int))typeof(CanvasView).GetField("viewKey", Private)!.GetValue(c)!;
        return Hash(image, new(key.Item3, key.Item4));
    }
    internal static string Visible(MainWindow w)
    {
        if (nativeProbe != null) { if (nativeProbe.Error is { } error) throw error; return nativeProbe.Latest; }
        // Retain the actual headless frame during readback, as Screenshots.Save does
        // during encoding. No file or asynchronous wait uses borrowed frame pixels.
        using var frame = w.GetLastRenderedFrame() ?? throw new InvalidOperationException("No drawn frame");
        var p = w.Canvas.TranslatePoint(default, w)!.Value;
        var scale = w.RenderScaling;
        var rect = new PixelRect((int)Math.Round(p.X * scale), (int)Math.Round(p.Y * scale),
            (int)Math.Round(w.Canvas.Bounds.Width * scale), (int)Math.Round(w.Canvas.Bounds.Height * scale));
        using var pixels = Pixels.NewColor(rect.Width, rect.Height);
        frame.CopyPixels(rect, pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
        var hash = Hash(pixels, pixels.Info.Size);
        if (Environment.GetEnvironmentVariable("COMPOSA_TIMED_DIAGNOSTICS") == "1") diagnosticPixels.TryAdd(hash, (pixels.Width, pixels.Height, pixels.Bytes));
        return hash;
    }
    private sealed record Draw(int Index, double AtMs, string Hash);
    private sealed record SlowPump(double AtMs, double DurationMs, double ReadbackMs, double GcPauseMs, int Processed);

    private static async Task<object> Measure(MainWindow w, string name, string mode, Func<Task> reset, Action<int> apply,
        int count = 36, double period = 16, bool warp = false)
    {
        diagnosticPixels.Clear(); var oracle = new Dictionary<int, string>(); var visibleOracle = new Dictionary<int, string>();
        var hook = typeof(CanvasView).GetProperty("FramePresentedForDiagnostics", Private);
        Func<string> capture = warp && hook != null ? () => Front(w.Canvas) : () => Visible(w);
        await reset(); oracle[0] = capture(); visibleOracle[0] = Visible(w);
        CanvasPerformanceTrace.Reset();
        var settledMs = new double[count];
        for (var i = 1; i <= count; i++)
        {
            var at = Stopwatch.GetTimestamp();
            apply(i);
            await Ready(w.Canvas);
            settledMs[i - 1] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
            oracle[i] = capture();
            visibleOracle[i] = Visible(w);
        }
        var settledTrace = CanvasPerformanceTrace.Snapshot();
        if (mode is not ("pan" or "zoom")) Assert.True(oracle.Values.Distinct().Count() > 1, "The frame observer did not see the changing canvas");
        await reset(); Assert.Equal(oracle[0], capture());
        var probe = nativeProbe!;
        CanvasPerformanceTrace.Reset();
        var readbackStart = Interlocked.Read(ref probe.ReadbackTicks);
        var readbackFramesStart = Volatile.Read(ref probe.Frames);
        var gcPauseStart = GC.GetTotalPauseDuration();
        var countsAtStart = Enumerable.Range(0, GC.MaxGeneration + 1).Select(GC.CollectionCount).ToArray();
        var renderedStart = Metric(w.Canvas, "FrameRenderedPixels") as long? ?? 0;
        var copiedStart = Metric(w.Canvas, "FrameCopiedPixels") as long? ?? 0;
        var frames = new ConcurrentQueue<Draw>(); var processed = 0; var delivered = 0; var recording = 1;
        var received = new double[count + 1]; var inputs = new double[count + 1]; var posts = new double[count + 1];
        var origin = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
        double Ms(long at) => (at - origin) * 1000d / Stopwatch.Frequency;
        int Identify(string hash, int upTo) => oracle.Where(p => p.Key <= upTo && p.Value == hash).Select(p => p.Key).DefaultIfEmpty(-1).Max();
        Draw lastBase = new(0, 0, oracle[0]);
        long lastVersion = -1;
        if (warp && hook != null) hook.SetValue(w.Canvas, (Action<long, SKBitmap, SKSizeI>)((version, bitmap, size) =>
        {
            if (Volatile.Read(ref recording) == 0 || version == Interlocked.Exchange(ref lastVersion, version)) return;
            var upTo = Volatile.Read(ref processed); var at = Stopwatch.GetTimestamp(); var hash = Hash(bitmap, size);
            Volatile.Write(ref lastBase, new(Identify(hash, upTo), Ms(at), hash));
        }));
        nativeProbe!.Presented = (at, hash) =>
        {
            if (Volatile.Read(ref recording) == 0) return;
            if (warp && hook != null) { var b = Volatile.Read(ref lastBase); frames.Enqueue(new(b.Index, Ms(at), b.Hash)); }
            else frames.Enqueue(new(Identify(hash, Volatile.Read(ref processed)), Ms(at), hash));
        };
        var producerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var displayPeriod = Stopwatch.Frequency / 60d; var displayPending = 0; var displayPosted = 0; var displaySkipped = 0;
        var displayCosts = new List<double>();
        var producer = new Thread(() =>
        {
            try
            {
                var i = 1; var nextDisplay = (double)origin;
                while (!cancellation.IsCancellationRequested)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (i <= count && now >= origin + (i - 1) * period * Stopwatch.Frequency / 1000)
                    {
                        var index = i; posts[i] = Ms(now) - (i - 1) * period; i++;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (cancellation.IsCancellationRequested) return;
                            var at = Stopwatch.GetTimestamp(); received[index] = Ms(at);
                            apply(index); delivered++; Volatile.Write(ref processed, index);
                            inputs[index] = Stopwatch.GetElapsedTime(at).TotalMilliseconds;
                        }, DispatcherPriority.Input);
                    }
                    if (now >= nextDisplay)
                    {
                        nextDisplay = origin + (Math.Floor((now - origin) / displayPeriod) + 1) * displayPeriod;
                        if (Interlocked.CompareExchange(ref displayPending, 1, 0) == 0)
                        {
                            displayPosted++;
                            Dispatcher.UIThread.Post(() =>
                            {
                                try
                                {
                                    if (cancellation.IsCancellationRequested) return;
                                    var at = Stopwatch.GetTimestamp(); nativeProbe!.InvalidateVisual();
                                    displayCosts.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                                }
                                finally { Interlocked.Exchange(ref displayPending, 0); }
                            }, DispatcherPriority.Render);
                        }
                        else displaySkipped++;
                    }
                    if (i > count) producerDone.TrySetResult();
                    Thread.Sleep(1);
                }
            }
            catch (Exception error) { producerDone.TrySetException(error); }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Composa fixed input producer" };
        var pumps = new List<double>(); var samples = new List<Draw>();
        var slowPumps = new List<SlowPump>();
        producer.Start();
        try
        {
            var timeout = Stopwatch.StartNew();
            do
            {
                var readbackAt = Interlocked.Read(ref probe.ReadbackTicks);
                var gcPauseAt = GC.GetTotalPauseDuration();
                var pumpAt = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.RunJobs();
                var shownAt = Stopwatch.GetTimestamp();
                var pumpDuration = Stopwatch.GetElapsedTime(pumpAt, shownAt).TotalMilliseconds;
                pumps.Add(pumpDuration);
                if (pumpDuration >= 30)
                    slowPumps.Add(new(Ms(pumpAt), pumpDuration,
                        Stopwatch.GetElapsedTime(readbackAt, Interlocked.Read(ref probe.ReadbackTicks)).TotalMilliseconds,
                        (GC.GetTotalPauseDuration() - gcPauseAt).TotalMilliseconds, processed));
                if (Ms(shownAt) >= 0)
                {
                    while (frames.TryDequeue(out var frame)) samples.Add(frame);
                }
                if (producerDone.Task.IsCompleted && processed == count && !Pending(w.Canvas) && samples.Any(f => f.Index == count)) break;
                await Task.Delay(1);
                if (timeout.Elapsed.TotalSeconds > 90) throw new TimeoutException("Timed input did not show last event");
            } while (true);
            await producerDone.Task;
        }
        finally { cancellation.Cancel(); producer.Join(); Volatile.Write(ref recording, 0); nativeProbe.Presented = null; hook?.SetValue(w.Canvas, null); }
        Assert.Equal(count, processed); Assert.Equal(count, delivered); Assert.Equal(oracle[count], capture());
        // Discrete zoom can show an intentional provisional rescale. Every exact
        // frame and every ordinary/Warp prefix must be one of the isolated oracles.
        if (mode is not ("zoom" or "pan" or "brush") && samples.Any(f => f.Index < 0))
        {
            var diagnostics = new List<object>();
            foreach (var hash in samples.Where(f => f.Index < 0).Select(f => f.Hash).Distinct())
                if (diagnosticPixels.TryGetValue(hash, out var unknown))
                {
                    var candidates = new List<(int Index, int Count, int L, int T, int R, int B)>();
                    foreach (var pair in oracle)
                        if (diagnosticPixels.TryGetValue(pair.Value, out var reference))
                        {
                            int n = 0, l = unknown.Width, t = unknown.Height, r = 0, b = 0;
                            for (var y = 0; y < unknown.Height; y++) for (var x = 0; x < unknown.Width; x++)
                            { var at = (y * unknown.Width + x) * 4; if (unknown.Bytes.AsSpan(at, 4).SequenceEqual(reference.Bytes.AsSpan(at, 4))) continue; n++; l = Math.Min(l, x); t = Math.Min(t, y); r = Math.Max(r, x); b = Math.Max(b, y); }
                            candidates.Add((pair.Key, n, l, t, r, b));
                        }
                    diagnostics.Add(new { hash, nearest = candidates.OrderBy(c => c.Count).Take(3).Select(c => new { c.Index, c.Count, c.L, c.T, c.R, c.B }) });
                }
            File.WriteAllText(Environment.GetEnvironmentVariable("COMPOSA_TIMED_INPUT_PERF") + ".failure.json", JsonSerializer.Serialize(new { name, mode, samples, oracle, received, diagnostics }, new JsonSerializerOptions { WriteIndented = true }));
            Assert.Fail($"A shown frame has no exact prefix oracle: {name}/{mode}");
        }
        var trace = CanvasPerformanceTrace.Snapshot();
        var readbackMs = Stopwatch.GetElapsedTime(readbackStart, Interlocked.Read(ref probe.ReadbackTicks)).TotalMilliseconds;
        var readbackFrames = Volatile.Read(ref probe.Frames) - readbackFramesStart;
        var gcPauseMs = (GC.GetTotalPauseDuration() - gcPauseStart).TotalMilliseconds;
        var gcCounts = countsAtStart.Select((value, generation) => GC.CollectionCount(generation) - value).ToArray();
        var renderedPixels = (Metric(w.Canvas, "FrameRenderedPixels") as long? ?? 0) - renderedStart;
        var copiedPixels = (Metric(w.Canvas, "FrameCopiedPixels") as long? ?? 0) - copiedStart;
        var shown = samples.Where(f => f.Index >= 0).OrderBy(f => f.AtMs).ToArray();
        Assert.All(shown.Where(f => f.Index > 0), f => Assert.True(f.AtMs + 1 >= received[f.Index], "A frame cannot precede handling its input"));
        var finalAt = shown.First(f => f.Index == count).AtMs;
        var latency = Enumerable.Range(1, count).Select(i => shown.First(f => f.Index >= i).AtMs - (i - 1) * period).ToArray();
        var age = new List<double>(); var behind = new List<int>(); var cursor = 0; var latest = new Draw(0, 0, oracle[0]);
        // Integrate display age on the SAME 4 ms virtual timeline, including
        // intervals when the old UI is blocked and cannot emit any observations.
        for (double t = 0; t <= finalAt; t += 4)
        {
            while (cursor < shown.Length && shown[cursor].AtMs <= t) latest = shown[cursor++];
            age.Add(t - Math.Max(0, (latest.Index - 1) * period));
            behind.Add(Math.Max(0, Math.Min(count, (int)(t / period) + 1) - latest.Index));
        }
        return new { name, mode, count, delivered, periodMs = period, displayHz = 60, finalAtMs = finalAt, tailMs = finalAt - (count - 1) * period,
            receivedMs = received.Skip(1), queueDelayMs = received.Skip(1).Select((t, i) => t - i * period), inputsMs = inputs.Skip(1), postJitterMs = posts.Skip(1), pumpsMs = pumps,
            displayPosted, displaySkipped, displayCostsMs = displayCosts,
            readbackMs, readbackFrames, gcPauseMs, gcCounts, renderedPixels, copiedPixels, slowPumps, trace, settledMs, settledTrace,
            latencyMs = latency, displayAgeMs = age, behindEvents = behind, shown, provisional = samples.Count(f => f.Index < 0),
            // A ContinueStroke resamples a segment into several dabs. A native
            // frame can show a valid partial segment before the input call ends.
            // Keep all such observations; completed-input age remains conservative.
            intermediateObservations = samples.Where(f => f.Index < 0).ToArray(),
            uniqueShown = shown.Where(f => f.Index > 0).Select(f => f.Index).Distinct().Count(), oracle = visibleOracle, sourceOracle = warp ? oracle : null, hash = Visible(w) };
    }

    [AvaloniaFact]
    public async Task Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_TIMED_INPUT_PERF") is not { } output) return;
        using var clock = new CanvasPerformanceClock();
        Settings.Persist = false; Locale.Language = "en"; GpuAcceleration.Configure(filters: false, editor: false);
        var cases = Environment.GetEnvironmentVariable("COMPOSA_TIMED_CASES") ?? "global,local,pan,zoom";
        var w = new MainWindow { Width = 1440, Height = 900 }; nativeProbe = CanvasNativeFrameProbe.Install(w); w.Show(); Pump(); var rows = new List<object>();
        try
        {
            foreach (var name in new[] { "card", "banner", "photo" })
            {
                if (Environment.GetEnvironmentVariable("COMPOSA_TIMED_DOCUMENT") is { } document && name != document) continue;
                if (!new[] { "global", "local", "pan", "zoom" }.Any(cases.Contains)) break;
                var s = new EditorSession(ProjectFile.Load(Path.Combine(Environment.GetEnvironmentVariable("COMPOSA_SCHEDULER_FIXTURES")!, name + ".cmps")));
                w.AddSession(s); await Ready(w.Canvas); var layer = s.ActiveLayer ?? s.Document.AllLayers().Last(); s.SelectLayer(layer.Id);
                if (cases.Contains("global")) rows.Add(await Measure(w, name, "global", async () => { s.Apply("Reset", () => layer.Opacity = .93); s.InvalidateAll(); await Ready(w.Canvas); },
                    i => { s.Apply("Timed global", () => layer.Opacity = .40 + i / 100d); s.InvalidateAll(); }));
                w.Canvas.ZoomTo(1); await Ready(w.Canvas);
                if (cases.Contains("local"))
                {
                    var x = s.Document.Width / 2 - 16; var y = s.Document.Height / 2 - 16;
                    var patch = Layer.Raster("Timed local", Pixels.NewWorkingColor(32, 32, s.Document.Depth, s.Document.Profile), x, y);
                    s.Document.Layers.Add(patch); s.SelectLayer(patch.Id); s.InvalidateAll(); await Ready(w.Canvas);
                    void Change(int i) { s.Apply("Local", () => { var p = Pixels.NewWorkingColor(32, 32, s.Document.Depth, s.Document.Profile); p.Erase(new SKColor((byte)(40 + i * 4), 91, 173)); patch.Pixels = p; }); s.Invalidate(new(x, y, x + 32, y + 32)); }
                    rows.Add(await Measure(w, name, "local", async () => { Change(0); await Ready(w.Canvas); }, Change));
                }
                if (cases.Contains("pan")) rows.Add(await Measure(w, name, "pan", async () => { w.Canvas.CenterOn(new(s.Document.Width * .5f, s.Document.Height * .4f)); await Ready(w.Canvas); },
                    i => w.Canvas.CenterOn(new(s.Document.Width * .5f, s.Document.Height * (.4f + .20f * i / 36)))));
                if (cases.Contains("zoom")) rows.Add(await Measure(w, name, "zoom", async () => { w.Canvas.ZoomTo(.50); w.Canvas.CenterOn(new(s.Document.Width / 2f, s.Document.Height / 2f)); await Ready(w.Canvas); }, i => w.Canvas.ZoomTo(.50 + .004 * i)));
                s.MarkSaved("timed-input.cmps", s.History.CurrentId);
                Assert.True(await (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", Private)!.Invoke(w, [s])!); Pump();
            }
            if (cases.Contains("warp"))
            foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
            foreach (var masked in new[] { false, true })
            {
                int width = masked ? 2048 : 4608, height = masked ? 1536 : 3072;
                var pixels = Pixels.NewWorkingColor(width, height, depth, RgbProfile.DisplayP3);
                using (var c = new SKCanvas(pixels))
                using (var shader = SKShader.CreateLinearGradient(new(0, 0), new(width, height), [new SKColor(23, 80, 199, 191), new SKColor(220, 113, 33, 230)], null, SKShaderTileMode.Clamp))
                using (var p = new SKPaint { Shader = shader }) c.DrawRect(17, 13, width - 31, height - 32, p);
                var doc = new Document(width, height) { Depth = depth, Profile = RgbProfile.DisplayP3 }; var layer = Layer.Raster("Material", pixels);
                if (masked) { layer.Mask = Pixels.NewMask(width, height, 191); layer.MaskLinked = false; layer.MaskFollowsWarp = false; layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 5, Distance = 7 } }; }
                doc.Layers.Add(layer); doc.SetActive(layer.Id); var s = new EditorSession(doc); w.AddSession(s); await Ready(w.Canvas); w.Canvas.ZoomTo(masked ? .37 : 1); await Ready(w.Canvas);
                var platform = w.PlatformImpl!; var raw = platform.GetType().GetInterface("Avalonia.Headless.IHeadlessWindow")!;
                var down = raw.GetMethod("MouseDown")!.CreateDelegate<Action<Point, MouseButton, RawInputModifiers>>(platform);
                var move = raw.GetMethod("MouseMove")!.CreateDelegate<Action<Point, RawInputModifiers>>(platform);
                var up = raw.GetMethod("MouseUp")!.CreateDelegate<Action<Point, MouseButton, RawInputModifiers>>(platform);
                SKPoint node = default; Point At(SKPoint p) => w.Canvas.TranslatePoint(w.Canvas.ToScreen(p), w)!.Value;
                rows.Add(await Measure(w, depth + (masked ? "-masked" : "-native"), "warp", async () =>
                {
                    up(At(node), MouseButton.Left, RawInputModifiers.None); w.Canvas.FinishWarp(false); w.Canvas.StartWarp(); w.Canvas.ChangeWarpGrid(4, 4);
                    var e = s.WarpEdit!; e.MovePoint(7, e.Layer.WarpNodePosition(e.Mesh.Points[7]) + new SKPoint(-45, -81));
                    node = e.Layer.WarpNodePosition(e.Mesh.Points[12]); down(At(node), MouseButton.Left, RawInputModifiers.None); await Ready(w.Canvas);
                }, i => move(At(node + new SKPoint(140f * i / 36, (float)(50 * Math.Sin(i * Math.PI / 36) + 30f * i / 36))), RawInputModifiers.LeftMouseButton), warp: true));
                var at = Stopwatch.GetTimestamp(); up(At(node + new SKPoint(140, 30)), MouseButton.Left, RawInputModifiers.None); w.Canvas.FinishWarp(true);
                var input = Stopwatch.GetElapsedTime(at).TotalMilliseconds; await Ready(w.Canvas);
                rows.Add(new { name = depth + (masked ? "-masked" : "-native"), mode = "end", inputMs = input, currentMs = Stopwatch.GetElapsedTime(at).TotalMilliseconds, hash = Front(w.Canvas) });
                s.MarkSaved("timed-warp.cmps", s.History.CurrentId); Assert.True(await (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", Private)!.Invoke(w, [s])!); Pump();
            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            foreach (var s in w.Sessions) { s.CancelWarp(); s.MarkSaved("timed-test.cmps", s.History.CurrentId); }
            w.Close();
            Pump();
            nativeProbe?.ReleaseReadback();
            nativeProbe = null;
        }
    }
}
#endif
