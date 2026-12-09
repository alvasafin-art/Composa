using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>One worker and one replaceable request. The draft never enters the document or its undo history.</summary>
internal sealed class FilterDraftPreview(SKBitmap source, int side, RgbProfile display, bool histogram,
    Action<Bitmap, Histogram?>? publish, SKBitmap? selection = null, Action<int[]>? publishScope = null,
    Action<Histogram>? publishHistogram = null) : IAsyncDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(24) };
    private readonly SKBitmap? coverage = selection == null ? null : Resize(selection, source, side, mask: true);
    private SKBitmap? sample;
    private FilterSettings? pending;
    private Task? running;
    private bool closed;

    internal void Request(FilterSettings settings)
    {
        if (closed) return;
        pending = settings;
        if (running == null && !timer.IsEnabled) Schedule();
    }

    private void Schedule()
    {
        timer.Tick += Tick;
        timer.Start();
    }

    private void Stop()
    {
        timer.Stop();
        timer.Tick -= Tick;
    }

    private async void Tick(object? sender, EventArgs args)
    {
        Stop();
        if (closed || pending is not { } settings) return;
        pending = null;
        running = Draw(settings);
        await running;
        running = null;
        if (!closed && pending != null) Schedule();
    }

    private async Task Draw(FilterSettings settings)
    {
        try
        {
            var (bitmap, bins, scope) = await Task.Run(() =>
            {
                sample ??= Resize(source, source, side);
                var scale = ScaleToSide(source, side);
                var (pixels, growX, growY) = ImageFilters.Run(sample, settings with
                {
                    Radius = settings.Radius * scale, CameraRawScale = settings.CameraRawScale * scale
                });
                using (pixels)
                {
                    using var crop = growX == 0 && growY == 0 ? null : Pixels.NewLike(sample);
                    if (crop != null)
                    {
                        using var canvas = new SKCanvas(crop);
                        canvas.DrawBitmap(pixels, -growX, -growY);
                    }
                    var visible = crop ?? pixels;
                    EditorSession.MixBySelection(sample, visible, coverage);
                    var bins = histogram ? Histogram.Of(visible) : null;
                    return (publish == null ? null : Ui.ToAvaloniaBitmap(visible, side, display), bins,
                        publishScope != null ? VectorscopeView.Measure(visible) : null);
                }
            });
            // Show intermediate completions in order while the pointer is moving. The next render always starts
            // from the most recent value, and closing prevents any in-flight frame from replacing the final result.
            if (closed) bitmap?.Dispose();
            else
            {
                if (bitmap != null) publish!(bitmap, bins);
                if (bins != null) publishHistogram?.Invoke(bins);
                if (scope != null) publishScope?.Invoke(scope);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Filter draft failed: {0}", error.Message);
        }
    }

    internal static double ScaleToSide(SKBitmap source, int side) => Math.Min(1.0, (double)side / Math.Max(source.Width, source.Height));

    internal static SKBitmap Resize(SKBitmap source, SKBitmap grid, int side, bool mask = false)
    {
        var scale = ScaleToSide(grid, side);
        var width = Math.Max(1, (int)Math.Round(grid.Width * scale));
        var height = Math.Max(1, (int)Math.Round(grid.Height * scale));
        var bitmap = mask ? Pixels.NewMask(width, height) : source.ColorType == SKColorType.Alpha8
            ? Pixels.NewWorkingColor(width, height, ColorDepth.Eight, RgbProfile.Srgb)
            : Pixels.NewLike(source, width, height);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { Color = SKColors.White };
            if (!mask && source.ColorType == SKColorType.Alpha8) canvas.Clear(SKColors.Black);
            canvas.DrawImage(Pixels.ImageOf(source), new SKRect(0, 0, width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        closed = true;
        pending = null;
        Stop();
        if (running != null) await running;
        coverage?.Dispose();
        sample?.Dispose();
        sample = null;
    }
}
