using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

public static partial class DocumentRenderer
{
    // The filter draft is already one working-profile raster. Draw into the destination's
    // bands, preserving the normal sampling grid without a composition tile and copy per band.
    internal static unsafe void RenderFilterRaster(SKBitmap target, SKRectI changed, SKRectI viewport, RenderView view,
        SKBitmap pixels, SKMatrix transform, CancellationToken cancellation)
    {
        var frame = Geometry.Intersect(viewport, target.Info.Rect);
        var damage = Geometry.Intersect(changed, frame);
        if (damage.IsEmpty) return;
        int bands = (long)frame.Width * frame.Height < 300_000 ? 1 : Math.Clamp(frame.Height / 48, 1, Environment.ProcessorCount);
        int bandHeight = (frame.Height + bands - 1) / bands;
        int first = (damage.Top - frame.Top) / bandHeight;
        int last = (damage.Bottom - frame.Top - 1) / bandHeight;
        var address = target.GetPixels();
        var info = target.Info;
        int stride = target.RowBytes;
        if (view.Scale < .5f)
        {
            int level = (int)Math.Floor(Math.Log2(1 / ScaleOf(transform.PostConcat(SKMatrix.CreateScale(view.Scale, view.Scale)))));
            if (level > 0) Pixels.Level(pixels, ref level);
        }
        if (first == last) Draw(first);
        else Filters.FilterExecution.For(first, last + 1, Draw, cancellation);
        Pixels.Invalidate(target);

        void Draw(int band)
        {
            cancellation.ThrowIfCancellationRequested();
            int top = frame.Top + band * bandHeight;
            int height = Math.Min(frame.Bottom - top, bandHeight);
            var p = (byte*)address + (long)top * stride + frame.Left * 4;
            using var surface = SKSurface.Create(info.WithSize(frame.Width, height), (nint)p, stride);
            var canvas = surface.Canvas;
            canvas.ClipRect(new SKRect(damage.Left - frame.Left, damage.Top - top, damage.Right - frame.Left, damage.Bottom - top));
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(-frame.Left, -top);
            if (view.OutputOffset is { } offset) canvas.Translate(offset.X, offset.Y);
            canvas.Scale(view.Scale);
            if (view.OutputOffset == null) canvas.Translate(-view.Origin.X, -view.Origin.Y);
            canvas.Concat(in transform);
            using var paint = new SKPaint { BlendMode = SKBlendMode.SrcOver, Color = SKColors.White, IsAntialias = true };
            DrawBitmap(canvas, pixels, paint);
        }
    }
}
