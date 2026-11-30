using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class GeometryHarmonizeUiTests
{
    [AvaloniaFact]
    public async Task Geometric_harmonize_from_the_menu_edits_shadows_and_reopens_both_lighting_scenes()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_GEOMETRIC_HARMONIZE_QA") is not { } qa ||
            !File.Exists(Path.Combine(qa, "inputs", "indoor-sun-original-harmonize.cmps"))) return;
        var analyzer = new MoGeDepth(Path.Combine(qa, "cache-" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1400, Height = 865 };
        window.Show();
        try
        {
            foreach (var scene in new[] { "indoor-sun", "indoor-diffuse" })
            {
                var dir = Path.Combine(qa, "comparisons");
                var oldPath = Path.Combine(qa, "inputs", scene + "-original-harmonize.cmps");
                var output = Path.Combine(qa, scene + " · geometry harmonize.cmps");
                var owner = (await window.OpenPath(oldPath))!;
                var doc = owner.Document;
                Assert.Equal(4, doc.Layers.Count);
                using var original = owner.Flatten();
                Save(original, dir, scene + "-stock");
                var caster = doc.Layers[1];
                owner.Apply("Use the original receiver and subject", () =>
                {
                    doc.Layers.RemoveRange(2, 2);
                    caster.Visible = true;
                    doc.SetActive(caster.Id);
                });
                owner.InvalidateAll();
                owner.NotifyLayersChanged();
                owner.ChangeColorDepth(ColorDepth.Sixteen);
                owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
                using var before = owner.Flatten();
                Save(before, dir, scene + "-before");

                Menu(window, "Geometric Harmonize…");
                var draft = window.StartGeometricHarmonize()!;
                Assert.NotNull(draft);
                Assert.True(await window.WaitGeometricHarmonize());
                var analysisMs = 0d;
                var suggested = false;
                if (scene == "indoor-sun")
                {
                    var watch = Stopwatch.StartNew();
                    var input = draft.CaptureReceiver();
                    var map = await input.Analyze(analyzer, CancellationToken.None);
                    suggested = new SKPoint[] { new(442, 464), new(535, 355), new(241, 359), new(540, 420),
                        new(600, 310), new(220, 317), new(360, 380) }.Any(point => draft.SuggestSurface(input, map, point));
                    Assert.Equal(1, analyzer.InferenceCount);
                    analysisMs = watch.Elapsed.TotalMilliseconds;
                }

                Press(window, "HarmonizePlane");
                var corners = scene == "indoor-sun"
                    ? new SKPoint[] { new(157, 161), new(746, 211), new(762, 563), new(14, 401) }
                    : [new(135, 157), new(645, 157), new(756, 562), new(10, 562)];
                foreach (var point in corners) Tap(window, point);
                Assert.True(await window.WaitGeometricHarmonize());
                Assert.InRange(SKPoint.Distance(draft.Settings.Plane.BottomLeft, corners[3]), 0, 1f);
                var coverage = window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "HarmonizeCoverage");
                Assert.Equal("Within face and layer mask", coverage.SelectedItem);
                if (scene == "indoor-diffuse")
                {
                    coverage.SelectedIndex = (int)ShadowReceiver.Continuous;
                    Assert.Equal(ShadowReceiver.Continuous, draft.Settings.Coverage);
                    Assert.Equal("Continuous plane", coverage.SelectedItem);
                }
                draft.Set(draft.Settings with
                {
                    First = new(368, 437), Second = new(399, 437),
                    Contact = new(.69f, 4, 0xff28190d),
                    Cast = scene == "indoor-sun" ? new(.58f, 5, 0xff322417) : new(.22f, 25, 0xff3c301f)
                });
                Press(window, "HarmonizeEnd");
                var start = new SKPoint(425, 453);
                var end = scene == "indoor-sun" ? new SKPoint(541, 477) : new SKPoint(424, 466);
                var inferencesBefore = analyzer.InferenceCount;
                var samples = new List<double>();
                window.MouseDown(Screen(window, start), MouseButton.Left);
                for (var i = 1; i <= 12; i++)
                {
                    var step = start + new SKPoint((end.X - start.X) * i / 12, (end.Y - start.Y) * i / 12);
                    var timestamp = Stopwatch.GetTimestamp();
                    window.MouseMove(Screen(window, step), RawInputModifiers.LeftMouseButton);
                    Assert.True(await window.WaitGeometricHarmonize());
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    samples.Add(Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);
                }
                window.MouseUp(Screen(window, end), MouseButton.Left);
                Assert.True(await window.WaitGeometricHarmonize());
                var handleErrorPx = SKPoint.Distance(draft.Settings.End, end);
                Assert.InRange(handleErrorPx, 0, 1.2f);
                Assert.Equal(inferencesBefore, analyzer.InferenceCount);

                Assert.True(Screenshots.Save(window, "stage7-" + scene + "-properties"));
                var linked = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Linked Draft");
                linked.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(() => window.Sessions.Count == 2);
                var recipe = draft.Settings;
                Press(window, "HarmonizeBefore");
                Assert.True(await window.WaitGeometricHarmonize());
                Assert.Equal(recipe, draft.Settings);
                Press(window, "HarmonizeBefore");
                Assert.True(await window.WaitGeometricHarmonize());
                var apply = Stopwatch.StartNew();
                Press(window, "HarmonizeApply");
                await WaitUntil(() => window.Sessions.Count == 1 && owner.Document.Find(caster.Id)?.GeometryHarmonize != null);
                var applyMs = apply.Elapsed.TotalMilliseconds;
                Assert.Equal(recipe, owner.Document.Find(caster.Id)!.GeometryHarmonize);
                Assert.Equal(2, owner.Document.Layers.Count(l => l.ShadowOwner == caster.Id));
                owner.Undo();
                Assert.Null(owner.Document.Find(caster.Id)!.GeometryHarmonize);
                owner.Redo();
                Assert.NotNull(owner.Document.Find(caster.Id)!.GeometryHarmonize);
                using var final = owner.Flatten();
                Save(final, dir, scene + "-geometric");
                var changedOutsideObject = 0;
                var preservedObjectInterior = 0;
                using var matte = DocumentRenderer.RenderLayers(owner.Document, [owner.Document.Find(caster.Id)!], owner.Document.Bounds);
                for (var y = 220; y <= 530; y++)
                for (var x = 312; x <= 620; x++)
                {
                    var p = before.GetPixel(x, y);
                    var q = final.GetPixel(x, y);
                    var alpha = matte.GetPixel(x, y).Alpha;
                    if (alpha >= 250 && p == q) preservedObjectInterior++;
                    if (alpha == 0 && p.Red - q.Red > 3) changedOutsideObject++;
                }
                Assert.True(preservedObjectInterior > 3500, $"Only {preservedObjectInterior}px kept exactly the same opaque color.");
                Assert.True(changedOutsideObject > 150, $"Cast only changes {changedOutsideObject}px.");
                Assert.Null(await window.SaveTo(owner, output));
                Menu(window, "Close Project");
                await WaitUntil(() => !window.Sessions.Contains(owner));
                var reopened = (await window.OpenPath(output))!;
                Assert.Equal(RgbProfile.DisplayP3, reopened.Document.Profile);
                Assert.Equal(ColorDepth.Sixteen, reopened.Document.Depth);
                var edit = window.StartGeometricHarmonize()!;
                Assert.Equal(recipe, edit.Settings);
                Press(window, "HarmonizeCancel");
                await WaitUntil(() => window.Canvas.IsDragging == false);
                reopened.MarkEmbeddedSaved();
                Menu(window, "Close Project");
                await WaitUntil(() => !window.Sessions.Contains(reopened));
                File.WriteAllText(Path.Combine(qa, scene + ".json"), JsonSerializer.Serialize(new
                {
                    analysisMs, suggested, applyMs, handleErrorPx, preservedObjectInterior, changedOutsideObject,
                    samples, p95InputPreviewMs = samples.Order().ElementAt((int)Math.Ceiling(samples.Count * .95) - 1),
                    inferencesBefore, inferencesAfter = analyzer.InferenceCount, output, controls = recipe,
                    host = "Windows Avalonia headless / Skia"
                }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            }
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "HarmonizeCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var session in window.Sessions) session.MarkEmbeddedSaved();
            window.Close();
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(8);
        Assert.True(condition());
    }

    private static void Save(SKBitmap bitmap, string dir, string name) =>
        ImageFiles.Save(bitmap, Path.Combine(dir, name + ".png"), ExportFormat.Png);

    private static Point Screen(MainWindow window, SKPoint point) =>
        window.Canvas.TranslatePoint(window.Canvas.ToScreen(point), window)!.Value;

    private static void Tap(MainWindow window, SKPoint point)
    {
        var at = Screen(window, point);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(MainWindow window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var button = window.GetVisualDescendants().OfType<Button>().Single(control => control.Name == name);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Menu(MainWindow window, string header)
    {
        var menu = window.GetVisualDescendants().OfType<Menu>().Single();
        Find(menu.Items).First(item => item.Header?.ToString() == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        return;

        static IEnumerable<MenuItem> Find(IEnumerable<object> items)
        {
            foreach (var item in items.OfType<MenuItem>())
            {
                yield return item;
                foreach (var child in Find(item.Items)) yield return child;
            }
        }
    }
}
