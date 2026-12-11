using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Vector drawing for simple editable paths in smart objects and clipboard interchange.</summary>
public static class InterchangeVectors
{
    internal static bool CanDraw(Layer layer) => !layer.Visible ||
        layer.Mask == null && layer.VectorMask == null && layer.FilterSource == null && !layer.HasWarp
        && layer.Effects?.Visible() is not { IsEmpty: false } && !layer.Clipped && layer.LayoutFrame == null
        && layer.FillOpacity == 1 && layer.BlendIf.IsIdentity
        && (layer.IsGroup ? (layer.Blend == BlendMode.Normal || layer.Blend == BlendMode.PassThrough) && layer.Children.All(CanDraw)
            : layer.Blend == BlendMode.Normal && layer.Matrix.Persp0 == 0 && layer.Matrix.Persp1 == 0
                && (layer.SmartObject?.CanDrawVectors == true
                    || layer.Shape is { Path: not null, Dash: null, StrokeOptions: null }));

    internal static void Draw(SKCanvas canvas, IEnumerable<Layer> layers)
    {
        foreach (var layer in layers)
        {
            if (!layer.Visible || layer.Opacity <= 0) continue;
            var state = canvas.SaveCount;
            using var opacity = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(255 * layer.Opacity)) };
            if (layer.Opacity < 1) canvas.SaveLayer(opacity);
            else canvas.Save();
            try
            {
                if (layer.IsGroup) { Draw(canvas, layer.Children); continue; }
                var matrix = layer.Matrix;
                canvas.Concat(in matrix);
                if (layer.SmartObject is { } source) { source.DrawVectors(canvas, null); continue; }
                if (layer.Shape is not { Path: { } path } shape || layer.Pixels is not { } pixels) continue;
                using var outline = path.Build(pixels.Width, pixels.Height);
                using var paint = new SKPaint { IsAntialias = true };
                using var fill = shape.FillGradient?.Shader(pixels, outline.TightBounds);
                using var strokeShader = shape.StrokeGradient?.Shader(pixels, outline.TightBounds);
                if (shape.FillEnabled)
                {
                    paint.Color = new SKColor(shape.Fill);
                    paint.Shader = fill;
                    canvas.DrawPath(outline, paint);
                }
                if (shape.StrokeEnabled && shape.Stroke is { } stroke && shape.StrokeWidth > 0)
                {
                    paint.Color = new SKColor(stroke);
                    paint.Shader = strokeShader;
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = (float)shape.StrokeWidth;
                    paint.StrokeCap = shape.RoundCaps ? SKStrokeCap.Round : SKStrokeCap.Butt;
                    canvas.DrawPath(outline, paint);
                }
            }
            finally { canvas.RestoreToCount(state); }
        }
    }

    public static bool CanWrite(IReadOnlyList<Layer> layers) => layers.Count > 0 && layers.All(CanDraw);

    public static byte[]? ClipboardPdf(IReadOnlyList<Layer> layers)
    {
        if (!CanWrite(layers)) return null;
        var bounds = SKRect.Empty;
        foreach (var layer in Document.Flatten(layers).Where(layer => layer.Visible && layer.Pixels != null))
            bounds = bounds.IsEmpty ? layer.Bounds : SKRect.Union(bounds, layer.Bounds);
        if (bounds.IsEmpty || !DocumentLimits.FitsSurface((long)Math.Ceiling(bounds.Width), (long)Math.Ceiling(bounds.Height))) return null;
        using var stream = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(stream))
        {
            var canvas = pdf.BeginPage(bounds.Width, bounds.Height);
            canvas.Translate(-bounds.Left, -bounds.Top);
            Draw(canvas, layers);
            pdf.EndPage();
            pdf.Close();
        }
        return stream.ToArray();
    }
}
