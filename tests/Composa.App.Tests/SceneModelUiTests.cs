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

public sealed class SceneModelUiTests
{
    [AvaloniaFact]
    public async Task Real_room_glb_honors_occlusion_and_reopens_in_a_combined_project_without_source_file()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_MODEL_QA") is not { } qa) return;
        var analyzer = new MoGeDepth(Path.Combine(qa, "cache-" + Guid.NewGuid().ToString("N")));
        var window = new MainWindow(analyzer) { Width = 1430, Height = 904 };
        window.Show();
        var resultPath = Path.Combine(qa, "Composa · Scene Geometry Showcase.cmps");
        var detachedFolder = Directory.CreateDirectory(Path.Combine(qa, "detached-" + Guid.NewGuid().ToString("N"))).FullName;
        var origin = Path.Combine(detachedFolder, "Orient 23.glb");
        File.Copy(Input("Orient 23.glb"), origin);
        try
        {
            var owner = (await window.OpenPath(Input("room-rgb.png")))!;
            owner.ChangeColorDepth(ColorDepth.Sixteen);
            owner.ConvertColorProfile(RgbProfile.DisplayP3, flatten: false);
            var reference = owner.ActiveLayer!;
            using var before = owner.Flatten();
            Save(before, "room-original.png");
            var revision = owner.Revision;
            foreach (var damaged in new[] { "truncated.glb", "unsupported.glb" })
                await Assert.ThrowsAsync<InvalidDataException>(() => window.ImportSceneModelFromPath(Input(damaged), analyze: false));
            Assert.Single(owner.Document.Layers);
            Assert.Equal(revision, owner.Revision);
            var draft = (await window.ImportSceneModelFromPath(origin, analyze: false))!;
            Assert.NotNull(draft);
            Assert.Single(owner.Document.Layers);
            var time = Stopwatch.StartNew();
            Assert.True(await window.AnalyzeSceneModel());
            Assert.True(await window.WaitSceneModel());
            var inferMs = time.Elapsed.TotalMilliseconds;
            Assert.Equal(1, analyzer.InferenceCount);

            var place = Relative(owner, .695f, .875f);
            Tap(window, At(window, place));
            Assert.True(await window.WaitSceneModel());
            Assert.InRange(SKPoint.Distance(place, Relative(owner, draft.Controls.Position.X, draft.Controls.Position.Y)), 0, .8f);
            draft.Set(draft.Controls with { Size = .24f, Shadow = .48f, Softness = 6, OcclusionBias = .018f });
            var anchorScreen = At(window, place);
            var turnHandle = anchorScreen + new Vector(-39, -40);
            var samples = new List<double>();
            window.MouseDown(turnHandle, MouseButton.Left);
            for (var i = 1; i <= 16; i++)
            {
                var stamp = Stopwatch.GetTimestamp();
                window.MouseMove(turnHandle + new Vector(i * 1.45, 0), RawInputModifiers.LeftMouseButton);
                Assert.True(await window.WaitSceneModel());
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                samples.Add(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
            }
            window.MouseUp(turnHandle + new Vector(16 * 1.45, 0), MouseButton.Left);
            Assert.True(await window.WaitSceneModel());
            Assert.InRange(draft.Controls.Yaw, 35, 42);
            Assert.Equal(1, analyzer.InferenceCount);
            Assert.True(Screenshots.Save(window, "stage7-glb-room-properties"));
            var recipe = draft.Controls;
            var off = draft.Bake(recipe with { Occlude = false }, DocumentLimits.MaxSide, false);
            var on = draft.Bake(recipe, DocumentLimits.MaxSide, false);
            using var noOcclusion = DocumentRenderer.Flatten(draft.Preview(off));
            using var photoOcclusion = DocumentRenderer.Flatten(draft.Preview(on));
            Save(noOcclusion, "room-glb-no-occlusion.png");
            Save(photoOcclusion, "room-glb-photo-depth.png");
            var occludedPixels = 0;
            var reconstructed = 0;
            for (var y = 250; y < owner.Document.Height; y++)
                for (var x = 500; x < owner.Document.Width; x++)
                {
                    var b = before.GetPixel(x, y);
                    var v = noOcclusion.GetPixel(x, y);
                    var c = photoOcclusion.GetPixel(x, y);
                    if (Math.Abs(v.Red - c.Red) + Math.Abs(v.Green - c.Green) + Math.Abs(v.Blue - c.Blue) > 12) occludedPixels++;
                    if (c == b && Math.Abs(v.Red - b.Red) + Math.Abs(v.Green - b.Green) + Math.Abs(v.Blue - b.Blue) > 25) reconstructed++;
                }
            Assert.True(occludedPixels > 500, $"Photo depth only changed {occludedPixels}px.");
            Assert.True(reconstructed > 250, $"The photograph shows through at only {reconstructed}px.");
            var linked = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Linked Draft");
            linked.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, window.Sessions.Count);
            Assert.Equal(recipe, draft.Controls);
            Press(window, "SceneModelApply");
            await Until(() => window.Sessions.Count == 1 && owner.ActiveLayer?.SceneModel != null);
            var layer = owner.ActiveLayer!;
            var modelId = layer.Id;
            owner.Undo();
            Assert.Null(owner.Document.Find(modelId));
            owner.Redo();
            Assert.Equal(recipe, owner.Document.Find(modelId)!.SceneModel!.Controls);

            // The second original photograph is a transparent mug cutout on top of the other scene elements.
            var cup = ImageFiles.Load(Input("mug-cutout.png"), preserveProfile: true);
            var mug = owner.AddImageLayer("Foreground · real mug with handle opening", cup, fit: false);
            mug.Transform = new LayerTransform { X = 118, Y = 454, Width = 333, Height = 334 };
            owner.InvalidateAll();
            owner.NotifyLayersChanged();
            var shadows = window.StartGeometricHarmonize()!;
            Assert.NotNull(shadows);
            Assert.True(await window.WaitGeometricHarmonize());
            var floor = MockupQuad.FromCorners([new(335, 510), new(935, 520), new(1250, 846), new(24, 846)]);
            var shadowRecipe = (shadows.Settings with
            {
                Plane = floor,
                First = new(221, 752),
                Second = new(321, 752),
                Contact = new(.38f, 7, 0xff2e2623),
                Cast = new(.37f, 11, 0xff2e2623)
            }).WithEnd(new(438, 789));
            shadows.Set(shadowRecipe);
            Press(window, "HarmonizeApply");
            await Until(() => owner.Document.Find(mug.Id)?.GeometryHarmonize != null);

            owner.SelectLayer(mug.Id);
            var print = window.StartSmartMockup(fromPhoto: true)!;
            Assert.Equal(mug.Id, print.Current.Receiver);
            print.ReplaceContent(ProjectFile.Load(Input("North Field · replaceable artwork.cmps")));
            var label = MockupQuad.FromCorners([new(162, 553), new(347, 556), new(339, 702), new(165, 704)]);
            var matter = MockupSurfaceDetails.Create(MockupSurfaceKind.Cylinder, label);
            Assert.True(print.SetSurfaceGeometry(label, matter));
            print.SetLighting(.72);
            Press(window, "MockupCompactApply");
            Assert.Equal(MockupSurfaceKind.Cylinder, owner.ActiveLayer!.SmartMockup!.Shape!.Kind);

            var adjustment = owner.AddAdjustmentLayer(new ExposureAdjustment { Exposure = -.28 });
            var range = new SceneDepthDraft(owner, SceneDepthKind.RangeMask, adjustment);
            range.SetControls(range.Controls with { Near = .65, Far = 1, Feather = .14 });
            Assert.True(range.Adopt(range.CaptureInput(), draft.Map!));
            owner.ApplySceneDepth(range);
            var lighting = new SceneDepthDraft(owner, SceneDepthKind.SceneLight);
            lighting.SetControls(lighting.Controls with
            {
                Light = new SceneLightControls
                {
                    Position = new(.17f, .30f),
                    Aim = new(.66f, .43f),
                    Intensity = 1.08f,
                    Depth = -.18f,
                    Area = .77f,
                    Softness = .48f,
                    Rays = .12f,
                    Color = 0xffffe4cd
                }
            });
            Assert.True(lighting.Adopt(lighting.CaptureInput(), draft.Map!));
            lighting.Paint(new(511, 299), new(540, 304), 16, true);
            owner.ApplySceneDepth(lighting);

            var text = owner.AddText(new(52, 69), new TextStyle { Text = "DEPTH PREVIEW", Size = 28, Bold = true, Color = 0xffede8dd });
            owner.FinishText();
            var camera = window.StartSceneCamera(analyze: false)!;
            Assert.True(camera.Adopt(draft.Map!, null, camera.Settings.SubjectLayer));
            camera.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { Anchor = new(.695f, .875f), Lens = 1.035f });
            Assert.True(camera.Commit());
            Press(window, "CameraCancel");
            Assert.Contains(text.Id, SceneCameraPlan.OverlayLayers(owner.Document).Select(item => item.Id));
            using var combined = owner.Flatten();
            Save(combined, "combined-export-p3.png");
            Assert.Null(await window.SaveTo(owner, resultPath));
            var archiveHash = string.Empty;
            using (var zip = ZipFile.OpenRead(resultPath))
            {
                var entry = Assert.Single(zip.Entries, e => e.Name.EndsWith(".glb", StringComparison.Ordinal));
                using var stream = entry.Open();
                archiveHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                Assert.Single(zip.Entries, e => e.Name.EndsWith(".dmap", StringComparison.Ordinal));
            }
            File.Move(origin, origin + ".detached");
            Assert.False(File.Exists(origin));
            Menu(window, "Close Project");
            await Until(() => !window.Sessions.Contains(owner));
            var reopened = (await window.OpenPath(resultPath))!;
            Assert.Equal(recipe, reopened.Document.Find(modelId)!.SceneModel!.Controls);
            Assert.Contains(reopened.Document.AllLayers(), l => l.SceneDepth?.Kind == SceneDepthKind.SceneLight);
            Assert.Contains(reopened.Document.AllLayers(), l => l.GeometryHarmonize != null);
            Assert.Contains(reopened.Document.AllLayers(), l => l.SmartMockup?.Shape != null);
            Assert.NotNull(reopened.Document.SceneCamera);
            using var restored = reopened.Flatten();
            var reopenDiff = 0;
            for (var y = 30; y < restored.Height; y += 7)
                for (var x = 30; x < restored.Width; x += 7)
                {
                    var a = combined.GetPixel(x, y); var b = restored.GetPixel(x, y);
                    reopenDiff = Math.Max(reopenDiff, Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue))));
                }
            Assert.InRange(reopenDiff, 0, 1);
            var ordered = reopened.Document.Find(modelId)!;
            reopened.SelectLayer(ordered.Id);
            Menu(window, "Edit 3D Model…");
            var reEdit = window.EditSceneModel()!;
            Assert.NotNull(reEdit);
            Assert.True(await window.WaitSceneModel());
            Assert.Equal(recipe, reEdit.Controls);
            Assert.Equal(1, analyzer.InferenceCount);
            Press(window, "SceneModelCancel");
            await Until(() => !window.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "SceneModelCancel"));
            Assert.True(Screenshots.Save(window, "stage7-combined-document"));
            File.WriteAllText(Path.Combine(qa, "combined-proof.json"), JsonSerializer.Serialize(new
            {
                inferMs,
                occludedPixels,
                reconstructed,
                sourceFileAbsent = !File.Exists(origin),
                archiveHash,
                reopenDiff,
                layerCount = reopened.Document.AllLayers().Count(),
                fixture = resultPath,
                p95Headless = samples.Order().ElementAt((int)Math.Ceiling(.95 * samples.Count) - 1),
                samples,
                profile = reopened.Document.Profile.Name,
                depth = reopened.Document.Depth.ToString(),
                inferences = analyzer.InferenceCount
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "SceneModelCancel") is { } cancel)
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var owner in window.Sessions) owner.MarkEmbeddedSaved();
            window.Close();
        }
        return;

        string Input(string basename) => Path.Combine(qa, "inputs", basename);
        void Save(SKBitmap bmp, string basename) => ImageFiles.Save(bmp, Path.Combine(qa, basename), ExportFormat.Png);
    }

    private static SKPoint Relative(EditorSession session, float x, float y) => new(x * session.Document.Width, y * session.Document.Height);
    private static Point At(MainWindow window, SKPoint p) => window.Canvas.TranslatePoint(window.Canvas.ToScreen(p), window)!.Value;
    private static void Tap(MainWindow window, Point p)
    {
        window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
    private static void Press(MainWindow window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        Assert.True(button.IsEnabled, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    private static void Menu(MainWindow window, string name)
    {
        window.GetVisualDescendants().OfType<Menu>().Single().Items.OfType<MenuItem>()
            .SelectMany(m => m.Items.OfType<MenuItem>()).Single(i => i.Header?.ToString() == name)
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    private static async Task Until(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!ready() && DateTime.UtcNow < until) await Task.Delay(8);
        Assert.True(ready());
    }
}
