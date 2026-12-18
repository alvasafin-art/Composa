using Avalonia;
using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    internal Func<bool>? CanCreateArtboard;
    private bool artboardDrawing;
    private Avalonia.Input.IPointer? movingArtboardPointer;
    private Artboard? movingArtboard;

    internal static string OriginalArtboardName(EditorSession editor)
    {
        var name = editor.Title.Trim();
        if (name.Length == 0 || name == "Untitled") return Locale.Message($"Artboard {1}");
        var end = Math.Min(name.Length, Artboard.MaxNameLength);
        if (char.IsHighSurrogate(name[end - 1])) --end;
        return name[..end];
    }

    internal static string NextArtboardName(EditorSession editor)
    {
        int index = editor.ActiveArtboard == null ? 2 : editor.Artboards.Count + 1;
        string name;
        do { name = Locale.Message($"Artboard {index++}"); }
        while (editor.Artboards.Any(item => item.Name == name));
        return name;
    }

    // Show an ordinary canvas as a movable page without changing the document.
    // Only a completed drag of the title converts it into an artboard.
    private bool HasCanvasTitle => session is { Tool: Tool.Artboard, ActiveArtboard: null } && CanCreateArtboard?.Invoke() != false;

    private void BeginArtboardMove(Artboard board, Avalonia.Input.IPointer pointer)
    {
        if (session?.ActiveArtboard != null) session.FocusArtboard(board.Id);
        movingArtboard = board;
        // Focus may change both the local document space and the canvas origin.
        pressDocument = currentDocument = ToDocument(pressScreen);
        movingArtboardPointer = pointer;
        drag = Drag.ArtboardMove;
        UpdateCursor();
        InvalidateCanvas();
    }

    private void ClearArtboardMove()
    {
        var pointer = movingArtboardPointer;
        movingArtboardPointer = null;
        movingArtboard = null;
        if (drag == Drag.ArtboardMove) drag = Drag.None;
        if (pointer?.Captured == this) pointer.Capture(null);
    }

    internal Vector ArtboardPreviewOffset
    {
        get
        {
            if (drag != Drag.ArtboardMove || movingArtboard is not { } board ||
                Distance(pressScreen, cursorScreen) <= 2) return default;
            var position = ArtboardCopyPosition(board, currentDocument);
            return new((position.X - board.X) * UnitsPerPixel, (position.Y - board.Y) * UnitsPerPixel);
        }
    }

    private void FinishArtboardMove(SKPoint end, bool moved)
    {
        var board = movingArtboard;
        ClearArtboardMove();
        if (!moved || board == null || session == null) return;
        var position = ArtboardCopyPosition(board, end);
        try
        {
            if (session.ActiveArtboard == null)
            {
                session.ConvertToArtboards(board.Name, position.X, position.Y);
                if (session.ActiveArtboard is { } created) session.FocusArtboard(created.Id);
            }
            else if (session.ActiveArtboard.Id == board.Id)
                session.SetArtboard(board.Name, SKRectI.Create(position.X, position.Y, board.Contents.Width, board.Contents.Height), board.Background);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { Problem?.Invoke(Locale.Message(error.Message)); }
    }

    private bool brushOutsideArtboard;
    private sealed record ArtboardOverlay(Action<SKCanvas> Backdrop, Action<SKCanvas> Labels, Action Release);

    internal void ArmArtboardDrawing()
    {
        artboardDrawing = true;
        UpdateCursor();
        InvalidateCanvas();
        Focus();
        if (session?.Tool == Tool.Crop) ToolStateChanged?.Invoke();
    }

    private void FinishArtboardDraw(SKPoint end)
    {
        if (session == null) return;
        var rect = ArtboardDraft(pressDocument, end);
        if (rect.Width < 2 || rect.Height < 2) return;
        var current = session.ActiveArtboard;
        rect.Offset(current?.X ?? 0, current?.Y ?? 0);
        try { session.AddArtboard(NextArtboardName(session), rect); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { Problem?.Invoke(Locale.Message(error.Message)); }
    }

    private static SKRectI ArtboardDraft(SKPoint start, SKPoint end) =>
        Geometry.RoundOut(new SKRect(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X), Math.Max(start.Y, end.Y)));

    internal void FitAllArtboards()
    {
        if (session?.ActiveArtboard is not { } active) { Fit(); return; }
        var bounds = SKRectI.Empty;
        foreach (var board in session.Artboards) bounds = Geometry.Union(bounds, board.Bounds);
        bounds.Offset(-active.X, -active.Y);
        if (!FitArtboardBounds(bounds)) return;
        fittedView = null;
        NoteFrameViewChange();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    private bool FitArtboardBounds(SKRectI bounds)
    {
        if (Bounds.Width < 10 || Bounds.Height < 10 || bounds.IsEmpty) return false;
        var inset = RulerInset;
        zoom = Math.Clamp(Math.Min(1, Math.Min((Bounds.Width - inset - 48) * Scaling / bounds.Width,
            (FitViewportHeight - inset - 56) * Scaling / bounds.Height)), .00001, 64);
        origin = new Point((inset + Bounds.Width) / 2 - (bounds.Left + bounds.Width / 2d) * UnitsPerPixel,
            (inset + FitViewportHeight) / 2 - (bounds.Top + bounds.Height / 2d) * UnitsPerPixel);
        return true;
    }

    private void OnArtboardsChanged(SKPointI offset)
    {
        artboardDrawing = false;
        ParkArtboardFrame();
        ClearArtboardCopy();
        ClearArtboardMove();
        ClearArtboardResize();
        origin += new Vector(offset.X * UnitsPerPixel, offset.Y * UnitsPerPixel);
        moveGroupScope = moveHover = null;
        cropRect = null;
        brushOutsideArtboard = false;
        if (session?.ActiveArtboard == null) ClearArtboardPreview();
        artboardFocusFrame = session?.IsChangingArtboardFocus == true;
        ClearVisibilityFrames();
        ResetFrameScheduler();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    private static bool EmptyArtboard(Artboard board) =>
        board.Contents.Layers.Count == 0 || board.Contents.Layers.Count == 1 &&
        board.Contents.Layers[0].Id == board.BackgroundLayerId;

    private Artboard? PickArtboard(Point position, bool includeContent, out bool title, bool includeActive = false)
    {
        title = false;
        if (session?.ActiveArtboard is not { } active)
        {
            if (!HasCanvasTitle) return null;
            var top = ToScreen(SKPoint.Empty);
            if (position.Y < top.Y - 20 || position.Y > top.Y - 2 || position.X < top.X) return null;
            using var font = new SKFont(SKTypeface.Default, 12);
            var name = OriginalArtboardName(session!);
            if (position.X > top.X + Math.Max(24, font.MeasureText(name))) return null;
            title = true;
            return new Artboard(Guid.Empty, name, 0, 0, session!.Document);
        }
        var local = ToDocument(position);
        var world = new SKPoint(local.X + active.X, local.Y + active.Y);
        var screen = position;
        foreach (var board in session.Artboards.Reverse())
        {
            var top = ToScreen(new(board.X - active.X, board.Y - active.Y));
            if (screen.Y < top.Y - 20 || screen.Y > top.Y - 2 || screen.X < top.X) continue;
            using var font = new SKFont(SKTypeface.Default, 12);
            var width = Math.Max(24, font.MeasureText(board.Name));
            if (new Rect(top.X, top.Y - 20, width, 18).Contains(screen))
            {
                title = true;
                return board;
            }
        }
        if (!includeContent) return null;
        if (!active.IsPasteboard && Contains(active)) return includeActive ? active : null;
        return session.ArtboardsIn(SKRect.Create(world.X, world.Y, 1, 1)).LastOrDefault(Contains);

        bool Contains(Artboard board) => world.X >= board.X && world.Y >= board.Y &&
            world.X < board.Bounds.Right && world.Y < board.Bounds.Bottom;
    }

    private ArtboardOverlay CaptureArtboards(SKMatrix view, Size size)
    {
        var active = session?.ActiveArtboard;
        var preview = CaptureArtboardPreview(drag == Drag.ArtboardMove ? PageView(DisplayOrigin) : view, size);
        var text = Palette.Secondary.Color.ToSkia();
        var accent = Palette.Accent.Color.ToSkia();
        var selectedBoard = session?.ActiveLayer == null && active is { IsPasteboard: false } && artboardCopy is not { Visible: true } ? active.Id : (Guid?)null;
        var copy = CaptureArtboardCopy(view, active);
        ViewportImage? detached = null;
        SKRect outside = default, page = default;
        if (session != null && session.DetachedPreview(out var frame) is { } snapshot)
        {
            outside = view.MapRect(frame);
            page = view.MapRect(session.Document.Bounds);
            if (outside.IntersectsWith(SKRect.Create((float)size.Width, (float)size.Height)))
                detached = new ViewportImage(RenderArtboardCopy(snapshot, DisplayProfile, CancellationToken.None), ownsPixels: true);
        }
        var offset = ArtboardPreviewOffset;
        var movingName = HasCanvasTitle ? OriginalArtboardName(session!) : offset != default ? active?.Name : null;
        var moved = movingName == null ? SKRect.Empty : view.MapRect(session!.Document.Bounds);
        var draft = drag == Drag.Artboard ? view.MapRect(ArtboardDraft(pressDocument, currentDocument)) : (SKRect?)null;
        SKRect? resizeFrame = null;
        if (session?.Tool == Tool.Artboard && active is { IsPasteboard: false } && copy == null && offset == default &&
            !artboardDrawing && drag != Drag.Artboard)
        {
            var bounds = artboardResize is { } resize ? ArtboardResizeBounds(resize, currentDocument) : active.Bounds;
            bounds.Offset(-active.X, -active.Y);
            resizeFrame = view.MapRect(bounds);
            if (artboardResize != null) selectedBoard = null;
        }
        return new ArtboardOverlay(
            target =>
            {
                preview?.Draw(target);
                if (detached == null) return;
                target.Save();
                target.ClipRect(page, SKClipOperation.Difference);
                target.DrawImage(detached.Image, outside, new SKSamplingOptions(SKFilterMode.Linear));
                target.Restore();
            },
            target =>
            {
                using var font = new SKFont(SKTypeface.Default, 12);
                using var paint = new SKPaint { Color = text, IsAntialias = true };
                foreach (var (id, name, rect) in preview?.Names ?? [])
                {
                    if (id == selectedBoard && offset != default) continue;
                    paint.Color = id == selectedBoard ? accent : text;
                    target.DrawText(name, rect.Left, rect.Top - 5, SKTextAlign.Left, font, paint);
                    if (id == selectedBoard && resizeFrame == null) DrawArtboardFrame(target, rect, accent);
                }
                if (movingName != null)
                {
                    paint.Color = offset == default ? text : accent;
                    target.DrawText(movingName, moved.Left, moved.Top - 5, SKTextAlign.Left, font, paint);
                    if (offset != default) DrawArtboardFrame(target, moved, accent);
                }
                paint.Color = text;
                if (draft is { } value)
                {
                    paint.Color = text.WithAlpha(52);
                    target.DrawRect(value, paint);
                    DrawArtboardFrame(target, value, accent);
                }
                if (resizeFrame is { } border) DrawArtboardFrame(target, border, accent, edgeHandles: true);
                if (copy != null) DrawArtboardCopy(target, copy, font, accent);
            },
            () =>
            {
                preview?.Release();
                detached?.Release();
                copy?.Image?.Release();
            });
    }

}
