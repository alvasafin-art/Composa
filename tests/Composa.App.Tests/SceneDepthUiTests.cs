using System.Diagnostics;
using System.IO.Compression;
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
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.App.Tests;

public sealed class SceneDepthUiTests
{
    [AvaloniaFact]
    public async Task Fog_and_focus_use_relative_depth_and_keep_the_selected_quality_in_projects()
    {
        if (!ModelRunner.CanRun(RelativeSceneDepth.Model)) Assert.Skip("Install the pinned Depth Anything V2 Small model.");
        var photo = Path.Combine(Path.GetTempPath(), $"relative-depth-{Guid.NewGuid():N}.png");
        var project = Path.ChangeExtension(photo, ".cmps");
        var analyzer = new MoGeDepth(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1280, Height = 870 };
        EditorSession? session = null;
        try
        {
            using (var image = Pixels.NewColor(232, 320))
            {
                using var canvas = new SKCanvas(image);
                using var paint = new SKPaint { Color = SKColors.SaddleBrown };
                canvas.Clear(SKColors.SkyBlue);
                canvas.DrawRect(0, 190, 232, 130, paint);
                paint.Color = SKColors.Gold;
                canvas.DrawCircle(118, 168, 61, paint);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                using var stream = File.Create(photo);
                data.SaveTo(stream);
            }
            window.Show();
            session = await window.OpenPath(photo);
            Assert.NotNull(session);
            var fog = window.StartSceneDepth(SceneDepthKind.Fog, analyze: false)!;
            Assert.Equal(SceneDepthDetail.Standard, fog.Detail);
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            Assert.Equal(SceneDepthDetail.Standard, RelativeSceneDepth.DetailOf(fog.Effect?.Map));
            Press(window, "DepthQualityFine");
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            Assert.Equal(SceneDepthDetail.Fine, RelativeSceneDepth.DetailOf(fog.Effect?.Map));
            var map = fog.Effect!.Map;
            Press(window, "DepthApply");

            var blur = window.StartSceneDepth(SceneDepthKind.FocusBlur, analyze: false)!;
            Assert.Equal(SceneDepthDetail.Standard, blur.Detail);
            blur.SetDetail(SceneDepthDetail.Fine);
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            Assert.Same(map, blur.Effect!.Map);
            Assert.Equal(0, analyzer.InferenceCount);
            Press(window, "DepthApply");
            Assert.Null(await window.SaveTo(session, project));
            using var saved = File.OpenRead(project);
            var restored = ProjectFile.Read(saved);
            Assert.Equal(new[] { SceneDepthKind.Fog, SceneDepthKind.FocusBlur },
                restored.AllLayers().Where(layer => layer.SceneDepth != null).Select(layer => layer.SceneDepth!.Kind));
            Assert.All(restored.AllLayers().Select(layer => layer.SceneDepth).OfType<SceneDepthEffect>(),
                effect => Assert.Equal(SceneDepthDetail.Fine, RelativeSceneDepth.DetailOf(effect.Map)));
            using var before = session.Flatten();
            using var after = DocumentRenderer.Flatten(restored);
            Assert.Equal(before.Pixels, after.Pixels);
        }
        finally
        {
            Close(window, session, project);
            Composa.Core.Tests.TempFiles.Delete(photo);
            Composa.Core.Tests.TempFiles.Delete(project);
        }
    }

    [AvaloniaFact]
    public async Task Portrait_range_mask_distinguishes_wall_and_face_and_can_be_reused()
    {
        var evidence = EvidenceDirectory();
        if (evidence == null) return;
        var analyzer = Analyzer(evidence);
        var window = new MainWindow(analyzer) { Width = 1280, Height = 870 };
        EditorSession? owner = null;
        var project = Path.Combine(evidence, "Portrait · editable depth mask.cmps");
        try
        {
            window.Show();
            owner = await window.OpenPath(Fixture(evidence, "portrait-work.png"));
            Assert.NotNull(owner);
            owner!.ChangeColorDepth(ColorDepth.Sixteen);
            owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
            var photo = owner.ActiveLayer!;
            using var before = owner.Flatten();
            Save(before, evidence, "portrait-before.png");
            var correction = owner.AddAdjustmentLayer(new ExposureAdjustment { Exposure = -.65 });
            var draft = window.StartSceneDepth(SceneDepthKind.RangeMask, analyze: false)!;
            var timer = Stopwatch.StartNew();
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            var analysisMs = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(1, analyzer.InferenceCount);
            var face = AtFraction(owner, .39f, .22f);
            var wall = AtFraction(owner, .84f, .095f);
            var faceZ = draft.Effect!.Sample(face);
            var wallZ = draft.Effect!.Sample(wall);
            Assert.True(wallZ > faceZ + .15, $"Wall {wallZ}, face {faceZ}");
            Press(window, "DepthPick");
            Tap(window, wall);
            Assert.InRange(wallZ, (float)draft.Controls.Near, (float)draft.Controls.Far);
            draft.SetControls(draft.Controls with { Near = (faceZ + wallZ) / 2, Far = 1, Feather = .11 });
            Press(window, "DepthPaintSubtract");
            var strand = AtFraction(owner, .45f, .077f);
            var maskGesture = DragAndMeasure(window, strand, strand + new SKPoint(-20, 25), 12);
            Assert.NotNull(draft.Effect.Brush);
            Assert.Equal(1, analyzer.InferenceCount);
            Assert.True(Screenshots.Save(window, "stage5-portrait-mask"));
            Press(window, "DepthApply");

            var masked = owner.Document.Find(correction.Id)!.SceneDepth!;
            Assert.NotNull(masked.Brush);
            using var after = owner.Flatten();
            Save(after, evidence, "portrait-depth-mask.png");
            var faceDelta = MeanChange(before, after, face, 12);
            var wallDelta = MeanChange(before, after, wall, 18);
            Assert.InRange(faceDelta, 0, 1.5);
            Assert.True(wallDelta > 12, $"Wall changed by {wallDelta} levels.");
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(after));
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(after));

            Menu(window, "Copy Depth Range Mask");
            var saturation = owner.AddAdjustmentLayer(new HueSaturationAdjustment { Shifts = [new HslShift(0, -35, 0), default, default, default, default, default, default] });
            Menu(window, "Paste Depth Range Mask");
            Assert.Same(masked, owner.Document.Find(saturation.Id)!.SceneDepth);
            owner.Undo();
            Assert.Null(owner.Document.Find(saturation.Id)!.SceneDepth);
            owner.Redo();
            Assert.Same(masked, owner.Document.Find(saturation.Id)!.SceneDepth);
            Assert.Null(await window.SaveTo(owner, project));
            using (var zip = ZipFile.OpenRead(project))
                Assert.Single(zip.Entries, item => item.Name.EndsWith(".dmap", StringComparison.Ordinal));
            Menu(window, "Close Project");
            Assert.DoesNotContain(owner, window.Sessions);
            owner = await window.OpenPath(project);
            Assert.NotNull(owner);
            owner!.SelectLayer(correction.Id);
            var reloaded = window.StartSceneDepth(SceneDepthKind.RangeMask, analyze: false)!;
            Assert.NotNull(reloaded.Effect!.Brush);
            Assert.Equal(masked.Controls, reloaded.Controls);
            var runsBeforeRefresh = analyzer.InferenceCount;
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            Assert.Equal(runsBeforeRefresh, analyzer.InferenceCount);
            reloaded.SetControls(reloaded.Controls with { Feather = .15 });
            Press(window, "DepthApply");
            Assert.NotEqual(masked.Controls.Feather, owner.Document.Find(correction.Id)!.SceneDepth!.Controls.Feather);
            Assert.Null(await window.SaveTo(owner, project));
            var withoutDepth = owner.Document.Clone();
            withoutDepth.Layers.RemoveAll(layer => layer.SceneDepth?.Kind == SceneDepthKind.RangeMask);
            var focus = window.StartSceneDepth(SceneDepthKind.FocusBlur, analyze: false)!;
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            Assert.Equal(runsBeforeRefresh, analyzer.InferenceCount);
            Press(window, "DepthPick");
            Tap(window, face);
            focus.SetControls(focus.Controls with { Radius = 26, FocusRange = .12 });
            Press(window, "DepthPaintSubtract");
            DragAndMeasure(window, strand, strand + new SKPoint(-15, 20), 4);
            Assert.True(Screenshots.Save(window, "stage5-portrait-focus"));

            var focusScene = focus.Preview(false).Clone();
            focusScene.Layers.RemoveAll(layer => layer.SceneDepth?.Kind == SceneDepthKind.RangeMask);
            using var sharpFace = DocumentRenderer.Flatten(focusScene);
            using var noFocus = DocumentRenderer.Flatten(withoutDepth);
            Save(sharpFace, evidence, "portrait-depth-focus.png");
            withoutDepth.Layers.Add(new Layer { Kind = LayerKind.Adjustment, Adjustment = new GaussianBlurAdjustment { Radius = 26 } });
            using var commonBlur = DocumentRenderer.Flatten(withoutDepth);
            Save(commonBlur, evidence, "portrait-gaussian.png");
            var faceFocusDelta = MeanChange(noFocus, sharpFace, face, 12);
            var faceGaussianDelta = MeanChange(noFocus, commonBlur, face, 12);
            Assert.True(faceGaussianDelta > faceFocusDelta + 1);
            var countBeforeCancel = owner.Document.Layers.Count;
            Press(window, "DepthCancel");
            Assert.Equal(countBeforeCancel, owner.Document.Layers.Count);
            Assert.False(owner.IsModified);

            Write(evidence, "portrait.json", new { analysisMs, faceZ, wallZ, faceDelta, wallDelta,
                faceFocusDelta, faceGaussianDelta, p95PreviewMs = P95(maskGesture), maskGesture,
                inferences = analyzer.InferenceCount, bitDepth = 16, icc = "Display P3", project });
        }
        finally { Close(window, owner, project); }
    }

    [AvaloniaFact]
    public async Task Real_mug_focus_and_separate_background_are_visible_in_native_preview_and_export()
    {
        var evidence = EvidenceDirectory();
        if (evidence == null) return;
        var analyzer = Analyzer(evidence);
        var window = new MainWindow(analyzer) { Width = 1420, Height = 900 };
        EditorSession? owner = null;
        var project = Path.Combine(evidence, "Mug · flattened focus.cmps");
        try
        {
            window.Show();
            owner = await window.OpenPath(Fixture(evidence, "mug.jpg"));
            Assert.NotNull(owner);
            using var source = owner!.Flatten();
            Save(source, evidence, "mug-before.png");
            var draft = window.StartSceneDepth(SceneDepthKind.FocusBlur, analyze: false)!;
            var timer = Stopwatch.StartNew();
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            var analyzeMs = timer.Elapsed.TotalMilliseconds;
            var focus = AtFraction(owner, .25f, .46f);
            var hole = AtFraction(owner, .435f, .45f);
            var bodyZ = draft.Effect!.Sample(focus);
            var holeZ = draft.Effect!.Sample(hole);
            Press(window, "DepthPick");
            Tap(window, focus);
            Assert.InRange(Math.Abs(draft.Controls.Focus - bodyZ), 0, .05);
            draft.SetControls(draft.Controls with { Radius = 32, FocusRange = .08 });
            Press(window, "DepthPaintAdd");
            var mouse = DragAndMeasure(window, hole, hole + new SKPoint(23, 20), 14);
            Assert.NotNull(draft.Effect.Brush);
            Assert.Equal(0, analyzer.InferenceCount);
            Assert.True(Screenshots.Save(window, "stage5-mug-focus"));
            Press(window, "DepthApply");
            var depthSaveMs = SaveExport(owner, evidence, "mug-depth-focus.png");
            Assert.Null(await window.SaveTo(owner, project));

            var gaussian = owner.Document.Clone();
            gaussian.Layers.RemoveAll(layer => layer.SceneDepth != null);
            gaussian.Layers.Add(new Layer { Name = "Stock Gaussian", Kind = LayerKind.Adjustment, Adjustment = new GaussianBlurAdjustment { Radius = 32 } });
            using var g = DocumentRenderer.Flatten(gaussian);
            Save(g, evidence, "mug-gaussian.png");

            var layered = (await window.OpenPath(Fixture(evidence, "room-rgb.png")))!;
            var backdrop = layered.ActiveLayer!;
            var art = ImageFiles.Load(Fixture(evidence, "mug-cutout.png"), preserveProfile: true);
            var foreground = layered.AddImageLayer("Mug · manual alpha including handle hole", art, fit: false);
            foreground.Transform = new LayerTransform { X = 800, Y = 407, Width = 410, Height = 414 };
            layered.InvalidateAll();
            using var before = layered.Flatten();
            Save(before, evidence, "layered-before.png");
            var clipped = window.StartSceneDepth(SceneDepthKind.FocusBlur, analyze: false)!;
            clipped.SetSource(backdrop.Id, backgroundOnly: true);
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            clipped.SetControls(clipped.Controls with { Radius = 32, Focus = 0, FocusRange = 0 });
            Press(window, "DepthBefore");
            Press(window, "DepthBefore");
            Assert.True(Screenshots.Save(window, "stage5-layered-focus"));
            Press(window, "DepthApply");
            Assert.True(layered.Document.Layers[1].Clipped);
            Assert.Equal(foreground.Id, layered.Document.Layers[^1].Id);
            using var evaluated = layered.Flatten();
            var solidMug = new SKPoint(941, 625);
            var handleHole = new SKPoint(1124, 593);
            var subjectDelta = MeanChange(before, evaluated, solidMug, 20);
            var holeDelta = MeanChange(before, evaluated, handleHole, 16);
            Assert.InRange(subjectDelta, 0, .01);
            Assert.True(holeDelta > 1, $"Background in handle hole changed by {holeDelta} levels.");
            var layeredProject = Path.Combine(evidence, "Room and mug · background-only focus.cmps");
            var layeredSaveMs = SaveExport(layered, evidence, "layered-focus.png");
            Assert.Null(await window.SaveTo(layered, layeredProject));
            layered.MarkSaved(layeredProject);
            Write(evidence, "focus.json", new { analyzeMs, bodyZ, holeZ, p95PreviewMs = P95(mouse), mouse,
                depthSaveMs, layeredSaveMs, subjectDelta, holeDelta, depthRuns = analyzer.InferenceCount, project, layeredProject });
        }
        finally { Close(window, owner, project); }
    }

    [AvaloniaFact]
    public async Task Actual_room_fog_increases_with_distance_and_exports_without_the_canvas_pin()
    {
        var evidence = EvidenceDirectory();
        if (evidence == null) return;
        var window = new MainWindow(Analyzer(evidence)) { Width = 1300, Height = 850 };
        EditorSession? owner = null;
        var project = Path.Combine(evidence, "Room · colored distance fog.cmps");
        try
        {
            window.Show();
            owner = await window.OpenPath(Fixture(evidence, "room-rgb.png"));
            Assert.NotNull(owner);
            owner!.ChangeColorDepth(ColorDepth.Sixteen);
            owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
            using var before = owner.Flatten();
            Save(before, evidence, "room-before.png");
            var draft = window.StartSceneDepth(SceneDepthKind.Fog, analyze: false)!;
            Assert.True(await window.AnalyzeVisibleSceneDepth());
            var foreground = AtFraction(owner, .55f, .91f);
            var middle = AtFraction(owner, .51f, .53f);
            var far = AtFraction(owner, .60f, .30f);
            var z = new[] { foreground, middle, far }.Select(draft.Effect!.Sample).ToArray();
            Assert.True(z[0] < z[1] && z[1] < z[2], $"near {z[0]}, middle {z[1]}, far {z[2]}");
            Press(window, "DepthPick");
            Tap(window, middle);
            Assert.InRange(Math.Abs(draft.Controls.FogStart - z[1]), 0, .05);
            draft.SetControls(draft.Controls with { FogStart = (z[0] + z[1]) * .5, Density = 1.75, FogColor = 0xff9bbfeb, AutoFogColor = false });
            Press(window, "DepthBefore");
            Press(window, "DepthBefore");
            Assert.True(Screenshots.Save(window, "stage5-room-fog"));
            window.Width = 1024;
            window.Height = 650;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window, "stage5-room-fog-compact"));
            var focusPoint = new SKPointI((int)middle.X, (int)middle.Y);
            using var cleanDraft = DocumentRenderer.Flatten(draft.Preview(false));
            Press(window, "DepthApply");
            using var after = owner.Flatten();
            Assert.Equal(cleanDraft.GetPixel(focusPoint.X, focusPoint.Y), after.GetPixel(focusPoint.X, focusPoint.Y));
            var delta = new[] { foreground, middle, far }.Select(p => MeanChange(before, after, p, 12)).ToArray();
            Assert.InRange(delta[0], 0, .1);
            Assert.True(delta[2] > delta[1]);
            var exportMs = SaveExport(owner, evidence, "room-fog.png");
            using var reopenedExport = ImageFiles.Load(Path.Combine(evidence, "room-fog.png"), preserveProfile: true);
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(reopenedExport));
            Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(reopenedExport));
            Assert.Null(await window.SaveTo(owner, project));
            Write(evidence, "fog.json", new { depth = z, meanRgbChange = delta, exportMs,
                overlayInExport = false, colour = "9bbfeb", bitDepth = 16, project });
        }
        finally { Close(window, owner, project); }
    }

    [AvaloniaTheory]
    [InlineData(EditorTheme.Classic, "ru", 1340)]
    [InlineData(EditorTheme.LightNeutral, "en", 900)]
    public async Task Directional_lights_are_separate_layers_with_independent_masks(EditorTheme theme, string language, int width)
    {
        var app = Assert.IsType<App>(Application.Current);
        var previousTheme = app.CurrentTheme;
        var previousLanguage = Locale.Language;
        Locale.Language = language;
        var window = new MainWindow { Width = width, Height = 840 };
        app.ApplyTheme(theme);
        var owner = EditorSession.NewCanvas(320, 220, new SKColor(77, 77, 77));
        window.Show();
        window.AddSession(owner);
        const int w = 80, h = 55;
        var depth = Enumerable.Range(0, w * h).Select(i => 1f + (i % w) / (float)w).ToArray();
        var normals = Enumerable.Range(0, w * h * 3).Select(i => i % 3 == 2 ? -1f : 0f).ToArray();
        var map = new MoGeMap(w, h, 60, depth, normals);
        try
        {
            var first = window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false, newLight: true)!;
            Assert.True(first.Adopt(first.CaptureInput(), map));
            Assert.True(await window.WaitSceneLight());
            Assert.NotNull(window.GetVisualDescendants().OfType<Composa.App.Controls.LightDirectionPad>().SingleOrDefault());
            Button FindButton(string name) => window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);
            var addLight = FindButton("SceneLightAdd");
            Assert.IsType<Viewbox>(addLight.Content);
            Assert.Equal(Locale.T("Add light"), Avalonia.Automation.AutomationProperties.GetName(addLight));
            var maskControls = window.GetVisualDescendants().OfType<Expander>().Single(control => control.Name == "DepthRayObstacles");
            maskControls.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            var hardness = window.GetVisualDescendants().OfType<Composa.App.Controls.SliderField>().Single(control => control.Name == "DepthBrushHardness");
            Assert.Equal(100, hardness.Value);
            Press(window, "DepthPaintAdd");
            var paint = FindButton("DepthPaintAdd");
            var remove = FindButton("DepthClearBrush");
            window.UpdateLayout();
            Assert.Equal(paint.TranslatePoint(default, window)!.Value.X, remove.TranslatePoint(default, window)!.Value.X, 1);
            Assert.Equal(0, remove.Padding.Left);
            Assert.Same(Palette.OnPrimary, Assert.Single(paint.GetVisualDescendants().OfType<TextBlock>()).Foreground);
            window.MouseMove(Screen(window, new SKPoint(65, 90)));
            Dispatcher.UIThread.RunJobs();
            Assert.True(Screenshots.Save(window, $"scene-light-mask-{theme}"));
            Tap(window, new SKPoint(65, 90));
            Assert.NotNull(first.Effect!.Brush);
            Press(window, "DepthClearBrush");
            Assert.Null(first.Effect.Brush);
            Tap(window, new SKPoint(65, 90));
            Assert.True(await window.WaitSceneLight());
            Press(window, "DepthApplyProperties");
            var firstLayer = Assert.Single(owner.Document.AllLayers().Where(layer => layer.SceneDepth?.Kind == SceneDepthKind.SceneLight));
            Assert.NotNull(firstLayer.SceneDepth!.Brush);
            using var firstRender = owner.Flatten();
            Assert.True(firstRender.GetPixel(65, 90).Red > 77);
            Assert.Equal((byte)77, firstRender.GetPixel(265, 90).Red);

            var second = window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false, newLight: true)!;
            Assert.False(second.HasOriginal);
            Assert.True(second.Adopt(second.CaptureInput(), map));
            Assert.True(await window.WaitSceneLight());
            second.Paint(new SKPoint(255, 90), new SKPoint(265, 90), 20, reveal: true);
            Press(window, "DepthApplyProperties");
            var lights = owner.Document.AllLayers().Where(layer => layer.SceneDepth?.Kind == SceneDepthKind.SceneLight).ToArray();
            Assert.Equal(2, lights.Length);
            Assert.Same(firstLayer.SceneDepth.Brush, lights[0].SceneDepth!.Brush);
            Assert.NotSame(lights[0].SceneDepth!.Brush, lights[1].SceneDepth!.Brush);
            using var both = owner.Flatten();
            Assert.Equal(firstRender.GetPixel(65, 90), both.GetPixel(65, 90));
            Assert.True(both.GetPixel(265, 90).Red > 77);
        }
        finally
        {
            window.Close();
            app.ApplyTheme(previousTheme);
            Locale.Language = previousLanguage;
        }
    }

    [AvaloniaFact]
    public async Task A_second_light_has_its_own_settings_and_reset_removes_it()
    {
        var window = new MainWindow { Width = 1340, Height = 840 };
        var owner = EditorSession.NewCanvas(320, 220, new SKColor(77, 77, 77));
        window.Show();
        window.AddSession(owner);
        try
        {
            var draft = window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false)!;
            const int w = 80, h = 55;
            var depth = Enumerable.Range(0, w * h).Select(i => 1f + (i % w) / (float)w).ToArray();
            var normal = Enumerable.Range(0, w * h * 3).Select(i => i % 3 == 2 ? -1f : 0f).ToArray();
            Assert.True(draft.Adopt(draft.CaptureInput(), new MoGeMap(w, h, 60, depth, normal)));
            var first = draft.Controls.Light!;
            Press(window, "SceneLightAdd");
            Tap(window, new SKPoint(246, 75));
            Assert.Equal(2, draft.Controls.LightCount);
            Assert.Equal(first, draft.Controls.LightAt(0));
            Assert.InRange(draft.Controls.LightAt(1).Position.X, .75f, .79f);
            var intensity = window.GetVisualDescendants().OfType<Composa.App.Controls.SliderField>().Single(x => x.Name == "SceneLightIntensity");
            intensity.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            Assert.Equal(first, draft.Controls.LightAt(0));
            Assert.NotEqual(first.Intensity, draft.Controls.LightAt(1).Intensity);
            Assert.True(await window.WaitSceneLight());
            Assert.True(Screenshots.Save(window, "studio-two-lights"));
            Press(window, "DepthReset");
            Assert.Single(Enumerable.Range(0, draft.Controls.LightCount));
            Assert.Equal(first, draft.Controls.LightAt(0));
            Press(window, "DepthCancelProperties");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Scene_light_uses_real_reflectance_and_ray_mask_from_the_native_editor()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_LIGHT_QA") is not { } evidence) return;
        var analyzer = Analyzer(evidence);
        var window = new MainWindow(analyzer) { Width = 1420, Height = 875 };
        window.Show();
        try
        {
            foreach (var photo in new[] { "room", "mug" })
            {
                var owner = (await window.OpenPath(Fixture(evidence, photo == "room" ? "room-rgb.png" : "mug.jpg")))!;
                owner.ChangeColorDepth(ColorDepth.Sixteen);
                owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
                using var before = owner.Flatten();
                Save(before, evidence, photo + "-light-before.png");
                var clock = Stopwatch.StartNew();
                var inferences = analyzer.InferenceCount + 1;
                Menu(window, "Add Scene Light…");
                var draft = window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false)!;
                Assert.NotNull(draft);
                await Ready(() => draft.CanApply);
                Assert.True(await window.WaitSceneLight());
                var analysisMs = clock.Elapsed.TotalMilliseconds;
                Assert.Equal(inferences, analyzer.InferenceCount);
                var lamp = draft.Controls.Light! with { Depth = -.20f, Intensity = 2.65f, Area = .84f, Softness = .27f,
                    Color = photo == "room" ? 0xffc3dbff : 0xfff9dec0, Rays = 0 };
                draft.SetControls(draft.Controls with { Light = lamp });
                Press(window, "DepthPick");
                var from = AtFraction(owner, .255f, .23f);
                var target = AtFraction(owner, .217f, .13f);
                var native = new List<double>();
                var start = Screen(window, from);
                var end = Screen(window, target);
                window.MouseDown(start, MouseButton.Left);
                for (var i = 1; i <= 14; i++)
                {
                    var begin = Stopwatch.GetTimestamp();
                    window.MouseMove(start + (end - start) * (i / 14d), RawInputModifiers.LeftMouseButton);
                    Assert.True(await window.WaitSceneLight());
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    native.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                }
                window.MouseUp(end, MouseButton.Left);
                Assert.True(await window.WaitSceneLight());
                var lampOnCanvas = AtFraction(owner, draft.Controls.Light!.Position.X, draft.Controls.Light.Position.Y);
                var handleErrorPx = SKPoint.Distance(target, lampOnCanvas);
                Assert.InRange(handleErrorPx, 0, 1.1f);
                using var diffuse = DocumentRenderer.Flatten(draft.Preview(false));
                Save(diffuse, evidence, photo + "-diffuse-light.png");

                var aim = AtFraction(owner, .77f, .60f);
                draft.SetControls(draft.Controls with { Light = draft.Controls.Light with { Rays = .75f } });
                Press(window, "SceneLightAim");
                Tap(window, aim);
                Assert.True(await window.WaitSceneLight());
                using var free = DocumentRenderer.Flatten(draft.Preview(false));
                Save(free, evidence, photo + "-rays-free.png");
                var obstacle = target + new SKPoint((aim.X - target.X) * .31f, (aim.Y - target.Y) * .31f);
                window.GetVisualDescendants().OfType<Expander>().Single(item => item.Name == "DepthRayObstacles").IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Press(window, "DepthPaintAdd");
                Tap(window, obstacle);
                Assert.True(await window.WaitSceneLight());
                Assert.NotNull(draft.Effect!.Brush);
                using var occluded = DocumentRenderer.Flatten(draft.Preview(false));
                Save(occluded, evidence, photo + "-rays-blocked.png");
                var behind = target + new SKPoint((aim.X - target.X) * .67f, (aim.Y - target.Y) * .67f);
                var inFront = target + new SKPoint((aim.X - target.X) * .20f, (aim.Y - target.Y) * .20f);
                var unblockedRayDelta = MeanChange(diffuse, free, behind, 5);
                var blockedRayDelta = MeanChange(free, occluded, behind, 5);
                var beforeObstacle = MeanChange(free, occluded, inFront, 5);
                var residualBehind = MeanChange(diffuse, occluded, behind, 5);
                Assert.True(unblockedRayDelta > 5, $"Beam absent behind {photo}: {unblockedRayDelta}.");
                Assert.True(blockedRayDelta > 3, $"Occlusion absent behind {photo}: {blockedRayDelta}.");
                Assert.Equal(0, beforeObstacle);
                Assert.Equal(0, residualBehind);
                var textured = photo == "room" ? new SKPoint(535, 298) : AtFraction(owner, .44f, .58f);
                var detailRatio = LocalDetail(diffuse, textured) / Math.Max(.01, LocalDetail(before, textured));
                Assert.InRange(detailRatio, .74, 1.35);
                Assert.Equal(inferences, analyzer.InferenceCount);
                Assert.True(Screenshots.Save(window, "stage7-light-" + photo));
                var firstLamp = draft.Controls.Light;
                Press(window, "SceneLightAdd");
                Tap(window, AtFraction(owner, .78f, .38f));
                Assert.True(await window.WaitSceneLight());
                Assert.Equal(firstLamp, draft.Controls.Light);
                Assert.Equal(2, draft.Controls.LightCount);
                using (var both = DocumentRenderer.Flatten(draft.Preview(false)))
                    Assert.True(MeanChange(occluded, both, AtFraction(owner, .78f, .39f), 15) > .1);
                Assert.True(Screenshots.Save(window, "studio-two-lights-" + photo));
                Press(window, "SceneLightRemove");
                Assert.True(await window.WaitSceneLight());
                Assert.Equal(1, draft.Controls.LightCount);
                var viewportPatch = Screen(window, behind + new SKPoint(0, 18));
                using var viewportBeforeApply = Capture(window);
                var project = Path.Combine(evidence, photo + " · scene light.cmps");
                var expected = draft.Controls;
                var link = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Linked Draft");
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready(() => window.Sessions.Count == 2);
                Assert.True(await window.WaitSceneLight());
                Assert.Equal(expected, draft.Controls);
                Press(window, "DepthApply");
                await Ready(() => window.Sessions.Count == 1);
                var applied = owner.Document.Layers.Last();
                Assert.Equal(draft.Effect, applied.SceneDepth);
                owner.Undo();
                Assert.Null(owner.Document.Find(applied.Id));
                owner.Redo();
                Assert.Equal(expected, owner.Document.Find(applied.Id)!.SceneDepth!.Controls);
                using var viewportAfterApply = Capture(window);
                var settledPreviewDelta = MeanChange(viewportBeforeApply, viewportAfterApply,
                    new SKPoint((float)viewportPatch.X, (float)viewportPatch.Y), 4);
                Assert.InRange(settledPreviewDelta, 0, 1);
                var exportMs = SaveExport(owner, evidence, photo + "-light-final.png");
                using var png = ImageFiles.Load(Path.Combine(evidence, photo + "-light-final.png"), preserveProfile: true);
                Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(png));
                Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(png));
                Assert.Equal(occluded.GetPixel((int)behind.X, (int)behind.Y), png.GetPixel((int)behind.X, (int)behind.Y));
                Assert.Null(await window.SaveTo(owner, project));
                Menu(window, "Close Project");
                await Ready(() => !window.Sessions.Contains(owner));
                var reopened = (await window.OpenPath(project))!;
                var retained = reopened.Document.Find(applied.Id)!.SceneDepth!;
                Assert.Equal(expected, retained.Controls);
                Assert.NotNull(retained.Brush);
                Assert.Equal(draft.Effect!.Map.SourceSha256, retained.Map.SourceSha256);
                window.StartSceneDepth(SceneDepthKind.SceneLight, analyze: false);
                Assert.True(await window.WaitSceneLight());
                Press(window, "DepthCancel");
                Menu(window, "Close Project");
                await Ready(() => !window.Sessions.Contains(reopened));
                Write(evidence, photo + "-light-metrics.json", new { analysisMs, exportMs, inferences, handleErrorPx, detailRatio,
                    unblockedRayDelta, blockedRayDelta, residualBehind, beforeObstacle, settledPreviewDelta,
                    previewP95Ms = P95(native.ToArray()), sampleMs = native, project });
            }
        }
        finally { Close(window, null, "scene-light"); }

        static async Task Ready(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.True(predicate());
        }

        static SKBitmap Capture(MainWindow window)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var stream = new MemoryStream();
            frame.Save(stream);
            stream.Position = 0;
            return SKBitmap.Decode(stream);
        }

        static double LocalDetail(SKBitmap image, SKPoint at)
        {
            double total = 0;
            for (var y = (int)at.Y - 13; y <= (int)at.Y + 13; y++)
            for (var x = (int)at.X - 13; x <= (int)at.X + 13; x++)
                total += Math.Abs(image.GetPixel(x - 1, y).Red - image.GetPixel(x, y).Red);
            return total / 729;
        }
    }

    private static string? EvidenceDirectory() => Environment.GetEnvironmentVariable("COMPOSA_SCENE_DEPTH_QA");
    private static string Fixture(string evidence, string name) => Path.Combine(evidence, "inputs", name);
    private static MoGeDepth Analyzer(string evidence) => new(Path.Combine(evidence, "qa-model-cache", Guid.NewGuid().ToString("N")));
    private static SKPoint AtFraction(EditorSession session, float x, float y) => new(x * session.Document.Width, y * session.Document.Height);

    private static Point Screen(MainWindow window, SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
    private static void Tap(MainWindow window, SKPoint p)
    {
        window.MouseDown(Screen(window, p), MouseButton.Left);
        window.MouseUp(Screen(window, p), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static double[] DragAndMeasure(MainWindow window, SKPoint a, SKPoint b, int steps)
    {
        var first = Screen(window, a); var last = Screen(window, b);
        window.MouseDown(first, MouseButton.Left);
        var samples = new double[steps];
        for (var i = 1; i <= steps; i++)
        {
            var time = Stopwatch.GetTimestamp();
            window.MouseMove(first + (last - first) * (i / (double)steps), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            samples[i - 1] = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
        }
        window.MouseUp(last, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        return samples;
    }

    private static void Menu(MainWindow window, string header)
    {
        IEnumerable<MenuItem> Items(IEnumerable<object> items)
        {
            foreach (var item in items.OfType<MenuItem>())
            {
                yield return item;
                foreach (var child in Items(item.Items)) yield return child;
            }
        }
        var menu = window.GetVisualDescendants().OfType<Menu>().Single();
        Items(menu.Items).First(item => item.Header?.ToString() == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(MainWindow window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var control = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);
        Assert.True(control.IsEnabled, name);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Close(MainWindow window, EditorSession? session, string path)
    {
        if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(control => control.Name == "DepthCancel") is { } cancel)
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        session?.MarkSaved(path);
        foreach (var open in window.Sessions) open.MarkEmbeddedSaved();
        window.Close();
    }

    private static double MeanChange(SKBitmap before, SKBitmap after, SKPoint center, int radius)
    {
        double sum = 0;
        var x0 = (int)center.X; var y0 = (int)center.Y;
        for (var y = y0 - radius; y < y0 + radius; y++)
        for (var x = x0 - radius; x < x0 + radius; x++)
        {
            var a = before.GetPixel(x, y);
            var b = after.GetPixel(x, y);
            sum += (Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue)) / 3d;
        }
        return sum / (4d * radius * radius);
    }

    private static double P95(double[] values) => values.Order().ElementAt((int)Math.Ceiling(values.Length * .95) - 1);
    private static double SaveExport(EditorSession editor, string evidence, string name)
    {
        var timer = Stopwatch.StartNew();
        using var pixels = editor.Flatten();
        Save(pixels, evidence, name);
        return timer.Elapsed.TotalMilliseconds;
    }

    private static void Save(SKBitmap bitmap, string evidence, string name) =>
        ImageFiles.Save(bitmap, Path.Combine(evidence, name), ExportFormat.Png, 100, 72);

    private static void Write(string evidence, string name, object payload) =>
        File.WriteAllText(Path.Combine(evidence, name), JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
}
