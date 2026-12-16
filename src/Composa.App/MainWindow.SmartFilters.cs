using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private Task SmartFilter(FilterKind kind, Layer? chosen = null, SmartFilter? existing = null) =>
        EditSmartFilter(kind, chosen, existing, false);

    private async Task EditSmartFilter(FilterKind kind, Layer? chosen, SmartFilter? existing, bool converting)
    {
        var target = session!; var layer = chosen ?? target.ActiveLayer;
        if (layer?.Pixels == null || target.Document.Find(layer.Id) != layer || target.PixelsLocked(layer) ||
            existing != null && !layer.SmartFilters.Contains(existing)) return;
        var active = target.ActiveLayer;
        var old = layer.SmartFilters; var id = existing?.Id ?? Guid.NewGuid();
        var initial = existing?.Settings ?? FilterSettings.Defaults(kind, (uint)Random.Shared.Next());
        var revision = target.Revision;
        CanvasFilterPreview? draft = null;
        bool Current() => IsVisible && ReferenceEquals(session, target) && target.IsInteracting &&
            target.Revision == revision && target.Document.Find(layer.Id) == layer;
        CanvasFilterPreview BeginEdit()
        {
            if (!converting) target.Begin(existing == null ? "Add Smart Filter" : "Change Smart Filter");
            return draft = new CanvasFilterPreview(canvas, target.CreateSmartFilterDraft(layer, old, id), Current,
                error => { if (Current()) ShowProblem(error.Message); });
        }
        try
        {
            FilterSettings? result;
            if (kind == FilterKind.CameraRaw)
            {
                var source = layer.FilterSource ?? layer.Pixels;
                var preceding = old.TakeWhile(f => f.Id != id).Where(f => f.Enabled && !f.Settings.IsIdentity).ToArray();
                var draftScale = preceding.Length == 0 ? 1 : FilterDraftPreview.ScaleToSide(source, 570);
                var mapping = target.TargetMatrix(layer);
                if (layer.FilterSource != null)
                    mapping = SKMatrix.CreateTranslation(layer.FilterPaddingX, layer.FilterPaddingY).PostConcat(mapping);
                (SKBitmap? Pixels, SKMatrix DraftToSource) scopeInput = (null, SKMatrix.Identity);
                if (preceding.Length != 0)
                {
                    var coversCanvas = target.SmartFilterSourceCoversCanvas(layer);
                    scopeInput = await Task.Run(() =>
                    {
                        var reduced = FilterDraftPreview.Resize(source, source, 570);
                        float sx = (float)source.Width / reduced.Width, sy = (float)source.Height / reduced.Height;
                        var pixels = EditorSession.RenderSmartFilterDraftInput(reduced, preceding, draftScale, coversCanvas, out var margin);
                        var toSource = SKMatrix.CreateTranslation(-margin.X, -margin.Y).PostConcat(SKMatrix.CreateScale(sx, sy));
                        return (pixels, toSource);
                    });
                }
                using var prefix = scopeInput.Pixels;
                if (!IsVisible || !ReferenceEquals(session, target) || target.Revision != revision ||
                    target.IsInteracting || target.Document.Find(layer.Id) != layer || active != target.ActiveLayer) return;
                var preview = BeginEdit();
                var grade = await CameraRawDialog.Show(this, initial.CameraRaw, prefix ?? source,
                    (g, view) => preview.Render(initial with { CameraRaw = g }, view), preview.Invalidate,
                    g => initial with { CameraRaw = g, CameraRawScale = initial.CameraRawScale * draftScale },
                    (body, compare, scopes, prepare) => ShowFilterEditor(target, layer, "Camera Raw", body, prepare, compare, scopes, smart: true), canvas, scopeInput.DraftToSource.PostConcat(mapping),
                    g => existing == null && g.IsIdentity ? Task.FromResult(true) : preview.PrepareAsync(initial with { CameraRaw = g }));
                result = grade == null ? null : initial with { CameraRaw = grade };
            }
            else
            {
                var preview = BeginEdit();
                result = await AdjustmentDialogs.EditFilter(this, initial, value => { _ = preview.Render(value); },
                    changing: preview.Invalidate, allowNeutralNoise: existing != null,
                    showProperties: (title, body, prepare) => ShowFilterEditor(target, layer, title, body, prepare, smart: true),
                    prepare: settings => existing == null && settings.IsIdentity ? Task.FromResult(true) : preview.PrepareAsync(settings));
            }
            if (result != null && (existing != null || !result.IsIdentity) && Current() && await draft!.ApplyAsync(result))
            {
                target.Commit();
                lastFilterSmart = true;
                lastFilter = result;
            }
            else draft?.CancelIfCurrent();
        }
        catch
        {
            draft?.CancelIfCurrent();
            if (draft == null && converting && Current()) target.Cancel();
            throw;
        }
        finally { if (draft != null) await draft.DisposeAsync(); }
    }
}
