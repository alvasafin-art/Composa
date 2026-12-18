using Composa.App.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private FilterApplication? activeFilter;
    private bool lastFilterSmart;
    private bool removingBackground;
    private bool CanRemoveBackground() => !removingBackground && session?.CanRemoveBackground == true;

    private async Task RunRemoveBackground()
    {
        if (!CanRemoveBackground() || session is not { } target) return;
        removingBackground = true;
        try
        {
            if (await ProgressWindow.Run(this, "Removing background…",
                    token => target.RemoveBackgroundAsync(token, () => session == target && sessions.Contains(target))))
            {
                lastFilter = FilterSettings.Defaults(FilterKind.RemoveBackground, 0);
                lastFilterSmart = false;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowProblem(error.Message); }
        finally { removingBackground = false; RefreshAiUi(); }
    }

    private async Task RepeatFilter()
    {
        if (lastFilter is not { } previous || session is not { } target) return;
        if (previous.Kind == FilterKind.RemoveBackground && !lastFilterSmart) { await RunRemoveBackground(); return; }
        if (!lastFilterSmart) { await RunFilter(previous.Kind, previous); return; }
        if (!target.CanSmartFilter || target.ActiveLayer is not { } layer) return;
        var revision = target.Revision;
        if (target.Selection != null && !await Prompts.Confirm(this, "Smart filter",
            "The filter will affect the entire layer, including pixels outside the selection.", "Continue")) return;
        if (session != target || target.ActiveLayer != layer || target.Revision != revision ||
            !target.CanSmartFilter || target.IsInteracting) return;
        try
        {
            target.Begin("Add Smart Filter");
            await using var draft = new CanvasFilterPreview(canvas, target.CreateSmartFilterDraft(layer, layer.SmartFilters, Guid.NewGuid()),
                () => target == session && target.IsInteracting && target.Revision == revision && target.ActiveLayer == layer,
                e => ShowProblem(e.Message));
            try
            {
                if (await draft.ApplyAsync(previous)) target.Commit();
                else draft.CancelIfCurrent();
            }
            catch { draft.CancelIfCurrent(); throw; }
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    private bool CanStartFilter() => session is { } s && (s.CanEditPixels || s.CanSmartFilter ||
        (s.ActiveLayer is { } layer && (layer.Shape != null || layer.Text != null) &&
         s.Document.SelectedLayerIds.Count == 1 && !s.PixelsLocked(layer) && !s.IsEditingChannel && !s.IsEditingMask));

    private async Task StartFilter(FilterKind kind, bool forceSmart = false)
    {
        if (session is not { } target || !CanStartFilter()) return;
        if (target.IsEditingText) target.FinishText();
        if (!forceSmart && target.CanEditPixels) { await Filter(kind); return; }
        var layer = target.ActiveLayer;
        if (layer == null) return;
        var revision = target.Revision;
        bool Current() => session == target && target.Revision == revision && target.ActiveLayer == layer && !target.IsInteracting;
        if (target.Selection != null && !await Prompts.Confirm(this, "Smart filter",
            "The filter will affect the entire layer, including pixels outside the selection.", "Continue")) return;
        if (!Current()) return;
        if (target.CanSmartFilter) { await SmartFilter(kind); return; }
        if (!await Prompts.Confirm(this, "Convert to Smart Object",
            "Edit the original text or shape inside the smart object. Canceling the filter also cancels conversion.",
            "Convert to Smart Object") || !Current() || !CanStartFilter()) return;
        try
        {
            var instance = target.BeginFilteredSmartObject();
            await EditSmartFilter(kind, instance, null, true);
        }
        catch (Exception error) { ShowProblem(error.Message); }
    }

    // Both paths share the same pending interaction. Switching discards only the rendered
    // preview, never the sliders, random seed, transform, or the original document.
    private sealed class FilterApplication : IAsyncDisposable
    {
        public EditorSession Owner { get; }
        public bool CanSwitch { get; }
        public bool Smart { get; private set; }
        private readonly CanvasFilterPreview pixels;
        private readonly Lazy<CanvasFilterPreview> editable;
        private CanvasFilterPreview Active => Smart ? editable.Value : pixels;
        private FilterSettings? latest;
        private CameraRawPreview view;
        private bool preparing;

        public FilterApplication(CanvasView canvas, EditorSession target, Func<bool> current, Action<Exception> error)
        {
            Owner = target;
            var layer = target.ActiveLayer;
            CanSwitch = layer != null && target.CanSmartFilter && target.Selection == null && !target.IsEditingChannel;
            pixels = new(canvas, target.CreateFilterDraft(), () => !Smart && current(), error);
            editable = new(() => new(canvas, target.CreateSmartFilterDraft(layer!, [], Guid.NewGuid()),
                () => Smart && current(), error));
        }

        public void Switch(bool smart)
        {
            if (!CanSwitch || preparing || Smart == smart) return;
            Active.Invalidate();
            Smart = smart;
            if (latest != null) _ = Active.Render(latest, view);
        }
        public Task<bool> Render(FilterSettings value, CameraRawPreview mode = default)
        {
            latest = value;
            view = mode;
            return Active.Render(value, mode);
        }
        public void Invalidate() => Active.Invalidate();
        public void CancelIfCurrent() => pixels.CancelIfCurrent();
        public bool HasPrepared(FilterSettings settings) => Active.HasPrepared(settings);
        public Task<bool> PrepareAsync(FilterSettings settings)
        {
            preparing = true;
            return Active.PrepareAsync(settings);
        }
        public Task<bool> ApplyAsync(FilterSettings settings) => Active.ApplyAsync(settings);
        public async ValueTask DisposeAsync()
        {
            try { await pixels.DisposeAsync(); }
            finally { if (editable.IsValueCreated) await editable.Value.DisposeAsync(); }
        }
    }
}
