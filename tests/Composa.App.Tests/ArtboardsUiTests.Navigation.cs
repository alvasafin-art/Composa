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
        var window = new MainWindow { Width = 1440, Height = 960 };
        var canvas = window.Canvas;
        var times = new List<double>();
        using var process = Process.GetCurrentProcess();
        window.Show();
        try
        {
            window.AddSession(editor);
            Pump();
            canvas.FitAllArtboards();
            await Settle(canvas);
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

            var scale = canvas.Zoom;
            var center = new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2);
            var local = canvas.TranslatePoint(center, window)!.Value;
            Pan(window, local, new(180, 100));
            await Settle(canvas);
            Pan(window, local, new(-180, -100));
            await Settle(canvas);
            Assert.Equal(warm, canvas.ArtboardPreviewComputations);
            canvas.ZoomTo(scale * 1.4, center);
            await Settle(canvas);
            var zoomed = canvas.ArtboardPreviewComputations;
            Assert.InRange(zoomed - warm, 1, count - 1);
            canvas.ZoomTo(scale, center);
            await Settle(canvas);
            Assert.Equal(zoomed, canvas.ArtboardPreviewComputations);

            using var color = DocumentRenderer.Flatten(document);
            var neighbor = editor.Artboards.First(board => board.Id != editor.ActiveArtboard!.Id);
            Assert.Equal(color.GetPixel(128, 128), Sample(window, canvas, editor, neighbor, 128, 128));
            Assert.InRange(canvas.ArtboardPreviewBytes, 1, CanvasView.ArtboardCacheLimit);
            process.Refresh();
            output.WriteLine(FormattableString.Invariant($"{count} artboards, 24 layers each. Warm switch median {times.Order().ElementAt(times.Count / 2):F2} ms, 0 recomputations. Zoom computed {zoomed - warm} tiles, return pan/zoom computed 0. Cache {canvas.ArtboardPreviewBytes:N0} bytes, process private memory {process.PrivateMemorySize64:N0} bytes."));

            canvas.ZoomTo(.77, center);
            Pump();
        }
        finally { editor.MarkEmbeddedSaved(); window.Close(); Pump(); }
        var completedAtClose = canvas.ArtboardPreviewsRendered;
        for (var i = 0; i < 8; i++) { await Task.Delay(2, TestContext.Current.CancellationToken); Pump(); }
        Assert.Equal(completedAtClose, canvas.ArtboardPreviewsRendered);
        Assert.Equal(0, canvas.ArtboardPreviewBytes);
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
