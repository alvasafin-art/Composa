using Avalonia;
using Avalonia.Input;
using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private sealed record ArtboardResizeGesture(Artboard Board, TransformHandle Handle, IPointer Pointer);
    private ArtboardResizeGesture? artboardResize;

    private (Artboard Board, TransformHandle Handle)? HitArtboardEdge(Point point)
    {
        if (session?.ActiveArtboard is not { } active) return null;
        if (!active.IsPasteboard && Edge(active) is { } activeEdge) return (active, activeEdge);
        var local = ToDocument(point);
        var margin = (float)(7 / UnitsPerPixel);
        var nearby = session.ArtboardsIn(SKRect.Create(local.X + active.X - margin, local.Y + active.Y - margin,
            2 * margin, 2 * margin));
        foreach (var board in nearby.Reverse())
            if (board.Id != active.Id && !board.IsPasteboard && Edge(board) is { } edge) return (board, edge);
        return null;

        TransformHandle? Edge(Artboard board)
        {
            var top = ToScreen(new(board.X - active.X, board.Y - active.Y));
            var bottom = ToScreen(new(board.Bounds.Right - active.X, board.Bounds.Bottom - active.Y));
            const double grip = 6;
            if (point.X < top.X - grip || point.X > bottom.X + grip ||
                point.Y < top.Y - grip || point.Y > bottom.Y + grip) return null;
            var x = point.X < (top.X + bottom.X) / 2
                ? (point.X <= top.X + grip ? -1 : 0) : (point.X >= bottom.X - grip ? 1 : 0);
            var y = point.Y < (top.Y + bottom.Y) / 2
                ? (point.Y <= top.Y + grip ? -1 : 0) : (point.Y >= bottom.Y - grip ? 1 : 0);
            return (x, y) switch
            {
                (-1, -1) => TransformHandle.TopLeft, (0, -1) => TransformHandle.Top, (1, -1) => TransformHandle.TopRight,
                (-1, 0) => TransformHandle.Left, (1, 0) => TransformHandle.Right,
                (-1, 1) => TransformHandle.BottomLeft, (0, 1) => TransformHandle.Bottom, (1, 1) => TransformHandle.BottomRight,
                _ => null
            };
        }
    }

    private void BeginArtboardResize(Artboard board, TransformHandle handle, IPointer pointer)
    {
        session!.FocusArtboard(board.Id);
        pressDocument = currentDocument = ToDocument(pressScreen);
        artboardResize = new(board, handle, pointer);
        drag = Drag.ArtboardResize;
        UpdateCursor();
        InvalidateCanvas();
    }

    private SKRectI ArtboardResizeBounds(ArtboardResizeGesture resize, SKPoint end)
    {
        var bounds = resize.Board.Bounds;
        var dx = (int)Math.Round(end.X - pressDocument.X);
        var dy = (int)Math.Round(end.Y - pressDocument.Y);
        var handle = resize.Handle;
        if (handle is TransformHandle.Left or TransformHandle.TopLeft or TransformHandle.BottomLeft)
            bounds.Left = Math.Clamp(bounds.Left + dx, bounds.Right - Document.MaxSide, bounds.Right - 1);
        if (handle is TransformHandle.Right or TransformHandle.TopRight or TransformHandle.BottomRight)
            bounds.Right = Math.Clamp(bounds.Right + dx, bounds.Left + 1, bounds.Left + Document.MaxSide);
        if (handle is TransformHandle.Top or TransformHandle.TopLeft or TransformHandle.TopRight)
            bounds.Top = Math.Clamp(bounds.Top + dy, bounds.Bottom - Document.MaxSide, bounds.Bottom - 1);
        if (handle is TransformHandle.Bottom or TransformHandle.BottomLeft or TransformHandle.BottomRight)
            bounds.Bottom = Math.Clamp(bounds.Bottom + dy, bounds.Top + 1, bounds.Top + Document.MaxSide);
        return bounds;
    }

    private void FinishArtboardResize(SKPoint end, bool moved)
    {
        var resize = artboardResize;
        ClearArtboardResize();
        if (!moved || resize == null || session?.ActiveArtboard?.Id != resize.Board.Id) return;
        try
        {
            session.ResizeArtboard(ArtboardResizeBounds(resize, end));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { Problem?.Invoke(Locale.Message(error.Message)); }
    }

    private void ClearArtboardResize()
    {
        var pointer = artboardResize?.Pointer;
        artboardResize = null;
        if (drag == Drag.ArtboardResize) drag = Drag.None;
        if (pointer?.Captured == this) pointer.Capture(null);
    }
}
