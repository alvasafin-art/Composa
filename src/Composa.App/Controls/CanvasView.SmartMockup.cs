using Avalonia;
using Avalonia.Input;
using Composa.Editing;
using SkiaSharp;

namespace Composa.App.Controls;

internal enum MockupTool { Corners, Plane, Hide, Reveal, PhotoSurface }

public sealed partial class CanvasView
{
    private SmartMockupDraft? mockup;
    private MockupTool mockupTool;
    private SmartMockupDraft.State? mockupGesture;
    private SKPoint lastMockupPoint;
    private int mockupCorner = -1;
    private int selectedMockupCorner = -1;
    private bool mockupBefore;
    private bool mockupControl;
    private float mockupRadius = 22;

    internal Action<SKRect?, bool>? MockupChanged;
    internal Action<SKPoint>? MockupPickPlane;
    internal Action<SKPoint>? MockupFitSurface;
    internal Action<bool>? MockupFinish;
    internal CameraGesturePaint? LatestMockupPaint { get; set; }
    private ViewportImage? mockupGestureImage;
    private SKRect mockupGestureSource;

    internal void ShowMockupGesture(SKBitmap? pixels)
    {
        if (mockupGestureImage == null && pixels == null) return;
        mockupGestureImage?.Release();
        mockupGestureImage = pixels == null ? null : new ViewportImage(pixels, ownsPixels: true);
        mockupGestureSource = pixels == null ? default : pixels.Info.Rect;
        InvalidateCanvas();
    }

    internal void ShowSmartMockup(SmartMockupDraft? draft, MockupTool tool = MockupTool.Corners, bool before = false, float radius = 22)
    {
        if (mockup != draft)
        {
            mockupGesture = null;
            selectedMockupCorner = -1;
            mockupControl = false;
        }
        if (draft == null)
        {
            LatestMockupPaint = null;
            ShowMockupGesture(null);
        }
        mockup = draft;
        mockupTool = tool;
        mockupBefore = before;
        mockupRadius = radius;
        InvalidateCanvas();
        UpdateCursor();
    }

    private static SKPoint MoveHandle(IReadOnlyList<SKPoint> screen)
    {
        var edge = screen[1] - screen[0];
        var length = Math.Max(1f, edge.Length);
        return new((screen[0].X + screen[1].X) / 2 + edge.Y / length * 26,
            (screen[0].Y + screen[1].Y) / 2 - edge.X / length * 26);
    }

    private void BeginMockupPointer(bool control)
    {
        var draft = mockup!;
        if (mockupBefore || !draft.IsCurrent) return;
        if (mockupTool == MockupTool.Plane || !control && mockupTool == MockupTool.PhotoSurface)
        {
            if (mockupTool == MockupTool.PhotoSurface) MockupFitSurface?.Invoke(pressDocument);
            else MockupPickPlane?.Invoke(pressDocument);
            return;
        }
        if (mockupTool == MockupTool.Corners || control && mockupTool == MockupTool.PhotoSurface)
        {
            var screen = draft.Handles(draft.Current).Select(p => ToScreen(p)).Select(p => new SKPoint((float)p.X, (float)p.Y)).ToArray();
            var hit = new SKPoint((float)pressScreen.X, (float)pressScreen.Y);
            mockupCorner = Enumerable.Range(0, screen.Length).Where(i => (screen[i] - hit).Length <= 11)
                .OrderBy(i => (screen[i] - hit).Length).DefaultIfEmpty(-1).First();
            if (mockupCorner < 0 && (MoveHandle(screen) - hit).Length > 14) return;
            selectedMockupCorner = mockupCorner;
        }
        mockupGesture = draft.Current;
        lastMockupPoint = pressDocument;
        drag = Drag.SmartMockup;
        if (mockupTool is MockupTool.Hide or MockupTool.Reveal) UpdateMockupPointer(pressDocument);
        InvalidateCanvas();
    }

    private void UpdateMockupPointer(SKPoint point)
    {
        if (mockup is not { } draft || mockupGesture is not { } start) return;
        var before = draft.Current;
        if (mockupTool is MockupTool.Hide or MockupTool.Reveal)
            draft.Paint(lastMockupPoint, point, mockupRadius, mockupTool == MockupTool.Reveal);
        else if (mockupCorner >= 0)
            draft.SetCorner(start, mockupCorner, draft.Handles(start)[mockupCorner] + point - pressDocument);
        else draft.Slide(start, pressDocument, point);
        if (draft.Current != before)
        {
            var area = SKRect.Union(before.Artwork.Bounds, draft.Current.Artwork.Bounds);
            area.Inflate(4, 4);
            MockupChanged?.Invoke(draft.Current.Shape == null ? area : null, true);
        }
        lastMockupPoint = point;
    }

    private void EndMockupPointer(bool keep)
    {
        if (mockup is not { } draft || mockupGesture is not { } start) return;
        mockupGesture = null;
        if (keep) draft.Remember(start);
        else draft.Restore(start);
        MockupChanged?.Invoke(null, false);
    }

    private bool HandleMockupKey(KeyEventArgs args)
    {
        if (mockup == null) return false;
        if (args.Key == Key.Escape) { CancelInteraction(); MockupFinish?.Invoke(false); return true; }
        if (args.Key == Key.Enter) { if (!IsDragging) MockupFinish?.Invoke(true); return true; }
        if (args.KeyModifiers.HasFlag(KeyModifiers.Control) && args.Key is Key.Z or Key.Y)
        {
            if (!IsDragging)
            {
                mockup.Undo(args.Key == Key.Y || args.KeyModifiers.HasFlag(KeyModifiers.Shift));
                MockupChanged?.Invoke(null, false);
            }
            return true;
        }
        if (selectedMockupCorner >= 0 && mockupTool == MockupTool.Corners && args.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var start = mockup.Current;
            var step = args.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 5 : 1;
            var delta = args.Key switch { Key.Left => new SKPoint(-step, 0), Key.Right => new SKPoint(step, 0),
                Key.Up => new SKPoint(0, -step), _ => new SKPoint(0, step) };
            var handles = mockup.Handles(start);
            if (selectedMockupCorner >= handles.Length) return true;
            mockup.SetCorner(start, selectedMockupCorner, handles[selectedMockupCorner] + delta);
            mockup.Remember(start);
            MockupChanged?.Invoke(null, false);
            return true;
        }
        return false;
    }

    private void CaptureMockupOverlay(List<Action<SKCanvas>> steps, SKMatrix view, float hair)
    {
        if (mockupBefore || mockup == null || !mockupControl && mockupGesture == null) return;
        var marks = mockup.Handles(mockup.Current).Select(view.MapPoint).ToArray();
        var lines = mockup.SurfaceLines().Select(path => path.Select(view.MapPoint).ToArray()).ToArray();
        var surface = mockup.SurfaceKind;
        var move = MoveHandle(marks);
        var tool = mockupControl && mockupTool == MockupTool.PhotoSurface ? MockupTool.Corners : mockupTool;
        var selected = selectedMockupCorner;
        var pen = view.MapPoint(currentDocument);
        var radius = mockupRadius * view.ScaleX;
        var brush = cursorInside && tool is MockupTool.Hide or MockupTool.Reveal;
        steps.Add(canvas =>
        {
            using var path = new SKPath();
            if (lines.Length == 0) path.AddPoly(marks, true);
            else foreach (var line in lines) path.AddPoly(line, false);
            using var stroke = new SKPaint { Color = new SKColor(16, 22, 34, 220), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f * hair };
            canvas.DrawPath(path, stroke);
            stroke.Color = Accent;
            stroke.StrokeWidth = 1.5f * hair;
            canvas.DrawPath(path, stroke);
            if (tool == MockupTool.Corners)
            {
                stroke.Color = Accent;
                canvas.DrawLine(new SKPoint((marks[0].X + marks[1].X) * .5f, (marks[0].Y + marks[1].Y) * .5f), move, stroke);
                using var fill = new SKPaint { IsAntialias = true, Color = new SKColor(14, 25, 43) };
                canvas.DrawCircle(move, 12, fill);
                fill.Color = Accent;
                canvas.DrawCircle(move, 10, fill);
                stroke.Color = SKColors.White;
                stroke.StrokeWidth = 1.5f * hair;
                canvas.DrawLine(move.X - 5, move.Y, move.X + 5, move.Y, stroke);
                canvas.DrawLine(move.X, move.Y - 5, move.X, move.Y + 5, stroke);
                for (int i = 0; i < marks.Length; i++)
                {
                    var point = marks[i];
                    var frame = SKRect.Create(point.X - 6, point.Y - 6, 12, 12);
                    fill.Color = new SKColor(14, 25, 43);
                    if (i < 4)
                    {
                        canvas.DrawRect(frame, fill);
                        frame.Inflate(-1.5f, -1.5f);
                        fill.Color = i == selected ? Accent : SKColors.White;
                        canvas.DrawRect(frame, fill);
                    }
                    else
                    {
                        using var grip = new SKPath();
                        if (surface == Composa.Model.MockupSurfaceKind.LinkedPlanes)
                            grip.AddPoly([new(point.X, point.Y - 7), new(point.X + 7, point.Y), new(point.X, point.Y + 7), new(point.X - 7, point.Y)], true);
                        else grip.AddCircle(point.X, point.Y, 6);
                        canvas.DrawPath(grip, fill);
                        stroke.Color = i == selected ? SKColors.White : new SKColor(255, 203, 115);
                        canvas.DrawPath(grip, stroke);
                    }
                }
            }
            if (brush)
            {
                stroke.Color = new SKColor(20, 24, 31);
                stroke.StrokeWidth = 3 * hair;
                canvas.DrawCircle(pen, radius, stroke);
                stroke.Color = SKColors.White;
                stroke.StrokeWidth = hair;
                canvas.DrawCircle(pen, radius, stroke);
            }
        });
    }
}
