using Avalonia;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private sealed record ShadowDrag(Layer Layer, LayerEffects Effects, ShadowEffect Shadow, LayerEffectKind Kind, int Index, SKMatrix Inverse);
    private ShadowDrag? shadowDrag;

    private bool ShadowHandle(out SKPoint origin, out SKPoint handle)
    {
        origin = handle = default;
        if (FilterWorkspaceActive || drag is not (Drag.None or Drag.Shadow) ||
            session is not { Tool: Tool.Move, CanEditEffects: true, IsEditingText: false, WarpEdit: null,
                ActiveLayer: { Pixels: { } pixels, Effects: { } effects, Visible: true } layer, SelectedEffect: { } selected } ||
            selected.LayerId != layer.Id || session.IsInteracting && drag != Drag.Shadow) return false;
        if (effects.Instance(selected.Kind, session.SelectedEffectIndex) is not { } item) return false;
        var shadow = selected.Kind switch
        {
            LayerEffectKind.DropShadow => item.Shadow,
            LayerEffectKind.InnerShadow => item.InnerShadow,
            _ => null
        };
        if (shadow is not { Enabled: true }) return false;
        // Offset the anchor from the middle resize grip. Use layer coordinates even after rotation or scaling.
        float x = pixels.Width * .66f, y = pixels.Height * .5f;
        var offset = shadow.Offset;
        origin = layer.Matrix.MapPoint(new SKPoint(x, y));
        handle = layer.Matrix.MapPoint(new SKPoint(x + (float)offset.X, y + (float)offset.Y));
        return true;
    }

    internal Point? ShadowGrip => ShadowHandle(out _, out var handle) ? ToScreen(handle) : null;

    private bool BeginShadow(Point screen)
    {
        if (ShadowGrip is not { } handle || Distance(handle, screen) > 10 ||
            session?.ActiveLayer is not { Effects: { } effects } layer ||
            session.SelectedEffect is not { Kind: var kind } || !layer.Matrix.TryInvert(out var inverse)) return false;
        if (effects.Instance(kind, session.SelectedEffectIndex) is not { } item) return false;
        shadowDrag = new(layer, effects, (kind == LayerEffectKind.DropShadow ? item.Shadow : item.InnerShadow)!, kind, session.SelectedEffectIndex, inverse);
        drag = Drag.Shadow;
        return true;
    }

    private void UpdateShadow(SKPoint position)
    {
        if (session == null || shadowDrag is not { } edit) return;
        var start = edit.Inverse.MapPoint(pressDocument);
        var end = edit.Inverse.MapPoint(position);
        var offset = edit.Shadow.Offset;
        double x = offset.X + (end.X - start.X), y = offset.Y + (end.Y - start.Y);
        double distance = Math.Sqrt(x * x + y * y);
        var next = start == end ? edit.Shadow : edit.Shadow with
        {
            Angle = distance < .001 ? edit.Shadow.Angle : Math.Atan2(y, -x) * 180 / Math.PI,
            Distance = Math.Min(ShadowEffect.MaxDistance, distance)
        };
        if (!session.IsInteracting)
        {
            if (next == edit.Shadow) return;
            session.BeginCanvasPropertyEdit("Edit " + LayerEffects.DisplayName(edit.Kind));
        }
        session.SetEffects(edit.Layer, edit.Effects.ReplaceInstance(edit.Kind, edit.Index, edit.Kind == LayerEffectKind.DropShadow
            ? new LayerEffects { Shadow = next } : new LayerEffects { InnerShadow = next }));
        InvalidateCanvas();
    }

    private void EndShadow(bool keep)
    {
        var edit = shadowDrag;
        shadowDrag = null;
        if (edit == null || session?.IsInteracting != true) return;
        if (keep && edit.Layer.Effects != edit.Effects) session.Commit();
        else session.Cancel();
        session.NotifyLayersChanged();
        InvalidateCanvas();
    }

    private void CaptureShadowHandle(List<Action<SKCanvas>> steps, SKMatrix view)
    {
        if (!ShadowHandle(out var origin, out var handle)) return;
        var start = view.MapPoint(origin);
        var end = view.MapPoint(handle);
        steps.Add(canvas =>
        {
            using var edge = new SKPaint { IsAntialias = true, Color = new SKColor(16, 24, 34, 185), StrokeWidth = 3 };
            using var white = new SKPaint { IsAntialias = true, Color = SKColors.White, StrokeWidth = 1 };
            using var fill = new SKPaint { IsAntialias = true, Color = Accent };
            canvas.DrawLine(start, end, edge);
            canvas.DrawLine(start, end, white);
            canvas.DrawCircle(start, 2.5f, edge);
            canvas.DrawCircle(start, 1.5f, white);
            canvas.DrawCircle(end, 7, edge);
            canvas.DrawCircle(end, 6, white);
            canvas.DrawCircle(end, 4, fill);
        });
    }
}
