using Composa.Rendering;
using SkiaSharp;

namespace Composa.Model;

public sealed partial class Layer
{
    private sealed record WarpGeometryState(WarpMesh Mesh, object PixelGeneration, object? SourceGeneration,
        int PaddingX, int PaddingY, bool CurrentGrid, WarpGeometry Geometry);
    private WarpGeometryState? warpGeometry;
    private readonly Lock warpGeometryGate = new();

    /// <summary>Existing meshes use the immutable unfiltered grid; a new mesh starts in the current appearance grid
    /// and that appearance is retained as its smart source before the interactive edit starts.</summary>
    public SKSizeI WarpSourceSize
    {
        get
        {
            var basis = Warp == null ? Pixels : FilterSource ?? Pixels;
            return basis == null ? SKSizeI.Empty : new(basis.Width, basis.Height);
        }
    }
    public SKMatrix WarpMatrix => Warp != null && FilterSource != null ? SKMatrix.CreateTranslation(FilterPaddingX, FilterPaddingY).PostConcat(Matrix) : Matrix;

    public SKPoint WarpNodePosition(WarpPoint point)
    {
        var size = WarpSourceSize;
        return WarpMatrix.MapPoint((float)(point.X * size.Width), (float)(point.Y * size.Height));
    }

    public WarpPoint WarpPointAt(SKPoint documentPoint)
    {
        var size = WarpSourceSize;
        if (size.Width == 0 || !WarpMatrix.TryInvert(out var inverse)) throw new InvalidOperationException("The layer transform is singular.");
        var point = inverse.MapPoint(documentPoint); return new((double)point.X / size.Width, (double)point.Y / size.Height);
    }

    internal WarpGeometry GeometryForWarp(WarpMesh mesh, bool currentGrid = false)
    {
        var pixels = Pixels ?? throw new InvalidOperationException("A Warp surface requires image pixels.");
        // Bounds never need a raster image or its pyramid lock. The extent token
        // changes on Pixels.Invalidate, including in-place edits made by callers.
        var content = Rendering.Pixels.ContentExtentOf(pixels);
        var sourceContent = FilterSource == null ? default : Rendering.Pixels.ContentExtentOf(FilterSource);
        lock (warpGeometryGate)
        {
            if (warpGeometry is { } cached && cached.Mesh.Equals(mesh) &&
                ReferenceEquals(cached.PixelGeneration, content.Generation) && ReferenceEquals(cached.SourceGeneration, sourceContent.Generation)
                && cached.PaddingX == FilterPaddingX && cached.PaddingY == FilterPaddingY && cached.CurrentGrid == currentGrid) return cached.Geometry;
            var basis = currentGrid ? pixels : FilterSource ?? pixels;
            var dx = !currentGrid && FilterSource != null ? -FilterPaddingX : 0; var dy = !currentGrid && FilterSource != null ? -FilterPaddingY : 0;
            var bounds = content.Bounds;
            var region = bounds.IsEmpty ? SKRect.Empty : new SKRect(bounds.Left + dx, bounds.Top + dy, bounds.Right + dx, bounds.Bottom + dy);
            if (FilterSource != null)
            {
                var original = sourceContent.Bounds;
                if (!original.IsEmpty)
                {
                    var ox = currentGrid ? FilterPaddingX : 0; var oy = currentGrid ? FilterPaddingY : 0;
                    var before = new SKRect(original.Left + ox, original.Top + oy, original.Right + ox, original.Bottom + oy);
                    region = region.IsEmpty ? before : SKRect.Union(region, before);
                }
            }
            if (region.IsEmpty) region = new(0, 0, basis.Width, basis.Height);
            var geometry = new WarpGeometry(mesh, basis.Width, basis.Height, region);
            warpGeometry = new(mesh, content.Generation, sourceContent.Generation, FilterPaddingX, FilterPaddingY, currentGrid, geometry); return geometry;
        }
    }
}
