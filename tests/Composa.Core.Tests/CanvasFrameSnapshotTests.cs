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
}
