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
    Action<Histogram>? publishHistogram = null, int delayMs = 24) : IAsyncDisposable
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(delayMs) };
    private readonly SKBitmap? coverage = selection == null ? null : Resize(selection, source, side, mask: true);
    private SKBitmap? sample;
    private FilterSettings? pending;
    private Task? running;
    private CancellationTokenSource? cancellation;
    private bool closed;

    internal void Request(FilterSettings settings)
    {
        if (closed) return;
        pending = settings;
        if (running == null && !timer.IsEnabled) Schedule();
    }

    internal void Invalidate()
    {
        pending = null;
        Stop();
        cancellation?.Cancel();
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
        using var request = new CancellationTokenSource();
        cancellation = request;
        running = Draw(settings, request.Token);
        await running;
        cancellation = null;
        running = null;
        if (!closed && pending != null) Schedule();
    }

    private async Task Draw(FilterSettings settings, CancellationToken token)
    {
        try
        {
            var (bitmap, bins, scope) = await Task.Run(() =>
            {
                sample ??= Resize(source, source, side);
                var scale = ScaleToSide(source, side);
                var (pixels, growX, growY) = settings.Kind == FilterKind.CameraRaw
                    ? (CameraRawPixels.Apply(sample, settings.CameraRaw, token, settings.CameraRawScale * scale, settings.Seed), 0, 0)
                    : ImageFilters.Run(sample, settings with { Radius = settings.Radius * scale });
                using (pixels)
                {
                    token.ThrowIfCancellationRequested();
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
            }, token);
            if (closed || token.IsCancellationRequested) bitmap?.Dispose();
            else
            {
                if (bitmap != null) publish!(bitmap, bins);
                if (bins != null) publishHistogram?.Invoke(bins);
                if (scope != null) publishScope?.Invoke(scope);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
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
        Invalidate();
        if (running != null) await running;
        coverage?.Dispose();
        sample?.Dispose();
        sample = null;
    }
}
