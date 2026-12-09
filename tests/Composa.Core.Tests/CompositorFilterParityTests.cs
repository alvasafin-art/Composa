using Composa.Editing;
using Composa.ColorManagement;
using Composa.Filters;
using Composa.IO;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class CompositorFilterParityTests
{
    [Theory]
    [InlineData(ColorDepth.Eight)]
    [InlineData(ColorDepth.Sixteen)]
    public void Preserving_transparency_blurs_straight_color_and_keeps_the_alpha_grid(ColorDepth depth)
    {
        using var source = Pixels.NewWorkingColor(64, 40, depth, RgbProfile.Srgb);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = new SKColor(230, 10, 20, 128) })
        {
            canvas.DrawRect(10, 8, 20, 24, paint);
            paint.Color = new SKColor(20, 30, 220, 190);
            canvas.DrawRect(30, 8, 20, 24, paint);
        }
        var settings = FilterSettings.Defaults(FilterKind.GaussianBlur, 1) with { PreserveTransparency = true };
        var run = ImageFilters.Run(source, settings);
        using var output = run.Result;
        Assert.Equal((0, 0), (run.GrowX, run.GrowY));
        Assert.Equal(depth, Pixels.DepthOf(output));
        for (int y = 0; y < source.Height; y++)
        for (int x = 0; x < source.Width; x++)
            Assert.Equal(source.GetPixel(x, y).Alpha, output.GetPixel(x, y).Alpha);
        Assert.True(output.GetPixel(29, 20).Blue > source.GetPixel(29, 20).Blue + 30);
    }

    [Fact]
    public void Positive_lens_correction_straightens_a_barrel_grid_using_the_reference_half_diagonal()
    {
        using var source = Pixels.NewColor(101, 101);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = SKColors.White })
        {
            canvas.Clear(SKColors.Black);
            for (int y = 0; y < 101; y++)
            {
                double dy = y - 50;
                // Draw a vertical line in the source coordinates sampled by output x = 85.
                var x = 50 + 35 * (1 - .35 * (35 * 35 + dy * dy) / (2 * 50.5 * 50.5));
                canvas.DrawRect((float)x - 1, y, 3, 1, paint);
            }
        }
        using var straight = ImageFilters.Run(source, new() { Kind = FilterKind.LensCorrection, Distortion = 100 }).Result;
        using var opposite = ImageFilters.Run(source, new() { Kind = FilterKind.LensCorrection, Distortion = -100 }).Result;
        Assert.True(straight.GetPixel(85, 50).Red > 220);
        Assert.True(straight.GetPixel(85, 14).Red > 220);
        Assert.True(opposite.GetPixel(85, 14).Red < 80);
    }

    [Fact]
    public void Extreme_shadow_remains_visible_in_tiles_at_document_and_reduced_scales()
    {
        var session = EditorSession.NewCanvas(5200, 64, SKColors.White);
        var source = Pixels.NewColor(12, 12);
        source.Erase(SKColors.Black);
        var layer = session.AddImageLayer("Subject", source, new SKPoint(45, 32), fit: false);
        session.Apply("Drop Shadow", () => session.SetEffects(layer, new()
        {
            Shadow = new() { Angle = 180, Distance = ShadowEffect.MaxDistance, Blur = 0, Color = 0xFFFF0000, Opacity = 1 }
        }));
        Assert.Equal(SKColors.Red, session.Composite().GetPixel(5045, 32));
        Assert.Equal(SKColors.White, session.Composite().GetPixel(4990, 32));
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = new EditorSession(ProjectFile.Read(stream));
        Assert.Equal(5000, loaded.ActiveLayer!.Effects!.Shadow!.Distance);
        using var reduced = Pixels.NewColor(1300, 16);
        DocumentRenderer.Render(loaded.Document, reduced, reduced.Info.Rect, new RenderView(.25f, SKPoint.Empty));
        Assert.Equal(SKColors.Red, reduced.GetPixel(1261, 8));
    }

    [Fact]
    public void Large_brush_keeps_its_document_diameter_at_different_zooms()
    {
        foreach (double zoom in new[] { .25, 2.0 })
        {
            var session = EditorSession.NewCanvas(3010, 32, SKColors.Transparent);
            session.ViewZoom = zoom;
            session.Brush = new BrushSettings { Size = 3000, Hardness = 1 };
            session.Foreground = SKColors.Red;
            Assert.True(session.BeginStroke(new(1505, 16), out _));
            session.EndStroke();
            var pixels = session.Composite();
            Assert.Equal(3000, session.Brush.Size);
            Assert.True(pixels.GetPixel(20, 16).Alpha > 240);
            Assert.Equal(0, pixels.GetPixel(1, 16).Alpha);
        }
    }

    [Fact]
    public void Split_channels_replaces_the_source_with_four_aligned_opaque_planes_and_undoes_as_one_step()
    {
        var session = EditorSession.NewCanvas(32, 30, new SKColor(220, 125, 50, 128));
        var source = session.ActiveLayer!;
        var sourcePixels = source.Pixels!;
        var expected = sourcePixels.GetPixel(2, 2);
        int steps = session.History.Count;
        Assert.True(session.SplitChannels());
        var group = Assert.Single(session.Document.Layers);
        Assert.Equal(new[] { "Alpha", "Blue", "Green", "Red" }, group.Children.Select(layer => layer.Name));
        Assert.Equal(new[] { expected.Alpha, expected.Blue, expected.Green, expected.Red },
            group.Children.Select(layer => layer.Pixels!.GetPixel(2, 2).Red));
        Assert.All(group.Children, layer =>
        {
            Assert.Equal(source.Transform, layer.Transform);
            Assert.Equal(255, layer.Pixels!.GetPixel(2, 2).Alpha);
        });
        Assert.Equal(steps + 1, session.History.Count);
        session.Undo();
        Assert.Same(sourcePixels, session.ActiveLayer!.Pixels);
        session.Redo();
        Assert.Equal(group.Id, Assert.Single(session.Document.Layers).Id);
    }

    [Fact]
    public void Camera_raw_point_color_changes_the_sampled_color_and_spares_distant_hues()
    {
        using var source = Pixels.NewColor(24, 12);
        using (var canvas = new SKCanvas(source))
        using (var paint = new SKPaint { Color = SKColors.DodgerBlue })
        {
            canvas.Clear(SKColors.Tomato);
            canvas.DrawRect(12, 0, 12, 12, paint);
        }
        var sample = CameraRawPixels.ColorPointAt(source, 5, 5)! with { SaturationShift = -85, HueRange = 25 };
        using var result = CameraRawPixels.Apply(source, new() { Mixer = new() { Points = [sample] } });
        Assert.True(result.GetPixel(5, 5).Green > source.GetPixel(5, 5).Green + 25);
        Assert.Equal(source.GetPixel(18, 5), result.GetPixel(18, 5));
    }

    [Theory]
    [InlineData(FilterKind.ProgressiveBlur)]
    [InlineData(FilterKind.RgbSplit)]
    [InlineData(FilterKind.Dither)]
    [InlineData(FilterKind.Scanlines)]
    [InlineData(FilterKind.ReduceNoise)]
    [InlineData(FilterKind.LensEffects)]
    public void New_smart_filter_preview_matches_apply_and_project_reopen(FilterKind kind)
    {
        var session = EditorSession.NewCanvas(56, 41, SKColors.CornflowerBlue);
        var layer = session.ActiveLayer!;
        var image = layer.Pixels!;
        using (var canvas = new SKCanvas(image))
        using (var paint = new SKPaint { Color = SKColors.White })
            canvas.DrawRect(15, 8, 10, 12, paint);
        var before = image.Bytes;
        var options = FilterSettings.Defaults(kind, 12) with
        {
            ProgressiveBlur = new() { Start = new SKPoint(12, 6), End = new SKPoint(15, 32), Radial = true },
            RgbSplit = new() { Center = new SKPoint(10, 12), Radial = true },
            Lens = new() { Effect = LensEffect.Bokeh, BokehShape = BokehShape.Hexagon }
        };
        var expected = ImageFilters.Run(image, options with { ClampEdges = true });
        using (expected.Result)
        {
            session.AddSmartFilter(layer, options);
            Assert.Equal(expected.Result.Bytes, layer.Pixels!.Bytes);
        }
        Assert.NotEqual(before, layer.Pixels!.Bytes);
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream).ActiveLayer!;
        Assert.Equal(layer.Pixels.Bytes, loaded.Pixels!.Bytes);
        var restored = Assert.Single(loaded.SmartFilters).Settings;
        Assert.Equal(options.Kind, restored.Kind);
        Assert.Equal(options.Seed, restored.Seed);
        Assert.Equal(options.ProgressiveBlur, restored.ProgressiveBlur);
        Assert.Equal(options.RgbSplit, restored.RgbSplit);
        Assert.Equal(options.Dither, restored.Dither);
        Assert.Equal(options.Scanlines, restored.Scanlines);
        Assert.Equal(options.ReduceNoise, restored.ReduceNoise);
        Assert.Equal(options.Lens, restored.Lens);
        session.Undo();
        Assert.Same(image, session.ActiveLayer!.Pixels);
        session.Redo();
        Assert.Equal(loaded.Pixels.Bytes, session.ActiveLayer!.Pixels!.Bytes);
    }
}
