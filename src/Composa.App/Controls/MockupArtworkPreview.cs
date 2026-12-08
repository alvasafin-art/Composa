using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.Controls;

internal sealed class MockupArtworkPreview : Control
{
    private WeakReference<SKBitmap>? source;
    private Bitmap? image;
    private float rotation;
    private float scale;

    public MockupArtworkPreview()
    {
        Height = 113;
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    public void Update(SKBitmap? artwork, float angle, float size)
    {
        if (artwork == null || source == null || !source.TryGetTarget(out var previous) || !ReferenceEquals(previous, artwork))
        {
            image?.Dispose();
            image = null;
            source = null;
            if (artwork != null)
            {
                source = new(artwork);
                var ratio = Math.Min(1, 288.0 / Math.Max(artwork.Width, artwork.Height));
                using var reduced = Pixels.NewColor(Math.Max(1, (int)(artwork.Width * ratio)), Math.Max(1, (int)(artwork.Height * ratio)));
                using (var surface = new SKCanvas(reduced))
                    surface.DrawImage(Pixels.ImageOf(artwork), reduced.Info.Rect, new SKSamplingOptions(SKFilterMode.Linear));
                using var data = reduced.Encode(SKEncodedImageFormat.Png, 100);
                using var stream = data.AsStream();
                image = new Bitmap(stream);
            }
        }
        rotation = angle;
        scale = Math.Clamp(size, .4f, 1.18f);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        using var clip = context.PushClip(new Rect(Bounds.Size));
        const int tile = 8;
        for (var y = 0; y < Bounds.Height; y += tile)
        for (var x = 0; x < Bounds.Width; x += tile)
            context.FillRectangle((x / tile + y / tile) % 2 == 0 ? Palette.Panel : Palette.Field, new Rect(x, y, tile, tile));
        if (image == null) return;
        var fit = Math.Min(Math.Min(147, Bounds.Width - 14) / image.Size.Width, 62 / image.Size.Height) * scale;
        if (fit <= 0) return;
        var content = new Rect(-image.Size.Width * fit / 2, -image.Size.Height * fit / 2, image.Size.Width * fit, image.Size.Height * fit);
        using var transform = context.PushTransform(Matrix.CreateRotation(rotation * Math.PI / 180) *
            Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2 + 5));
        context.DrawImage(image, content);
        var outline = content.Inflate(3);
        var pen = new Pen(Palette.Active, 1);
        context.DrawRectangle(null, pen, outline);
        context.DrawLine(pen, new Point(0, outline.Top), new Point(0, outline.Top - 12));
        foreach (var point in new[] { outline.TopLeft, outline.TopRight, outline.BottomLeft, outline.BottomRight, new Point(0, outline.Top - 12) })
            context.DrawRectangle(Brushes.White, pen, new Rect(point.X - 2.5, point.Y - 2.5, 5, 5));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        image?.Dispose();
        image = null;
        source = null;
    }
}
