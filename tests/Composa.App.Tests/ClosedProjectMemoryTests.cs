#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class ClosedProjectMemoryTests
{
    private sealed record Probe(WeakReference<EditorSession> Session, WeakReference<Layer>[] Layers, WeakReference<SKBitmap>[] Pixels, string Hash);
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Probe OpenEditClose(MainWindow window, string path, bool paint)
    {
        var session = new EditorSession(ProjectFile.Load(path)); window.AddSession(session); window.Canvas.Fit(); Pump();
        var initial = session.Document.AllLayers().ToArray();
        var retouch = initial.Last(l => l.Pixels != null); session.SelectLayer(retouch.Id);
        if (paint)
        {
            window.SelectTool(Tool.Brush); session.Brush = new() { Size = 52, Opacity = .27 }; Pump();
            for (var i = 0; i < 30; i++)
            {
                var point = retouch.Matrix.MapPoint(100 + i * 21, 100 + i * 13);
                Assert.True(session.BeginStroke(point, out _)); session.ContinueStroke(point + new SKPoint(12, 7)); session.EndStroke(); Pump();
            }
            for (var i = 0; i < 10; i++) session.Undo();
            for (var i = 0; i < 10; i++) session.Redo(); Pump();
        }
        var current = session.Document.AllLayers().ToArray();
        var all = initial.Concat(current).Distinct(ReferenceEqualityComparer.Instance).Cast<Layer>().ToArray();
        var probe = new Probe(new(session), all.Select(l => new WeakReference<Layer>(l)).ToArray(),
            all.Where(l => l.Pixels != null).Select(l => new WeakReference<SKBitmap>(l.Pixels!)).ToArray(),
            string.Join("/", current.Where(l => l.Pixels != null).Select(l => Convert.ToHexString(SHA256.HashData(l.Pixels!.GetPixelSpan())))));
        session.MarkSaved(path, session.History.CurrentId);
        var close = (Task<bool>)typeof(MainWindow).GetMethod("CloseSession", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [session])!;
        Assert.True(close.IsCompletedSuccessfully); Assert.True(close.Result); Assert.Empty(window.Sessions); Pump();
        return probe;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object State(Probe probe, string phase) => new { phase, session = probe.Session.TryGetTarget(out _),
        layers = probe.Layers.Select(l => l.TryGetTarget(out _)).ToArray(), pixels = probe.Pixels.Select(p => p.TryGetTarget(out _)).ToArray(),
        hash = probe.Hash, mapped = CanvasPerformanceTrace.Mapped, managed = GC.GetTotalMemory(false), workingSet = Process.GetCurrentProcess().WorkingSet64 };

    [AvaloniaFact]
    public async Task Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_CLOSE_PERF") is not { } output) return;
        Settings.Persist = false; Locale.Language = "en"; GpuAcceleration.Configure(filters: false, editor: false);
        var path = Path.Combine(Environment.GetEnvironmentVariable("COMPOSA_CLOSE_FIXTURES")!, "photo.cmps");
        var window = new MainWindow { Width = 1440, Height = 900 }; window.Show(); Pump();
        var rows = new List<object>();
        try
        {
            var paint = Environment.GetEnvironmentVariable("COMPOSA_CLOSE_PAINT") == "1";
            string? previous = null;
            for (var cycle = 0; cycle < 2; cycle++)
            {
                var probe = OpenEditClose(window, path, paint);
                if (previous != null) Assert.Equal(previous, probe.Hash); previous = probe.Hash;
                rows.Add(State(probe, $"{cycle}: closed"));
                await Task.Delay(int.TryParse(Environment.GetEnvironmentVariable("COMPOSA_CLOSE_DELAY_MS"), out var delay) ? delay : 30000); Pump();
                rows.Add(State(probe, $"{cycle}: idle before diagnostic GC"));
                for (var pass = 0; pass < 3; pass++)
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Pump(); await Task.Delay(30); Pump();
                    rows.Add(State(probe, $"{cycle}: diagnostic GC {pass}"));
                }

            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            if (Environment.GetEnvironmentVariable("COMPOSA_CLOSE_HOLD") is { } marker)
            { File.WriteAllText(marker, Environment.ProcessId.ToString()); await Task.Delay(TimeSpan.FromMinutes(2)); }
        }
        finally { window.Close(); Pump(); }
    }

}
#endif
