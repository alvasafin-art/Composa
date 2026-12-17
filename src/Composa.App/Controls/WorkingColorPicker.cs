using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

/// <summary>A working-RGB picker with a display-corrected spectrum and RGB or CMYK numeric entry.</summary>
public sealed class WorkingColorPicker : StackPanel
{
    private const int RowGap = 4;
    private readonly Spectrum square, hueStrip;
    private readonly PaintValueField[] fields;
    private readonly bool usesCmyk;
    private readonly PaintValueField hex;
    private readonly double[] ink = new double[4];
    private readonly ColorSwatch sample;
    private readonly RgbProfile profile, display;
    private float hue, saturation, value;
    private SKColor color;
    public SKColor Color => color;
    public event Action<SKColor>? Changed;
    internal event Action<bool>? PaletteExpandedChanged;

    public WorkingColorPicker(SKColor initial, RgbProfile profile, RgbProfile? displayProfile = null,
        bool compact = false, CanvasColorMode colorMode = CanvasColorMode.RGB, bool showSampleHint = true, bool showOriginal = true, bool vectorPaint = false)
    {
        this.profile = profile;
        display = displayProfile ?? RgbProfile.Srgb;
        color = initial.WithAlpha(255);
        color.ToHsv(out hue, out saturation, out value);
        usesCmyk = colorMode == CanvasColorMode.CMYK;
        if (usesCmyk) CmykInk.FromRgb(color, ink);
        sample = MakeSwatch();
        var original = MakeSwatch();
        // Keep the spectrum, hex field and popup anchored as the fourth channel appears.
        if (vectorPaint && !usesCmyk)
            sample.Height = original.Height = sample.Height + PaintLayout.InputHeight + RowGap;
        original.Background = new SolidColorBrush(color.ToDisplay(profile, display));
        Locale.Tip(sample, "New color");
        Locale.Tip(original, "Original color");
        var previews = new Border
        {
            CornerRadius = new CornerRadius(5), ClipToBounds = true,
            Child = showOriginal ? PaintLayout.Columns("*,*", 0, sample, original) : sample
        };

        var labels = usesCmyk ? new[] { "C", "M", "Y", "K" } : new[] { "R", "G", "B" };
        fields = labels.Select((label, i) => Channel(label, usesCmyk ? 100 : 255, number => SetChannel(i, number))).ToArray();
        void SetHex(string text)
        {
            if (PaintValueField.TryRgb(text, out var rgbValue)) Set(new SKColor(rgbValue | 0xff000000));
        }
        hex = new PaintValueField("ColorHex", double.NaN, SetHex, text =>
        {
            if (text.TrimStart('#').Length == 6) SetHex(text);
        });
        Control ValueRow(string label, PaintValueField field)
        {
            if (!vectorPaint) return Row(label, field);
            field.TextAlignment = Avalonia.Media.TextAlignment.Right;
            return PaintLayout.Input(Row(label, field));
        }
        var numbers = Ui.Column(RowGap, labels.Select((label, i) => ValueRow(label, fields[i])).Append(ValueRow("#", hex)).ToArray());
        var size = compact ? 146 : 232;
        var height = vectorPaint ? sample.Height + 7 + PaintLayout.InputHeight * (fields.Length + 1) + RowGap * fields.Length
            : size + (usesCmyk ? hex.Height + RowGap : 0);
        square = new Spectrum(profile, display, false, Pick) { Name = "ColorSquare", Width = vectorPaint ? PaintLayout.Width - 121 : size, Height = height };
        hueStrip = new Spectrum(profile, display, true, Pick) { Name = "ColorHue", Width = 15, Height = height };
        var info = new DockPanel { LastChildFill = true, Width = compact ? 88 : 106 };
        DockPanel.SetDock(previews, Dock.Top);
        DockPanel.SetDock(numbers, Dock.Bottom);
        numbers.Margin = new Thickness(0, 7, 0, 0);
        info.Children.AddRange([previews, numbers, new Border()]);

        Children.Add(new WrapPanel
        {
            ItemSpacing = 9, LineSpacing = 8, Orientation = Orientation.Horizontal,
            Children = { Ui.Row(9, square, hueStrip), info }
        });
        if (compact && showSampleHint)
        {
            var hint = PaintLayout.Caption(Locale.T("Use the eyedropper button to sample from the canvas"));
            hint.Margin = new Thickness(0, 8, 0, 0);
            hint.TextWrapping = TextWrapping.Wrap;
            Children.Add(hint);
        }
        var palette = BuildPalette();
        if (vectorPaint) palette.Margin = new Thickness(0, 6, 0, 0);
        palette.PropertyChanged += (_, e) =>
        {
            if (e.Property == Expander.IsExpandedProperty) PaletteExpandedChanged?.Invoke(palette.IsExpanded);
        };
        Children.Add(palette);
        Refresh();
    }

    private Expander BuildPalette()
    {
        var preset = new FluentColorPalette();
        var grid = new UniformGrid { Columns = preset.ColorCount, Name = "ColorPaletteSwatches" };
        for (var shade = 0; shade < preset.ShadeCount; shade++)
        for (var index = 0; index < preset.ColorCount; index++)
        {
            var srgb = preset.GetColor(index, shade);
            var label = $"#{srgb.R:X2}{srgb.G:X2}{srgb.B:X2}";
            var chip = new ColorSwatch
            {
                Background = new SolidColorBrush(RgbProfile.Srgb.ConvertColor(srgb.ToSkia(), display).ToAvalonia()),
                CornerRadius = new CornerRadius(3)
            };
            var button = new Button
            {
                Classes = { "flat" }, Name = "ColorPaletteSwatch", Content = chip,
                Margin = new Thickness(0, 0, index < preset.ColorCount - 1 ? 2 : 0, 2),
                MinWidth = 0, MinHeight = 0, Height = 21, Padding = default,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            Avalonia.Automation.AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
            button.Click += (_, _) => Set(RgbProfile.Srgb.ConvertColor(srgb.ToSkia(), profile));
            grid.Children.Add(button);
        }
        return new Expander
        {
            Header = Locale.T("Palette"), Name = "ColorPalette", Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Template = new FuncControlTemplate<Expander>((section, _) =>
            {
                var label = Ui.Label((string)section.Header!, size: 12, weight: FontWeight.SemiBold);
                label.Name = "ColorPaletteHeading";
                label.VerticalAlignment = VerticalAlignment.Center;
                var arrow = new ContentControl { VerticalContentAlignment = VerticalAlignment.Center };
                var toggle = new Button
                {
                    Name = "ColorPaletteToggle", Classes = { "flat" }, Height = 28, MinHeight = 0, Padding = default,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center, Content = PaintLayout.Columns("*,Auto", 8, label, arrow)
                };
                toggle.Click += (_, _) => section.IsExpanded = !section.IsExpanded;
                var swatches = new ContentPresenter
                {
                    Content = section.Content, Margin = new Thickness(0, 2, 0, 0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                void Sync()
                {
                    swatches.IsVisible = section.IsExpanded;
                    arrow.Content = Icons.Create(section.IsExpanded ? Icons.ChevronUp : Icons.ChevronDown, 14, Palette.Secondary);
                    Avalonia.Automation.AutomationProperties.SetName(toggle,
                        $"{Locale.T(section.IsExpanded ? "Collapse" : "Expand")} {section.Header}");
                }
                section.PropertyChanged += (_, e) => { if (e.Property == Expander.IsExpandedProperty) Sync(); };
                Sync();
                return Ui.Column(0, toggle, swatches);
            })
        };
    }

    private void SetChannel(int index, double number)
    {
        if (usesCmyk)
        {
            ink[index] = number;
            Set(CmykInk.ToRgb(ink), keepInk: true);
            return;
        }
        var components = new[] { color.Red, color.Green, color.Blue };
        components[index] = (byte)Math.Round(number);
        Set(new SKColor(components[0], components[1], components[2]));
    }

    private static PaintValueField Channel(string label, double maximum, Action<double> set)
    {
        void SetChannel(string text)
        {
            if (PaintValueField.TryNumber(text, maximum, out var number)) set(number);
        }
        return new("Color" + label, double.NaN, SetChannel, SetChannel);
    }

    private static Control Row(string label, PaintValueField field) =>
        PaintLayout.Columns("12,*", 5, PaintLayout.Caption(label), field);

    private static ColorSwatch MakeSwatch() => new() { Height = 31, CornerRadius = default };

    internal void Set(SKColor next) => Set(next, keepInk: false);

    internal void ShowColor(SKColor next)
    {
        if (color != next.WithAlpha(255)) Set(next, keepInk: false, notify: false);
    }

    private void Set(SKColor next, bool keepInk, bool notify = true)
    {
        color = next.WithAlpha(255);
        color.ToHsv(out var h, out var s, out var v);
        if (s > 0 && v > 0) hue = h;
        if (v > 0) saturation = s;
        value = v;
        if (usesCmyk && !keepInk) CmykInk.FromRgb(color, ink);
        Refresh();
        if (notify) Changed?.Invoke(color);
    }

    private void Pick(bool strip, double x, double y)
    {
        if (strip) hue = (float)(y * 359.999);
        else { saturation = (float)(x * 100); value = (float)((1 - y) * 100); }
        color = SKColor.FromHsv(hue, saturation, value);
        if (usesCmyk) CmykInk.FromRgb(color, ink);
        Refresh();
        Changed?.Invoke(color);
    }

    private void Refresh()
    {
        square.Update(hue, saturation, value);
        hueStrip.Update(hue, saturation, value);
        if (usesCmyk)
        {
            for (var i = 0; i < fields.Length; i++) fields[i].Show(ink[i].ToString("0.#"));
        }
        else
        {
            fields[0].Show(color.Red.ToString());
            fields[1].Show(color.Green.ToString());
            fields[2].Show(color.Blue.ToString());
        }
        hex.Show($"{color.Red:X2}{color.Green:X2}{color.Blue:X2}");
        sample.Background = new SolidColorBrush(color.ToDisplay(profile, display));
    }

    internal sealed class Spectrum : Control
    {
        private readonly RgbProfile profile;
        private readonly RgbProfile displayProfile;
        private readonly bool strip;
        private readonly bool horizontal;
        private readonly Action<bool, double, double> pick;
        private Bitmap? bitmap;
        private PixelSize paintedSize;
        private float paintedHue = -1, hue, saturation, value;
        public Spectrum(RgbProfile profile, RgbProfile displayProfile, bool strip, Action<bool, double, double> pick, bool horizontal = false)
        {
            this.profile = profile; this.displayProfile = displayProfile; this.strip = strip; this.pick = pick; this.horizontal=horizontal;
            Width = strip ? 24 : 256; Height = 192; Focusable = true;
            Cursor = new Cursor(StandardCursorType.Cross);
            Avalonia.Automation.AutomationProperties.SetName(this, strip ? Locale.T("Hue") : Locale.T("Saturation and brightness"));
        }
        public void Update(float hue, float saturation, float value)
        {
            this.hue = hue; this.saturation = saturation; this.value = value;
            var size = new PixelSize((int)Width, (int)Height);
            if (bitmap == null || size != paintedSize || !strip && paintedHue != hue)
            {
                using var pixels = Pixels.NewWorkingColor(size.Width, size.Height, ColorDepth.Eight, profile);
                var bytes = pixels.GetPixelSpan();
                for (var y = 0; y < pixels.Height; y++) for (var x = 0; x < pixels.Width; x++)
                {
                    var c = strip ? SKColor.FromHsv(horizontal ? x*360f/(pixels.Width-1) : y * 360f / (pixels.Height - 1), 100, 100)
                        : SKColor.FromHsv(hue, x * 100f / (pixels.Width - 1), (1 - y / (pixels.Height - 1f)) * 100);
                    var at = y * pixels.RowBytes + x * 4; bytes[at] = c.Red; bytes[at + 1] = c.Green; bytes[at + 2] = c.Blue; bytes[at + 3] = 255;
                }
                var next = Ui.ToAvaloniaBitmap(pixels, 256, displayProfile); var old = bitmap; bitmap = next; paintedHue = hue; paintedSize = size; old?.Dispose();
            }
            InvalidateVisual();
        }
        public override void Render(DrawingContext context)
        {
            if (bitmap == null) return;
            context.DrawImage(bitmap, new Rect(Bounds.Size));
            var point = strip ? horizontal ? new Point(hue/360*Bounds.Width,Bounds.Height/2) : new Point(Bounds.Width / 2, hue / 360 * Bounds.Height)
                : new Point(saturation / 100 * Bounds.Width, (1 - value / 100) * Bounds.Height);
            context.DrawEllipse(null, new Pen(Brushes.Black, 3), point, 5, 5);
            context.DrawEllipse(null, new Pen(Brushes.White, 1), point, 5, 5);
        }
        private void Pick(Point p) => pick(strip, Math.Clamp(p.X / Bounds.Width, 0, 1), Math.Clamp(strip && horizontal ? p.X / Bounds.Width : p.Y / Bounds.Height, 0, 1));
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            Focus(); e.Pointer.Capture(this); Pick(e.GetPosition(this)); e.Handled = true;
        }
        protected override void OnPointerMoved(PointerEventArgs e)
        { base.OnPointerMoved(e); if (e.Pointer.Captured == this) Pick(e.GetPosition(this)); }
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        { base.OnPointerReleased(e); if (e.Pointer.Captured == this) { Pick(e.GetPosition(this)); e.Pointer.Capture(null); e.Handled = true; } }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
            if (strip) pick(true, 0, Math.Clamp(hue / 360 + (e.Key is Key.Down or Key.Right ? 1d : -1d) / 360, 0, 1));
            else pick(false, Math.Clamp(saturation / 100 + (e.Key == Key.Right ? .01 : e.Key == Key.Left ? -.01 : 0), 0, 1),
                Math.Clamp(1 - value / 100 + (e.Key == Key.Down ? .01 : e.Key == Key.Up ? -.01 : 0), 0, 1));
            e.Handled = true;
        }
    }
}
