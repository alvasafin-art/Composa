using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Filters;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Dialogs;

/// <summary>One worker and one replaceable request. The draft never enters the document or its undo history.</summary>
internal sealed class FilterDraftPreview(SKBitmap source, int side, RgbProfile display, bool histogram,
    Action<Bitmap, Histogram?> publish) : IAsyncDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(28) };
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
            var (bitmap, bins) = await Task.Run(() =>
            {
                sample ??= Sample();
                var scale = Math.Min(1.0, (double)side / Math.Max(source.Width, source.Height));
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
                    var bins = histogram ? Histogram.Of(visible) : null;
                    return (Ui.ToAvaloniaBitmap(visible, side, display), bins);
                }
            });
            // Show intermediate completions in order while the pointer is moving. The next render always starts
            // from the most recent value, and closing prevents any in-flight frame from replacing the final result.
            if (closed) bitmap.Dispose();
            else publish(bitmap, bins);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Filter draft failed: {0}", error.Message);
        }
    }

    private SKBitmap Sample()
    {
        var scale = Math.Min(1.0, (double)side / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));
        var bitmap = source.ColorType == SKColorType.Alpha8
            ? Pixels.NewWorkingColor(width, height, ColorDepth.Eight, RgbProfile.Srgb)
            : Pixels.NewLike(source, width, height);
        try
        {
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { Color = SKColors.White };
            if (source.ColorType == SKColorType.Alpha8) canvas.Clear(SKColors.Black);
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
        sample?.Dispose();
        sample = null;
    }
}
