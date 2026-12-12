using System.Reflection;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

[Collection("Warp raster native lifetime")]
public class WarpFrameSnapshotTests
{
    private static EditorSession Scene(ColorDepth depth)
    {
        var source = Pixels.NewWorkingColor(210, 170, depth, RgbProfile.DisplayP3);
        var pixels = new PixelBuffer(source);
        for (var y = 7; y < 161; y++)
        for (var x = 9; x < 201; x++) pixels.Write(x, y, new(x / 250f, y / 200f, .23f, .71f));
        var layer = Layer.Raster("Material", source, 13, 19);
        layer.Mask = Pixels.NewMask(190, 150, 183); layer.MaskLinked = false; layer.MaskFollowsWarp = false;
        layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 5, Distance = 7 } };
        var doc = new Document(280, 240) { Depth = depth, Profile = RgbProfile.DisplayP3 };
        doc.Layers.Add(layer); doc.SetActive(layer.Id);
        return new(doc);
    }

    private static byte[] Frame(EditorSession s, bool interactive)
    {
        using var target = Pixels.NewWorkingColor(139, 113, ColorDepth.Eight, RgbProfile.DisplayP3);
        s.RenderViewportFrame(target, target.Info.Rect, new(.43f, new(11.25f, 7.75f)), interactiveWarp: interactive);
        return target.Bytes;
    }

    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public async Task Live_warp_snapshots_keep_exact_preview_and_final_pixels_after_move_cancel_undo_and_close(ColorDepth depth)
    {
        GpuAcceleration.Configure(filters: false, editor: false);
        var s = Scene(depth); var original = s.ActiveLayer!.Pixels!; var originalBytes = original.Bytes;
        var edit = s.BeginWarp(4, 4);
        edit.MovePoint(7, edit.Layer.WarpNodePosition(edit.Mesh.Points[7]) + new SKPoint(-19, -27));
        edit.MovePoint(12, edit.Layer.WarpNodePosition(edit.Mesh.Points[12]) + new SKPoint(37, 21));
        var snapshot = Assert.IsType<EditorSession>(s.CaptureCanvasFrame());
        Assert.Same(edit.Layer.Pixels, snapshot.ActiveLayer!.Pixels);
        var expected = new[] { Frame(s, false), Frame(s, true) };
        Assert.Equal(expected[0], Frame(snapshot, false)); Assert.Equal(expected[1], Frame(snapshot, true));
        Assert.True(s.MatchesCanvasPresentation(snapshot));
        s.CommitWarp(); Assert.True(s.MatchesCanvasPresentation(snapshot));
        s.Undo(); Assert.False(s.MatchesCanvasPresentation(snapshot)); s.Redo();
        edit = s.BeginWarp(); edit.MovePoint(5, new(37, 29)); s.CancelWarp();
        Assert.False(s.MatchesCanvasPresentation(snapshot));
        s.ReleaseClosedResources([]);
        await Task.Run(() => Parallel.For(0, 12, i => Assert.Equal(expected[i % 2], Frame(snapshot, i % 2 != 0))));
        Assert.Equal(originalBytes, original.Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Movement_and_completion_never_wait_for_the_shared_raster_gate(bool cancel)
    {
        var s = Scene(ColorDepth.Eight); var edit = s.BeginWarp(4, 4);
        var cache = typeof(Layer).GetField("warpCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(edit.Layer)!;
        var gate = (Lock)cache.GetType().GetField("Gate")!.GetValue(cache)!;
        using var held = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var raster = Task.Run(() => { lock (gate) { held.Set(); release.Wait(); } });
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            await Task.Run(() =>
            {
                edit.MovePoint(12, edit.Layer.WarpNodePosition(edit.Mesh.Points[12]) + new SKPoint(31, 23));
                Assert.NotNull(s.CaptureCanvasFrame());
                if (cancel) s.CancelWarp(); else s.CommitWarp();
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); await raster; }
        Assert.Null(s.WarpEdit);
        using var target = Pixels.NewColor(280, 240);
        s.RenderViewportFrame(target, target.Info.Rect, RenderView.Identity);
        if (!cancel) { var expected = target.Bytes; s.Undo(); s.Redo(); s.RenderViewportFrame(target, target.Info.Rect, RenderView.Identity); Assert.Equal(expected, target.Bytes); }
    }

    [Fact]
    public void Geometry_generation_changes_after_in_place_invalidation_and_cancelled_render_is_not_cached()
    {
        using var pixels = Pixels.NewColor(110, 90); pixels.Erase(SKColors.Transparent); pixels.SetPixel(50, 40, SKColors.Coral);
        var layer = Layer.Raster("Source", pixels); layer.Warp = WarpMesh.Create(4, 4).WithPoint(12, new(.7, .6));
        var geometry = typeof(Layer).GetMethod("GeometryForWarp", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = geometry.Invoke(layer, [layer.Warp, false]);
        pixels.SetPixel(2, 3, SKColors.Yellow); Pixels.Invalidate(pixels);
        var after = geometry.Invoke(layer, [layer.Warp, false]); Assert.NotSame(before, after);
        Assert.Same(after, geometry.Invoke(layer, [layer.Warp, false]));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => layer.WarpAppearanceForView(.4f, true, null, cancellation.Token));
        var expected = layer.Clone().WarpAppearanceForView(.4f, true).Pixels!.Bytes;
        Assert.Equal(expected, layer.WarpAppearanceForView(.4f, true).Pixels!.Bytes);
    }

    [Fact]
    public async Task Deferred_release_preserves_coverage_until_the_raster_owner_exits_and_keeps_borrowed_pixels_valid()
    {
        using var source = Pixels.NewColor(180, 140); source.Erase(SKColors.Coral);
        using var mask = Pixels.NewMask(180, 140, 171);
        var layer = Layer.Raster("Linked coverage", source); layer.Mask = mask;
        layer.Warp = WarpMesh.Create(4, 4).WithPoint(12, new(.7, .6));
        var appearance = layer.WarpAppearanceForView(.4f, true); var expected = appearance.Pixels!.Bytes;
        var cache = typeof(Layer).GetField("warpCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(layer)!;
        var coverageField = cache.GetType().GetField("InteractiveCoverage")!;
        var coverage = Assert.IsAssignableFrom<object>(coverageField.GetValue(cache));
        var texture = (SKBitmap)coverage.GetType().GetProperty("Texture")!.GetValue(coverage)!;
        var gate = (Lock)cache.GetType().GetField("Gate")!.GetValue(cache)!;
        using var held = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var raster = Task.Run(() => { lock (gate) { held.Set(); release.Wait(); } });
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            await Task.Run(() => typeof(Layer).GetMethod("ReleaseWarpViewport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(layer, [false]))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(coverage, coverageField.GetValue(cache)); Assert.NotEqual(IntPtr.Zero, texture.Handle);
            Assert.Equal(expected, appearance.Pixels.Bytes);
        }
        finally { release.Set(); await raster; }
        Assert.Equal(expected, layer.WarpAppearanceForView(.4f, true).Pixels!.Bytes);
        Assert.Null(coverageField.GetValue(cache)); Assert.Equal(IntPtr.Zero, texture.Handle);
        Assert.Equal(expected, appearance.Pixels.Bytes);
    }
}
