using System.Security.Cryptography;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[Collection("Viewport pyramid diagnostics")]
public class ProjectPreparationTests
{
    private static string Hash(SKBitmap b) => Convert.ToHexString(SHA256.HashData(b.GetPixelSpan()));

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Prepared_styles_reuse_exact_cache_keys_and_preserve_full_frame_and_sources(ColorDepth depth)
    {
        LayerEffectsRenderer.ClearCache();
        var doc = new Document(2600, 2400) { Depth = depth, Profile = depth == ColorDepth.Sixteen ? RgbProfile.DisplayP3 : RgbProfile.Srgb };
        using var pixels = Pixels.NewWorkingColor(2200, 2000, depth, doc.Profile);
        pixels.Erase(new SKColor(178, 49, 131, 187));
        using var mask = Pixels.NewMask(2200, 2000, 139);
        var layer = Layer.Raster("Styled", pixels, 60, 43); layer.Mask = mask;
        layer.Effects = new() { Shadow = new() { Blur = 17, Distance = 9 }, Stroke = new() { Size = 3 } };
        var group = Layer.Group("Group"); group.Children.Add(layer); doc.Layers.Add(group);
        var source = Hash(pixels); var coverage = Hash(mask);
        await Task.Run(() => LayerEffectsRenderer.PrepareForOpen(doc));
        var cached = LayerEffectsRenderer.Cached(pixels, layer.RenderMask(), layer.Effects, layer.FillOpacity, existingOnly: true);
        Assert.NotNull(cached);
        using var prepared = DocumentRenderer.Flatten(doc);
        Assert.Same(cached!.Value.Image, LayerEffectsRenderer.Cached(pixels, layer.RenderMask(), layer.Effects)!.Value.Image);
        LayerEffectsRenderer.ClearCache();
        using var cold = DocumentRenderer.Flatten(doc);
        Assert.True(prepared.GetPixelSpan().SequenceEqual(cold.GetPixelSpan()));
        Assert.Equal(source, Hash(pixels)); Assert.Equal(coverage, Hash(mask));
        LayerEffectsRenderer.ClearCache();
    }

    [Fact]
    public void Small_text_styles_remain_lazy_without_rebuilding_or_editing_the_text()
    {
        LayerEffectsRenderer.ClearCache();
        var session = EditorSession.NewCanvas(600, 420);
        var layer = session.AddText(new(30, 40), new() { Text = "Cold styles", Size = 48, Color = 0xffda3344 });
        layer.Effects = new() { Shadow = new() { Blur = 17 }, Stroke = new() { Size = 3 } };
        var pixels = layer.Pixels!; var hash = Hash(pixels); var revision = session.Revision;
        LayerEffectsRenderer.PrepareForOpen(session.Document);
        Assert.Same(pixels, layer.Pixels); Assert.Equal(hash, Hash(pixels)); Assert.Equal(revision, session.Revision);
        Assert.Null(LayerEffectsRenderer.Cached(pixels, layer.RenderMask(), layer.Effects, 1, existingOnly: true));
        LayerEffectsRenderer.ClearCache(); session.ReleaseClosedResources([]);
    }

    [Fact]
    public void Cancelled_preparation_does_not_publish_cache_entries_or_change_the_document()
    {
        using var pixels = Pixels.NewColor(251, 173);
        var layer = Layer.Raster("Styled", pixels); layer.Effects = new() { Shadow = new() { Blur = 11 } };
        var doc = new Document(400, 300); doc.Layers.Add(layer);
        LayerEffectsRenderer.ClearCache();
        var source = Hash(pixels);
        Assert.Throws<OperationCanceledException>(() => LayerEffectsRenderer.PrepareForOpen(doc, new(true)));
        Assert.Null(LayerEffectsRenderer.Cached(pixels, null, layer.Effects, 1, existingOnly: true));
        Assert.Equal(source, Hash(pixels));
    }

    [Fact]
    public void Preparing_another_project_does_not_evict_the_current_tabs_entries()
    {
        LayerEffectsRenderer.ClearCache();
        using var current = Pixels.NewColor(128, 128);
        var effects = Enumerable.Range(0, 128).Select(i => new LayerEffects
        {
            Shadow = new() { Blur = 1, Distance = 1, Color = 0xff000000u + (uint)i }
        }).ToArray();
        var first = LayerEffectsRenderer.Cached(current, null, effects[0]);
        foreach (var effect in effects.Skip(1)) LayerEffectsRenderer.Cached(current, null, effect);
        using var incoming = Pixels.NewColor(2200, 2000);
        var doc = new Document(2600, 2400);
        var layer = Layer.Raster("Incoming", incoming); layer.Effects = new() { Shadow = new() { Blur = 17 } };
        doc.Layers.Add(layer);
        LayerEffectsRenderer.PrepareForOpen(doc);
        Assert.Null(LayerEffectsRenderer.Cached(incoming, null, layer.Effects, 1, existingOnly: true));
        Assert.Same(first!.Value.Image, LayerEffectsRenderer.Cached(current, null, effects[0], 1, existingOnly: true)!.Value.Image);
        LayerEffectsRenderer.ClearCache();
    }

    [Fact]
    public void Hidden_styles_and_stacks_that_cannot_fit_the_cache_remain_lazy()
    {
        using var pixels = Pixels.NewColor(2200, 2000);
        var doc = new Document(400, 300);
        for (var i = 0; i < 129; i++)
        {
            var layer = Layer.Raster("Stack", pixels); layer.Effects = new() { Shadow = new() { Blur = 11, Distance = i } };
            doc.Layers.Add(layer);
        }
        LayerEffectsRenderer.ClearCache(); LayerEffectsRenderer.PrepareForOpen(doc);
        Assert.Null(LayerEffectsRenderer.Cached(pixels, null, doc.Layers[0].Effects, 1, existingOnly: true));
        doc.Layers.RemoveRange(1, doc.Layers.Count - 1);
        var group = Layer.Group("Hidden"); group.Visible = false; group.Children.Add(doc.Layers[0]);
        doc.Layers.Clear(); doc.Layers.Add(group);
        LayerEffectsRenderer.PrepareForOpen(doc);
        Assert.Null(LayerEffectsRenderer.Cached(pixels, null, group.Children[0].Effects, 1, existingOnly: true));
    }
}
