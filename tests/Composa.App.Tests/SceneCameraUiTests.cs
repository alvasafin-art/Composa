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
using Composa.AI;
using Composa.App.AI;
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

    [AvaloniaTheory]
    [InlineData(1280, "ru", EditorTheme.Classic)]
    [InlineData(900, "en", EditorTheme.DarkNeutral)]
    [InlineData(560, "ru", EditorTheme.LightNeutral)]
    public async Task Scene_actions_stay_on_the_right_and_out_of_properties(int width, string language, EditorTheme theme)
    {
        var app = (App)Application.Current!;
        var previous = (Locale.Language, app.CurrentTheme);
        Locale.Language = language;
        var server = new AnyAngleTestConnection();
        var window = new MainWindow(null, _ => server) { Width = width, Height = 840 };
        app.ApplyTheme(theme);
        var owner = EditorSession.NewCanvas(600, 400, SKColors.White);
        GenerationDockTests.DrawCoffee(owner.ActiveLayer!.Pixels!);
        try
        {
            await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken);
            window.Show();
            window.AddSession(owner);
            window.ApplyEditorArrangement(EditorLayoutPreset.Modern, AiPanelPlacement.Toolbar);
            window.Canvas.Fit();
            Screenshots.WaitForCanvas(window);
            var layers = window.GetVisualDescendants().OfType<LayersPanel>().Single();
            var blend = layers.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "LayerBlendMode");
            var tab = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DockPanelTab" && b.Tag is DockSection { Title: "Layers" });
            if (width == 1280)
            {
                Assert.Equal(tab.TranslatePoint(default, window)!.Value.X, blend.TranslatePoint(default, window)!.Value.X, 1);
                Assert.True(Screenshots.Save(window, "layers-blend-ru"));
            }
            void Check(string prefix, string name)
            {
                Screenshots.WaitForCanvas(window);
                var apply = FindButton(window, prefix + "Apply");
                var cancel = FindButton(window, prefix + "Cancel");
                Assert.True(apply.IsEffectivelyVisible && cancel.IsEffectivelyVisible);
                var end = apply.TranslatePoint(new Point(apply.Bounds.Width, 0), window)!.Value;
                Assert.InRange(window.ClientSize.Width - end.X, 0, 20);
                Assert.True(cancel.TranslatePoint(default, window)!.Value.X < apply.TranslatePoint(default, window)!.Value.X);
                var properties = window.GetVisualDescendants().OfType<StackPanel>().Single(c => c.Name == "ObjectProperties");
                Assert.DoesNotContain(properties.GetVisualDescendants().OfType<Button>(), b =>
                    Equals(b.Content, Locale.T("Apply")) || Equals(b.Content, Locale.T("Cancel")));
                if (name == nameof(SceneDepthKind.Fog))
                {
                    var automatic = properties.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "DepthFogColorAuto");
                    Assert.InRange(automatic.Bounds.Height, 1, 30);
                }
                Assert.True(Screenshots.Save(window, $"scene-{name}-{width}"));
                if (width == 1280 && name == nameof(SceneDepthKind.Fog))
                {
                    var dock = window.GetVisualDescendants().OfType<SideDock>().Single();
                    var section = dock.Section("Properties");
                    dock.SetVisible(section, false);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(FindButton(window, "DepthShowProperties").IsEffectivelyVisible);
                    Press(window, "DepthShowProperties");
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(dock.Presents(section));
                    Assert.False(FindButton(window, "DepthShowProperties").IsEffectivelyVisible);
                }
                Press(window, prefix + "Cancel");
            }
            foreach (var kind in new[] { SceneDepthKind.Fog, SceneDepthKind.FocusBlur })
            {
                window.StartSceneDepth(kind, analyze: false);
                if (width == 1280 && ModelRunner.CanRun(RelativeSceneDepth.Model))
                    Assert.True(await window.AnalyzeVisibleSceneDepth());
                Check("Depth", kind.ToString());
            }
            var camera = window.StartSceneCamera(analyze: false)!;
            var map = new MoGeMap(60, 40, 48, Enumerable.Repeat(4f, 2400).ToArray(), new float[7200]);
            Assert.True(camera.Adopt(map, null, null));
            Press(window, "CameraOrbitMode");
            await window.WaitForSceneCameraPreview();
            var arrow = Assert.IsType<PathIcon>(FindButton(window, "CameraRestoreModel").Content);
            Assert.Same(Palette.OnPrimary, arrow.Foreground);
            Check("Camera", "viewpoint");
            owner.AddAdjustmentLayer(new Composa.Filters.ExposureAdjustment { Exposure = -.65 });
            var mask = window.StartSceneDepth(SceneDepthKind.RangeMask, analyze: false)!;
            Assert.True(mask.Adopt(mask.CaptureInput(), map));
            Press(window, "DepthBefore");
            Press(window, "DepthBefore");
            Check("Depth", "mask");
        }
        finally
        {
            owner.MarkEmbeddedSaved();
            window.Close();
            app.ApplyTheme(previous.CurrentTheme);
            Locale.Language = previous.Language;
        }
    }

    [AvaloniaFact]
    public async Task Viewpoint_omits_edge_gaps_and_calibration_controls_and_resets_the_draft()
    {
        var window = new MainWindow { Width = 1420, Height = 876 };
        var owner = EditorSession.NewCanvas(480, 320, SKColors.SlateGray);
        window.Show();
        window.AddSession(owner);
        try
        {
            var draft = window.StartSceneCamera(analyze: false)!;
            const int w = 48, h = 32;
            Assert.True(draft.Adopt(new MoGeMap(w, h, 38, Enumerable.Repeat(4f, w * h).ToArray(), new float[w * h * 3]), null, null));
            Press(window, "CameraOrbitMode");
            await window.WaitForSceneCameraPreview();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button =>
                button.Name is "CameraGapsSection" or "CameraCalibrationSection" or "CameraExportMask" or "CameraHorizon");
            Assert.True(Screenshots.Save(window, "studio-viewpoint"));
            var pose = draft.Settings.Scene;
            draft.SetPose(SceneCameraTarget.Scene, pose with { Yaw = 21 });
            Press(window, "CameraReset");
            Assert.Equal(pose, draft.Settings.Scene);
            Press(window, "CameraCancel");
        }
        finally { window.Close(); }
    }


    [AvaloniaFact]
    public async Task Default_Viewpoint_uses_AnyAngle_even_when_a_different_image_editing_model_is_selected()
    {
        var server = new AnyAngleTestConnection();
        var window = new MainWindow(null, _ => server) { Width = 1280, Height = 820 };
        var owner = EditorSession.NewCanvas(160, 120, SKColors.White);
        window.Settings.AiTaskEngineIds[AiTaskKind.ImageEdit.ToString()] = "chatgpt-image-2.5";
        await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken);
        window.PanoramaRenderer = (_, _, _, _) =>
        {
            var frame = Pixels.NewColor(192, 144);
            frame.Erase(SKColors.DarkOrange);
            return frame;
        };
        window.Show();
        window.AddSession(owner);
        try
        {
            var draft = window.StartSceneCamera(analyze: false)!;
            Assert.True(draft.Adopt(new MoGeMap(80, 60, 60, Enumerable.Repeat(4f, 80 * 60).ToArray(),
                new float[80 * 60 * 3]), null, null));
            draft.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { Yaw = 10 });
            Press(window, "CameraOrbitMode");
            Press(window, "CameraRestoreAi");
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (FindButton(window, "CameraRestoreAi").Content?.ToString() == "Restoring viewpoint…" &&
                DateTime.UtcNow < deadline)
            {
                await Task.Delay(15, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal([("panorama-original", 160, 120), ("panorama-shot", 192, 144)], server.Uploads);
            Assert.NotNull(server.Graph);
            Assert.Equal(PanoramaAnyAngle.LoraFile, (string?)server.Graph["6"]!["inputs"]!["lora_name"]);
            Press(window, "CameraApply");
            Assert.True(owner.ActiveLayer!.IsCameraRestoration);
            Assert.Equal(SKColorType.Rgba8888, owner.ActiveLayer.Pixels!.ColorType);
            Assert.Equal(1f, owner.ActiveLayer.HitCoverage(new(80, 60)));
        }
        finally
        {
            owner.MarkSaved("camera-anyangle-test.cmps", owner.History.CurrentId);
            window.Close();
        }
    }

    private sealed class AnyAngleTestConnection : IComfyConnection
    {
        public ComfyServerAddress Address { get; } = ComfyServerAddress.Parse("http://127.0.0.1:8188");
        public TimeSpan ConnectionTimeout { get; set; }
        public List<(string, int, int)> Uploads { get; } = [];
        public System.Text.Json.Nodes.JsonObject? Graph { get; private set; }
        public Task<(ComfyServerInfo, ComfyServerCapabilities)> TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            var nodeTypes = PanoramaAnyAngle.Workflow("a.png", "b.png", 192, 144)
                .Select(node => (string)node.Value!["class_type"]!).ToHashSet();
            return Task.FromResult((new ComfyServerInfo("1.0", "test", "test", []),
                new ComfyServerCapabilities
                {
                    NodeTypes = nodeTypes,
                    ModelChoices = new()
                    {
                        ["UNETLoader.unet_name"] = ["qwen_image_2.1_int8_convrot.safetensors"],
                        ["CLIPLoader.clip_name"] = ["qwen3vl_8b_int8_convrot.safetensors"],
                        ["VAELoader.vae_name"] = ["qwen_image_2.1_vae_bf16.safetensors"],
                        ["LoraLoaderModelOnly.lora_name"] = [PanoramaAnyAngle.LoraFile]
                    }
                }));
        }

        public Task<string> UploadPngAsync(string semantic, SKBitmap bitmap, CancellationToken cancellationToken = default)
        {
            Uploads.Add((semantic, bitmap.Width, bitmap.Height));
            return Task.FromResult(semantic + ".png");
        }

        public Task<ComfyExecutionResult> ExecuteAsync(System.Text.Json.Nodes.JsonObject workflow,
            IProgress<AiOperationState>? progress = null, CancellationToken cancellationToken = default)
        {
            Graph = workflow;
            return Task.FromResult(new ComfyExecutionResult("test", JsonDocument.Parse("{}"),
                [new ComfyImageReference("restored.png", "", "output", "12")]));
        }

        public Task<SKBitmap> DownloadAsync(ComfyImageReference image, CancellationToken cancellationToken = default)
        {
            var restored = Pixels.NewColor(192, 144);
            restored.Erase(SKColors.CornflowerBlue);
            return Task.FromResult(restored);
        }
        public void Dispose() { }
    }

    [AvaloniaTheory]
    [InlineData(SceneCameraTarget.Scene)]
    [InlineData(SceneCameraTarget.Background)]
    public async Task Alternate_model_uses_the_viewpoint_pair_and_waits_for_apply(SceneCameraTarget target)
    {
        var uploaded = new List<SKColor>();
        var server = new PartnerImageTests.Connection
        {
            InspectUpload = image => uploaded.Add(image.GetPixel(image.Width / 2, image.Height / 2))
        };
        var window = new MainWindow(null, _ => server) { Width = 1280, Height = 820 };
        var owner = EditorSession.NewCanvas(160, 120, SKColors.White);
        window.Settings.ComfyServerUrl = server.Address.ToString();
        window.Settings.AiTaskEngineIds[AiTaskKind.ImageEdit.ToString()] = "chatgpt-image-2.5";
        await window.AiTasks.TestConnectionAsync(TestContext.Current.CancellationToken);
        window.Settings.SceneCameraRepairModelKey = "chatgpt-image-2.5:False";
        window.PanoramaRenderer = (_, _, _, _) =>
        {
            var frame = Pixels.NewColor(192, 144);
            frame.Erase(SKColors.DarkOrange);
            return frame;
        };
        window.AiTasks.ApiKey = () => "test-only";
        window.Show();
        window.AddSession(owner);
        try
        {
            var token = TestContext.Current.CancellationToken;
            await window.AiTasks.TestConnectionAsync(token);
            var draft = window.StartSceneCamera(analyze: false)!;
            Assert.True(draft.Adopt(new MoGeMap(160, 120, 120, Enumerable.Repeat(4f, 160 * 120).ToArray(),
                new float[160 * 120 * 3]), null, null));
            var history = owner.History.CurrentId;
            Press(window, "CameraMoveMode");
            draft.SetPose(target, new SceneCameraPose { X = .23f });
            Press(window, "CameraOrbitMode");
            var run = FindButton(window, "CameraRestoreAi");
            Press(window, "CameraRestoreAi");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (run.Content?.ToString() == "Restoring viewpoint…" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(15, token);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(window.AiTasks.Operation?.Status == AiOperationStatus.Completed, window.AiTasks.Operation?.Error);
            Assert.Equal(new[] { "apiSource", "referenceImage1" }, server.Uploads);
            Assert.Equal(2, uploaded.Count);
            Assert.Equal(SKColors.White, uploaded[1]);
            if (target == SceneCameraTarget.Scene) Assert.Equal(SKColors.DarkOrange, uploaded[0]);
            var prompt = server.Graphs.Single()["gpt"]!["inputs"]!["prompt"]!.GetValue<string>();
            Assert.Contains("first image", prompt);
            Assert.Contains("second image, the original photograph, as", prompt);
            Assert.Equal(history, owner.History.CurrentId);
            Press(window, "CameraApply");
            Assert.True(owner.ActiveLayer!.IsCameraRestoration);
            Assert.Equal("Restore Viewpoint with AI", owner.History.UndoName);
            Assert.NotEqual(history, owner.History.CurrentId);
            if (target == SceneCameraTarget.Scene)
            {
                using var restored = owner.Flatten();
                Assert.Equal(SKColors.CornflowerBlue, restored.GetPixel(80, 60));
                Assert.Equal(SKColors.CornflowerBlue, restored.GetPixel(159, 60));
            }
        }
        finally
        {
            owner.MarkSaved("camera-ai-test.cmps", owner.History.CurrentId);
            window.Close();
        }
    }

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
            var samples = await Drag(window, new(625, 430), new(439, 456), 24, "room-background");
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
            draft.SetPose(SceneCameraTarget.Background, draft.Settings.Background.Reduced());
            Press(window, "CameraMoveMode");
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
            var spinning = await Drag(window, new(863, 616), new(1037, 596), 24, "room-orbit");
            var comparisonPose = draft.Settings.Subject;
            await CheckBurst(window, draft, new(860, 620), new(882, 613));
            draft.SetPose(SceneCameraTarget.Subject, comparisonPose);
            Press(window, "CameraOrbitMode");
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.Equal(fixedBackground, draft.Settings.Background);
            var objectMissing = window.CameraMissingFraction;
            Assert.True(objectMissing > .0005, $"Chair missing area {objectMissing}");
            using var noFill = Render(draft.Source, draft.Effect, "room-camera-chair.png", "room-camera-chair-mask.png");
            var photoStill = CountDifferences(baseline, noFill, new(30, 28, 355, 195));
            Assert.Equal(0, photoStill);

            Press(window, "CameraBefore");
            Assert.Equal("Show result", Avalonia.Automation.AutomationProperties.GetName(FindButton(window, "CameraBefore")));
            Press(window, "CameraBefore");
            Assert.True(await window.WaitForSceneCameraPreview());
            var pose = draft.Settings.Subject;
            draft.SetPose(SceneCameraTarget.Subject, pose with
            {
                Calibration = pose.Calibration with { Horizon = new(new(.15f, .25f), new(.78f, .24f)) }
            });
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
            var lensPoint = lens.TranslatePoint(lens.TrackBounds.Center, window)!.Value;
            var qualityBeforeSlider = window.CameraQueue.QualityFrames;
            window.MouseDown(lensPoint, MouseButton.Left);
            window.MouseMove(lensPoint + new Vector(18, 0), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.True(window.CameraProfile.Gesture);
            window.MouseUp(lensPoint + new Vector(18, 0), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(await window.WaitForSceneCameraPreview());
            Assert.False(window.CameraProfile.Gesture);
            Assert.Equal(qualityBeforeSlider + 1, window.CameraQueue.QualityFrames);
            Press(window, "CameraReset");
            Assert.True(await window.WaitForSceneCameraPreview());

            SetTarget(window, SceneCameraTarget.Subject);
            Press(window, "CameraOrbitMode");
            var events = await Drag(window, new(900, 535), new(1003, 587), 24, "layered-orbit");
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
    private static async Task<double[]> Drag(MainWindow window, SKPoint start, SKPoint end, int count, string? name = null)
    {
        var a = Screen(window, start);
        var b = Screen(window, end);
        window.MouseDown(a, MouseButton.Left);
        var measurements = new double[count];
        var durations = new List<object>(count);
        var painted = new double[count];
        for (var i = 1; i <= count; i++)
        {
            var now = Stopwatch.GetTimestamp();
            window.MouseMove(a + (b - a) * (i / (double)count), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            var afterEvent = Stopwatch.GetTimestamp();
            Assert.True(await window.WaitForSceneCameraPreview());
            var rendered = Stopwatch.GetTimestamp();
            Assert.True(window.CameraProfile.Gesture);
            Assert.InRange(window.CameraProfile.Width, 1, SceneCameraPlan.GestureEdge);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            measurements[i - 1] = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
            var paintedFrame = window.Canvas.LatestCameraPaint!;
            Assert.Equal(window.CameraQueue.Published, paintedFrame.Order);
            painted[i - 1] = Assert.IsType<double>(paintedFrame.Milliseconds);
            durations.Add(new { paintedMs = painted[i - 1], nativeInputMs = Stopwatch.GetElapsedTime(now, afterEvent).TotalMilliseconds,
                previewWaitMs = Stopwatch.GetElapsedTime(afterEvent, rendered).TotalMilliseconds,
                canvasAndCaptureMs = Stopwatch.GetElapsedTime(rendered).TotalMilliseconds, profile = window.CameraProfile });
        }
        if (name is "room-background" or "layered-orbit") Assert.True(Screenshots.Save(window, "stage6-perf-live-" + name));
        var lastAnchor = window.Canvas.CameraHandleDocumentPosition;
        var liveOrder = window.CameraQueue;
        var released = Stopwatch.GetTimestamp();
        window.MouseUp(b, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(await window.WaitForSceneCameraPreview());
        var releaseFrameMs = Stopwatch.GetElapsedTime(released).TotalMilliseconds;
        Assert.False(window.CameraProfile.Gesture);
        Assert.Equal(liveOrder.QualityFrames + 1, window.CameraQueue.QualityFrames);
        Assert.Equal(window.CameraQueue.Requested, window.CameraQueue.Published);
        var drift = (window.Canvas.CameraHandleDocumentPosition - lastAnchor).Length;
        Assert.InRange(drift, 0, .001f);
        if (name is "room-background" or "layered-orbit") Assert.True(Screenshots.Save(window, "stage6-perf-settled-" + name));
        if (name != null)
        {
            Write("profile-" + name + ".json", new { raw = durations, nativeP95 = P95(painted), harnessP95 = P95(measurements) });
            using var pixels = window.CopyCameraPreviewPixels()!;
            var effect = window.DisplayedSceneCamera!;
            using var reference = SceneCameraRenderer.Prepare(window.Session!.Document, effect, interactive: true);
            using var rest = reference.Render(effect.Settings, effect.Fill, true, CancellationToken.None);
            var errors = CountDifferences(pixels, rest.Image, pixels.Info.Rect);
            Assert.Equal(0, errors);
            Write("release-" + name + ".json", new { releaseFrameMs, drift, qualityWidth = pixels.Width,
                differencesFromQualityWithoutGesture = errors, queue = window.CameraQueue });
        }
        return measurements;
    }
    private static async Task CheckBurst(MainWindow window, SceneCameraDraft draft, SKPoint start, SKPoint end)
    {
        var a = Screen(window, start);
        var b = Screen(window, end);
        var first = window.CameraQueue;
        var observed = new List<(long Number, double Time)>();
        var count = 0;
        var begun = Stopwatch.GetTimestamp();
        window.MouseDown(a, MouseButton.Left);
        for (var i = 1; i <= 36; i++)
        {
            window.MouseMove(a + (b - a) * (i / 36d), RawInputModifiers.LeftMouseButton);
            // Invoke the same handler that receives the native canvas event, in one dispatcher slice.
            // Headless's public mouse helpers pump the dispatcher between calls, which serializes the workload.
            var pose = draft.Settings.Subject;
            window.Canvas.CameraChanged!(pose with { Yaw = pose.Yaw - .015f });
            window.Canvas.CameraChanged!(pose with { Yaw = pose.Yaw - .008f });
            window.Canvas.CameraChanged!(pose);
            var state = window.CameraQueue;
            Assert.InRange(state.Pending, 0, 1);
            count = Math.Max(count, state.Pending);
            if (observed.Count == 0 || state.Published != observed[^1].Number)
                observed.Add((state.Published, Stopwatch.GetElapsedTime(begun).TotalMilliseconds));
            await Task.Delay(8);
            if (i % 6 == 0)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var shot = window.CaptureRenderedFrame();
                Assert.NotNull(shot);
            }
        }
        var beforeUpMs = Stopwatch.GetElapsedTime(begun).TotalMilliseconds;
        window.MouseUp(b, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(await window.WaitForSceneCameraPreview());
        var final = window.CameraQueue;
        Assert.True(final.LiveFrames - first.LiveFrames > 4);
        Assert.True(final.Replaced - first.Replaced > 1);
        Assert.Equal(final.Requested, final.Published);
        Assert.Equal(0, final.Pending);
        Assert.Equal(first.QualityFrames + 1, final.QualityFrames);
        Assert.True(observed.Zip(observed.Skip(1)).All(pair => pair.First.Number < pair.Second.Number));
        var maxGap = observed.Zip(observed.Skip(1)).Select(pair => pair.Second.Time - pair.First.Time).DefaultIfEmpty(beforeUpMs).Max();
        Write("burst.json", new { nativePointerMoves = 36, handlerBursts = 108, beforeUpMs, maxGap, maxObservedPending = count, betweenFrames = observed.Select(x => new { x.Number, x.Time }), first, final });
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
