using Composa.ColorManagement;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    internal sealed record ViewportNode(Layer Layer, SKBitmap? Mask = null, ViewportNode[]? Children = null,
        (SKBitmap Image, int Inset)? Effect = null, SKImage? SourceGeneration = null, SKImage? MaskGeneration = null);

    internal sealed record ViewportNodeKey(double Opacity, double FillOpacity, BlendMode Blend, LayerTransform Transform,
        LayoutImageFrame? Frame, int? Inset, WeakReference<SKImage>? Source, WeakReference<SKImage>? Mask, ViewportNodeKey[]? Children)
    {
        public ViewportNodeKey(ViewportNode node) : this(node.Layer.Opacity, node.Layer.FillOpacity, node.Layer.Blend,
            node.Layer.Transform, node.Layer.LayoutFrame, node.Effect?.Inset, Weak(node.SourceGeneration), Weak(node.MaskGeneration),
            node.Children == null ? null : Array.ConvertAll(node.Children, static child => new ViewportNodeKey(child))) { }

        public bool Matches(ViewportNode node)
        {
            if (Opacity != node.Layer.Opacity || FillOpacity != node.Layer.FillOpacity || Blend != node.Layer.Blend
                || Transform != node.Layer.Transform || Frame != node.Layer.LayoutFrame || Inset != node.Effect?.Inset
                || !Matches(Source, node.SourceGeneration) || !Matches(Mask, node.MaskGeneration)) return false;
            if (Children == null || node.Children == null) return Children == null && node.Children == null;
            if (Children.Length != node.Children.Length) return false;
            for (var i = 0; i < Children.Length; i++)
                if (!Children[i].Matches(node.Children[i])) return false;
            return true;
        }

        private static WeakReference<SKImage>? Weak(SKImage? image) => image == null ? null : new(image);
        private static bool Matches(WeakReference<SKImage>? key, SKImage? image) =>
            image == null ? key == null : key != null && key.TryGetTarget(out var source) && ReferenceEquals(source, image);
    }

    /// <summary>An image cache key that does not retain any source bitmap.</summary>
    public sealed class ViewportFrameKey
    {
        internal ViewportNodeKey[] Nodes { get; }
        internal RenderView View { get; }
        public int LayerCount => Nodes.Length;

        internal ViewportFrameKey(ViewportNodeKey[] nodes, RenderView view) => (Nodes, View) = (nodes, view);
    }

    /// <summary>An immutable draw list for the presentation thread. It borrows committed bitmaps.</summary>
    public sealed class ViewportScene
    {
        private readonly ViewportNode[] layers;
        private readonly RenderView view;

        internal ViewportScene(ViewportNode[] layers, RenderView view) => (this.layers, this.view) = (layers, view);

        public int LayerCount => layers.Length;

        public bool HasSameMapping(ViewportFrameKey key) => view.Equals(key.View);

        public bool Matches(ViewportFrameKey key) => LayerCount == key.LayerCount && CommonPrefixLength(key) == LayerCount;

        public int CommonPrefixLength(ViewportFrameKey key)
        {
            if (!HasSameMapping(key)) return 0;
            var index = 0;
            while (index < layers.Length && index < key.LayerCount && key.Nodes[index].Matches(layers[index])) index++;
            return index;
        }

        public ViewportFrameKey CaptureKey(int count)
        {
            var keys = new ViewportNodeKey[count];
            for (var i = 0; i < keys.Length; i++) keys[i] = new(layers[i]);
            return new(keys, view);
        }

        public void Draw(SKCanvas canvas) => Draw(canvas, 0, LayerCount);

        public void Draw(SKCanvas canvas, int start, int count)
        {
            canvas.Save();
            if (view.OutputOffset is { } offset) canvas.Translate(offset);
            canvas.Scale(view.Scale);
            if (view.OutputOffset == null) canvas.Translate(-view.Origin.X, -view.Origin.Y);
            DrawNodes(layers.AsSpan(start, count), canvas);
            canvas.Restore();
        }

        private static void DrawNodes(ReadOnlySpan<ViewportNode> nodes, SKCanvas canvas)
        {
            foreach (var node in nodes)
            {
                var layer = node.Layer;
                if (node.Children == null && node.Mask == null)
                {
                    DrawPixels(layer, canvas, layer.Opacity, layer.Blend,
                        node.Effect is { } effect ? new EffectImage(effect.Image, effect.Inset) : null, highPrecision: false);
                    continue;
                }
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(ToByte(layer.Opacity)), BlendMode = layer.Blend.ToSkia() };
                canvas.SaveLayer(paint);
                if (node.Children is { } children) DrawNodes(children, canvas);
                else
                {
                    DrawPixels(layer, canvas, 1, BlendMode.Normal, effects: null, highPrecision: false);
                    DrawRasterMask(layer, canvas, node.Mask!);
                }
                canvas.Restore();
            }
        }
    }

    internal static ViewportScene? CaptureViewport(Document document, SKSizeI size, RenderView view)
    {
        if (document.WorkingDepth != ColorDepth.Eight || !document.Profile.Equals(RgbProfile.Srgb)
            || document.CameraCpuSurface || view.Scale <= 0 || !float.IsFinite(view.Scale)
            || size.Width <= 0 || size.Height <= 0) return null;
        List<ViewportNode> visible = [];
        long textureBytes = 0;
        var origin = view.OutputOffset is { } offset ? new SKPoint(-offset.X / view.Scale, -offset.Y / view.Scale) : view.Origin;
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y)) return null;
        var visibleBounds = SKRect.Create(origin.X, origin.Y, size.Width / view.Scale, size.Height / view.Scale);
        visibleBounds.Inflate(Tile.SamplingFringe / view.Scale, Tile.SamplingFringe / view.Scale);
        return Collect(document.Layers, visible, 0) && visible.Count > 0 ? new ViewportScene([.. visible], view) : null;

        bool Collect(IReadOnlyList<Layer> nodes, List<ViewportNode> destination, int depth)
        {
            if (depth >= 8) return false; // Bound simultaneously open GPU group surfaces.
            foreach (var layer in nodes)
            {
                if (layer.Clipped) return false;
                if (!layer.Visible || layer.Opacity <= 0) continue;
                if (!layer.BlendIf.IsIdentity || layer.Blend.IsCustom()) return false;
                if (layer.IsGroup)
                {
                    if (layer.MaskEnabled && layer.Mask != null || layer.VectorMaskEnabled && layer.VectorMask != null) return false;
                    if (layer.Blend == BlendMode.PassThrough)
                    {
                        if (layer.Opacity < 1 || !Collect(layer.Children, destination, depth + 1)) return false;
                    }
                    else
                    {
                        List<ViewportNode> children = [];
                        if (!Collect(layer.Children, children, depth + 1)) return false;
                        if (children.Count != 0)
                            destination.Add(new(new Layer { Opacity = layer.Opacity, Blend = layer.Blend }, Children: [.. children]));
                    }
                    continue;
                }
                if (layer.Kind != LayerKind.Raster || layer.HasWarp || layer.HasSmartFilterMask) return false;
                if (layer.Pixels is not { } pixels)
                {
                    if (layer.Text != null || layer.Shape != null || layer.IsSmartObject) return false;
                    continue;
                }
                if (layer.SmartObject is { CanDrawVectors: true } sourceObject && layer.FilterSource == null
                    && pixels.Width == sourceObject.Width && pixels.Height == sourceObject.Height
                    && !layer.Transform.IsPureTranslation(sourceObject.Width, sourceObject.Height)) return false;
                if (layer.Transform.Distort != null)
                {
                    var source = SKRect.Create(pixels.Width, pixels.Height);
                    source.Inflate(layer.EffectMargin, layer.EffectMargin);
                    if (!Geometry.HasProjectiveCoverage(layer.Matrix, source)) return false;
                }
                if (!visibleBounds.IntersectsWith(layer.VisibleBounds)) continue;
                if (pixels.ColorType != SKColorType.Rgba8888 || pixels.AlphaType != SKAlphaType.Premul
                    || !RgbProfile.SameSpace(pixels.ColorSpace, document.Profile.Space) || Pixels.IsLive(pixels)) return false;
                if (!TryDirectMask(layer, pixels, out var mask)) return false;
                (SKBitmap Image, int Inset)? effect = null;
                if (layer.Effects?.Visible() is { IsEmpty: false } || layer.FillOpacity != 1)
                {
                    // Building an effect on the input thread would bring back the hitch this path avoids.
                    effect = LayerEffectsRenderer.Cached(pixels, mask, layer.Effects, layer.FillOpacity, existingOnly: true);
                    if (effect == null) return false;
                    mask = null; // The effect image already contains the mask.
                }

                // DrawBitmap selects this same pyramid level. Bound texture uploads on shared-memory devices too.
                var scale = ScaleOf(layer.Matrix) * view.Scale;
                if (!double.IsFinite(scale) || scale <= 0) return false;
                var width = effect?.Image.Width ?? pixels.Width;
                var height = effect?.Image.Height ?? pixels.Height;
                var levels = scale < .5 ? (int)Math.Floor(Math.Log2(1 / scale)) : 0;
                while (levels-- > 0 && width > 64 && height > 64)
                {
                    width /= 2;
                    height /= 2;
                }
                textureBytes += (long)width * height * (mask != null ? 5 : 4);
                if (textureBytes > 128 * 1024 * 1024 || width > 8192 || height > 8192) return false;
                destination.Add(new(layer.Clone(), mask, Effect: effect,
                    SourceGeneration: Pixels.ImageOf(effect?.Image ?? pixels),
                    MaskGeneration: mask == null ? null : Pixels.ImageOf(mask)));
            }
            return true;
        }
    }
}
