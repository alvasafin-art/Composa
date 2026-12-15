using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class FilterDraftTests
{
    [Fact]
    public async Task Background_frame_owns_its_filter_version_and_expires_with_the_edit()
    {
        var session = EditorSession.NewCanvas(224, 160, SKColors.SlateGray);
        using var initial = Render(session);
        var grade = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = .75 } };
        Assert.True(session.BeginFilter(grade.Kind));
        using var draft = session.CreateFilterDraft();
        var view = (SKRect)session.Document.Bounds;
        Assert.True(await draft.RenderAsync(grade, default, view, 1, () => true, default));
        using var expected = Render(session);
        using var capture = session.CaptureCanvasRenderFrame();
        Assert.NotNull(capture);
        Assert.True(capture.IsCurrent(session));
        Assert.True(await draft.RenderAsync(grade with { CameraRaw = new() { Exposure = -.75 } }, default, view, 1, () => true, default));
        using var newer = Render(session);
        Assert.NotEqual(expected.GetPixel(50, 50), newer.GetPixel(50, 50));
        session.CancelPreview();
        Assert.False(capture.IsCurrent(session));
        using var result = await Task.Run(() => { capture.Prepare(); return Render(capture.Snapshot); });
        Assert.Equal(expected.Bytes, result.Bytes);
        using var restored = Render(session);
        Assert.Equal(initial.Bytes, restored.Bytes);
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Camera_Raw_cache_keeps_the_spatial_stages_byte_identical_across_slider_changes(ColorDepth depth)
    {
        using var image = Pattern(157, 89, depth);
        var cache = new CameraRawPixels.DraftCache();
        var grade = new CameraRawSettings { Exposure = .3, Texture = 23, Clarity = 25, Glow = 13, GlowSpread = 10 };
        try
        {
            foreach (var value in new[]
            {
                grade, grade with { Clarity = -30 }, grade with { Glow = 62, GlowRange = 44 },
                grade with { Exposure = -.1 }, grade with { Texture = -24, GlowSpread = 88 },
                grade with { Detail = new() { SharpenAmount = 34, NoiseLuminance = 30 } }, grade
            })
            {
                using var exact = CameraRawPixels.Apply(image, value, .75, 412);
                using var draft = CameraRawPixels.Apply(image, value, .75, 412, default(CameraRawPreview), cache);
                Assert.Equal(exact.Bytes, draft.Bytes);
                Assert.Equal(depth, Pixels.DepthOf(draft));
                Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(draft));
            }
        }
        finally { cache.Reset(); }
    }

    [Theory]
    [InlineData(ColorDepth.Eight, .25, 25, 1)]
    [InlineData(ColorDepth.Eight, -.65, -70, 1)]
    [InlineData(ColorDepth.Eight, .3, 55, .22)]
    [InlineData(ColorDepth.Sixteen, .31, -58, 1)]
    [InlineData(ColorDepth.Sixteen, -.48, 82, 3)]
    public void Fused_clarity_matches_each_separate_stage_at_transparent_and_opaque_pixels(
        ColorDepth depth, double exposure, double clarity, double scale)
    {
        using var input = Pattern(411, 267, depth);
        using (var drawing = new SKCanvas(input))
        using (var clear = new SKPaint { BlendMode = SKBlendMode.Clear })
            drawing.DrawRect(9, 11, 72, 100, clear);
        Pixels.Invalidate(input);
        var grade = new CameraRawSettings { Exposure = exposure, Clarity = clarity };
        var cache = new CameraRawPixels.DraftCache();
        try
        {
            using var before = CameraRawPixels.Apply(input, grade, scale, 451, default(CameraRawPreview), cache);
            using var after = CameraRawPixels.Apply(input, grade, scale, 451);
            Assert.Equal(before.Bytes, after.Bytes);
            Assert.Equal(depth, Pixels.DepthOf(after));
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(after));
        }
        finally { cache.Reset(); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Opaque_tone_and_clarity_bands_match_the_full_luma_plane(double scale)
    {
        using var image = Pixels.NewWorkingColor(1513, 769, ColorDepth.Eight, RgbProfile.DisplayP3);
        var input = new PixelBuffer(image);
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
            input.Write(x, y, new((x % 137) / 137f, (y % 157) / 157f, ((x + y) % 83) / 83f, 1));
        Pixels.Invalidate(image);
        var settings = new CameraRawSettings { Exposure = .67, Contrast = -8, Clarity = 48 };
        var cache = new CameraRawPixels.DraftCache();
        try
        {
            using var reference = CameraRawPixels.Apply(image, settings, scale, 70, default(CameraRawPreview), cache);
            using var result = CameraRawPixels.Apply(image, settings, scale, 70);
            Assert.Equal(reference.Bytes, result.Bytes);
        }
        finally { cache.Reset(); }
    }

    [Theory]
    [InlineData(0.9, false)]
    [InlineData(4, true)]
    [InlineData(10, true)]
    [InlineData(15.2, false)]
    [InlineData(23, true)]
    [InlineData(31, false)]
    public void Gaussian_bands_match_one_native_draw_across_radii_and_alpha_edges(double radius, bool clamp)
    {
        const int width = 1011, height = 573;
        using var image = Pattern(width, height, ColorDepth.Eight);
        if (clamp)
        {
            var buffer = new PixelBuffer(image);
            for (int x = 0; x < width; x++)
            {
                buffer.Write(x, 0, new(.2f, .6f, .1f, 1));
                buffer.Write(x, height - 1, new(.1f, .3f, .5f, 1));
            }
        }
        Pixels.Invalidate(image);
        var (actual, padX, padY) = ImageFilters.Run(image, new() { Kind = FilterKind.GaussianBlur, Radius = radius, ClampEdges = clamp });
        using (actual)
        {
            int pad = clamp ? 0 : (int)Math.Ceiling((float)radius * 3);
            Assert.Equal(pad, padX);
            Assert.Equal(pad, padY);
            using var wanted = Pixels.NewLike(image, width + pad * 2, height + pad * 2);
            using var blur = clamp ? SKImageFilter.CreateBlur((float)radius, (float)radius, SKShaderTileMode.Clamp) :
                SKImageFilter.CreateBlur((float)radius, (float)radius);
            using (var surface = new SKCanvas(wanted))
            using (var paint = new SKPaint { ImageFilter = blur, BlendMode = SKBlendMode.Src })
                surface.DrawBitmap(image, pad, pad, paint);
            Assert.Equal(wanted.Bytes, actual.Bytes);
            Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(actual));
        }
    }

    [Fact]
    public void Oversized_local_filters_sample_a_bounded_viewport_crop_and_global_geometry_keeps_its_frame()
    {
        using var image = Pixels.NewColor(3840, 2160);
        var visible = SKRect.Create(2100, 700, 500, 300);
        var exposure = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = 1 } };
        var crop = FilterPreviewGrid.ForView(image, SKMatrix.Identity, visible, 2, FilterPreviewGrid.SamplingMargin(exposure));
        Assert.True(crop.Region.Contains(new SKRectI(2100, 700, 2600, 1000)));
        Assert.True(crop.Region.Width < image.Width);
        Assert.Equal(crop.Region.Width, crop.Width);
        var full = exposure with { CameraRaw = exposure.CameraRaw with { Geometry = new() { Rotate = 20 } } };
        var whole = FilterPreviewGrid.ForView(image, SKMatrix.Identity, visible, 2, FilterPreviewGrid.SamplingMargin(full));
        Assert.Equal(image.Info.Rect, whole.Region);
        Assert.True(whole.Width * whole.Height <= 384 * 1024);
        Assert.True(whole.Scale < .3);
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Selection_only_changes_the_view_until_exact_apply_and_undo(ColorDepth depth)
    {
        var document = new Document(150, 90) { Depth = depth, Profile = RgbProfile.DisplayP3 };
        using var image = Pattern(150, 90, depth);
        document.InsertAboveActive(Layer.Raster("Image", image));
        var session = new EditorSession(document);
        session.SelectRect(SKRect.Create(12, 7, 55, 55));
        using var initial = Render(session);
        using var original = session.Flatten();
        var reference = new EditorSession(document.Clone());
        var settings = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = 1, Clarity = 12 } };
        reference.ApplyFilter(settings);
        var history = session.History.CurrentId;
        Assert.True(session.BeginFilter(settings.Kind));
        using (var draft = session.CreateFilterDraft())
        {
            Assert.True(await draft.RenderAsync(settings, default, (SKRect)document.Bounds, 1, () => true, default));
            using var shown = Render(session);
            using var expected = Render(reference);
            Assert.Equal(expected.Bytes, shown.Bytes);
            Assert.NotEqual(initial.GetPixel(30, 26), shown.GetPixel(30, 26));
            Assert.Equal(initial.GetPixel(96, 40), shown.GetPixel(96, 40));
            Assert.Same(image, session.ActiveLayer!.Pixels);
            using var flattened = session.Flatten();
            Assert.Equal(original.Bytes, flattened.Bytes);
            Assert.Equal(history, session.History.CurrentId);
        }
        Assert.True(await session.PreviewFilterAsync(settings, () => true));
        session.CommitPreview();
        Assert.Equal(reference.ActiveLayer!.Pixels!.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        session.Undo();
        Assert.Same(image, session.ActiveLayer!.Pixels);
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Exact_refinement_matches_native_view_and_reuse_preserves_selection_and_history(ColorDepth depth)
    {
        var document = new Document(810, 510) { Depth = depth, Profile = RgbProfile.DisplayP3 };
        using var image = Pattern(810, 510, depth);
        document.InsertAboveActive(Layer.Raster("Image", image));
        var session = new EditorSession(document);
        session.SelectRect(SKRect.Create(72, 33, 390, 220));
        var reference = new EditorSession(document.Clone());
        var initial = session.History.CurrentId;
        var settings = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = .62, Clarity = 29 } };
        reference.ApplyFilter(settings);
        using var canonical = Render(reference);
        using var before = Render(session);
        Assert.True(session.BeginFilter(settings.Kind));
        using var draft = session.CreateFilterDraft();

        Assert.True(await draft.RenderAsync(settings, default, (SKRect)document.Bounds, .5, () => true, default));
        using var approximate = Render(session);
        Assert.NotEqual(canonical.Bytes, approximate.Bytes);
        Assert.True(await draft.RenderExactAsync(settings, default, () => true, default));
        using var refined = Render(session);
        Assert.Equal(canonical.Bytes, refined.Bytes);
        Assert.Same(image, session.ActiveLayer!.Pixels);
        Assert.Equal(initial, session.History.CurrentId);
        var captured = session.CaptureCanvasFrame();
        Assert.NotNull(captured);
        Assert.True(session.MatchesCanvasPresentation(captured!));

        draft.InvalidateExactFrame();
        Assert.False(session.MatchesCanvasPresentation(captured!));
        using var revoked = Render(session);
        Assert.Equal(before.Bytes, revoked.Bytes);
        int checks = 0;
        var stale = settings with { CameraRaw = settings.CameraRaw with { Exposure = -1 } };
        Assert.False(await draft.RenderExactAsync(stale, default, () => Interlocked.Increment(ref checks) == 1, default));
        using var afterStale = Render(session);
        Assert.Equal(before.Bytes, afterStale.Bytes);

        Assert.True(draft.TryApplyExact(settings));
        session.CommitPreview();
        Assert.Equal(reference.ActiveLayer!.Pixels!.Bytes, session.ActiveLayer!.Pixels!.Bytes);
        Assert.Equal(depth, Pixels.DepthOf(session.ActiveLayer.Pixels));
        Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(session.ActiveLayer.Pixels));
        session.Undo();
        Assert.Same(image, session.ActiveLayer!.Pixels);
    }

    [Fact]
    public async Task Direct_filter_raster_matches_composition_on_the_same_fractional_damage_grid()
    {
        var session = EditorSession.NewCanvas(2064, 1462, SKColors.CornflowerBlue);
        var source = session.ActiveLayer!.Pixels!;
        using (var drawing = new SKCanvas(source))
        using (var paint = new SKPaint { Color = SKColors.Goldenrod, IsAntialias = true })
        {
            for (int x = 5; x < source.Width; x += 19) drawing.DrawRect(x, 0, 7, source.Height, paint);
            paint.BlendMode = SKBlendMode.Clear;
            drawing.DrawCircle(741, 573, 247, paint);
        }
        Pixels.Invalidate(source);
        var settings = new FilterSettings { Kind = FilterKind.GaussianBlur, Radius = 8.7 };
        Assert.True(session.BeginFilter(settings.Kind));
        using var draft = session.CreateFilterDraft();
        Assert.True(await draft.RenderAsync(settings, default, SKRect.Create(0, 0, 2064, 1462), .65, () => true, default));
        var captured = session.CaptureCanvasFrame();
        Assert.NotNull(captured);
        using var expected = Pixels.NewColor(800, 565);
        using var actual = Pixels.NewColor(800, 565);
        expected.Erase(SKColors.Green); actual.Erase(SKColors.Green);
        var grid = SKRectI.Create(7, 4, 787, 557);
        var damage = SKRectI.Create(15, 22, 760, 489);
        var view = new RenderView(.371f, new(6, 14)) { OutputOffset = new(3.1f, 2.7f) };
        DocumentRenderer.RenderViewport(captured!.Document, expected, damage, view, null, grid, exactDamage: true);
        captured.RenderViewportRegion(actual, damage, view, grid);
        Assert.Equal(expected.Bytes, actual.Bytes);
        using var committed = DocumentRenderer.Flatten(session.Document);
        using var shown = DocumentRenderer.Flatten(captured.Document);
        Assert.False(committed.Bytes.AsSpan().SequenceEqual(shown.Bytes));
        session.CancelPreview();
    }

    [Fact]
    public async Task Alpha_plane_preview_uses_selection_and_clears_on_cancel()
    {
        var session = EditorSession.NewCanvas(140, 90, SKColors.Teal);
        session.AddAlphaChannel("Coverage");
        session.SelectRect(SKRect.Create(10, 10, 36, 55));
        session.Fill(SKColors.Gray);
        session.Deselect();
        var original = session.Document.AlphaChannels["Coverage"];
        var history = session.History.CurrentId;
        var blur = new FilterSettings { Kind = FilterKind.GaussianBlur, Radius = 5 };
        using var before = Render(session);
        Assert.True(session.BeginFilter(blur.Kind));
        using (var draft = session.CreateFilterDraft())
        {
            Assert.True(await draft.RenderAsync(blur, default, (SKRect)session.Document.Bounds, 1, () => true, default));
            using var filtered = Render(session);
            Assert.True(filtered.GetPixel(10, 30).Red < before.GetPixel(10, 30).Red);
            Assert.True(filtered.GetPixel(8, 30).Red > before.GetPixel(8, 30).Red);
            Assert.Same(original, session.Document.AlphaChannels["Coverage"]);
        }
        session.CancelPreview();
        using var restored = Render(session);
        Assert.Equal(before.Bytes, restored.Bytes);
        Assert.Same(original, session.Document.AlphaChannels["Coverage"]);
        Assert.Equal(history, session.History.CurrentId);
    }

    [Fact]
    public async Task Smart_filter_draft_preserves_prefix_suffix_and_placed_mask()
    {
        var session = EditorSession.NewCanvas(160, 100, SKColors.Transparent);
        var layer = session.ActiveLayer!;
        using var image = Pattern(160, 100, ColorDepth.Eight);
        layer.Pixels = image;
        var under = new FilterSettings { Kind = FilterKind.GaussianBlur, Radius = 3 };
        var grade = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Exposure = .3 } };
        var top = new FilterSettings { Kind = FilterKind.CameraRaw, CameraRaw = new() { Saturation = 43 } };
        session.AddSmartFilter(layer, under);
        session.AddSmartFilter(layer, grade);
        session.AddSmartFilter(layer, top);
        var originalStack = layer.SmartFilters;
        var id = originalStack[1].Id;
        using var mask = Pixels.NewMask(54, 38, 0);
        layer.SmartFilterMask = mask;
        layer.SmartFilterMaskDefault = 255;
        layer.SmartFilterMaskX = 17;
        layer.SmartFilterMaskY = 23;
        var reference = new EditorSession(session.Document.Clone());
        var original = layer.Pixels;
        session.Begin("Edit Filter");
        using var draft = session.CreateSmartFilterDraft(layer, originalStack, id);
        foreach (var exposure in new[] { 0.85, -.55 })
        {
            var value = grade with { CameraRaw = new() { Exposure = exposure } };
            reference.ChangeSmartFilter(reference.ActiveLayer!, id, value);
            Assert.True(await draft.RenderAsync(value, default, (SKRect)session.Document.Bounds, 1, () => true, default));
            using var shown = Render(session);
            using var expected = Render(reference);
            Assert.Equal(expected.Bytes, shown.Bytes);
            Assert.Same(original, layer.Pixels);
            Assert.Same(originalStack, layer.SmartFilters);
        }

        var final = grade with { CameraRaw = new() { Exposure = 1.3, Clarity = 18 } };
        reference.ChangeSmartFilter(reference.ActiveLayer!, id, final);
        Assert.True(await draft.RenderExactAsync(final, default, () => true, default));
        using var exactView = Render(session);
        using var exactReference = Render(reference);
        Assert.Equal(exactReference.Bytes, exactView.Bytes);
        Assert.Same(original, layer.Pixels);
        Assert.Same(mask, layer.SmartFilterMask);
        Assert.True(draft.TryApplyExact(final));
        session.Commit();
        Assert.Equal(reference.ActiveLayer!.Pixels!.Bytes, layer.Pixels!.Bytes);
        Assert.Same(mask, layer.SmartFilterMask);
        Assert.Equal(final, layer.SmartFilters.Single(filter => filter.Id == id).Settings);
    }

    private static SKBitmap Pattern(int width, int height, ColorDepth depth)
    {
        var image = Pixels.NewWorkingColor(width, height, depth, RgbProfile.DisplayP3);
        var buffer = new PixelBuffer(image);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var opacity = x is > 20 and < 26 ? .6f : 1;
            buffer.Write(x, y, new(opacity * ((x % 29) / 60f + .1f), opacity * (y % 37) / 70f, opacity * (x % 13) / 28f, opacity));
        }
        return image;
    }

    private static SKBitmap Render(EditorSession session)
    {
        var target = Pixels.NewColor(session.Document.Width, session.Document.Height);
        session.RenderView(target, target.Info.Rect, RenderView.Identity);
        return target;
    }
}
