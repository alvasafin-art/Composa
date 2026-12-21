using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private static readonly SKColor Accent = new(0x3D, 0x9B, 0xFF);

    private void CaptureMoveTargets(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        void Frame(Layer layer, SKColor color, float width)
        {
            var bounds = EditorSession.AlignmentBounds(layer);
            if (bounds.IsEmpty) return;
            var points = (layer.Pixels != null ? layer.ControlTransform.FrameCorners() : Corners(bounds))
                .Select(point => view.MapPoint(point)).ToArray();
            steps.Add(canvas =>
            {
                using var path = new SKPath();
                path.MoveTo(points[0]);
                for (var index = 1; index < points.Length; index++) path.LineTo(points[index]);
                path.Close();
                using var paint = new SKPaint { Color = color, StrokeWidth = width * hair,
                    Style = SKPaintStyle.Stroke, IsAntialias = true };
                canvas.DrawPath(path, paint);
            });
        }

        var anchor = session!.AlignmentAnchor;
        if (contextLayerId is { } targetId && session.Document.Find(targetId) is { } target)
            Frame(target, Accent, 2);
        else if (cursorInside && moveHover is { } id && session.Document.Find(id) is { } hover && hover.Id != anchor?.Id &&
            (!ShowTransformControls || session.Document.SelectedLayerIds.Count != 1 || hover.Id != session.Document.ActiveLayerId))
            Frame(hover, Accent, 1.5f);
        if (anchor != null) Frame(anchor, new SKColor(20, 117, 227), 3);
    }


    /// <summary>Captures the tool overlay as a drawing closure over immutable values, safe to run on the render thread.</summary>
    private Action<SKCanvas>? CaptureOverlay(SKMatrix view)
    {
        if (session == null) return null;
        var steps = new List<Action<SKCanvas>>();
        var scaling = (float)Scaling;
        var hair = 1f / scaling;
        var tool = session.Tool;
        var phase = antsPhase;

        CaptureGuidesAndGrid(steps, view, hair);
        if (sceneModelDraft != null)
        {
            CaptureSceneModelOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        if (geometryHarmonize != null)
        {
            CaptureHarmonizeOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        if (cameraPose != null)
        {
            CaptureCameraOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        if (depthDraft != null)
        {
            CaptureDepthOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        if (mockup != null)
        {
            CaptureMockupOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        if (session.WarpEdit != null)
        {
            CaptureWarpOverlay(steps, view, hair);
            return canvas => { foreach (var step in steps) step(canvas); };
        }
        CaptureRegions(steps, view, hair);
        CapturePenOverlay(steps, view, hair);
        CaptureAutoLayoutOverlay(steps, view, hair);
        if (libraryDropPoint is { } drop)
        {
            var point = view.MapPoint(drop);
            steps.Add(canvas =>
            {
                using var pen = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 3 * hair, IsAntialias = true };
                canvas.DrawCircle(point, 8 * hair, pen);
                pen.Color = Accent;
                pen.StrokeWidth = hair;
                canvas.DrawCircle(point, 8 * hair, pen);
                canvas.DrawLine(point.X - 5 * hair, point.Y, point.X + 5 * hair, point.Y, pen);
                canvas.DrawLine(point.X, point.Y - 5 * hair, point.X, point.Y + 5 * hair, pen);
            });
        }
        if ((tool == Tool.Move || contextLayerId != null) && drag == Drag.None) CaptureMoveTargets(steps, view, hair);

        if (aiContextBounds is { } aiBounds && session.Selection != null && drag is Drag.None or Drag.SelectionBrush)
        {
            var contextLabel = Locale.T("AI context");
            var screen = view.MapRect(new SKRect(aiBounds.Left, aiBounds.Top, aiBounds.Right, aiBounds.Bottom));
            steps.Add(canvas =>
            {
                using var line = new SKPaint { Color = new SKColor(172, 148, 255, 215), StrokeWidth = hair,
                    Style = SKPaintStyle.Stroke, IsAntialias = true, PathEffect = SKPathEffect.CreateDash([5 * hair, 4 * hair], 0) };
                canvas.DrawRect(screen, line);
                using var font = new SKFont(SKTypeface.Default, 11 * hair);
                using var label = new SKPaint { Color = line.Color, IsAntialias = true };
                var baseline = Math.Max(13 * hair, screen.Top - 4 * hair);
                using var plate = new SKPaint { Color = new SKColor(29, 24, 41, 225), IsAntialias = true };
                canvas.DrawRoundRect(new SKRect(screen.Left, baseline - 12 * hair, screen.Left + font.MeasureText(contextLabel) + 8 * hair, baseline + 3 * hair), 2 * hair, 2 * hair, plate);
                label.Color = new SKColor(225, 215, 255);
                canvas.DrawText(contextLabel, screen.Left + 4 * hair, baseline, font, label);
            });
        }

        // A line being dragged out: exactly between the two points, so the start never shifts.
        if (drag == Drag.Shape && session.ShapeKind == Model.ShapeKind.Line)
        {
            var shift = dragModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift);
            SKPoint from = view.MapPoint(snapFrom), to = view.MapPoint(LineEnd(shift));
            var width = (float)Math.Max(1, session.ShapeLineWidth * UnitsPerPixel);
            var color = session.Document.Profile.ConvertColor(session.Foreground, DisplayProfile);
            steps.Add(canvas =>
            {
                using var paint = new SKPaint { Color = color, StrokeWidth = width, StrokeCap = SKStrokeCap.Round, Style = SKPaintStyle.Stroke, IsAntialias = true };
                canvas.DrawLine(from, to, paint);
            });
        }
        // Shapes being dragged out.
        else if (drag is Drag.Marquee or Drag.Shape or Drag.AiRectangle)
        {
            var shift = dragModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift);
            var alt = dragModifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt);
            var rect = drag == Drag.Shape ? MarqueeRect(shift, alt) : MarqueeRect(drag != Drag.AiRectangle && ConstrainsMarquee(dragModifiers), false);
            var ellipse = drag == Drag.Marquee ? session.MarqueeKind == MarqueeKind.Ellipse : drag == Drag.Shape && session.ShapeKind == Model.ShapeKind.Ellipse;
            var shapeStyle = drag == Drag.Shape ? session.CurrentShapeStyle : null;
            var radius = shapeStyle?.IsRectangle() == true ? (float)shapeStyle.CornerRadius : 0;
            var fill = drag == Drag.Shape ? session.Document.Profile.ConvertColor(session.Foreground, DisplayProfile) : (SKColor?)null;
            steps.Add(canvas =>
            {
                using var path = new SKPath();
                if (shapeStyle?.IsRadial() == true && rect.Width>0 && rect.Height>0) { using var contour=shapeStyle.ParametricOutline(rect.Width,rect.Height).Build(rect.Width,rect.Height); path.AddPath(contour,rect.Left,rect.Top); }
                else if (ellipse) path.AddOval(rect); else if (radius > 0) path.AddRoundRect(rect, radius, radius); else path.AddRect(rect);
                if (fill is { } color)
                {
                    using var mapped = new SKPath();
                    path.Transform(in view, mapped);
                    using var paint = new SKPaint { Color = color, IsAntialias = true };
                    canvas.DrawPath(mapped, paint);
                }
                else DrawAnts(canvas, path, view, phase, scaling);
            });
        }

        if (drag == Drag.MoveSelection && AntsOutline() is { } outline)
        {
            var shift = SKMatrix.CreateTranslation(selectionOffset.X, selectionOffset.Y);
            var moved = shift.PostConcat(view);
            steps.Add(canvas => DrawAnts(canvas, outline, moved, phase, scaling));
        }
        if (drag == Drag.MovePixels && duplicatePixelsOutline is { } copyOutline)
        {
            var moved = SKMatrix.CreateTranslation(duplicatePixelsOffset.X, duplicatePixelsOffset.Y).PostConcat(view);
            steps.Add(canvas =>
            {
                using var path = new SKPath();
                copyOutline.Transform(in moved, path);
                using var stroke = new SKPaint
                {
                    Color = SKColors.Black, StrokeWidth = 3 * hair, Style = SKPaintStyle.Stroke, IsAntialias = true
                };
                canvas.DrawPath(path, stroke);
                stroke.Color = SKColors.White;
                stroke.StrokeWidth = hair;
                canvas.DrawPath(path, stroke);
            });
        }
        if (drag == Drag.Patch && AntsOutline() is { } donorOutline)
        {
            var offset = currentDocument - pressDocument;
            var moved = SKMatrix.CreateTranslation(offset.X, offset.Y).PostConcat(view);
            steps.Add(canvas => DrawAnts(canvas, donorOutline, moved, phase, scaling));
        }

        if (polygon.Count > 0)
        {
            var points = polygon.ToArray();
            var rubberBand = drag == Drag.Lasso && session.LassoKind == LassoKind.Polygonal ? currentDocument : (SKPoint?)null;
            steps.Add(canvas =>
            {
                using var path = new SKPath();
                path.MoveTo(points[0]);
                foreach (var p in points.Skip(1)) path.LineTo(p);
                if (rubberBand is { } end) path.LineTo(end);
                DrawAnts(canvas, path, view, phase, scaling);
            });
        }

        var gradientHandles = drag == Drag.Gradient || HasPendingGradient ? (gradientFrom, gradientTo) : ActiveGradientEndpoints();
        if (gradientHandles is { } gradientEnds)
        {
            SKPoint from = view.MapPoint(gradientEnds.Item1), to = view.MapPoint(gradientEnds.Item2);
            steps.Add(canvas =>
            {
                using var dark = new SKPaint { Color = SKColors.Black, StrokeWidth = 3 * hair, IsAntialias = true, Style = SKPaintStyle.Stroke };
                using var light = new SKPaint { Color = SKColors.White, StrokeWidth = hair, IsAntialias = true, Style = SKPaintStyle.Stroke };
                canvas.DrawLine(from, to, dark);
                canvas.DrawLine(from, to, light);
                foreach (var p in new[] { from, to })
                {
                    canvas.DrawCircle(p, 4, dark);
                    canvas.DrawCircle(p, 4, light);
                }
            });
        }

        if (tool == Tool.Crop && CropRect is { } crop)
        {
            var screen = view.MapRect(crop);
            var full = new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height);
            steps.Add(canvas =>
            {
                canvas.Save();
                canvas.ClipRect(screen, SKClipOperation.Difference);
                using (var shade = new SKPaint { Color = new SKColor(0, 0, 0, 150) }) canvas.DrawRect(full, shade);
                canvas.Restore();
                using var line = new SKPaint { Color = SKColors.White, StrokeWidth = hair, Style = SKPaintStyle.Stroke };
                using var third = new SKPaint { Color = new SKColor(255, 255, 255, 90), StrokeWidth = hair, Style = SKPaintStyle.Stroke };
                canvas.DrawRect(screen, line);
                for (var i = 1; i < 3; i++)
                {
                    canvas.DrawLine(screen.Left + screen.Width * i / 3, screen.Top, screen.Left + screen.Width * i / 3, screen.Bottom, third);
                    canvas.DrawLine(screen.Left, screen.Top + screen.Height * i / 3, screen.Right, screen.Top + screen.Height * i / 3, third);
                }
                DrawHandles(canvas, [new(screen.Left, screen.Top), new(screen.Right, screen.Top), new(screen.Right, screen.Bottom), new(screen.Left, screen.Bottom)], hair);
            });
        }

        CaptureShadowHandle(steps, view);
        if (ShowShapeParameters() && session.ActiveLayer is {} shapeLayer && drag is Drag.None or Drag.ShapeParameter)
        {
            var handles = ShapeHandles(shapeLayer).Select(h => (h.Index, Point: view.MapPoint(shapeLayer.Matrix.MapPoint(h.Local)))).ToArray();
            steps.Add(canvas =>
            {
                using var outline = new SKPaint { Color=Accent, IsAntialias=true, StrokeWidth=1.5f, Style=SKPaintStyle.Stroke };
                using var fill = new SKPaint { Color=SKColors.White, IsAntialias=true };
                foreach(var (index,p) in handles)
                {
                    if(index==4) { var r=SKRect.Create(p.X-4,p.Y-4,8,8); canvas.DrawRect(r,fill); canvas.DrawRect(r,outline); }
                    else { canvas.DrawCircle(p,4,fill); canvas.DrawCircle(p,4,outline); }
                }
            });
        }
        if ((tool == Tool.Move && ShowTransformControls || CanTransformShape() && !controlHover) && CurrentFrame() is { } frame)
        {
            var corners = frame.Select(p => view.MapPoint(p)).ToArray();
            steps.Add(canvas =>
            {
                using var path = new SKPath();
                path.AddPoly(corners, close: true);
                using var line = new SKPaint { Color = Accent, StrokeWidth = hair, Style = SKPaintStyle.Stroke, IsAntialias = true };
                canvas.DrawPath(path, line);
                var grip = RotationGrip(corners[0], corners[1], corners[2]);
                canvas.DrawLine((corners[0].X + corners[1].X)/2, (corners[0].Y + corners[1].Y)/2, grip.X, grip.Y, line);
                using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
                canvas.DrawCircle(grip, 4, fill); canvas.DrawCircle(grip, 4, line);
                DrawHandles(canvas, corners, hair);
            });
        }

        CaptureTextOverlay(steps, view, hair);

        if (guides.Count > 0)
        {
            var lines = guides.Select(g => (view.MapPoint(g.From), view.MapPoint(g.To))).ToArray();
            steps.Add(canvas =>
            {
                using var paint = new SKPaint { Color = new SKColor(0xFF, 0x3D, 0xC8), StrokeWidth = hair };
                foreach (var (from, to) in lines) canvas.DrawLine(from, to, paint);
            });
        }

        return steps.Count == 0 ? null : canvas => { foreach (var step in steps) step(canvas); };
    }

    private sealed partial class BrushCursorOverlay(CanvasView view) : Avalonia.Controls.Control
    {
        private double penWidth;
        private Avalonia.Media.IPen dark = null!, light = null!, faint = null!, contrast = null!, ring = null!, rim = null!;

        public override void Render(Avalonia.Media.DrawingContext context)
        {
            if (!drawsLegacy || view.session is not { } session) return;
            var hair = 1 / view.Scaling;
            if (hair != penWidth)
            {
                penWidth = hair;
                dark = new Avalonia.Media.Immutable.ImmutablePen(Avalonia.Media.Brushes.Black, hair);
                light = new Avalonia.Media.Immutable.ImmutablePen(Avalonia.Media.Brushes.White, hair);
                faint = new Avalonia.Media.Immutable.ImmutablePen(
                    new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.FromArgb(92, 255, 255, 255)), hair);
                contrast = new Avalonia.Media.Immutable.ImmutablePen(Avalonia.Media.Brushes.Black, 3 * hair);
                ring = new Avalonia.Media.Immutable.ImmutablePen(Avalonia.Media.Brushes.Black, 2 * hair);
                rim = new Avalonia.Media.Immutable.ImmutablePen(Avalonia.Media.Brushes.White, 1.25 * hair);
            }
            void Cross(Avalonia.Point p)
            {
                var left = p.WithX(p.X - 7);
                var right = p.WithX(p.X + 7);
                var top = p.WithY(p.Y - 7);
                var bottom = p.WithY(p.Y + 7);
                context.DrawLine(contrast, left, right);
                context.DrawLine(contrast, top, bottom);
                context.DrawLine(light, left, right);
                context.DrawLine(light, top, bottom);
            }
            if (session.Tool is Tool.CloneStamp or Tool.HealingBrush && session.CloneSamplePoint(view.currentDocument) is { } sample)
                Cross(view.ToScreen(sample));
            if (view.spaceDown || view.controlHover || view.temporaryMove || view.drag is not (Drag.None or Drag.Stroke or Drag.SelectionBrush)) return;
            var center = view.ToScreen(session.BrushPosition ?? view.currentDocument);
            var selection = session.Tool is Tool.SelectionBrush or Tool.RemoveObject;
            var radius = (selection ? session.SelectionBrushSize / 2 : session.Brush.CursorRadius(session.BrushPressure)) * view.UnitsPerPixel;
            var roundness = session.Tool is Tool.Brush or Tool.Eraser ? session.Brush.TipRoundness : 1;
            void Outline()
            {
                if (radius < 3) return;
                if (!selection)
                {
                    context.DrawEllipse(null, ring, center, radius, radius * roundness);
                    context.DrawEllipse(null, rim, center, radius + .9 * hair, radius * roundness + .9 * hair);
                    return;
                }
                context.DrawEllipse(null, dark, center, radius + hair, radius + hair);
                context.DrawEllipse(null, light, center, radius, radius);
                var inner = radius - session.SelectionBrushFeather * view.UnitsPerPixel;
                if (inner > 2 && inner < radius - 2)
                    context.DrawEllipse(null, faint, center, inner, inner * roundness);
            }
            if (roundness == 1) Outline();
            else
            {
                var rotation = Avalonia.Matrix.CreateTranslation(-center.X, -center.Y)
                    * Avalonia.Matrix.CreateRotation(-session.Brush.TipAngle * Math.PI / 180)
                    * Avalonia.Matrix.CreateTranslation(center.X, center.Y);
                using (context.PushTransform(rotation)) Outline();
            }
            if (radius < 3) Cross(center);
        }
    }

    private static void DrawHandles(SKCanvas canvas, SKPoint[] corners, float hair)
    {
        using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var stroke = new SKPaint { Color = Accent, StrokeWidth = hair * 1.5f, Style = SKPaintStyle.Stroke, IsAntialias = true };
        for (var i = 0; i < 4; i++)
        {
            var next = corners[(i + 1) % 4];
            foreach (var p in new[] { corners[i], new SKPoint((corners[i].X + next.X) / 2, (corners[i].Y + next.Y) / 2) })
            {
                var rect = SKRect.Create(p.X - 3.5f, p.Y - 3.5f, 7, 7);
                canvas.DrawRect(rect, fill);
                canvas.DrawRect(rect, stroke);
            }
        }
    }

    private static void DrawCrosshair(SKCanvas canvas, SKPoint p, float hair, float length)
    {
        using var dark = new SKPaint { Color = SKColors.Black, StrokeWidth = 3 * hair, IsAntialias = true };
        using var light = new SKPaint { Color = SKColors.White, StrokeWidth = hair, IsAntialias = true };
        foreach (var paint in new[] { dark, light })
        {
            canvas.DrawLine(p.X - length, p.Y, p.X + length, p.Y, paint);
            canvas.DrawLine(p.X, p.Y - length, p.X, p.Y + length, paint);
        }
    }
}
