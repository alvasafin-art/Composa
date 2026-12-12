using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

// CaptureStrokeBase observes the process-wide cache that frame snapshot tests explicitly clear.
[Collection("Viewport pyramid diagnostics")]
public sealed class LayerEffectsPerformanceTests
{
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
        Assert.Fail($"{different} different channels, max {max}, first ({(first % expected.RowBytes) / 4}, {first / expected.RowBytes}).");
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
