using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App.Controls;

/// <summary>
/// A numeric field whose fill is the slider, as in Krita and Affinity Photo: drag anywhere on it to change the value, hold Alt while
/// dragging for ten times finer steps, double-click to type an exact value, and step by one with the scroll wheel or the arrow keys.
/// Label and value are drawn inside the box, so a row of them stays on one centre line. Setting <see cref="Value"/> from code
/// redraws without raising <see cref="Changed"/>; only the user's input does. A <see cref="Track"/> paints the colors the value
/// moves through along the box, and a <see cref="Reset"/> value adds a button on the left while the editor is open that puts the
/// value back to it.
/// </summary>
public sealed class SliderField : Control
{
    public const double DefaultHeight = 26;
    /// <summary>Pointer travel before a press counts as a drag, so the first click of a double-click leaves the value alone.</summary>
    public const double DragThreshold = 3;
    /// <summary>How much slower the value moves under the pointer while Alt is held.</summary>
    public const double FineScale = 0.1;
    /// <summary>For positive ranges spanning several orders of magnitude, such as zoom. Typing and key steps stay in the displayed units.</summary>
    public bool Logarithmic { get; init; }

    private static readonly IBrush FillBrush = Palette.SliderFill;
    private static readonly IPen FocusPen = new Pen(Palette.Accent);
    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.Parse("#6A6A6A")));
    private static readonly IBrush TextShadowBrush = new SolidColorBrush(Color.Parse("#B0000000"));
    /// <summary>How much of the track shows beyond the value, and how much up to it.</summary>
    private const double TrackRestOpacity = 0.3, TrackFillOpacity = 0.85;
    private const double ResetWidth = 48, ResetMargin = 3;

    private TextBox? editor;
    private Border? resetButton;
    private IReadOnlyList<Color>? track;
    private LinearGradientBrush? trackBrush;
    private double? reset;
    private readonly string label;
    private readonly double min, max, step;
    private readonly string format;
    private double value;
    private bool hovered, pressed, dragging, editing, lastPressDragged;
    private Point pressAt;
    private double dragStart, dragTravel, lastX;

    /// <summary>Raised for every value the user sets, already rounded to <paramref name="step"/> and clamped.</summary>
    public event Action<double>? Changed;
    internal event Action<bool>? ScrubStateChanged;

    public SliderField(string label, double value, double min, double max, double step = 1, string format = "0")
    {
        this.label = label;
        this.min = min; this.max = max; this.step = step; this.format = format;
        this.value = Snap(value);
        Height = DefaultHeight;
        Width = 120;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        VerticalAlignment = VerticalAlignment.Center;
        Locale.Tip(this, BuildTip());
        ToolTip.SetShowDelay(this, 450);
    }

    public string Label => label;
    internal bool ThinTrack { get; set; }
    internal string Unit { get; set; } = "";
    internal bool PanelParameter { get; set; }
    internal double? PanelLabelWidth { get; set; }
    internal double? TrackCeiling { get; set; }
    private const double NumberWidth = 57;
    private double TrackLeft => Math.Min(PanelLabelWidth ?? 116, Bounds.Width * .46);
    private double TrackRight => Math.Max(TrackLeft + 1, Bounds.Width - NumberWidth - 8);

    private Control? labelIcon;
    internal void UseIcon(Icons.Icon icon)
    {
        if (labelIcon != null) VisualChildren.Remove(labelIcon);
        labelIcon = Icons.Create(icon, 16, Palette.Secondary);
        labelIcon.IsHitTestVisible = false;
        VisualChildren.Add(labelIcon);
        Avalonia.Automation.AutomationProperties.SetName(this, Locale.T(label));
        Locale.Tip(this, Ui.Column(4, Ui.Label(Locale.T(label)), BuildTip()));
        InvalidateMeasure();
    }

    /// <summary>Linear drag sensitivity for fields whose typed range exceeds a useful drag distance.</summary>
    public double? DragUnitsPerPixel { get; set; }
    public double Minimum => min;
    public double Maximum => max;
    public double Step => step;
    public bool IsEditing => editing;

    /// <summary>The colors along the box, left to right, when the value is a color or moves one; null keeps the plain fill.</summary>
    public IReadOnlyList<Color>? Track
    {
        get => track;
        set
        {
            track = value;
            trackBrush = null;
            if (value is { Count: > 0 })
            {
                trackBrush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative) };
                for (var i = 0; i < value.Count; i++) trackBrush.GradientStops.Add(new GradientStop(value[i], value.Count == 1 ? 0 : (double)i / (value.Count - 1)));
            }
            InvalidateVisual();
        }
    }

    /// <summary>The value a reset puts back, usually the one that changes nothing. Null leaves the editor without a Reset button.</summary>
    public double? Reset
    {
        get => reset;
        set
        {
            if (reset == value) return;
            reset = value;
            Locale.Tip(this, BuildTip());
            if (editing) UpdateResetButton();
        }
    }

    /// <summary>True while the editor is open with its Reset button showing.</summary>
    public bool IsResetVisible => resetButton?.IsVisible == true;

    /// <summary>The current value. Setting it from code updates the drawing and any open editor without raising <see cref="Changed"/>.</summary>
    public double Value
    {
        get => value;
        set
        {
            var snapped = Snap(value);
            if (snapped == this.value) return;
            this.value = snapped;
            if (editing) editor!.Text = Text;
            InvalidateVisual();
        }
    }

    private string Text => value.ToString(format, System.Globalization.CultureInfo.CurrentCulture);

    private double Snap(double v) => Math.Clamp(Math.Round(v / step) * step, min, max);

    private void SetFromUser(double v)
    {
        var snapped = Snap(v);
        if (snapped == value) return;
        value = snapped;
        InvalidateVisual();
        Changed?.Invoke(value);
    }

    /// <summary>Moves the value by whole steps, as the wheel and the arrow keys do.</summary>
    public void Nudge(int steps) => SetFromUser(value + steps * step);

    private Control BuildTip() => new ContentControl
    {
        Template = new FuncControlTemplate<ContentControl>((_, _) => BuildTipGrid())
    };

    private Control BuildTipGrid()
    {
        var unit = step.ToString(format == "0" && step != Math.Floor(step) ? "0.##" : format, System.Globalization.CultureInfo.CurrentCulture);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto"), ColumnSpacing = 10, RowSpacing = 2 };
        void Row(int row, string what, string how)
        {
            var w = new TextBlock { Text = Locale.Message(what), Foreground = Palette.Secondary };
            var h = new TextBlock { Text = Locale.T(how) };
            Grid.SetRow(w, row); Grid.SetColumn(w, 0); Grid.SetRow(h, row); Grid.SetColumn(h, 1);
            grid.Children.Add(w); grid.Children.Add(h);
        }
        Row(0, "Change", "Drag left or right");
        Row(1, "Fine steps", "Hold Alt while dragging");
        Row(2, "Exact value", ThinTrack ? "Click the value to type" : "Double-click to type");
        Row(3, $"Step by {unit}", "Arrow keys or scroll wheel");
        if (reset != null) Row(4, "Reset", "Double-click, then Reset");
        return grid;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        labelIcon?.Measure(availableSize);
        editor?.Measure(availableSize);
        resetButton?.Measure(availableSize);
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, double.IsFinite(availableSize.Height) ? availableSize.Height : DefaultHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The Reset button takes the left of the box while it shows; the editor has the rest.
        var left = ThinTrack ? Math.Max(0, finalSize.Width - NumberWidth) : IsResetVisible ? ResetWidth + ResetMargin * 2 : 0;
        resetButton?.Arrange(new Rect(ResetMargin, ResetMargin, ResetWidth, Math.Max(0, finalSize.Height - ResetMargin * 2)));
        labelIcon?.Arrange(new Rect(8, (finalSize.Height - 16) / 2, 16, 16));
        editor?.Arrange(new Rect(left, 0, Math.Max(0, finalSize.Width - left), finalSize.Height));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty || change.Property == IsEnabledProperty) InvalidateVisual();
    }

    // ---- Drawing -----------------------------------------------------------------------------------------------------

    public override void Render(DrawingContext context)
    {
        if (ThinTrack) { RenderThinTrack(context); return; }
        var bounds = new Rect(Bounds.Size);
        var radius = 4.0;
        var outline = bounds.Deflate(0.5);
        context.DrawRectangle(Palette.Field, null, outline, radius, radius);
        if (!editing)
        {
            var fraction = max > min ? Logarithmic && min > 0 ? Math.Log(value / min) / Math.Log(max / min) : (value - min) / (max - min) : 0;
            var fillWidth = Math.Round(bounds.Width * Math.Clamp(fraction, 0, 1));
            using (context.PushClip(new RoundedRect(outline, radius)))
            {
                if (trackBrush != null)
                {
                    // The whole track shows dimly so the colors ahead of the value can be read; up to the value it is bright.
                    using (context.PushOpacity(TrackRestOpacity))
                        context.DrawRectangle(trackBrush, null, bounds);
                    if (fillWidth > 0)
                        using (context.PushClip(new Rect(0, 0, fillWidth, bounds.Height)))
                        using (context.PushOpacity(TrackFillOpacity))
                            context.DrawRectangle(trackBrush, null, bounds);
                }
                else if (fillWidth > 0)
                    context.DrawRectangle(FillBrush, null, new Rect(0, 0, fillWidth, bounds.Height));
            }
            var fontSize = TextElement.GetFontSize(this);
            var typeface = new Typeface(TextElement.GetFontFamily(this));
            var opacity = IsEnabled ? 1.0 : 0.45;
            using (context.PushOpacity(opacity))
            {
                var name = new FormattedText(Locale.T(label), System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, Palette.Secondary);
                var number = new FormattedText(Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, Palette.Foreground);
                var namePoint = new Point(8, (bounds.Height - name.Height) / 2);
                var numberPoint = new Point(bounds.Width - 8 - number.Width, (bounds.Height - number.Height) / 2);
                if (trackBrush != null)
                {
                    // A bright track would swallow the text; a shadow under it keeps it readable on every color.
                    var shadowName = new FormattedText(Locale.T(label), System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, TextShadowBrush);
                    var shadowNumber = new FormattedText(Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, TextShadowBrush);
                    if (labelIcon == null) context.DrawText(shadowName, namePoint + new Vector(0, 1));
                    context.DrawText(shadowNumber, numberPoint + new Vector(0, 1));
                }
                if (labelIcon == null) context.DrawText(name, namePoint);
                context.DrawText(number, numberPoint);
            }
        }
        if (dragging || editing || IsFocused || hovered)
            context.DrawRectangle(null, dragging || editing || IsFocused ? FocusPen : HoverPen, outline, radius, radius);
    }

    private void RenderThinTrack(DrawingContext context)
    {
        var middle = Bounds.Height / 2;
        var span = TrackRight - TrackLeft;
        var ceiling = TrackCeiling ?? max;
        double X(double n) => TrackLeft + span * Math.Clamp(
            Logarithmic && min > 0 ? Math.Log(Math.Max(min, n) / min) / Math.Log(ceiling / min)
                : (n - min) / Math.Max(ceiling - min, double.Epsilon), 0, 1);
        var x = X(value);
        var origin = min < 0 && max > 0 ? X(0) : TrackLeft;
        using var opacity = context.PushOpacity(IsEnabled ? 1 : .45);
        var trackBounds = new Rect(TrackLeft, middle - 1.5, span, 3);
        context.DrawRectangle(PanelParameter && trackBrush != null ? trackBrush : Palette.Edge, null, trackBounds, 1.5, 1.5);
        if (!PanelParameter || trackBrush == null)
            context.DrawRectangle(Palette.Foreground, null, new Rect(Math.Min(x, origin), middle - 1, Math.Abs(x - origin), 2), 1, 1);
        context.DrawEllipse(Palette.Foreground, null, new Point(x, middle), 5, 5);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var labelText = new FormattedText(Locale.T(label), culture, FlowDirection.LeftToRight, new Typeface(TextElement.GetFontFamily(this)),
            PanelParameter ? 12 : 11, PanelParameter ? Palette.Foreground : Palette.Secondary)
        {
            MaxTextWidth = Math.Max(1, TrackLeft - 8)
        };
        context.DrawText(labelText, new Point(0, middle - labelText.Height / 2));
        if (!editing)
        {
            var number = new FormattedText(Text + Unit, culture, FlowDirection.LeftToRight, new Typeface("monospace"), 12, Palette.Foreground);
            if (PanelParameter)
                context.DrawRectangle(Palette.Field, null, new Rect(Bounds.Width - NumberWidth, 2, NumberWidth, Bounds.Height - 4), 3, 3);
            context.DrawText(number, new Point(Bounds.Width - number.Width - (PanelParameter ? 5 : 2), middle - number.Height / 2));
        }
        if (IsFocused && !editing) context.DrawRectangle(null, FocusPen, new Rect(Bounds.Size).Deflate(1), 4, 4);
    }

    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); hovered = true; InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); hovered = false; InvalidateVisual(); }

    // ---- Pointer -----------------------------------------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (editing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (ThinTrack && e.GetPosition(this).X >= Bounds.Width - NumberWidth) { BeginEdit(); e.Handled = true; return; }
        // Avalonia counts a press soon after another at the same spot as a double-click even when the first one dragged;
        // two quick drags in a row must stay drags, so only a press after a plain click opens the editor.
        if (e.ClickCount >= 2 && !lastPressDragged) { BeginEdit(); e.Handled = true; return; }
        ToolTip.SetIsOpen(this, false);
        Focus();
        pressAt = e.GetPosition(this);
        lastX = pressAt.X;
        dragStart = value;
        dragTravel = 0;
        pressed = true;
        dragging = false;
        e.Pointer.Capture(this);
        if (ThinTrack && pressAt.X >= TrackLeft && pressAt.X <= TrackRight)
        {
            dragging = true;
            ScrubStateChanged?.Invoke(true);
            var fraction = (pressAt.X - TrackLeft) / (TrackRight - TrackLeft);
            var ceiling = TrackCeiling ?? max;
            SetFromUser(Logarithmic && min > 0 ? min * Math.Pow(ceiling / min, fraction) : min + (ceiling - min) * fraction);
            dragStart = value;
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (editing || !pressed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (UpdateDrag(e.GetPosition(this), e.KeyModifiers)) e.Handled = true;
    }

    private bool UpdateDrag(Point position, KeyModifiers modifiers)
    {
        if (!dragging)
        {
            if (Math.Abs(position.X - pressAt.X) < DragThreshold) return false;
            dragging = true;
            ScrubStateChanged?.Invoke(true);
            lastX = pressAt.X;
            InvalidateVisual();
        }
        var logarithmic = Logarithmic && min > 0 && max > min;
        bool onTrack = ThinTrack && pressAt.X >= TrackLeft && pressAt.X <= TrackRight;
        var ceiling = onTrack ? TrackCeiling ?? max : max;
        var unitsPerPixel = DragUnitsPerPixel ?? ((logarithmic ? 1 : ceiling - min) / Math.Max(1, ThinTrack ? TrackRight - TrackLeft : Bounds.Width));
        var scale = modifiers.HasFlag(KeyModifiers.Alt) ? FineScale : 1;
        dragTravel += (position.X - lastX) * unitsPerPixel * scale;
        lastX = position.X;
        var next = logarithmic ? dragStart * Math.Pow(ceiling / min, dragTravel) : dragStart + dragTravel;
        SetFromUser(onTrack ? Math.Min(ceiling, next) : next);
        return true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!pressed) return;
        if (e.InitialPressMouseButton == MouseButton.Left) UpdateDrag(e.GetPosition(this), e.KeyModifiers);
        EndPress();
        if (Equals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndPress();
    }

    private void EndPress()
    {
        if (!pressed) return;
        pressed = false;
        lastPressDragged = dragging;
        if (dragging)
        {
            dragging = false;
            ScrubStateChanged?.Invoke(false);
            InvalidateVisual();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (editing || (!IsFocused && this.GetVisualAncestors().OfType<ScrollViewer>().Any(s => s.Extent.Height > s.Viewport.Height))) return;
        var delta = e.Delta.Y != 0 ? e.Delta.Y : -e.Delta.X;
        if (delta == 0) return;
        Nudge(delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    // ---- Keyboard ----------------------------------------------------------------------------------------------------

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (editing || e.Handled) return;
        switch (e.Key)
        {
            case Key.Up or Key.Right: Nudge(1); e.Handled = true; break;
            case Key.Down or Key.Left: Nudge(-1); e.Handled = true; break;
            case Key.Home: SetFromUser(min); e.Handled = true; break;
            case Key.End: SetFromUser(max); e.Handled = true; break;
            case Key.Enter or Key.F2: BeginEdit(); e.Handled = true; break;
        }
    }

    // ---- Typing ------------------------------------------------------------------------------------------------------

    /// <summary>Shows the text editor over the field with the value selected, as a double-click does.</summary>
    public void BeginEdit()
    {
        if (editing) return;
        editor ??= CreateEditor();
        editing = true;
        if (labelIcon != null) labelIcon.IsVisible = false;
        ToolTip.SetIsOpen(this, false);
        editor.Text = Text;
        editor.IsVisible = true;
        UpdateResetButton();
        editor.Focus();
        editor.SelectAll();
        InvalidateVisual();
    }

    private TextBox CreateEditor()
    {
        var box = new TextBox
        {
            IsVisible = false, TextAlignment = TextAlignment.Right, MinHeight = 0, Padding = new Thickness(6, 0), FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(4)
        };
        box.KeyDown += OnEditorKeyDown;
        box.LostFocus += (_, _) => { if (editing) CommitEdit(); };
        VisualChildren.Add(box);
        LogicalChildren.Add(box);
        return box;
    }

    private void UpdateResetButton()
    {
        if (reset != null) resetButton ??= CreateResetButton();
        if (resetButton != null) resetButton.IsVisible = reset != null;
        InvalidateArrange();
    }

    private Border CreateResetButton()
    {
        var text = new TextBlock { Text = Locale.T("Reset"), FontSize = 11.5, Foreground = Palette.Secondary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // Pressing Reset keeps focus in the editor until the button closes it.
        var button = new Border { Background = Palette.PanelRaised, CornerRadius = new CornerRadius(3), Child = text, Cursor = new Cursor(StandardCursorType.Hand), Focusable = false };
        button.PointerEntered += (_, _) => text.Foreground = Palette.Foreground;
        button.PointerExited += (_, _) => text.Foreground = Palette.Secondary;
        button.PointerPressed += OnResetPressed;
        VisualChildren.Add(button);
        LogicalChildren.Add(button);
        return button;
    }

    private void OnResetPressed(object? sender, PointerPressedEventArgs e)
    {
        // The press has already moved focus to the field, which closed the editor: reset all the same.
        if (reset is not { } target || !e.GetCurrentPoint(resetButton).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (editing) EndEdit();
        SetFromUser(target);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitEdit(); e.Handled = true; }
        else if (e.Key == Key.Escape) { CancelEdit(); e.Handled = true; }
    }

    private void CommitEdit()
    {
        if (!editing) return;
        var typed = double.TryParse(editor!.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var parsed)
            || double.TryParse(editor.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed);
        EndEdit();
        if (typed) SetFromUser(parsed);
    }

    private void CancelEdit()
    {
        if (!editing) return;
        EndEdit();
    }

    private void EndEdit()
    {
        editing = false;
        if (labelIcon != null) labelIcon.IsVisible = true;
        editor!.IsVisible = false;
        if (resetButton != null) resetButton.IsVisible = false;
        if (editor.IsFocused) Focus();
        InvalidateVisual();
    }
}
