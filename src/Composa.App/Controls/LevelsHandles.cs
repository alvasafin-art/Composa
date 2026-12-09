using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Composa.Filters;

namespace Composa.App.Controls;

internal sealed class LevelsHandles : Control
{
    internal const double Inset = 7;
    private readonly bool output;
    private LevelsRange range;
    private int selected = -1;
    private bool dragging;
    internal event Action<LevelsRange>? Changed;
    internal LevelsRange Range
    {
        get => range;
        set { range = value; InvalidateVisual(); }
    }

    internal LevelsHandles(LevelsRange range, bool output)
    {
        this.range = range;
        this.output = output;
        Height = 20;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        Avalonia.Automation.AutomationProperties.SetName(this, Locale.T(output ? "Output levels" : "Input levels"));
    }

    private double Track => Math.Max(1, Bounds.Width - 2 * Inset);
    private double Midpoint => range.InputBlack + (range.InputWhite - range.InputBlack) * Math.Pow(.5, range.Gamma);
    private double[] Values() => output ? [range.OutputBlack, range.OutputWhite] : [range.InputBlack, Midpoint, range.InputWhite];

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var values = Values();
        for (var i = 0; i < values.Length; i++)
        {
            var x = Inset + values[i] / 255 * Track;
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(new Point(x, 3), true);
                path.LineTo(new Point(x + 5, 12));
                path.LineTo(new Point(x - 5, 12));
                path.EndFigure(true);
            }
            var fill = i == 0 ? Brushes.Black : i == values.Length - 1 ? Brushes.White : Brushes.Gray;
            context.DrawGeometry(fill, new Pen(i == selected && IsFocused ? Palette.Accent : Palette.Secondary, 1), shape);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var value = At(e.GetPosition(this).X);
        var values = Values();
        selected = Enumerable.Range(0, values.Length).MinBy(i => Math.Abs(values[i] - value));
        Focus();
        dragging = true;
        e.Pointer.Capture(this);
        Move(value);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragging && e.Pointer.Captured == this) Move(At(e.GetPosition(this).X));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!dragging) return;
        dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        dragging = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var values = Values();
        if (e.Key is Key.Up or Key.Down)
        {
            selected = (selected + (e.Key == Key.Up ? values.Length - 1 : 1) + values.Length) % values.Length;
            InvalidateVisual();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            if (selected < 0) selected = 0;
            var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
            Move(values[selected] + (e.Key == Key.Right ? step : -step));
            e.Handled = true;
        }
    }

    private double At(double x) => Math.Clamp((x - Inset) / Track * 255, 0, 255);

    private void Move(double value)
    {
        var rounded = Math.Clamp(Math.Round(value), 0, 255);
        Range = output
            ? selected == 0 ? range with { OutputBlack = rounded } : range with { OutputWhite = rounded }
            : selected switch
            {
                0 => range with { InputBlack = Math.Min(rounded, Math.Max(0, range.InputWhite - 2)) },
                1 => range with { Gamma = Math.Round(Math.Clamp(Math.Log(Math.Clamp((value - range.InputBlack) / Math.Max(1, range.InputWhite - range.InputBlack), .001, .999)) / Math.Log(.5), .1, 9.99), 2) },
                _ => range with { InputWhite = Math.Max(rounded, Math.Min(255, range.InputBlack + 2)) }
            };
        Changed?.Invoke(range);
    }
}
