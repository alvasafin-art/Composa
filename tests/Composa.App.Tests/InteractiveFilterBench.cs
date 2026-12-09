using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public class InteractiveFilterBench
{
    [AvaloniaFact]
    public async Task Motion_exact_4K_and_live_slider()
    {
        var output = Environment.GetEnvironmentVariable("COMPOSA_MOTION_EXACT_RESULTS");
        if (string.IsNullOrWhiteSpace(output)) return;
        var token = TestContext.Current.CancellationToken;
        GpuAcceleration.Configure(false, false);
        using var decoded = ImageFiles.Load(Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_PHOTO")!);
        using var rgb = Pixels.NewColor(3840, 2160);
        using (var canvas = new SKCanvas(rgb)) canvas.DrawImage(Pixels.ImageOf(decoded), new SKRect(0, 0, rgb.Width, rgb.Height));
        using var source = Pixels.ConvertWorking(rgb, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        var settings = new FilterSettings { Kind = FilterKind.MotionBlur, Angle = 37, Radius = 61, ClampEdges = true };
        var engine = new List<object>();
        var dialogSamples = new List<object>();
        string? expected = null;
        using (var warm = Pixels.NewWorkingColor(64, 48, ColorDepth.Sixteen, RgbProfile.DisplayP3))
        using (ImageFilters.Run(warm, settings).Result) { }
        for (var i = 0; i < 5; i++)
        {
#if CANVAS_PERFORMANCE
            CanvasPerformanceTrace.Reset();
#endif
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var clock = Stopwatch.StartNew();
            using var result = ImageFilters.Run(source, settings).Result;
            var ms = clock.Elapsed.TotalMilliseconds;
            var managedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
#if CANVAS_PERFORMANCE
            var stages = CanvasPerformanceTrace.Snapshot().Stages.Where(s => s.Name.StartsWith("Motion exact", StringComparison.Ordinal)).ToArray();
#else
            object? stages = null;
#endif
            var digest = Hash(result);
            expected ??= digest;
            Assert.Equal(expected, digest);
            engine.Add(new { ms, managedBytes, rasterBytes = (long)result.RowBytes * result.Height, stages, digest });
        }

        var applyFilter = typeof(MainWindow).GetMethod("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var setSlider = typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < 3; i++)
        {
            var (window, session) = Open(source, ColorDepth.Sixteen, RgbProfile.DisplayP3);
            try
            {
                var task = (Task)applyFilter.Invoke(window, [FilterKind.MotionBlur])!;
                Pump();
                var dialog = window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
                var fields = dialog.GetVisualDescendants().OfType<SliderField>().ToArray();
                setSlider.Invoke(fields.Single(f => f.Label == "Angle"), [37d]);
                var distance = fields.Single(f => f.Label == "Distance");
                var previous = session.ActiveLayer!.Pixels;
                var frames = new List<double>();
                var motion = Stopwatch.StartNew();
                for (var step = 1; step <= 38; step++)
                {
                    setSlider.Invoke(distance, [23d + step]);
                    await Task.Delay(9, token);
                    Pump();
                    var current = session.ActiveLayer!.Pixels;
                    if (current != null && !ReferenceEquals(previous, current))
                    { previous = current; frames.Add(motion.Elapsed.TotalMilliseconds); }
                }
                var apply = Stopwatch.StartNew();
                Accept(dialog);
                await task.WaitAsync(TimeSpan.FromSeconds(40), token);
                var ms = apply.Elapsed.TotalMilliseconds;
                var digest = Hash(session.ActiveLayer!.Pixels!);
                Assert.Equal(expected, digest);
                dialogSamples.Add(new { ms, frames, digest });
            }
            finally { Close(window, session); }
        }
        using var process = Process.GetCurrentProcess();
        var avx = System.Runtime.Intrinsics.X86.Avx.IsSupported;
        File.WriteAllText(output, JsonSerializer.Serialize(new { settings.Radius, settings.Angle, avx, engine, dialogSamples, process.PeakWorkingSet64 },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    [AvaloniaFact]
    public void Tool_stages_at_4K()
    {
        var output = Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_STAGES");
        if (string.IsNullOrWhiteSpace(output)) return;
        GpuAcceleration.Configure(false, false);
        using var decoded = ImageFiles.Load(Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_PHOTO")!);
        using var rgb = Pixels.NewColor(3840, 2160);
        using (var canvas = new SKCanvas(rgb)) canvas.DrawImage(Pixels.ImageOf(decoded), new SKRect(0, 0, rgb.Width, rgb.Height));
        using var source = Pixels.ConvertWorking(rgb, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        var doc = new Document(source.Width, source.Height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        doc.InsertAboveActive(Layer.Raster("Test", source));
        var session = new EditorSession(doc);
        var layer = session.ActiveLayer!;
        var mesh = WarpMesh.Create(4, 4);
        session.SetWarp(layer, mesh.WithPoint(12, mesh.Points[12] + new WarpPoint(.002, .002)));
        layer.Mask = Pixels.NewMask(layer.Pixels!.Width, layer.Pixels.Height, 181);
        layer.MaskFollowsWarp = true;
        var warp = session.BeginWarp();
        var appearance = typeof(Layer).GetMethod("WarpAppearanceForView", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var samples = new List<object>();
        foreach (var zoom in new[] { .25f, 1f })
        {
            using var target = Pixels.NewColor(1150, 700);
            var mapping = new RenderView(zoom, new SKPoint(1300, 730));
            for (var i = 1; i <= 9; i++)
            {
                var point = warp.Layer.WarpNodePosition(mesh.Points[12]) + new SKPoint(i * 4, i * 2 + zoom * 50);
                var geometry = Time(() => warp.MovePoint(12, point));
                var raster = Time(() => appearance.Invoke(warp.Layer, [zoom, true, null]));
                var composite = Time(() => session.RenderViewportFrame(target, target.Info.Rect, mapping, interactiveWarp: true));
                samples.Add(new { kind = "Warp", zoom, i, geometry, raster, composite });
            }
        }
        session.CancelWarp();
        var field = new LiquifyField(source.Width, source.Height);
        for (var i = 1; i <= 9; i++)
        {
            var x = 1870 + i * 8;
            var deformation = Time(() => field = field.Stroke(new(x, 1080), new(x + 8, 1084), LiquifyTool.Push, 650));
            foreach (var side in new[] { 1100, 0 })
            {
                SKBitmap result = null!;
                var raster = Time(() => result = field.Render(source, side));
                using (result)
                {
                    var convert = Time(() => { using var bitmap = Ui.ToAvaloniaBitmap(result, Math.Max(result.Width, result.Height)); });
                    samples.Add(new { kind = "Liquify", side, i, deformation, raster, convert });
                }
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(samples, new JsonSerializerOptions { WriteIndented = true }));

        static double Time(Action action)
        { var then = Stopwatch.GetTimestamp(); action(); return Stopwatch.GetElapsedTime(then).TotalMilliseconds; }
    }

    [AvaloniaFact]
    public async Task Pointer_trajectories()
    {
        var output = Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_RESULTS");
        if (string.IsNullOrWhiteSpace(output)) return;
        var token = TestContext.Current.CancellationToken;
        bool acceptance = Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_ACCEPTANCE") == "1";
        bool liquifyOnly = Environment.GetEnvironmentVariable("COMPOSA_LIQUIFY_APPLY_REPLAY") == "1";
        var repeats = liquifyOnly ? 8 : acceptance ? 4 : 2;
        GpuAcceleration.Configure(false, false);
        using var decoded = ImageFiles.Load(Environment.GetEnvironmentVariable("COMPOSA_INTERACTIVE_PHOTO")!);
        var cases = new List<object>();
        foreach (var depth in new[] { ColorDepth.Eight, ColorDepth.Sixteen })
        {
            if ((acceptance || liquifyOnly) && depth != ColorDepth.Sixteen) continue;
            var width = depth == ColorDepth.Eight ? 900 : 3840;
            int height = (int)(width * .5625);
            using var resized = Pixels.NewColor(width, height);
            using (var draw = new SKCanvas(resized)) draw.DrawImage(Pixels.ImageOf(decoded), new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
            var profile = depth == ColorDepth.Eight ? RgbProfile.Srgb : RgbProfile.DisplayP3;
            using var photo = Pixels.ConvertWorking(resized, depth, profile);
            for (var repeat = 0; repeat < repeats; repeat++)
            {
                foreach (var (kind, label, smart) in new[] { (FilterKind.CameraRaw, "Exposure", false), (FilterKind.CameraRaw, "Amount", true),
                    (FilterKind.GaussianBlur, "Radius", false), (FilterKind.MotionBlur, "Distance", false) })
                {
                    if (acceptance || liquifyOnly) continue;
                    // The reference's full 4K Motion Blur at the tested distance can monopolize this host.
                    // Keep that angle/distance for the RGB8 A/B and measure the other paths in both depths.
                    if (depth == ColorDepth.Sixteen && kind == FilterKind.MotionBlur) continue;
                    var (window, session) = Open(photo, depth, profile);
                    try
                    {
                        var task = (Task)typeof(MainWindow).GetMethod(smart ? "SmartFilter" : "Filter", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(window, smart ? [kind, null, null] : [kind])!;
                        Pump();
                        var modal = smart ? window.OwnedWindows.OfType<DialogWindow>().Single() : null;
                        Control dialog = modal ?? (Control)window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
                        Window inputWindow = modal ?? (Window)window;
                        if (smart)
                        {
                            var detail = dialog.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Tag, CameraRawGroup.Detail));
                            detail.IsExpanded = true;
                            Pump();
                            var amount = detail.GetVisualDescendants().OfType<SliderField>().First(f => f.Label == label);
                            amount.BringIntoView();
                            Pump();
                        }
                        var slider = dialog.GetVisualDescendants().OfType<SliderField>().First(f => f.Label == label);
                        await Wait(450);
                        var image = dialog.GetVisualDescendants().OfType<Image>().FirstOrDefault(i => i.Name is "CameraRawPreview" or "FilterLayerPreview" || i.Source is Bitmap);
                        object? Snapshot() => image == null ? session.ActiveLayer!.Pixels : image.Source;
                        var snapshots = new List<double>();
                        var offsets = new List<double>();
                        var input = new List<double>();
                        var last = Snapshot();
                        var start = slider.TranslatePoint(new Point(44, slider.Bounds.Height / 2), inputWindow)!.Value;
                        inputWindow.MouseDown(start, MouseButton.Left);
                        var watch = Stopwatch.StartNew();
                        var pointer = start;
                        for (var i = 0; i < 38; i++)
                        {
                            pointer = start + new Point(i * (kind == FilterKind.MotionBlur ? .55 : kind == FilterKind.GaussianBlur ? 1.25 : 4), 0);
                            var then = Stopwatch.GetTimestamp();
                            inputWindow.MouseMove(pointer, RawInputModifiers.LeftMouseButton);
                            Pump();
                            input.Add(Stopwatch.GetElapsedTime(then).TotalMilliseconds);
                            await Wait(9);
                            var next = Snapshot();
                            if (!ReferenceEquals(last, next) && next != null)
                            {
                                last = next;
                                snapshots.Add(watch.Elapsed.TotalMilliseconds);
                                offsets.Add(slider.Value);
                            }
                        }
                        inputWindow.MouseUp(pointer, MouseButton.Left);
                        var apply = Stopwatch.StartNew();
                        Accept(dialog);
                        await Finish(task);
                        Assert.True(slider.Value > 0 && session.History.Count > 0, $"{kind} value {slider.Value} did not commit.");
                        cases.Add(new { kind = kind.ToString(), label, smart, depth = depth.ToString(), repeat, snapshots, offsets, input,
                            dragMs = watch.Elapsed.TotalMilliseconds - apply.Elapsed.TotalMilliseconds, applyMs = apply.Elapsed.TotalMilliseconds,
                            value = slider.Value, hash = Hash(session.ActiveLayer!.Pixels!) });
                        Save();
                    }
                    finally { Close(window, session); }
                }
                foreach (var native in new[] { false, true })
                {
                    if (acceptance && !native) continue;
                    var (window, session) = Open(photo, depth, profile);
                    try
                    {
                        var task = (Task)typeof(MainWindow).GetMethod("Liquify", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
                        var dialog = window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "FilterWorkspace");
                        var liquify = window.ActiveLiquify!;
                        await Until(() => !liquify.IsRendering);
                        if (native)
                        {
                            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "100%")
                                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await Until(() => !liquify.IsRendering);
                        }
                        var slider = dialog.GetVisualDescendants().OfType<SliderField>().Single(f => f.Label == "Size");
                        typeof(SliderField).GetMethod("SetFromUser", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(slider, [650d]);
                        var start = new SKPoint(photo.Width / 2, photo.Height / 2);
                        Point At(SKPoint point) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(session.ActiveLayer!.Matrix.MapPoint(point)), window)!.Value;
                        window.MouseDown(At(start), MouseButton.Left);
                        var last = session.ActiveLayer!.Pixels;
                        var frames = new List<double>(); var input = new List<double>();
                        var watch = Stopwatch.StartNew();
                        for (var i = 1; i <= 18; i++)
                        {
                            var then = Stopwatch.GetTimestamp();
                            window.MouseMove(At(start + new SKPoint(i * 5, i * 2)), RawInputModifiers.LeftMouseButton);
                            Pump();
                            input.Add(Stopwatch.GetElapsedTime(then).TotalMilliseconds);
                            await Wait(9);
                            var next = session.ActiveLayer!.Pixels;
                            if (next != null && !ReferenceEquals(last, next)) { last = next; frames.Add(watch.Elapsed.TotalMilliseconds); }
                        }
                        window.MouseUp(At(start + new SKPoint(90, 36)), MouseButton.Left);
                        var release = Stopwatch.StartNew();
                        var immediate = (acceptance || liquifyOnly) && repeat % 4 >= 2;
                        if (!immediate) await Until(() => !liquify.IsRendering);
                        double? releaseMs = immediate ? null : release.Elapsed.TotalMilliseconds;
#if CANVAS_PERFORMANCE
                        CanvasPerformanceTrace.Reset();
#endif
                        var apply = Stopwatch.StartNew();
                        Accept(dialog);
                        if (liquifyOnly) await task.WaitAsync(TimeSpan.FromSeconds(30), token);
                        else await Finish(task);
                        var applyMs = apply.Elapsed.TotalMilliseconds;
                        if (liquifyOnly) Pump();
                        var applyAndFrameMs = apply.Elapsed.TotalMilliseconds;
#if CANVAS_PERFORMANCE
                        var stages = CanvasPerformanceTrace.Snapshot().Stages.Where(s => s.Name.StartsWith("Liquify Apply", StringComparison.Ordinal)
                            || liquifyOnly && (s.Name.StartsWith("canvas", StringComparison.Ordinal) || s.Name.Contains("layer update", StringComparison.Ordinal) || s.Name.StartsWith("Layers panel", StringComparison.Ordinal))).ToArray();
#else
                        object? stages = null;
#endif
                        cases.Add(new { kind = "Liquify", native, depth = depth.ToString(), repeat, frames, input,
                            releaseMs, immediate, applyMs, applyAndFrameMs, stages, hash = Hash(session.ActiveLayer!.Pixels!) });
                        Save();
                    }
                    finally { Close(window, session); }

                    if (liquifyOnly) continue;

                    (window, session) = Open(photo, depth, profile);
                    try
                    {
                        var layer = session.ActiveLayer!;
                        var mesh = WarpMesh.Create(4, 4);
                        session.SetWarp(layer, mesh.WithPoint(12, mesh.Points[12] + new WarpPoint(.002, .002)));
                        layer.Mask = Pixels.NewMask(layer.Pixels!.Width, layer.Pixels.Height, 181);
                        layer.MaskFollowsWarp = true;
                        window.Canvas.StartWarp();
                        window.Canvas.Fit();
                        if (native) window.Canvas.ZoomTo(1);
                        Pump();
                        var warp = session.WarpEdit!;
                        var centre = warp.Layer.WarpNodePosition(warp.Mesh.Points[12]);
                        Point At(SKPoint point) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(point), window)!.Value;
                        window.MouseDown(At(centre), MouseButton.Left);
                        var times = new List<double>(); var preparation = new List<double>();
                        for (var i = 1; i <= 10; i++)
                        {
                            var then = Stopwatch.StartNew();
                            window.MouseMove(At(centre + new SKPoint(i * 3, i * 2)), RawInputModifiers.LeftMouseButton);
                            preparation.Add(then.Elapsed.TotalMilliseconds);
                            Pump();
                            times.Add(then.Elapsed.TotalMilliseconds);
                        }
                        var release = Stopwatch.StartNew();
                        window.MouseUp(At(centre + new SKPoint(30, 20)), MouseButton.Left);
                        Pump();
                        var releaseMs = release.Elapsed.TotalMilliseconds;
                        var apply = Stopwatch.StartNew();
                        window.Canvas.FinishWarp(keep: true);
                        Pump();
                        var applyMs = apply.Elapsed.TotalMilliseconds;
                        using var exact = session.Flatten();
                        cases.Add(new { kind = "Warp", native, depth = depth.ToString(), repeat, times, preparation,
                            releaseMs, applyMs, hash = Hash(exact) });
                        Save();
                    }
                    finally { Close(window, session); }
                }
            }
        }
        void Save() => File.WriteAllText(output, JsonSerializer.Serialize(cases, new JsonSerializerOptions { WriteIndented = true }));

        async Task Wait(int ms) { await Task.Delay(ms, token); Pump(); }
        async Task Until(Func<bool> predicate)
        {
            var until = Stopwatch.StartNew();
            while (!predicate() && until.Elapsed < TimeSpan.FromSeconds(30)) await Wait(5);
            Assert.True(predicate());
        }
        async Task Finish(Task task) { await Until(() => task.IsCompleted); await task; }
    }

    private static (MainWindow, EditorSession) Open(SKBitmap photo, ColorDepth depth, RgbProfile profile)
    {
        var doc = new Document(photo.Width, photo.Height) { Depth = depth, Profile = profile };
        doc.InsertAboveActive(Layer.Raster("Photo", photo));
        var session = new EditorSession(doc);
        var window = new MainWindow { Width = 1280, Height = 820 };
        window.Show(); window.AddSession(session); Pump();
        return (window, session);
    }

    private static void Close(MainWindow window, EditorSession session)
    {
        foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
        session.CancelWarp();
        session.MarkSaved("filter-replay.cmps", session.History.CurrentId);
        window.Close(); Pump();
    }

    private static void Accept(Control dialog) => dialog.GetVisualDescendants().OfType<Button>()
        .Single(b => dialog is DialogWindow ? b.IsDefault : b.Content is "Apply" or "OK")
        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string Hash(SKBitmap bitmap) => Convert.ToHexString(SHA256.HashData(bitmap.GetPixelSpan()));

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
