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
using Composa.App.Controls;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class SceneCameraUiTests
{
    private static string? Evidence => Environment.GetEnvironmentVariable("COMPOSA_SCENE_CAMERA_QA");
    private static string PathFor(string file) => Path.Combine(Evidence!, file);
    private static string Input(string file) => PathFor(Path.Combine("inputs", file));

    [AvaloniaFact]
    public async Task Selected_chair_camera_keeps_the_title_and_independent_pixels_and_exposes_missing_areas()
    {
        if (Evidence == null) return;
        var analyzer = new MoGeDepth(PathFor("native-cache-" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1400, Height = 900 };
        try
        {
            window.Show();
            var owner = (await window.OpenPath(Input("room-chair.png")))!;
            owner.ChangeColorDepth(ColorDepth.Sixteen);
            owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
            var caption = owner.AddText(new(42, 77), new TextStyle { Text = "Île d’Orléans", FontFamily = "Arial", Size = 48, Bold = true, Color = 0xfff8fbff });
            using var baseline = owner.Flatten();
            Save(baseline, "room-camera-before.png");
            using var gray = SKBitmap.Decode(Input("chair-mask.png"));
            var select = Pixels.NewMask(gray.Width, gray.Height);
            using (var canvas = new SKCanvas(select))
            using (var filter = SKColorFilter.CreateLumaColor())
            using (var paint = new SKPaint { ColorFilter = filter })
                canvas.DrawImage(Pixels.ImageOf(gray), 0, 0, paint);
            owner.PreviewSelection(select);
            var clock = Stopwatch.StartNew();
            Menu(window, "Change Viewpoint…");
            var draft = window.StartSceneCamera(analyze: false)!;
            Assert.True(draft.Settings.SelectedPixels);
            Assert.True(await window.WaitForSceneCameraAnalysis());
            Assert.True(await window.WaitForSceneCameraPreview());
            var analyzedMs = clock.Elapsed.TotalMilliseconds;
            Assert.Equal(1, analyzer.InferenceCount);
            var original = draft.Settings;
            SetTarget(window, SceneCameraTarget.Background);
            Press(window, "CameraAnchor");
            Tap(window, new SKPoint(780, 398));
            Assert.NotEqual(original.Background.Anchor, draft.Settings.Background.Anchor);
            Press(window, "CameraMoveMode");
            var zoomBefore = window.Canvas.Zoom;
            var motionBeforeZoom = draft.Settings.Background;
            window.MouseWheel(Screen(window, new(600, 365)), new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(zoomBefore, window.Canvas.Zoom);
            Assert.Equal(motionBeforeZoom, draft.Settings.Background);
            window.Canvas.Fit();
            var samples = await Drag(window, new(625, 430), new(439, 456), 9);
            Assert.Equal(1, analyzer.InferenceCount);
            Assert.Equal(original.Subject, draft.Settings.Subject);
            var bgMissing = window.CameraMissingFraction;
            Assert.True(bgMissing > .015);
            Assert.True(Screenshots.Save(window, "stage6-room-background"));
            var backgroundOnly = draft.Effect;
            var image = Render(draft.Source, backgroundOnly, "room-camera-background.png", "room-camera-background-mask.png");
            using (image)
            {
                var chairCore = new SKRectI(855, 610, 885, 635);
                Assert.Equal(0, CountDifferences(baseline, image, chairCore, select));
            }
            Press(window, "CameraReduce");
            Assert.True(await window.WaitForSceneCameraPreview());
            var reduced = window.CameraMissingFraction;
            Assert.True(reduced < bgMissing);
            Press(window, "CameraReset");
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.True(draft.Settings.Background.IsIdentity);
            Assert.Equal(0, window.CameraMissingFraction);

            SetTarget(window, SceneCameraTarget.Subject);
            Press(window, "CameraAnchor");
            Tap(window, new SKPoint(855, 650));
            var fixedBackground = draft.Settings.Background;
            var spinning = await Drag(window, new(863, 616), new(1037, 596), 8);
            Assert.Equal(fixedBackground, draft.Settings.Background);
            var objectMissing = window.CameraMissingFraction;
            Assert.True(objectMissing > .0005, $"Chair missing area {objectMissing}");
            using var noFill = Render(draft.Source, draft.Effect, "room-camera-chair.png", "room-camera-chair-mask.png");
            var photoStill = CountDifferences(baseline, noFill, new(30, 28, 355, 195));
            Assert.Equal(0, photoStill);

            Press(window, "CameraToolbarBefore");
            Assert.Equal("After", FindButton(window, "CameraToolbarBefore").Content);
            Press(window, "CameraToolbarBefore");
            Assert.True(await window.WaitForSceneCameraPreview());
            var guideSection = window.GetVisualDescendants().OfType<Expander>().Single(item => item.Header?.ToString() == "Refine the source camera");
            guideSection.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Press(window, "CameraHorizon");
            Tap(window, new(230, 330));
            Tap(window, new(1050, 324));
            Assert.NotNull(draft.Settings.Subject.Calibration.Horizon);
            Assert.True(Screenshots.Save(window, "stage6-room-calibration"));
            Press(window, "CameraOrbitMode");
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.True(Screenshots.Save(window, "stage6-room-chair"));
            var withGuides = draft.Settings;
            Assert.True(await window.ImportSceneCameraFill(Input("room-chair.png")));
            Assert.True(await window.WaitForSceneCameraPreview());
            var fillMissing = window.CameraMissingFraction;
            Assert.InRange(fillMissing, 0, .00001);
            var beforeApply = owner.History.CurrentId;
            Press(window, "CameraApply");
            Assert.Equal("Change Viewpoint", owner.History.UndoName);
            Assert.NotEqual(beforeApply, owner.History.CurrentId);
            var saved = owner.Document.SceneCamera!;
            Assert.Equal(withGuides, saved.Settings);
            var project = PathFor("Room · chair camera and fill.cmps");
            Assert.Null(await window.SaveTo(owner, project));
            using var full = owner.Flatten();
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(full));
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(full));
            Save(full, "room-camera-final.png");
            Assert.Equal(0, CountDifferences(baseline, full, new(30, 28, 355, 195)));
            owner.Undo();
            Assert.Null(owner.Document.SceneCamera);
            owner.Redo();
            Assert.Equal(saved.Settings, owner.Document.SceneCamera!.Settings);
            Menu(window, "Close Project");
            Assert.DoesNotContain(owner, window.Sessions);
            var reopened = (await window.OpenPath(project))!;
            var reopenDraft = window.StartSceneCamera(analyze: false)!;
            Assert.Equal(saved.Settings, reopenDraft.Settings);
            Assert.True(await window.AnalyzeSceneCamera());
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.Equal(1, analyzer.InferenceCount);
            Assert.Equal(caption.Text, reopened.Document.Find(caption.Id)!.Text);
            Assert.NotNull(reopenDraft.Fill);
            Assert.NotNull(reopenDraft.Cutout);
            window.Width = 1024;
            window.Height = 660;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window, "stage6-room-compact"));
            Press(window, "CameraCancel");
            Assert.False(reopened.IsModified);

            Write("native-room.json", new { analyzedMs, bgMissing, reduced, objectMissing, fillMissing, photoStill,
                dragMs = samples, orbitMs = spinning, dragP95 = P95(samples), orbitP95 = P95(spinning),
                inferences = analyzer.InferenceCount, dimensions = new[] { full.Width, full.Height }, project });
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(item => item.Name == "CameraCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var open in window.Sessions) open.MarkEmbeddedSaved();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Independent_object_keeps_its_mockup_and_preserves_alpha_on_a_clear_canvas()
    {
        if (Evidence == null) return;
        var analyzer = new MoGeDepth(PathFor("native-layered-cache-" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1270, Height = 820 };
        try
        {
            window.Show();
            var owner = (await window.OpenPath(Input("room-rgb.png")))!;
            var backdrop = owner.ActiveLayer!;
            var raster = ImageFiles.Load(Input("mug-cutout.png"), preserveProfile: true);
            var mug = owner.AddImageLayer("Mug · independent object", raster, fit: false);
            mug.Transform = new LayerTransform { X = 746, Y = 356, Width = 430, Height = 440 };
            owner.InvalidateAll();
            var artwork = owner.AddText(new(820, 568), new TextStyle { Text = "No. 6", Color = 0xfff4d58c, Size = 42, Bold = true });
            var smart = new SmartMockupDraft(owner, mug, artwork);
            smart.SetSurface(MockupQuad.FromRect(new SKRect(823, 525, 950, 575)));
            owner.ApplySmartMockup(smart);
            var dec = owner.ActiveLayer!;
            Assert.Equal(mug.Id, dec.SmartMockup!.Receiver);
            var label = owner.AddText(new(29, 78), new TextStyle { Text = "Room study", Color = 0xfffdf7ea, Size = 48, Bold = true });
            using var before = owner.Flatten();
            Save(before, "layered-camera-before.png");
            var draft = window.StartSceneCamera(analyze: false)!;
            draft.SetObject(mug.Id, false);
            Assert.True(await window.AnalyzeSceneCamera());
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.NotNull(draft.BackgroundMap);
            Assert.Equal(2, analyzer.InferenceCount);
            SetTarget(window, SceneCameraTarget.Background);
            var lens = window.GetVisualDescendants().OfType<SliderField>().Single(item => item.Name == "CameraLens");
            var fovBefore = lens.Value;
            lens.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(fovBefore, lens.Value);
            Assert.True(await window.WaitForSceneCameraPreview());
            Press(window, "CameraReset");
            Assert.True(await window.WaitForSceneCameraPreview());

            SetTarget(window, SceneCameraTarget.Subject);
            Press(window, "CameraOrbitMode");
            var events = await Drag(window, new(900, 535), new(1003, 587), 7);
            Assert.True(Screenshots.Save(window, "stage6-layered"));
            Assert.Equal(2, analyzer.InferenceCount);
            var project = PathFor("Room and mug · separate cameras.cmps");
            Press(window, "CameraApply");
            Assert.Equal(draft.Settings, owner.Document.SceneCamera!.Settings);
            Assert.Null(await window.SaveTo(owner, project));
            using var after = owner.Flatten();
            Save(after, "layered-camera-final.png");
            Assert.Equal(0, CountDifferences(before, after, new(10, 20, 470, 320)));
            var reload = ProjectFile.Load(project);
            Assert.Equal(mug.Id, reload.Find(dec.Id)!.SmartMockup!.Receiver);
            Assert.NotNull(reload.Find(dec.Id)!.SmartObject!.OpenDocument().Layers.Single().Text);
            Assert.Equal(label.Text, reload.Find(label.Id)!.Text);
            Assert.NotNull(reload.Find(backdrop.Id)!.Pixels);

            var solo = (await window.OpenPath(Input("mug-cutout.png")))!;
            var isolated = window.StartSceneCamera(analyze: false)!;
            isolated.SetObject(solo.ActiveLayer!.Id, false);
            isolated.Target(SceneCameraTarget.Subject);
            Assert.True(await window.AnalyzeSceneCamera());
            Assert.True(await window.WaitForSceneCameraPreview());
            Press(window, "CameraMoveMode");
            var w = solo.Document.Width;
            var h = solo.Document.Height;
            Assert.NotEmpty(await Drag(window, new(w * .5f, h * .6f), new(w * .54f, h * .6f), 3));
            Assert.True(Screenshots.Save(window, "stage6-solo-object"));
            Press(window, "CameraApply");
            using var standalone = solo.Flatten();
            Assert.Equal(0, standalone.GetPixel(0, 0).Alpha);
            Assert.True(standalone.GetPixel(w / 2, h / 2).Alpha > 0);
            Save(standalone, "solo-camera.png");
            Assert.Null(await window.SaveTo(solo, PathFor("Mug · standalone object.cmps")));
            Write("native-layered.json", new { p95 = P95(events), events, inferences = analyzer.InferenceCount, project });
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(item => item.Name == "CameraCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var open in window.Sessions) open.MarkEmbeddedSaved();
            window.Close();
        }
    }

    private static SKBitmap Render(Document source, SceneCameraEffect effect, string path, string missing)
    {
        using var plan = SceneCameraRenderer.Prepare(source, effect, false);
        using var frame = plan.Render(effect.Settings, effect.Fill, true, CancellationToken.None);
        var final = DocumentRenderer.Flatten(plan.Presentation(frame));
        Save(final, path);
        Save(frame.Missing!, missing);
        return final;
    }

    private static void SetTarget(MainWindow window, SceneCameraTarget target)
    {
        window.GetVisualDescendants().OfType<ComboBox>().Single(item => item.Name == "CameraToolbarTarget").SelectedIndex = (int)target;
        Dispatcher.UIThread.RunJobs();
    }
    private static void Menu(MainWindow window, string item)
    {
        static IEnumerable<MenuItem> Search(IEnumerable<object> all)
        {
            foreach (var menu in all.OfType<MenuItem>())
            {
                yield return menu;
                foreach (var child in Search(menu.Items)) yield return child;
            }
        }
        Search(window.GetVisualDescendants().OfType<Menu>().Single().Items)
            .Single(menu => menu.Header?.ToString() == item).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    private static Point Screen(MainWindow window, SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
    private static void Tap(MainWindow window, SKPoint p)
    {
        var at = Screen(window, p);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
    private static Button FindButton(MainWindow window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(item => item.Name == name);
    private static void Press(MainWindow window, string name)
    {
        var control = FindButton(window, name);
        Assert.True(control.IsEnabled, name);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    private static async Task<double[]> Drag(MainWindow window, SKPoint start, SKPoint end, int count)
    {
        var a = Screen(window, start);
        var b = Screen(window, end);
        window.MouseDown(a, MouseButton.Left);
        var measurements = new double[count];
        for (var i = 1; i <= count; i++)
        {
            var now = Stopwatch.GetTimestamp();
            window.MouseMove(a + (b - a) * (i / (double)count), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Assert.True(await window.WaitForSceneCameraPreview());
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            measurements[i - 1] = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
        }
        window.MouseUp(b, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        return measurements;
    }
    private static double P95(double[] samples) => samples.Order().ElementAt((int)Math.Ceiling(samples.Length * .95) - 1);
    private static int CountDifferences(SKBitmap a, SKBitmap b, SKRectI area, SKBitmap? cutout = null)
    {
        var count = 0;
        for (var y = area.Top; y < area.Bottom; y++)
        for (var x = area.Left; x < area.Right; x++)
            if ((cutout == null || cutout.GetPixel(x, y).Alpha == 255) && a.GetPixel(x, y) != b.GetPixel(x, y)) count++;
        return count;
    }
    private static void Save(SKBitmap image, string path)
    {
        if (image.ColorType != SKColorType.Alpha8) { ImageFiles.Save(image, PathFor(path), ExportFormat.Png, 100, 72); return; }
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var output = File.Create(PathFor(path));
        encoded.SaveTo(output);
    }
    private static void Write(string path, object value) => File.WriteAllText(PathFor(path),
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
}
