using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App.Controls;

internal sealed class LayerOpacityField : Grid
{
    internal const double FieldHeight = 28;
    private readonly Slider slider = new()
    {
        Minimum = 0, Maximum = 100, Value = 100, MinHeight = 0, Height = FieldHeight, MinWidth = 0,
        VerticalAlignment = VerticalAlignment.Center, IsSnapToTickEnabled = true, TickFrequency = 1
    };
    private readonly NumericUpDown number = new()
    {
        Width = 36, Minimum = 0, Maximum = 100, Increment = 1, ShowButtonSpinner = false, ClipValueToMinMax = true,
        FormatString = "0", Padding = new Thickness(3, 0), VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock mixed = new()
    {
        Text = "—", IsHitTestVisible = false, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private bool updating;

    internal LayerOpacityField(string name)
    {
        Height = FieldHeight;
        ColumnDefinitions = new("*,Auto,Auto");
        ColumnSpacing = 3;
        number.Name = name;
        slider.Resources["SliderPreContentMargin"] = GridLength.Star;
        slider.Resources["SliderPostContentMargin"] = GridLength.Star;
        slider.Resources["SliderHorizontalHeight"] = FieldHeight;
        slider.Resources["SliderHorizontalThumbHeight"] = 9d;
        slider.Resources["SliderHorizontalThumbWidth"] = 9d;
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            slider.Resources["SliderTrackFill" + state] = Palette.Edge;
            slider.Resources["SliderTrackValueFill" + state] = Palette.Foreground;
            slider.Resources["SliderThumbBackground" + state] = Palette.Foreground;
        }
        number.Resources["TextControlBackground"] = Brushes.Transparent;
        foreach (var control in new Control[] { slider, number })
        {
            AutomationProperties.SetName(control, Locale.T("Layer Opacity"));
            Locale.Tip(control, "Layer Opacity");
        }

        Children.Add(slider);
        SetColumn(number, 1);
        Children.Add(number);
        SetColumn(mixed, 1);
        Children.Add(mixed);
        number.GotFocus += (_, _) => mixed.IsVisible = false;
        number.LostFocus += (_, _) => mixed.IsVisible = number.Value == null;
        var percent = Ui.Label("%", Palette.Secondary, 11);
        SetColumn(percent, 2);
        Children.Add(percent);
        number.Value = 100;

        slider.ValueChanged += (_, e) => Publish(e.NewValue);
        number.ValueChanged += (_, e) => { if (e.NewValue is { } value) Publish((double)value); };
        slider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) IsPointerEditing = true;
        }, RoutingStrategies.Tunnel);
        slider.AddHandler(PointerReleasedEvent, (_, _) => EndEdit(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        slider.PointerCaptureLost += (_, _) => EndEdit();
        slider.LostFocus += (_, _) => EndEdit();
    }

    internal bool IsPointerEditing { get; private set; }
    internal event Action<double>? Changed;
    internal event Action? EditEnded;

    internal double Value
    {
        get => slider.Value;
        set
        {
            updating = true;
            try
            {
                mixed.IsVisible = false;
                slider.Value = value;
                number.SetCurrentValue(NumericUpDown.ValueProperty, (decimal)Math.Round(slider.Value));
            }
            finally { updating = false; }
        }
    }

    internal void ShowMixed()
    {
        updating = true;
        try
        {
            mixed.IsVisible = !number.IsKeyboardFocusWithin;
            number.SetCurrentValue(NumericUpDown.ValueProperty, null);
        }
        finally { updating = false; }
    }

    private void Publish(double value)
    {
        if (updating) return;
        Value = Math.Round(value);
        Changed?.Invoke(Value);
    }

    private void EndEdit()
    {
        if (!IsPointerEditing) return;
        IsPointerEditing = false;
        EditEnded?.Invoke();
    }
}
