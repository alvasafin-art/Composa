using System.Numerics;
using System.Text.Json;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class SceneDepthOpticalTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(192)]
    [InlineData(255)]
    public void A_mixed_sky_edge_inherits_the_continuous_atmosphere_without_changing_alpha(int lowAir)
    {
        const uint far = 4093, sky = 4094;
        const int foregroundAlpha = 128;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(0x33435644);
            writer.Write(2); writer.Write(1);
            writer.Write(far | (sky << 12) | ((uint)lowAir << 24));
            writer.Write((sky << 12) | ((uint)foregroundAlpha << 24));
            writer.Write((uint)lowAir << 24);
            writer.Write(0x123456u | ((uint)foregroundAlpha << 24));
        }
        stream.Position = 0;
        var coverage = SceneDepthCoverage.Read(stream, stream.Length);
        var sample = coverage.Evaluate(1, 0, depth => depth, .86f, false, false, .2f);
        var expected = (1 - foregroundAlpha / 255f) * (.2f + .8f * lowAir / 255f);
        Assert.Equal(expected, sample.Opacity, 5);
        Assert.Equal(foregroundAlpha / 255f, coverage.At(1, 0).Coverage, 5);
    }

    [Fact]
    public void Fog_replaces_the_distant_color_at_soft_edges_and_the_range_keeps_fractional_coverage()
    {
        const int w = 280, h = 192, mw = 56, mh = 48;
        const float start = .08f, density = 4.9f;
        var front = new Vector3(.34f, .34f, .021f);
        var back = new Vector3(.013f, .031f, .068f);
        var tint = new Vector3(Decode(181 / 255f), Decode(201 / 255f), Decode(223 / 255f));
        var trueFarFog = 1 - MathF.Exp(-density * (1 - start));
        var depth = new float[mw * mh];
        var normals = new float[depth.Length * 3];
        using var source = Pixels.NewColor(w, h);
        var pixels = new PixelBuffer(source);
        var groundTruth = new float[w * h];
        using var reference = Pixels.NewColor(w, h);
        var expected = new PixelBuffer(reference);
        for (var y = 0; y < mh; y++)
        for (var x = 0; x < mw; x++)
        {
            // The calibrated coarse depth misses both holes and subpixel teeth.
            depth[y * mw + x] = (x + .5f) * w / mw < Edge((y + .5f) * h / mh) ? 2 : 9;
            normals[(y * mw + x) * 3 + 2] = -1;
        }
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            float fg = 0, total = 0;
            // Integrate the known optical point spread on both sides of the
            // slanted, subpixel-frequency silhouette and its narrow openings.
            for (var v = -11; v <= 11; v++)
            for (var u = -11; u <= 11; u++)
            {
                var dx = u / 8f;
                var dy = v / 8f;
                var sx = x + .5f + dx;
                var sy = y + .5f + dy;
                var weight = MathF.Exp(-(dx * dx + dy * dy) / .91f);
                total += weight;
                if (sx >= Edge(sy) || InGap(sx, sy)) continue;
                fg += weight;
            }
            fg /= total;
            groundTruth[y * w + x] = 1 - fg;
            pixels.Write(x, y, Color(front * fg + back * (1 - fg)));
            expected.Write(x, y, Color(front * fg + Vector3.Lerp(back, tint, trueFarFog) * (1 - fg)));
        }
        Pixels.Invalidate(source);
        Pixels.Invalidate(reference);
        var map = new MoGeMap(mw, mh, 50, depth, normals);
        var coverage = SceneDepthCoverage.Build(source, map, 2, 9, CancellationToken.None);
        var controls = new SceneDepthControls { FogStart = start, Density = density, FogColor = 0xffb5c9df };
        var fog = SceneDepthEffect.Capture(SceneDepthKind.Fog, controls, map, null, w, h, w, h, 0, SKMatrix.Identity);
        var doc = new Document(w, h);
        doc.Layers.Add(Layer.Raster("Optical reference source", source));
        var layer = new Layer { Name = "Fog", Kind = LayerKind.Adjustment, SceneDepth = fog };
        doc.Layers.Add(layer);
        using var coarse = DocumentRenderer.Flatten(doc);
        layer.SceneDepth = fog with { Coverage = coverage };
        using var corrected = DocumentRenderer.Flatten(doc);
        var n = 0;
        double before = 0, after = 0, opacityError = 0, compositedOnlyError = 0;
        float Weight(float depthValue) => float.IsFinite(depthValue) && depthValue > .8f ? 1 : 0;
        for (var y = 15; y < h - 13; y++)
        for (var x = 155; x < 223; x++)
        {
            var exactAlpha = groundTruth[y * w + x];
            if (exactAlpha is < .025f or > .975f) continue;
            n++;
            var response = coverage.Evaluate(x + .5f, y + .5f, Weight, .86f, true, false);
            opacityError += Math.Abs(response.Opacity - exactAlpha);
            var target = reference.GetPixel(x, y);
            before += Difference(target, coarse.GetPixel(x, y));
            after += Difference(target, corrected.GetPixel(x, y));
            var plate = source.GetPixel(x, y);
            var compositeOnly = Color(Vector3.Lerp(new(Decode(plate.Red / 255f), Decode(plate.Green / 255f),
                Decode(plate.Blue / 255f)), tint, response.Opacity * trueFarFog));
            compositedOnlyError += Difference(target, new SKColor((byte)MathF.Round(255 * compositeOnly.R),
                (byte)MathF.Round(255 * compositeOnly.G), (byte)MathF.Round(255 * compositeOnly.B)));
        }

        var result = new { samples = n, unrefinedRgbMae = before / (3 * n), finishedRgbMae = after / (3 * n),
            singleColorBlendRgbMae = compositedOnlyError / (3 * n), foregroundAlphaMae = opacityError / n };
        if (Environment.GetEnvironmentVariable("COMPOSA_SCENE_SURFACE_FIX_QA") is { } qa)
        {
            var destination = Path.Combine(qa, "analytic");
            Directory.CreateDirectory(destination);
            ImageFiles.Save(source, Path.Combine(destination, "optical-source.png"), ExportFormat.Png);
            ImageFiles.Save(reference, Path.Combine(destination, "optical-fog-reference.png"), ExportFormat.Png);
            ImageFiles.Save(corrected, Path.Combine(destination, "optical-fog-render.png"), ExportFormat.Png);
            File.WriteAllText(Path.Combine(destination, "optical-edge.json"), JsonSerializer.Serialize(result));
        }
        Assert.True(n > 300);
        Assert.True(after < before * .58, JsonSerializer.Serialize(result));
        Assert.True(after < compositedOnlyError, JsonSerializer.Serialize(result));
        Assert.True(opacityError / n < .21, JsonSerializer.Serialize(result));

        static float Edge(float y) => 189.2f + MathF.Sin(.075f * y) * 6.6f + MathF.Sin(y * 1.17f) * .81f;
        static bool InGap(float x, float y) =>
            MathF.Abs(x - (168.7f + (y - 55) * .12f)) < 1.5f && y is > 55 and < 97 ||
            MathF.Abs(x - (177.2f - (y - 112) * .1f)) < .95f && y is > 112 and < 146;
        static int Difference(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
        static float Encode(float value) => value <= .0031308f ? 12.92f * value : 1.055f * MathF.Pow(value, 1 / 2.4f) - .055f;
        static float Decode(float value) => value <= .04045f ? value / 12.92f : MathF.Pow((value + .055f) / 1.055f, 2.4f);
        static PixelValue Color(Vector3 value) => new(Encode(value.X), Encode(value.Y), Encode(value.Z), 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(.86)]
    [InlineData(1)]
    public void Gesture_range_reuses_the_same_four_optical_samples_and_brush(double smoothing)
    {
        const int width = 180, height = 120, step = 3;
        var profile = Composa.ColorManagement.RgbProfile.DisplayP3;
        using var source = Pixels.NewWorkingColor(width, height, ColorDepth.Sixteen, profile);
        var colors = new PixelBuffer(source);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var t = Math.Clamp((x - 59.25f - .13f * y) / 2.3f, 0, 1);
            var a = y < 8 ? .27f : 1;
            colors.Write(x, y, new PixelValue(a * (.46f - .29f * t), a * (.31f - .19f * t), a * (.08f + .32f * t), a));
        }
        Pixels.Invalidate(source);
        var depths = new float[30*20];
        for (var y = 0; y < 20; y++)
        for (var x = 0; x < 30; x++)
            depths[y*30 + x] = (x + .5f)*6 < 60 + .13f * (y + .5f)*6 ? 2 : 9;
        var map = new MoGeMap(30, 20, 30, depths, new float[depths.Length*3]);
        var controls = new SceneDepthControls { Near = .17, Far = 1, Feather = .11, EdgeSmoothing = smoothing };
        var depth = SceneDepthEffect.Capture(SceneDepthKind.RangeMask, controls, map, null, width, height,
            width, height, 0, SKMatrix.Identity) with { Coverage = SceneDepthCoverage.Build(source, map, 2, 9, CancellationToken.None) };
        depth = depth.Paint(new SKPoint(55, 39), new SKPoint(67, 65), 9, true);
        using var backdrop = Pixels.NewWorkingColor(width / step, height / step, ColorDepth.Sixteen, profile);
        using (var canvas = new SKCanvas(backdrop))
            canvas.DrawImage(Pixels.ImageOf(source), SKRect.Create(backdrop.Width, backdrop.Height), new SKSamplingOptions(SKFilterMode.Linear));
        using var grade = Pixels.Clone(backdrop);
        new ExposureAdjustment { Exposure = .78 }.Apply(grade, grade.Info.Rect, 0, 0, step, parallel: false);
        using var expected = Pixels.Clone(grade);
        SceneDepthRenderer.Apply(depth, backdrop, expected, 0, 0, step, parallel: false);
        using var gesture = Pixels.NewLike(backdrop);
        SceneDepthRenderer.ApplyRangeGesture(depth, backdrop, grade, gesture, step);
        var aPixels = new PixelBuffer(expected);
        var bPixels = new PixelBuffer(gesture);
        for (var y = 0; y < gesture.Height; y++)
        for (var x = 0; x < gesture.Width; x++)
        {
            var a = aPixels.Read(x, y);
            var b = bPixels.Read(x, y);
            Assert.InRange(Math.Abs(a.R-b.R)+Math.Abs(a.G-b.G)+Math.Abs(a.B-b.B), 0, .00001);
            Assert.Equal(a.A,b.A);
        }
    }

}
