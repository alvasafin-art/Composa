using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

internal sealed class VectorStopsEditor : StackPanel
{
    private sealed class Stop(double position, SKColor color) { public double Position = position; public SKColor Color = color; }
    private readonly List<Stop> stops = [];
    private readonly PaintValueField position;
    private readonly Button add, remove;
    private readonly Border alphaHost = new();
    public Border AlphaHost => alphaHost;
    private readonly GradientEditor.RampPreview strip;
    private readonly Action<GradientRamp> changed;
    private Stop selected;
    public event Action<SKColor>? SelectedColorChanged;
    public SKColor SelectedColor => selected.Color;
    public VectorStopsEditor(GradientRamp ramp, RgbProfile profile, RgbProfile display, Action<GradientRamp> changed)
    {
        this.changed = changed; Spacing = 8;
        var colors = ramp.Colors; var alpha = ramp.Opacities;
        if (colors.Select(x => x.Position).SequenceEqual(alpha.Select(x => x.Position)))
            for (int i = 0; i < colors.Length; i++) stops.Add(new(colors[i].Position, new SKColor(colors[i].Color).WithAlpha((byte)Math.Round(255 * alpha[i].Opacity))));
        else foreach (var p in colors.Select(x => x.Position).Concat(alpha.Select(x => x.Position)).Distinct().Order()) stops.Add(new(p, ramp.Sample(p)));
        selected = stops[0];
        strip = new(profile, display) { PairedStops = true, Width = PaintLayout.Width, Height = 38, Focusable = true, Name = "PaintRamp" };
        Locale.Tip(strip, "Click to add a stop. Drag a stop to move it.");
        strip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(strip).Properties.IsLeftButtonPressed) return;
            strip.Focus();
            double p = strip.Position(e.GetPosition(strip).X);
            var hit = stops.OrderBy(s => Math.Abs(s.Position - p)).ThenBy(s => s == selected).First();
            if (Math.Abs(hit.Position - p) * (strip.Bounds.Width - 14) <= 7) Select(hit); else AddAt(p);
            e.Pointer.Capture(strip); e.Handled = true;
        };
        strip.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured != strip) return;
            selected.Position = strip.Position(e.GetPosition(strip).X); Publish();
        };
        strip.PointerReleased += (_, e) => { if (e.Pointer.Captured == strip) { e.Pointer.Capture(null); } };
        void Insert()
        {
            var right = stops.Where(s => s.Position > selected.Position).MinBy(s => s.Position);
            var left = stops.Where(s => s.Position < selected.Position).MaxBy(s => s.Position);
            var neighbor = right?.Position ?? left?.Position ?? (selected.Position < .5 ? 1 : 0);
            AddAt((selected.Position + neighbor) / 2);
        }
        void Delete()
        {
            if (stops.Count <= 2) return;
            var old = selected;
            stops.Remove(old);
            selected = stops.MinBy(s => Math.Abs(s.Position - old.Position))!;
            Publish();
            SelectedColorChanged?.Invoke(selected.Color);
        }
        strip.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right)
            {
                var ordered = stops.OrderBy(s => s.Position).ToList();
                Select(ordered[Math.Clamp(ordered.IndexOf(selected) + (e.Key == Key.Left ? -1 : 1), 0, ordered.Count - 1)]);
            }
            else if (e.Key is Key.Delete or Key.Back) Delete();
            else if (e.Key == Key.Insert) Insert();
            else return;
            e.Handled = true;
        };
        Button Tool(Icons.Icon glyph, string label, Action click)
        {
            var button = Ui.IconButton(glyph, label, click, 15);
            button.MinHeight = button.MinWidth = 0;
            button.Height = button.Width = 28;
            button.Padding = default;
            button.CornerRadius = Palette.FieldRadius;
            return button;
        }
        add = Tool(Icons.Plus, "Add gradient stop", Insert);
        remove = Tool(new Icons.Icon("M5 12H19"), "Remove gradient stop", Delete);
        add.Name = "AddPaintStop";
        remove.Name = "RemovePaintStop";
        position = new PaintValueField("StopPosition", 42, text =>
        {
            if (!PaintValueField.TryNumber(text, 100, out var value)) return;
            selected.Position = value / 100;
            Publish();
        }) { TextAlignment = Avalonia.Media.TextAlignment.Right };
        var offset = PaintLayout.Input(PaintLayout.Columns("*,42,14", 1,
            PaintLayout.Caption(Locale.T("Position")), position, PaintLayout.Caption("%")));
        offset.Name = "StopPositionField";
        var opacity = PaintLayout.Input(PaintLayout.Columns("*,42,14", 1,
            PaintLayout.Caption(Locale.T("Alpha")), alphaHost, PaintLayout.Caption("%")));
        opacity.Name = "StopOpacityField";
        Locale.Tip(opacity, "Opacity at this stop");
        Children.Add(strip);
        Children.Add(PaintLayout.Columns("1.18*,*,28,28", 6, offset, opacity, remove, add));
        Refresh(false);
    }
    private GradientRamp Ramp() => new GradientRamp
    {
        Colors = stops.Select(s => new GradientColorStop(s.Position, (uint)s.Color | 0xff000000)).ToArray(),
        Opacities = stops.Select(s => new GradientOpacityStop(s.Position, s.Color.Alpha / 255d)).ToArray()
    }.Normalized();
    private void AddAt(double position)
    {
        if (stops.Count >= 64) return;
        var stop = new Stop(position, Ramp().Sample(position)); stops.Add(stop); selected = stop; Publish(); SelectedColorChanged?.Invoke(stop.Color);
    }
    private void Select(Stop stop)
    {
        selected = stop; Refresh(false); SelectedColorChanged?.Invoke(stop.Color);
    }
    private void Refresh(bool publish)
    {
        var ramp = Ramp(); strip.SelectedPosition = selected.Position; strip.Ramp = ramp; strip.InvalidateVisual();
        position.Show((selected.Position * 100).ToString("0.#"));
        add.IsEnabled = stops.Count < 64;
        remove.IsEnabled = stops.Count > 2;
        if (publish) changed(ramp);
    }
    private void Publish() => Refresh(true);
    public void SetColor(SKColor color) { selected.Color = color.WithAlpha(selected.Color.Alpha); Publish(); }
    public void SetOpacity(byte opacity)
    {
        selected.Color = selected.Color.WithAlpha(opacity); Publish(); SelectedColorChanged?.Invoke(selected.Color);
    }
}
