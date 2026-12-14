using Composa.Editing;
using Composa.Model;
using Composa.Painting;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class StrokeFrameSnapshotTests
{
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
