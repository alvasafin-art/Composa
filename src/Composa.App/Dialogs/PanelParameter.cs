using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;

namespace Composa.App.Dialogs;

internal static class PanelParameter
{
    internal static SliderField Create(string label, double value, double min, double max, Action<double> changed,
        double width, double labelWidth = 104, double step = 1, string format = "0", string unit = "",
        IReadOnlyList<Color>? track = null, double? reset = null, bool logarithmic = false, double? trackCeiling = null)
    {
        var field = new SliderField(label, value, min, max, step, format)
        {
            Width = width, Height = 23, AbsoluteTrack = true, PanelParameter = true, Unit = unit,
            PanelLabelWidth = labelWidth, Track = track, Reset = reset, Logarithmic = logarithmic, TrackCeiling = trackCeiling
        };
        field.Changed += changed;
        return field;
    }

    internal static Control Choice(string label, string first, string second, bool secondSelected, Action<bool> changed)
    {
        var group = Guid.NewGuid().ToString();
        RadioButton Option(string title, bool active, CornerRadius corners) => new()
        {
            Content = Locale.T(title), GroupName = group, IsChecked = active, MinHeight = 24, VerticalAlignment = VerticalAlignment.Center,
            Template = new FuncControlTemplate<RadioButton>((button, _) =>
            {
                var label = Ui.Label(Locale.T(title), size: 12);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Center;
                var segment = new Border { Child = label, CornerRadius = corners, Padding = new Thickness(12, 3) };
                void Sync()
                {
                    segment.Background = button.IsChecked == true ? Palette.Active : button.IsPointerOver ? Palette.Edge : Palette.Field;
                    label.Foreground = button.IsChecked == true ? Palette.OnActive : Palette.Foreground;
                }
                button.PropertyChanged += (_, e) =>
                {
                    if (e.Property == RadioButton.IsCheckedProperty || e.Property == InputElement.IsPointerOverProperty) Sync();
                };
                Sync();
                return segment;
            })
        };
        var left = Option(first, !secondSelected, new CornerRadius(4, 0, 0, 4));
        var right = Option(second, secondSelected, new CornerRadius(0, 4, 4, 0));
        left.IsCheckedChanged += (_, _) => { if (left.IsChecked == true) changed(false); };
        right.IsCheckedChanged += (_, _) => { if (right.IsChecked == true) changed(true); };
        var caption = Ui.Label(Locale.T(label));
        caption.VerticalAlignment = VerticalAlignment.Center;
        return Ui.Row(8, caption, Ui.Row(1, left, right));
    }
}
