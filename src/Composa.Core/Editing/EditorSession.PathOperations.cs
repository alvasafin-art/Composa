using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Editing;

public enum ShapeOperation { Union, Difference, Intersect, Exclude }

public sealed partial class EditorSession
{
    public static bool HasClosedOutline(Layer layer) => layer.Pixels != null && layer.Shape is { } shape &&
        shape.Kind != ShapeKind.Line && (shape.Kind != ShapeKind.Path || shape.Path?.IsFullyClosed == true);

    public bool CanCombineShapes(bool asMask)
    {
        var layers = SelectedRoots();
        if (layers.Count < 2 || IsEditingMask || IsEditingChannel || IsEditingText) return false;
        var bottom = layers[0];
        if (bottom.Pixels == null || bottom.IsAdjustment || !bottom.Matrix.TryInvert(out _)) return false;
        var siblings = document.SiblingsOf(bottom.Id);
        if (siblings == null) return false;
        int index = -1;
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            index = siblings.IndexOf(layer, index + 1);
            if (index < 0 || (i == 0 ? EffectiveLocks(layer) : layer.Locks) != LayerLocks.None ||
                layer.HasWarp || layer.Clipped || layer.Matrix.Persp0 != 0 || layer.Matrix.Persp1 != 0) return false;
            if (i == 0 && asMask) continue;
            if (!HasClosedOutline(layer) || layer.VectorMask != null || layer.Mask != null) return false;
            int next = index + 1;
            if (i > 0 && next < siblings.Count && siblings[next].Clipped) return false;
        }
        return true;
    }

    /// <summary>
    /// Operands are read bottom to top, in the bottom layer's coordinate system. The mask variant
    /// consumes no layers or source pixels. The upper shapes are hidden and the mask is node-editable.
    /// </summary>
    public bool CombineShapes(ShapeOperation operation, bool asMask = false)
    {
        if (IsInteracting || IsPreviewing || !CanCombineShapes(asMask)) return false;
        var layers = SelectedRoots();
        var target = layers[0];
        if (!target.Matrix.TryInvert(out var inverse)) return false;
        var source = target.Pixels!;
        var op = operation switch
        {
            ShapeOperation.Union => SKPathOp.Union,
            ShapeOperation.Difference => SKPathOp.Difference,
            ShapeOperation.Intersect => SKPathOp.Intersect,
            ShapeOperation.Exclude => SKPathOp.Xor,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        SKPath? result = null;
        try
        {
            if (asMask)
            {
                result = target.VectorMask?.Build(source.Width, source.Height);
                if (result == null && op == SKPathOp.Difference)
                {
                    result = new SKPath();
                    result.AddRect(SKRect.Create(source.Width, source.Height));
                }
            }
            else result = EditableShapePath(target)!.Build(source.Width, source.Height);

            foreach (var operand in layers.Skip(1))
            {
                using var curve = EditableShapePath(operand)!.Build(operand.Pixels!.Width, operand.Pixels.Height);
                curve.Transform(SKMatrix.Concat(inverse, operand.Matrix));
                if (result == null)
                {
                    result = new SKPath { FillType = curve.FillType };
                    result.AddPath(curve);
                    continue;
                }
                var combined = result.Op(curve, op);
                if (combined == null) return false;
                result?.Dispose();
                result = combined;
            }
            if (result == null || result.IsEmpty || result.TightBounds.IsEmpty) return false;
            var path = VectorPath.FromOutline(result, new SKRectI(0, 0, source.Width, source.Height),
                fill: true, evenOdd: result.FillType == SKPathFillType.EvenOdd, mergeClosingAnchors: true);
            if (path == null || !path.IsFullyClosed || path.Nodes.Length > 4096 ||
                path.Normalized().Nodes.Length != path.Nodes.Length) return false;

            var next = asMask ? null : PrepareCombinedShape(target, path, result.TightBounds);
            if (!asMask && next == null) return false;
            var siblings = document.SiblingsOf(target.Id)!;
            Apply(asMask ? "Vector Mask" : "Combine Shapes", () =>
            {
                if (next == null)
                {
                    target.VectorMask = path;
                    target.VectorMaskEnabled = true;
                    target.VectorMaskFollowsWarp = true;
                    foreach (var cutter in layers.Skip(1)) cutter.Visible = false;
                }
                else
                {
                    target.Shape = next.Value.Shape;
                    target.Transform = next.Value.Transform;
                    target.Pixels = next.Value.Pixels;
                    foreach (var cutter in layers.Skip(1)) siblings.Remove(cutter);
                    ReflowLayoutAncestors(target);
                }
                document.SetActive(target.Id);
            });
            InvalidateAll();
            LayersChanged?.Invoke();
            return true;
        }
        finally { result?.Dispose(); }
    }

    public void SetVectorMaskEnabled(Layer layer, bool enabled)
    {
        if (layer.VectorMask == null || layer.VectorMaskEnabled == enabled || PixelsLocked(layer) ||
            IsInteracting || IsPreviewing || document.Find(layer.Id) != layer) return;
        Apply("Vector Mask", () => layer.VectorMaskEnabled = enabled);
        InvalidateAll();
        LayersChanged?.Invoke();
    }

    private (ShapeStyle Shape, LayerTransform Transform, SKBitmap Pixels)? PrepareCombinedShape(
        Layer target, VectorPath path, SKRect bounds)
    {
        var pixels = target.Pixels!;
        var style = WithEditedPath(target.Shape!, path).Clamped();
        if (style.StrokeEnabled && style.Stroke != null)
        {
            var ink = VectorStrokeGeometry.InkBounds(style, pixels.Width, pixels.Height);
            if (!ink.IsEmpty) bounds.Union(ink);
        }
        if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) ||
            !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom) || bounds.Width > DocumentLimits.MaxSide || bounds.Height > DocumentLimits.MaxSide) return null;
        int left = (int)Math.Floor(bounds.Left), top = (int)Math.Floor(bounds.Top);
        int width = (int)Math.Ceiling(bounds.Right) - left, height = (int)Math.Ceiling(bounds.Bottom) - top;
        var bytes = document.WorkingDepth == ColorDepth.Sixteen ? 16 : 4;
        if (!DocumentLimits.FitsSurface(width, height, bytes)) return null;
        var added = ((long)width * height - (long)pixels.Width * pixels.Height) * (bytes / 4);
        if (added > 0 && ProjectRasterUsage().Units + added > DocumentLimits.DocumentPixelBudget) return null;
        style = style with { Path = RemapVectorGrid(path, pixels.Width, pixels.Height, left, top, width, height) };
        var placement = LayerTransform.FromMatrix(SKMatrix.CreateTranslation(left, top).PostConcat(target.Matrix), width, height);
        return (style, placement, RenderWorkingShape(style, width, height));
    }
}
