using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Composa.ColorManagement;
using Composa.Filters;
using SkiaSharp;

namespace Composa.App.Controls;

/// <summary>Four circular hue boundaries. Drag a handle to change its falloff, or the band to translate it.</summary>
internal sealed class HueBandEditor : Control
{
    private HueBand band;
    private readonly Color[] hues;
    private readonly LinearGradientBrush original = Spectrum();
    private readonly LinearGradientBrush adjusted = Spectrum();
    private const int Segments = 72;
    private double shift;
    private bool inverted;
    internal double Shift { get => shift; set { if (shift == value) return; shift = value; UpdateSpectrum(); } }
    internal bool Inverted { get => inverted; set { if (inverted == value) return; inverted = value; UpdateSpectrum(); } }
    private int selected = 4, dragging = -1;
    private double pressX;
    private double[]? pressEdges;
    private HueBand before;
    public HueBand Band { get => band; set { band = value.Normalized(); UpdateSpectrum(); } }
    public event Action<HueBand>? Changed;
    private double Left => 6;
    private double TrackWidth => Math.Max(1, Bounds.Width - 12);
    private double X(double hue) => Left + HueBand.Wrap(hue) / 360 * TrackWidth;
    private double[] Edges => [band.Start, band.Start + band.FadeIn, band.Start + band.FadeIn + band.Width, band.Start + band.FadeIn + band.Width + band.FadeOut];
    public HueBandEditor(HueBand band, RgbProfile profile, RgbProfile displayProfile)
    {
        Height = 44; Focusable = true; Cursor = new Cursor(StandardCursorType.SizeWestEast);
        hues = Enumerable.Range(0, 360).Select(i =>
        {
            var color = new HsvColor(1, i, .85, .9).ToRgb();
            return new SKColor(color.R, color.G, color.B).ToDisplay(profile, displayProfile);
        }).ToArray();
        for (var i = 0; i <= Segments; i++)
        {
            var offset = i / (double)Segments;
            original.GradientStops.Add(new GradientStop(hues[(i * 5) % 360], offset));
            adjusted.GradientStops.Add(new GradientStop(Colors.Transparent, offset));
        }
        Band = band;
        Locale.Tip(this, "Drag the four handles to set the full hue range and its feathered edges. Drag elsewhere to move the band. Left/Right: 1°, Alt: 0.1°. Up/Down: choose handle. Escape: cancel drag.");
    }
    private static LinearGradientBrush Spectrum() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative)
    };

    private void UpdateSpectrum()
    {
        for (var i = 0; i <= Segments; i++)
        {
            var degrees = i * 5;
            var weight = band.Weight(degrees);
            if (inverted) weight = 1 - weight;
            adjusted.GradientStops[i].Color = hues[(int)HueBand.Wrap(degrees + shift * weight)];
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        context.DrawRectangle(original, null, new Rect(Left, 3, TrackWidth, 11), 3, 3);
        context.DrawRectangle(adjusted, null, new Rect(Left, 30, TrackWidth, 11), 3, 3);
        var edges = Edges;
        for (var i = 0; i < edges.Length; i++)
        {
            var x = X(edges[i]); IBrush brush = i == selected && IsFocused ? Palette.Accent : Brushes.White;
            if (i is 0 or 3) context.FillRectangle(brush, new Rect(x - 3, 20, 6, 4));
            else context.DrawLine(new Pen(brush, 2), new(x, 17), new(x, 27));
        }
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e); if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus(); pressX = e.GetPosition(this).X; pressEdges = Edges; before = band;
        selected = Enumerable.Range(0, 4).OrderBy(i => Math.Abs(X(pressEdges[i]) - pressX)).First();
        if (Math.Abs(X(pressEdges[selected]) - pressX) > 8) selected = 4;
        dragging = selected; e.Pointer.Capture(this); e.Handled = true; InvalidateVisual();
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e); if (dragging < 0 || pressEdges == null) return;
        var delta = (e.GetPosition(this).X - pressX) / TrackWidth * 360;
        SetEdges(pressEdges, dragging, delta); e.Handled = true;
    }
    private void SetEdges(double[] original, int handle, double delta)
    {
        var edges = original.ToArray();
        if (handle == 4) for (var i = 0; i < 4; i++) edges[i] += delta;
        else edges[handle] = Math.Clamp(edges[handle] + delta, handle == 0 ? edges[3] - 360 : edges[handle - 1], handle == 3 ? edges[0] + 360 : edges[handle + 1]);
        Band = new(edges[0], edges[1] - edges[0], edges[2] - edges[1], edges[3] - edges[2]); Changed?.Invoke(band);
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    { base.OnPointerReleased(e); dragging = -1; pressEdges = null; e.Pointer.Capture(null); e.Handled = true; }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); dragging = -1; pressEdges = null; }
    internal bool CancelDrag()
    {
        if (dragging < 0) return false;
        dragging = -1;
        pressEdges = null;
        Band = before;
        Changed?.Invoke(band);
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e); if (e.Handled) return;
        if (e.Key == Key.Escape && CancelDrag()) e.Handled = true;
        else if (e.Key is Key.Left or Key.Right)
        { SetEdges(Edges, selected, (e.Key == Key.Left ? -1 : 1) * (e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? .1 : 1)); e.Handled = true; }
        else if (e.Key is Key.Up or Key.Down) { selected = (selected + (e.Key == Key.Up ? 4 : 1)) % 5; InvalidateVisual(); e.Handled = true; }
    }
}
