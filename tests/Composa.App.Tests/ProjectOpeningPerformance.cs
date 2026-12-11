#if CANVAS_PERFORMANCE
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class ProjectOpeningPerformance
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
    private static SKBitmap Frame(MainWindow window) => (SKBitmap)typeof(CanvasView)
        .GetField("viewCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Canvas)!;
    private static string Hash(SKBitmap bitmap) => Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));

    [AvaloniaFact]
    public async Task Replay()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_OPEN_PERF") is not { } output) return;
        Settings.Persist = false; Locale.Language = "en";
        var fixtures = Environment.GetEnvironmentVariable("COMPOSA_OPEN_FIXTURES")!;
        GpuAcceleration.Configure(filters: false, editor: false);
        var window = new MainWindow { Width = 1440, Height = 900 }; window.Show(); Pump();
        var rows = new List<object>();
        var names = Environment.GetEnvironmentVariable("COMPOSA_OPEN_FIRST") == "banner"
            ? new[] { "banner", "card" } : new[] { "card", "banner" };
        try
        {
            for (var pass = 0; pass < 5; pass++)
            foreach (var name in names)
            {
                LayerEffectsRenderer.ClearCache();
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var path = Path.GetFullPath(Path.Combine(fixtures, name + ".cmps"));
                var draw = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Rendered(long at) { if (window.Canvas.Session?.FilePath == path) draw.TrySetResult(at); }
                CanvasPerformanceTrace.CanvasDrawCompleted += Rendered;
                CanvasPerformanceTrace.Reset();
                var start = Stopwatch.GetTimestamp(); var last = start;
                double maxGap = 0, maxPump = 0;
                EditorSession? opened;
                double returnMs, loadMs, frameMs;
                try
                {
                    var load = window.OpenPath(path);
                    returnMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    while (!load.IsCompleted || !draw.Task.IsCompleted)
                    {
                        if (load.IsFaulted) await load;
                        if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(30)) throw new TimeoutException("Opening/first frame stalled");
                        await Task.Delay(2, TestContext.Current.CancellationToken);
                        var now = Stopwatch.GetTimestamp(); maxGap = Math.Max(maxGap, Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
                        var pump = Stopwatch.GetTimestamp(); Pump(); maxPump = Math.Max(maxPump, Stopwatch.GetElapsedTime(pump).TotalMilliseconds);
                        last = Stopwatch.GetTimestamp();
                    }
                    opened = await load; Assert.NotNull(opened);
                    loadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    frameMs = Stopwatch.GetElapsedTime(start, await draw.Task).TotalMilliseconds;
                }
                finally { CanvasPerformanceTrace.CanvasDrawCompleted -= Rendered; }
                var trace = CanvasPerformanceTrace.Snapshot();
                var firstHash = Hash(Frame(window));
                window.Canvas.InvalidateCanvas(); Pump();
                Assert.Equal(firstHash, Hash(Frame(window)));
                if (pass == 0)
                {
                    using var encoded = Frame(window).Encode(SKEncodedImageFormat.Png, 100);
                    File.WriteAllBytes(Path.ChangeExtension(output, null) + "-" + name + ".png", encoded.ToArray());
                }
                using var process = Process.GetCurrentProcess(); process.Refresh();
                rows.Add(new { name, pass, returnMs, loadMs, frameMs, maxGap, maxPump, frame = firstHash,
                    size = new { Frame(window).Width, Frame(window).Height }, depth = opened.Document.Depth.ToString(), profile = opened.Document.Profile.Name,
                    publicationMs = trace.Stages.FirstOrDefault(s => s.Name == "CMPS UI publication")?.Milliseconds,
                    privateBytes = process.PrivateMemorySize64, workingBytes = process.WorkingSet64, trace });
                var close = window.GetLogicalDescendants().OfType<MenuItem>().Single(m => Equals(m.Header, "Close Project"));
                close.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                for (var i = 0; window.Sessions.Contains(opened) && i < 100; i++) { Pump(); await Task.Delay(2, TestContext.Current.CancellationToken); }
                Assert.DoesNotContain(opened, window.Sessions); Pump();
            }
            File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); Pump(); }
    }
}
#endif
