using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Composa.Filters;

namespace Composa.App.Dialogs;

internal sealed class CameraRawGradeControls : StackPanel
{
    private readonly CameraRawWheel[] values;

    internal CameraRawGradeControls(CameraRawGrading initial, Action<int, CameraRawWheel> changed)
    {
        values = initial.Wheels;
        Spacing = 4;
        var row = new UniformGrid { Columns = 3 };
        string[] choices = ["Three-Way", ..CameraRawGrading.Names];
        var pages = Ui.Combo(choices, choices[0], Locale.T, choice => ShowPage(Array.IndexOf(choices, choice)), double.NaN);
        pages.Height = PanelParameter.ControlHeight;
        Children.AddRange([pages, row]);
        ShowPage(0);

        void ShowPage(int page)
        {
            row.Children.Clear();
            row.Columns = page == 0 ? 3 : 1;
            if (page == 0)
            {
                for (var index = 0; index < 3; index++) row.Children.Add(BuildWheel(index));
            }
            else row.Children.Add(BuildWheel(page - 1));
        }

        Control BuildWheel(int index)
        {
            var name = Locale.T(CameraRawGrading.Names[index]);
            var title = Ui.Label(name, Palette.Secondary, 11);
            var readout = Ui.Label(string.Empty, Palette.Secondary, 10);
            title.HorizontalAlignment = readout.HorizontalAlignment = HorizontalAlignment.Center;
            double side = row.Columns == 3 ? 72 : 108;
            var disk = new CameraRawGradeWheel(values[index]) { Width = side, Height = side };
            AutomationProperties.SetName(disk, name);
            Locale.Tip(disk, "Drag to set hue and saturation. Double-click to reset this wheel.");
            var luminance = PanelParameter.Create("", values[index].Luminance, -100, 100,
                value => Set(values[index] with { Luminance = value }), labelWidth: 0, reset: 0);
            luminance.MaxWidth = 108;
            luminance.Margin = new Thickness(4, 0);
            var luminanceName = Locale.T("Brightness added by this wheel.");
            AutomationProperties.SetName(luminance, luminanceName);
            Locale.Tip(luminance, luminanceName);
            disk.Changed += (hue, saturation) => Set(values[index] with { Hue = hue, Saturation = saturation });
            UpdateReadout();
            return Ui.Column(3, title, new Viewbox { Child = disk, MaxWidth = side, MaxHeight = side, StretchDirection = StretchDirection.DownOnly },
                readout, luminance);

            void UpdateReadout() => readout.Text = string.Create(CultureInfo.CurrentCulture,
                $"{values[index].Hue:0}°  {values[index].Saturation:0}");
            void Set(CameraRawWheel value)
            {
                values[index] = value;
                UpdateReadout();
                changed(index, value);
            }
        }
    }
}

internal sealed class CameraRawGradeWheel : Control
{
    private static readonly IBrush Spectrum = new ConicGradientBrush
    {
        Center = RelativePoint.Center,
        Angle = 90,
        Opacity = 0.85,
        GradientStops = [..Enumerable.Range(0, 13).Select(i =>
            new GradientStop(new HsvColor(1, (360 - i * 30) % 360, 1, 1).ToRgb(), i / 12d))]
    };
    private double hue, saturation;
    internal event Action<double, double>? Changed;

    internal CameraRawGradeWheel(CameraRawWheel initial)
    {
        hue = initial.Hue;
        saturation = initial.Saturation;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Cross);
    }

    private double Radius => Math.Max(1, Math.Min(Bounds.Width, Bounds.Height) / 2 - 6);
    private Point Center => new(Bounds.Width / 2, Bounds.Height / 2);

    public override void Render(DrawingContext context)
    {
        context.DrawEllipse(Spectrum, new Pen(IsFocused ? Brushes.White : Palette.Secondary), Center, Radius + 5, Radius + 5);
        double angle = hue * Math.PI / 180, distance = saturation * Radius / 100;
        var handle = Center + new Vector(Math.Cos(angle) * distance, -Math.Sin(angle) * distance);
        context.DrawEllipse(Brushes.White, new Pen(Palette.Panel), handle, 4.5, 4.5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || ((Vector)(e.GetPosition(this) - Center)).Length > Radius + 6) return;
        Focus();
        if (e.ClickCount == 2) Set(0, 0);
        else
        {
            e.Pointer.Capture(this);
            SetFromPoint(e.GetPosition(this));
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer.Captured != this) return;
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer.Captured != this) return;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: Set(hue - 1, saturation); break;
            case Key.Right: Set(hue + 1, saturation); break;
            case Key.Up: Set(hue, saturation + 1); break;
            case Key.Down: Set(hue, saturation - 1); break;
            case Key.Delete or Key.Back: Set(0, 0); break;
            default: return;
        }
        e.Handled = true;
    }

    private void SetFromPoint(Point point)
    {
        var fromCenter = (Vector)(point - Center);
        Set(Math.Atan2(-fromCenter.Y, fromCenter.X) * 180 / Math.PI, fromCenter.Length / Radius * 100);
    }

    private void Set(double angle, double amount)
    {
        hue = (angle + 360) % 360;
        saturation = Math.Clamp(amount, 0, 100);
        Changed?.Invoke(hue, saturation);
        InvalidateVisual();
    }
}
