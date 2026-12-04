using Composa.Rendering;
using SkiaSharp;

namespace Composa.Vision;

/// <summary>Runs the scene-wide depth trimap on the working grid.</summary>
internal static class WideBandDepthCoverage
{
    private static readonly string Bundle = Path.Combine(AppContext.BaseDirectory, "depth-processing");
    public static bool Enabled => File.Exists(Path.Combine(Bundle, "depth-trimap"));

    internal static SceneDepthCoverage Build(SKBitmap source, MoGeMap map, float near, float far,
        SKRectI? subjectBounds, CancellationToken cancellation)
    {
        if (!Enabled || !SubjectModels.U2NetP.IsInstalled ||
            subjectBounds.HasValue && (!PromptModels.EfficientSamTi.Encoder.IsInstalled || !PromptModels.EfficientSamTi.Decoder.IsInstalled))
            return SceneDepthCoverage.Build(source, map, near, far, cancellation);
        var scale = SceneDepthCoverage.WorkingScale(source.Width, source.Height);
        var width = Math.Max(1, (int)(source.Width * scale));
        var height = Math.Max(1, (int)(source.Height * scale));
        using var display = Pixels.DisplayCopy(source);
        using var working = Pixels.NewColor(width, height);
        using (var canvas = new SKCanvas(working))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(Pixels.ImageOf(display), SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear));
            canvas.Flush();
        }
        using var proposal = Propose(working, subjectBounds, scale, cancellation);
        return SceneDepthCoverage.BuildNeural(working, map, near, far, proposal, cancellation);
    }

    internal static SKBitmap Propose(SKBitmap image, SKRectI? bounds, double scale, CancellationToken cancellation)
    {
        if (bounds is { } b)
        {
            var box = new SKRectI((int)Math.Floor(b.Left * scale), (int)Math.Floor(b.Top * scale),
                (int)Math.Ceiling(b.Right * scale), (int)Math.Ceiling(b.Bottom * scale));
            box = SKRectI.Intersect(box, image.Info.Rect);
            if (box.Width >= 2 && box.Height >= 2)
            {
                var model = PromptModels.EfficientSamTi;
                var embedding = PromptSegmentation.Encode(image, model, cancellation);
                return PromptSegmentation.Decode(embedding, model, image.Width, image.Height, null, box, cancellation);
            }
        }
        return SubjectMatting.Matte(image, SubjectModels.U2NetP, cancellation);
    }

}
