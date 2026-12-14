using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Composa.Core.Tests;

// CaptureStrokeBase observes the process-wide cache that frame snapshot tests explicitly clear.
[Collection("Viewport pyramid diagnostics")]
public sealed class LayerEffectsPerformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void Small_outside_strokes_preserve_Skia_morphology_and_partial_alpha_rounding(int reach)
    {
        using var source = Pixels.NewMask(239, 167);
        using var expected = Pixels.NewMask(source.Width, source.Height);
        using var actual = Pixels.NewMask(source.Width, source.Height);
        new Random(171).NextBytes(source.GetPixelSpan());
        using (var canvas = new SKCanvas(expected))
        using (var grow = SKImageFilter.CreateDilate(reach, reach))
        using (var grown = new SKPaint { ImageFilter = grow })
        using (var cut = new SKPaint { BlendMode = SKBlendMode.DstOut })
        {
            canvas.DrawBitmap(source, 0, 0, grown);
            canvas.DrawBitmap(source, 0, 0, cut);
        }
        LayerEffectsRenderer.DrawStrokeRing(source, actual, reach, inside: false);
        AssertExact(expected, actual);

        var window = new SKRectI(9, 28, 178, 114);
        using var cropped = Pixels.NewMask(source.Width, source.Height);
        LayerEffectsRenderer.DrawStrokeRing(source, cropped, reach, inside: false, clip: window);
        for (var y = window.Top; y < window.Bottom; y++)
            Assert.True(expected.GetPixelSpan().Slice(y * expected.RowBytes + window.Left, window.Width).SequenceEqual(
                cropped.GetPixelSpan().Slice(y * cropped.RowBytes + window.Left, window.Width)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Translucent_styled_dabs_match_full_composition_on_the_editor_and_worker(bool scaled, bool background)
    {
        LayerEffectsRenderer.ClearCache();
        using var pixels = Pixels.NewColor(640, 448);
        pixels.Erase(new SKColor(33, 154, 192, 160));
        using var bottom = Pixels.NewColor(640, 448);
        bottom.Erase(SKColors.Gray);
        using var actual = Pixels.NewColor(640, 448);
        using var expected = Pixels.NewColor(640, 448);
        var document = new Document(640, 448);
        document.Layers.Add(Layer.Raster("Underneath", bottom));
        var layer = Layer.Raster("Wet paint", pixels);
        layer.Effects = new LayerEffects
        {
            Shadow = new() { Angle = 29, Blur = 22, Distance = 19, Opacity = .68 },
            Stroke = new() { Size = 3, Opacity = .49 }
        };
        if (scaled) layer.Transform = layer.Transform with { Width = 608, Height = 425.6 };
        document.Layers.Add(layer);
        document.SetActive(layer.Id);
        var session = new EditorSession(document)
        {
            Brush = new BrushSettings { Size = 73, Hardness = .63, Flow = .61, Opacity = .83 },
            Foreground = new SKColor(230, 90, 65, 184)
        };
        session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
        var damage = SKRectI.Empty;
        session.CanvasChanged += area => damage = Geometry.Union(damage, area ?? document.Bounds);
        try
        {
            Assert.True(session.BeginStroke(new SKPoint(160, 150), out var error, mode: BrushMode.Paint, backgroundFrames: background), error);
            for (var i = 0; i < 9; i++)
            {
                if (i > 0) session.ContinueStroke(new SKPoint(160 + 24 * i, 150 + i % 3 * 17));
                var changed = SKRectI.Intersect(damage, document.Bounds);
                Assert.False(changed.IsEmpty);
                using var capture = background ? session.CaptureCanvasRenderFrame() : null;
                capture?.Prepare();
                var renderSession = capture?.Snapshot ?? session;
                if (background) renderSession.RenderViewportRegion(actual, changed, RenderView.Identity, actual.Info.Rect);
                else renderSession.RenderViewportFrame(actual, changed, RenderView.Identity, bandExtent: actual.Info.Rect);
                var rendered = LayerEffectsRenderer.Render(layer.Pixels!, layer.RenderMask(), layer.Effects.Visible(), layer.FillOpacity)!.Value;
                using var image = rendered.Image;
                var options = new RenderOptions
                {
                    PreparedEffects = new Dictionary<Guid, (SKBitmap Image, int Inset)> { [layer.Id] = rendered }
                };
                // Draw the independently rendered effect instead of sharing the
                // preview's grid or the wet-paint override.
                var reference = renderSession.Document.Clone();
                using var immutablePixels = Pixels.Clone(layer.Pixels!);
                reference.Find(layer.Id)!.Pixels = immutablePixels;
                DocumentRenderer.Render(reference, expected, expected.Info.Rect, RenderView.Identity, options);
                AssertExact(expected, actual);
                damage = SKRectI.Empty;
            }
            session.EndStroke();
        }
        finally
        {
            if (session.IsStroking) session.CancelStroke();
            LayerEffectsRenderer.ClearCache();
        }
    }

    [Theory]
    [InlineData(128, 128)]
    [InlineData(129, 128)]
    [InlineData(140, 128)]
    [InlineData(23, 2048)]
    [InlineData(24, 2048)]
    public void A_viewport_retains_styles_without_sweeping_the_cache_on_repaint(int count, int size)
    {
        LayerEffectsRenderer.ClearCache();
        using var actual = Pixels.NewColor(512, 512);
        using var reference = Pixels.NewColor(512, 512);
        var document = new Document(512, 512);
        var style = size == 128
            ? new LayerEffects { Shadow = new() { Blur = 12, Distance = 8 }, Stroke = new() { Size = 3 } }
            : new LayerEffects { ColorOverlay = new() { Opacity = .5 } };
        try
        {
            for (var i = 0; i < count; i++)
            {
                var pixels = Pixels.NewColor(size, size);
                pixels.Erase(new SKColor((byte)(86 + i), (byte)(190 - i), 110, 180));
                var layer = size == 128 ? Layer.Raster($"Layer {i}", pixels, i % 11 * 34, i / 11 * 30) : Layer.Raster($"Layer {i}", pixels);
                layer.Effects = style;
                document.Layers.Add(layer);
            }
            var session = new EditorSession(document);
            var effectsOnly = new RenderOptions { BypassCompositionCache = true };
            var start = LayerEffectsRenderer.CacheStatistics();
            var started = Stopwatch.GetTimestamp();
            DocumentRenderer.Render(document, actual, actual.Info.Rect, RenderView.Identity, effectsOnly);
            var coldTime = Stopwatch.GetElapsedTime(started);
            var cold = LayerEffectsRenderer.CacheStatistics();
            Assert.Equal(count, cold.Calculations - start.Calculations);

            using (var canvas = new SKCanvas(reference))
                foreach (var layer in document.Layers)
                {
                    var effect = LayerEffectsRenderer.Render(layer.Pixels!, null, style.Visible())!.Value;
                    using var image = effect.Image;
                    canvas.DrawImage(Pixels.ImageOf(image), layer.Matrix.TransX - effect.Inset, layer.Matrix.TransY - effect.Inset);
                }
            AssertExact(reference, actual);

            var times = new List<double>();
            for (var pass = 0; pass < 5; pass++)
            {
                var before = LayerEffectsRenderer.CacheStatistics();
                started = Stopwatch.GetTimestamp();
                DocumentRenderer.Render(document, actual, actual.Info.Rect, RenderView.Identity, effectsOnly);
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                var after = LayerEffectsRenderer.CacheStatistics();
                Assert.Equal(Math.Max(0, count - 128), after.Calculations - before.Calculations);
                Assert.Equal(Math.Min(count, 128), after.Entries);
                Assert.InRange(after.Bytes, 1, size == 2048 ? 48L * 1024 * 1024 : 384L * 1024 * 1024);
                AssertExact(reference, actual);
            }
            // Check the integrated path too. Once the final stack is resident,
            // even layers outside the effects LRU must require no recalculation.
            session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
            AssertExact(reference, actual);
            var warm = LayerEffectsRenderer.CacheStatistics();
            actual.Erase(SKColors.Magenta);
            session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
            AssertExact(reference, actual);
            Assert.Equal(warm.Calculations, LayerEffectsRenderer.CacheStatistics().Calculations);
            if (size == 2048)
                Assert.InRange(cold.Pixels - start.Pixels, 1, (long)count * 640 * 640);
            output.WriteLine($"{count} × {size}, cold {coldTime.TotalMilliseconds:F2} ms, warm median {times.Order().ElementAt(2):F2} ms, " +
                $"cached {cold.Bytes:N0} bytes, cold raster pixels {cold.Pixels - start.Pixels:N0}.");

            if (count > 128)
            {
                // Once the old layers leave the viewport, their slots are
                // available to the layers that previously missed on every pass.
                foreach (var layer in document.Layers.Take(128)) layer.Visible = false;
                session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
                session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
                var afterSwitch = LayerEffectsRenderer.CacheStatistics();
                session.RenderViewportFrame(actual, actual.Info.Rect, RenderView.Identity);
                Assert.Equal(afterSwitch.Calculations, LayerEffectsRenderer.CacheStatistics().Calculations);
            }
        }
        finally
        {
            LayerEffectsRenderer.ClearCache();
            foreach (var layer in document.Layers) layer.Pixels!.Dispose();
        }
    }

    [Theory]
    [InlineData(false, 1f)]
    [InlineData(false, .37f)]
    [InlineData(true, 1f)]
    [InlineData(true, .37f)]
    public void Viewport_windows_match_full_styles_with_masks_shadow_radius_and_odd_mip_grid(bool highPrecision, float zoom)
    {
        LayerEffectsRenderer.ClearCache();
        var depth = highPrecision ? ColorDepth.Sixteen : ColorDepth.Eight;
        var profile = Composa.ColorManagement.RgbProfile.DisplayP3;
        var width = highPrecision ? 1479 : 2071;
        const int height = 2057;
        using var pixels = Pixels.NewWorkingColor(width, height, depth, profile);
        using var mask = Pixels.NewMask(width, height);
        new Random(708).NextBytes(mask.GetPixelSpan());
        using (var canvas = new SKCanvas(pixels))
        using (var paint = new SKPaint { Color = new SKColor(10, 184, 167, 173), IsAntialias = true })
        {
            canvas.DrawRoundRect(new SKRect(20, 40, width - 15, height - 24), 220, 200, paint);
            paint.Color = new SKColor(239, 96, 21, 160);
            canvas.DrawCircle(800, 720, 342, paint);
        }
        var layer = Layer.Raster("Styled", pixels, 13, 21);
        layer.Mask = mask;
        layer.FillOpacity = .63;
        layer.Opacity = .83;
        layer.Effects = new LayerEffects { Shadow = new() { Distance = 62, Blur = 47, Angle = 37 },
            Stroke = new() { Size = 7 }, InnerGlow = new() { Size = 35 }, OuterGlow = new() { Size = 41 },
            InnerShadow = new() { Distance = 31, Blur = 23, Angle = 157 }, ColorOverlay = new() { Opacity = .41 } };
        var document = new Document(width, height) { Depth = depth, Profile = profile };
        document.Layers.Add(layer);
        using var reference = Pixels.NewWorkingColor(153, 163, depth, profile);
        using var actual = Pixels.NewLike(reference);
        var effect = LayerEffectsRenderer.Render(pixels, mask, layer.Effects.Visible(), layer.FillOpacity)!.Value;
        using var full = effect.Image;
        var options = new RenderOptions { PreparedEffects = new Dictionary<Guid, (SKBitmap Image, int Inset)> { [layer.Id] = effect } };
        try
        {
            var start = LayerEffectsRenderer.CacheStatistics();
            for (var pan = 0; pan < 2; pan++)
            {
                var origin = zoom == 1 ? new SKPoint(470 + pan, 500) : new SKPoint(470.25f + pan, 500.75f);
                var view = new RenderView(zoom, origin);
                DocumentRenderer.Render(document, reference, reference.Info.Rect, view, options);
                DocumentRenderer.Render(document, actual, actual.Info.Rect, view);
                AssertExact(reference, actual);
            }
            var cached = LayerEffectsRenderer.CacheStatistics();
            Assert.Equal(1, cached.Calculations - start.Calculations);
            Assert.InRange(cached.Pixels - start.Pixels, 1, (long)full.Width * full.Height / 2);
            Assert.Null(LayerEffectsRenderer.Cached(pixels, mask, layer.Effects, layer.FillOpacity, existingOnly: true));

            var damage = new SKRectI(41, 45, 86, 99);
            using var repaired = Pixels.NewLike(actual);
            var lastOrigin = zoom == 1 ? new SKPoint(471, 500) : new SKPoint(471.25f, 500.75f);
            DocumentRenderer.RenderViewport(document, repaired, damage, new RenderView(zoom, lastOrigin),
                options: null, viewport: repaired.Info.Rect, exactDamage: true);
            using (var expected = Pixels.Subset(reference, damage))
            using (var actualPatch = Pixels.Subset(repaired, damage))
            using (var expectedCopy = Pixels.Clone(expected))
            using (var actualCopy = Pixels.Clone(actualPatch))
                AssertExact(expectedCopy, actualCopy);
            Assert.Equal(0, repaired.GetPixel(0, 0).Alpha);
            Assert.Equal(cached.Calculations, LayerEffectsRenderer.CacheStatistics().Calculations);

            var edgeView = new RenderView(zoom, new SKPoint(width - 202, height - 220));
            DocumentRenderer.Render(document, reference, reference.Info.Rect, edgeView, options);
            DocumentRenderer.Render(document, actual, actual.Info.Rect, edgeView);
            AssertExact(reference, actual);
            Assert.Equal(2, LayerEffectsRenderer.CacheStatistics().Calculations - start.Calculations);
        }
        finally { LayerEffectsRenderer.ClearCache(); }
    }

    [Fact]
    public async Task A_pending_build_cannot_repopulate_the_cache_after_invalidation()
    {
        LayerEffectsRenderer.ClearCache();
        using var source = Pixels.NewColor(640, 640);
        source.Erase(SKColors.Coral);
        var style = new LayerEffects { Stroke = new() { Size = 7 } };
        var start = LayerEffectsRenderer.CacheStatistics().Calculations;
        Task<(SKBitmap Image, int Inset)?> pending;
        bool started;
        lock (source)
        {
            pending = Task.Run(() => LayerEffectsRenderer.Cached(source, null, style));
            // The effect request is registered, but cannot borrow the source
            // image until the calling test releases the pixel lock.
            started = SpinWait.SpinUntil(() => LayerEffectsRenderer.CacheStatistics().Calculations > start, TimeSpan.FromSeconds(5));
            Pixels.Invalidate(source);
        }
        try
        {
            var result = (await pending)!.Value;
            using var image = result.Image;
            Assert.True(started);
            Assert.Equal(SKColors.Coral, image.GetPixel(result.Inset + 20, result.Inset + 20));
            Assert.Null(LayerEffectsRenderer.Cached(source, null, style, 1, existingOnly: true));
            Assert.NotSame(image, LayerEffectsRenderer.Cached(source, null, style)!.Value.Image);
        }
        finally { LayerEffectsRenderer.ClearCache(); }
    }

    [Fact]
    public async Task Concurrent_regions_share_a_build_and_source_or_mask_invalidation_evicts_it()
    {
        LayerEffectsRenderer.ClearCache();
        using var pixels = Pixels.NewColor(2048, 2048);
        using var mask = Pixels.NewMask(pixels.Width, pixels.Height);
        mask.Erase(SKColors.Black);
        pixels.Erase(SKColors.SteelBlue);
        var document = new Document(640, 640);
        var layer = Layer.Raster("Styled", pixels);
        layer.Mask = mask;
        var style = new LayerEffects { ColorOverlay = new() { Color = 0xffaa0033, Opacity = .25 } };
        layer.Effects = style;
        document.Layers.Add(layer);
        using var frame = new LayerEffectsRenderer.Frame(SKRect.Create(-4, -4, 648, 648));
        var start = LayerEffectsRenderer.CacheStatistics();
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
                () => LayerEffectsRenderer.CachedRegion(layer, pixels, mask, style, frame, RenderView.Identity)!)));
            Assert.All(results, result => Assert.Same(results[0].Image, result.Image));
            Assert.Equal(1, LayerEffectsRenderer.CacheStatistics().Calculations - start.Calculations);
            var retained = results[0].Image;
            var original = retained.GetPixel(20, 20);

            mask.Erase(SKColors.Transparent);
            Pixels.Invalidate(mask);
            Assert.Equal(0, LayerEffectsRenderer.CacheStatistics().Entries);
            using var actual = Pixels.NewColor(640, 640);
            DocumentRenderer.Render(document, actual, actual.Info.Rect);
            Assert.Equal(0, actual.GetPixel(20, 20).Alpha);
            Assert.Equal(original, retained.GetPixel(20, 20));

            Pixels.Invalidate(pixels);
            Assert.Equal(0, LayerEffectsRenderer.CacheStatistics().Entries);
            DocumentRenderer.Render(document, actual, actual.Info.Rect);
            Assert.Equal(1, LayerEffectsRenderer.CacheStatistics().Entries);
            LayerEffectsRenderer.Forget(new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance) { pixels });
            Assert.Equal(0, LayerEffectsRenderer.CacheStatistics().Bytes);
        }
        finally { LayerEffectsRenderer.ClearCache(); }
    }

    [Fact]
    public void Many_small_styled_layers_reuse_their_effect_images_on_the_next_frame()
    {
        var effects = new LayerEffects { Shadow = new() { Blur = 4 }, Stroke = new() { Size = 2 } };
        var sources = Enumerable.Range(0, 24).Select(_ => Pixels.NewColor(64, 48)).ToArray();
        try
        {
            var firstFrame = sources.Select(source => LayerEffectsRenderer.Cached(source, null, effects)!.Value.Image).ToArray();
            for (var i = 0; i < sources.Length; i++)
                Assert.Same(firstFrame[i], LayerEffectsRenderer.Cached(sources[i], null, effects, 1, existingOnly: true)?.Image);
        }
        finally
        {
            foreach (var source in sources) source.Dispose();
        }
    }

    [Fact]
    public void Opaque_brush_patch_matches_rendering_outside_effects_in_a_wide_gamut_layer()
    {
        var profile = Composa.ColorManagement.RgbProfile.DisplayP3;
        using var input = Pixels.NewWorkingColor(720, 620, ColorDepth.Eight, profile);
        Pixels.FillWorking(input, SKColors.OrangeRed);
        var effects = new LayerEffects { Shadow = new() { Angle = 78, Blur = 45, Distance = 19 },
            OuterGlow = new() { Size = 14 }, Stroke = new() { Size = 5 } };
        var reference = LayerEffectsRenderer.Render(input, null, effects)!.Value;
        using var rendered = reference.Image;
        var area = new SKRectI(100, 90, 640, 520);
        var expectedArea = area;
        expectedArea.Offset(reference.Inset, reference.Inset);
        using var subset = Pixels.Subset(rendered, expectedArea);
        using var expected = Pixels.Clone(subset);
        using var actual = LayerEffectsRenderer.RenderBrushArea(input, null, effects, 1, area);
        AssertExact(expected, actual);
    }

    [Fact]
    public void Local_inner_styles_and_gradient_match_the_same_pixels_in_a_full_layer()
    {
        using var input = Pixels.NewColor(480, 380);
        using (var canvas = new SKCanvas(input))
        using (var paint = new SKPaint { Color = SKColors.Teal })
            canvas.DrawOval(new SKRect(60, 30, 410, 340), paint);
        var effects = new LayerEffects { InnerShadow = new() { Angle = 30, Blur = 16, Distance = 8 },
            InnerGlow = new() { Size = 11 }, GradientOverlay = new() { Angle = 42 } };
        var layer = Layer.Raster("Styled", input);
        layer.Effects = effects;
        Assert.NotNull(LayerEffectsRenderer.PatchEffects(layer));
        var reference = LayerEffectsRenderer.Render(input, null, effects)!.Value;
        using var full = reference.Image;
        var dirty = new SKRectI(73, 113, 163, 183);
        var padded = dirty;
        var halo = LayerEffectsRenderer.PatchHalo(effects);
        padded.Inflate(halo, halo);
        using var patch = LayerEffectsRenderer.RenderBrushArea(input, null, effects, 1, padded);
        for (var y = dirty.Top; y < dirty.Bottom; y++)
        for (var x = dirty.Left; x < dirty.Right; x++)
            Assert.Equal(full.GetPixel(x + reference.Inset, y + reference.Inset), patch.GetPixel(x - padded.Left, y - padded.Top));
    }

    [Theory]
    [InlineData(90, 19, 45)]
    [InlineData(37, 37, 67)]
    [InlineData(283, 76, 88)]
    public void Banded_brush_effects_match_the_unsplit_renderer(int angle, int distance, int blur)
    {
        using var input = Pixels.NewColor(614, 552);
        input.Erase(new SKColor(81, 191, 111, 187));
        using var mask = Pixels.NewMask(614, 552);
        new Random(72).NextBytes(mask.GetPixelSpan());
        var effects = new LayerEffects { Shadow = new() { Angle = angle, Distance = distance, Blur = blur },
            OuterGlow = new() { Size = 14 }, Stroke = new() { Size = 5 } };
        var reference = LayerEffectsRenderer.Render(input, mask, effects)!.Value;
        using var expected = reference.Image;
        using var actual = LayerEffectsRenderer.RenderBrushArea(input, mask, effects, 1,
            new SKRectI(-reference.Inset, -reference.Inset, input.Width + reference.Inset, input.Height + reference.Inset));
        AssertExact(expected, actual);
    }

    [Theory]
    [InlineData(false, false, 1f, 76, false)]
    [InlineData(true, false, 1f, 76, false)]
    [InlineData(false, true, 1f, 76, false)]
    [InlineData(true, true, 1f, 76, false)]
    [InlineData(false, false, .5f, 76, false)]
    [InlineData(false, false, .71f, 76, false)]
    [InlineData(true, false, .33f, 76, false)]
    [InlineData(false, false, .19f, 76, false)]
    [InlineData(true, true, .19f, 76, false)]
    [InlineData(false, false, .19f, 500, false)]
    [InlineData(false, false, 1f, 500, true)]
    [InlineData(false, false, .19f, 500, true)]
    public void View_shows_the_current_mask_or_paint_with_exact_effect_pixels(bool editMask, bool cancel, float zoom, int brushSize,
        bool colorOverlay)
    {
        var session = EditorSession.NewCanvas(2000, 1300, SKColors.White);
        var pixels = Pixels.NewLayerColor(1989, 1297, ColorDepth.Eight, Composa.ColorManagement.RgbProfile.Srgb);
        using (var canvas = new SKCanvas(pixels))
        using (var brush = new SKPaint { Color = new SKColor(33, 114, 175, 172), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(190, 170, 1850, 1100), 180, 180, brush);
        var mask = Pixels.NewLayerMask(pixels.Width, pixels.Height, 255);
        using (var canvas = new SKCanvas(mask))
        using (var brush = new SKPaint { BlendMode = SKBlendMode.Clear, IsAntialias = true })
            canvas.DrawCircle(1100, 690, 160, brush);

        var layer = Layer.Raster("Paint", pixels, 8, 3);
        layer.Mask = mask;
        layer.Effects = new LayerEffects
        {
            Shadow = new() { Distance = 37, Blur = 67, Angle = 37 },
            OuterGlow = new() { Size = 24 },
            Stroke = new() { Size = 3 },
            ColorOverlay = colorOverlay ? new() { Color = 0xffee4f2f, Opacity = .46 } : null
        };
        session.Document.Layers.Add(layer);
        session.SelectLayer(layer.Id);
        session.EditingMask = editMask;
        session.ViewZoom = zoom;
        session.Brush = new BrushSettings { Size = brushSize, Hardness = .6, Opacity = .73 };
        session.Foreground = editMask ? SKColors.Black : SKColors.OrangeRed;
        var view = new RenderView(zoom, zoom == 1 ? new SKPoint(970, 495) : new SKPoint(913.25f, 481.75f));
        var area = SKRectI.Create((int)(280 * zoom), (int)(250 * zoom));
        using var original = Pixels.NewColor(area.Width, area.Height);
        session.RenderView(original, area, view);

        Assert.True(session.BeginStroke(new SKPoint(1060, 525), out var problem, mode: BrushMode.Paint), problem);
        using var firstDab = Pixels.NewColor(area.Width, area.Height);
        session.RenderView(firstDab, area, view);
        session.ContinueStroke(new SKPoint(1120, 560));
        using var live = Pixels.NewColor(area.Width, area.Height);
        session.RenderView(live, area, view);
        Assert.False(original.GetPixelSpan().SequenceEqual(live.GetPixelSpan()));
        Assert.False(firstDab.GetPixelSpan().SequenceEqual(live.GetPixelSpan()));
        if (cancel) session.CancelStroke();
        else session.EndStroke();
        if (zoom < 1 && !cancel) Assert.NotNull(LayerEffectsRenderer.CaptureStrokeBase(layer));

        using var committed = Pixels.NewColor(area.Width, area.Height);
        session.RenderView(committed, area, view);
        using var final = Pixels.NewColor(area.Width, area.Height);
        DocumentRenderer.Render(session.Document, final, area, view);
        AssertExact(final, committed);
        Assert.True(final.GetPixelSpan().SequenceEqual((cancel ? original : live).GetPixelSpan()),
            $"Preview at {zoom:P0} differs from full rendering for {(editMask ? "mask" : "color")} painting.");
        if (zoom < 1 && !cancel)
        {
            var cached = LayerEffectsRenderer.Cached(layer.Pixels!, layer.RenderMask(), layer.Effects)!.Value;
            var rebuilt = LayerEffectsRenderer.Render(layer.Pixels!, layer.RenderMask(), layer.Effects!.Visible())!.Value;
            using var reference = rebuilt.Image;
            Assert.Equal(rebuilt.Inset, cached.Inset);
            AssertExact(reference, cached.Image);
        }
    }

    private static void AssertExact(SKBitmap expected, SKBitmap actual)
    {
        var left = expected.GetPixelSpan();
        var right = actual.GetPixelSpan();
        if (left.SequenceEqual(right)) return;
        var different = 0;
        var max = 0;
        var first = -1;
        for (var i = 0; i < left.Length; i++)
        {
            var delta = Math.Abs(left[i] - right[i]);
            if (delta == 0) continue;
            if (first < 0) first = i;
            different++;
            max = Math.Max(max, delta);
        }
        Assert.Fail($"{different} different bytes, max {max}, first ({(first % expected.RowBytes) / expected.BytesPerPixel}, {first / expected.RowBytes}).");
    }

    [Fact]
    public void Closing_a_project_evicts_its_effects_and_preserves_open_tab_cache_entries()
    {
        using var closedPixels = Pixels.NewColor(160, 120);
        using var sharedPixels = Pixels.NewColor(160, 120);
        closedPixels.Erase(SKColors.CornflowerBlue);
        var effects = new LayerEffects { Shadow = new() };
        var closing = new Document(160, 120);
        closing.Layers.Add(Layer.Raster("Private", closedPixels));
        closing.Layers.Add(Layer.Raster("Shared", sharedPixels));
        var other = new Document(160, 120);
        other.Layers.Add(Layer.Raster("Shared", sharedPixels));
        var retained = LayerEffectsRenderer.Cached(closedPixels, null, effects)!.Value;
        var shared = LayerEffectsRenderer.Cached(sharedPixels, null, effects)!.Value.Image;
        var closingSession = new EditorSession(closing);
        closingSession.Apply("Rename layer", () => closing.Layers[0].Name = "Renamed");
        var reader = closing.Clone();
        Assert.True(closingSession.CanUndo);
        closingSession.ReleaseClosedResources([new EditorSession(other)]);
        Assert.False(closingSession.CanUndo);
        Assert.Empty(closingSession.Document.Layers);
        Assert.Equal(2, closing.Layers.Count);
        Assert.Equal(SKColors.CornflowerBlue, reader.Layers[0].Pixels!.GetPixel(80, 60));
        Assert.Equal(SKColors.CornflowerBlue, retained.Image.GetPixel(retained.Inset + 80, retained.Inset + 60));
        Assert.NotSame(retained.Image, LayerEffectsRenderer.Cached(closedPixels, null, effects)!.Value.Image);
        Assert.Same(shared, LayerEffectsRenderer.Cached(sharedPixels, null, effects)!.Value.Image);
    }

    [Fact]
    public async Task Clearing_the_effect_cache_does_not_invalidate_an_image_already_returned_to_a_render()
    {
        using var source = Pixels.NewColor(1300, 900);
        source.Erase(SKColors.SteelBlue);
        var effects = new LayerEffects { Shadow = new() { Blur = 42 } };
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => LayerEffectsRenderer.Cached(source, null, effects)!.Value)));
        Assert.All(results, result => Assert.Same(results[0].Image, result.Image));
        LayerEffectsRenderer.ClearCache();
        var sample = results[0].Image.GetPixel(results[0].Inset + 10, results[0].Inset + 10);
        Assert.Equal(SKColors.SteelBlue, sample);
        Assert.NotSame(results[0].Image, LayerEffectsRenderer.Cached(source, null, effects)!.Value.Image);
    }
}
