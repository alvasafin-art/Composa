using Avalonia.Controls;
using Avalonia.Layout;
using Composa.App.Controls;
using Composa.Editing;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private void BuildGradientProperties(StackPanel body, EditorSession target, Layer? layer)
    {
        SetPropertiesHeading("Gradient");
        var layerId = layer?.Id;
        Layer? CurrentLayer() => session == target && layerId != null && target.ActiveLayer?.Id == layerId ? target.ActiveLayer : null;
        var gradient = layer?.PlacedGradient;
        var syncing = false;
        GradientEditor? ramp = null;
        ramp = new GradientEditor(this, gradient?.Ramp ?? target.DefaultGradientRamp, value =>
        {
            if (session != target) return;
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
                target.ChangeGradientLayer(live, placed with { Ramp = value }, live.Opacity, merge: ramp!.MergeChange);
            else if (layerId == null) target.GradientRamp = value;
        }, inline: true, foregroundRamp: target.ForegroundGradient);
        var kind = Ui.Combo(new[] { "Linear", "Radial" }, (gradient?.Radial ?? target.GradientRadial) ? "Radial" : "Linear", Locale.T, value =>
        {
            if (syncing || session != target) return;
            bool radial = value == "Radial";
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
                target.ChangeGradientLayer(live, placed with { Radial = radial }, live.Opacity);
            else if (layerId == null) target.GradientRadial = radial;
        }, double.NaN);
        kind.HorizontalAlignment = HorizontalAlignment.Stretch;
        var scrubbingOpacity = false;
        var opacityChanged = false;
        var opacity = Ui.SliderField("Opacity", (layer?.Opacity ?? target.GradientOpacity) * 100, 0, 100, value =>
        {
            if (syncing || session != target) return;
            if (CurrentLayer() is { PlacedGradient: { } placed } live)
            {
                target.ChangeGradientLayer(live, placed, value / 100, merge: scrubbingOpacity && opacityChanged);
                opacityChanged = scrubbingOpacity;
            }
            else if (layerId == null) target.GradientOpacity = value / 100;
        });
        opacity.ScrubStateChanged += active => { scrubbingOpacity = active; opacityChanged = false; };
        opacity.Width = double.NaN;
        opacity.PanelParameter = true;
        opacity.Unit = "%";
        body.Children.Add(PaintLayout.Columns("*,*", 8, Ui.Label(Locale.T("Gradient type"), Palette.Secondary), kind));
        body.Children.Add(opacity);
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
