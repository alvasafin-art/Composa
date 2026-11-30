using Avalonia.Input;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum SceneDepthPointer { None, Pick, Add, Subtract }

public sealed partial class CanvasView
{
    private SceneDepthDraft? depthDraft;
    private SceneDepthPointer depthPointer;
    private SKPoint? depthPin;
    private SKPoint depthPrevious;
    private Composa.Model.SceneDepthEffect? depthStrokeStart;
    private float depthBrushRadius;
    private bool depthBefore;

    internal Action<SKPoint>? DepthPicked;
    internal Action<bool>? DepthFinished;
    internal Action<SKRect?>? DepthDraftChanged;

    internal void ShowDepthEdit(SceneDepthDraft? draft, SceneDepthPointer tool = SceneDepthPointer.None,
        SKPoint? pin = null, float brushRadius = 20, bool before = false)
    {
        depthDraft = draft;
        depthPointer = tool;
        depthPin = pin;
        depthBrushRadius = brushRadius;
        depthBefore = before;
        InvalidateCanvas();
        UpdateCursor();
    }

    private void BeginDepthPointer()
    {
        if (depthDraft?.CanApply != true || depthBefore) return;
        if (depthPointer == SceneDepthPointer.Pick)
        {
            DepthPicked?.Invoke(pressDocument);
            return;
        }
        if (depthPointer is not (SceneDepthPointer.Add or SceneDepthPointer.Subtract)) return;
        depthStrokeStart = depthDraft.Effect;
        depthPrevious = pressDocument;
        drag = Drag.SceneDepth;
        ContinueDepthPointer(pressDocument);
    }

    private void ContinueDepthPointer(SKPoint to)
    {
        if (depthDraft == null || depthStrokeStart == null) return;
        depthDraft.Paint(depthPrevious, to, depthBrushRadius, depthPointer == SceneDepthPointer.Add);
        var dirty = new SKRect(Math.Min(depthPrevious.X, to.X), Math.Min(depthPrevious.Y, to.Y),
            Math.Max(depthPrevious.X, to.X), Math.Max(depthPrevious.Y, to.Y));
        var extra = depthBrushRadius + 3 + (float)(depthDraft.Effect?.SamplingMargin ?? 0);
        dirty.Inflate(extra, extra);
        depthPrevious = to;
        DepthDraftChanged?.Invoke(dirty);
    }

    private void EndDepthPointer(bool keep)
    {
        if (!keep && depthDraft != null && depthStrokeStart is { } before)
        {
            depthDraft.Restore(before);
            DepthDraftChanged?.Invoke(null);
        }
        depthStrokeStart = null;
    }

    private bool HandleDepthKey(KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            CancelInteraction();
            DepthFinished?.Invoke(false);
            return true;
        }
        if (args.Key == Key.Enter && !IsDragging) { DepthFinished?.Invoke(true); return true; }
        return false;
    }

    private void CaptureDepthOverlay(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        if (depthBefore) return;
        var position = depthPin is { } pinned ? view.MapPoint(pinned) : (SKPoint?)null;
        var drawBrush = cursorInside && depthPointer is SceneDepthPointer.Add or SceneDepthPointer.Subtract;
        var pen = view.MapPoint(currentDocument);
        var radius = depthBrushRadius * view.ScaleX;
        steps.Add(canvas =>
        {
            using var outline = new SKPaint { Color = new SKColor(15, 24, 38), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f * hair };
            using var line = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f * hair };
            if (position is { } mark)
            {
                canvas.DrawCircle(mark, 10, outline);
                line.Color = Accent;
                canvas.DrawCircle(mark, 10, line);
                canvas.DrawLine(mark.X - 15, mark.Y, mark.X + 15, mark.Y, line);
                canvas.DrawLine(mark.X, mark.Y - 15, mark.X, mark.Y + 15, line);
            }
            if (drawBrush)
            {
                canvas.DrawCircle(pen, radius, outline);
                line.Color = SKColors.White;
                canvas.DrawCircle(pen, radius, line);
            }
        });
    }
}
