using Avalonia;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private bool artboardDrawing;
    private bool brushOutsideArtboard;
    private ArtboardPreviewKey? artboardRequested;
    private ArtboardPreviewKey? artboardPublished;
    private ViewportImage? artboardPreview;
    private bool artboardWorker;
    private ArtboardPreviewPlan? artboardPending;
    private ArtboardPreviewKey? artboardLayoutKey;
    private List<ArtboardPaint>? artboardAreas;
    private List<(Guid Id, string Name, SKRect Rect)>? artboardNames;

    internal bool ArtboardPreviewReady => artboardRequested == artboardPublished || artboardAreas is { Count: 0 };
    internal int VisibleNeighborArtboards => artboardAreas?.Count ?? 0;
    internal long ArtboardPreviewBytes => artboardPreview?.Pixels.ByteCount ?? 0;
    internal int ArtboardPreviewsRendered { get; private set; }

    private readonly record struct ArtboardPreviewKey(Guid Active, int Revision, SKMatrix View, int Width, int Height, float Scaling, RgbProfile Profile);
    private sealed record ArtboardPaint(Artboard Board, SKRect Screen, SKRectI Pixels);
    private sealed record ArtboardPreviewPlan(ArtboardPreviewKey Key, List<ArtboardPaint> Areas);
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
        NoteFrameViewChange();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    private bool FitArtboardBounds(SKRectI bounds)
    {
        if (Bounds.Width < 10 || Bounds.Height < 10 || bounds.IsEmpty) return false;
        var inset = RulerInset;
        zoom = Math.Clamp(Math.Min(1, Math.Min((Bounds.Width - inset - 48) * Scaling / bounds.Width,
            (Bounds.Height - inset - 56) * Scaling / bounds.Height)), .00001, 64);
        origin = new Point((inset + Bounds.Width) / 2 - (bounds.Left + bounds.Width / 2d) * UnitsPerPixel,
            (inset + Bounds.Height) / 2 - (bounds.Top + bounds.Height / 2d) * UnitsPerPixel);
        return true;
    }

    private void OnArtboardsChanged(SKPointI offset)
    {
        ClearArtboardCopy();
        origin += new Vector(offset.X * UnitsPerPixel, offset.Y * UnitsPerPixel);
        moveGroupScope = moveHover = null;
        cropRect = null;
        brushOutsideArtboard = false;
        ClearArtboardPreview();
        ResetFrameScheduler();
        InvalidateCanvas();
        ViewChanged?.Invoke();
    }

    private void ClearArtboardPreview()
    {
        artboardPending = null;
        artboardLayoutKey = null;
        artboardAreas = null;
        artboardNames = null;
        artboardRequested = artboardPublished = null;
        artboardPreview?.Release();
        artboardPreview = null;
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
        return session.Artboards.LastOrDefault(Contains);

        bool Contains(Artboard board) => world.X >= board.X && world.Y >= board.Y &&
            world.X < board.Bounds.Right && world.Y < board.Bounds.Bottom;
    }

    private ArtboardOverlay CaptureArtboards(SKMatrix view, Size size)
    {
        var active = session?.ActiveArtboard;
        var viewport = new SKRect(0, 0, (float)size.Width, (float)size.Height);
        var scaling = (float)Scaling;
        var width = (int)Math.Ceiling(size.Width * scaling);
        var height = (int)Math.Ceiling(size.Height * scaling);
        List<ArtboardPaint> inactive = artboardAreas ?? [];
        List<(Guid Id, string Name, SKRect Rect)> names = artboardNames ?? [];
        var text = Palette.Secondary.Color.ToSkia();
        var accent = Palette.Accent.Color.ToSkia();
        var selectedBoard = session?.ActiveLayer == null && artboardCopy is not { Visible: true } ? active?.Id : null;
        var copy = CaptureArtboardCopy(view, active);
        var draft = drag == Drag.Artboard ? view.MapRect(ArtboardDraft(pressDocument, currentDocument)) : (SKRect?)null;
        if (active != null && session != null)
        {
            var key = new ArtboardPreviewKey(active.Id, session.ArtboardRevision, view, width, height, scaling, DisplayProfile);
            if (key != artboardLayoutKey)
            {
                artboardLayoutKey = key;
                inactive = artboardAreas = [];
                names = artboardNames = [];
                foreach (var board in session.Artboards)
                {
                    var bounds = new SKRect(board.X - active.X, board.Y - active.Y,
                        board.Bounds.Right - active.X, board.Bounds.Bottom - active.Y);
                    var screen = view.MapRect(bounds);
                    if (screen.Top >= 0 && screen.Top <= viewport.Bottom + 20 && screen.Left <= viewport.Right && screen.Left >= -320)
                        names.Add((board.Id, board.Name, screen));
                    if (board.Id == active.Id || !screen.IntersectsWith(viewport)) continue;
                    var pixels = Geometry.Intersect(Geometry.RoundOut(new SKRect(screen.Left * scaling, screen.Top * scaling,
                        screen.Right * scaling, screen.Bottom * scaling)), SKRectI.Create(width, height));
                    if (!pixels.IsEmpty) inactive.Add(new(board, screen, pixels));
                }
            }
            if (key != artboardRequested)
            {
                artboardRequested = key;
                artboardPending = inactive.Count > 0 && DocumentLimits.FitsSurface(width, height) ? new(key, inactive) : null;
                if (artboardPending != null && !artboardWorker)
                    Dispatcher.UIThread.Post(StartArtboardPreview, DispatcherPriority.Background);
                else if (artboardPending == null)
                {
                    artboardPreview?.Release();
                    artboardPreview = null;
                    artboardPublished = key;
                }
            }
        }

        ViewportImage? image = null;
        var imageTarget = SKRect.Create(width / scaling, height / scaling);
        if (inactive.Count > 0 && artboardRequested is { } current && artboardPublished is { } previous && artboardPreview != null
            && previous.Active == current.Active && previous.Revision == current.Revision && previous.Profile.Equals(current.Profile))
        {
            image = artboardPreview;
            image.Retain();
            var ratio = view.ScaleX / previous.View.ScaleX;
            imageTarget = SKRect.Create(view.TransX - previous.View.TransX * ratio, view.TransY - previous.View.TransY * ratio,
                previous.Width / previous.Scaling * ratio, previous.Height / previous.Scaling * ratio);
        }
        return new ArtboardOverlay(
            target =>
            {
                foreach (var board in inactive) DrawCheckerboard(target, board.Screen);
                if (image != null)
                    target.DrawImage(image.Image, imageTarget, new SKSamplingOptions(SKFilterMode.Linear));
            },
            target =>
            {
                using var font = new SKFont(SKTypeface.Default, 12);
                using var paint = new SKPaint { Color = text, IsAntialias = true };
                foreach (var (id, name, rect) in names)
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
                image?.Release();
                copy?.Image?.Release();
            });
    }

    private async void StartArtboardPreview()
    {
        if (artboardWorker || artboardPending is not { } plan) return;
        artboardPending = null;
        artboardWorker = true;
        SKBitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(() => RenderArtboardPreview(plan));
            if (artboardRequested != plan.Key) return;
            artboardPreview?.Release();
            artboardPreview = new ViewportImage(bitmap, ownsPixels: true);
            artboardPublished = plan.Key;
            ArtboardPreviewsRendered++;
            bitmap = null;
            InvalidateCanvas();
        }
        catch (Exception error) when (error is InvalidOperationException or OutOfMemoryException)
        {
            if (artboardRequested == plan.Key) Problem?.Invoke(Locale.Message(error.Message));
        }
        finally
        {
            bitmap?.Dispose();
            artboardWorker = false;
            if (artboardPending != null) StartArtboardPreview();
        }
    }

    private static SKBitmap RenderArtboardPreview(ArtboardPreviewPlan plan)
    {
        var key = plan.Key;
        var surface = Pixels.NewWorkingColor(key.Width, key.Height, ColorDepth.Eight, key.Profile);
        try
        {
            var scale = key.View.ScaleX * key.Scaling;
            foreach (var area in plan.Areas)
            {
                var origin = new SKPoint(-area.Screen.Left * key.Scaling / scale, -area.Screen.Top * key.Scaling / scale);
                DocumentRenderer.Render(area.Board.Contents, surface, area.Pixels, new RenderView(scale, origin));
            }
            return surface;
        }
        catch { surface.Dispose(); throw; }
    }
}
