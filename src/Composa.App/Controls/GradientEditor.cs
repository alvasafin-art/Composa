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
    private readonly ContentControl presetPicker = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Control presetBar;
    private readonly StackPanel opacityStops = new() { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
    private readonly List<NumericUpDown> colorOpacities = [];
    private readonly List<NumericUpDown> opacityValues = [];
    private const int StopLimit = 64;
    private const string ColorColumns = "62,84,*,26", OpacityColumns = "62,*,26";
    private int movingStop = -1;
    private bool moveOpacity, syncingOpacity;
    public GradientEditor(Window owner, GradientRamp ramp, Action<GradientRamp> changed, Window? profileOwner = null,
        bool reverse = false, Action<bool>? reverseChanged = null)
    {
        this.profileOwner = profileOwner ?? owner; this.ramp = ramp.Normalized(); this.changed = changed;
        preview = new(Ui.WorkingProfile(profileOwner ?? owner), Ui.DisplayProfile(profileOwner ?? owner))
        {
            Width = double.NaN, Reverse = reverse, Margin = new Thickness(0, 0, 0, 9)
        };
        Width = 304;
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
            }
            e.Pointer.Capture(preview); e.Handled=true;
        };
        preview.PointerMoved += (_,e) =>
        {
            if(movingStop<0 || e.Pointer.Captured!=preview) return;
            double position=preview.Position(e.GetPosition(preview).X);
            if(moveOpacity)
            {
                var stops=ramp.Opacities.ToArray(); stops[movingStop]=stops[movingStop] with { Position=position }; Set(ramp with { Opacities=stops });
            }
            else
            {
                var stops=ramp.Colors.ToArray(); stops[movingStop]=stops[movingStop] with { Position=position }; Set(ramp with { Colors=stops });
            }
        };
        preview.PointerReleased += (_,e) => { if(e.Pointer.Captured==preview) e.Pointer.Capture(null); };
        preview.PointerCaptureLost += (_,_) => { if(movingStop>=0) { movingStop=-1; Build(); } };
        Locale.Tip(preview,"Click to add a stop or drag to move it. Color above, opacity below.");
        Build();
    }
    private void Set(GradientRamp next)
    {
        ramp = next;
        var normalized = next.Normalized();
        preview.Ramp = normalized;
        preview.InvalidateVisual();
        SyncOpacityFields(normalized);
        changed(normalized);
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
        if (syncingOpacity) return;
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
        if (syncingOpacity) return;
        var stops = ramp.Opacities.ToArray();
        stops[index] = stops[index] with { Opacity = value };
        Set(ramp with { Opacities = stops });
    }

    private void Build()
    {
        Children.Clear();
        colorOpacities.Clear();
        var normalized = ramp.Normalized();
        const string custom = "Custom gradient";
        var preset = GradientRamp.Presets.FirstOrDefault(p => p.Value == ramp).Key ?? custom;
        var presets = Ui.Combo(new[] { custom }.Concat(GradientRamp.Presets.Keys).ToArray(), preset, Locale.T,
            s => { if (s != custom) { Set(GradientRamp.Presets[s]); Build(); } }, double.NaN);
        presets.HorizontalAlignment = HorizontalAlignment.Stretch;
        presets.Height = 28;
        presetPicker.Content = presets;
        Children.Add(presetBar);
        preview.Ramp = normalized;
        Children.Add(preview);
        Children.Add(Heading("Color stops", "Add color stop", ramp.Colors.Length < StopLimit, () =>
        {
            var color = (uint)ramp.Normalized().Sample(.5) | 0xFF000000;
            Set(ramp with { Colors = [..ramp.Colors, new(.5, color)] });
            Build();
        }));
        var columnTitles = PaintLayout.Columns(ColorColumns, 6, Caption("Position"), Caption("Color"), Caption("Opacity"));
        Grid.SetColumnSpan(columnTitles.Children[2], 2);
        Children.Add(columnTitles);
        for (var index = 0; index < ramp.Colors.Length; index++)
        {
            var at = index; var stop = ramp.Colors[at];
            var color = PaintLayout.InlineColor(profileOwner, Ui.WorkingProfile(profileOwner), "GradientStopHex", "Gradient stop", stop.Color,
                value =>
                {
                    var stops = ramp.Colors.ToArray();
                    stops[at] = stops[at] with { Color = value };
                    Set(ramp with { Colors = stops });
                });
            var position = Percent("Position", preview.DisplayPosition(stop.Position), v =>
            {
                var stops = ramp.Colors.ToArray();
                stops[at] = stops[at] with { Position = preview.DisplayPosition(v) };
                Set(ramp with { Colors = stops });
            }, out _);
            var opacity = Percent("Opacity at this stop", normalized.OpacityAt(stop.Position), v => UpdateOpacityAtColor(at, v), out var opacityField);
            colorOpacities.Add(opacityField);
            Children.Add(PaintLayout.Columns(ColorColumns, 6, position, color, opacity, RemoveStop(ramp.Colors.Length > 2,
                () => { Set(ramp with { Colors = ramp.Colors.Where((_, i) => i != at).ToArray() }); Build(); })));
        }
        BuildOpacityStops();
        Children.Add(opacityStops);
        SyncOpacityFields(normalized);
    }

    private void BuildOpacityStops()
    {
        opacityStops.Children.Clear();
        opacityValues.Clear();
        opacityStops.Children.Add(Heading("Opacity stops", "Add opacity stop", ramp.Opacities.Length < StopLimit, () =>
        {
            Set(ramp with { Opacities = [..ramp.Opacities, new(.5, .5)] });
            BuildOpacityStops();
        }));
        opacityStops.Children.Add(PaintLayout.Columns(OpacityColumns, 8, Caption("Position"), Caption("Opacity")));
        for (var index = 0; index < ramp.Opacities.Length; index++)
        {
            var at = index; var stop = ramp.Opacities[at];
            var value = Percent("Opacity", stop.Opacity, v => SetOpacity(at, v), out var opacityField);
            opacityValues.Add(opacityField);
            var position = Percent("Position", preview.DisplayPosition(stop.Position), v =>
            {
                var stops = ramp.Opacities.ToArray();
                stops[at] = stops[at] with { Position = preview.DisplayPosition(v) };
                Set(ramp with { Opacities = stops });
            }, out _);
            opacityStops.Children.Add(PaintLayout.Columns(OpacityColumns, 8, position, value, RemoveStop(ramp.Opacities.Length > 2,
                () => { Set(ramp with { Opacities = ramp.Opacities.Where((_, i) => i != at).ToArray() }); BuildOpacityStops(); })));
        }
    }

    private static TextBlock Caption(string label) => PaintLayout.Caption(Locale.T(label));

    private static Control Percent(string label, double value, Action<double> changed, out NumericUpDown field)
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
        field.HorizontalAlignment = HorizontalAlignment.Left;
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
