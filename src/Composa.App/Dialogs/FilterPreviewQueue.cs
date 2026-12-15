using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Dialogs;

internal readonly record struct FilterPreviewRequest(FilterSettings Value, CameraRawPreview Mode = default,
    SKRect Visible = default, double Zoom = 1);

/// <summary>Runs one viewport job at a time, replacing its queued input when another value arrives.</summary>
internal sealed class FilterPreviewQueue(Func<FilterPreviewRequest, Func<bool>, CancellationToken, Task<bool>> render,
    Func<bool> targetIsCurrent)
{
    private sealed record Request(FilterPreviewRequest Input, long Revision)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private long revision;
    private Request? pending;
    private CancellationTokenSource? activeCancellation;
    private Task? worker;

    public void Invalidate()
    {
        revision++;
        pending?.Completion.TrySetResult(false);
        pending = null;
        activeCancellation?.Cancel();
    }

    public Task<bool> Render(FilterPreviewRequest value, bool publishInFlight = false)
    {
        if (publishInFlight) pending?.Completion.TrySetResult(false);
        else Invalidate();
        var request = new Request(value, revision);
        pending = request;
        if (worker == null || worker.IsCompleted) worker = Drain();
        return request.Completion.Task;
    }

    public async Task StopAsync()
    {
        Invalidate();
        if (worker != null) await worker;
    }

    private async Task Drain()
    {
        while (pending is { } request)
        {
            pending = null;
            using var cancellation = new CancellationTokenSource();
            activeCancellation = cancellation;
            bool Current() => request.Revision == revision && targetIsCurrent();
            try
            {
                var rendered = Current() && await render(request.Input, Current, cancellation.Token);
                request.Completion.TrySetResult(rendered);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                request.Completion.TrySetResult(false);
            }
            catch (Exception error)
            {
                request.Completion.TrySetException(error);
            }
            finally { activeCancellation = null; }
        }
    }
}
