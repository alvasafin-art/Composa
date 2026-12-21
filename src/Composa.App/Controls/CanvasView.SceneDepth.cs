using Avalonia.Input;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum SceneDepthPointer { None, Pick, PlaceLight, AimLight, NewLight }

public sealed partial class CanvasView
{
    private SceneDepthDraft? depthDraft;
    private SceneDepthPointer depthPointer;
    private SKPoint? depthPin;
    private SceneDepthEffect? lightDragStart;
    private bool depthBefore;
    internal bool DepthEditBusy { get; set; }
    private SceneDepthPointer lightDrag;
    internal CameraGesturePaint? LatestSceneLightPaint { get; set; }
    private ViewportImage? lightGestureImage;
    private SKRect lightGestureSource;
    internal bool HasDepthGesture => lightGestureImage != null;

    internal void ShowSceneLightGesture(SKBitmap? pixels)
    {
        if (lightGestureImage == null && pixels == null) return;
        lightGestureImage?.Release();
        lightGestureImage = pixels == null ? null : new ViewportImage(pixels, ownsPixels: true);
        lightGestureSource = pixels == null ? default : pixels.Info.Rect;
        InvalidateCanvas();
    }

    internal Action<SKPoint>? DepthPicked;
    internal Action<SKPoint, bool>? DepthLightPoint;
    internal Action<SKPoint>? DepthLightAdded;
    internal Action<int>? DepthLightSelected;
    private int depthLightIndex;
    internal Action<bool>? DepthFinished;
    internal Action<SKRect?>? DepthDraftChanged;

    internal void ShowDepthEdit(SceneDepthDraft? draft, SceneDepthPointer tool = SceneDepthPointer.None,
        SKPoint? pin = null, bool before = false, int lightIndex = 0)
    {
        var changedDraft = depthDraft != draft;
        depthDraft = draft;
        depthPointer = tool;
        depthPin = pin;
        depthBefore = before;
        depthLightIndex = draft == null ? 0 : Math.Clamp(lightIndex, 0, Math.Max(0, draft.Controls.LightCount - 1));
        if (changedDraft || draft?.Kind is not (SceneDepthKind.SceneLight or SceneDepthKind.Fog or SceneDepthKind.RangeMask))
        {
            LatestSceneLightPaint = null;
            ShowSceneLightGesture(null);
        }
        InvalidateCanvas();
        UpdateCursor();
    }

    private void BeginDepthPointer()
    {
        if (depthDraft?.CanApply != true || depthBefore || DepthEditBusy) return;
        if (depthPointer == SceneDepthPointer.Pick)
        {
            DepthPicked?.Invoke(pressDocument);
            return;
        }
        if (depthPointer == SceneDepthPointer.NewLight)
        {
            DepthLightAdded?.Invoke(pressDocument);
            return;
        }
        if (depthDraft.DirectionalLight || depthDraft.Controls.LightCount == 0) return;
        var nearest = Enumerable.Range(0, depthDraft.Controls.LightCount)
            .MinBy(index => SKPoint.Distance(pressDocument, DepthLightPosition(depthDraft.Controls.LightAt(index).Position)));
        var first = SKPoint.Distance(pressDocument, DepthLightPosition(depthDraft.Controls.LightAt(nearest).Position)) * UnitsPerPixel;
        var lamp = depthDraft.Controls.LightAt(depthLightIndex);
        var second = lamp.Rays > 0 ? SKPoint.Distance(pressDocument, DepthLightPosition(lamp.Aim)) * UnitsPerPixel : double.PositiveInfinity;
        lightDrag = Math.Min(first, second) <= 15
            ? first <= second ? SceneDepthPointer.PlaceLight : SceneDepthPointer.AimLight : depthPointer;
        if (lightDrag is not (SceneDepthPointer.PlaceLight or SceneDepthPointer.AimLight)) return;
        if (first <= 15 && lightDrag == SceneDepthPointer.PlaceLight && nearest != depthLightIndex)
            DepthLightSelected?.Invoke(nearest);
        lightDragStart = depthDraft.Effect;
        drag = Drag.SceneDepth;
        ContinueDepthPointer(pressDocument);
    }

    private void ContinueDepthPointer(SKPoint to)
    {
        if (depthDraft == null || lightDragStart == null) return;
        DepthLightPoint?.Invoke(to, lightDrag == SceneDepthPointer.AimLight);
    }

    private void EndDepthPointer(bool keep)
    {
        if (!keep && depthDraft != null && lightDragStart is { } before)
        {
            depthDraft.Restore(before);
            DepthDraftChanged?.Invoke(null);
        }
        lightDragStart = null;
        lightDrag = SceneDepthPointer.None;
        if (keep && depthDraft?.Kind == SceneDepthKind.SceneLight) DepthDraftChanged?.Invoke(null);
    }

    private SKPoint DepthLightPosition(SKPoint normalized)
    {
        var source = depthDraft!.Parent.Document;
        return new(normalized.X * source.Width, normalized.Y * source.Height);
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
        var controls = depthDraft?.Controls;
        var markers = Enumerable.Range(0, depthDraft?.DirectionalLight == true ? 0 : controls?.LightCount ?? 0).Select(index =>
        {
            var lamp = controls!.LightAt(index);
            return (Position: view.MapPoint(DepthLightPosition(lamp.Position)), Aim: view.MapPoint(DepthLightPosition(lamp.Aim)),
                Active: index == depthLightIndex, Rays: lamp.Rays > 0 || index == depthLightIndex && depthPointer == SceneDepthPointer.AimLight);
        }).ToArray();
        if (position == null && markers.Length == 0) return;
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
            foreach (var (lampPoint, aimPoint, active, rays) in markers)
            {
                using var fill = new SKPaint { Color = new SKColor(17, 25, 34), IsAntialias = true };
                line.Color = active ? new SKColor(255, 209, 115) : SKColors.White;
                if (rays)
                {
                    using var aim = new SKPath();
                    aim.AddPoly([new(aimPoint.X, aimPoint.Y - 7), new(aimPoint.X + 7, aimPoint.Y), new(aimPoint.X, aimPoint.Y + 7), new(aimPoint.X - 7, aimPoint.Y)], true);
                    canvas.DrawLine(lampPoint, aimPoint, outline);
                    canvas.DrawLine(lampPoint, aimPoint, line);
                    canvas.DrawPath(aim, fill);
                    canvas.DrawPath(aim, line);
                }
                canvas.DrawCircle(lampPoint, 8, fill);
                canvas.DrawCircle(lampPoint, 8, line);
                for (var i = 0; i < 8; i++)
                {
                    var angle = i * MathF.PI / 4;
                    var direction = new SKPoint(MathF.Cos(angle), MathF.Sin(angle));
                    canvas.DrawLine(lampPoint + new SKPoint(direction.X * 11, direction.Y * 11),
                        lampPoint + new SKPoint(direction.X * 15, direction.Y * 15), line);
                }
            }
        });
    }
}
