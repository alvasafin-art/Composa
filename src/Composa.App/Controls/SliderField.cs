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
/// An exact numeric field with a thin slider track. Drag the track to adjust the value, or double-click to type.
/// Arrow keys and the mouse wheel step by one. Programmatic updates do not raise <see cref="Changed"/>.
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

    private static readonly IBrush TextShadowBrush = new SolidColorBrush(Color.Parse("#B0000000"));
    private static readonly IPen FocusPen = new Pen(Palette.Accent);
    private static readonly Cursor TrackCursor = new(StandardCursorType.SizeWestEast);
    private static readonly IPen HoverPen = new Pen(Palette.Weak);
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
    private bool hovered, pressed, dragging, editing, lastPressDragged, moved;
    private Point pressAt;
    private double dragStart, dragTravel, lastX;

    /// <summary>Raised for every value the user sets, already rounded to <paramref name="step"/> and clamped.</summary>
    public event Action<double>? Changed;
    internal event Action<bool>? ScrubStateChanged;
    internal event Action<KeyModifiers>? ScrubModifiersChanged;

    public SliderField(string label, double value, double min, double max, double step = 1, string format = "0")
    {
        this.label = label;
        this.min = min; this.max = max; this.step = step; this.format = format;
        this.value = Snap(value);
        Height = DefaultHeight;
        Width = 120;
        Focusable = true;
        VerticalAlignment = VerticalAlignment.Center;
        Locale.Tip(this, BuildTip());
        ToolTip.SetShowDelay(this, 450);
    }

    public string Label => label;
    internal bool AbsoluteTrack { get; set; }
    internal bool TrackStartsAtZero { get; set; }
    internal string Unit { get; set; } = "";
    internal double? PanelLabelWidth { get; set; }
    internal double PanelValueWidth { get; set; } = 57;
    internal double? TrackCeiling { get; set; }
    // Narrow toolbar fields put the track below the label and readout.
    private bool IsStacked(double width) => width < 212;
    private double ValueColumn(double width) => IsStacked(width) ? Math.Min(56, width * .36) : PanelValueWidth;
    private bool UseModernControls => GetValue(Palette.UpdatedControlsProperty);
    private bool Stacked => IsStacked(Bounds.Width);
    private double ValueWidth => ValueColumn(Bounds.Width);
    private double TrackLeft => Stacked ? 5 : Math.Min(PanelLabelWidth ?? 160, Bounds.Width * .5);
    private double TrackRight => Stacked ? Bounds.Width - 5 : Bounds.Width - ValueWidth - 8;
    private double TextCenter => Stacked ? (Bounds.Height - 9) / 2 : Bounds.Height / 2;
    private double TrackCenter => Stacked ? Bounds.Height - 5 : Bounds.Height / 2;
    internal Rect TrackBounds => new(TrackLeft, TrackCenter - 1.5, Math.Max(0, TrackRight - TrackLeft), 3);
    private bool Bipolar => min < 0 && max > 0;
    private double PositionOf(double v) => TrackLeft + TrackBounds.Width * TrackFraction(v, TrackCeiling ?? max);
    internal double TrackOrigin => PositionOf(Bipolar ? reset ?? 0 : min);
    internal double ThumbCenter => PositionOf(value);
    internal string Readout => Bipolar && (reset ?? 0) == 0 && value > 0 ? "+" + Text : Text;
    private bool IsOnTrack(Point position) => TrackBounds.Width > 0 &&
        TrackBounds.Inflate(new Thickness(5, Stacked ? 4 : 10)).Contains(position);
    private bool UsesLogarithmicTrack => TrackStartsAtZero || (Logarithmic && min > 0);
    private double TrackOffset => TrackStartsAtZero ? 1 - min : 0;

    private double TrackFraction(double number, double ceiling)
    {
        if (ceiling <= min) return 0;
        var fraction = UsesLogarithmicTrack
            ? Math.Log((number + TrackOffset) / (min + TrackOffset)) / Math.Log((ceiling + TrackOffset) / (min + TrackOffset))
            : (number - min) / (ceiling - min);
        return Math.Clamp(fraction, 0, 1);
    }

    private double TrackValue(double fraction, double ceiling) => UsesLogarithmicTrack
        ? (min + TrackOffset) * Math.Pow((ceiling + TrackOffset) / (min + TrackOffset), fraction) - TrackOffset
        : min + (ceiling - min) * fraction;

    private Control? labelIcon;
    internal void UseIcon(Icons.Icon icon)
    {
        if (labelIcon != null) VisualChildren.Remove(labelIcon);
        labelIcon = Icons.Create(icon, 16, Palette.Secondary);
        labelIcon.IsHitTestVisible = false;
        VisualChildren.Add(labelIcon);
        Avalonia.Automation.AutomationProperties.SetName(this, Locale.T(label));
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
            InvalidateVisual();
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
        Template = new FuncControlTemplate<ContentControl>((_, _) => label.Length == 0
            ? BuildTipGrid() : Ui.Column(6, Ui.Label(Locale.T(label)), BuildTipGrid()))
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
        Row(0, "Change", "Drag the slider track");
        Row(1, "Fine steps", "Hold Alt while dragging");
        Row(2, "Exact value", AbsoluteTrack ? "Click the value to type" : "Double-click to type");
        Row(3, $"Step by {unit}", "Arrow keys or scroll wheel");
        if (reset != null) Row(4, "Reset", "Double-click the label to reset");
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
        if (!UseModernControls)
        {
            var editorLeft = IsResetVisible ? ResetWidth + ResetMargin * 2 : 0;
            resetButton?.Arrange(new Rect(ResetMargin, ResetMargin, ResetWidth, Math.Max(0, finalSize.Height - ResetMargin * 2)));
            labelIcon?.Arrange(new Rect(8, (finalSize.Height - 16) / 2, 16, 16));
            editor?.Arrange(new Rect(editorLeft, 0, Math.Max(0, finalSize.Width - editorLeft), finalSize.Height));
            return finalSize;
        }
        var textHeight = finalSize.Height;
        var left = AbsoluteTrack ? Math.Max(0, finalSize.Width - ValueColumn(finalSize.Width))
            : IsResetVisible ? ResetWidth + ResetMargin * 2 : 0;
        var resetWidth = Math.Min(ResetWidth, Math.Max(0, left - ResetMargin * 2));
        resetButton?.Arrange(new Rect(ResetMargin, 0, resetWidth, textHeight));
        labelIcon?.Arrange(new Rect(2, textHeight / 2 - 8, 16, 16));
        editor?.Arrange(new Rect(left, 0, Math.Max(0, finalSize.Width - left), textHeight));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFocusedProperty || change.Property == IsEnabledProperty) InvalidateVisual();
    }

    // ---- Drawing -----------------------------------------------------------------------------------------------------

    private void RenderFilledField(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var radius = Palette.FieldRadius.TopLeft;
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
                    context.DrawRectangle(Palette.SliderFill, null, new Rect(0, 0, fillWidth, bounds.Height));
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

    public override void Render(DrawingContext context)
    {
        if (editing)
        {
            var editBounds = new Rect(Bounds.Size);
            var editRadius = Palette.FieldRadius.TopLeft;
            context.DrawRectangle(Palette.FieldEditing, FocusPen, editBounds.Deflate(.5), editRadius, editRadius);
            return;
        }
        if (!UseModernControls)
        {
            RenderFilledField(context);
            return;
        }
        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(Brushes.Transparent, null, bounds);
        var span = TrackRight - TrackLeft;
        if (span <= 0) return;

        var x = ThumbCenter;
        var origin = TrackOrigin;
        var rail = TrackBounds;
        var filled = new Rect(Math.Min(x, origin), rail.Y, Math.Abs(x - origin), rail.Height);
        using var opacity = context.PushOpacity(IsEnabled ? 1 : .45);
        context.DrawRectangle(Palette.SliderFill, null, rail, 1.5, 1.5);
        if (trackBrush is { } colors)
        {
            using (context.PushOpacity(.58))
                context.DrawRectangle(colors, null, rail, 1.5, 1.5);
            if (filled.Width > 0)
                using (context.PushClip(filled))
                    context.DrawRectangle(colors, null, rail, 1.5, 1.5);
        }
        else if (filled.Width > 0)
            context.DrawRectangle(Palette.ActiveIndicator, null, filled, 1.5, 1.5);
        if (Bipolar)
            context.DrawRectangle(Palette.Secondary, null, new Rect(origin - .5, TrackCenter - 4.5, 1, 9));
        var center = new Point(x, TrackCenter);
        var radius = Stacked ? 4.5 : 5;
        if (hovered || dragging || IsFocused)
        {
            using (context.PushOpacity(dragging ? .4 : .20))
                context.DrawEllipse(Palette.ActiveIndicator, null, center, radius + 2, radius + 2);
        }
        context.DrawEllipse(dragging || hovered ? Palette.Foreground : Palette.IconForeground, null, center, radius, radius);

        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var typeface = new Typeface(TextElement.GetFontFamily(this));
        var valueFace = new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.Normal);
        var valueSize = Stacked ? 12 : 13;
        var number = new FormattedText(Readout, culture, FlowDirection.LeftToRight, valueFace, valueSize, Palette.Foreground);
        var unit = new FormattedText(Locale.Unit(Unit), culture, FlowDirection.LeftToRight, typeface, 12, Palette.Weak);
        var valueX = Bounds.Width - number.Width - unit.Width - 2;
        if (labelIcon == null && !IsResetVisible)
        {
            var right = Stacked ? valueX : TrackLeft;
            var caption = new FormattedText(Locale.T(label), culture, FlowDirection.LeftToRight, typeface, 12, hovered || dragging || IsFocused ? Palette.Foreground : Palette.Secondary)
            {
                MaxTextWidth = Math.Max(1, right - (Stacked ? 5 : 8)),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            context.DrawText(caption, new Point(2, TextCenter - caption.Height / 2));
        }
        context.DrawText(number, new Point(valueX, TextCenter - number.Height / 2));
        if (Unit.Length != 0)
            context.DrawText(unit, new Point(Bounds.Width - unit.Width - 2, TextCenter - unit.Height / 2));
        if (IsFocused)
            context.DrawRectangle(null, FocusPen, bounds.Deflate(.5), Palette.FieldRadius.TopLeft, Palette.FieldRadius.TopLeft);
    }

    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); hovered = true; InvalidateVisual(); }
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hovered = false;
        Cursor = null;
        InvalidateVisual();
    }

    // ---- Pointer -----------------------------------------------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (editing || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var position = e.GetPosition(this);
        var onTrack = IsOnTrack(position);
        e.Handled = true;
        if (reset is { } neutral && e.ClickCount == 2 && !lastPressDragged &&
            (onTrack ? AbsoluteTrack : position.X < (Stacked ? Bounds.Width - ValueWidth : TrackLeft)))
        {
            Focus();
            SetFromUser(neutral);
            return;
        }
        // Avalonia also counts presses after a drag as double-clicks. Only consecutive clicks should open the editor.
        if ((!onTrack && AbsoluteTrack && position.X >= Bounds.Width - ValueWidth) || (e.ClickCount >= 2 && !lastPressDragged))
        {
            BeginEdit();
            return;
        }
        ToolTip.SetIsOpen(this, false);
        Focus();
        if (!onTrack)
        {
            lastPressDragged = false;
            return;
        }
        pressAt = position;
        lastX = pressAt.X;
        dragStart = value;
        dragTravel = 0;
        pressed = true;
        moved = false;
        dragging = false;
        e.Pointer.Capture(this);
        if (AbsoluteTrack && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            dragging = true;
            ScrubStateChanged?.Invoke(true);
            ScrubModifiersChanged?.Invoke(e.KeyModifiers);
            if (Math.Abs(pressAt.X - ThumbCenter) > 5)
                SetFromUser(TrackValue(Math.Clamp((pressAt.X - TrackLeft) / (TrackRight - TrackLeft), 0, 1), TrackCeiling ?? max));
            dragStart = value;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        Cursor = !editing && (pressed || IsOnTrack(position)) ? TrackCursor : null;
        if (editing || !pressed || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (UpdateDrag(position, e.KeyModifiers)) e.Handled = true;
    }

    private bool UpdateDrag(Point position, KeyModifiers modifiers)
    {
        moved |= Math.Abs(position.X - pressAt.X) >= DragThreshold;
        if (!dragging)
        {
            if (Math.Abs(position.X - pressAt.X) < DragThreshold) return false;
            dragging = true;
            ScrubStateChanged?.Invoke(true);
            lastX = pressAt.X;
            InvalidateVisual();
        }
        var ceiling = AbsoluteTrack ? TrackCeiling ?? max : max;
        ScrubModifiersChanged?.Invoke(modifiers);
        // Typed values may exceed the visible track. Pressing its end thumb alone must not clamp them.
        if (position.X == lastX) return true;
        var logarithmic = UsesLogarithmicTrack && ceiling > min && DragUnitsPerPixel == null;
        var unitsPerPixel = DragUnitsPerPixel ?? ((logarithmic ? 1 : ceiling - min) / Math.Max(1, AbsoluteTrack ? TrackRight - TrackLeft : Bounds.Width));
        var scale = modifiers.HasFlag(KeyModifiers.Alt) ? FineScale : 1;
        dragTravel += (position.X - lastX) * unitsPerPixel * scale;
        lastX = position.X;
        SetFromUser(logarithmic ? TrackValue(Math.Clamp(TrackFraction(dragStart, ceiling) + dragTravel, 0, 1), ceiling)
            : Math.Min(ceiling, Math.Min(dragStart, ceiling) + dragTravel));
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
        lastPressDragged = moved;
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
            IsVisible = false, TextAlignment = TextAlignment.Right, MinHeight = 0, Padding = new Thickness(UseModernControls ? 2 : 6, 0), FontSize = UseModernControls ? 13 : 12.5, FontWeight = FontWeight.Normal,
            VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.Transparent,
            BorderThickness = default
        };
        box.Resources["TextControlBackgroundFocused"] = Brushes.Transparent;
        box.Resources["TextControlBackgroundPointerOver"] = Brushes.Transparent;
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
        var button = new Border { Background = Palette.PanelRaised, CornerRadius = UseModernControls ? Palette.Capsule : new CornerRadius(3), Child = text, Cursor = new Cursor(StandardCursorType.Hand), Focusable = false };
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
        if (typed && double.IsFinite(parsed)) SetFromUser(parsed);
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
