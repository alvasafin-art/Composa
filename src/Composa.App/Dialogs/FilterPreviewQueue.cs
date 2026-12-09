namespace Composa.App.Dialogs;

/// <summary>Serializes exact renders on behalf of a single dialog, skipping superseded values before they start.</summary>
internal sealed class FilterPreviewQueue(Func<Filters.FilterSettings, Func<bool>, Task<bool>> render, Func<bool> targetIsCurrent,
    SemaphoreSlim? renderGate = null)
{
    private sealed record Request(Filters.FilterSettings Value, long Revision)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private long revision;
    private Filters.FilterSettings? applied;
    private Request? pending;
    private bool active;

    public void Invalidate()
    {
        revision++;
        pending?.Completion.TrySetResult(false);
        pending = null;
    }

    public void Reset()
    {
        Invalidate();
        applied = null;
    }

    public Task<bool> Render(Filters.FilterSettings value, bool publishInFlight = false)
    {
        if (publishInFlight) pending?.Completion.TrySetResult(false);
        else Invalidate();
        var request = new Request(value, revision);
        pending = request;
        if (!active) _ = Drain();
        return request.Completion.Task;
    }

    private async Task Drain()
    {
        active = true;
        while (pending is { } request)
        {
            pending = null;
            bool Current() => request.Revision == revision && targetIsCurrent();
            try
            {
                if (renderGate != null) await renderGate.WaitAsync();
                bool rendered;
                try { rendered = Current() && (request.Value == applied || await render(request.Value, Current)); }
                finally { renderGate?.Release(); }
                if (rendered) applied = request.Value;
                request.Completion.TrySetResult(rendered);
            }
            catch (Exception error) { request.Completion.TrySetException(error); }
        }
        active = false;
    }
}
