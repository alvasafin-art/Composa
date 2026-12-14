using System.Diagnostics;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;
using Xunit.Abstractions;

namespace Composa.Core.Tests;

[Collection("Composition cache measurements")]
public sealed class CompositionCacheTests(ITestOutputHelper output)
{
    private static readonly RenderOptions Reference = new() { BypassCompositionCache = true };

    [Theory]
    [InlineData(10, false)]
    [InlineData(40, false)]
    [InlineData(80, false)]
    [InlineData(10, true)]
    [InlineData(40, true)]
    [InlineData(80, true)]
    public void Stroke_damage_matches_uncached_rendering(int count, bool blur)
    {
        const int width = 1280, height = 768;
        var document = new Document(width, height) { CameraCpuSurface = true };
        for (var i = 0; i < count; i++)
        {
            var pixels = Pixels.NewColor(width, height);
            pixels.Erase(new SKColor((byte)(86 + i), (byte)(190 - i), 110, 180));
            document.Layers.Add(Layer.Raster($"Layer {i}", pixels));
        }
        document.SetActive(document.Layers[^1].Id);
        if (blur) document.Layers.Add(Layer.ForAdjustment(new GaussianBlurAdjustment { Radius = 20 }));
        var session = new EditorSession(document)
        {
            Tool = Tool.Brush, Brush = new BrushSettings { Size = 64, Hardness = .5, Opacity = .85, Flow = .7 }
        };

        using var actual = Pixels.NewColor(width, height);
        using var expected = Pixels.NewColor(width, height);
        var frame = actual.Info.Rect;
        var view = RenderView.Identity;
        var cold = Time(() => session.RenderViewportFrame(actual, frame, view));
        var uncached = Time(() => DocumentRenderer.RenderViewport(document, expected, frame, view, Reference));
        AssertRegion(expected, actual, frame);
        List<double> warm = [], baseline = [], local = [], localBaseline = [];
        for (var i = 0; i < 7; i++)
        {
            warm.Add(Time(() => session.RenderViewportFrame(actual, frame, view)));
            baseline.Add(Time(() => DocumentRenderer.RenderViewport(document, expected, frame, view, Reference)));
            AssertRegion(expected, actual, frame);
        }

        SKRectI? change = null;
        session.CanvasChanged += rect => change = rect;
        Assert.True(session.BeginStroke(new(400, 350), out var error), error);
        var before = DocumentRenderer.CompositionCacheStatistics.Hits;
        for (var i = 0; i < 17; i++)
        {
            change = null;
            session.ContinueStroke(new(424 + 24 * i, 350));
            var c = Assert.IsType<SKRectI>(change);
            var rect = new SKRectI((c.Left - 3) / 64 * 64, (c.Top - 3) / 64 * 64,
                (c.Right + 66) / 64 * 64, (c.Bottom + 66) / 64 * 64);
            var cachedTime = Time(() => session.RenderViewportFrame(actual, rect, view, bandExtent: frame));
            var referenceTime = Time(() => DocumentRenderer.RenderViewport(document, expected, rect, view, Reference, frame));
            AssertRegion(expected, actual, rect);
            if (i >= 2) { local.Add(cachedTime); localBaseline.Add(referenceTime); }
        }
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > before);

        session.EndStroke();
        session.RenderViewportFrame(actual, frame, view);
        DocumentRenderer.RenderViewport(session.Document, expected, frame, view, Reference);
        AssertRegion(expected, actual, frame);
        Assert.True(session.History.CanUndo);
        session.Undo();
        session.RenderViewportFrame(actual, frame, view);
        DocumentRenderer.RenderViewport(session.Document, expected, frame, view, Reference);
        AssertRegion(expected, actual, frame);
        Assert.True(session.BeginStroke(new(120, 140), out error), error);
        session.ContinueStroke(new(160, 140));
        session.CancelStroke();
        session.RenderViewportFrame(actual, frame, view);
        DocumentRenderer.RenderViewport(session.Document, expected, frame, view, Reference);
        AssertRegion(expected, actual, frame);
        output.WriteLine(FormattableString.Invariant(
            $"layers={count}, blur={blur}, ms: cold {cold:F3}/{uncached:F3}, warm {Median(warm):F3}/{Median(baseline):F3}, stroke {Median(local):F3}/{Median(localBaseline):F3} (cached/reference)"));
    }

    [Theory]
    [InlineData(ColorDepth.Eight, 1f)]
    [InlineData(ColorDepth.Eight, .73f)]
    [InlineData(ColorDepth.Sixteen, .73f)]
    public void Clones_masks_effects_overrides_and_stack_edits_match_the_reference(ColorDepth depth, float scale)
    {
        var profile = depth == ColorDepth.Eight ? RgbProfile.Srgb : RgbProfile.DisplayP3;
        var document = new Document(840, 640) { Depth = depth, Profile = profile, CameraCpuSurface = true };
        using var background = Paint(840, 640, new(42, 94, 180, 229));
        using var basePixels = Paint(425, 390, new(225, 65, 88, 122));
        using var clippedPixels = Paint(380, 350, new(72, 45, 201, 149));
        using var topPixels = Paint(340, 290, new(91, 172, 43, 153));
        using var mask = Pixels.NewMask(425, 390, 177);
        document.Layers.Add(Layer.Raster("Background", background));
        var group = Layer.Group("Masked pass-through");
        group.Opacity = .72;
        var layer = Layer.Raster("Base", basePixels, 108, 83);
        layer.Blend = BlendMode.Multiply;
        layer.Mask = mask;
        layer.Effects = new LayerEffects { Shadow = new() { Blur = 8, Distance = 7 } };
        var clipped = Layer.Raster("Clipped", clippedPixels, 145, 115);
        clipped.Clipped = true;
        group.Children.AddRange([layer, clipped, Layer.ForAdjustment(new ExposureAdjustment { Exposure = .22 })]);
        document.Layers.Add(group);
        document.Layers.Add(Layer.Raster("Top", topPixels, 180, 156));
        document.SetActive(document.Layers[^1].Id);

        using var actual = Paint(664, 540, default);
        using var expected = Paint(664, 540, default);
        var frame = actual.Info.Rect;
        var view = new RenderView(scale, new(11.23f, 5.71f));
        var damage = new SKRectI(96, 78, 351, 345);
        Check(document, frame);
        var before = DocumentRenderer.CompositionCacheStatistics.Hits;
        Check(document.Clone(), frame);
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > before);

        var clone = document.Clone();
        var moving = clone.Layers[^1];
        moving.Transform = moving.Transform.Translated(-61, 38);
        Check(clone, frame);
        Check(clone, damage);
        using var changedBelow = Paint(840, 640, new(132, 180, 23, 207));
        clone.Layers[0].Pixels = changedBelow;
        Check(clone, frame);
        mask.Erase(SKColors.White);
        Pixels.Invalidate(mask);
        Check(clone, frame);
        var hidden = moving.Clone();
        hidden.Visible = false;
        Check(clone, frame, new() { [moving.Id] = hidden });
        clone.Layers.Reverse();
        Check(clone, frame);
        Check(document.Clone(), frame);

        SKBitmap Paint(int w, int h, SKColor color)
        {
            var bitmap = Pixels.NewWorkingColor(w, h, depth, profile);
            bitmap.Erase(color);
            return bitmap;
        }

        void Check(Document input, SKRectI region, Dictionary<Guid, Layer>? overrides = null)
        {
            DocumentRenderer.RenderViewport(input, actual, region, view,
                new RenderOptions { Overrides = overrides }, frame, exactDamage: true);
            DocumentRenderer.RenderViewport(input, expected, region, view,
                new RenderOptions { Overrides = overrides, BypassCompositionCache = true }, frame, exactDamage: true);
            AssertRegion(expected, actual, frame);
        }
    }

    [Fact]
    public void Cache_has_a_global_limit_across_documents_and_sampling_grids()
    {
        using var pixels = Pixels.NewColor(768, 512);
        pixels.Erase(SKColors.DarkOliveGreen);
        using var target = Pixels.NewColor(768, 512);
        for (var i = 0; i < 40; i++)
        {
            var document = new Document(768, 512) { CameraCpuSurface = true };
            document.Layers.AddRange([Layer.Raster("One", pixels), Layer.Raster("Two", pixels)]);
            var grid = new RenderView(.93f, new(i / 4f, i / 4f));
            DocumentRenderer.Render(document, target, target.Info.Rect, grid);
            var stats = DocumentRenderer.CompositionCacheStatistics;
            Assert.InRange(stats.Bytes, 1, DocumentRenderer.CompositionCacheBudget);
            Assert.InRange(stats.Count, 1, 1024);
        }
    }

    [Fact]
    public void Moving_a_child_in_a_pass_through_folder_reuses_its_lower_siblings()
    {
        var doc = new Document(900, 660) { CameraCpuSurface = true };
        using var material = Pixels.NewColor(640, 510);
        using (var canvas = new SKCanvas(material))
        using (var paint = new SKPaint { Color = SKColors.Orange.WithAlpha(179), IsAntialias = true })
            canvas.DrawOval(new SKRect(13.5f, 8.6f, 621.8f, 503.25f), paint);
        var group = Layer.Group("Pass-through");
        doc.Layers.Add(group);
        var orphan = Layer.Raster("Orphaned clipping child", material);
        orphan.Clipped = true;
        group.Children.Add(orphan);
        for (var i = 0; i < 12; i++)
            group.Children.Add(Layer.Raster($"Material {i}", material, i * 3, i * 5));
        var moving = group.Children[^1];
        doc.SetActive(moving.Id);
        using var actual = Pixels.NewColor(900, 660);
        using var expected = Pixels.NewLike(actual);
        var full = actual.Info.Rect;
        var view = RenderView.Identity;
        DocumentRenderer.RenderViewport(doc, actual, full, view, null, full);
        DocumentRenderer.RenderViewport(doc, expected, full, view, Reference, full);
        AssertRegion(expected, actual, full);

        var copy = doc.Clone();
        var child = copy.Find(moving.Id)!;
        child.Transform = child.Transform.Translated(13.25, -12.5);
        var damage = new SKRectI(60, 40, 580, 498);
        var hits = DocumentRenderer.CompositionCacheStatistics.Hits;
        DocumentRenderer.RenderViewport(copy, actual, damage, view, null, full, exactDamage: true);
        DocumentRenderer.RenderViewport(copy, expected, damage, view, Reference, full, exactDamage: true);
        AssertRegion(expected, actual, full);
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > hits);
    }

    [Fact]
    public void Moving_a_styled_layer_reuses_the_seed_on_a_cropped_native_band()
    {
        var doc = new Document(960, 630) { CameraCpuSurface = true };
        using var pixels = Pixels.NewColor(720, 450);
        using (var canvas = new SKCanvas(pixels))
        using (var paint = new SKPaint { Color = SKColors.Orchid.WithAlpha(146), IsAntialias = true })
            canvas.DrawOval(new SKRect(10.5f, 12.9f, 697.6f, 441.2f), paint);
        for (var i = 0; i < 9; i++)
            doc.Layers.Add(Layer.Raster($"Layer {i}", pixels, i * 8, i * 5));
        var moving = doc.Layers[^1];
        moving.Effects = new LayerEffects { Shadow = new() { Blur = 6, Distance = 7 } };
        doc.SetActive(moving.Id);
        using var actual = Pixels.NewColor(960, 630);
        using var expected = Pixels.NewLike(actual);
        var full = actual.Info.Rect;
        DocumentRenderer.RenderViewport(doc, actual, full, RenderView.Identity, null);
        DocumentRenderer.RenderViewport(doc, expected, full, RenderView.Identity, Reference);
        AssertRegion(expected, actual, full);
        moving.Transform = moving.Transform.Translated(17, -21);
        var damage = new SKRectI(393, 210, 501, 416);
        var hits = DocumentRenderer.CompositionCacheStatistics.Hits;
        DocumentRenderer.RenderViewport(doc, actual, damage, RenderView.Identity, null, full);
        DocumentRenderer.RenderViewport(doc, expected, damage, RenderView.Identity, Reference, full);
        AssertRegion(expected, actual, full);
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > hits);
    }

    [Fact]
    public void A_changed_lower_raster_does_not_invalidate_disjoint_chunks()
    {
        var doc = new Document(960, 630) { CameraCpuSurface = true };
        using var far = Pixels.NewColor(270, 370);
        using var fullLayer = Pixels.NewColor(960, 630);
        far.Erase(SKColors.Coral);
        fullLayer.Erase(SKColors.Navy.WithAlpha(98));
        var changed = Layer.Raster("Outside the damage", far, 564, 90);
        doc.Layers.Add(changed);
        doc.Layers.Add(Layer.Raster("Upper", fullLayer));
        doc.SetActive(doc.Layers[1].Id);
        using var actual = Pixels.NewLike(fullLayer);
        using var expected = Pixels.NewLike(actual);
        var frame = actual.Info.Rect;
        DocumentRenderer.RenderViewport(doc, actual, frame, RenderView.Identity, null);
        DocumentRenderer.RenderViewport(doc, expected, frame, RenderView.Identity, Reference);
        AssertRegion(expected, actual, frame);

        changed.Transform = changed.Transform.Translated(47, 8);
        var damage = new SKRectI(74, 115, 186, 371);
        var hits = DocumentRenderer.CompositionCacheStatistics.Hits;
        DocumentRenderer.RenderViewport(doc, actual, damage, RenderView.Identity, null, frame);
        DocumentRenderer.RenderViewport(doc, expected, damage, RenderView.Identity, Reference, frame);
        AssertRegion(expected, actual, frame);
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > hits);

        changed.Transform = changed.Transform.Translated(-593, 0);
        DocumentRenderer.RenderViewport(doc, actual, damage, RenderView.Identity, null, frame);
        DocumentRenderer.RenderViewport(doc, expected, damage, RenderView.Identity, Reference, frame);
        AssertRegion(expected, actual, frame);
    }
    [Fact]
    public void Gaussian_damage_at_the_canvas_edge_matches_a_full_render()
    {
        const int width = 1200, height = 640;
        var doc = new Document(width, height) { CameraCpuSurface = true };
        using var basePixels = Pixels.NewColor(width, height);
        using var overlay = Pixels.NewColor(275, 320);
        using (var canvas = new SKCanvas(basePixels))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            for (var i = 0; i < 48; i++)
            {
                paint.Color = new SKColor((byte)(61 + i * 3), (byte)(22 + i * 4), 162, (byte)(139 + i * 2));
                canvas.DrawRect(i * 25, 0, 25, height, paint);
            }
        }
        overlay.Erase(new SKColor(210, 214, 47, 109));
        doc.Layers.Add(Layer.Raster("Backdrop", basePixels));
        var top = Layer.Raster("Moving", overlay, 911, 301);
        doc.Layers.Add(top);
        doc.Layers.Add(Layer.ForAdjustment(new GaussianBlurAdjustment { Radius = 21.5 }));
        doc.SetActive(top.Id);
        using var actual = Pixels.NewColor(width, height);
        using var expected = Pixels.NewLike(actual);
        var full = actual.Info.Rect;
        var view = new RenderView(1, new(-12, -9));
        DocumentRenderer.RenderViewport(doc, actual, full, view, null);
        DocumentRenderer.RenderViewport(doc, expected, full, view, Reference);
        AssertRegion(expected, actual, full);

        top.Transform = top.Transform.Translated(19, 29);
        var damage = new SKRectI(961, 480, width, height);
        DocumentRenderer.RenderViewport(doc, actual, damage, view, null, full, exactDamage: true);
        DocumentRenderer.RenderViewport(doc, expected, full, view, Reference);
        AssertRegion(expected, actual, damage);
    }
    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Oversize_frames_do_not_churn_the_cache(ColorDepth depth)
    {
        const int width = 3072, height = 2048;
        var profile = depth == ColorDepth.Eight ? RgbProfile.Srgb : RgbProfile.DisplayP3;
        var document = new Document(width, height) { Depth = depth, Profile = profile, CameraCpuSurface = true };
        using var basePixels = Pixels.NewWorkingColor(width, height, depth, profile);
        using var overlay = Pixels.NewWorkingColor(620, 490, depth, profile);
        basePixels.Erase(SKColors.Navy);
        using (var canvas = new SKCanvas(overlay))
        using (var paint = new SKPaint { Color = SKColors.Gold.WithAlpha(180), IsAntialias = true })
            canvas.DrawOval(new SKRect(12.5f, 18.1f, 594.9f, 488.6f), paint);
        document.Layers.Add(Layer.Raster("Backdrop", basePixels));
        for (var i = 0; i < 12; i++)
            document.Layers.Add(Layer.Raster($"Overlay {i}", overlay, 620 + i * 5, 480 - i * 4));
        var moving = document.Layers[^1];
        document.SetActive(moving.Id);
        using var actual = Pixels.NewLike(basePixels);
        using var expected = Pixels.NewLike(actual);
        var full = actual.Info.Rect;
        var view = RenderView.Identity;
        var before = DocumentRenderer.CompositionCacheStatistics;
        List<double> frames = [], referenceFrames = [];
        for (var i = 0; i < 5; i++)
        {
            moving.Transform = moving.Transform.Translated(5, -2);
            frames.Add(Time(() => DocumentRenderer.RenderViewport(document, actual, full, view, null)));
            referenceFrames.Add(Time(() => DocumentRenderer.RenderViewport(document, expected, full, view, Reference)));
            AssertRegion(expected, actual, full);
        }
        Assert.Equal(before, DocumentRenderer.CompositionCacheStatistics);

        var damage = new SKRectI(610, 480, 808, 673);
        var misses = DocumentRenderer.CompositionCacheStatistics.Hits;
        List<double> patch = [], referencePatch = [];
        for (var i = 0; i < 5; i++)
        {
            moving.Transform = moving.Transform.Translated(-3, 4);
            patch.Add(Time(() => DocumentRenderer.RenderViewport(document, actual, damage, view, null, full, exactDamage: true)));
            referencePatch.Add(Time(() => DocumentRenderer.RenderViewport(document, expected, damage, view, Reference, full, exactDamage: true)));
            AssertRegion(expected, actual, full);
        }
        Assert.True(DocumentRenderer.CompositionCacheStatistics.Hits > misses);
        output.WriteLine(FormattableString.Invariant(
            $"3072x2048 {depth}, ms: full edit {Median(frames):F3}/{Median(referenceFrames):F3}, local edit {Median(patch):F3}/{Median(referencePatch):F3} (cached/reference)"));
    }
    private static void AssertRegion(SKBitmap expected, SKBitmap actual, SKRectI region)
    {
        var source = expected.GetPixelSpan();
        var target = actual.GetPixelSpan();
        var left = region.Left * actual.BytesPerPixel;
        var bytes = region.Width * actual.BytesPerPixel;
        for (var y = region.Top; y < region.Bottom; y++)
            Assert.True(source.Slice(y * expected.RowBytes + left, bytes).SequenceEqual(
                target.Slice(y * actual.RowBytes + left, bytes)), $"Pixels differ at y={y} in {region}");
    }

    private static double Time(Action draw)
    {
        var start = Stopwatch.GetTimestamp();
        draw();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
}

[CollectionDefinition("Composition cache measurements", DisableParallelization = true)]
public sealed class CompositionCacheMeasurements;