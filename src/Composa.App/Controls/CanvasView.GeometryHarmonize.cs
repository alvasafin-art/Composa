using Avalonia.Input;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum HarmonizeHandle { None, AutoPlane, Plane, First, Second, Light, End }

public sealed partial class CanvasView
{
    private GeometryHarmonizeSettings? geometryHarmonize;
    private HarmonizeHandle harmonizeTool, harmonizeDrag;
    private GeometryHarmonizeSettings? beforeHarmonizeDrag;
    internal Action<HarmonizeHandle, SKPoint>? HarmonizePoint;
    internal Action<GeometryHarmonizeSettings>? HarmonizeRestore;
    internal Action<bool>? HarmonizeFinished;
    internal Action? HarmonizeSettled;
    internal CameraGesturePaint? LatestHarmonizePaint { get; set; }

    internal void ShowGeometryHarmonize(GeometryHarmonizeSettings? settings, HarmonizeHandle tool)
    {
        geometryHarmonize = settings;
        if (settings == null) LatestHarmonizePaint = null;
        harmonizeTool = tool;
        InvalidateCanvas();
        UpdateCursor();
    }

    private void BeginHarmonizePointer()
    {
        if (geometryHarmonize is not { } settings) return;
        if (harmonizeTool is HarmonizeHandle.AutoPlane or HarmonizeHandle.Plane)
        {
            HarmonizePoint?.Invoke(harmonizeTool, pressDocument);
            return;
        }
        var candidates = new[] { (HarmonizeHandle.First, settings.First), (HarmonizeHandle.Second, settings.Second),
            (HarmonizeHandle.Light, settings.Light), (HarmonizeHandle.End, settings.End) };
        var selected = candidates.OrderBy(item => SKPoint.Distance(item.Item2, pressDocument)).First();
        harmonizeDrag = harmonizeTool == HarmonizeHandle.None && SKPoint.Distance(selected.Item2, pressDocument) * UnitsPerPixel <= 16
            ? selected.Item1 : harmonizeTool;
        if (harmonizeDrag == HarmonizeHandle.None) return;
        beforeHarmonizeDrag = settings;
        drag = Drag.Harmonize;
        ContinueHarmonizePointer(pressDocument);
    }

    private void ContinueHarmonizePointer(SKPoint point) => HarmonizePoint?.Invoke(harmonizeDrag, point);
    private void EndHarmonizePointer(bool keep)
    {
        if (!keep && beforeHarmonizeDrag is { } before) HarmonizeRestore?.Invoke(before);
        beforeHarmonizeDrag = null;
        harmonizeDrag = HarmonizeHandle.None;
        HarmonizeSettled?.Invoke();
    }

    private bool HarmonizeKey(KeyEventArgs args)
    {
        if (args.Key == Key.Escape) { if (drag == Drag.Harmonize) CancelInteraction(); else HarmonizeFinished?.Invoke(false); return true; }
        if (args.Key == Key.Enter && !IsDragging) { HarmonizeFinished?.Invoke(true); return true; }
        return false;
    }

    private void CaptureHarmonizeOverlay(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        if (geometryHarmonize is not { } state) return;
        var corners = state.Plane.Corners.Select(view.MapPoint).ToArray();
        var marks = new[] { view.MapPoint(state.First), view.MapPoint(state.Second), view.MapPoint(state.Light), view.MapPoint(state.End) };
        if (!marks.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y))) return;
        var center = view.MapPoint(state.Anchor);
        steps.Add(canvas =>
        {
            using var path = new SKPath();
            path.MoveTo(corners[0]);
            foreach (var point in corners.Skip(1)) path.LineTo(point);
            path.Close();
            using var pen = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true, StrokeWidth = 1.25f * hair, Color = Accent };
            canvas.DrawPath(path, pen);
            pen.Color = new SKColor(255, 208, 119);
            canvas.DrawLine(marks[2], center, pen);
            canvas.DrawLine(center, marks[3], pen);
            using var fill = new SKPaint { IsAntialias = true, Color = new SKColor(14, 24, 36) };
            for (var i = 0; i < marks.Length; i++)
            {
                var at = marks[i];
                pen.Color = i < 2 ? SKColors.White : i == 2 ? new SKColor(255, 207, 108) : Accent;
                if (i == 3)
                {
                    var rect = new SKRect(at.X - 5, at.Y - 5, at.X + 5, at.Y + 5);
                    canvas.DrawRect(rect, fill);
                    canvas.DrawRect(rect, pen);
                }
                else { canvas.DrawCircle(at, i == 2 ? 9 : 5, fill); canvas.DrawCircle(at, i == 2 ? 9 : 5, pen); }
            }
        });
    }
}
