using Composa.App.Controls;
using Composa.Editing;
using Composa.Filters;

namespace Composa.App.Dialogs;

internal sealed class CanvasFilterPreview : IAsyncDisposable
{
    private readonly CanvasView canvas;
    private readonly EditorSession.FilterDraft draft;
    private readonly FilterPreviewQueue queue;
    private readonly Action<Exception> reportError;
    private FilterPreviewRequest? latest;
    private bool stopped;

    public CanvasFilterPreview(CanvasView canvas, EditorSession.FilterDraft draft, Func<bool> current, Action<Exception> reportError)
    {
        this.canvas = canvas;
        this.draft = draft;
        this.reportError = reportError;
        queue = new((request, valid, token) => draft.RenderAsync(request.Value, request.Mode, request.Visible, request.Zoom, valid, token), current);
        canvas.ViewChanged += ViewChanged;
    }

    public async Task<bool> Render(FilterSettings value, CameraRawPreview mode = default)
    {
        if (stopped) return false;
        var request = new FilterPreviewRequest(value, mode, canvas.VisibleDocumentRect, canvas.Zoom);
        // In one drag, present completed values in order. A different viewport or diagnostic invalidates that stream.
        bool sameView = latest is { } previous && previous.Visible == request.Visible &&
            previous.Zoom == request.Zoom && previous.Mode == mode;
        latest = request;
        try { return await queue.Render(request, publishInFlight: sameView); }
        catch (Exception error) { reportError(error); return false; }
    }

    public void Invalidate()
    {
        latest = null;
        queue.Invalidate();
    }

    private void ViewChanged()
    {
        if (latest is not { } request || (request.Visible == canvas.VisibleDocumentRect && request.Zoom == canvas.Zoom)) return;
        draft.ViewChanged(canvas.VisibleDocumentRect);
        _ = Render(request.Value, request.Mode);
    }

    public async Task StopAsync()
    {
        if (stopped) return;
        stopped = true;
        canvas.ViewChanged -= ViewChanged;
        await queue.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        draft.Dispose();
    }
}
