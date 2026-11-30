using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneSurfaceRepairTests
{
    [Fact]
    public async Task Replay_owner_sources_with_local_moge()
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA") is not { } qa) return;
        var output = Path.Combine(qa, Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_RUN") ?? "current");
        Directory.CreateDirectory(output);
        var analyzer = new MoGeDepth(Path.Combine(qa, "map-cache"));
        using var bear = ImageFiles.Load(Path.Combine(qa, "inputs", "bear-original.png"));
        using var fryer = ImageFiles.Load(Path.Combine(qa, "inputs", "air-fryer-original.png"));
        var token = CancellationToken.None;
        var timer = Stopwatch.StartNew();
        var bearMap = await analyzer.Analyze(bear, token);
        var bearMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var fryerMap = await analyzer.Analyze(fryer, token);
        var fryerMs = timer.Elapsed.TotalMilliseconds;
        StoreMap("bear", bearMap);
        StoreMap("air-fryer", fryerMap);

        var landscape = new Document(bear.Width, bear.Height) { Depth = ColorDepth.Sixteen };
        var land = Layer.Raster("Clean supplied landscape", bear);
        landscape.InsertAboveActive(land);
        var fogControls = new SceneDepthControls { FogStart = .18, Density = 2.55, FogColor = 0xffc6d5e7 };
        var rangeControls = new SceneDepthControls { Near = .105, Far = .80, Feather = .032 };
        var fog = SceneDepthEffect.Capture(SceneDepthKind.Fog, fogControls, bearMap,
            land.Id, bear.Width, bear.Height, bear.Width, bear.Height, 0, SKMatrix.Identity);
        var mask = SceneDepthEffect.Capture(SceneDepthKind.RangeMask, rangeControls, bearMap,
            land.Id, bear.Width, bear.Height, bear.Width, bear.Height, 0, SKMatrix.Identity);
        var refined = Path.GetFileName(output) != "depth11-baseline";
        var refineMs = 0d;
        if (refined)
        {
            var drafting = new SceneDepthDraft(new EditorSession(landscape), SceneDepthKind.Fog);
            drafting.SetSource(land.Id, false);
            timer.Restart();
            var detail = await drafting.CaptureInput().Refine(bearMap, token);
            refineMs = timer.Elapsed.TotalMilliseconds;
            fog = fog with { Coverage = detail };
            mask = mask with { Coverage = detail };
            Assert.Equal(bear.Width, detail.Width);
            Assert.Equal(bear.Height, detail.Height);
        }
        var fogLayer = new Layer { Kind = LayerKind.Adjustment, Name = "Distance Fog", SceneDepth = fog };
        var maskLayer = new Layer { Kind = LayerKind.Adjustment, Name = "Depth Range Mask · Exposure",
            SceneDepth = mask, Adjustment = new ExposureAdjustment { Exposure = 1.3 } };
        landscape.Layers.Add(fogLayer);
        landscape.Layers.Add(maskLayer);
        maskLayer.Visible = false;
        var fogTimes = Render("bear-fog", landscape);
        fogLayer.Visible = false;
        maskLayer.Visible = true;
        var rangeTimes = Render("bear-range", landscape);
        fogLayer.Visible = true;
        maskLayer.Visible = false;
        ProjectFile.Save(landscape, Path.Combine(output, "Bear · Distance Fog and Depth Range.cmps"));
        // The strong treatment is fitted to 18 interior RGB sites in the supplied
        // composite. That image is never used to guide edges or as a clean source.
        fogLayer.SceneDepth = fog with
        {
            Controls = new SceneDepthControls { FogStart = .08, Density = 4.9, FogColor = 0xffb5c9df }
        };
        var strongTimes = Render("bear-strong-fog", landscape);
        var strongPath = Path.Combine(output, "Bear · Strong Fog and Depth Range.cmps");
        ProjectFile.Save(landscape, strongPath);
        var reopenedLandscape = ProjectFile.Load(strongPath);
        Assert.Equal(4.9, reopenedLandscape.Layers[^2].SceneDepth!.Controls.Density);
        if (refined)
        {
            Assert.Same(reopenedLandscape.Layers[^2].SceneDepth!.Coverage, reopenedLandscape.Layers[^1].SceneDepth!.Coverage);
            CheckCrown(fog.Coverage!);
        }

        using var design = Pixels.NewColor(480, 260);
        using (var graphics = new SKCanvas(design))
        using (var line = new SKPaint { IsAntialias = true, Color = new(147, 20, 40, 255), StrokeWidth = 2 })
        using (var fontFace = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold))
        using (var font = new SKFont(fontFace, 43))
        {
            graphics.Clear(new SKColor(250, 248, 239));
            for (var x = 0; x < design.Width; x += 60) graphics.DrawLine(x, 0, x, design.Height, line);
            for (var y = 0; y < design.Height; y += 52) graphics.DrawLine(0, y, design.Width, y, line);
            using var cover = new SKPaint { Color = new(254, 253, 249, 255) };
            graphics.DrawRect(new SKRect(91, 62, 389, 191), cover);
            graphics.DrawText("МОСКОВСКИЙ", 94, 117, SKTextAlign.Left, font, line);
            graphics.DrawText("СПОРТ", 96, 174, SKTextAlign.Left, font, line);
        }
        var artwork = new Document(design.Width, design.Height);
        artwork.InsertAboveActive(Layer.Raster("Orientation grid and Moscow Sport lettering", design));
        ImageFiles.Save(design, Path.Combine(output, "mockup-artwork.png"), ExportFormat.Png);
        var placements = new[] { new SKPoint(562, 738), new SKPoint(782, 801) };
        var metrics = new List<object>();
        foreach (var (point, n) in placements.Select((p, i) => (p, i)))
        {
            var scene = new Document(fryer.Width, fryer.Height) { Depth = ColorDepth.Sixteen };
            var receiver = Layer.Raster("Clean supplied air fryer", fryer);
            scene.InsertAboveActive(receiver);
            var owner = new EditorSession(scene);
            var draft = new SmartMockupDraft(owner, receiver);
            draft.ReplaceContent(artwork);
            var start = draft.Current;
            var hint = refined ? null : fryerMap.Suggest(new(point.X / fryer.Width, point.Y / fryer.Height));
            var fitted = refined ? draft.ProposePhotoSurface(start, fryerMap, fryer, receiver.Matrix, point) : null;
            var accepted = fitted != null ? draft.ApplyPhotoSurface(start, fitted)
                : hint != null && draft.SetSurfaceGeometry(MockupQuad.FromCorners(hint.Select(p =>
                    new SKPoint(p.X * fryer.Width, p.Y * fryer.Height)).ToArray()), null);
            if (!accepted)
            {
                // Match the owner's visible footprint and existing affine placement if Suggest plane rejects the point.
                const float h = 135, w = 238, slope = .127f;
                var p = point - new SKPoint(w * .5f, h * .5f);
                draft.SetSurface(new(p, p + new SKPoint(w, w * slope),
                    p + new SKPoint(w, h + w * slope), p + new SKPoint(0, h)));
            }
            var shown = draft.Preview(false);
            var times = Render(n == 0 ? "fryer-front" : "fryer-round", shown);
            var path = Path.Combine(output, n == 0 ? "Air fryer · front.cmps" : "Air fryer · corner.cmps");
            ProjectFile.Save(shown, path);
            if (refined)
            {
                Assert.True(accepted);
                var restored = ProjectFile.Load(path);
                var restoredLayer = restored.Layers.Single(layer => layer.SmartMockup != null);
                Assert.NotNull(restoredLayer.SmartMockup!.PhotoDepth);
                Assert.Equal(draft.Current.Shape!.Photo!.Points, restoredLayer.SmartMockup.Shape!.Photo!.Points);
            }
            var quad = draft.Current.Artwork;
            var geometry = draft.Current.Shape?.Photo;
            object? referencePlacement = null;
            if (geometry != null)
            {
                var flattened = OnePlaneAtSameSize(fryerMap, geometry);
                var baseline = new SmartMockupDraft(owner, receiver);
                baseline.ReplaceContent(artwork);
                Assert.True(baseline.SetSurfaceGeometry(flattened, null));
                var baselineFrame = baseline.Preview(false);
                var name = n == 0 ? "fryer-front-fixed-baseline" : "fryer-round-fixed-baseline";
                Render(name, baselineFrame);
                ProjectFile.Save(baselineFrame, Path.Combine(output, name + ".cmps"));
                if (n == 0) Assert.InRange(SKPoint.Distance(quad.TopLeft, quad.TopRight), 225, 252);
                referencePlacement = new { widthMetres = geometry.WorldWidth, heightMetres = geometry.WorldHeight,
                    sourceCenter = new[] { geometry.Anchor.X, geometry.Anchor.Y }, flatCorners = flattened.Corners };
            }
            var raw = refined ? new PhotoSurfaceProjection(fryerMap, receiver.Matrix, fryer.Width, fryer.Height)
                .Fit(point, Math.Min(fryerMap.Width, fryerMap.Height) * .22f, design.Width / (float)design.Height, null) : null;
            var rawPreview = raw == null ? null : new
            {
                planar = raw.Planar, validQuad = raw.Corners.IsValid, opaque = raw.Coverage.Count(p => p > 170),
                corners = raw.Corners.Corners.Select(p => new[] { p.X, p.Y }), nodes = raw.Points.Select(p => new[] { p.X, p.Y })
            };
            metrics.Add(new { x = point.X, y = point.Y, accepted, corners = quad.Corners,
                planar = geometry?.Planar, faces = geometry?.Atlas?.FaceCount ?? (geometry == null ? 0 : 1),
                roll = geometry?.Roll * 180 / Math.PI, verticalAdjustment = geometry?.VerticalCorrection * 180 / Math.PI,
                nodes = geometry?.Points.Select(p => new[] { p.X, p.Y }), coverage = geometry?.Coverage.Select(p => (int)p),
                rawPreview, referencePlacement,
                angle = Math.Atan2(quad.TopRight.Y - quad.TopLeft.Y, quad.TopRight.X - quad.TopLeft.X) * 180 / Math.PI, times });
        }
        var result = new { modelRuns = analyzer.InferenceCount, bearMs, fryerMs, refineMs, fogTimes, rangeTimes, strongTimes, placements = metrics };
        File.WriteAllText(Path.Combine(output, "source-metrics.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));

        void CheckCrown(SceneDepthCoverage coverage)
        {
            using var fogExport = ImageFiles.Load(Path.Combine(output, "bear-strong-fog-full.png"));
            using var rangeExport = ImageFiles.Load(Path.Combine(output, "bear-range-full.png"));
            var samples = new[]
            {
                ("Upper gap", "opening", 638, 695), ("Inner gap", "opening", 603, 744),
                ("Lower gap", "opening", 635, 802), ("Right middle gap", "opening", 622, 754),
                ("Blue between the tips", "opening", 611, 641),
                ("Dark branch", "branch", 587, 700), ("Brown branch", "branch", 613, 793),
                ("Needle cluster in shadow", "branch", 628, 673),
                ("Mixed border", "mixed", 618, 744), ("Open background", "background", 687, 698)
            };
            var observed = new List<object>();
            foreach (var (name, kind, x, y) in samples)
            {
                var hold = coverage.At(x + .5f, y + .5f);
                var source = bear.GetPixel(x, y);
                var fogPixel = fogExport.GetPixel(x, y);
                var rangePixel = rangeExport.GetPixel(x, y);
                if (kind == "opening")
                {
                    Assert.InRange(hold.Coverage, 0, .53f);
                    Assert.True(fogPixel.Red >= source.Red + 44, $"Too little fog in the visible background at ({x},{y}).");
                    Assert.True(rangePixel.Blue >= source.Blue + 15, $"The depth range missed the opening at ({x},{y}).");
                }
                if (kind == "branch")
                {
                    Assert.Equal(source, fogPixel);
                    Assert.Equal(source, rangePixel);
                }
                if (kind == "mixed") Assert.InRange(hold.Coverage, .18f, .85f);
                observed.Add(new { name, kind, x, y, near = hold.Near, far = hold.Far, frontCoverage = hold.Coverage,
                    source = Channels(source), fog = Channels(fogPixel), range = Channels(rangePixel) });
            }
            File.WriteAllText(Path.Combine(output, "crown-samples.json"),
                JsonSerializer.Serialize(observed, new JsonSerializerOptions { WriteIndented = true }));

            static int[] Channels(SKColor color) => [color.Red, color.Green, color.Blue];
        }

        MockupQuad OnePlaneAtSameSize(MoGeMap measured, PhotoSurfaceMesh fitted)
        {
            var w = measured.Width; var h = measured.Height; var focal = measured.Focal;
            var center = new SKPoint(fitted.Anchor.X * w / fryer.Width, fitted.Anchor.Y * h / fryer.Height);
            var ix = (int)center.Y * w + (int)center.X;
            var normal = Vector3.Normalize(new Vector3(measured.Normal[ix * 3], measured.Normal[ix * 3 + 1], measured.Normal[ix * 3 + 2]));
            Vector3 Ray(float x, float y) => new((x - w * .5f) / focal, (y - h * .5f) / focal, 1);
            var distance = Vector3.Dot(Ray(center.X, center.Y) * measured.Depth[ix], normal);
            var depth = new float[w * h];
            var directions = new float[w * h * 3];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var denom = Vector3.Dot(Ray(x + .5f, y + .5f), normal);
                depth[i] = Math.Max(0, distance / denom);
                directions[i * 3] = normal.X; directions[i * 3 + 1] = normal.Y; directions[i * 3 + 2] = normal.Z;
            }
            var calibrated = new MoGeMap(w, h, focal, depth, directions);
            var plain = new PhotoSurfaceProjection(calibrated, SKMatrix.Identity, fryer.Width, fryer.Height)
                .Fit(fitted.Anchor, 0, 1, fitted with { Roll = 0, VerticalCorrection = 0 });
            return plain!.Corners;
        }

        void StoreMap(string name, MoGeMap map)
        {
            using (var file = File.Create(Path.Combine(output, name + ".maps")))
            using (var writer = new BinaryWriter(file))
            {
                writer.Write(map.Width);
                writer.Write(map.Height);
                writer.Write(map.Focal);
                foreach (var z in map.Depth) writer.Write(z);
                foreach (var n in map.Normal) writer.Write(n);
            }
            var valid = map.Depth.Where(z => z > 0).Order().ToArray();
            var max = valid[(valid.Length * 98) / 100];
            using var depth = Pixels.NewColor(map.Width, map.Height);
            using var normals = Pixels.NewColor(map.Width, map.Height);
            depth.Pixels = map.Depth.Select(z => z <= 0 ? new SKColor(255, 0, 211) :
                new SKColor((byte)Math.Clamp(255 * z / max, 0, 255), (byte)Math.Clamp(255 * z / max, 0, 255), (byte)Math.Clamp(255 * z / max, 0, 255))).ToArray();
            normals.Pixels = Enumerable.Range(0, map.Depth.Length).Select(i => new SKColor(
                (byte)Math.Clamp(128 + map.Normal[i * 3] * 127, 0, 255),
                (byte)Math.Clamp(128 + map.Normal[i * 3 + 1] * 127, 0, 255),
                (byte)Math.Clamp(128 + map.Normal[i * 3 + 2] * 127, 0, 255))).ToArray();
            ImageFiles.Save(depth, Path.Combine(output, name + "-depth.png"), ExportFormat.Png);
            ImageFiles.Save(normals, Path.Combine(output, name + "-normals.png"), ExportFormat.Png);
        }

        object Render(string name, Document scene)
        {
            var clock = Stopwatch.StartNew();
            using var full = DocumentRenderer.Flatten(scene);
            var fullMs = clock.Elapsed.TotalMilliseconds;
            ImageFiles.Save(full, Path.Combine(output, name + "-full.png"), ExportFormat.Png);
            const float reduced = .42f;
            using var preview = Pixels.NewColor((int)(scene.Width * reduced), (int)(scene.Height * reduced));
            clock.Restart();
            DocumentRenderer.Render(scene, preview, preview.Info.Rect, new RenderView(reduced, SKPoint.Empty));
            var previewMs = clock.Elapsed.TotalMilliseconds;
            ImageFiles.Save(preview, Path.Combine(output, name + "-preview.png"), ExportFormat.Png);
            return new { fullMs, previewMs };
        }
    }
}
