using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Tests;

public partial class ArtboardsUiTests
{
    [AvaloniaTheory]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(12)]
    public async Task Switching_panning_and_returning_to_a_warm_scale_reuse_artboard_tiles(int count)
    {
        Settings.Persist = false;
        GpuAcceleration.Configure(filters: false, editor: false);
        var document = new Document(256, 256);
        for (var i = 0; i < 24; i++)
        {
            var pixels = Pixels.NewColor(256, 256);
            pixels.Erase(new((byte)(86 + i), (byte)(190 - i), 110, 180));
            document.Layers.Add(Layer.Raster($"Layer {i}", pixels));
        }
        document.SetActive(document.Layers[^1].Id);
        var editor = new EditorSession(document);
        editor.ConvertToArtboards("Artboard 1");
        for (var i = 1; i < count; i++) editor.DuplicateArtboard($"Artboard {i + 1}", i % 4 * 270, i / 4 * 270);
        // Keep the canvas height with the tool strip and in-window title bar. All three
        // rows of boards must fit at 1:1 to exercise pixel-aligned tile reuse.
        var window = new MainWindow { Width = 1540, Height = 988 + StudioWindow.CaptionHeight };
        var canvas = window.Canvas;
        var times = new List<double>();
        using var process = Process.GetCurrentProcess();
        window.Show();
        try
        {
            window.AddSession(editor);
            Pump();
            canvas.FitAllArtboards();
            // Use a physical-pixel anchor that both zoom levels can represent exactly.
            var firstOrigin = canvas.ToScreen(SKPoint.Empty);
            var alignment = new Vector(Math.Round(firstOrigin.X) - firstOrigin.X, Math.Round(firstOrigin.Y) - firstOrigin.Y);
            if (alignment != default)
                Pan(window, canvas.TranslatePoint(new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2), window)!.Value, alignment);
            await Settle(canvas);
            Assert.Equal(1, canvas.Zoom);
            Assert.Equal(count - 1, canvas.VisibleNeighborArtboards);
            var cold = canvas.ArtboardPreviewComputations;
            Assert.True(cold >= count - 1);

            var ids = editor.Artboards.Select(board => board.Id).ToArray();
            var history = editor.History.CurrentId;
            Assert.True(editor.SelectArtboard(ids[0]));
            await Settle(canvas);
            Assert.Equal(cold + 1, canvas.ArtboardPreviewComputations);
            var warm = canvas.ArtboardPreviewComputations;
            for (var i = 1; i <= Math.Max(count, 9); i++)
            {
                var started = Stopwatch.GetTimestamp();
                Assert.True(editor.SelectArtboard(ids[i % count]));
                await Settle(canvas);
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            Assert.Equal(history, editor.History.CurrentId);
            Assert.Equal(warm, canvas.ArtboardPreviewComputations);

            var focusedStart = editor.ActiveArtboard!.Id;
            var focusedReuse = canvas.ArtboardFramesReused;
            var renderedPixels = canvas.FrameRenderedPixels;
            foreach (var id in ids.Where(id => id != focusedStart).Append(focusedStart))
            {
                Assert.True(editor.SelectArtboard(id));
                await Settle(canvas);
            }
            Assert.Equal(focusedReuse + count, canvas.ArtboardFramesReused);
            Assert.Equal(renderedPixels, canvas.FrameRenderedPixels);
            Assert.InRange(canvas.ArtboardFrameCacheBytes, 1, CanvasView.ArtboardFrameCacheLimit);

            var scale = canvas.Zoom;
            var center = new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2);
            var local = canvas.TranslatePoint(center, window)!.Value;
            Pan(window, local, new(180, 100));
            await Settle(canvas);
            Pan(window, local, new(-180, -100));
            await Settle(canvas);
            Assert.Equal(warm, canvas.ArtboardPreviewComputations);
            var nativeOrigin = canvas.ToScreen(SKPoint.Empty);
            canvas.ZoomTo(.73, nativeOrigin);
            await Settle(canvas);
            var zoomed = canvas.ArtboardPreviewComputations;
            Assert.InRange(zoomed - warm, 1, count - 1);
            var reducedStart = editor.ActiveArtboard!.Id;
            // A different focus can round the same world origin onto a different device-pixel phase.
            await VisitReducedFocuses();
            var warmReduced = canvas.ArtboardPreviewComputations;
            await VisitReducedFocuses();
            Assert.Equal(warmReduced, canvas.ArtboardPreviewComputations);
            canvas.ZoomTo(scale, nativeOrigin);
            await Settle(canvas);
            Assert.Equal(warmReduced, canvas.ArtboardPreviewComputations);

            using var color = DocumentRenderer.Flatten(document);
            var neighbor = editor.Artboards.First(board => board.Id != editor.ActiveArtboard!.Id);
            Assert.Equal(color.GetPixel(128, 128), Sample(window, canvas, editor, neighbor, 128, 128));
            Assert.InRange(canvas.ArtboardPreviewBytes, 1, CanvasView.ArtboardCacheLimit);
            process.Refresh();
            output.WriteLine(FormattableString.Invariant($"{count} artboards, 24 layers each. Warm switch median {times.Order().ElementAt(times.Count / 2):F2} ms, 0 recomputations. Zoom computed {zoomed - warm} tiles, repeated reduced-focus cycle and return zoom computed 0. Cache {canvas.ArtboardPreviewBytes:N0} bytes, process private memory {process.PrivateMemorySize64:N0} bytes."));

            canvas.ZoomTo(.77, center);
            Pump();

            async Task VisitReducedFocuses()
            {
                foreach (var id in ids.Where(id => id != reducedStart).Append(reducedStart))
                {
                    Assert.True(editor.SelectArtboard(id));
                    await Settle(canvas);
                }
            }
        }
        finally { editor.MarkEmbeddedSaved(); window.Close(); Pump(); }
        var completedAtClose = canvas.ArtboardPreviewsRendered;
        for (var i = 0; i < 8; i++) { await Task.Delay(2, TestContext.Current.CancellationToken); Pump(); }
        Assert.Equal(completedAtClose, canvas.ArtboardPreviewsRendered);
        Assert.Equal(0, canvas.ArtboardPreviewBytes);
        Assert.Equal(0, canvas.ArtboardFrameCacheBytes);
    }

    [AvaloniaFact]
    public async Task Crossing_tile_boundaries_preserves_color_alpha_and_undo_of_artwork_changes()
    {
        Settings.Persist = false;
        var editor = EditorSession.NewCanvas(64, 320, SKColors.Coral);
        editor.ConvertToArtboards("Small");
        var small = editor.ActiveArtboard!.Id;
        editor.AddArtboard("Artwork", SKRectI.Create(116, 0, 800, 420));
        var artwork = editor.ActiveArtboard!.Id;
        var pixels = Pixels.NewColor(800, 420);
        var blue = new SKColor(43, 126, 181);
        using (var drawing = new SKCanvas(pixels))
        using (var paint = new SKPaint { Color = blue })
        {
            drawing.DrawRect(SKRect.Create(32, 30, 764, 140), paint);
            paint.Color = SKColors.Gold;
            drawing.DrawRect(SKRect.Create(384, 100, 1, 50), paint);
            drawing.DrawRect(SKRect.Create(768, 100, 1, 50), paint);
            paint.Color = SKColors.Red.WithAlpha(128);
            drawing.DrawRect(SKRect.Create(32, 180, 764, 120), paint);
        }
        editor.Document.Layers.Add(Layer.Raster("Stripes", pixels));
        editor.InvalidateAll();
        editor.SelectArtboard(small);
        var canvas = new CanvasView { Session = editor };
        var window = new Window { Width = 1024, Height = 620, Content = canvas };
        window.Show();
        try
        {
            canvas.FitAllArtboards();
            await Settle(canvas);
            Assert.Equal(1, canvas.Zoom);
            var initial = canvas.ArtboardPreviewComputations;
            Assert.Equal(6, initial);
            var board = editor.Artboards[1];
            foreach (var x in new[] { 383, 384, 385, 767, 768, 769 })
                Assert.Equal(pixels.GetPixel(x, 120), Sample(window, canvas, editor, board, x, 120));
            var transparent = Sample(window, canvas, editor, board, 384, 374);
            Assert.True(transparent == SKColors.White || transparent == new SKColor(204, 204, 204));
            var red = Sample(window, canvas, editor, board, 384, 214);
            Assert.InRange(red.Red, 229, 255);
            Assert.InRange(red.Green, 101, 128);
            Assert.Equal(red.Green, red.Blue);

            var point = canvas.TranslatePoint(new Point(480, 320), window)!.Value;
            Pan(window, point, new(360, 0));
            await Settle(canvas);
            Pan(window, point, new(-360, 0));
            await Settle(canvas);
            Assert.Equal(initial, canvas.ArtboardPreviewComputations);
            Assert.Equal(SKColors.Gold, Sample(window, canvas, editor, board, 384, 120));

            Assert.True(editor.SelectArtboard(artwork));
            var warm = canvas.ArtboardPreviewComputations;
            editor.Apply("Hide artwork", () => editor.SetOpacity(editor.Document.Layers[0], 0));
            Assert.True(editor.SelectArtboard(small));
            await Settle(canvas);
            Assert.Equal(warm + 6, canvas.ArtboardPreviewComputations);
            var hidden = Sample(window, canvas, editor, board, 384, 120);
            Assert.True(hidden == SKColors.White || hidden == new SKColor(204, 204, 204));
            editor.Undo();
            Assert.Equal(artwork, editor.ActiveArtboard!.Id);
            Assert.True(editor.SelectArtboard(small));
            await Settle(canvas);
            Assert.Equal(SKColors.Gold, Sample(window, canvas, editor, board, 384, 120));
            Assert.Equal(warm + 6, canvas.ArtboardPreviewComputations);
        }
        finally { canvas.Session = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Panning_a_large_artboard_computes_only_newly_exposed_tiles()
    {
        var editor = EditorSession.NewCanvas(64, 64, SKColors.Coral);
        editor.ConvertToArtboards("Small");
        var small = editor.ActiveArtboard!.Id;
        editor.AddArtboard("Wide", SKRectI.Create(80, 0, 2600, 256));
        var wide = editor.ActiveArtboard!;
        editor.SetArtboard(wide.Name, wide.Bounds, SKColors.SteelBlue);
        editor.SelectArtboard(small);
        var canvas = new CanvasView { Session = editor };
        var window = new Window { Width = 960, Height = 520, Content = canvas };
        window.Show();
        try
        {
            await Settle(canvas);
            Assert.Equal(1, canvas.Zoom);
            var before = canvas.ArtboardPreviewComputations;
            Assert.InRange(before, 1, 2);
            var point = canvas.TranslatePoint(new Point(480, 270), window)!.Value;
            Pan(window, point, new(-384, 0));
            await Settle(canvas);
            Assert.Equal(before + 1, canvas.ArtboardPreviewComputations);
            Assert.Equal(SKColors.SteelBlue, Sample(window, canvas, editor, wide, 770, 120));
            Pan(window, point, new(384, 0));
            await Settle(canvas);
            Assert.Equal(before + 1, canvas.ArtboardPreviewComputations);
        }
        finally { canvas.Session = null; window.Close(); Pump(); }
    }

    [AvaloniaFact]
    public async Task Moving_layers_into_a_warm_artboard_discards_its_previous_focused_frame()
    {
        GpuAcceleration.Configure(filters: false, editor: false);
        var editor = EditorSession.NewCanvas(96, 64, SKColors.Coral);
        editor.ConvertToArtboards("Source");
        var source = editor.ActiveArtboard!.Id;
        editor.AddArtboard("Destination", SKRectI.Create(110, 0, 96, 64));
        var destination = editor.ActiveArtboard!.Id;
        editor.SetArtboard("Destination", editor.ActiveArtboard.Bounds, SKColors.SteelBlue);
        editor.SelectArtboard(source);
        var canvas = new CanvasView { Session = editor };
        var window = new Window { Width = 800, Height = 520, Content = canvas };
        window.Show();
        try
        {
            canvas.FitAllArtboards();
            await Settle(canvas);
            Assert.True(editor.SelectArtboard(destination));
            await Settle(canvas);
            Assert.Equal(SKColors.SteelBlue, Sample(window, canvas, editor, editor.ActiveArtboard!, 30, 30));
            Assert.True(editor.SelectArtboard(source));
            await Settle(canvas);
            Assert.Equal(1, canvas.ArtboardFramesReused);

            editor.MoveSelectedLayersToArtboard(destination);
            await Settle(canvas);
            Assert.Equal(destination, editor.ActiveArtboard!.Id);
            Assert.Equal(1, canvas.ArtboardFramesReused);
            Assert.Equal(SKColors.Coral, Sample(window, canvas, editor, editor.ActiveArtboard, 30, 30));

            editor.Undo();
            Assert.True(editor.SelectArtboard(destination));
            await Settle(canvas);
            Assert.Equal(SKColors.SteelBlue, Sample(window, canvas, editor, editor.ActiveArtboard!, 30, 30));
        }
        finally { canvas.Session = null; window.Close(); Pump(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(.73)]
    public async Task Textured_preview_samples_the_same_device_pixels_as_direct_rendering(double zoom)
    {
        var editor = EditorSession.NewCanvas(64, 64, SKColors.Coral);
        editor.ConvertToArtboards("Small");
        var small = editor.ActiveArtboard!.Id;
        editor.AddArtboard("Textured", SKRectI.Create(116, 5, 180, 140));
        var textured = editor.ActiveArtboard!;
        var pixels = Pixels.NewColor(180, 140);
        FillTexture(pixels);
        editor.Document.Layers.Add(Layer.Raster("Texture", pixels));
        editor.InvalidateAll();
        editor.SelectArtboard(small);
        var canvas = new CanvasView { Session = editor };
        var window = new Window { Width = 801, Height = 520, Content = canvas };
        window.Show();
        try
        {
            canvas.FitAllArtboards();
            canvas.ZoomTo(zoom);
            await Settle(canvas);
            var screen = canvas.ToScreen(new(textured.X, textured.Y));
            var scaling = (float)window.RenderScaling;
            var left = (float)screen.X * scaling;
            var top = (float)screen.Y * scaling;
            Assert.True(left != MathF.Floor(left) || top != MathF.Floor(top));
            var expectedRegion = new SKRectI((int)Math.Floor(left), (int)Math.Floor(top),
                (int)Math.Ceiling(left + pixels.Width * zoom), (int)Math.Ceiling(top + pixels.Height * zoom));
            using var expected = Pixels.NewColor((int)Math.Ceiling(canvas.Bounds.Width * scaling),
                (int)Math.Ceiling(canvas.Bounds.Height * scaling));
            var scale = (float)(zoom / scaling) * scaling;
            DocumentRenderer.Render(textured.Contents, expected, expectedRegion, new RenderView(scale, new(-left / scale, -top / scale)));

            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame");
            var canvasPosition = canvas.TranslatePoint(default, window)!.Value;
            var sample = expectedRegion;
            sample.Inflate(-3, -3);
            using var actual = Pixels.NewColor(sample.Width, sample.Height);
            frame.CopyPixels(new((int)Math.Round(canvasPosition.X * scaling) + sample.Left,
                (int)Math.Round(canvasPosition.Y * scaling) + sample.Top, sample.Width, sample.Height),
                actual.GetPixels(), actual.ByteCount, actual.RowBytes);
            for (var y = 0; y < sample.Height; y++)
                Assert.True(expected.GetPixelSpan().Slice((sample.Top + y) * expected.RowBytes + sample.Left * 4, sample.Width * 4)
                    .SequenceEqual(actual.GetPixelSpan().Slice(y * actual.RowBytes, sample.Width * 4)), $"Different pixels in row {y} at zoom {zoom}");
        }
        finally { canvas.Session = null; window.Close(); Pump(); }

        static void FillTexture(SKBitmap bitmap)
        {
            var data = bitmap.GetPixelSpan();
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var index = y * bitmap.RowBytes + x * 4;
                    data[index] = (byte)((x * 67 + y * 51) % 256);
                    data[index + 1] = (byte)((x * 11 + y * 37) % 256);
                    data[index + 2] = (byte)((x * 25 + y * 101) % 256);
                    data[index + 3] = 255;
                }
            Pixels.Invalidate(bitmap);
        }
    }

    private static void Pan(Window window, Point from, Vector offset)
    {
        window.MouseDown(from, MouseButton.Middle);
        window.MouseMove(from + offset, RawInputModifiers.MiddleMouseButton);
        window.MouseUp(from + offset, MouseButton.Middle);
    }

    private static SKColor Sample(Window window, CanvasView canvas, EditorSession editor, Artboard board, int x, int y)
    {
        var active = editor.ActiveArtboard!;
        var at = canvas.TranslatePoint(canvas.ToScreen(new(board.X - active.X + x, board.Y - active.Y + y)), window)!.Value;
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame");
        using var pixel = Pixels.NewColor(1, 1);
        var scale = window.RenderScaling;
        frame.CopyPixels(new((int)(at.X * scale), (int)(at.Y * scale), 1, 1), pixel.GetPixels(), pixel.ByteCount, pixel.RowBytes);
        return pixel.GetPixel(0, 0);
    }
}
