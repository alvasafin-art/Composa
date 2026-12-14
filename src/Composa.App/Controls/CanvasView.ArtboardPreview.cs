using Avalonia;
using Avalonia.Threading;
using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    private const int ArtboardTileSide = 384;
    private const int ArtboardTileLimit = 1024;
    internal const long ArtboardCacheLimit = 96L << 20;

    private readonly Dictionary<ArtboardTileKey, ArtboardTile> artboardTiles = [];
    private long artboardTileClock;
    private ArtboardPreviewLayout? artboardLayout;
    private ArtboardWork? artboardWork;
    private bool artboardWorkerQueued;
    private int artboardLayoutSerial;

    internal bool ArtboardPreviewReady => artboardLayout is not { Missing: > 0 };
    internal int VisibleNeighborArtboards => artboardLayout?.Areas.Count ?? 0;
    internal long ArtboardPreviewBytes { get; private set; }
    internal int ArtboardPreviewsRendered { get; private set; }
    internal int ArtboardPreviewComputations { get; private set; }

    private readonly record struct ArtboardLayoutKey(Guid Active, int FocusRevision, int LayoutRevision,
        SKMatrix View, Size Size, float Scaling, RgbProfile Profile);
    private readonly record struct ArtboardArtwork(Guid Id, long Version, RgbProfile Profile);
    private readonly record struct ArtboardLevel(ArtboardArtwork Artwork, float Scale);
    private readonly record struct ArtboardTileKey(ArtboardLevel Level, SKRectI Region, SKRectI Sampled)
    {
        internal long Bytes => (long)Sampled.Width * Sampled.Height * 4;
    }

    private sealed class ArtboardTile(ViewportImage image, long used)
    {
        internal ViewportImage Image { get; } = image;
        internal long Used = used;
    }

    private sealed record ArtboardRequest(ArtboardTileKey Key, double Distance, Func<CancellationToken, SKBitmap> Render);
    private sealed record ArtboardWork(ArtboardTileKey Key, CancellationTokenSource Cancellation);
    private sealed record ArtboardArea(Artboard Board, SKRect Screen, SKRect Visible, ArtboardLevel Level, List<ArtboardTileKey> Tiles);
    private sealed record ArtboardPreviewLayout(ArtboardLayoutKey Key, List<ArtboardArea> Areas,
        List<(Guid Id, string Name, SKRect Rect)> Names, Queue<ArtboardRequest> Requests, HashSet<ArtboardTileKey> Wanted,
        ArtboardTileKey? Dense)
    {
        internal int Missing = Requests.Count;
    }

    private sealed record ArtboardPresentation(List<(Guid Id, string Name, SKRect Rect)> Names,
        Action<SKCanvas> Draw, Action Release);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearArtboardCopy();
        ClearArtboardPreview();
        base.OnDetachedFromVisualTree(e);
    }

    private void ClearArtboardPreview()
    {
        artboardWork?.Cancellation.Cancel();
        artboardLayout = null;
        foreach (var tile in artboardTiles.Values) tile.Image.Release();
        artboardTiles.Clear();
        ArtboardPreviewBytes = 0;
    }

    private ArtboardPresentation? CaptureArtboardPreview(SKMatrix view, Size size)
    {
        if (session?.ActiveArtboard is not { } active) return null;
        var key = new ArtboardLayoutKey(active.Id, session.ArtboardRevision, session.ArtboardLayoutRevision,
            view, size, (float)Scaling, DisplayProfile);
        if (artboardLayout?.Key != key) PlanArtboardPreview(active, key);
        var plan = artboardLayout!;
        if (plan.Dense is { } dense)
        {
            var image = RetainTile(dense);
            var target = SKRect.Create(dense.Region.Width / key.Scaling, dense.Region.Height / key.Scaling);
            var screens = plan.Areas.Select(area => area.Screen).ToArray();
            return new(plan.Names, canvas =>
            {
                foreach (var screen in screens) DrawCheckerboard(canvas, screen);
                if (image != null) canvas.DrawImage(image.Image, target, new SKSamplingOptions(SKFilterMode.Linear));
            }, () => image?.Release());
        }

        ILookup<ArtboardArtwork, ArtboardTileKey>? byArtwork = null;
        var pictures = new List<(SKRect Screen, List<ArtboardTilePaint> Exact, List<ArtboardTilePaint> Fallback)>(plan.Areas.Count);
        foreach (var area in plan.Areas)
        {
            var exact = new List<ArtboardTilePaint>();
            foreach (var tile in area.Tiles)
                if (RetainTile(tile) is { } image) exact.Add(PlaceTile(area, tile, image, key.View.ScaleX));

            var fallback = new List<ArtboardTilePaint>();
            if (exact.Count != area.Tiles.Count)
            {
                byArtwork ??= artboardTiles.Keys.ToLookup(tile => tile.Level.Artwork);
                var alternate = byArtwork[area.Level.Artwork]
                    .Where(tile => tile.Level != area.Level && ToScreen(area, tile.Region, tile.Level.Scale, key.View.ScaleX).IntersectsWith(area.Visible))
                    .GroupBy(tile => tile.Level.Scale)
                    .MinBy(level => Math.Abs(Math.Log(level.Key / area.Level.Scale)));
                if (alternate != null)
                    foreach (var tile in alternate)
                        fallback.Add(PlaceTile(area, tile, RetainTile(tile)!, key.View.ScaleX));
            }
            pictures.Add((area.Screen, exact, fallback));
        }

        return new(plan.Names, canvas =>
        {
            foreach (var (screen, exact, fallback) in pictures)
            {
                DrawCheckerboard(canvas, screen);
                canvas.Save();
                canvas.ClipRect(screen);
                if (fallback.Count > 0)
                {
                    canvas.Save();
                    foreach (var tile in exact) canvas.ClipRect(tile.Region, SKClipOperation.Difference);
                    foreach (var tile in fallback)
                    {
                        tile.Draw(canvas);
                        canvas.ClipRect(tile.Region, SKClipOperation.Difference);
                    }
                    canvas.Restore();
                }
                foreach (var tile in exact) tile.Draw(canvas);
                canvas.Restore();
            }
        }, () =>
        {
            foreach (var (_, exact, fallback) in pictures)
            {
                foreach (var tile in exact) tile.Image.Release();
                foreach (var tile in fallback) tile.Image.Release();
            }
        });
    }

    private sealed record ArtboardTilePaint(ViewportImage Image, SKRect Region, SKRect Sampled)
    {
        internal void Draw(SKCanvas canvas)
        {
            canvas.Save();
            canvas.ClipRect(Region);
            canvas.DrawImage(Image.Image, Sampled, new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Restore();
        }
    }

    private static SKRect ToScreen(ArtboardArea area, SKRectI region, float levelScale, float units)
    {
        var scale = units / (double)levelScale;
        return new((float)(area.Screen.Left + region.Left * scale), (float)(area.Screen.Top + region.Top * scale),
            (float)(area.Screen.Left + region.Right * scale), (float)(area.Screen.Top + region.Bottom * scale));
    }

    private static ArtboardTilePaint PlaceTile(ArtboardArea area, ArtboardTileKey tile, ViewportImage image, float units) =>
        new(image, ToScreen(area, tile.Region, tile.Level.Scale, units), ToScreen(area, tile.Sampled, tile.Level.Scale, units));

    private ViewportImage? RetainTile(ArtboardTileKey key)
    {
        if (!artboardTiles.TryGetValue(key, out var tile)) return null;
        tile.Used = ++artboardTileClock;
        tile.Image.Retain();
        return tile.Image;
    }

    private void PlanArtboardPreview(Artboard active, ArtboardLayoutKey key)
    {
        if (artboardLayout?.Dense is { } previous) RemoveArtboardTile(previous);
        var viewport = SKRect.Create((float)key.Size.Width, (float)key.Size.Height);
        var units = key.View.ScaleX;
        var scale = units * key.Scaling;
        var search = new SKRect(-321, -1, viewport.Right + 1, viewport.Bottom + 21);
        var world = new SKRect((search.Left - key.View.TransX) / units + active.X, (search.Top - key.View.TransY) / units + active.Y,
            (search.Right - key.View.TransX) / units + active.X, (search.Bottom - key.View.TransY) / units + active.Y);
        world.Inflate(1, 1);
        var areas = new List<ArtboardArea>();
        var names = new List<(Guid, string, SKRect)>();
        foreach (var board in session!.ArtboardsIn(world))
        {
            var screen = key.View.MapRect(SKRect.Create(board.X - active.X, board.Y - active.Y, board.Contents.Width, board.Contents.Height));
            if (screen.Top >= 0 && screen.Top <= viewport.Bottom + 20 && screen.Left <= viewport.Right && screen.Left >= -320)
                names.Add((board.Id, board.Name, screen));
            var visible = SKRect.Intersect(screen, viewport);
            if (board.Id == active.Id || visible.IsEmpty) continue;
            var level = new ArtboardLevel(new(board.Id, session.ArtboardContentVersion(board), key.Profile), scale);
            areas.Add(new(board, screen, visible, level, []));
        }

        var wanted = new HashSet<ArtboardTileKey>();
        var missing = new List<ArtboardRequest>();
        long bytes = 0;
        ArtboardTileKey? dense = null;
        bool exceeded = false;
        foreach (var area in areas)
        {
            if (exceeded) break;
            foreach (var tile in ArtboardTileRegions(area, key.Scaling))
            {
                bytes += tile.Bytes;
                if (bytes > ArtboardCacheLimit || wanted.Count == ArtboardTileLimit)
                {
                    exceeded = true;
                    // Highly overlapped boards may require many times the viewport's pixels.
                    // A single viewport presentation bounds that exceptional case without reducing its resolution.
                    wanted.Clear();
                    missing.Clear();
                    var frame = SKRectI.Create((int)Math.Ceiling(key.Size.Width * key.Scaling), (int)Math.Ceiling(key.Size.Height * key.Scaling));
                    if (DocumentLimits.FitsSurface(frame.Width, frame.Height))
                    {
                        dense = new(new(new(Guid.Empty, ++artboardLayoutSerial, key.Profile), scale), frame, frame);
                        wanted.Add(dense.Value);
                        missing.Add(new(dense.Value, 0, token => RenderDenseArtboards(areas, frame, key, scale, token)));
                    }
                    else foreach (var candidate in areas) candidate.Tiles.Clear();
                    break;
                }

                area.Tiles.Add(tile);
                wanted.Add(tile);
                if (artboardTiles.ContainsKey(tile)) continue;
                var visible = SKRect.Intersect(ToScreen(area, tile.Region, scale, units), viewport);
                var dx = visible.MidX - viewport.MidX;
                var dy = visible.MidY - viewport.MidY;
                missing.Add(new(tile, dx * dx + dy * dy, token => RenderArtboardTile(area.Board.Contents, tile, token)));
            }
        }

        if (artboardWork is { } work && !wanted.Contains(work.Key)) work.Cancellation.Cancel();
        artboardLayout = new(key, areas, names, new(missing.OrderBy(request => request.Distance)), wanted, dense);
        QueueArtboardWorker();
    }

    private static IEnumerable<ArtboardTileKey> ArtboardTileRegions(ArtboardArea area, float scaling)
    {
        var size = SKRectI.Create(Math.Max(1, (int)Math.Ceiling(area.Board.Contents.Width * (double)area.Level.Scale)),
            Math.Max(1, (int)Math.Ceiling(area.Board.Contents.Height * (double)area.Level.Scale)));
        var region = Geometry.Intersect(size, Geometry.RoundOut(new SKRect(
            (area.Visible.Left - area.Screen.Left) * scaling, (area.Visible.Top - area.Screen.Top) * scaling,
            (area.Visible.Right - area.Screen.Left) * scaling, (area.Visible.Bottom - area.Screen.Top) * scaling)));
        if (region.IsEmpty) yield break;
        if (area.Board.Contents.SceneCamera is { HasMotion: true })
        {
            // The camera solves one full-document projection. Share it across the visible region.
            var cameraRegion = Geometry.Intersect(size, new SKRectI(
                region.Left / ArtboardTileSide * ArtboardTileSide, region.Top / ArtboardTileSide * ArtboardTileSide,
                (region.Right + ArtboardTileSide - 1) / ArtboardTileSide * ArtboardTileSide,
                (region.Bottom + ArtboardTileSide - 1) / ArtboardTileSide * ArtboardTileSide));
            yield return WithFringe(cameraRegion);
            yield break;
        }
        for (var y = region.Top / ArtboardTileSide * ArtboardTileSide; y < region.Bottom; y += ArtboardTileSide)
            for (var x = region.Left / ArtboardTileSide * ArtboardTileSide; x < region.Right; x += ArtboardTileSide)
                yield return WithFringe(Geometry.Intersect(SKRectI.Create(x, y, ArtboardTileSide, ArtboardTileSide), size));

        ArtboardTileKey WithFringe(SKRectI tile)
        {
            var sampled = tile;
            sampled.Inflate(1, 1); // Linear filtering can read the adjacent tile's edge pixel.
            return new(area.Level, tile, Geometry.Intersect(sampled, size));
        }
    }

    private void QueueArtboardWorker()
    {
        if (artboardWorkerQueued || artboardWork != null || artboardLayout is not { Missing: > 0 }) return;
        artboardWorkerQueued = true;
        Dispatcher.UIThread.Post(StartArtboardWorker, DispatcherPriority.Background);
    }

    private async void StartArtboardWorker()
    {
        artboardWorkerQueued = false;
        if (artboardLayout is not { } plan) return;
        while (plan.Requests.TryPeek(out var completed) && artboardTiles.ContainsKey(completed.Key))
        {
            plan.Requests.Dequeue();
            plan.Missing--;
        }
        if (!plan.Requests.TryDequeue(out var request)) return;
        using var cancellation = new CancellationTokenSource();
        artboardWork = new(request.Key, cancellation);
        SKBitmap? bitmap = null;
        try
        {
            ArtboardPreviewComputations++;
            bitmap = await Task.Run(() => request.Render(cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || artboardLayout is not { } wanted || !wanted.Wanted.Contains(request.Key)) return;
            var bytes = bitmap.ByteCount;
            var budget = Math.Max(ArtboardCacheLimit, request.Key.Bytes);
            if (ArtboardPreviewBytes + bytes > budget || artboardTiles.Count == ArtboardTileLimit)
                foreach (var evicted in artboardTiles.Where(pair => !wanted.Wanted.Contains(pair.Key)).OrderBy(pair => pair.Value.Used).ToArray())
                {
                    RemoveArtboardTile(evicted.Key);
                    if (ArtboardPreviewBytes + bytes <= budget && artboardTiles.Count < ArtboardTileLimit) break;
                }
            artboardTiles.Add(request.Key, new(new(bitmap, ownsPixels: true), ++artboardTileClock));
            ArtboardPreviewBytes += bytes;
            ArtboardPreviewsRendered++;
            bitmap = null;
            InvalidateVisual();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            if (ReferenceEquals(plan, artboardLayout)) Problem?.Invoke(Locale.Message(error.Message));
        }
        finally
        {
            bitmap?.Dispose();
            artboardWork = null;
            if (ReferenceEquals(plan, artboardLayout)) plan.Missing--;
            QueueArtboardWorker();
        }
    }

    private void RemoveArtboardTile(ArtboardTileKey key)
    {
        if (!artboardTiles.Remove(key, out var tile)) return;
        ArtboardPreviewBytes -= tile.Image.Pixels.ByteCount;
        tile.Image.Release();
    }

    private static SKBitmap RenderArtboardTile(Document document, ArtboardTileKey tile, CancellationToken token)
    {
        var sampled = tile.Sampled;
        var scale = tile.Level.Scale;
        var origin = new SKPoint(sampled.Left / scale, sampled.Top / scale);
        var view = new RenderView(scale, origin);
        if (scale != 1) view = view with { OutputOffset = new SKPoint(-sampled.Left, -sampled.Top) };
        var bitmap = Pixels.NewWorkingColor(sampled.Width, sampled.Height, ColorDepth.Eight, tile.Level.Artwork.Profile);
        try
        {
            DocumentRenderer.Render(document, bitmap, SKRectI.Create(bitmap.Width, bitmap.Height), view, new() { Cancellation = token });
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static SKBitmap RenderDenseArtboards(List<ArtboardArea> areas, SKRectI frame, ArtboardLayoutKey key, float scale, CancellationToken token)
    {
        var bitmap = Pixels.NewWorkingColor(frame.Width, frame.Height, ColorDepth.Eight, key.Profile);
        try
        {
            var options = new RenderOptions { Cancellation = token };
            foreach (var area in areas)
            {
                var visible = area.Visible;
                var pixels = Geometry.RoundOut(new(visible.Left * key.Scaling, visible.Top * key.Scaling,
                    visible.Right * key.Scaling, visible.Bottom * key.Scaling));
                var origin = new SKPoint(-area.Screen.Left * key.Scaling / scale, -area.Screen.Top * key.Scaling / scale);
                DocumentRenderer.Render(area.Board.Contents, bitmap, pixels, new RenderView(scale, origin), options);
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
}
