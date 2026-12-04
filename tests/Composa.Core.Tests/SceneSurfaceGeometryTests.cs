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

public sealed class SceneSurfaceGeometryTests
{
    [Fact]
    public void Calibration_favors_the_confident_foreground_over_inconsistent_background()
    {
        const int width = 128, height = 96;
        const float focal = 110, shift = 1.2f;
        var points = new float[width * height * 3];
        var confidence = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var u = x + .5f - width / 2;
            var v = y + .5f - height / 2;
            var front = Math.Abs(u) < width * .37f && Math.Abs(v) < height * .37f;
            var z = front ? 2 + (x / 2 + y / 2) % 4 * .7f : 8;
            var squeeze = front ? 1 : .55f + (x / 2 + y / 2) % 2 * .5f;
            var i = y * width + x;
            points[3 * i] = u * z * squeeze / focal;
            points[3 * i + 1] = v * z * squeeze / focal;
            points[3 * i + 2] = z - shift;
            confidence[i] = front ? 1 : .56f;
        }

        var map = MoGeMap.Calibrate(width, height, points, new float[points.Length], confidence, 1, CancellationToken.None);
        Assert.InRange(map.Focal, focal - 12, focal + 12);
        var center = height / 2 * width + width / 2;
        Assert.InRange(map.Depth[center] - points[3 * center + 2], shift - .3f, shift + .3f);
    }

    [Fact]
    public void Suggest_keeps_a_dense_face_and_stops_at_a_depth_step_with_matching_normals()
    {
        const int width = 128, height = 96;
        var depths = new float[width * height];
        var normals = new float[depths.Length * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = y * width + x;
            var face = (x is >= 32 and < 96 && y is >= 24 and < 72) || (y == 48 && x is >= 96 and < 108);
            depths[i] = face ? 4 : 4.10f;
            normals[3 * i + 2] = -1;
        }
        var map = new MoGeMap(width, height, 100, depths, normals);
        var quad = map.Suggest(new(33.5f / width, .5f));
        Assert.NotNull(quad);
        Assert.InRange(quad[0].X * width, 32, 34);
        Assert.InRange(quad[0].Y * height, 24, 26);
        Assert.InRange(quad[2].X * width, 94, 98);
        Assert.InRange(quad[2].Y * height, 70, 72);
    }

    [Fact]
    public void Suggest_follows_smooth_normal_rotation_past_the_old_global_limit()
    {
        const int width = 128, height = 96;
        var depths = new float[width * height];
        var normals = new float[depths.Length * 3];
        for (var y = 24; y < 72; y++)
        for (var x = 34; x < 94; x++)
        {
            var i = y * width + x;
            var u = (x + .5f - width / 2) / 30;
            var angle = u * .43f;
            depths[i] = 4 + .22f * u * u;
            normals[3 * i] = MathF.Sin(angle);
            normals[3 * i + 2] = -MathF.Cos(angle);
        }
        var map = new MoGeMap(width, height, 100, depths, normals);
        var quad = map.Suggest(new(.5f, .5f));
        Assert.NotNull(quad);
        Assert.InRange(quad[0].X * width, 31, 36);
        Assert.InRange(quad[2].X * width, 92, 97);
    }

    [Fact]
    public void Small_surface_is_suggested_and_a_nearby_depth_sample_can_anchor_auto_placement()
    {
        const int w = 256, h = 384;
        var depths = new float[w * h];
        var normals = new float[depths.Length * 3];
        for (var y = 230; y < 244; y++)
        for (var x = 104; x < 120; x++)
        {
            var i = y * w + x;
            depths[i] = 4;
            normals[i * 3 + 2] = -1;
        }
        var map = new MoGeMap(w, h, 240, depths, normals);
        Assert.NotNull(map.Suggest(new(112.5f / w, 237.5f / h)));
        var anchor = new SKPoint(112.5f, 237.5f);
        depths[237 * w + 112] = 0;
        var projection = new PhotoSurfaceProjection(map, SKMatrix.Identity, w, h);
        var patch = projection.Fit(anchor, 100, 1, null);
        Assert.NotNull(patch);
        Assert.InRange((patch.Anchor - anchor).Length, 0, 2);
        Assert.Contains(patch.Coverage, alpha => alpha > 100);
        Assert.Null(projection.Fit(new(80, 80), 100, 1, null));
    }

    [Fact]
    public void Photo_grid_matches_a_plane_and_an_asymmetric_curved_reference()
    {
        const int w = 320, h = 256;
        const float focal = 294;
        var result = new List<object>();
        foreach (var shape in new[] { "tilted plane", "non-circular shell" })
        {
            var curved = shape != "tilted plane";
            var depth = new float[w * h];
            var normals = new float[depth.Length * 3];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var k = y * w + x;
                var exact = AtRay(x + .5f, y + .5f);
                var n = Normal(exact);
                var occluded = x is >= 170 and <= 194 && y is >= 135 and <= 165;
                depth[k] = curved && occluded ? exact.Z - .46f : exact.Z;
                normals[k * 3] = n.X;
                normals[k * 3 + 1] = n.Y;
                normals[k * 3 + 2] = n.Z;
            }

            var map = new MoGeMap(w, h, focal, depth, normals);
            var anchor = curved ? new SKPoint(147.5f, 113.5f) : new SKPoint(186.5f, 145.5f);
            var automatic = new PhotoSurfaceProjection(map, SKMatrix.Identity, w, h)
                .Fit(anchor, curved ? 153 : 156, 1.48f, null);
            Assert.NotNull(automatic);
            Assert.Equal(!curved, automatic.Planar);
            var origin = AtRay(anchor.X, anchor.Y);
            var normal = Normal(origin);
            var hAxis = Tangent(Vector3.UnitX, normal);
            var vAxis = Vector3.Normalize(Vector3.Cross(normal, hAxis));
            if (vAxis.Y < 0) vAxis = -vAxis;
            var old = automatic.Corners.Matrix;
            double errorGrid = 0, errorQuad = 0;
            var expected = new SKPoint[PhotoSurfaceMesh.Side * PhotoSurfaceMesh.Side];
            for (var y = 0; y < PhotoSurfaceMesh.Side; y++)
            for (var x = 0; x < PhotoSurfaceMesh.Side; x++)
            {
                var u = x / (float)(PhotoSurfaceMesh.Side - 1);
                var v = y / (float)(PhotoSurfaceMesh.Side - 1);
                var i = y * PhotoSurfaceMesh.Side + x;
                var vertical = Walk(origin, vAxis, (v - .5f) * automatic.WorldHeight);
                expected[i] = Project(Walk(vertical, hAxis, (u - .5f) * automatic.WorldWidth));
                errorGrid += Math.Pow(SKPoint.Distance(expected[i], automatic.Points[i]), 2);
                errorQuad += Math.Pow(SKPoint.Distance(expected[i], old.MapPoint(u, v)), 2);
            }
            var rms = Math.Sqrt(errorGrid / expected.Length);
            var homography = Math.Sqrt(errorQuad / expected.Length);
            var middle = PhotoSurfaceMesh.Center * PhotoSurfaceMesh.Side;
            static float Compression(SKPoint[] points, int row) => SKPoint.Distance(points[row + 15], points[row + 16]) /
                SKPoint.Distance(points[row + 8], points[row + 9]);
            var referenceRatio = Compression(expected, middle);
            var resultRatio = Compression(automatic.Points, middle);
            var oldRatio = Compression(Enumerable.Range(0, expected.Length)
                .Select(i => old.MapPoint(i % PhotoSurfaceMesh.Side / 16f, i / PhotoSurfaceMesh.Side / 16f)).ToArray(), middle);
            var (nearAlpha, awayAlpha) = (automatic.Coverage.Where((a, i) => automatic.Points[i].X is >= 173 and <= 190 &&
                automatic.Points[i].Y is >= 138 and <= 162).ToArray(), automatic.Coverage.Where((a, i) => automatic.Points[i].X < 152).ToArray());
            if (curved)
            {
                Assert.True(rms < homography * .88, $"Grid {rms:F3}px vs best-corner homography {homography:F3}px");
                Assert.True(nearAlpha.Length > 0 && nearAlpha.Average(a => a) < 75);
                Assert.True(awayAlpha.Average(a => a) > 200);
            }
            else Assert.True(rms < 1, $"Planar geometric RMS {rms:F3}px");
            result.Add(new { shape, rms, homography, referenceRatio, resultRatio, oldRatio,
                opaque = automatic.Coverage.Count(a => a == 255), hidden = automatic.Coverage.Count(a => a == 0) });

            float Surface(float x, float y) => curved ? 3 + .95f * x * x + .43f * x * y + .31f * y * y +
                .55f * x * x * x * x + .08f * y : 3 + .42f * x + .25f * y;
            Vector3 Normal(Vector3 p) => Vector3.Normalize(curved
                ? new(1.9f * p.X + .43f * p.Y + 2.2f * p.X * p.X * p.X, .43f * p.X + .62f * p.Y + .08f, -1)
                : new(.42f, .25f, -1));
            Vector3 AtRay(float x, float y)
            {
                var a = (x - w * .5f) / focal;
                var b = (y - h * .5f) / focal;
                var z = 3f;
                for (var k = 0; k < 18; k++)
                {
                    const float dx = .0002f;
                    var target = Surface(a * z, b * z);
                    var change = (Surface(a * (z + dx), b * (z + dx)) - target) / dx;
                    if (MathF.Abs(1 - change) < .005f) break;
                    z = Math.Clamp(z - (z - target) / (1 - change), 1, 17);
                }
                return new(a * z, b * z, z);
            }
            SKPoint Project(Vector3 p) => new(w * .5f + focal * p.X / p.Z, h * .5f + focal * p.Y / p.Z);
            static Vector3 Tangent(Vector3 a, Vector3 n) => Vector3.Normalize(a - n * Vector3.Dot(a, n));
            Vector3 Walk(Vector3 origin, Vector3 axis, float distance)
            {
                const int subdivisions = 120;
                var length = distance / subdivisions;
                for (var step = 0; step < subdivisions; step++)
                {
                    var inBetween = origin + Tangent(axis, Normal(origin)) * (length * .5f);
                    origin += Tangent(axis, Normal(inBetween)) * length;
                    origin.Z = Surface(origin.X, origin.Y);
                }
                return origin;
            }
        }
        Save("analytic-surface.json", result);
    }

    [Fact]
    public void Fog_and_range_use_fractional_edges_and_do_not_promote_texture_to_depth()
    {
        const int w = 384, h = 264, mw = 64, mh = 44;
        using var rgb = Pixels.NewColor(w, h);
        var all = new SKColor[w * h];
        var truth = new float[all.Length];
        var mapDepth = new float[mw * mh];
        var normals = new float[mapDepth.Length * 3];
        for (var y = 0; y < mh; y++)
        for (var x = 0; x < mw; x++)
        {
            var xx = (x + .5f) * 6;
            var yy = (y + .5f) * 6;
            mapDepth[y * mw + x] = yy < Ridge(xx) ? 0 : IsNear(xx, yy) ? 2 : 9;
            normals[(y * mw + x) * 3 + 2] = -1;
        }
        var near = new SKColor(26, 70, 34);
        var far = new SKColor(79, 120, 163);
        var sky = new SKColor(172, 202, 224);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var front = 0;
            var back = 0;
            for (var j = 0; j < 8; j++)
            for (var i = 0; i < 8; i++)
            {
                var xx = x + (i + .5f) / 8;
                var yy = y + (j + .5f) / 8;
                if (yy < Ridge(xx)) continue;
                if (IsNear(xx, yy)) front++;
                else back++;
            }
            byte Compose(byte a, byte b, byte c) => (byte)((front * a + back * b + (64 - front - back) * c + 32) / 64);
            var p = y * w + x;
            truth[p] = back / 64f;
            all[p] = new SKColor(Compose(near.Red, far.Red, sky.Red), Compose(near.Green, far.Green, sky.Green),
                Compose(near.Blue, far.Blue, sky.Blue));
            if (y > h - 20 && ((x / 2) % 2 == 0)) all[p] = new SKColor(205, 210, 25);
        }
        rgb.Pixels = all;
        var map = new MoGeMap(mw, mh, 54, mapDepth, normals);
        var coverage = SceneDepthCoverage.Build(rgb, map, 2, 9, CancellationToken.None);
        Assert.Equal(w, coverage.Width);
        var doc = new Document(w, h);
        doc.Layers.Add(Layer.Raster("Analytic silhouette RGB", rgb));
        var fogSettings = new SceneDepthControls { FogStart = 0, Density = 3, FogColor = 0xffffffff };
        var maskSettings = new SceneDepthControls { Near = .45, Far = .98, Feather = .02 };
        var registration = SceneDepthEffect.Capture(SceneDepthKind.Fog, fogSettings, map,
            null, w, h, w, h, 0, SKMatrix.Identity);
        var detail = registration with { Coverage = coverage };
        var mask = detail with { Kind = SceneDepthKind.RangeMask, Controls = maskSettings };
        Assert.Equal(0, coverage.At(88.5f, h - 9.5f).Dominant);
        Assert.Equal(0, coverage.At(90.5f, h - 9.5f).Dominant);
        Assert.True(float.IsPositiveInfinity(coverage.At(w * .5f, 10).Far));
        bool IsFar(float depth) => depth > .80f && float.IsFinite(depth);
        float Weight(SceneDepthCoverage.Sample value) => (IsFar(value.Near) ? value.Coverage : 0) +
            (IsFar(value.Far) ? 1 - value.Coverage : 0);
        var samples = 0;
        var fractional = 0;
        double oldError = 0, newError = 0;
        var original = registration.Sampler();
        for (var y = 45; y < 194; y++)
        for (var x = 12; x < w - 12; x++)
        {
            if (y > Ridge(x) + 14 && MathF.Abs(y - MainEdge(x)) > 35) continue;
            var same = coverage.At(x + .5f, y + .5f);
            if (same.Coverage is > 0 and < 1 && same.Near != same.Far) fractional++;
            var expected = truth[y * w + x];
            oldError += Math.Abs((IsFar(original.Depth(x + .5f, y + .5f)) ? 1 : 0) - expected);
            newError += Math.Abs(Weight(same) - expected);
            samples++;
        }
        Assert.True(fractional > 200);
        Assert.False(IsFar(original.Depth(120.5f, 179.5f)));
        Assert.True(Weight(coverage.At(120.5f, 179.5f)) > .80f, "The hole inside foreground must expose the known background.");
        Assert.True(Weight(coverage.At(124.5f, 179.5f)) < .06f);
        Assert.True(newError < oldError * .80, $"Edge MAE old {oldError / samples:F4} new {newError / samples:F4}");
        var fog = new Layer { Kind = LayerKind.Adjustment, Name = "Distance Fog", SceneDepth = detail };
        doc.Layers.Add(fog);
        using var finished = DocumentRenderer.Flatten(doc);
        Assert.InRange(finished.GetPixel(166, 19).Red - rgb.GetPixel(166, 19).Red, 1, 50);
        Assert.True(finished.GetPixel(166, 95).Red > rgb.GetPixel(166, 95).Red + 40);
        Assert.Equal(rgb.GetPixel(166, h - 9), finished.GetPixel(166, h - 9));
        var exposure = new Layer { Kind = LayerKind.Adjustment, Name = "Depth Range Mask",
            Adjustment = new ExposureAdjustment { Exposure = .9 }, SceneDepth = mask };
        doc.Layers.Add(exposure);
        using var range = DocumentRenderer.Flatten(doc);
        var qa = Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA");
        if (qa != null)
        {
            var output = Path.Combine(qa, "analytic");
            Directory.CreateDirectory(output);
            ImageFiles.Save(rgb, Path.Combine(output, "analytic-edges-input.png"), ExportFormat.Png);
            ImageFiles.Save(finished, Path.Combine(output, "analytic-edges-fog.png"), ExportFormat.Png);
            var path = Path.Combine(output, "Depth edges calibrated.cmps");
            ProjectFile.Save(doc, path);
            var read = ProjectFile.Load(path);
            Assert.Same(read.Layers[^2].SceneDepth!.Coverage, read.Layers[^1].SceneDepth!.Coverage);
            using var reopened = DocumentRenderer.Flatten(read);
            Assert.Equal(range.Pixels, reopened.Pixels);
        }
        Save("analytic-coverage.json", new { samples, fractional, oldMae = oldError / samples, newMae = newError / samples });

        static float Ridge(float x) => 59.7f + .072f * x + 4.5f * MathF.Sin(x / 17);
        static float MainEdge(float x) => 165.2f + 8 * MathF.Sin(x / 22) + 3.8f * MathF.Sin(x / 5.3f);
        static bool IsNear(float x, float y) => (x - 120.2f) * (x - 120.2f) + (y - 179.5f) * (y - 179.5f) > 5.1f &&
            (y >= MainEdge(x) ||
            x is > 68 and < 143 && MathF.Abs(y - (178 - (x - 70) * .53f)) < 2.2f ||
            x is > 202 and < 258 && MathF.Abs(y - (173 - (x - 205) * .71f)) < 1.5f);
    }

    [Fact]
    public void A_lone_specular_streak_cannot_rotate_a_verified_plane()
    {
        const int width = 320, height = 240;
        var depth = Enumerable.Repeat(3f, width * height).ToArray();
        var normals = new float[depth.Length * 3];
        for (var i = 0; i < depth.Length; i++) normals[i * 3 + 2] = -1;
        var map = new MoGeMap(width, height, 285, depth, normals);
        using var photo = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(photo))
        using (var pen = new SKPaint { Color = SKColors.White, IsAntialias = true, StrokeWidth = 6 })
        {
            canvas.Clear(new SKColor(31, 34, 41));
            canvas.DrawLine(41, 116, 275, 163, pen);
        }
        var model = new PhotoSurfaceProjection(map, SKMatrix.Identity, width, height);
        var anchor = new SKPoint(158, 124);
        var reference = model.Fit(anchor, 180, 1.8f, null);
        var glare = model.Fit(anchor, 180, 1.8f, null, MoGeDepth.PrepareInput(photo).Pixels);
        Assert.NotNull(reference);
        Assert.NotNull(glare);
        Assert.Equal(reference.Points, glare.Points);
        Assert.Equal(0, glare.Roll);
    }

    private static void Save(string name, object value)
    {
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA") is not { } qa) return;
        var directory = Path.Combine(qa, "analytic");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }
}
