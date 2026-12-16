using Avalonia;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private bool artboardDrawing;
    private bool brushOutsideArtboard;
    private sealed record ArtboardOverlay(Action<SKCanvas> Backdrop, Action<SKCanvas> Labels, Action Release);

    internal void ArmArtboardDrawing()
    {
        artboardDrawing = true;
        Focus();
    }

    private void FinishArtboardDraw(SKPoint end)
    {
        if (session == null) return;
        var rect = ArtboardDraft(pressDocument, end);
        if (rect.Width < 2 || rect.Height < 2) return;
        var current = session.ActiveArtboard;
        rect.Offset(current?.X ?? 0, current?.Y ?? 0);
        try { session.AddArtboard(Locale.Message($"Artboard {session.Artboards.Count + (current == null ? 2 : 1)}"), rect); }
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
        ParkArtboardFrame();
        ClearArtboardCopy();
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

    private Artboard? PickArtboard(Point position, bool includeContent, out bool title)
    {
        title = false;
        if (session?.ActiveArtboard is not { } active) return null;
        var local = ToDocument(position);
        var world = new SKPoint(local.X + active.X, local.Y + active.Y);
        using var font = new SKFont(SKTypeface.Default, 12);
        var screen = position;
        foreach (var board in session.Artboards.Reverse())
        {
            var top = ToScreen(new(board.X - active.X, board.Y - active.Y));
            var width = Math.Max(24, font.MeasureText(board.Name));
            if (new Rect(top.X, top.Y - 20, width, 18).Contains(screen))
            {
                title = true;
                return board;
            }
        }
        if (!includeContent || Contains(active)) return null;
        return session.ArtboardsIn(SKRect.Create(world.X, world.Y, 1, 1)).LastOrDefault(Contains);

        bool Contains(Artboard board) => world.X >= board.X && world.Y >= board.Y &&
            world.X < board.Bounds.Right && world.Y < board.Bounds.Bottom;
    }

    private ArtboardOverlay CaptureArtboards(SKMatrix view, Size size)
    {
        var active = session?.ActiveArtboard;
        var preview = CaptureArtboardPreview(view, size);
        var text = Palette.Secondary.Color.ToSkia();
        var accent = Palette.Accent.Color.ToSkia();
        var selectedBoard = session?.ActiveLayer == null && artboardCopy is not { Visible: true } ? active?.Id : null;
        var copy = CaptureArtboardCopy(view, active);
        var draft = drag == Drag.Artboard ? view.MapRect(ArtboardDraft(pressDocument, currentDocument)) : (SKRect?)null;
        return new ArtboardOverlay(
            target => preview?.Draw(target),
            target =>
            {
                using var font = new SKFont(SKTypeface.Default, 12);
                using var paint = new SKPaint { Color = text, IsAntialias = true };
                foreach (var (id, name, rect) in preview?.Names ?? [])
                {
                    paint.Color = id == selectedBoard ? accent : text;
                    target.DrawText(name, rect.Left, rect.Top - 5, SKTextAlign.Left, font, paint);
                    if (id == selectedBoard) DrawArtboardFrame(target, rect, accent);
                }
                paint.Color = text;
                if (draft is { } value)
                {
                    paint.Color = text.WithAlpha(52);
                    target.DrawRect(value, paint);
                }
                if (copy != null) DrawArtboardCopy(target, copy, font, accent);
            },
            () =>
            {
                preview?.Release();
                copy?.Image?.Release();
            });
    }

}
