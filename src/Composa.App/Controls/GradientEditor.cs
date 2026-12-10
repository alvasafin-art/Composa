using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia;
using Composa.Model;
using Composa.ColorManagement;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed class GradientEditor : StackPanel
{
    private GradientRamp ramp;
    private readonly Action<GradientRamp> changed;
    private readonly RampPreview preview;
    private readonly Window profileOwner;
    private readonly bool inline;
    private readonly Func<bool, GradientRamp>? foregroundRamp;
    private readonly ContentControl presetPicker = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Control presetBar;
    private readonly StackPanel opacityStops = new() { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
    private readonly List<NumericUpDown> colorOpacities = [];
    private readonly List<NumericUpDown> opacityValues = [];
    private const int StopLimit = 64;
    private const string ColorColumns = "62,84,*,26", OpacityColumns = "62,*,26";
    private int movingStop = -1;
    private int colorRowsVersion, opacityRowsVersion;
    private bool moveOpacity, syncingOpacity, stopChangedDuringDrag;
    internal bool MergeChange { get; private set; }
    public GradientEditor(Window owner, GradientRamp ramp, Action<GradientRamp> changed, Window? profileOwner = null,
        bool reverse = false, Action<bool>? reverseChanged = null, bool inline = false, Func<bool, GradientRamp>? foregroundRamp = null)
    {
        this.profileOwner = profileOwner ?? owner; this.ramp = ramp.Normalized(); this.changed = changed;
        this.inline = inline;
        this.foregroundRamp = foregroundRamp;
        preview = new(Ui.WorkingProfile(profileOwner ?? owner), Ui.DisplayProfile(profileOwner ?? owner))
        {
            Width = double.NaN, Reverse = reverse, Margin = new Thickness(0, 0, 0, 9)
        };
        Width = inline ? double.NaN : 304;
        Spacing = 6;
        presetBar = presetPicker;
        if (reverseChanged != null)
        {
            var invert = new ToggleButton
            {
                Name = "ReverseGradient", Classes = { "layout-toggle" }, Content = Icons.Create(Icons.Swap, 16),
                IsChecked = reverse, Width = 30, Height = 28, MinWidth = 0, MinHeight = 0, Padding = default,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            Avalonia.Automation.AutomationProperties.SetName(invert, Locale.T("Reverse gradient"));
            Locale.Tip(invert, "Reverse gradient");
            invert.IsCheckedChanged += (_, _) =>
            {
                preview.Reverse = invert.IsChecked == true;
                reverseChanged(preview.Reverse);
                Build();
            };
            presetBar = PaintLayout.Columns("*,30", 8, presetPicker, invert);
        }
        Styles.Add(new Style(x => x.OfType<Button>().Class("gradient-stop-action").Class(":disabled").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent), new Setter(OpacityProperty, .48) }
        });
        preview.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(preview).Properties.IsLeftButtonPressed) return;
            stopChangedDuringDrag = false;
            var point=e.GetPosition(preview);
            moveOpacity=point.Y>preview.Bounds.Height-12;
            double position=preview.Position(point.X);
            var positions=moveOpacity ? ramp.Opacities.Select(s=>s.Position) : ramp.Colors.Select(s=>s.Position);
            movingStop=positions.Select((p,i)=>(Index:i,Distance:Math.Abs(p-position)*(preview.Bounds.Width-14)))
                .Where(s=>s.Distance<=7).OrderBy(s=>s.Distance).Select(s=>s.Index).DefaultIfEmpty(-1).First();
            if(movingStop<0)
            {
                if (positions.Count()>=StopLimit) return;
                var sampled=ramp.Normalized().Sample(position);
                if(moveOpacity) { movingStop=ramp.Opacities.Length; Set(ramp with { Opacities=[..ramp.Opacities,new(position,sampled.Alpha/255.0)] }); }
                else { movingStop=ramp.Colors.Length; Set(ramp with { Colors=[..ramp.Colors,new(position,(uint)sampled | 0xff000000)] }); }
                stopChangedDuringDrag = true;
            }
            e.Pointer.Capture(preview); e.Handled=true;
        };
        preview.PointerMoved += (_,e) =>
        {
            if(movingStop<0 || e.Pointer.Captured!=preview) return;
            double position=preview.Position(e.GetPosition(preview).X);
            if(moveOpacity)
            {
                if (movingStop >= ramp.Opacities.Length) return;
                var stops = ramp.Opacities.ToArray();
                stops[movingStop] = stops[movingStop] with { Position = position };
                stopChangedDuringDrag |= Set(ramp with { Opacities = stops }, stopChangedDuringDrag);
            }
            else
            {
                if (movingStop >= ramp.Colors.Length) return;
                var stops = ramp.Colors.ToArray();
                stops[movingStop] = stops[movingStop] with { Position = position };
                stopChangedDuringDrag |= Set(ramp with { Colors = stops }, stopChangedDuringDrag);
            }
        };
        preview.PointerReleased += (_,e) => { if(e.Pointer.Captured==preview) e.Pointer.Capture(null); };
        preview.PointerCaptureLost += (_,_) => { if(movingStop>=0) { movingStop=-1; Build(); } };
        Locale.Tip(preview,"Click to add a stop or drag to move it. Color above, opacity below.");
        Build();
    }
    internal void ShowRamp(GradientRamp next)
    {
        if (next == ramp.Normalized()) return;
        movingStop = -1;
        ramp = next.Normalized();
        Build();
    }

    private bool Set(GradientRamp next, bool merge = false)
    {
        if (next == ramp) return false;
        ramp = next;
        var normalized = next.Normalized();
        preview.Ramp = normalized;
        preview.InvalidateVisual();
        SyncOpacityFields(normalized);
        MergeChange = merge;
        try { changed(normalized); }
        finally { MergeChange = false; }
        return true;
    }

    private void SyncOpacityFields(GradientRamp normalized)
    {
        syncingOpacity = true;
        try
        {
            if (colorOpacities.Count == ramp.Colors.Length)
                for (int i = 0; i < colorOpacities.Count; i++)
                {
                    var position = ramp.Colors[i].Position;
                    colorOpacities[i].Value = (decimal)(normalized.OpacityAt(position) * 100);
                    colorOpacities[i].IsEnabled = ramp.Opacities.Length < StopLimit || ramp.Opacities.Any(stop => stop.Position == position);
                }
            if (opacityValues.Count == ramp.Opacities.Length)
                for (int i = 0; i < opacityValues.Count; i++)
                    opacityValues[i].Value = (decimal)(ramp.Opacities[i].Opacity * 100);
        }
        finally { syncingOpacity = false; }
    }

    private void UpdateOpacityAtColor(int index, double opacity)
    {
        if (syncingOpacity || (uint)index >= (uint)ramp.Colors.Length) return;
        var position = ramp.Colors[index].Position;
        // The lower table keeps independent opacity stops. The upper table edits the value at the color's position.
        int match = Array.FindLastIndex(ramp.Opacities, stop => stop.Position == position);
        if (match >= 0)
        {
            SetOpacity(match, opacity);
            return;
        }
        if (ramp.Opacities.Length >= StopLimit) return;
        Set(ramp with { Opacities = [..ramp.Opacities, new(position, opacity)] });
        BuildOpacityStops();
    }

    private void SetOpacity(int index, double value)
    {
        if (syncingOpacity || (uint)index >= (uint)ramp.Opacities.Length) return;
        var stops = ramp.Opacities.ToArray();
        stops[index] = stops[index] with { Opacity = value };
        Set(ramp with { Opacities = stops });
    }

    private void Build()
    {
        // Removing a focused field can deliver its last edit after the stop list has already changed.
        var version = ++colorRowsVersion;
        opacityRowsVersion++;
        Children.Clear();
        colorOpacities.Clear();
        var normalized = ramp.Normalized();
        const string custom = "Custom gradient";
        const string transparent = "Foreground to transparent";
        var preset = GradientRamp.Presets.FirstOrDefault(p => p.Value == ramp).Key ?? custom;
        var choices = new[] { custom }.Concat(GradientRamp.Presets.Keys);
        if (foregroundRamp != null) choices = choices.Concat(["Use foreground / background", transparent]);
        var presets = Ui.Combo(choices, preset, Locale.T, value =>
        {
            if (version != colorRowsVersion || value == custom) return;
            var selected = GradientRamp.Presets.TryGetValue(value, out var known) ? known : foregroundRamp!(value == transparent);
            Set(selected);
            Build();
        }, double.NaN);
        presets.HorizontalAlignment = HorizontalAlignment.Stretch;
        presets.Height = 28;
        presetPicker.Content = presets;
        Children.Add(presetBar);
        preview.Ramp = normalized;
        Children.Add(preview);
        Children.Add(Heading("Color stops", "Add color stop", ramp.Colors.Length < StopLimit, () =>
        {
            if (version != colorRowsVersion) return;
            var color = (uint)ramp.Normalized().Sample(.5) | 0xFF000000;
            Set(ramp with { Colors = [..ramp.Colors, new(.5, color)] });
            Build();
        }));
        var columns = inline ? "*,83,*,22" : ColorColumns;
        var columnTitles = PaintLayout.Columns(columns, 6, Caption("Position"), Caption("Color"), Caption("Opacity"));
        Grid.SetColumnSpan(columnTitles.Children[2], 2);
        Children.Add(columnTitles);
        ContentControl? openPicker = null;
        for (var index = 0; index < ramp.Colors.Length; index++)
        {
            var at = index; var stop = ramp.Colors[at];
            var pickerSlot = inline ? new ContentControl { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch } : null;
            var pickingColor = false;
            var colorChanged = false;
            bool IsCurrent() => version == colorRowsVersion && at < ramp.Colors.Length;
            void PickColor(SKColor initial, Action<SKColor> change)
            {
                if (!IsCurrent() || pickerSlot == null) return;
                bool close = openPicker == pickerSlot;
                if (openPicker != null) { openPicker.IsVisible = false; openPicker.Content = null; }
                openPicker = close ? null : pickerSlot;
                if (close) return;
                var picker = new WorkingColorPicker(initial, Ui.WorkingProfile(profileOwner), Ui.DisplayProfile(profileOwner),
                    compact: true, colorMode: (profileOwner as MainWindow)?.Session?.Document.ColorMode ?? CanvasColorMode.RGB,
                    showSampleHint: false, showOriginal: false);
                colorChanged = false;
                picker.Changed += value =>
                {
                    pickingColor = true;
                    try { change(value); }
                    finally { pickingColor = false; }
                };
                pickerSlot.Content = picker;
                pickerSlot.IsVisible = true;
            }
            var color = PaintLayout.InlineColor(profileOwner, Ui.WorkingProfile(profileOwner), "GradientStopHex", "Gradient stop", stop.Color,
                value =>
                {
                    if (!IsCurrent()) return;
                    var stops = ramp.Colors.ToArray();
                    stops[at] = stops[at] with { Color = value };
                    if (Set(ramp with { Colors = stops }, pickingColor && colorChanged)) colorChanged = pickingColor;
                }, pickerSlot != null ? PickColor : null);
            var position = Percent("Position", preview.DisplayPosition(stop.Position), v =>
            {
                if (!IsCurrent()) return;
                var stops = ramp.Colors.ToArray();
                stops[at] = stops[at] with { Position = preview.DisplayPosition(v) };
                Set(ramp with { Colors = stops });
            }, out _);
            var opacity = Percent("Opacity at this stop", normalized.OpacityAt(stop.Position),
                v => { if (IsCurrent()) UpdateOpacityAtColor(at, v); }, out var opacityField);
            colorOpacities.Add(opacityField);
            Children.Add(PaintLayout.Columns(columns, 6, position, color, opacity, RemoveStop(ramp.Colors.Length > 2,
                () =>
                {
                    if (!IsCurrent()) return;
                    Set(ramp with { Colors = ramp.Colors.Where((_, i) => i != at).ToArray() });
                    Build();
                })));
            if (pickerSlot != null) Children.Add(pickerSlot);
        }
        BuildOpacityStops();
        Children.Add(opacityStops);
        SyncOpacityFields(normalized);
    }

    private void BuildOpacityStops()
    {
        var version = ++opacityRowsVersion;
        opacityStops.Children.Clear();
        opacityValues.Clear();
        opacityStops.Children.Add(Heading("Opacity stops", "Add opacity stop", ramp.Opacities.Length < StopLimit, () =>
        {
            if (version != opacityRowsVersion) return;
            Set(ramp with { Opacities = [..ramp.Opacities, new(.5, .5)] });
            BuildOpacityStops();
        }));
        var columns = inline ? "*,*,22" : OpacityColumns;
        opacityStops.Children.Add(PaintLayout.Columns(columns, 8, Caption("Position"), Caption("Opacity")));
        for (var index = 0; index < ramp.Opacities.Length; index++)
        {
            var at = index; var stop = ramp.Opacities[at];
            bool IsCurrent() => version == opacityRowsVersion && at < ramp.Opacities.Length;
            var value = Percent("Opacity", stop.Opacity, v => { if (IsCurrent()) SetOpacity(at, v); }, out var opacityField);
            opacityValues.Add(opacityField);
            var position = Percent("Position", preview.DisplayPosition(stop.Position), v =>
            {
                if (!IsCurrent()) return;
                var stops = ramp.Opacities.ToArray();
                stops[at] = stops[at] with { Position = preview.DisplayPosition(v) };
                Set(ramp with { Opacities = stops });
            }, out _);
            opacityStops.Children.Add(PaintLayout.Columns(columns, 8, position, value, RemoveStop(ramp.Opacities.Length > 2,
                () =>
                {
                    if (!IsCurrent()) return;
                    Set(ramp with { Opacities = ramp.Opacities.Where((_, i) => i != at).ToArray() });
                    BuildOpacityStops();
                })));
        }
    }

    private static TextBlock Caption(string label) => PaintLayout.Caption(Locale.T(label));

    private Control Percent(string label, double value, Action<double> changed, out NumericUpDown field)
    {
        field = Ui.Number(value * 100, 0, 100, v => changed(v / 100), width: 62, format: "{0:0.##} %");
        field.MinWidth = 0;
        field.Padding = default;
        field.BorderThickness = default;
        field.Background = Brushes.Transparent;
        field.Height = 24;
        field.VerticalContentAlignment = VerticalAlignment.Center;
        Avalonia.Automation.AutomationProperties.SetName(field, Locale.T(label));
        Locale.Tip(field, label);
        if (inline) field.Width = double.NaN;
        field.HorizontalAlignment = inline ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        return field;
    }

    private static Control Heading(string title, string addLabel, bool enabled, Action add) =>
        PaintLayout.Columns("*,26", 8, Ui.Label(Locale.T(title), weight: FontWeight.SemiBold), StopAction(Icons.Plus, addLabel, enabled, add));

    private static Button RemoveStop(bool enabled, Action remove) => StopAction(Icons.Trash, "Remove gradient stop", enabled, remove);

    private static Button StopAction(Icons.Icon icon, string label, bool enabled, Action action)
    {
        var button = Ui.IconButton(icon, label, action, 14);
        button.Classes.Add("gradient-stop-action");
        button.IsEnabled = enabled;
        button.Width = 26;
        button.MinWidth = 0;
        button.Height = 26;
        button.Padding = default;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        return button;
    }
    internal sealed class RampPreview : Control
    {
        private readonly RgbProfile profile;
        private readonly RgbProfile displayProfile;
        private Avalonia.Media.Imaging.Bitmap? bitmap;
        internal bool PairedStops { get; init; }
        internal double? SelectedPosition { get; set; }
        private GradientRamp stops = new();
        internal bool Reverse { get; set; }
        internal double DisplayPosition(double position) => Reverse ? 1 - position : position;
        public double Position(double x) => DisplayPosition(Math.Clamp((x-7)/Math.Max(1,Bounds.Width-14),0,1));
        public GradientRamp Ramp
        {
            set
            {
                stops=value;
                using var image = Pixels.NewWorkingColor(286, 1, ColorDepth.Eight, profile);
                var bytes = image.GetPixelSpan();
                for (var x = 0; x < image.Width; x++)
                {
                    var color = value.Sample(DisplayPosition(x / (image.Width - 1d))); var at = x * 4;
                    bytes[at] = (byte)(color.Red * color.Alpha / 255); bytes[at + 1] = (byte)(color.Green * color.Alpha / 255);
                    bytes[at + 2] = (byte)(color.Blue * color.Alpha / 255); bytes[at + 3] = color.Alpha;
                }
                var next = Ui.ToAvaloniaBitmap(image, 286, displayProfile); var old = bitmap; bitmap = next; old?.Dispose();
            }
        }
        public RampPreview(RgbProfile profile, RgbProfile displayProfile) { this.profile = profile; this.displayProfile = displayProfile; Height = 44; Width = 300; }
        public override void Render(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent,null,new Rect(Bounds.Size));
            var dark = new SolidColorBrush(Color.Parse("#555555")); var light = new SolidColorBrush(Color.Parse("#888888"));
            var bar=new Rect(7,10,Math.Max(1,Bounds.Width-14),24);
            for (double y=bar.Y; y<bar.Bottom; y+=8)
                for (double x=bar.X; x<bar.Right; x+=8)
                    context.DrawRectangle((((int)(x-bar.X)/8+(int)(y-bar.Y)/8)%2==0) ? dark : light,null,
                        new Rect(x,y,Math.Min(8,bar.Right-x),Math.Min(8,bar.Bottom-y)));
            if (bitmap != null) context.DrawImage(bitmap,bar);
            foreach (var stop in stops.Colors)
            {
                var color = new SKColor(stop.Color).ToDisplay(profile, displayProfile);
                context.DrawEllipse(new SolidColorBrush(color), ColorSwatch.NeedsEdge(color, Palette.Window.Color) ? ColorSwatch.ContrastPen : null,
                    new Point(bar.X+DisplayPosition(stop.Position)*bar.Width,8),5,5);
            }
            if (PairedStops)
            {
                if (SelectedPosition is {} selected)
                    context.DrawEllipse(null,new Pen(Palette.Accent,2),new Point(bar.X+DisplayPosition(selected)*bar.Width,8),6,6);
                return;
            }
            foreach (var stop in stops.Opacities)
            {
                byte level=(byte)Math.Round(stop.Opacity*255);
                var color = Color.FromRgb(level, level, level);
                context.DrawRectangle(new SolidColorBrush(color), ColorSwatch.NeedsEdge(color, Palette.Window.Color) ? ColorSwatch.ContrastPen : null,
                    new Rect(bar.X+DisplayPosition(stop.Position)*bar.Width-4,34,8,8),1,1);
            }
        }
    }
}
