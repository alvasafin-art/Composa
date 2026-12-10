using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class CanvasFrameSnapshotTests
{
    [Theory]
    [InlineData(ColorDepth.Eight, false)]
    [InlineData(ColorDepth.Sixteen, false)]
    [InlineData(ColorDepth.Eight, true)]
    [InlineData(ColorDepth.Sixteen, true)]
    public async Task Snapshot_keeps_exact_masked_clipped_transformed_effect_pixels_while_original_edits_and_closes(ColorDepth depth, bool p3)
    {
        GpuAcceleration.Configure(filters: false, editor: false);
        var profile = p3 ? RgbProfile.DisplayP3 : RgbProfile.Srgb;
        using var source = Pixels.NewWorkingColor(410, 270, depth, profile);
        var buffer = new PixelBuffer(source);
        for (var y = 0; y < source.Height; y++)
        for (var x = 0; x < source.Width; x++) buffer.Write(x, y, new(.1f + x / 600f, .1f + y / 500f, .3f, .64f));
        using var mask = Pixels.NewMask(source.Width, source.Height, 171);
        var doc = new Document(520, 360) { Depth = depth, Profile = profile };
        var layer = Layer.Raster("Material", source, 25, 31); layer.Mask = mask;
        layer.Transform = layer.Transform with { Rotation = 8 };
        layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 7, Distance = 5 } };
        doc.Layers.Add(layer);
        var clip = Layer.Raster("Clipped", source, 42, 27); clip.Clipped = true; clip.Blend = BlendMode.Multiply; clip.Opacity = .53;
        doc.Layers.Add(clip); doc.SetActive(layer.Id);
        var s = new EditorSession(doc);
        var snapshot = Assert.IsType<EditorSession>(s.CaptureCanvasFrame());
        Assert.Same(source, snapshot.Document.Layers[0].Pixels);
        var views = new[] { RenderView.Identity, new RenderView(.37f, new(13, 17)) { OutputOffset = new(-4.81f, -6.29f) } };
        byte[] Render(EditorSession captured, RenderView view)
        {
            using var output = Pixels.NewWorkingColor(330, 210, ColorDepth.Eight, RgbProfile.DisplayP3);
            captured.RenderViewportFrame(output, output.Info.Rect, view);
            return output.Bytes;
        }
        var expected = views.Select(v => Render(snapshot, v)).ToArray();
        s.Apply("Opacity", () => layer.Opacity = .15); s.InvalidateAll(); s.Undo(); s.Redo();
        s.ReleaseClosedResources([]);
        Assert.Empty(s.Document.Layers);
        await Task.Run(() => Parallel.For(0, 12, i => Assert.Equal(expected[i % views.Length], Render(snapshot, views[i % views.Length]))));
        Assert.Equal(.15, layer.Opacity); Assert.Equal(1, snapshot.Document.Layers[0].Opacity);
    }

    [Fact]
    public void Live_transactions_are_not_borrowed_and_cancelled_render_never_claims_a_complete_frame()
    {
        var s = EditorSession.NewCanvas(120, 90, SKColors.Coral);
        Assert.NotNull(s.CaptureCanvasFrame());
        s.Begin("Mutable"); Assert.Null(s.CaptureCanvasFrame()); s.Cancel();
        Assert.True(s.BeginStroke(new SKPoint(30, 30), out _)); Assert.Null(s.CaptureCanvasFrame()); s.EndStroke();
        var snapshot = Assert.IsType<EditorSession>(s.CaptureCanvasFrame());
        using var target = Pixels.NewColor(120, 90);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => snapshot.RenderViewportFrame(target, target.Info.Rect, RenderView.Identity, cancellation: cancellation.Token));
    }
    [Fact]
    public void A_deleted_solo_target_is_normalized_before_the_snapshot_version_is_compared()
    {
        var s = EditorSession.NewCanvas(32, 24, SKColors.Coral);
        s.SoloLayerId = Guid.NewGuid();
        var snapshot = Assert.IsType<EditorSession>(s.CaptureCanvasFrame());
        Assert.Null(s.SoloLayerId); Assert.True(s.MatchesCanvasPresentation(snapshot));
        s.Document.Width++;
        Assert.False(s.MatchesCanvasPresentation(snapshot));
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Transform_snapshots_keep_source_and_mask_immutable_through_move_commit_cancel_and_undo(ColorDepth depth)
    {
        var s = EditorSession.NewCanvas(420, 310, SKColors.Transparent);
        s.Document.Depth = depth;
        using var pixels = Pixels.NewColor(201, 173, depth); pixels.Erase(new SKColor(51, 129, 191, 177));
        using var mask = Pixels.NewMask(201, 173, 149);
        var layer = s.ActiveLayer!; layer.Pixels = pixels; layer.Transform = LayerTransform.Identity(201, 173); layer.Mask = mask;
        layer.Effects = new() { Shadow = new() { Distance = 13, Blur = 7 } };
        var edit = s.BeginTransform(); Assert.NotNull(edit); edit.MoveBy(29, 17);
        var snapshot = Assert.IsType<EditorSession>(s.CaptureCanvasFrame());
        Assert.Same(pixels, snapshot.ActiveLayer!.Pixels); Assert.Same(mask, snapshot.ActiveLayer.Mask);
        byte[] Frame(EditorSession session)
        {
            using var target = Pixels.NewColor(273, 199);
            session.RenderViewportFrame(target, target.Info.Rect, new(.65f, new(7.3f, 9.1f)));
            return target.Bytes;
        }
        var expected = Frame(snapshot); var originalPixels = pixels.Bytes; var originalMask = mask.Bytes;
        edit.MoveBy(91, 43); s.CommitTransform(); s.Undo(); s.Redo();
        edit = s.BeginTransform(); Assert.NotNull(edit); edit.MoveBy(17, -9); s.CancelTransform();
        await Task.Run(() => Parallel.For(0, 8, _ => Assert.Equal(expected, Frame(snapshot))));
        Assert.Equal(originalPixels, pixels.Bytes); Assert.Equal(originalMask, mask.Bytes);
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Cached_small_frames_reject_cold_sources_and_pin_exact_effects_through_eviction(ColorDepth depth)
    {
        GpuAcceleration.Configure(filters: false, editor: false);
        var doc = new Document(310, 230) { Depth = depth, Profile = RgbProfile.DisplayP3 };
        using var pixels = Pixels.NewWorkingColor(201, 173, depth, doc.Profile); pixels.Erase(new SKColor(51, 129, 191, 177));
        using var mask = Pixels.NewMask(201, 173, 149);
        var layer = Layer.Raster("Styled", pixels, 19, 13); layer.Mask = mask;
        layer.Effects = new() { Shadow = new() { Distance = 13, Blur = 7 } };
        var group = Layer.Group("Pass through"); group.Blend = BlendMode.PassThrough; group.Children.Add(layer); doc.Layers.Add(group); doc.SetActive(layer.Id);
        var s = new EditorSession(doc); s.BeginTransform()!.MoveBy(17, 11);
        Assert.Null(s.CaptureSmallCanvasFrame());
        using var expected = Pixels.NewColor(310, 230);
        s.RenderViewportFrame(expected, expected.Info.Rect, RenderView.Identity);
        var prepared = Assert.IsType<DocumentRenderer.CachedCanvasFrame>(s.CaptureSmallCanvasFrame());
        s.Transform!.MoveBy(40, 30); s.CancelTransform(); LayerEffectsRenderer.ClearCache();
        using var actual = Pixels.NewLike(expected); actual.Erase(SKColors.Purple); var untouched = actual.Bytes;
        var area = new SKRectI(42, 29, 138, 113);
        prepared.Render(actual, area, RenderView.Identity, expected.Info.Rect);
        for (var y = 0; y < actual.Height; y++)
        for (var x = 0; x < actual.Width; x++)
        {
            var at = y * actual.RowBytes + x * 4;
            var reference = area.Contains(x, y) ? expected.GetPixelSpan().Slice(at, 4) : untouched.AsSpan(at, 4);
            Assert.True(actual.GetPixelSpan().Slice(at, 4).SequenceEqual(reference), $"{x},{y}");
        }
    }

    [Fact]
    public void Cached_small_capture_never_waits_for_a_pyramid_builder_or_builds_missing_levels()
    {
        using var pixels = Pixels.NewColor(701, 503); pixels.Erase(SKColors.Coral);
        var doc = new Document(150, 110); var layer = Layer.Raster("Reduced", pixels); layer.Transform = layer.Transform with { Width = 70.1, Height = 50.3 };
        doc.Layers.Add(layer); doc.SetActive(layer.Id); var s = new EditorSession(doc); s.BeginTransform();
        Assert.Null(s.CaptureSmallCanvasFrame());
        using var held = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var builder = Task.Run(() => { lock (pixels) { held.Set(); release.Wait(); } }); held.Wait();
        try { Assert.Null(s.CaptureSmallCanvasFrame()); }
        finally { release.Set(); builder.GetAwaiter().GetResult(); }
        using var output = Pixels.NewColor(150, 110); s.RenderViewportFrame(output, output.Info.Rect, RenderView.Identity);
        Assert.Null(s.CaptureSmallCanvasFrame()); s.CancelTransform();
    }
}
