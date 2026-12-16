using Avalonia.Threading;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;

namespace Composa.App.Dialogs;

internal sealed class CanvasFilterPreview : IAsyncDisposable
{
    private readonly CanvasView canvas;
    private readonly EditorSession.FilterDraft draft;
    private readonly FilterPreviewQueue queue, exactQueue;
    private readonly Func<bool> current;
    private readonly Action<Exception> reportError;
    private readonly DispatcherTimer settle = new() { Interval = TimeSpan.FromMilliseconds(165) };
    private FilterPreviewRequest? latest;
    private Task? stopping;
    private Task<bool>? preparation;
    private FilterSettings? preparing;
    private readonly CancellationTokenSource applyCancellation = new();

    public CanvasFilterPreview(CanvasView canvas, EditorSession.FilterDraft draft, Func<bool> current, Action<Exception> reportError)
    {
        this.canvas = canvas;
        this.draft = draft;
        this.current = current;
        this.reportError = reportError;
        queue = new((request, valid, token) => draft.RenderAsync(request.Value, request.Mode, request.Visible, request.Zoom, valid, token, canvas.DisplayProfile), current);
        exactQueue = new((request, valid, token) => draft.RenderExactAsync(request.Value, request.Mode, valid, token, queue.Invalidate), current);
        settle.Tick += Refine;
        canvas.ViewChanged += ViewChanged;
    }

    public async Task<bool> Render(FilterSettings value, CameraRawPreview mode = default)
    {
        if (stopping != null) return false;
        var request = new FilterPreviewRequest(value, mode, canvas.VisibleDocumentRect, canvas.Zoom);
        bool gradeChanged = latest == null || latest.Value.Value != value || latest.Value.Mode != mode;
        // In one drag, present completed values in order. A different viewport or diagnostic invalidates that stream.
        bool sameView = latest is { } previous && previous.Visible == request.Visible &&
            previous.Zoom == request.Zoom && previous.Mode == mode;
        latest = request;
        if (gradeChanged)
        {
            CancelRefinement();
            settle.Start();
        }
        if (draft.IsShowingExact(value, mode)) return true;
        try { return await queue.Render(request, publishInFlight: sameView); }
        catch (Exception error) { reportError(error); return false; }
    }

    private async void Refine(object? sender, EventArgs e)
    {
        settle.Stop();
        if (stopping != null || latest is not { } request) return;
        try { await exactQueue.Render(request); }
        catch (Exception error) { reportError(error); }
    }

    private void CancelRefinement()
    {
        settle.Stop();
        draft.InvalidateExactFrame();
        exactQueue.Invalidate();
    }

    public void Invalidate()
    {
        latest = null;
        CancelRefinement();
        queue.Invalidate();
    }

    private void ViewChanged()
    {
        if (latest is not { } request || (request.Visible == canvas.VisibleDocumentRect && request.Zoom == canvas.Zoom)) return;
        draft.ViewChanged(canvas.VisibleDocumentRect);
        _ = Render(request.Value, request.Mode);
    }

    public void CancelIfCurrent() => draft.CancelIfCurrent();

    public bool HasPrepared(FilterSettings settings) => draft.HasExact(settings);

    public Task<bool> PrepareAsync(FilterSettings settings)
    {
        // Stop publishing interactive work. The final job has independent inputs and can run
        // while canceled workers finish their current native operation.
        _ = StopAsync();
        if (preparation == null || preparing != settings)
        {
            preparing = settings;
            preparation = PrepareAfter(preparation, settings);
        }
        return preparation;
    }

    private async Task<bool> PrepareAfter(Task<bool>? previous, FilterSettings settings)
    {
        if (previous != null)
            await ((Task)previous).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        return await draft.RenderExactAsync(settings, default, current, applyCancellation.Token, publish: false);
    }

    public async Task<bool> ApplyAsync(FilterSettings settings) =>
        current() && (draft.TryApplyExact(settings) ||
            await PrepareAsync(settings) && current() && draft.TryApplyExact(settings));

    public Task StopAsync()
    {
        if (stopping != null) return stopping;
        canvas.ViewChanged -= ViewChanged;
        settle.Stop();
        settle.Tick -= Refine;
        return stopping = Task.WhenAll(queue.StopAsync(), exactQueue.StopAsync());
    }

    public async ValueTask DisposeAsync()
    {
        applyCancellation.Cancel();
        try
        {
            await StopAsync();
            if (preparation != null)
                await ((Task)preparation).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (OperationCanceledException) when (applyCancellation.IsCancellationRequested) { }
        finally
        {
            draft.Dispose();
            applyCancellation.Dispose();
        }
    }
}
