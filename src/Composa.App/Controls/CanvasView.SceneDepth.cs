using Avalonia.Input;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum SceneDepthPointer { None, Pick, Add, Subtract, PlaceLight, AimLight, NewLight }

public sealed partial class CanvasView
{
    private SceneDepthDraft? depthDraft;
    private SceneDepthPointer depthPointer;
    private SKPoint? depthPin;
    private SKPoint depthPrevious;
    private Composa.Model.SceneDepthEffect? depthStrokeStart;
    private float depthBrushRadius;
    private float depthBrushHardness;
    private bool DepthBrushActive => depthDraft != null && !depthBefore &&
        depthPointer is SceneDepthPointer.Add or SceneDepthPointer.Subtract;
    private bool depthBefore;
    internal bool DepthEditBusy { get; set; }
    private bool showLightMask;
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
        SKPoint? pin = null, float brushRadius = 20, bool before = false, bool obstacles = false, int lightIndex = 0, float hardness = 1)
    {
        var changedDraft = depthDraft != draft;
        depthDraft = draft;
        depthPointer = tool;
        depthPin = pin;
        depthBrushRadius = brushRadius;
        depthBrushHardness = hardness;
        depthBefore = before;
        showLightMask = obstacles;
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
        lightDrag = SceneDepthPointer.None;
        if (!depthDraft.DirectionalLight && depthDraft.Controls.LightCount > 0 && depthPointer is not (SceneDepthPointer.Add or SceneDepthPointer.Subtract))
        {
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
        }
        else if (depthPointer is not (SceneDepthPointer.Add or SceneDepthPointer.Subtract)) return;
        depthStrokeStart = depthDraft.Effect;
        depthPrevious = pressDocument;
        drag = Drag.SceneDepth;
        ContinueDepthPointer(pressDocument);
    }

    private void ContinueDepthPointer(SKPoint to)
    {
        if (depthDraft == null || depthStrokeStart == null) return;
        if (lightDrag != SceneDepthPointer.None)
        {
            DepthLightPoint?.Invoke(to, lightDrag == SceneDepthPointer.AimLight);
            return;
        }
        depthDraft.Paint(depthPrevious, to, depthBrushRadius, depthPointer == SceneDepthPointer.Add, depthLightIndex, depthBrushHardness);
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
        var bounds = depthDraft?.Parent.Document.Bounds;
        var drawBrush = DepthBrushActive && cursorInside && new Avalonia.Rect(Bounds.Size).Contains(cursorScreen) &&
            bounds is { } area && ((SKRect)area).Contains(currentDocument.X, currentDocument.Y);
        var pen = view.MapPoint(currentDocument);
        var radius = depthBrushRadius * view.ScaleX;
        var controls = depthDraft?.Controls;
        var markers = Enumerable.Range(0, depthDraft?.DirectionalLight == true ? 0 : controls?.LightCount ?? 0).Select(index =>
        {
            var lamp = controls!.LightAt(index);
            return (Position: view.MapPoint(DepthLightPosition(lamp.Position)), Aim: view.MapPoint(DepthLightPosition(lamp.Aim)),
                Active: index == depthLightIndex, Rays: lamp.Rays > 0 || index == depthLightIndex && depthPointer == SceneDepthPointer.AimLight);
        }).ToArray();
        var obstacleMask = showLightMask ? depthDraft?.Effect?.ForLight(depthDraft.DirectionalLight ? depthLightIndex : 0) : null;
        steps.Add(canvas =>
        {
            if (obstacleMask is { Brush: { } obstacle, BrushPlacement: { } placement })
            {
                using var grey = SKColorFilter.CreateLumaColor();
                using var tint = SKColorFilter.CreateBlendMode(new SKColor(255, 100, 140, 120), SKBlendMode.SrcIn);
                using var combined = SKColorFilter.CreateCompose(tint, grey);
                using var overlay = new SKPaint { ColorFilter = combined };
                canvas.Save();
                canvas.Concat(placement.Matrix(obstacle.Width, obstacle.Height).PostConcat(view));
                canvas.DrawImage(Pixels.ImageOf(obstacle), 0, 0, new SKSamplingOptions(SKFilterMode.Linear), overlay);
                canvas.Restore();
            }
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
            if (drawBrush)
            {
                canvas.DrawCircle(pen, radius, outline);
                line.Color = SKColors.White;
                canvas.DrawCircle(pen, radius, line);
            }
        });
    }
}
