using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneCameraTests
{
    private static string? Evidence => Environment.GetEnvironmentVariable("COMPOSA_SCENE_CAMERA_QA");
    private static string Input(string name) => Path.Combine(Evidence!, "inputs", name);
    private static JsonDocument Config(string name) => JsonDocument.Parse(File.ReadAllText(Input(name + ".json")));

    [Fact]
    public void An_isolated_depth_sample_in_the_sky_does_not_render_a_floating_patch()
    {
        const int width = 96, height = 64;
        var owner = EditorSession.NewCanvas(width, height, SKColors.SteelBlue);
        var cancellation = CancellationToken.None;
        using var clean = Render(false);
        using var speckled = Render(true);

        Assert.Contains(clean.Image.Pixels, pixel => pixel.Alpha == 255);
        Assert.Equal(clean.Image.Bytes, speckled.Image.Bytes);

        SceneCameraFrame Render(bool speck)
        {
            var z = Enumerable.Range(0, width * height).Select(i => i % width < 45 ? 3f : 0f).ToArray();
            if (speck) z[31 * width + 63] = 3;
            var map = new MoGeMap(width, height, 80, z, new float[z.Length * 3]);
            var draft = new SceneCameraDraft(owner);
            Assert.True(draft.Adopt(map, null, null));
            draft.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { X = .1f, Z = .45f, KeepSize = false });
            var effect = draft.Effect;
            using var plan = SceneCameraRenderer.Prepare(draft.Source, effect, interactive: false, cancellation);
            return plan.Render(effect.Settings, null, includeMissing: false, cancellation);
        }
    }

    [Fact]
    public void Repair_mask_reaches_inside_the_near_side_of_a_depth_step()
    {
        const int width = 160, height = 120;
        var owner = EditorSession.NewCanvas(width, height, SKColors.White);
        var draft = new SceneCameraDraft(owner);
        var depths = Enumerable.Range(0, width * height).Select(i => i % width is >= 60 and < 100 ? 3f : 8f).ToArray();
        var map = new MoGeMap(width, height, 120, depths, new float[depths.Length * 3]);
        Assert.True(draft.Adopt(map, null, null));
        draft.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { X = .14f });
        var effect = draft.Effect;
        using var plan = SceneCameraRenderer.Prepare(draft.Source, effect, interactive: false);
        using var preview = plan.Render(effect.Settings, null, includeMissing: true, CancellationToken.None);
        using var repair = plan.RenderForRepair(effect.Settings, null, CancellationToken.None);

        Assert.Equal(255, preview.Image.GetPixel(80, 60).Alpha);
        Assert.Equal(0, preview.Missing!.GetPixel(80, 60).Alpha);
        Assert.Equal(255, repair.Missing!.GetPixel(80, 60).Alpha);
        Assert.Equal(0, repair.Missing.GetPixel(63, 60).Alpha);
        Assert.Equal(0, repair.Missing.GetPixel(120, 60).Alpha);
        Assert.True(repair.MissingPixels > preview.MissingPixels);
    }

    [Theory]
    [InlineData(1, 1, 1, false)]
    [InlineData(2, 2, 4, false)]
    [InlineData(2, 2, 1, true)]
    [InlineData(3, .4f, 1, true)]
    [InlineData(-1, 1, 1, true)]
    public void Repair_detects_area_expansion_anisotropy_and_reversed_winding(float x, float y, float lensArea, bool expected)
    {
        Assert.Equal(expected, SceneCameraProjection.ExcessiveStretch(1, 0, 0, 1, x, 0, 0, y, x * y, lensArea));
    }

    [Theory]
    [InlineData(SKColorType.Rgba8888)]
    [InlineData(SKColorType.Bgra8888)]
    public void Restored_view_is_pinned_and_round_trips_as_one_undoable_edit(SKColorType colorType)
    {
        const int width = 64, height = 48;
        var owner = EditorSession.NewCanvas(width, height, SKColors.White);
        var sourceLayer = owner.ActiveLayer!.Id;
        var draft = new SceneCameraDraft(owner);
        Assert.True(draft.Adopt(Flat(width, height, 48, 4), null, null));
        draft.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { Yaw = 17, X = .1f });
        var restored = new SKBitmap(Pixels.WorkingInfo(width, height, owner.Document.WorkingDepth, owner.Document.Profile).WithColorType(colorType));
        restored.Erase(SKColors.CornflowerBlue);
        var history = owner.History.Count;
        Assert.True(draft.Commit(restored));
        Assert.Equal(history + 1, owner.History.Count);
        Assert.NotNull(owner.Document.Find(sourceLayer));
        Assert.True(owner.ActiveLayer!.IsCameraRestoration);
        Assert.Equal(1f, owner.ActiveLayer.HitCoverage(new(10, 10)));
        Assert.Equal(SKColorType.Rgba8888, owner.ActiveLayer.Pixels!.ColorType);
        using var visible = owner.Flatten();
        Assert.Equal(SKColors.CornflowerBlue, visible.GetPixel(0, 0));
        Assert.Equal(SKColors.CornflowerBlue, visible.GetPixel(width - 1, height - 1));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".cmps");
        try
        {
            ProjectFile.Save(owner.Document, path);
            var reopened = new EditorSession(ProjectFile.Load(path));
            Assert.True(reopened.ActiveLayer!.IsCameraRestoration);
            using var saved = reopened.Flatten();
            Assert.Equal(visible.GetPixel(0, 0), saved.GetPixel(0, 0));
            var next = new SceneCameraDraft(reopened);
            Assert.DoesNotContain(next.Source.Layers, layer => layer.IsCameraRestoration);
            next.SetPose(SceneCameraTarget.Scene, new SceneCameraPose { Yaw = -8 });
            Assert.True(next.Commit());
            Assert.False(reopened.Document.Layers.Single(layer => layer.IsCameraRestoration).Visible);
        }
        finally { File.Delete(path); }
        owner.Undo();
        Assert.Null(owner.Document.SceneCamera);
        Assert.Equal(sourceLayer, owner.ActiveLayer!.Id);
    }

    [Fact]
    public void Dolly_preserves_scale_at_the_anchor_and_guides_calibrate_the_source()
    {
        const int w = 600, h = 400;
        var map = Flat(w, h, focal: 400, 4);
        var anchor = new SKPoint(300, 200);
        var left = new SKPoint(250, 200);
        var right = new SKPoint(350, 200);
        var pose = new SceneCameraPose { Z = .22f, KeepSize = true };
        var dolly = new SceneCameraProjection(map, w, h, pose);
        Assert.InRange((dolly.Project(right, 4)!.Value - dolly.Project(left, 4)!.Value).Length, 99.999f, 100.001f);
        Assert.Equal(anchor, dolly.Project(anchor, 4));
        Assert.True(dolly.Angle > dolly.SourceAngle);
        var without = new SceneCameraProjection(map, w, h, pose with { KeepSize = false });
        Assert.True(without.Project(right, 4)!.Value.X > dolly.Project(right, 4)!.Value.X);
        var orbit = new SceneCameraProjection(map, w, h, new SceneCameraPose { Yaw = 13, Pitch = -5 });
        Assert.InRange((orbit.Project(anchor, 4)!.Value - anchor).Length, 0, .0001f);

        SceneImageLine Line(float ax, float ay, float bx, float by) => new(new(ax / w, ay / h), new(bx / w, by / h));
        var calibration = new SceneCameraCalibration
        {
            Horizon = Line(50, 196, 550, 204),
            FirstA = Line(0, 250, 200, 350), FirstB = Line(0, 150, 200, 50),
            SecondA = Line(350, 340, 600, 240), SecondB = Line(400, 80, 600, 160),
            KnownSegment = Line(200, 200, 400, 200), KnownMetres = 2.5f
        };
        var estimate = new SceneCameraProjection(map, w, h, new SceneCameraPose { Calibration = calibration });
        Assert.True(estimate.UsedLinesForFocal);
        Assert.NotNull(estimate.MetresPerDepth);
        Assert.InRange(estimate.MetresPerDepth.Value,
            2.5f * estimate.SourceFocal / (4 * 200) - .0001f, 2.5f * estimate.SourceFocal / (4 * 200) + .0001f);
        var leveled = new SceneCameraProjection(map, w, h, new SceneCameraPose { X = .1f, Calibration = calibration });
        var raw = new SceneCameraProjection(map, w, h, new SceneCameraPose { X = .1f, Calibration = calibration with { Horizon = null, FirstB = null } });
        Assert.True(Math.Abs(leveled.Project(anchor, 4)!.Value.Y - raw.Project(anchor, 4)!.Value.Y) > .05f);
    }

    [Fact]
    public void Partition_reprojects_only_the_target_and_retains_profile_alpha_fill_and_history()
    {
        const int w = 240, h = 156;
        var image = Pixels.NewWorkingColor(w, h, ColorDepth.Sixteen, RgbProfile.DisplayP3);
        image.Erase(new SKColor(20, 40, 220, 255));
        var layer = Layer.Raster("Background", image);
        var doc = new Document(w, h) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        doc.InsertAboveActive(layer);
        var subjectPixels = Pixels.NewLike(image, 42, 46);
        subjectPixels.Erase(new SKColor(224, 18, 23, 180));
        var obj = Layer.Raster("Object", subjectPixels, 95, 49);
        doc.InsertAboveActive(obj);
        var owner = new EditorSession(doc);
        var draft = new SceneCameraDraft(owner);
        draft.SetObject(obj.Id, currentSelection: false);
        var map = Flat(w, h, 210, 4);
        Assert.True(draft.Adopt(map, null, obj.Id));
        draft.SetPose(SceneCameraTarget.Subject, draft.Settings.Subject with { X = .09f, Yaw = 7, Lens = 1.04f });
        var fill = Pixels.NewLike(image, w, h);
        fill.Erase(new SKColor(43, 75, 98, 200));
        draft.SetFill(fill);
        Assert.True(draft.Commit());
        using var picture = owner.Flatten();
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(picture));
        Assert.Equal(ColorDepth.Sixteen, Pixels.DepthOf(picture));
        Assert.Equal(image.GetPixel(15, 15), picture.GetPixel(15, 15));
        using var stream = new MemoryStream();
        ProjectFile.Write(owner.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream);
        Assert.NotNull(loaded.SceneCamera);
        Assert.Equal(draft.Settings, loaded.SceneCamera!.Settings);
        Assert.Equal(200, loaded.SceneCamera.Fill!.GetPixel(0, 0).Alpha);
        Assert.Equal(draft.Revision, loaded.SceneCamera.SourceRevision);
        using var reopened = DocumentRenderer.Flatten(loaded);
        Assert.Equal(picture.GetPixel(110, 70), reopened.GetPixel(110, 70));
        owner.Undo();
        Assert.Null(owner.Document.SceneCamera);
        owner.Redo();
        Assert.NotNull(owner.Document.SceneCamera);
        var stale = new SceneCameraDraft(owner);
        owner.SelectAll();
        Assert.False(stale.Adopt(map, null, obj.Id));
    }

    [Fact]
    public void Renderer_matches_independent_calibrated_views_and_tracks_a_surface_label()
    {
        if (Evidence == null) return;
        using var spec = Config("synthetic");
        var config = spec.RootElement;
        var w = config.GetProperty("width").GetInt32();
        var h = config.GetProperty("height").GetInt32();
        var focal = config.GetProperty("focal").GetSingle();
        var anchor = Point(config.GetProperty("anchor"));
        var map = new MoGeMap(w, h, focal, Floats("base-depth"), new float[w * h * 3]);
        var objMap = new MoGeMap(w, h, focal, Floats("base-object-depth"), new float[w * h * 3]);
        var backMap = new MoGeMap(w, h, focal, Floats("base-background-depth"), new float[w * h * 3]);
        var sourceCorners = config.GetProperty("labelSource").EnumerateArray().Select(Point).ToArray();
        var sourceDepths = config.GetProperty("labelDepth").EnumerateArray().Select(p => p.GetSingle()).ToArray();
        var metrics = new List<object>();
        foreach (var name in new[] { "lens", "shift", "orbit", "background-lens" })
        {
            var doc = new Document(w, h);
            var portrait = name == "orbit" ? "base-object" : "base";
            Guid? obj = null;
            if (name == "background-lens")
            {
                doc.InsertAboveActive(Layer.Raster("Calibrated background", Load("base-background")));
                var item = Layer.Raster("Calibrated object", Load("base-object"));
                doc.InsertAboveActive(item);
                obj = item.Id;
            }
            else doc.InsertAboveActive(Layer.Raster("Reference source", Load(portrait)));
            var working = name == "orbit" ? objMap : map;
            var camera = new SceneCameraProjection(working, w, h, new() { Anchor = anchor });
            var pose = name switch
            {
                "lens" => new SceneCameraPose { Lens = 1.15f },
                "shift" => new SceneCameraPose { Anchor = anchor, X = .27f / camera.AnchorDepth, Y = .03f / camera.AnchorDepth },
                "orbit" => new SceneCameraPose { Anchor = anchor, Yaw = 7 },
                _ => new SceneCameraPose { Lens = 1.13f },
            };
            var layer = name == "background-lens" ? SceneCameraTarget.Background : SceneCameraTarget.Scene;
            var settings = new SceneCameraSettings { SubjectLayer = obj }.With(layer, pose);
            var effect = new SceneCameraEffect(settings, working, w, h, 0, BackgroundMap: obj.HasValue ? backMap : null);
            using var plan = SceneCameraRenderer.Prepare(doc, effect, interactive: false);
            using var frame = plan.Render(settings, null, true, CancellationToken.None);
            using var truth = Load(name);
            var score = Score(frame.Image, truth, frame.Missing!);
            Save(frame.Image, "analytic-" + name + ".png");
            Save(frame.Missing!, "analytic-" + name + "-missing.png");
            var expected = config.GetProperty("cases").GetProperty(name).GetProperty("points").EnumerateArray().Select(Point).ToArray();
            var proj = new SceneCameraProjection(working, w, h, pose);
            var cornerError = sourceCorners.Select((p, i) => (proj.Project(p, sourceDepths[i])!.Value - expected[i]).Length).ToArray();
            if (name != "background-lens") Assert.True(cornerError.Max() < .022f, $"{name}: {string.Join(", ", cornerError)}");
            Assert.True(score.overlap > .70, $"{name}: overlap={score.overlap}");
            Assert.True(score.mae < 15, $"{name}: MAE={score.mae}");
            var pivot = new SKPoint(anchor.X * w, anchor.Y * h);
            var pivotError = name == "orbit" ? (proj.Project(pivot, proj.AnchorDepth)!.Value - pivot).Length : (float?)null;
            if (pivotError.HasValue) Assert.InRange(pivotError.Value, 0, .0001f);
            metrics.Add(new { name, score.overlap, score.mae, coverageMissing = frame.MissingFraction,
                quadrants = score.quadrants, cornerError = name == "background-lens" ? null : cornerError, pivotError });
        }

        var owner = new EditorSession(new Document(w, h));
        var plane = owner.AddImageLayer("Receiver", Load("base-object"), fit: false);
        var stamp = Pixels.NewColor(120, 76);
        stamp.Erase(new SKColor(254, 20, 253));
        var print = owner.AddImageLayer("Surface graphic", stamp, fit: false);
        var mockup = new SmartMockupDraft(owner, plane, print);
        var corners = MockupQuad.FromCorners(sourceCorners);
        mockup.SetSurface(corners);

        owner.ApplySmartMockup(mockup);
        var attached = owner.ActiveLayer!;
        Assert.Equal(plane.Id, attached.SmartMockup!.Receiver);
        var poseObject = new SceneCameraPose { Anchor = anchor, Yaw = 7 };
        var settingsObject = new SceneCameraSettings { SubjectLayer = plane.Id, Subject = poseObject };
        var effectObject = new SceneCameraEffect(settingsObject, objMap, w, h, 0);
        using var attachedPlan = SceneCameraRenderer.Prepare(owner.Document, effectObject, interactive: false);
        using var render = attachedPlan.Render(settingsObject, null, true, CancellationToken.None);
        Save(render.Image, "analytic-attached-graphic.png");
        var mid = new SKPoint(sourceCorners.Average(x => x.X), sourceCorners.Average(x => x.Y));
        var geometry = new SceneCameraProjection(objMap, w, h, poseObject);
        var dest = geometry.Project(mid, SceneCameraProjection.SampleDepth(objMap, mid.X / w, mid.Y / h))!.Value;
        var magenta = render.Image.GetPixel((int)dest.X, (int)dest.Y);
        Assert.True(magenta.Red > 220 && magenta.Blue > 220 && magenta.Green < 70);
        Write("analytic-metrics.json", new { views = metrics, linkedGraphic = new { centre = dest, sampled = magenta.ToString(), attachedId = attached.Id } });
    }

    [Fact]
    public async Task Actual_stereo_pairs_measure_editor_reprojection_after_rectification()
    {
        if (Evidence == null) return;
        var analyzer = new MoGeDepth(Path.Combine(Evidence, "cache-stereo-" + Guid.NewGuid().ToString("N")));
        var report = new List<object>();
        foreach (var name in new[] { "Piano", "Playtable" })
        {
            using var config = Config(name);
            var focal = config.RootElement.GetProperty("cam0")[0][0].GetSingle();
            var baseline = config.RootElement.GetProperty("baseline_m").GetSingle();
            var principalOffset = config.RootElement.GetProperty("doffs").GetSingle();
            var depth = Floats(name + "-depth");
            var disparity = Floats(name + "-disparity");
            var dy = Floats(name + "-vertical");
            using var left = Load(name + "-left");
            using var right = Load(name + "-right");
            using var mask = SKBitmap.Decode(Input(name + "-nocc.png"));
            var w = left.Width;
            var h = left.Height;
            var measured = await analyzer.Analyze(left, CancellationToken.None);
            var known = new MoGeMap(w, h, focal, depth, new float[depth.Length * 3]);
            var calibration = new List<float>();
            var holdout = new List<(int X, int Y, int I, float Model)>();
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (depth[i] <= 0 || mask.GetPixel(x, y).Red < 254) continue;
                var sample = SceneCameraProjection.SampleDepth(measured, (x + .5f) / w, (y + .5f) / h);
                if (sample <= 0) continue;
                if (x < w / 4) calibration.Add(depth[i] / sample);
                else holdout.Add((x, y, i, sample));
            }
            calibration.Sort();
            var scale = calibration[calibration.Count / 2];
            var focalMeasured = measured.Focal * w / measured.Width;
            var depthMeasured = measured.Depth.Select(value => value * scale).ToArray();
            var fitted = new MoGeMap(measured.Width, measured.Height, focal * measured.Width / w, depthMeasured, measured.Normal);
            var shifts = new List<object>();
            foreach (var entry in new[] { (Name: "truth-depth", Depth: known), (Name: "moge", Depth: fitted) })
            {
                var doc = new Document(w, h);
                doc.InsertAboveActive(Layer.Raster("Left camera", left));
                var original = new SceneCameraProjection(entry.Depth, w, h, new SceneCameraPose());
                var pose = new SceneCameraPose { X = baseline / original.AnchorDepth };
                var projection = new SceneCameraProjection(entry.Depth, w, h, pose);
                var settings = new SceneCameraSettings { Scene = pose };
                var effect = new SceneCameraEffect(settings, entry.Depth, w, h, 0);
                using var plan = SceneCameraRenderer.Prepare(doc, effect, false);
                using var drawn = plan.Render(settings, null, true, CancellationToken.None);
                using var aligned = Pixels.NewLike(drawn.Image, w, h);
                using (var canvas = new SKCanvas(aligned))
                    canvas.DrawImage(Pixels.ImageOf(drawn.Image), principalOffset, 0, new SKSamplingOptions(SKFilterMode.Linear));
                Save(aligned, name + "-" + entry.Name + "-editor.png");
                Save(drawn.Missing!, name + "-" + entry.Name + "-missing.png");

                var errors = new List<float>();
                var errorVertical = new List<float>();
                foreach (var (x, y, i, z) in holdout)
                {
                    var target = projection.Project(new(x + .5f, y + .5f), entry.Name == "moge" ? z * scale : depth[i]);
                    if (target == null) continue;
                    errors.Add(Math.Abs(target.Value.X + principalOffset - (x + .5f - disparity[i])));
                    if (float.IsFinite(dy[i])) errorVertical.Add(Math.Abs(dy[i]));
                }
                errors.Sort(); errorVertical.Sort();
                if (entry.Name == "truth-depth") Assert.True(errors[errors.Count * 95 / 100] < .002f);
                Assert.True(errors.Count > 8000);
                var score = Score(aligned, right, drawn.Missing!);
                shifts.Add(new { entry.Name, p50X = errors[errors.Count / 2], p95X = errors[errors.Count * 95 / 100],
                    n = errors.Count, p50ResidualVertical = errorVertical[errorVertical.Count / 2], score.overlap, score.mae,
                    missingBeforePrincipalShift = drawn.MissingFraction, score.quadrants });
            }
            report.Add(new { name, w, h, focal, modelFocal = focalMeasured, baseline, principalOffset, scale, shifts });
        }
        Write("stereo-metrics.json", new { report, inferences = analyzer.InferenceCount });
    }

    [Fact]
    public void Only_the_upper_independent_title_is_pinned_and_scene_clipping_stays_intact()
    {
        const int w = 320, h = 210;
        var owner = new EditorSession(new Document(w, h));
        var buried = owner.AddText(new SKPoint(85, 105), new TextStyle { Text = "BURIED", Size = 23, Color = 0xffff00ff });
        var colors = Pixels.NewColor(190, 125);
        colors.Erase(new SKColor(50, 116, 180));
        var photo = Layer.Raster("Opaque photo", colors, 65, 62);
        owner.Document.InsertAboveActive(photo);
        var clipped = owner.AddText(new SKPoint(203, 132), new TextStyle { Text = "CLIPPED", Size = 30, Color = 0xffff7312 });
        clipped.Clipped = true;
        var title = owner.AddText(new SKPoint(10, 32), new TextStyle { Text = "Pinned title", Size = 20, Color = 0xff00ff88 });
        var hidden = owner.AddText(new SKPoint(10, 150), new TextStyle { Text = "HIDDEN", Size = 20, Color = 0xffff00ff });
        hidden.Visible = false;
        Assert.Equal(title.Id, Assert.Single(SceneCameraPlan.OverlayLayers(owner.Document)).Id);
        var grouped = SceneCameraPlan.SubjectLayers(owner.Document, photo.Id);
        Assert.Contains(photo.Id, grouped);
        Assert.Contains(clipped.Id, grouped);
        Assert.DoesNotContain(buried.Id, grouped);
        Assert.DoesNotContain(title.Id, grouped);

        var map = Flat(w, h, 292, 4);
        var original = owner.Document.Clone();
        var identity = new SceneCameraSettings();
        using var baseline = DocumentRenderer.Flatten(original);
        var effect = new SceneCameraEffect(identity, map, w, h, owner.Revision);
        using var plan = SceneCameraRenderer.Prepare(original, effect, interactive: false);
        using var initial = plan.Render(identity, null, true, CancellationToken.None);
        using var initialView = DocumentRenderer.Flatten(plan.Presentation(initial));
        Assert.Equal(0, Difference(baseline, initialView, 0, 0, w, h));
        var motion = identity with { Scene = new SceneCameraPose { Lens = .88f, X = .12f, Yaw = -4 } };
        using var changed = plan.Render(motion, null, true, CancellationToken.None);
        using var result = DocumentRenderer.Flatten(plan.Presentation(changed));

        var withoutBuried = original.Clone();
        withoutBuried.Find(buried.Id)!.Visible = false;
        using var hiddenPlan = SceneCameraRenderer.Prepare(withoutBuried, effect, interactive: false);
        using var hiddenFrame = hiddenPlan.Render(motion, null, true, CancellationToken.None);
        using var hiddenResult = DocumentRenderer.Flatten(hiddenPlan.Presentation(hiddenFrame));
        Assert.Equal(0, Difference(result, hiddenResult, 0, 0, w, h));
        Assert.Equal(0, Difference(baseline, result, 6, 7, 125, 55));

        var noClipText = original.Clone();
        noClipText.Find(clipped.Id)!.Visible = false;
        using var barePlan = SceneCameraRenderer.Prepare(noClipText, effect, interactive: false);
        using var bare = barePlan.Render(motion, null, true, CancellationToken.None);
        using var bareView = DocumentRenderer.Flatten(barePlan.Presentation(bare));
        var clipCount = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            if (result.GetPixel(x, y) == bareView.GetPixel(x, y)) continue;
            clipCount++;
            Assert.True(bareView.GetPixel(x, y).Alpha > 0, $"Clipped text outside moving photo: {x},{y}");
        }
        Assert.True(clipCount > 40);
        if (Evidence != null)
        {
            Save(baseline, "text-stack-before.png");
            Save(result, "text-stack-after.png");
            Write("text-stack-metrics.json", new { identityDifference = 0, pinnedTitleDifference = 0, buriedTextDifference = 0,
                clippedTextShownPixels = clipCount, clippedPixelsOutsidePhoto = 0 });
        }
    }

    private static int Difference(SKBitmap a, SKBitmap b, int x0, int y0, int x1, int y1)
    {
        var difference = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
            if (a.GetPixel(x, y) != b.GetPixel(x, y)) difference++;
        return difference;
    }

    private static (double overlap, double mae, int[] quadrants) Score(SKBitmap actual, SKBitmap right, SKBitmap mask)
    {
        double total = 0;
        long valid = 0, compared = 0;
        var quadrants = new int[4];
        for (var y = 0; y < actual.Height; y++)
        for (var x = 0; x < actual.Width; x++)
        {
            if (mask.GetPixel(x, y).Alpha > 0) quadrants[(x >= actual.Width / 2 ? 1 : 0) + (y >= actual.Height / 2 ? 2 : 0)]++;
            var a = actual.GetPixel(x, y);
            var b = right.GetPixel(x, y);
            if (b.Alpha < 250) continue;
            valid++;
            if (a.Alpha < 250) continue;
            compared++;
            total += (Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue)) / 3d;
        }
        return (compared / (double)valid, total / Math.Max(1, compared), quadrants);
    }

    private static SKPoint Point(JsonElement point) => new(point[0].GetSingle(), point[1].GetSingle());
    private static MoGeMap Flat(int w, int h, float focal, float z) =>
        new(w, h, focal, Enumerable.Repeat(z, w * h).ToArray(), new float[w * h * 3]);
    private static float[] Floats(string name)
    {
        var bytes = File.ReadAllBytes(Input(name + ".f32"));
        var floats = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }
    private static SKBitmap Load(string stem) => ImageFiles.Load(Input(stem + ".png"), preserveProfile: true);
    private static void Save(SKBitmap result, string name)
    {
        using var encoded = result.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(Path.Combine(Evidence!, name));
        encoded.SaveTo(file);
    }
    private static void Write(string name, object data) =>
        File.WriteAllText(Path.Combine(Evidence!, name), JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
}
