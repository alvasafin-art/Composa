using System.Security.Cryptography;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class WarpViewportTests
{
    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Concurrent_folded_and_clipped_renders_keep_exact_pixels(ColorDepth depth)
    {
        using var source = Pixels.NewWorkingColor(384, 256, depth, RgbProfile.DisplayP3);
        var pixels = new PixelBuffer(source);
        for (var y = 0; y < source.Height; y++)
        for (var x = 0; x < source.Width; x++) pixels.Write(x, y, new(.1f + x / 1000f, .1f + y / 1000f, .15f, .63f));
        using var mask = Pixels.NewMask(384, 256, 177);
        var original = source.Bytes;
        var meshes = new[] { WarpMesh.Create(1, 1).WithPoint(3, new(.99, 1)),
            WarpMesh.Create(4, 4).WithPoint(12, new(.93, .12)), WarpMesh.Create(3, 3).WithPoint(5, new(-.2, .9)) };
        var jobs = (from mesh in meshes from scale in new[] { .25, 1.0 } from clipped in new[] { false, true } select (mesh, scale, clipped)).ToArray();
        var expected = jobs.Select(Render).ToArray();
        Parallel.For(0, jobs.Length * 3, i => Assert.Equal(expected[i % jobs.Length], Render(jobs[i % jobs.Length])));
        Assert.Equal(original, source.Bytes);
        string Render((WarpMesh mesh, double scale, bool clipped) job)
        {
            var geometry = new WarpGeometry(job.mesh, source.Width, source.Height, SKRect.Create(source.Width, source.Height));
            using var result = WarpRenderer.RenderRegion(source, geometry, SKPoint.Empty, mask, scale: job.scale,
                renderClip: job.clipped ? new SKRectI(140, 60, 270, 190) : null);
            Assert.Equal(depth, Pixels.DepthOf(result.Bitmap)); Assert.Equal(RgbProfile.DisplayP3, Pixels.ProfileOf(result.Bitmap));
            return Convert.ToHexString(SHA256.HashData(result.Bitmap.GetPixelSpan()));
        }
    }
    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Committed_viewports_and_picking_match_full_appearance_after_pan_mesh_mask_and_source_changes(ColorDepth depth)
    {
        using var source = Pixels.NewWorkingColor(384, 256, depth, RgbProfile.DisplayP3);
        var pixels = new PixelBuffer(source);
        for (var y = 7; y < 251; y++)
        for (var x = 9; x < 379; x++) pixels.Write(x, y, new(.1f + x / 1000f, .1f + y / 1000f, .15f, .63f));
        var original = source.Bytes;
        var layer = Layer.Raster("Material", source, 13, 17);
        layer.Warp = WarpMesh.Create(4, 4).WithPoint(12, new(.93, .12));
        var document = new Document(440, 320) { Depth = depth, Profile = RgbProfile.DisplayP3 };
        document.InsertAboveActive(layer);
        var session = new Composa.Editing.EditorSession(document);
        using var expected = Pixels.NewLike(source, 97, 83); using var actual = Pixels.NewLike(expected);
        foreach (var scenario in new[] { "plain", "mask", "style", "transform", "clip", "source", "mesh" })
        {
            if (scenario == "mask") layer.Mask = Pixels.NewMask(384, 256, 177);
            if (scenario == "style") { layer.Mask = null; layer.Effects = new() { Shadow = new() { Enabled = true, Blur = 5 } }; }
            if (scenario == "transform") { layer.Effects = null; layer.Transform = layer.Transform with { Rotation = 7 }; }
            if (scenario == "clip")
            {
                layer.Transform = Composa.Model.LayerTransform.Identity(384, 256) with { X = 13, Y = 17 };
                var top = Layer.Raster("Clipped", source); top.Clipped = true; document.Layers.Add(top);
            }
            if (scenario == "source") { var changed = Pixels.Clone(source); new PixelBuffer(changed).Write(170, 120, new(.1f, .8f, .2f, .9f)); Pixels.Invalidate(changed); layer.Pixels = changed; }
            if (scenario == "mesh") layer.Warp = layer.Warp!.WithPoint(6, new(.15, .4));
            foreach (var scale in new[] { 1f, .25f, .5f, 1.5f })
            foreach (var origin in new[] { new SKPoint(110, 73), new SKPoint(145.25f, 91.5f), new SKPoint(231, 151) })
            {
                layer.Warp = layer.Warp!.WithPoint(0, layer.Warp.Points[0] + new WarpPoint(.00001, 0));
                var point = new SKPoint(origin.X + 25, origin.Y + 20);
                var picked = scale == 1 ? layer.HitCoverage(point) : 0;
                var view = new RenderView(scale, origin);
                session.RenderView(actual, actual.Info.Rect, view);
                DocumentRenderer.Render(document, expected, expected.Info.Rect, view);
                Assert.Equal(expected.Bytes, actual.Bytes);
                // The reference call populated the native cache; another view and a point pick may borrow it.
                session.RenderView(actual, actual.Info.Rect, view); Assert.Equal(expected.Bytes, actual.Bytes);
                var full = layer.WarpAppearance();
                if (scale == 1) Assert.Equal(full.HitCoverage(point), picked);
            }
        }
        Assert.Equal(original, source.Bytes);
    }
    [Fact]
    public void Exact_viewport_contains_picks_and_survives_commit_but_full_render_still_has_all_pixels()
    {
        var session = Composa.Editing.EditorSession.NewCanvas(640, 480, SKColors.CornflowerBlue);
        var edit = session.BeginWarp(4, 4); edit.MovePoint(12, new(345, 260));
        var layer = edit.Layer; var view = new SKRect(200, 150, 400, 300);
        var preview = layer.WarpAppearanceForView(1, viewport: view).Pixels!;
        var retainedBytes = preview.Bytes;
        Assert.Same(preview, layer.WarpAppearanceForView(1, viewport: new SKRect(220, 170, 240, 190)).Pixels);
        session.CommitWarp();
        Assert.Same(preview, layer.WarpAppearanceForView(1, viewport: view).Pixels);
        var full = layer.WarpAppearance().Pixels!;
        Assert.NotSame(preview, full);
        Assert.Equal(retainedBytes, preview.Bytes); // A reader may still own the old borrowed generation.
        Assert.Same(full, layer.WarpAppearanceForView(1, viewport: view).Pixels);
        session.Undo(); Assert.Null(session.ActiveLayer!.Warp);
        session.Redo(); Assert.NotNull(session.ActiveLayer!.Warp);
    }
}
