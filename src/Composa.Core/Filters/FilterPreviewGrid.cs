using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

/// <summary>The source rectangle and sampling grid for a temporary viewport filter result.</summary>
internal readonly record struct FilterPreviewGrid(SKRectI Region, int Width, int Height)
{
    // Bound CPU work independently of monitor size and document resolution.
    private const int PixelBudget = 384 * 1024;
    public double Scale => Math.Sqrt((double)Width / Region.Width * Height / Region.Height);

    public static FilterPreviewGrid ForView(SKBitmap source, SKMatrix toDocument, SKRect visible, double zoom,
        int? samplingMargin)
    {
        var region = source.Info.Rect;
        if (samplingMargin is { } margin && !visible.IsEmpty && toDocument.Persp0 == 0 && toDocument.Persp1 == 0 && toDocument.TryInvert(out var inverse))
        {
            var local = inverse.MapRect(visible);
            local.Inflate(margin, margin);
            // Quantize the crop so small pans or radius changes reuse the sampled input.
            const int tile = 128;
            var tiles = new SKRectI((int)Math.Floor(local.Left / tile) * tile, (int)Math.Floor(local.Top / tile) * tile,
                (int)Math.Ceiling(local.Right / tile) * tile, (int)Math.Ceiling(local.Bottom / tile) * tile);
            var crop = Geometry.Intersect(region, tiles);
            if (!crop.IsEmpty) region = crop;
        }

        var projectedScale = Math.Max(double.Hypot(toDocument.ScaleX, toDocument.SkewY),
            double.Hypot(toDocument.SkewX, toDocument.ScaleY)) * zoom;
        var budgetScale = Math.Sqrt((double)PixelBudget / ((long)region.Width * region.Height));
        var scale = Math.Min(1, Math.Min(budgetScale, Math.Max(.02, projectedScale)));
        return new(region, Math.Max(1, (int)Math.Floor(region.Width * scale)), Math.Max(1, (int)Math.Floor(region.Height * scale)));
    }

    public SKMatrix ToSource(int growX = 0, int growY = 0) =>
        SKMatrix.CreateTranslation(-growX, -growY)
            .PostConcat(SKMatrix.CreateScale((float)Region.Width / Width, (float)Region.Height / Height))
            .PostConcat(SKMatrix.CreateTranslation(Region.Left, Region.Top));

    public SKBitmap Sample(SKBitmap source) => Sample(Pixels.ImageOf(source), Pixels.NewLike(source, Width, Height));

    public SKBitmap SampleMask(SKImage source) => Sample(source, Pixels.NewMask(Width, Height));

    private SKBitmap Sample(SKImage image, SKBitmap sampled)
    {
        try
        {
            using var canvas = new SKCanvas(sampled);
            using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
            canvas.DrawImage(image, (SKRect)Region, SKRect.Create(Width, Height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), replace);
            return sampled;
        }
        catch { sampled.Dispose(); throw; }
    }

    public FilterSettings ScaleSettings(FilterSettings settings)
    {
        var scale = Scale;
        var toDraft = ToSource().Invert();
        SKPoint? Point(SKPoint? point) => point is { } value ? toDraft.MapPoint(value) : null;
        int Size(int value) => Math.Max(1, (int)Math.Round(value * scale));
        var blur = settings.ProgressiveBlur;
        var split = settings.RgbSplit;
        return settings with
        {
            Radius = settings.Radius * scale, BloomRadius = settings.BloomRadius * scale,
            TonalRadius = settings.TonalRadius * scale, CameraRawScale = settings.CameraRawScale * scale,
            Painterly = settings.Painterly with { BrushSize = settings.Painterly.BrushSize * scale },
            VignetteFrame = settings.VignetteFrame is { } frame ? toDraft.MapRect(frame) : null,
            ProgressiveBlur = blur with { From = blur.From * scale, To = blur.To * scale, Start = Point(blur.Start), End = Point(blur.End) },
            RgbSplit = split with { Distance = split.Distance * scale, Blur = split.Blur * scale, Center = Point(split.Center), Reach = split.Reach * scale },
            Dither = settings.Dither with { PixelSize = Size(settings.Dither.PixelSize), CellSize = Size(settings.Dither.CellSize), TextSize = Size(settings.Dither.TextSize) },
            Scanlines = settings.Scanlines with { LineSpacing = Size(settings.Scanlines.LineSpacing) }
        };
    }

    public static int? SamplingMargin(FilterSettings settings) => settings.Kind switch
    {
        FilterKind.CameraRaw when !settings.CameraRaw.Geometry.Adjusts && !settings.CameraRaw.Optics.Adjusts &&
            settings.CameraRaw.VignetteAmount == 0 && settings.CameraRaw.GrainAmount == 0
            => (int)Math.Ceiling(20 * Math.Max(1, settings.CameraRawScale)),
        FilterKind.ReduceNoise => (int)Math.Ceiling(12 * Math.Max(1, settings.CameraRawScale)),
        FilterKind.GaussianBlur or FilterKind.MotionBlur or FilterKind.HighPass or FilterKind.Sharpen
            => (int)Math.Ceiling(4 * Math.Max(1, settings.Radius)),
        FilterKind.TonalContrast => (int)Math.Ceiling(4 * Math.Max(1, settings.TonalRadius)),
        FilterKind.BloomGlow => (int)Math.Ceiling(4 * Math.Max(1, settings.BloomRadius)),
        _ => null
    };
}
