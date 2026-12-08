using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneDepthTests
{
    [Fact]
    public void Mask_painting_restores_both_palettes()
    {
        var editor = EditorSession.NewCanvas(8, 8, SKColors.Gray);
        editor.ActiveLayer!.Mask = Pixels.NewMask(8, 8);
        (editor.Foreground, editor.Background) = (SKColors.Red, SKColors.Blue);
        editor.EditingMask = true;
        Assert.Equal((SKColors.Black, SKColors.White), (editor.Foreground, editor.Background));
        (editor.Foreground, editor.Background) = (SKColors.DarkGray, SKColors.LightGray);
        editor.EditingMask = false;
        Assert.Equal((SKColors.Red, SKColors.Blue), (editor.Foreground, editor.Background));
        editor.EditingMask = true;
        Assert.Equal((SKColors.DarkGray, SKColors.LightGray), (editor.Foreground, editor.Background));
    }

    [Fact]
    public void Directional_masks_roundtrip_independently()
    {
        var editor = EditorSession.NewCanvas(40, 30, SKColors.Gray);
        var draft = new SceneDepthDraft(editor, SceneDepthKind.SceneLight, directionalLight: true);
        draft.SetControls(draft.Controls with { AdditionalLights = [new() { Directional = true }] });
        var map = new MoGeMap(2, 2, 4, [1, 2, 3, 4], new float[12]);
        Assert.True(draft.Adopt(draft.CaptureInput(), map));
        draft.Paint(new(5, 5), new(5, 5), 2, true);
        draft.Paint(new(20, 20), new(20, 20), 2, true, 1);
        editor.ApplySceneDepth(draft);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true)) ProjectFile.Write(editor.Document, zip);
        stream.Position = 0;
        var effect = Assert.Single(ProjectFile.Read(stream).AllLayers().Select(l => l.SceneDepth).OfType<SceneDepthEffect>());
        Assert.Equal(SKColors.White, effect.Brush!.GetPixel(5, 5));
        Assert.Equal(SKColors.Black, effect.Brush.GetPixel(20, 20));
        Assert.Equal(SKColors.White, effect.ForLight(1).Brush!.GetPixel(20, 20));
        Assert.Equal(SKColors.Black, effect.ForLight(1).Brush!.GetPixel(5, 5));
    }

    [Theory]
    [InlineData(MoGeDepth.LegacyModelSha256)]
    [InlineData(MoGeDepth.ModelSha256)]
    public void Embedded_depth_keeps_the_model_fingerprint(string model)
    {
        var map = new MoGeMap(2, 2, 4, [1, 2, 3, 4], new float[12]) { ModelSha256 = model };
        using var data = new MemoryStream();
        SceneDepthAsset.Write(data, map);
        data.Position = 0;
        var restored = SceneDepthAsset.Read(data, data.Length);
        Assert.Equal(model, restored.ModelSha256);
        Assert.Equal(map.Depth, restored.Depth);
    }

    [Fact]
    public void Focus_blur_blurs_sky_and_keeps_unknown_depth_unmodified()
    {
        const int width = 160, height = 96;
        var input = Pixels.NewColor(width, height);
        var depth = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            input.SetPixel(x, y, x % 2 == 0 ? SKColors.White : SKColors.Black);
            depth[y * width + x] = y < 32 ? float.PositiveInfinity : y < 64 ? 1 : float.NaN;
        }
        var document = new Document(width, height);
        document.Layers.Add(Layer.Raster("Sky and subject", input));
        document.Layers.Add(new Layer { Kind = LayerKind.Adjustment, SceneDepth = Register(SceneDepthKind.FocusBlur, depth, width, height) });
        using var output = DocumentRenderer.Flatten(document);
        Assert.InRange(Math.Abs(output.GetPixel(78, 16).Red - output.GetPixel(79, 16).Red), 0, 20);
        Assert.Equal(input.GetPixel(78, 48), output.GetPixel(78, 48));
        Assert.Equal(input.GetPixel(78, 80), output.GetPixel(78, 80));
    }

    [Fact]
    public void Planning_covers_all_measured_ramps_even_when_several_are_disjoint()
    {
        var ramps = Enumerable.Range(0, 9)
            .SelectMany(i => new SceneDepthCoverage.DepthRamp[]
            {
                new(i, i + .4f, 2 * i),
                new(i + .3f, i + .65f, 2 * i + 1),
            }).ToArray();
        var planes = SceneDepthCoverage.CoverDepthRamps(ramps.ToList(), 4.35f, CancellationToken.None).ToArray();
        Assert.Equal(9, planes.Length);
        Assert.True(planes[0].Subject);
        foreach (var ramp in ramps)
            Assert.Single(planes, plane => plane.Witnesses.Contains(ramp) &&
                plane.Cut >= ramp.NearLimit && plane.Cut <= ramp.FarLimit);
    }

    [Fact]
    public void Coverage_uses_native_grid_until_the_document_depth_budget_requires_scaling()
    {
        Assert.Equal(1, SceneDepthCoverage.WorkingScale(4000, 3000));
        var scale = SceneDepthCoverage.WorkingScale(6000, 4000);
        var width = (int)(6000 * scale);
        var height = (int)(4000 * scale);
        Assert.True(scale < 1);
        Assert.InRange((long)width * height, SceneDepthCoverage.MaxPixels - 12000, SceneDepthCoverage.MaxPixels);
    }

    [Theory]
    [InlineData(MoGeDepth.AnalysisEdge)]
    [InlineData(MoGeDepth.DetailedAnalysisEdge)]
    public void Embedded_depth_accepts_both_analysis_grids(int width)
    {
        const int height = 32;
        var depth = Enumerable.Repeat(2f, width * height).ToArray();
        var normal = new float[depth.Length * 3];
        normal[2] = 1;
        var map = new MoGeMap(width, height, width, depth, normal);
        using var buffer = new MemoryStream();
        SceneDepthAsset.Write(buffer, map);
        Assert.Equal(SceneDepthAsset.Size(map), buffer.Length);
        buffer.Position = 0;
        var restored = SceneDepthAsset.Read(buffer, buffer.Length);
        Assert.Equal(width, restored.Width);
        Assert.Equal(depth, restored.Depth);
        Assert.Equal(normal, restored.Normal);
    }

    [Fact]
    public void Dense_focus_suppresses_a_resonant_8px_texture_and_keeps_color_outside_the_silhouette()
    {
        const int width = 320, height = 180;
        var input = Pixels.NewColor(width, height);
        var values = new float[width * height];
        using (var canvas = new SKCanvas(input))
        {
            using var paint = new SKPaint { Color = SKColors.White };
            for (var x = 0; x < width; x++)
            {
                var light = (byte)(x % 8 < 4 ? 54 : 192);
                paint.Color = new SKColor(light, light, light);
                canvas.DrawRect(x, 0, 1, height, paint);
                for (var y = 0; y < height; y++)
                    values[y * width + x] = x < 122 ? 1 : 5;
            }
            paint.Color = new SKColor(230, 20, 20);
            canvas.DrawRect(0, 0, 122, height, paint);
        }
        var doc = new Document(width, height);
        var photo = Layer.Raster("8 px stress plate", input);
        doc.InsertAboveActive(photo);
        var depth = Register(SceneDepthKind.FocusBlur, values, width, height);
        var focus = new Layer { Kind = LayerKind.Adjustment, Name = "Depth focus", SceneDepth = depth };
        doc.InsertAboveActive(focus);
        var timer = Stopwatch.StartNew();
        using var filtered = DocumentRenderer.Flatten(doc);
        var denseMs = timer.Elapsed.TotalMilliseconds;

        var gaussianDoc = new Document(width, height);
        gaussianDoc.InsertAboveActive(photo.Clone());
        gaussianDoc.InsertAboveActive(new Layer { Kind = LayerKind.Adjustment, Adjustment = new GaussianBlurAdjustment { Radius = 32 } });
        using var gaussian = DocumentRenderer.Flatten(gaussianDoc);
        var nativePhase = Contrast(input, 168, 264, 40, 140);
        var densePhase = Contrast(filtered, 168, 264, 40, 140);
        var gaussianPhase = Contrast(gaussian, 168, 264, 40, 140);
        var legacyPhase = LegacySparseContrast(input, 168, 264, 64);
        var zEdge = EdgeRed(filtered, 123, 131);
        var gEdge = EdgeRed(gaussian, 123, 131);
        var sEdge = EdgeRed(input, 117, 122);
        var blurInside = EdgeRed(filtered, 117, 122);

        Assert.InRange(nativePhase, 136, 140);
        Assert.InRange(legacyPhase / nativePhase, .995, 1.005);
        Assert.InRange(densePhase / nativePhase, 0, .035);
        Assert.InRange(gaussianPhase / nativePhase, 0, .035);
        Assert.InRange(zEdge, 0, 1);
        Assert.True(gEdge > 15, $"Gaussian edge leaked only {gEdge} levels.");
        Assert.Equal(sEdge, blurInside);
        var path = Environment.GetEnvironmentVariable("COMPOSA_SCENE_DEPTH_QA");
        if (path != null)
        {
            Save(input, Path.Combine(path, "periodic-before.png"));
            Save(filtered, Path.Combine(path, "periodic-depth-focus.png"));
            Save(gaussian, Path.Combine(path, "periodic-gaussian.png"));
            File.WriteAllText(Path.Combine(path, "periodic-depth-metrics.json"), JsonSerializer.Serialize(new
            {
                periodPx = 8, radiusPx = 32, width, height, denseMs, nativeContrast = nativePhase, oldSparseContrast = legacyPhase,
                newDenseContrast = densePhase, gaussianContrast = gaussianPhase,
                foregroundRedLeakDepth = zEdge, foregroundRedLeakGaussian = gEdge,
                nativeForegroundChroma = sEdge, focusForegroundChroma = blurInside
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Fact]
    public void Range_and_fog_are_editable_in_rgb16_after_an_embedded_map_round_trip()
    {
        const int width = 128, height = 88;
        var map = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++) map[y * width + x] = x < 64 ? 1 : 5;
        var doc = new Document(width, height) { Depth = ColorDepth.Sixteen, Profile = RgbProfile.DisplayP3 };
        var pixels = Pixels.NewWorkingColor(width, height, doc.Depth, doc.Profile);
        pixels.Erase(new SKColor(80, 110, 140, 200));
        var source = Layer.Raster("photo", pixels);
        doc.InsertAboveActive(source);
        var mask = Register(SceneDepthKind.RangeMask, map, width, height).Paint(new(96, 40), new(96, 40), 6, false);
        var adj = new Layer { Kind = LayerKind.Adjustment, Name = "Exposure", Adjustment = new ExposureAdjustment { Exposure = -1 }, SceneDepth = mask };
        doc.InsertAboveActive(adj);
        var fog = new Layer { Kind = LayerKind.Adjustment, SceneDepth = mask with
        {
            Kind = SceneDepthKind.Fog, Controls = mask.Controls with { FogStart = .25, Density = 1.4, FogColor = 0xffbee6ff },
            Brush = null, BrushPlacement = null
        } };
        doc.InsertAboveActive(fog);
        using var f = new MemoryStream();
        using (var zip = new ZipArchive(f, ZipArchiveMode.Create, leaveOpen: true)) ProjectFile.Write(doc, zip);
        f.Position = 0;
        using (var zip = new ZipArchive(f, ZipArchiveMode.Read, leaveOpen: true))
            Assert.Single(zip.Entries.Where(entry => entry.Name.EndsWith(".dmap")));
        f.Position = 0;
        var loaded = ProjectFile.Read(f);
        Assert.Equal(RgbProfile.DisplayP3, loaded.Profile);
        Assert.Equal(ColorDepth.Sixteen, loaded.Depth);
        Assert.Same(loaded.Layers[1].SceneDepth!.Map, loaded.Layers[2].SceneDepth!.Map);
        Assert.NotNull(loaded.Layers[1].SceneDepth!.Brush);
        using var a = DocumentRenderer.Flatten(doc);
        using var b = DocumentRenderer.Flatten(loaded);
        Assert.Equal(a.GetPixel(10, 40), b.GetPixel(10, 40));
        Assert.Equal(a.GetPixel(75, 40), b.GetPixel(75, 40));
        Assert.Equal(200, b.GetPixel(10, 40).Alpha);
        Assert.Equal(200, b.GetPixel(75, 40).Alpha);
        Assert.Equal(source.Pixels!.GetPixel(10, 40), b.GetPixel(10, 40));
        Assert.True(b.GetPixel(75, 40).Blue > b.GetPixel(10, 40).Blue);
    }

    private static SceneDepthEffect Register(SceneDepthKind kind, float[] z, int width, int height)
    {
        var map = new MoGeMap(width, height, 220, z, new float[width * height * 3]);
        return new(kind, new() { Focus = 0, FocusRange = .01, Radius = 32, Near = .35, Far = 1, Feather = 0 },
            new(null, width, height, width, height, 0, LayerTransform.Identity(width, height), 1, 5), map);
    }

    private static double Contrast(SKBitmap bitmap, int left, int right, int top, int bottom)
    {
        var sums = new double[8];
        var counts = new int[8];
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            sums[x % 8] += bitmap.GetPixel(x, y).Red;
            counts[x % 8]++;
        }
        var phases = sums.Select((value, i) => value / counts[i]).ToArray();
        return phases.Max() - phases.Min();
    }

    private static double LegacySparseContrast(SKBitmap bitmap, int left, int right, int y)
    {
        const int taps = 4, radius = 32;
        var levels = new List<double>();
        for (var x = left; x < right; x++)
        {
            double total = 0, weights = 0;
            for (var k = -taps; k <= taps; k++)
            {
                var fraction = (double)k / taps;
                var weight = 1 - .82 * fraction * fraction;
                total += bitmap.GetPixel(x + (int)Math.Round(fraction * radius), y).Red * weight;
                weights += weight;
            }
            levels.Add(total / weights);
        }
        return levels.Max() - levels.Min();
    }

    private static double EdgeRed(SKBitmap bitmap, int left, int right)
    {
        double total = 0;
        var count = 0;
        for (var y = 40; y < 140; y++)
        for (var x = left; x < right; x++)
        {
            var c = bitmap.GetPixel(x, y);
            total += c.Red - c.Green;
            count++;
        }
        return total / count;
    }

    private static void Save(SKBitmap bitmap, string path)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }
}
