using Composa.App.Dialogs;
using Avalonia.Controls;
using Composa.Filters;
using Composa.Model;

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
        rows.Children.Add(Ui.Combo(BlendModeExtensions.Groups.SelectMany(g => g).Where(b => b != BlendMode.PassThrough).ToArray(), filter.Blend, b => b.DisplayName(), b => { edited = edited with { Blend = b }; Preview(); }, 330));
        rows.Children.Add(Ui.SliderField("Opacity", filter.Opacity * 100, 0, 100, v => { edited = edited with { Opacity = v / 100 }; Preview(); }, 1, "0", 330, reset: 100));
        try
        {
            if (await new DialogWindow("Smart Filter Blending", rows).Ask(this) && edited != filter) { Preview(); target.Commit(); }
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
        var initial = existing?.Settings ?? new FilterSettings { Kind = kind, Radius = kind == FilterKind.HighPass ? 2 : 8, Seed = (uint)Random.Shared.Next() };
        target.Begin(existing == null ? "Add Smart Filter" : "Change Smart Filter");
        var queue = new FilterPreviewQueue((settings, current) =>
        {
            var filters = existing == null ? old.Append(new SmartFilter(id, settings)).ToArray() : old.Select(f => f.Id == id ? f with { Settings = settings } : f).ToArray();
            return target.PreviewSmartFiltersAsync(layer, filters, current);
        }, () => IsVisible && ReferenceEquals(session, target), filterRenderGate);
        async Task<bool> Preview(FilterSettings settings)
        {
            try { return await queue.Render(settings); }
            catch (Exception error) { if (ReferenceEquals(session, target) && target.IsInteracting) ShowProblem(error.Message); return false; }
        }
        try
        {
            FilterSettings? result;
            if (kind == FilterKind.CameraRaw)
            {
                var grade = await CameraRawDialog.Show(this, initial.CameraRaw, layer.FilterSource ?? layer.Pixels,
                    _ => { }, g => Preview(initial with { CameraRaw = g }), queue.Invalidate, g => initial with { CameraRaw = g });
                result = grade == null ? null : initial with { CameraRaw = grade };
            }
            else result = await AdjustmentDialogs.EditFilter(this, initial, value => { _ = Preview(value); },
                layer.FilterSource ?? layer.Pixels, queue.Invalidate);
            if (result == null || result.IsIdentity) { queue.Invalidate(); target.Cancel(); }
            else
            {
                var enabled = IsEnabled;
                IsEnabled = false;
                try { if (await Busy(() => Preview(result))) target.Commit(); else target.Cancel(); }
                finally { IsEnabled = enabled; }
            }
        }
        catch { queue.Invalidate(); target.Cancel(); throw; }
    }
}
