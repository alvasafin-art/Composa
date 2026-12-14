using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class StrokeFrameSnapshotTests
{
    [Theory]
    [InlineData(.95, .95, 1)]
    [InlineData(.65, .85, .42)]
    [InlineData(1.4, 1.1, .8)]
    public void Scaled_styled_stroke_matches_full_recomposition_after_each_dab(double sx, double sy, float zoom)
    {
        var s = EditorSession.NewCanvas(860, 650, SKColors.Transparent);
        var layer = s.ActiveLayer!;
        layer.Transform = layer.Transform with { Width = 860 * sx, Height = 650 * sy, X = 3.25, Y = 7.5 };
        layer.Effects = new LayerEffects { Shadow = new() { Blur = 12, Distance = 8 }, Stroke = new() { Size = 3 } };
        s.ViewZoom = zoom;
        s.Brush = new BrushSettings { Size = 50, Hardness = .45, Opacity = .72 };
        s.Foreground = SKColors.Orange;
        var view = new RenderView(zoom, SKPoint.Empty);
        using var shown = Pixels.NewColor((int)(860 * zoom), (int)(650 * zoom));
        var full = shown.Info.Rect;
        s.RenderViewportFrame(shown, full, view);
        SKRectI? dirty = null;
        s.CanvasChanged += area => dirty = area;
        for (int i = 0; i < 5; i++)
        {
            var point = new SKPoint(215 + 31 * i, 174 + i * 6);
            dirty = null;
            if (i == 0) Assert.True(s.BeginStroke(point, out _, backgroundFrames: true));
            else s.ContinueStroke(point);
            var rect = Assert.IsType<SKRectI>(dirty);
            Assert.True(rect.Width < 430 && rect.Height < 325);
            var region = SKRectI.Intersect(full, new SKRectI((int)(rect.Left * zoom), (int)(rect.Top * zoom),
                (int)Math.Ceiling(rect.Right * zoom), (int)Math.Ceiling(rect.Bottom * zoom)));
            using var capture = Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame());
            capture.Prepare();
            capture.Snapshot.RenderViewportFrame(shown, region, view, bandExtent: full);
            var document = s.Document.Clone();
            using var copy = Pixels.Clone(layer.Pixels!);
            document.Find(layer.Id)!.Pixels = copy;
            using var expected = Pixels.NewLike(shown);
            DocumentRenderer.Render(document, expected, full, view);
            Assert.True(expected.GetPixelSpan().SequenceEqual(shown.GetPixelSpan()), $"dab {i}");
        }
        s.CancelStroke();
    }

    [Theory]
    [InlineData(ColorDepth.Eight, false)]
    [InlineData(ColorDepth.Sixteen, false)]
    [InlineData(ColorDepth.Eight, true)]
    public async Task Mirrored_plane_is_exact_across_coalesced_updates_abandonment_and_cancel(ColorDepth depth, bool mask)
    {
        var s = EditorSession.NewCanvas(620, 420, SKColors.Blue, depth);
        var layer = s.ActiveLayer!;
        if (mask) { layer.Mask = Pixels.NewMask(620, 420, 255); s.EditingMask = true; }
        s.Brush = new BrushSettings { Size = 34, Hardness = .54, Spacing = .11 };
        s.Foreground = new SKColor(220, 50, 32);
        s.SelectRect(new SKRect(36, 36, 575, 380));
        SKBitmap Plane(EditorSession editor) => mask ? editor.ActiveLayer!.Mask! : editor.ActiveLayer!.Pixels!;
        var first = new SKPoint(75, 85);
        Assert.True(s.BeginStroke(first, out _));
        using (var frame = Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame()))
        {
            var expected = Plane(s).Bytes;
            Assert.Null(s.CaptureCanvasRenderFrame());
            s.ContinueStrokeSamples([(new(134, 113), .7f), (new(226, 120), .88f), (new(295, 170), 1f)]);
            await Task.Run(() =>
            {
                frame.Prepare();
                Assert.Equal(expected, Plane(frame.Snapshot).Bytes);
            });
        }

        // An obsolete request can be dropped before the worker applied it.
        Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame()).Dispose();
        s.ContinueStrokeSamples([(new(370, 235), .95f), (new(466, 268), .9f), (new(540, 302), .7f)]);
        using var latest = Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame());
        var final = Plane(s).Bytes;
        s.CancelStroke();
        Assert.False(latest.IsCurrent(s));
        await Task.Run(() =>
        {
            latest.Prepare();
            Assert.Equal(final, Plane(latest.Snapshot).Bytes);
        });
    }

    [Fact]
    public async Task The_worker_reuses_the_committed_stroke_effect_and_matches_a_fresh_style_render()
    {
        var s = EditorSession.NewCanvas(620, 420);
        var layer = s.ActiveLayer!;
        using (var canvas = new SKCanvas(layer.Pixels!))
        using (var paint = new SKPaint { Color = new SKColor(40, 109, 210, 190) })
        {
            canvas.DrawRect(40, 70, 235, 230, paint);
            canvas.DrawRect(275, 110, 140, 105, paint);
        }
        Pixels.Invalidate(layer.Pixels!);
        layer.Effects = new LayerEffects { Shadow = new() { Enabled = true, Blur = 12, Distance = 8 },
            Stroke = new() { Enabled = true, Size = 5 } };
        var visible = layer.Effects.Visible();
        Assert.NotNull(LayerEffectsRenderer.Cached(layer.Pixels!, null, visible));
        s.Brush = new BrushSettings { Size = 34, Hardness = .5 };
        Assert.True(s.BeginStroke(new(172, 210), out _, backgroundFrames: true));
        s.ContinueStroke(new(241, 174));
        s.EndStroke();
        var pixels = layer.Pixels!;
        Assert.Null(LayerEffectsRenderer.Cached(pixels, null, visible, 1, existingOnly: true));

        using var captured = Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame());
        await Task.Run(() =>
        {
            captured.Prepare();
            var retained = LayerEffectsRenderer.Cached(pixels, null, visible, 1, existingOnly: true);
            Assert.NotNull(retained);
            var fresh = LayerEffectsRenderer.Render(pixels, null, visible);
            Assert.NotNull(fresh);
            using var expected = fresh.Value.Image;
            Assert.Equal(fresh.Value.Inset, retained.Value.Inset);
            Assert.Equal(expected.Bytes, retained.Value.Image.Bytes);
        });
    }

    [Fact]
    public async Task A_long_diagonal_input_copies_only_source_tiles_along_its_path()
    {
        var s = EditorSession.NewCanvas(1024, 1024, SKColors.White);
        s.Brush = new BrushSettings { Size = 14, Hardness = .75 };
        Assert.True(s.BeginStroke(new(15, 14), out _, backgroundFrames: true));
        s.ContinueStroke(new(1008, 1005));
        var working = s.ActiveLayer!.Pixels!;
        using var frame = Assert.IsType<EditorSession.CanvasFrameCapture>(s.CaptureCanvasRenderFrame());
        Assert.InRange(frame.PatchedBytes, 1, working.ByteCount / 4);
        await Task.Run(() =>
        {
            frame.Prepare();
            Assert.Equal(working.Bytes, frame.Snapshot.ActiveLayer!.Pixels!.Bytes);
        });
        s.CancelStroke();
    }
}
