using Avalonia.Controls;
using Avalonia.Layout;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public sealed partial class MainWindow
{
    private void PickGradientStop(EditorSession target, ColorSwatch anchor, SKColor initial,
        Action<SKColor> update, string? history)
    {
        if (!CanPickColor || session != target || target.IsInteracting) return;
        var edit = new ColorEdit(this, target, history);
        var picker = ColorPicker(target, initial);
        picker.Changed += value => edit.Preview(() => update(value));
        _ = ShowLocalColor(anchor, "Gradient stop", picker, picker.Set, edit, accept =>
        {
            // The tool's default ramp is outside the document's undo stack.
            if (!accept && history == null) update(initial);
        });
    }

    private void BuildGradientProperties(StackPanel body, EditorSession target, Layer? layer)
    {
        if (layer != null) SetPropertiesHeading("Gradient");
        var layerId = layer?.Id;
        Layer? CurrentLayer() => session == target && layerId != null && target.ActiveLayer?.Id == layerId ? target.ActiveLayer : null;
        var gradient = layer?.PlacedGradient;
        var syncing = false;
        GradientEditor? ramp = null;
        ramp = new GradientEditor(this, gradient?.Ramp ?? target.DefaultGradientRamp, value =>
        {
            if (session != target) return;
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
                target.ChangeGradientLayer(live, placed with { Ramp = value }, live.Opacity, preview: ramp!.PreviewingStop, merge: ramp.MergeChange);
            else if (layerId == null) target.GradientRamp = value;
        }, inline: true, foregroundRamp: target.ForegroundGradient);
        ramp.PickStop = (anchor, initial, apply) =>
        {
            if (layerId == null || CurrentLayer() != null)
                PickGradientStop(target, anchor, initial, apply, layerId == null ? null : "Gradient Properties");
        };
        var kind = Ui.Combo(new[] { "Linear", "Radial" }, (gradient?.Radial ?? target.GradientRadial) ? "Radial" : "Linear", Locale.T, value =>
        {
            if (syncing || session != target) return;
            bool radial = value == "Radial";
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
                target.ChangeGradientLayer(live, placed with { Radial = radial }, live.Opacity);
            else if (layerId == null) target.GradientRadial = radial;
        }, double.NaN);
        kind.HorizontalAlignment = HorizontalAlignment.Stretch;
        var opacityChanged = false;
        var opacity = new LayerOpacityField("GradientOpacity");
        opacity.Changed += value =>
        {
            if (syncing || session != target) return;
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
            {
                target.ChangeGradientLayer(live, placed, value / 100, merge: opacity.IsPointerEditing && opacityChanged);
                opacityChanged = opacity.IsPointerEditing;
            }
            else if (layerId == null) target.GradientOpacity = value / 100;
        };
        opacity.EditEnded += () => opacityChanged = false;
        body.Children.Add(PaintLayout.Columns("*,*", 8, Ui.Label(Locale.T("Gradient type"), Palette.Secondary), kind));
        body.Children.Add(PaintLayout.Columns("*,*", 8, Ui.Label(Locale.T("Opacity"), Palette.Secondary), opacity));
        ramp.Margin = new Avalonia.Thickness(0, 6, 0, 0);
        body.Children.Add(ramp);
        void Refresh()
        {
            if (syncing || session != target) return;
            var live = CurrentLayer();
            if (layerId != null && live?.PlacedGradient == null) return;
            syncing = true;
            var current = live?.PlacedGradient;
            kind.SelectedIndex = (current?.Radial ?? target.GradientRadial) ? 1 : 0;
            opacity.Value = (live?.Opacity ?? target.GradientOpacity) * 100;
            ramp.ShowRamp(current?.Ramp ?? target.DefaultGradientRamp);
            var enabled = live == null || !target.PixelsLocked(live);
            kind.IsEnabled = opacity.IsEnabled = ramp.IsEnabled = enabled;
            syncing = false;
        }
        refreshOptions += Refresh;
        if (layerId == null) syncGradientColors = Refresh;
        Refresh();
    }
}
