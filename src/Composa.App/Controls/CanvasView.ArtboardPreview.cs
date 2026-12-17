using System.Diagnostics;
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
    private const int ArtboardBatchSize = 8;
    private const long ArtboardBatchBytes = 4L << 20;
    private const long ArtboardFocusPreviewWork = 3_000_000;
    internal const long ArtboardCacheLimit = 96L << 20;

    private readonly Dictionary<ArtboardTileKey, ArtboardTile> artboardTiles = [];
    private long artboardTileClock;
    private ArtboardPreviewLayout? artboardLayout;
    private List<ArtboardWork>? artboardWork;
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
    private readonly record struct ArtboardLevel(ArtboardArtwork Artwork, float Scale, SKPoint Phase);
    private readonly record struct ArtboardTileKey(ArtboardLevel Level, SKRectI Region, SKRectI Sampled)
    {
        internal long Bytes => (long)Sampled.Width * Sampled.Height * 4;
    }

    private sealed class ArtboardTile(ViewportImage image, long used)
    {
        internal ViewportImage Image { get; } = image;
        internal long Used = used;
    }

    private sealed record ArtboardRequest(ArtboardTileKey Key, double Distance, Func<CancellationToken, SKBitmap> Render,
        long InlineWork = long.MaxValue);
    private sealed class ArtboardWork(ArtboardRequest request)
    {
        internal ArtboardRequest Request { get; } = request;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal SKBitmap? Bitmap;
        internal Exception? Error;
        internal bool Started;

        internal void Run()
        {
            try
            {
                Cancellation.Token.ThrowIfCancellationRequested();
                Started = true;
                Bitmap = Request.Render(Cancellation.Token);
            }
            catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or OutOfMemoryException)
            {
                Error = error;
            }
        }
    }
    private sealed record ArtboardArea(Artboard Board, SKRect Screen, SKRectI Device, SKRectI Visible,
        ArtboardLevel Level, List<ArtboardTileKey> Tiles);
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
        ClearArtboardFrames();
        if (artboardWork != null)
            foreach (var work in artboardWork) work.Cancellation.Cancel();
        artboardLayout = null;
        foreach (var tile in artboardTiles.Values) tile.Image.Release();
        artboardTiles.Clear();
        ArtboardPreviewBytes = 0;
    }

    private ArtboardPreviewLayout? PrepareArtboardPreview(SKMatrix view, Size size)
    {
        if (session?.ActiveArtboard is not { } active) return null;
        var key = new ArtboardLayoutKey(active.Id, session.ArtboardRevision, session.ArtboardLayoutRevision,
            view, size, (float)Scaling, DisplayProfile);
        if (artboardLayout?.Key != key) PlanArtboardPreview(active, key);
        return artboardLayout;
    }

    private ArtboardPresentation? CaptureArtboardPreview(SKMatrix view, Size size)
    {
        if (PrepareArtboardPreview(view, size) is not { } plan) return null;
        QueueArtboardWorker();
        var key = plan.Key;
        if (plan.Dense is { } dense)
        {
            var image = RetainTile(dense);
            var target = SKRect.Create(dense.Region.Width / key.Scaling, dense.Region.Height / key.Scaling);
            var screens = plan.Areas.Where(area => !area.Board.IsPasteboard).Select(area => area.Screen).ToArray();
            return new(plan.Names, canvas =>
            {
                foreach (var screen in screens) DrawCheckerboard(canvas, screen);
                if (image != null) canvas.DrawImage(image.Image, target, new SKSamplingOptions(SKFilterMode.Linear));
            }, () => image?.Release());
        }

        ILookup<ArtboardArtwork, ArtboardTileKey>? byArtwork = null;
        var pictures = new List<(SKRect Screen, SKRect Coverage, List<ArtboardTilePaint> Exact, List<ArtboardTilePaint> Fallback)>(plan.Areas.Count);
        foreach (var area in plan.Areas)
        {
            var exact = new List<ArtboardTilePaint>();
            foreach (var tile in area.Tiles)
                if (RetainTile(tile) is { } image) exact.Add(PlaceTile(area, tile, image, key.Scaling));

            var fallback = new List<ArtboardTilePaint>();
            if (exact.Count != area.Tiles.Count)
            {
                byArtwork ??= artboardTiles.Keys.ToLookup(tile => tile.Level.Artwork);
                var alternate = byArtwork[area.Level.Artwork]
                    .Where(tile => tile.Level != area.Level && ToScreen(area, tile.Region, tile.Level, key.Scaling)
                        .IntersectsWith(DeviceToScreen(area.Visible, key.Scaling)))
                    .GroupBy(tile => tile.Level)
                    .MinBy(level => Math.Abs(Math.Log(level.Key.Scale / area.Level.Scale)));
                if (alternate != null)
                    foreach (var tile in alternate)
                        fallback.Add(PlaceTile(area, tile, RetainTile(tile)!, key.Scaling));
            }
            pictures.Add((area.Screen, DeviceToScreen(area.Visible, key.Scaling), exact, fallback));
        }

        return new(plan.Names, canvas =>
        {
            for (var i = 0; i < pictures.Count; i++)
                if (!plan.Areas[i].Board.IsPasteboard) DrawCheckerboard(canvas, pictures[i].Screen);
            // The nearest board owns its entire rounded pixel rectangle, including transparent pixels.
            canvas.Save();
            for (var i = pictures.Count - 1; i >= 0; i--)
            {
                var (_, coverage, exact, fallback) = pictures[i];
                canvas.Save();
                canvas.ClipRect(coverage);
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
                if (!plan.Areas[i].Board.IsPasteboard) canvas.ClipRect(coverage, SKClipOperation.Difference);
            }
            canvas.Restore();
        }, () =>
        {
            foreach (var (_, _, exact, fallback) in pictures)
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

    private static SKRect DeviceToScreen(SKRectI rect, float scaling) =>
        new(rect.Left / scaling, rect.Top / scaling, rect.Right / scaling, rect.Bottom / scaling);

    private static SKRect ToScreen(ArtboardArea area, SKRectI region, ArtboardLevel level, float scaling)
    {
        var ratio = area.Level.Scale / (double)level.Scale;
        var x = area.Device.Left + (double)area.Level.Phase.X - level.Phase.X * ratio;
        var y = area.Device.Top + (double)area.Level.Phase.Y - level.Phase.Y * ratio;
        return new((float)((x + region.Left * ratio) / scaling), (float)((y + region.Top * ratio) / scaling),
            (float)((x + region.Right * ratio) / scaling), (float)((y + region.Bottom * ratio) / scaling));
    }

    private static ArtboardTilePaint PlaceTile(ArtboardArea area, ArtboardTileKey tile, ViewportImage image, float scaling) =>
        new(image, ToScreen(area, tile.Region, tile.Level, scaling), ToScreen(area, tile.Sampled, tile.Level, scaling));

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
        var frame = SKRectI.Create((int)Math.Ceiling(key.Size.Width * key.Scaling), (int)Math.Ceiling(key.Size.Height * key.Scaling));
        var search = new SKRect(-321, -1, viewport.Right + 1, viewport.Bottom + 21);
        var world = new SKRect((search.Left - key.View.TransX) / units + active.X, (search.Top - key.View.TransY) / units + active.Y,
            (search.Right - key.View.TransX) / units + active.X, (search.Bottom - key.View.TransY) / units + active.Y);
        world.Inflate(1, 1);
        var areas = new List<ArtboardArea>();
        var names = new List<(Guid, string, SKRect)>();
        foreach (var board in session!.Pasteboards.Concat(session.ArtboardsIn(world)))
        {
            var screen = key.View.MapRect(SKRect.Create(board.X - active.X, board.Y - active.Y, board.Contents.Width, board.Contents.Height));
            if (!board.IsPasteboard && screen.Top >= 0 && screen.Top <= viewport.Bottom + 20 && screen.Left <= viewport.Right && screen.Left >= -320)
                names.Add((board.Id, board.Name, screen));
            var visible = SKRect.Intersect(screen, viewport);
            if (board.Id == active.Id || visible.IsEmpty) continue;
            var left = screen.Left * key.Scaling;
            var top = screen.Top * key.Scaling;
            var device = Geometry.RoundOut(new SKRect(left, top, screen.Right * key.Scaling, screen.Bottom * key.Scaling));
            var covered = Geometry.Intersect(device, frame);
            if (covered.IsEmpty) continue;
            // RenderView historically maps the board onto the physical viewport through its document origin.
            // Keep the fractional part of that transform in each tile's cache key.
            var phase = new SKPoint(left / scale * scale - device.Left, top / scale * scale - device.Top);
            var level = new ArtboardLevel(new(board.Id, session.ArtboardContentVersion(board), key.Profile), scale, phase);
            areas.Add(new(board, screen, device, covered, level, []));
        }

        var wanted = new HashSet<ArtboardTileKey>();
        var missing = new List<ArtboardRequest>();
        long bytes = 0;
        ArtboardTileKey? dense = null;
        bool exceeded = false;
        foreach (var area in areas)
        {
            if (exceeded) break;
            var contents = area.Board.Contents;
            var inlineEligible = artboardFocusFrame && scale >= .5f && contents.Layers.Count <= 64 &&
                IsPlainArtboardRasterStack(contents, key.Profile);
            foreach (var tile in ArtboardTileRegions(area))
            {
                bytes += tile.Bytes;
                if (bytes > ArtboardCacheLimit || wanted.Count == ArtboardTileLimit)
                {
                    exceeded = true;
                    // Highly overlapped boards may require many times the viewport's pixels.
                    // A single viewport presentation bounds that exceptional case without reducing its resolution.
                    wanted.Clear();
                    missing.Clear();
                    if (DocumentLimits.FitsSurface(frame.Width, frame.Height))
                    {
                        dense = new(new(new(Guid.Empty, ++artboardLayoutSerial, key.Profile), scale, default), frame, frame);
                        wanted.Add(dense.Value);
                        missing.Add(new(dense.Value, 0, token => RenderDenseArtboards(areas, frame, key, scale, token)));
                    }
                    else foreach (var candidate in areas) candidate.Tiles.Clear();
                    break;
                }

                area.Tiles.Add(tile);
                wanted.Add(tile);
                if (artboardTiles.ContainsKey(tile)) continue;
                var visible = SKRect.Intersect(ToScreen(area, tile.Region, tile.Level, key.Scaling), viewport);
                var dx = visible.MidX - viewport.MidX;
                var dy = visible.MidY - viewport.MidY;
                var inlineWork = inlineEligible ? tile.Bytes / 4 * Math.Max(1, contents.Layers.Count) : long.MaxValue;
                missing.Add(new(tile, dx * dx + dy * dy, token => RenderArtboardTile(contents, tile, token), inlineWork));
            }
        }

        if (artboardWork != null)
            foreach (var work in artboardWork)
                if (!wanted.Contains(work.Request.Key)) work.Cancellation.Cancel();
        artboardLayout = new(key, areas, names, new(missing.OrderBy(request => request.Distance)), wanted, dense);
    }

    private static IEnumerable<ArtboardTileKey> ArtboardTileRegions(ArtboardArea area)
    {
        var size = SKRectI.Create(area.Device.Width, area.Device.Height);
        var region = area.Visible;
        region.Offset(-area.Device.Left, -area.Device.Top);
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

    private void StartArtboardWorker() => StartArtboardWorker(allowInline: false);

    private async void StartArtboardWorker(bool allowInline)
    {
        artboardWorkerQueued = false;
        if (artboardWork != null || artboardLayout is not { Missing: > 0 } plan) return;
        var inline = allowInline && plan.Requests.Count <= ArtboardBatchSize &&
            plan.Requests.All(request => request.InlineWork <= ArtboardFocusPreviewWork) &&
            plan.Requests.Sum(request => request.InlineWork) <= ArtboardFocusPreviewWork;
        var batch = new List<ArtboardWork>(ArtboardBatchSize);
        long bytes = 0;
        while (batch.Count < ArtboardBatchSize && plan.Requests.TryPeek(out var request))
        {
            if (artboardTiles.ContainsKey(request.Key))
            {
                plan.Requests.Dequeue();
                plan.Missing--;
                continue;
            }
            if (batch.Count > 0 && bytes + request.Key.Bytes > ArtboardBatchBytes) break;
            plan.Requests.Dequeue();
            batch.Add(new(request));
            bytes += request.Key.Bytes;
        }
        if (batch.Count == 0) return;
        artboardWork = batch;
        try
        {
            // Multiple small artwork tiles can share one dispatch and one visual invalidation.
            var next = 0;
            if (inline)
            {
                var started = Stopwatch.GetTimestamp();
                do { batch[next++].Run(); }
                while (next < batch.Count && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 4);
            }
            if (next < batch.Count)
            {
                // Yield to input if the small stack exceeded its preparation time budget.
                var parallelism = Math.Clamp(Environment.ProcessorCount / 3, 1, Math.Min(batch.Count - next, 4));
                await Task.Run(() => Parallel.For(next, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, i => batch[i].Run()));
            }
            var published = false;
            foreach (var work in batch)
            {
                if (work.Started) ArtboardPreviewComputations++;
                if (work.Cancellation.IsCancellationRequested || artboardLayout is not { } wanted || !wanted.Wanted.Contains(work.Request.Key)) continue;
                if (work.Error is { } error) Problem?.Invoke(Locale.Message(error.Message));
                if (work.Bitmap == null) continue;
                PublishArtboardTile(work, wanted);
                published = true;
            }
            if (published) InvalidateVisual();
        }
        finally
        {
            foreach (var work in batch)
            {
                work.Bitmap?.Dispose();
                work.Cancellation.Dispose();
            }
            artboardWork = null;
            if (ReferenceEquals(plan, artboardLayout)) plan.Missing -= batch.Count;
            QueueArtboardWorker();
        }
    }

    private void PublishArtboardTile(ArtboardWork work, ArtboardPreviewLayout wanted)
    {
        var key = work.Request.Key;
        var bitmap = work.Bitmap!;
        var bytes = bitmap.ByteCount;
        var budget = Math.Max(ArtboardCacheLimit, key.Bytes);
        if (ArtboardPreviewBytes + bytes > budget || artboardTiles.Count == ArtboardTileLimit)
            foreach (var evicted in artboardTiles.Where(pair => !wanted.Wanted.Contains(pair.Key)).OrderBy(pair => pair.Value.Used).ToArray())
            {
                RemoveArtboardTile(evicted.Key);
                if (ArtboardPreviewBytes + bytes <= budget && artboardTiles.Count < ArtboardTileLimit) break;
            }
        artboardTiles.Add(key, new(new(bitmap, ownsPixels: true), ++artboardTileClock));
        ArtboardPreviewBytes += bytes;
        ArtboardPreviewsRendered++;
        work.Bitmap = null;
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
        var offset = new SKPoint(tile.Level.Phase.X - sampled.Left, tile.Level.Phase.Y - sampled.Top);
        var origin = new SKPoint(-offset.X / scale, -offset.Y / scale);
        var view = new RenderView(scale, origin);
        if (scale != 1 || tile.Level.Phase != SKPoint.Empty) view = view with { OutputOffset = offset };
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
                var origin = new SKPoint(-area.Screen.Left * key.Scaling / scale, -area.Screen.Top * key.Scaling / scale);
                DocumentRenderer.Render(area.Board.Contents, bitmap, area.Visible, new RenderView(scale, origin), options);
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }
}
