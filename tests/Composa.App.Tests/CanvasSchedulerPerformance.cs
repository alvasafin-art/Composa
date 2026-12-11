#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.IO;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class CanvasSchedulerPerformance
{
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static readonly FieldInfo Cache = typeof(CanvasView).GetField("viewCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static bool Pending(CanvasView view) => typeof(CanvasView).GetProperty("FramePending", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view) is true;
    private static string Hash(CanvasView view)
    {
        var bitmap = (SKBitmap)Cache.GetValue(view)!;
        var key = ((float, SKPoint, int, int))typeof(CanvasView).GetField("viewKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var y = 0; y < key.Item4; y++) hash.AppendData(bitmap.GetPixelSpan().Slice(y * bitmap.RowBytes, key.Item3 * 4));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static double? Age(CanvasView view) => typeof(CanvasView).GetProperty("DisplayedFrameAgeMs", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view) as double?;
    private static long? Shown(CanvasView view) => typeof(CanvasView).GetProperty("DisplayedFrameVersion", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view) as long?;
    private static double settlePumpMs;
    private static async Task<double> Settle(CanvasView view, long started)
    {
        settlePumpMs = 0;
        do { var at = Stopwatch.GetTimestamp(); Pump(); settlePumpMs = Math.Max(settlePumpMs, Stopwatch.GetElapsedTime(at).TotalMilliseconds);
            if (!Pending(view)) break; await Task.Delay(1); if (Stopwatch.GetElapsedTime(started).TotalSeconds > 90) throw new TimeoutException(); } while (true);
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    [AvaloniaFact]
    public async Task Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCHEDULER_PERF") is not { } output) return;
        using var clock = new CanvasPerformanceClock();
        Settings.Persist = false; Locale.Language = "en"; GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 1440, Height = 900 }; window.Show(); Pump();
        var rows = new List<object>();
        DispatcherTimer? pulse = null;
        try
        {
            foreach (var name in new[] { "card", "banner", "photo" })
            {
                var s = new EditorSession(ProjectFile.Load(Path.Combine(Environment.GetEnvironmentVariable("COMPOSA_SCHEDULER_FIXTURES")!, name + ".cmps")));
                var jobs = 0; var hook = typeof(CanvasView).GetProperty("BeforeFrameRender", BindingFlags.Instance | BindingFlags.NonPublic);
                hook?.SetValue(window.Canvas, (Action)(() => Interlocked.Increment(ref jobs))); CanvasPerformanceTrace.Reset();
                var pulseGaps = new List<double>(); var previousPulse = Stopwatch.GetTimestamp();
                pulse = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(4) };
                pulse.Tick += (_, _) => { var now = Stopwatch.GetTimestamp(); pulseGaps.Add(Stopwatch.GetElapsedTime(previousPulse, now).TotalMilliseconds); previousPulse = now; };
                pulse.Start();
                var openedAt = Stopwatch.GetTimestamp(); window.AddSession(s); window.Canvas.Fit(); var openInputMs = Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                var firstUi = Stopwatch.GetTimestamp(); Pump(); var firstUiMs = Stopwatch.GetElapsedTime(firstUi).TotalMilliseconds;
                var firstCurrentMs = await Settle(window.Canvas, openedAt);
                rows.Add(new { name, mode = "first", inputMs = openInputMs, uiMs = Math.Max(firstUiMs, settlePumpMs), currentMs = firstCurrentMs, jobs, trace = CanvasPerformanceTrace.Snapshot(), hash = Hash(window.Canvas) });
                hook?.SetValue(window.Canvas, null);
                await Task.Delay(10);
                var layer = s.ActiveLayer ?? s.Document.AllLayers().Last(); s.SelectLayer(layer.Id);
                for (var i = 0; i < 12; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    s.Apply("Scheduler probe", () => layer.Opacity = i % 2 == 0 ? .63 : .91); s.InvalidateAll();
                    var inputMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var pump = Stopwatch.GetTimestamp(); Pump(); var uiMs = Stopwatch.GetElapsedTime(pump).TotalMilliseconds;
                    var currentMs = await Settle(window.Canvas, start);
                    uiMs = Math.Max(uiMs, settlePumpMs);
                    rows.Add(new { name, mode = "isolated", i, inputMs, uiMs, currentMs, ageMs = Age(window.Canvas), hash = Hash(window.Canvas) });
                    await Task.Delay(10);
                }
                var gaps = new List<double>(); var inputs = new List<double>(); var pumps = new List<double>(); var ages = new List<double>(); var presented = new HashSet<long>(); var seen = new HashSet<string>();
                var burst = Stopwatch.GetTimestamp(); var previous = burst;
                for (var i = 0; i < 48; i++)
                {
                    var now = Stopwatch.GetTimestamp(); gaps.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds); previous = now;
                    var start = Stopwatch.GetTimestamp();
                    s.Apply("Scheduler burst", () => layer.Opacity = .40 + i / 100d); s.InvalidateAll();
                    inputs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds); var pumpAt = Stopwatch.GetTimestamp(); Pump(); pumps.Add(Stopwatch.GetElapsedTime(pumpAt).TotalMilliseconds);
                    if (Cache.GetValue(window.Canvas) != null) seen.Add(Hash(window.Canvas));
                    ages.Add(Age(window.Canvas) ?? Stopwatch.GetElapsedTime(start).TotalMilliseconds); presented.Add(Shown(window.Canvas) ?? i);
                    await Task.Delay(8);
                }
                var tail = Stopwatch.GetTimestamp(); var tailMs = await Settle(window.Canvas, tail);
                rows.Add(new { name, mode = "burst", durationMs = Stopwatch.GetElapsedTime(burst).TotalMilliseconds, tailMs, gaps, inputs, pumps, ages, uniquePublishedPixelHashes = seen.Count, uniquePresentedVersions = presented.Count, hash = Hash(window.Canvas) });
                s.Undo(); await Settle(window.Canvas, Stopwatch.GetTimestamp()); rows.Add(new { name, mode = "undo", hash = Hash(window.Canvas) });
                s.Redo(); await Settle(window.Canvas, Stopwatch.GetTimestamp()); rows.Add(new { name, mode = "redo", hash = Hash(window.Canvas) });
                foreach (var factor in new[] { .33, .65, 1.0 })
                {
                    var start = Stopwatch.GetTimestamp(); window.Canvas.ZoomTo(factor);
                    var inputMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var pump = Stopwatch.GetTimestamp(); Pump(); var uiMs = Stopwatch.GetElapsedTime(pump).TotalMilliseconds;
                    var currentMs = await Settle(window.Canvas, start);
                    uiMs = Math.Max(uiMs, settlePumpMs);
                    rows.Add(new { name, mode = "zoom", factor, inputMs, uiMs, currentMs, ageMs = Age(window.Canvas), hash = Hash(window.Canvas) });
                    await Task.Delay(10);
                }
                // A cold effect cache exercises the expensive general compositor after
                // inspector/selection geometry is warm, independently of file decoding.
                LayerEffectsRenderer.ClearCache();
                var coldAt = Stopwatch.GetTimestamp(); s.InvalidateAll();
                var coldInputMs = Stopwatch.GetElapsedTime(coldAt).TotalMilliseconds;
                var coldPumpAt = Stopwatch.GetTimestamp(); Pump(); var coldPumpMs = Stopwatch.GetElapsedTime(coldPumpAt).TotalMilliseconds;
                var coldMs = await Settle(window.Canvas, coldAt);
                rows.Add(new { name, mode = "cold", inputMs = coldInputMs, uiMs = Math.Max(coldPumpMs, settlePumpMs), currentMs = coldMs, hash = Hash(window.Canvas) });
                await Task.Delay(10); pulse.Stop(); rows.Add(new { name, mode = "uiPulse", gaps = pulseGaps });
            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { pulse?.Stop(); window.Close(); Pump(); }
    }
}
#endif
