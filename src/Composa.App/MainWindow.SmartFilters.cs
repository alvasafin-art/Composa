using Composa.App.Dialogs;
using Avalonia.Controls;
using Composa.Editing;
using Composa.Filters;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private async Task SmartFilterBlending(Layer layer, SmartFilter filter)
    {
        var target = session!;
        if (target.IsInteracting || target.PixelsLocked(layer) || !layer.SmartFilters.Any(f => f.Id == filter.Id)) return;
        var original = layer.SmartFilters; var edited = filter;
        target.Begin("Smart Filter Blending");
        void Preview()
        {
            Busy(() => target.PreviewSmartFilters(layer, original.Select(f => f.Id == filter.Id ? edited : f).ToArray()));
        }
        var rows = new StackPanel { Spacing = 12 };
        rows.Children.Add(Ui.Label(FilterSettings.DisplayName(filter.Settings.Kind), Palette.Secondary));
        rows.Children.Add(PanelParameter.Labeled("Blend Mode", Ui.Combo(BlendModeExtensions.Groups.SelectMany(g => g).Where(b => b != BlendMode.PassThrough).ToArray(), filter.Blend, b => b.DisplayName(), b => { edited = edited with { Blend = b }; Preview(); }, double.NaN)));
        rows.Children.Add(PanelParameter.Create("Opacity", filter.Opacity * 100, 0, 100, v => { edited = edited with { Opacity = v / 100 }; Preview(); }, unit: "%", reset: 100));
        try
        {
            if (await ShowPropertiesEditor("Smart Filter Blending", rows) && edited != filter) { Preview(); target.Commit(); }
            else target.Cancel();
        }
        catch { target.Cancel(); throw; }
        target.NotifyLayersChanged();
    }

    private async Task SmartFilter(FilterKind kind, Layer? chosen = null, SmartFilter? existing = null)
    {
        var target = session!; var layer = chosen ?? target.ActiveLayer;
        if (layer?.Pixels == null || target.PixelsLocked(layer)) return;
        var old = layer.SmartFilters; var id = existing?.Id ?? Guid.NewGuid();
        var initial = existing?.Settings ?? FilterSettings.Defaults(kind, (uint)Random.Shared.Next());
        var revision = target.Revision;
        CanvasFilterPreview? draft = null;
        bool Current() => IsVisible && ReferenceEquals(session, target) && target.IsInteracting &&
            target.Revision == revision && target.Document.Find(layer.Id) == layer;
        CanvasFilterPreview BeginEdit()
        {
            target.Begin(existing == null ? "Add Smart Filter" : "Change Smart Filter");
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
                    target.IsInteracting || target.Document.Find(layer.Id) != layer) return;
                var preview = BeginEdit();
                var grade = await CameraRawDialog.Show(this, initial.CameraRaw, prefix ?? source,
                    (g, view) => preview.Render(initial with { CameraRaw = g }, view), preview.Invalidate,
                    g => initial with { CameraRaw = g, CameraRawScale = initial.CameraRawScale * draftScale },
                    ShowCameraRawProperties, canvas, scopeInput.DraftToSource.PostConcat(mapping));
                result = grade == null ? null : initial with { CameraRaw = grade };
            }
            else
            {
                var preview = BeginEdit();
                result = await AdjustmentDialogs.EditFilter(this, initial, value => { _ = preview.Render(value); },
                    changing: preview.Invalidate, allowNeutralNoise: existing != null, showProperties: (title, body) => ShowPropertiesEditor(title, body));
            }
            await draft!.StopAsync();
            if (result == null || existing == null && result.IsIdentity || !Current()) target.Cancel();
            else
            {
                var enabled = IsEnabled;
                IsEnabled = false;
                try
                {
                    var filters = existing == null ? old.Append(new SmartFilter(id, result)).ToArray()
                        : old.Select(f => f.Id == id ? f with { Settings = result } : f).ToArray();
                    if (await Busy(() => target.PreviewSmartFiltersAsync(layer, filters, Current))) target.Commit();
                    else target.Cancel();
                }
                finally { IsEnabled = enabled; }
            }
        }
        catch
        {
            if (draft != null) { await draft.StopAsync(); target.Cancel(); }
            throw;
        }
        finally { if (draft != null) await draft.DisposeAsync(); }
    }
}
