using Avalonia.Input;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum ModelHandle { None, Move, Rotate, Scale }

public sealed partial class CanvasView
{
    private SceneModelDraft? sceneModelDraft;
    private ViewportImage? modelGestureImage;
    private SKRect modelGestureSource;

    internal void ShowSceneModelGesture(SKBitmap? pixels, bool invalidate = true)
    {
        if (modelGestureImage == null && pixels == null) return;
        modelGestureImage?.Release();
        modelGestureImage = pixels == null ? null : new ViewportImage(pixels, ownsPixels: true);
        modelGestureSource = pixels == null ? default : pixels.Info.Rect;
        if (invalidate) InvalidateCanvas();
    }

    private bool sceneModelPlace, sceneModelBefore;
    private ModelHandle modelHandle;
    private SceneModelControls? modelStart;
    internal CameraGesturePaint? LatestSceneModelPaint { get; set; }
    internal Action<SKPoint>? ModelPlace;
    internal Action<SceneModelControls, bool>? ModelChanged;
    internal Action<bool>? ModelEnded;

    internal void ShowSceneModel(SceneModelDraft? draft, bool place, bool before)
    {
        if (!ReferenceEquals(sceneModelDraft, draft) || before)
            ShowSceneModelGesture(null, invalidate: false);
        sceneModelDraft = draft;
        sceneModelPlace = place;
        sceneModelBefore = before;
        if (draft == null) LatestSceneModelPaint = null;
        InvalidateCanvas();
        UpdateCursor();
    }

    private SKPoint ModelPosition(SceneModelControls state)
    {
        var doc = sceneModelDraft!.Reference;
        return new(state.Position.X * doc.Width, state.Position.Y * doc.Height);
    }

    private static SKPoint RotationMarker(SKPoint basePoint) => new(basePoint.X - 39, basePoint.Y - 40);
    private static SKPoint ScaleMarker(SKPoint basePoint) => new(basePoint.X + 39, basePoint.Y - 40);

    private void BeginModelPointer()
    {
        if (sceneModelDraft is not { Ready: true } draft || sceneModelBefore) return;
        if (sceneModelPlace) { ModelPlace?.Invoke(pressDocument); return; }
        var p = ToScreen(ModelPosition(draft.Controls));
        var a = new SKPoint((float)p.X, (float)p.Y);
        var click = new SKPoint((float)pressScreen.X, (float)pressScreen.Y);
        modelHandle = SKPoint.Distance(click, a) < 18 ? ModelHandle.Move :
            SKPoint.Distance(click, RotationMarker(a)) < 15 ? ModelHandle.Rotate :
            SKPoint.Distance(click, ScaleMarker(a)) < 15 ? ModelHandle.Scale : ModelHandle.None;
        if (modelHandle == ModelHandle.None) return;
        modelStart = draft.Controls;
        drag = Drag.SceneModel;
    }

    private void ContinueModelPointer(SKPoint target)
    {
        if (sceneModelDraft is not { } draft || modelStart is not { } start) return;
        var size = draft.Reference;
        var translate = target - pressDocument;
        var updated = modelHandle switch
        {
            ModelHandle.Move => start with { Position = start.Position + new SKPoint(translate.X / size.Width, translate.Y / size.Height) },
            ModelHandle.Rotate => start with { Yaw = Wrap(start.Yaw + translate.X * (float)UnitsPerPixel * 1.65f) },
            ModelHandle.Scale => start with { Size = start.Size * MathF.Exp((translate.X - translate.Y) * (float)UnitsPerPixel / 120) },
            _ => start
        };
        ModelChanged?.Invoke(updated, true);
        static float Wrap(float degrees) => (degrees % 360 + 540) % 360 - 180;
    }

    private void EndModelPointer(bool keep)
    {
        if (sceneModelDraft is not { } draft || modelStart is not { } start) return;
        modelStart = null;
        modelHandle = ModelHandle.None;
        ModelChanged?.Invoke(keep ? draft.Controls : start, false);
    }

    private bool ModelKey(KeyEventArgs args)
    {
        if (args.Key == Key.Escape) { if (drag == Drag.SceneModel) CancelInteraction(); else ModelEnded?.Invoke(false); return true; }
        if (args.Key == Key.Enter && !IsDragging) { ModelEnded?.Invoke(true); return true; }
        return false;
    }

    private void CaptureSceneModelOverlay(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        if (sceneModelDraft is not { Ready: true } draft || sceneModelBefore) return;
        var p = view.MapPoint(ModelPosition(draft.Controls));
        var orbit = RotationMarker(p);
        var scale = ScaleMarker(p);
        var placing = sceneModelPlace;
        steps.Add(canvas =>
        {
            using var line = new SKPaint { Color = new SKColor(64, 170, 255), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.7f * hair };
            using var fill = new SKPaint { Color = new SKColor(18, 27, 41), IsAntialias = true };
            if (!placing)
            {
                canvas.DrawLine(p, orbit, line);
                canvas.DrawLine(p, scale, line);
                canvas.DrawCircle(orbit, 10, fill);
                canvas.DrawCircle(orbit, 10, line);
                var square = SKRect.Create(scale.X - 8, scale.Y - 8, 16, 16);
                canvas.DrawRect(square, fill);
                canvas.DrawRect(square, line);
                canvas.DrawLine(new(scale.X - 4, scale.Y + 4), new(scale.X + 4, scale.Y - 4), line);
            }
            canvas.DrawCircle(p, 9, fill);
            canvas.DrawCircle(p, 9, line);
            canvas.DrawLine(p.X - 13, p.Y, p.X + 13, p.Y, line);
            canvas.DrawLine(p.X, p.Y - 13, p.X, p.Y + 13, line);
        });
    }
}
