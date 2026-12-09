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
        var editing = false;
        CameraRawPreview cameraRawPreview = default;
        void BeginEdit()
        {
            target.Begin(existing == null ? "Add Smart Filter" : "Change Smart Filter");
            editing = true;
        }
        var queue = new FilterPreviewQueue((settings, current) =>
        {
            var filters = existing == null ? old.Append(new SmartFilter(id, settings)).ToArray() : old.Select(f => f.Id == id ? f with { Settings = settings } : f).ToArray();
            return target.PreviewSmartFiltersAsync(layer, filters, current,
                cameraRawPreview == default ? null : id, cameraRawPreview);
        }, () => IsVisible && ReferenceEquals(session, target), filterRenderGate);
        async Task<bool> Preview(FilterSettings settings, bool publishInFlight = false)
        {
            try { return await queue.Render(settings, publishInFlight); }
            catch (Exception error) { if (ReferenceEquals(session, target) && target.IsInteracting) ShowProblem(error.Message); return false; }
        }
        try
        {
            FilterSettings? result;
            if (kind == FilterKind.CameraRaw)
            {
                var source = existing == null ? layer.Pixels : layer.FilterSource ?? layer.Pixels;
                var preceding = existing == null ? [] : old.TakeWhile(f => f.Id != id).Where(f => f.Enabled && !f.Settings.IsIdentity).ToArray();
                var draftScale = preceding.Length == 0 ? 1 : FilterDraftPreview.ScaleToSide(source, 570);
                var mapping = target.TargetMatrix(layer);
                if (existing != null && layer.FilterSource != null)
                    mapping = SKMatrix.CreateTranslation(layer.FilterPaddingX, layer.FilterPaddingY).PostConcat(mapping);
                (SKBitmap? Pixels, SKMatrix DraftToSource) draft = (null, SKMatrix.Identity);
                if (preceding.Length != 0)
                {
                    var coversCanvas = target.SmartFilterSourceCoversCanvas(layer);
                    draft = await Task.Run(() =>
                    {
                        var reduced = FilterDraftPreview.Resize(source, source, 570);
                        float sx = (float)source.Width / reduced.Width, sy = (float)source.Height / reduced.Height;
                        var pixels = EditorSession.RenderSmartFilterDraftInput(reduced, preceding, draftScale, coversCanvas, out var margin);
                        var toSource = SKMatrix.CreateTranslation(-margin.X, -margin.Y).PostConcat(SKMatrix.CreateScale(sx, sy));
                        return (pixels, toSource);
                    });
                }
                using var prefix = draft.Pixels;
                if (!IsVisible || !ReferenceEquals(session, target) || target.Revision != revision ||
                    target.IsInteracting || target.Document.Find(layer.Id) != layer) return;
                BeginEdit();
                var grade = await CameraRawDialog.Show(this, initial.CameraRaw, prefix ?? source,
                    (g, view) => { cameraRawPreview = view; return Preview(initial with { CameraRaw = g }, publishInFlight: true); }, queue.Reset,
                    g => initial with { CameraRaw = g, CameraRawScale = initial.CameraRawScale * draftScale },
                    ShowCameraRawProperties, canvas, draft.DraftToSource.PostConcat(mapping));
                cameraRawPreview = default;
                result = grade == null ? null : initial with { CameraRaw = grade };
            }
            else
            {
                BeginEdit();
                result = await AdjustmentDialogs.EditFilter(this, initial, value => { _ = Preview(value, publishInFlight: true); },
                    changing: queue.Invalidate, allowNeutralNoise: existing != null, showProperties: (title, body) => ShowPropertiesEditor(title, body));
            }
            if (result == null || existing == null && result.IsIdentity) { queue.Invalidate(); target.Cancel(); }
            else
            {
                var enabled = IsEnabled;
                IsEnabled = false;
                try { if (await Busy(() => Preview(result))) target.Commit(); else target.Cancel(); }
                finally { IsEnabled = enabled; }
            }
        }
        catch { queue.Invalidate(); if (editing) target.Cancel(); throw; }
    }
}
