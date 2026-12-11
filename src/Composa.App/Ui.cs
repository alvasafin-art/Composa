using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Composa.App;

/// <summary>Small builders that keep code-built layouts readable.</summary>
public static class Ui
{
    internal static Border Warning(Control content) => new()
    {
        Child = content, Background = Palette.SettingsWarning, CornerRadius = Palette.Capsule,
        Padding = new Thickness(14, 7)
    };

    internal const int OverlayScrollBarGutter = 22;

    internal static Border EditableSurface(Border surface, Control field)
    {
        void Refresh() => surface.Background = field.IsKeyboardFocusWithin ? Palette.FieldEditing :
            surface.IsPointerOver && field.IsEffectivelyEnabled ? Palette.Hover : Palette.Field;
        field.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsKeyboardFocusWithinProperty || e.Property == InputElement.IsEffectivelyEnabledProperty) Refresh();
        };
        surface.PointerEntered += (_, _) => Refresh();
        surface.PointerExited += (_, _) => Refresh();
        Refresh();
        return surface;
    }

    public static TextBlock Label(string text, IBrush? brush = null, double? size = null, FontWeight weight = FontWeight.Normal)
    {
        var block = new TextBlock { Text = text, Foreground = brush ?? Palette.Foreground, FontWeight = weight };
        if (size is { } s) block.FontSize = s;
        return block;
    }

    public static StackPanel Row(double spacing, params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.AddRange(children);
        return panel;
    }

    public static StackPanel Column(double spacing, params Control[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        panel.Children.AddRange(children);
        return panel;
    }

    public static Button IconButton(Icons.Icon icon, string tip, Action click, double size = 16)
    {
        var button = new Button { Content = Icons.Create(icon, size), Classes = { "flat" } };
        Avalonia.Automation.AutomationProperties.SetName(button, Locale.T(tip));
        Locale.Tip(button, Locale.T(tip));
        button.Click += (_, _) => click();
        return button;
    }

    public static Button TextButton(string text, Action click, bool accent = false, bool translate = true)
    {
        var button = new Button
        {
            Content = translate ? Locale.T(text) : text, MinWidth = 72,
            Classes = { "text-action" },
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        if (accent) button.Classes.Add("accent");
        button.Click += (_, _) => click();
        return button;
    }

    internal static PathIcon DropArrow(IBrush? foreground = null) => new()
    {
        Width = 11, Height = 7, Data = Palette.Chevron, Foreground = foreground ?? Palette.Foreground,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    public static CheckBox Check(string text, bool value, Action<bool> changed)
    {
        var box = new CheckBox { Content = Locale.T(text), IsChecked = value };
        box.IsCheckedChanged += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    public static CheckBox Switch(string text, bool value, Action<bool> changed)
    {
        var control = new Controls.EditorSwitch { Content = Locale.T(text), IsChecked = value };
        control.IsCheckedChanged += (_, _) => changed(control.IsChecked == true);
        return control;
    }

    internal static Grid Segments(params Button[] choices)
    {
        var row = new Grid { ColumnSpacing = 1 };
        for (var index = 0; index < choices.Length; index++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var choice = choices[index];
            choice.Classes.Add("segment");
            choice.HorizontalAlignment = HorizontalAlignment.Stretch;
            choice.VerticalAlignment = VerticalAlignment.Stretch;
            choice.HorizontalContentAlignment = HorizontalAlignment.Center;
            choice.VerticalContentAlignment = VerticalAlignment.Center;
            choice.Height = double.NaN;
            choice.MinWidth = 0;
            choice.MinHeight = 28;
            var inset = choice.Content is string ? 10 : 6;
            choice.Padding = new Thickness(inset + (index == 0 ? 2 : 0), 4,
                inset + (index == choices.Length - 1 ? 2 : 0), 4);
            var left = index == 0 ? Palette.Capsule.TopLeft : 0;
            var right = index == choices.Length - 1 ? Palette.Capsule.TopRight : 0;
            choice.CornerRadius = new CornerRadius(left, right, right, left);
            if (choice.Content is string label)
            {
                choice.ContentTemplate = SegmentLabel;
                if (ToolTip.GetTip(choice) == null) Locale.Tip(choice, label);
            }
            if (choice is RadioButton radio) radio.Template = SegmentRadioTemplate;
            Grid.SetColumn(choice, index);
            row.Children.Add(choice);
        }
        return row;
    }

    internal static void SelectSegment(Button choice, bool selected) => choice.Classes.Set("segment-selected", selected);

    private static readonly FuncDataTemplate<string> SegmentLabel = new((label, _) => new TextBlock
    {
        Text = label, FontSize = 11.5, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
        TextAlignment = TextAlignment.Center
    });

    private static readonly FuncControlTemplate<RadioButton> SegmentRadioTemplate = new((_, names) =>
    {
        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter", RecognizesAccessKey = true,
            [!ContentPresenter.BackgroundProperty] = new TemplateBinding(TemplatedControl.BackgroundProperty),
            [!ContentPresenter.ForegroundProperty] = new TemplateBinding(TemplatedControl.ForegroundProperty),
            [!ContentPresenter.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
            [!ContentPresenter.CornerRadiusProperty] = new TemplateBinding(TemplatedControl.CornerRadiusProperty),
            [!ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
            [!ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        names.Register(presenter.Name, presenter);
        return presenter;
    });

    public static ComboBox Combo<T>(IEnumerable<T> items, T selected, Func<T, string> label, Action<T> changed, double width = 130)
    {
        var list = items.ToList();
        var combo = new ComboBox { ItemsSource = list.Select(value => typeof(T).IsEnum ? Locale.T(label(value)) : label(value)).ToList(), SelectedIndex = list.IndexOf(selected), Width = width };
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) changed(list[combo.SelectedIndex]); };
        return combo;
    }

    public static NumericUpDown Number(double value, double min, double max, Action<double> changed, double step = 1, string format = "0", double width = 72, bool scrub = true)
    {
        var box = new NumericUpDown
        {
            Value = (decimal)Math.Clamp(value, min, max), Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, FormatString = format,
            Width = width, ClipValueToMinMax = true, ShowButtonSpinner = false
        };
        box.ValueChanged += (_, e) => { if (e.NewValue is { } v) changed((double)v); };
        if (scrub) Scrub(box, box);
        return box;
    }

    /// <summary>How much slower a scrubbed value moves under the pointer while Alt is held.</summary>
    private const double ScrubFineScale = 0.1;
    /// <summary>Pixels a press must travel before a scrub starts, so a click leaves the value alone.</summary>
    private const double ScrubThreshold = 3;

    /// <summary>
    /// Makes a label a drag target for the number field beside it, as in Photoshop: drag left or right to change the
    /// value one whole unit per pixel, Alt for ten times finer. Typing in the field still takes decimals.
    /// </summary>
    public static T Scrub<T>(T label, NumericUpDown box) where T : Control
    {
        bool insideField = ReferenceEquals(label, box);
        if (!insideField) label.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeWestEast);
        // Only what a control draws is hit; a label without a background would take the pointer on its glyphs alone.
        if (label is TextBlock { Background: null } text) text.Background = Brushes.Transparent;
        if (!insideField) Locale.Tip(label, "Drag to change the value (Alt: finer)");
        ToolTip.SetShowDelay(label, 450);
        double pressX = 0, lastX = 0, start = 0, travel = 0;
        bool pressed = false, dragging = false;
        label.AddHandler(Control.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed) return;
            ToolTip.SetIsOpen(label, false);
            pressX = lastX = e.GetPosition(label).X;
            start = (double)(box.Value ?? 0);
            travel = 0;
            pressed = true;
            dragging = false;
            if (!insideField) { e.Pointer.Capture(label); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        label.AddHandler(Control.PointerMovedEvent, (_, e) =>
        {
            if (!pressed || !e.GetCurrentPoint(label).Properties.IsLeftButtonPressed) return;
            var x = e.GetPosition(label).X;
            if (!dragging)
            {
                if (Math.Abs(x - pressX) < ScrubThreshold) return;
                dragging = true;
                e.Pointer.Capture(label);
                lastX = pressX;
            }
            travel += (x - lastX) * (e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt) ? ScrubFineScale : 1);
            lastX = x;
            // Whole numbers, as Photoshop scrubs: the field's own step and format decide what typing accepts.
            var value = Math.Clamp((decimal)start + (decimal)Math.Round(travel) * (insideField ? box.Increment : 1), box.Minimum, box.Maximum);
            if (box.Value != value) box.Value = value;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        void End(Avalonia.Input.IPointer pointer)
        {
            if (!pressed) return;
            pressed = dragging = false;
            if (Equals(pointer.Captured, label)) pointer.Capture(null);
        }
        label.AddHandler(Control.PointerReleasedEvent, (_, e) =>
        {
            bool handled = pressed && (dragging || !insideField);
            End(e.Pointer);
            if (handled) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        label.PointerCaptureLost += (_, e) => { if (e.Source == label) End(e.Pointer); };
        return label;
    }

    /// <summary>A track with a numeric readout. Drag to change, Alt-drag for fine steps, or double-click to type.</summary>
    /// <param name="track">The gradient for a value that controls color (see <see cref="Controls.SliderTracks"/>).</param>
    /// <param name="reset">The value the field's Reset button puts back; null leaves the button out.</param>
    public static Controls.SliderField SliderField(string label, double value, double min, double max, Action<double> changed, double step = 1, string format = "0", double width = 120,
        IReadOnlyList<Avalonia.Media.Color>? track = null, double? reset = null)
    {
        var field = new Controls.SliderField(label, value, min, max, step, format) { Width = width + Math.Max(0, Locale.T(label).Length - label.Length) * 6, Track = track, Reset = reset };
        field.Changed += changed;
        return field;
    }

    /// <summary>
    /// An angle dial with the slider field beside it, each following the other, together <paramref name="width"/> wide so the row
    /// lines up with the plain fields around it. The field's reset turns the dial too.
    /// </summary>
    public static Control AngleField(string label, double value, double min, double max, Action<double> changed, double width,
        Controls.AngleDialStyle style = Controls.AngleDialStyle.Light, double? reset = null)
    {
        // Opposite ends of a line are equivalent. Preserve the pointer's full turn while the numeric field
        // represents the direction in a half turn.
        var halfTurn = style == Controls.AngleDialStyle.Line && min == -90 && max == 90;
        var dial = new Controls.AngleDial(value, halfTurn ? -180 : min, halfTurn ? 180 : max, style);
        var field = SliderField(label, dial.Value, min, max, v => { dial.Value = v; changed(v); }, 1, "0", width - Controls.AngleDial.DefaultSize - 10, reset: reset);
        dial.Changed += v =>
        {
            var angle = halfTurn ? Math.IEEERemainder(v, 180) : v;
            field.Value = angle;
            changed(angle);
        };
        return double.IsNaN(width) ? Controls.PaintLayout.Columns("Auto,*", 10, dial, field) : Row(10, dial, field);
    }

    public static Border Separator(bool vertical = true) => vertical
        ? new Border { Width = 1, Background = Palette.Divider, Margin = new Thickness(4, 6) }
        : new Border { Height = 1, Background = Palette.Divider };

    /// <summary>Copies Skia pixels into an Avalonia bitmap, reduced to fit <paramref name="maxSide"/>.</summary>
    public static Avalonia.Media.Imaging.Bitmap ToAvaloniaBitmap(SkiaSharp.SKBitmap source, int maxSide, Composa.ColorManagement.RgbProfile? displayProfile = null)
    {
        var scale = Math.Min(1, Math.Min((double)maxSide / source.Width, (double)maxSide / source.Height));
        int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
        using var small = new SkiaSharp.SKBitmap(Composa.Rendering.Pixels.WorkingInfo(w, h, Composa.Model.ColorDepth.Eight, displayProfile ?? Composa.ColorManagement.RgbProfile.Srgb).WithColorType(SkiaSharp.SKColorType.Bgra8888));
        var sourceInfo = source.ColorType == SkiaSharp.SKColorType.Alpha8 ? source.Info
            : source.Info.WithColorSpace(source.ColorSpace ?? Composa.Rendering.Pixels.ColorInfo(1, 1).ColorSpace);
        using var sourcePixels = new SkiaSharp.SKPixmap(sourceInfo, source.GetPixels(), source.RowBytes);
        using (var canvas = new SkiaSharp.SKCanvas(small))
        using (var image = SkiaSharp.SKImage.FromPixels(sourcePixels))
            canvas.DrawImage(image, new SkiaSharp.SKRect(0, 0, w, h), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
        return new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul, small.GetPixels(),
            new PixelSize(w, h), new Vector(96, 96), small.RowBytes);
    }

    public static Color ToAvalonia(this SkiaSharp.SKColor c) => Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue);
    public static Composa.ColorManagement.RgbProfile WorkingProfile(Window owner)
    {
        for (Window? window = owner; window != null; window = window.Owner as Window)
            if (window is MainWindow main && main.Session is { } session) return session.Document.Profile;
        return Composa.ColorManagement.RgbProfile.Srgb;
    }
    public static Composa.ColorManagement.RgbProfile DisplayProfile(Window owner)
    {
        for (Window? window = owner; window != null; window = window.Owner as Window)
            if (window is MainWindow main) return main.DisplayProfile;
        return Composa.ColorManagement.RgbProfile.Srgb;
    }
    public static Color ToDisplay(this SkiaSharp.SKColor color, Composa.ColorManagement.RgbProfile profile, Composa.ColorManagement.RgbProfile? displayProfile = null) =>
        profile.ConvertColor(color, displayProfile ?? Composa.ColorManagement.RgbProfile.Srgb).ToAvalonia();
    public static SkiaSharp.SKColor ToSkia(this Color c) => new(c.R, c.G, c.B, c.A);
}
