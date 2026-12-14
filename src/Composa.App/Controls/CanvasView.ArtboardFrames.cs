using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

public sealed partial class CanvasView
{
    internal const long ArtboardFrameCacheLimit = 16L << 20;
    private const int ArtboardFrameEntryLimit = 32;
    private readonly LinkedList<ArtboardFrame> artboardFrames = new();
    private ArtboardFrameKey? publishedArtboardFrame;
    private long publishedArtboardFrameVersion;
    private bool artboardFocusFrame;

    internal long ArtboardFrameCacheBytes { get; private set; }
    internal int ArtboardFramesReused { get; private set; }

    private readonly record struct ArtboardFrameKey(Guid Board, long Artwork, FrameGrid Grid, RenderView Mapping, RgbProfile Profile);
    private sealed record ArtboardFrame(ArtboardFrameKey Key, ViewportImage Image, bool FullBands);

    private ArtboardFrameKey? CurrentArtboardFrameKey(FramePlan plan) =>
        session is { CanCacheArtboardFrame: true, ActiveArtboard: { } board }
            ? new(board.Id, session.ArtboardContentVersion(board), plan.Grid, plan.Mapping, displayProfile)
            : null;

    private void TrackArtboardFrame(FramePlan plan, long version)
    {
        artboardFocusFrame = false;
        publishedArtboardFrame = version == frameVersion ? CurrentArtboardFrameKey(plan) : null;
        publishedArtboardFrameVersion = version;
    }

    private void ParkArtboardFrame()
    {
        var stamp = publishedArtboardFrame;
        publishedArtboardFrame = null;
        if (session is not { ActiveArtboard: { } incoming } || stamp is not { } key || key.Board == incoming.Id ||
            publishedFrameVersion != frameVersion || publishedArtboardFrameVersion != frameVersion ||
            publishedFrame == null || viewportImage is not { } image || image.Pixels.ByteCount > ArtboardFrameCacheLimit)
            return;
        // The outgoing artwork must still be parked in this state. Move layers, undo and an edit finishing on
        // focus change can all change the document before the navigation event reaches the canvas.
        var outgoing = session.Artboards.FirstOrDefault(board => board.Id == key.Board);
        if (outgoing == null || session.ArtboardContentVersion(outgoing) != key.Artwork) return;

        var existing = artboardFrames.FirstOrDefault(frame => frame.Key == key);
        if (existing != null) RemoveArtboardFrame(existing);
        while (ArtboardFrameCacheBytes + image.Pixels.ByteCount > ArtboardFrameCacheLimit || artboardFrames.Count >= ArtboardFrameEntryLimit)
            RemoveArtboardFrame(artboardFrames.Last!.Value);
        image.Retain();
        artboardFrames.AddFirst(new ArtboardFrame(key, image, viewHasFullBands));
        ArtboardFrameCacheBytes += image.Pixels.ByteCount;
    }

    private bool TryResumeArtboardFrame(FramePlan plan)
    {
        if (publishedFrame != null || artboardFrames.Count == 0 || CurrentArtboardFrameKey(plan) is not { } key ||
            artboardFrames.FirstOrDefault(frame => frame.Key == key) is not { } cached)
            return false;
        // Transfer the owner into the current frame. It must not take a buffer from the current document's pool.
        artboardFrames.Remove(cached);
        ArtboardFrameCacheBytes -= cached.Image.Pixels.ByteCount;
        ReleaseViewportImage();
        viewportImage = cached.Image;
        viewCache = cached.Image.Pixels;
        viewKey = (plan.Grid.Scale, plan.Grid.Origin, plan.Grid.Width, plan.Grid.Height);
        viewHasFullBands = cached.FullBands;
        MarkSynchronousFrame(plan);
        ArtboardFramesReused++;
        return true;
    }

    private bool TryRenderArtboardFocusFrame(FramePlan plan)
    {
        // A small, ordinary raster stack can render exactly in the preparation pass. Larger, transformed,
        // styled or color-managed sources keep the background path and its input latency bound.
        if (!artboardFocusFrame || publishedFrame != null || frameWork != null ||
            session is not { CanCacheArtboardFrame: true } editor ||
            plan.Mapping.Scale < .5f || editor.Document.Layers.Count > 64 ||
            (long)plan.Grid.Width * plan.Grid.Height * Math.Max(1, editor.Document.Layers.Count) > 2_000_000 ||
            !IsPlainArtboardRasterStack(editor.Document, displayProfile))
            return false;

        if (RentFrameBuffer(plan) is not { } buffer) return false;
        var adopted = false;
        try
        {
            var area = SKRectI.Create(plan.Grid.Width, plan.Grid.Height);
            var bands = editor.RenderViewportFrame(buffer.Pixels, area, plan.Mapping);
            FrameRenderedPixels += (long)area.Width * area.Height;
            PublishCanvasFrame(buffer, plan, frameVersion, frameInputAt, bands);
            adopted = true;
            return true;
        }
        catch (Exception error)
        {
            FrameError = error;
            failedFrame = (frameVersion, plan.ViewStamp);
            Problem?.Invoke("Couldn't prepare the canvas: " + error.Message);
            return false;
        }
        finally { if (!adopted) buffer.Release(); }
    }

    private static bool IsPlainArtboardRasterStack(Document document, RgbProfile profile) =>
        document.WorkingDepth == ColorDepth.Eight && document.SceneCamera == null && document.Profile.Equals(profile) &&
        document.Layers.All(layer => layer is { Kind: LayerKind.Raster, Blend: BlendMode.Normal, Mask: null,
            Effects: null, VectorMask: null, LayoutFrame: null, SceneDepth: null, IsLive: false,
            HasWarp: false, HasSmartFilterMask: false, Clipped: false, SmartObject: null, PlacedGradient: null,
            Pixels.ColorType: SKColorType.Rgba8888 } && layer.BlendIf.IsIdentity &&
            Pixels.ProfileOf(layer.Pixels!).Equals(profile) && IsIntegralTranslation(layer.Matrix));

    private static bool IsIntegralTranslation(SKMatrix matrix) =>
        matrix == SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY) &&
        matrix.TransX == MathF.Round(matrix.TransX) && matrix.TransY == MathF.Round(matrix.TransY);

    private void RemoveArtboardFrame(ArtboardFrame frame)
    {
        artboardFrames.Remove(frame);
        ArtboardFrameCacheBytes -= frame.Image.Pixels.ByteCount;
        frame.Image.Release();
    }

    private void ClearArtboardFrames()
    {
        publishedArtboardFrame = null;
        artboardFocusFrame = false;
        while (artboardFrames.First is { } frame) RemoveArtboardFrame(frame.Value);
    }
}
