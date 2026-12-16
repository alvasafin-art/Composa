using Avalonia.Controls;
using Composa.App.Dialogs;
using Composa.Editing;
using Composa.Model;

namespace Composa.App;

public sealed partial class MainWindow
{
    private void EditMaskProperties(Layer layer)
    {
        if (layer.Mask == null || !SelectDetailLayer(layer)) return;
        session!.EditingMask = true;
        session.NotifyLayersChanged();
        RevealPropertyPane();
        propertiesView.Offset = default;
        canvas.Focus();
    }

    private void BuildMaskProperties(StackPanel body, EditorSession target, Layer layer)
    {
        body.Spacing = 4;
        var source = Ui.Label(layer.Name, Palette.Secondary, 12);
        source.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        source.Margin = new Avalonia.Thickness(0, 0, 0, 5);
        body.Children.Add(source);
        bool dragging = false;
        long? sample = null;
        void Change(double? density, double? feather)
        {
            if (session != target || target.ActiveLayer != layer || propertiesView.Content != body ||
                !target.IsEditingMask || target.IsEditingChannel || target.IsEditingSmartFilterMask ||
                target.IsInteracting || target.PixelsLocked(layer) || layer.Mask == null) return;
            var before = target.History.CurrentId;
            target.SetMaskProperties(layer, density ?? layer.MaskDensity, feather ?? layer.MaskFeather, dragging ? sample : null);
            if (target.History.CurrentId != before) sample = target.History.CurrentId;
        }
        var density = PanelParameter.Create("Density", layer.MaskDensity * 100, 0, 100,
            v => Change(v / 100, null), unit: "%", reset: 100);
        var feather = PanelParameter.Create("Feather", layer.MaskFeather, 0, 1000,
            v => Change(null, v), step: .1, format: "0.0", unit: " px", reset: 0, trackCeiling: 100);
        density.Name = "MaskDensity";
        feather.Name = "MaskFeather";
        foreach (var field in new[] { density, feather })
        {
            field.IsEnabled = !target.PixelsLocked(layer);
            field.ScrubStateChanged += active => { dragging = active; sample = null; };
            body.Children.Add(field);
        }
        refreshOptions += () =>
        {
            if (target.ActiveLayer != layer) { RebuildPropertyContent(); return; }
            source.Text = layer.Name;
            density.Value = layer.MaskDensity * 100;
            feather.Value = layer.MaskFeather;
        };
    }
}
