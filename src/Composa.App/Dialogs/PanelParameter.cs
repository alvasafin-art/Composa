using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.App.Controls;

namespace Composa.App.Dialogs;

internal static class PanelParameter
{
    internal const double Width = 332;
    internal const double LabelWidth = 108;
    internal const double ControlHeight = 28;

    internal static SliderField Create(string label, double value, double min, double max, Action<double> changed,
        double width = double.NaN, double labelWidth = LabelWidth, double step = 1, string format = "0", string unit = "",
        IReadOnlyList<Color>? track = null, double? reset = null, bool logarithmic = false, double? trackCeiling = null, bool legacy = false)
    {
        var field = new SliderField(label, value, min, max, step, format)
        {
            Width = width, Height = legacy ? 23 : ControlHeight, AbsoluteTrack = true, PanelParameter = legacy, Unit = unit,
            PanelLabelWidth = labelWidth, Track = track, Reset = reset, Logarithmic = logarithmic, TrackCeiling = trackCeiling
        };
        field.Changed += changed;
        AutomationProperties.SetName(field, Locale.T(label));
        return field;
    }

    internal static Control Choice(string label, string first, string second, bool secondSelected, Action<bool> changed)
    {
        var group = Guid.NewGuid().ToString();
        var left = new RadioButton { Content = Locale.T(first), GroupName = group, IsChecked = !secondSelected };
        var right = new RadioButton { Content = Locale.T(second), GroupName = group, IsChecked = secondSelected };
        left.IsCheckedChanged += (_, _) => { if (left.IsChecked == true) changed(false); };
        right.IsCheckedChanged += (_, _) => { if (right.IsChecked == true) changed(true); };
        return Labeled(label, Segments(left, right));
    }

    internal static Grid Segments(RadioButton left, RadioButton right)
    {
        var segments = Ui.Segments(left, right);
        left.Padding = new Thickness(8, 4, 6, 4);
        right.Padding = new Thickness(6, 4, 8, 4);
        return segments;
    }

    internal static Grid Labeled(string label, Control control)
    {
        var caption = PaintLayout.Caption(Locale.T(label));
        caption.Margin = new Thickness(2, 0, 0, 0);
        if (control is ComboBox combo)
        {
            combo.MinWidth = 0;
            combo.MinHeight = 0;
            combo.Height = ControlHeight;
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
            combo.VerticalContentAlignment = VerticalAlignment.Center;
        }
        return PaintLayout.Columns($"{LabelWidth - 8},*", 8, caption, control);
    }
}
