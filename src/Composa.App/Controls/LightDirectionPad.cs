using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Composa.App.Controls;

internal sealed class LightDirectionPad : Control
{
    private Vector direction;
    private Color color = Colors.White;
    internal event Action<Vector, bool>? Changed;
    internal bool Dragging { get; private set; }

    internal LightDirectionPad()
    {
        Width = Height = 92;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Cross);
        Avalonia.Automation.AutomationProperties.SetName(this, Locale.T("Light direction"));
        Locale.Tip(this, "Drag or use the arrow keys to change the light direction.");
    }

    internal void Sync(Vector value, Color tint)
    {
        if (value == direction && tint == color) return;
        direction = value;
        color = tint;
        InvalidateVisual();
    }

    private Point Center => new(Bounds.Width / 2, Bounds.Height / 2);
    private double Radius => Math.Max(1, Math.Min(Bounds.Width, Bounds.Height) / 2 - 9);

    public override void Render(DrawingContext context)
    {
        var center = Center;
        var radius = Radius;
        var rim = new Pen(IsFocused ? Palette.Accent : Palette.DialRim);
        var grid = new Pen(Palette.DialTick);
        context.DrawEllipse(Palette.DialFace, rim, center, radius + 6, radius + 6);
        context.DrawEllipse(null, grid, center, radius * .63, radius * .63);
        context.DrawLine(grid, center - new Vector(radius, 0), center + new Vector(radius, 0));
        context.DrawLine(grid, center - new Vector(0, radius), center + new Vector(0, radius));
        context.DrawEllipse(Palette.Secondary, null, center, 2, 2);
        context.DrawEllipse(new SolidColorBrush(color), new Pen(Brushes.White, 2), center + direction * radius, 6, 6);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty) InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        Dragging = true;
        e.Pointer.Capture(this);
        Submit((e.GetPosition(this) - Center) / Radius, true);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Dragging && e.Pointer.Captured == this) Submit((e.GetPosition(this) - Center) / Radius, true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!Dragging) return;
        Dragging = false;
        e.Pointer.Capture(null);
        Submit((e.GetPosition(this) - Center) / Radius, false);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!Dragging) return;
        Dragging = false;
        Submit(direction, false);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = e.Key switch
        {
            Key.Left => new Vector(-.04, 0), Key.Right => new Vector(.04, 0),
            Key.Up => new Vector(0, -.04), Key.Down => new Vector(0, .04), _ => default
        };
        if (step == default) return;
        Submit(direction + step, false);
        e.Handled = true;
    }

    private void Submit(Vector value, bool drag)
    {
        direction = value / Math.Max(1, value.Length);
        InvalidateVisual();
        Changed?.Invoke(direction, drag);
    }
}
