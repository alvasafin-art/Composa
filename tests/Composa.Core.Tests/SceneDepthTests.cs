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

    [Fact]
    public void A_soft_light_mask_stroke_feathers_paint_and_erase()
    {
        var editor = EditorSession.NewCanvas(40, 30, SKColors.Gray);
        var draft = new SceneDepthDraft(editor, SceneDepthKind.SceneLight, directionalLight: true);
        Assert.True(draft.Adopt(draft.CaptureInput(), new MoGeMap(2, 2, 4, [1, 2, 3, 4], new float[12])));
        draft.Paint(new(10.5f, 10.5f), new(24.5f, 10.5f), 8, true, hardness: .25f);
        var painted = draft.Effect!.Brush!;
        Assert.Equal(SKColors.White, painted.GetPixel(17, 10));
        Assert.InRange(painted.GetPixel(17, 15).Red, 1, 254);
        Assert.Equal(SKColors.Black, painted.GetPixel(17, 18));

        draft.Paint(new(10.5f, 10.5f), new(24.5f, 10.5f), 8, false, hardness: .25f);
        Assert.Equal(SKColors.Black, draft.Effect!.Brush!.GetPixel(17, 10));
        Assert.InRange(draft.Effect.Brush.GetPixel(17, 15).Red, 1, 254);
        Assert.Equal(SKColors.White, painted.GetPixel(17, 10));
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
    public void Relative_focus_blur_spreads_a_line_continuously_and_preserves_the_focused_plane()
    {
        const int width = 161, height = 200, center = width / 2, radius = 64;
        using var photo = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(photo)) canvas.Clear(SKColors.Black);
        var depth = new float[width * height];
        for (var y = 0; y < height; y++)
        {
            photo.SetPixel(center, y, SKColors.White);
            Array.Fill(depth, y < height / 2 ? 1f : 2f, y * width, width);
        }

        var map = new MoGeMap(width, height, 1, depth, new float[depth.Length * 3])
        {
            ModelSha256 = RelativeSceneDepth.Hash
        };
        var controls = new SceneDepthControls { Focus = 0, FocusRange = 0, Radius = radius, BlurHighlights = 0 };
        var effect = SceneDepthEffect.Capture(SceneDepthKind.FocusBlur, controls, map, null,
            width, height, width, height, 0, SKMatrix.Identity);
        var document = new Document(width, height);
        document.Layers.Add(Layer.Raster("Reference line", photo));
        document.Layers.Add(new Layer { Kind = LayerKind.Adjustment, SceneDepth = effect });

        using var output = DocumentRenderer.Flatten(document);
        Assert.Equal(SKColors.White, output.GetPixel(center, 25));
        Assert.Equal(SKColors.Black, output.GetPixel(center + 1, 25));
        Assert.Equal(SKColors.Black, output.GetPixel(center + radius, 175));
        for (var offset = 1; offset <= radius / 2; offset++)
        {
            var right = output.GetPixel(center + offset, 175).Red;
            Assert.True(right > 0, $"The blurred line has a gap at offset {offset}.");
            Assert.InRange(Math.Abs(right - output.GetPixel(center - offset, 175).Red), 0, 1);
            Assert.True(right <= output.GetPixel(center + offset - 1, 175).Red + 1);
        }
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(.35f)]
    [InlineData(1f)]
    public void Gaussian_aperture_keeps_the_source_radius_highlight_and_depth_visibility_weights(float behind)
    {
        const int width = 39, height = 31;
        const float radius = 24, cell = radius / 8;
        using var photo = Pixels.NewColor(width, height);
        var samples = new RelativeDepthAperture.Sample[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            photo.SetPixel(x, y, new SKColor((byte)(x * 6), (byte)(y * 8), (byte)(x + y)));
            var depth = x < 16 ? .1f : x < 27 ? .5f : .95f;
            samples[y * width + x] = new(depth, radius * MathF.Abs(depth - .3f), (x + y) % 11 == 0 ? 0 : 1 + y / 32f);
        }

        var input = new PixelBuffer(photo);
        var aperture = new RelativeDepthAperture(input, samples, radius);
        foreach (var (x, y) in new[] { (7, 12), (15, 16), (20, 12), (26, 16), (29, 11), (38, 30) })
        {
            var center = samples[y * width + x];
            var centerShare = cell / MathF.Max(cell, center.Radius);
            var anchor = 1 - .9f * SceneDepthSampler.Smooth(.28f, .62f, center.Radius / radius)
                * SceneDepthSampler.Smooth(3, 12, center.Radius);
            var total = centerShare * centerShare * center.Highlight * anchor;
            var colors = input.Read(x, y) * total;
            var density = 64 / (MathF.PI * radius * radius);
            for (var sy = 0; sy < height; sy++)
            for (var sx = 0; sx < width; sx++)
            {
                var other = samples[sy * width + sx];
                var distance = MathF.Sqrt((sx - x) * (sx - x) + (sy - y) * (sy - y));
                if (other.Highlight <= 0 || other.Radius < distance) continue;
                var share = cell / MathF.Max(cell, MathF.Max(center.Radius, other.Radius));
                var weight = density * share * share * other.Highlight * (other.Depth > center.Depth + 1e-4f ? behind : 1)
                    * other.AreaScale * other.Coverage(distance * distance);
                colors += input.Read(sx, sy) * weight;
                total += weight;
            }
            var result = aperture.Gather(x, y, center, behind);
            for (var channel = 0; channel < 4; channel++)
                Assert.InRange(MathF.Abs(result[channel] - colors[channel] / total), 0, 1f / 255);
        }
    }

    [Fact]
    public void The_circle_of_confusion_scales_the_gaussian_width()
    {
        var narrow = new RelativeDepthAperture.Sample(.8f, 20, 1);
        var wide = new RelativeDepthAperture.Sample(.9f, 40, 1);

        Assert.Equal(1, narrow.Coverage(0));
        Assert.InRange(MathF.Abs(narrow.Coverage(100) - MathF.Exp(-.78125f)), 0, .0001f);
        Assert.Equal(narrow.Coverage(100), wide.Coverage(400));
        Assert.True(wide.Coverage(100) > narrow.Coverage(100));
    }

    [Fact]
    public void Gaussian_defocus_respects_which_plane_is_in_front()
    {
        const int size = 129, edge = size / 2;
        using var photo = Pixels.NewColor(size, size);
        var depth = new float[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var near = x < edge;
            photo.SetPixel(x, y, near ? SKColors.Red : SKColors.Blue);
            depth[y * size + x] = near ? 1 : 2;
        }
        var map = new MoGeMap(size, size, 1, depth, new float[depth.Length * 3]) { ModelSha256 = RelativeSceneDepth.Hash };
        var controls = new SceneDepthControls { Focus = 0, Radius = 32, FocusRange = 0, BlurHighlights = 0, EdgeSmoothing = 0 };
        var effect = SceneDepthEffect.Capture(SceneDepthKind.FocusBlur, controls, map, null,
            size, size, size, size, 0, SKMatrix.Identity);
        var document = new Document(size, size);
        document.Layers.Add(Layer.Raster("Two planes", photo));
        var layer = new Layer { Kind = LayerKind.Adjustment, SceneDepth = effect };
        document.Layers.Add(layer);

        using var nearFocused = DocumentRenderer.Flatten(document);
        Assert.Equal(SKColors.Red, nearFocused.GetPixel(edge - 1, edge));
        Assert.Equal(SKColors.Blue, nearFocused.GetPixel(edge, edge));

        layer.SceneDepth = effect with { Controls = controls with { Focus = 1 } };
        using var farFocused = DocumentRenderer.Flatten(document);
        var overlap = farFocused.GetPixel(edge + 4, edge);
        Assert.InRange(overlap.Red, 20, 200);
        Assert.InRange(overlap.Blue, 55, 235);
        Assert.Equal(SKColors.Blue, farFocused.GetPixel(edge + 33, edge));
    }

    [Fact]
    public void Shared_depth_blur_frame_matches_a_partial_band_refresh()
    {
        const int width = 512, height = 640, mapWidth = 24, mapHeight = 30;
        using var photo = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint())
        {
            canvas.Clear(new(38, 66, 51));
            paint.Color = new(195, 135, 72);
            for (var x = 0; x < width; x += 18)
                canvas.DrawRect(SKRect.Create(x, 0, 7, height), paint);
            paint.Color = new(200, 214, 230);
            for (var y = 0; y < height; y += 23)
                canvas.DrawRect(SKRect.Create(0, y, width, 3), paint);
        }
        var depth = new float[mapWidth * mapHeight];
        for (var y = 0; y < mapHeight; y++)
        for (var x = 0; x < mapWidth; x++)
            depth[y * mapWidth + x] = x < 9 ? 1.23f : 1.8f + y / 200f;
        var map = new MoGeMap(mapWidth, mapHeight, 1, depth, new float[depth.Length * 3])
        {
            ModelSha256 = RelativeSceneDepth.Hash
        };
        var controls = new SceneDepthControls { Focus = .23, Radius = 32, FocusRange = .08, EdgeSmoothing = 0 };
        var effect = SceneDepthEffect.Capture(SceneDepthKind.FocusBlur, controls, map, null,
            width, height, width, height, 0, SKMatrix.Identity);
        var document = new Document(width, height);
        document.Layers.Add(Layer.Raster("Depth blur source", photo));
        document.Layers.Add(new Layer { Kind = LayerKind.Adjustment, SceneDepth = effect });

        using var full = DocumentRenderer.Flatten(document);
        using var partial = Pixels.NewColor(width, height);
        var damage = new SKRectI(130, 178, 430, 462);
        DocumentRenderer.RenderViewport(document, partial, damage, RenderView.Identity, null,
            viewport: document.Bounds, exactDamage: true);
        for (var y = damage.Top; y < damage.Bottom; y++)
        for (var x = damage.Left; x < damage.Right; x++)
            Assert.Equal(full.GetPixel(x, y), partial.GetPixel(x, y));
    }

    [Fact]
    public void Defocused_point_fades_at_the_aperture_rim_without_a_visible_sharp_copy()
    {
        const int size = 81, center = size / 2, radius = 32;
        using var photo = Pixels.NewColor(size, size);
        using (var canvas = new SKCanvas(photo)) canvas.Clear(SKColors.Black);
        photo.SetPixel(center, center, SKColors.White);
        var sample = new RelativeDepthAperture.Sample(.9f, radius, 1);
        var samples = Enumerable.Repeat(sample, size * size).ToArray();
        var aperture = new RelativeDepthAperture(new PixelBuffer(photo), samples, radius);

        float At(int offset) => aperture.Gather(center + offset, center, sample, behind: 1).R;
        Assert.InRange(At(0), 0, 1f / 255);
        Assert.True(At(radius - 3) > At(radius - 1));
        Assert.True(At(radius - 1) > At(radius));
        Assert.Equal(0, At(radius));
    }

    [Fact]
    public void Interpolated_aperture_stays_close_to_dense_blur_and_keeps_the_focused_plane()
    {
        const int size = 88, radius = 28;
        using var photo = Pixels.NewColor(size, size);
        var samples = new RelativeDepthAperture.Sample[size * size];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var level = (byte)(40 + 30 * ((x * 7 + y * 11) % 5));
            photo.SetPixel(x, y, new SKColor(level, (byte)(x * 2), (byte)(y * 2)));
            samples[y * size + x] = x < 24 ? new(.25f, 0, 1) : new(.85f, 22, 1);
        }

        var aperture = new RelativeDepthAperture(new PixelBuffer(photo), samples, radius);
        var points = new[] { (21, 35), (26, 41), (31, 53), (47, 37), (58, 46) };
        PixelValue At(int x, int y) => aperture.Gather(x, y, samples[y * size + x], x < 24 ? 0 : 1);
        var exact = points.Select(p => At(p.Item1, p.Item2)).ToArray();

        aperture.PrepareGrid(0, 0, 1, 22, parallel: true);
        Assert.Equal(exact[0], At(21, 35));
        for (var i = 1; i < points.Length; i++)
        {
            var value = At(points[i].Item1, points[i].Item2);
            for (var channel = 0; channel < 4; channel++)
                Assert.InRange(MathF.Abs(value[channel] - exact[i][channel]), 0, 3f / 255);
        }

        // A band can start between grid points. Its overlapping results must use the same grid phase.
        const int left = 5, top = 7, bandWidth = size - left, bandHeight = size - top;
        using var band = Pixels.NewColor(bandWidth, bandHeight);
        using (var canvas = new SKCanvas(band)) canvas.DrawBitmap(photo, -left, -top);
        var bandSamples = new RelativeDepthAperture.Sample[bandWidth * bandHeight];
        for (var row = 0; row < bandHeight; row++)
            Array.Copy(samples, (row + top) * size + left, bandSamples, row * bandWidth, bandWidth);
        var bandAperture = new RelativeDepthAperture(new PixelBuffer(band), bandSamples, radius, left, top);
        bandAperture.PrepareGrid(left, top, 1, 22, parallel: false);
        var bandValue = bandAperture.Gather(47 - left, 37 - top, samples[37 * size + 47], behind: 1);
        var wholeValue = At(47, 37);
        for (var channel = 0; channel < 4; channel++)
            Assert.InRange(MathF.Abs(bandValue[channel] - wholeValue[channel]), 0, .00001f);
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
