using System.Globalization;
using Composa.AI;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App.AI;

internal static class NanoBanana
{
    public const string Model = "Nano Banana 2 (Gemini 3.1 Flash Image)";
    public const string Model3 = "gemini-nano-banana-3";
    public const string Node3 = "GeminiNanoBanana3";
    public const string ThinkingSetting = "nanoBananaThinkingLevel";
    public const string MaskModeSetting = "nanoBananaMaskMode";
    public const string ContextCrop = "contextCrop";
    public const string FullImage = "fullImage";
    internal static bool UsesFullImage(string? mode) => mode != ContextCrop;
    internal static bool HasMaskMode(AiTaskKind task) => task is AiTaskKind.GenerativeFill or
        AiTaskKind.RemoveObject or AiTaskKind.GenerativeExpand;
    private static readonly string[] Resolutions2 = ["1K", "2K", "4K"];
    private static readonly string[] Resolutions3 = ["1K", "2K", "4K", "8K"];
    public static readonly string[] ThinkingLevels = ["MINIMAL", "MEDIUM", "HIGH"];

    public static bool IsModel(string? model) => model is Model or Model3;
    public static IReadOnlyList<string> Resolutions(string? model) => model == Model3 ? Resolutions3 : Resolutions2;
    internal const string AutoResolution = "Auto";

    public static bool IsAutoResolution(string? value) => value is null or "low" or AutoResolution;

    internal static string[] OrderResolutionTiers(IEnumerable<string> values) => values
        .Distinct(StringComparer.Ordinal)
        .Select(value => (Value: value, Scale: TierScale(value)))
        .Where(tier => tier.Scale > 0)
        .OrderBy(tier => tier.Scale)
        .Select(tier => tier.Value).ToArray();

    private static double TierScale(string value) =>
        value == "512" ? .5 :
        value.EndsWith("K", StringComparison.OrdinalIgnoreCase) &&
        double.TryParse(value[..^1].Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var scale) &&
        double.IsFinite(scale) && scale > 0 ? scale : 0;

    public static string Resolution(string? value, string? model = null, int width = 0, int height = 0,
        IReadOnlyList<string>? available = null, (int W, int H)? aspect = null)
    {
        var tiers = available is { Count: > 0 } ? OrderResolutionTiers(available) : Resolutions(model);
        if (tiers.Count == 0) throw new InvalidOperationException("The server offers no supported Nano Banana resolution.");
        if (!IsAutoResolution(value))
        {
            if (tiers.Contains(value)) return value!;
            throw new InvalidOperationException($"Choose a supported Nano Banana resolution: {string.Join(", ", tiers)}.");
        }
        if (width <= 0 || height <= 0) return tiers[0];
        var ratio = aspect ?? Ratio(width, height);
        foreach (var tier in tiers)
        {
            var (w, h) = OutputSize(tier, ratio, model == Model3);
            if (w >= width && h >= height) return tier;
        }
        return tiers[^1];
    }

    // The tiers describe pixel area. At 1K, for instance, a 16:9 Nano Banana 3 image is 1344 × 756.
    // Native image generation dimensions: https://ai.google.dev/gemini-api/docs/image-generation#aspect_ratios
    private static (double Width, double Height) OutputSize(string tier, (int W, int H) ratio, bool version3)
    {
        var portrait = ratio.W < ratio.H;
        var landscape = portrait ? (ratio.H, ratio.W) : ratio;
        var (w1, h1, w2, h2) = (version3, landscape) switch
        {
            (true, (3, 2)) => (1248, 832, 2496, 1664),
            (true, (4, 3)) => (1152, 864, 2336, 1752),
            (true, (5, 4)) => (1120, 895, 2272, 1817),
            (true, (16, 9)) => (1344, 756, 2720, 1530),
            (true, (21, 9)) => (1493, 640, 3061, 1312),
            (true, (8, 1)) => (2816, 352, 5632, 704),
            (false, (3, 2)) => (1264, 848, 2528, 1696),
            (false, (4, 3)) => (1200, 896, 2400, 1792),
            (false, (5, 4)) => (1152, 928, 2304, 1856),
            (false, (16, 9)) => (1376, 768, 2752, 1536),
            (false, (21, 9)) => (1584, 672, 3168, 1344),
            (false, (8, 1)) => (3072, 384, 6144, 768),
            (_, (4, 1)) => (2048, 512, 4096, 1024),
            _ => (1024, 1024, 2048, 2048)
        };
        // For extra server tiers without a dimension table, scale the nearest lower documented frame.
        var scale = TierScale(tier);
        var (baseWidth, baseHeight) = scale >= 2 ? (w2, h2) : (w1, h1);
        if (scale >= 2) scale /= 2;
        var width = baseWidth * scale;
        var height = baseHeight * scale;
        return portrait ? (height, width) : (width, height);
    }

    public static string ThinkingLevel(string? value) => value switch
    {
        null or "MINIMAL" => "MINIMAL",
        "MEDIUM" or "HIGH" => value,
        _ => throw new InvalidOperationException("Choose a supported Nano Banana 3 thinking level.")
    };

    public static int ImageSlots(string? model, AiTaskKind task) =>
        task == AiTaskKind.GenerateImage ? 0 : model == Model3 && HasMaskMode(task) ? 2 : 1;
    private static readonly (int W,int H)[] Ratios=[(1,1),(2,3),(3,2),(3,4),(4,3),(4,5),(5,4),(9,16),(16,9),(21,9),(1,4),(4,1),(8,1),(1,8)];
    public static (int W,int H) Ratio(int width,int height) => Ratios.MinBy(r=>Math.Abs(Math.Log((double)r.W/r.H/((double)width/height))));
    public static string Aspect(int width,int height) { var r=Ratio(width,height); return $"{r.W}:{r.H}"; }

    internal static SKSizeI PaddedSize(int width, int height)
    {
        var ratio = Ratio(width, height);
        var units = (int)Math.Ceiling(Math.Max((double)width / ratio.W, (double)height / ratio.H));
        return new(ratio.W * units, ratio.H * units);
    }

    public static SKBitmap Pad(SKBitmap source,out SKRectI content)
    {
        var size = PaddedSize(source.Width, source.Height);
        var width = size.Width; var height = size.Height;
        if(!Composa.Model.DocumentLimits.FitsSurface(width,height)) throw new InvalidOperationException("Nano Banana reference exceeds document limits.");
        var output=Pixels.NewColor(width,height); var x=(width-source.Width)/2; var y=(height-source.Height)/2;
        content=new(x,y,x+source.Width,y+source.Height);
        using var canvas=new SKCanvas(output); using var image=SKImage.FromBitmap(source);
        // Extend edge colors into technical padding; keep every source pixel unchanged.
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        var edges = new SKRect[] { new(0,0,1,source.Height),new(source.Width-1,0,source.Width,source.Height),new(0,0,source.Width,1),new(0,source.Height-1,source.Width,source.Height) };
        var bands = new SKRect[] { new(0,y,x,y+source.Height),new(x+source.Width,y,width,y+source.Height),new(0,0,width,y),new(0,y+source.Height,width,height) };
        for (var i=0;i<edges.Length;i++) if (!bands[i].IsEmpty)
            canvas.DrawImage(image,edges[i],bands[i],new SKSamplingOptions(SKFilterMode.Nearest),paint);
        canvas.DrawImage(image,x,y,paint); return output;
    }

    public static SKBitmap Unpad(SKBitmap generated,SKRectI content,SKSizeI padded)
    {
        var aspect=(double)generated.Width/generated.Height/((double)padded.Width/padded.Height);
        if(Math.Abs(aspect-1)>.03) { generated.Dispose(); throw new InvalidDataException("Nano Banana returned an unexpected aspect ratio. No result was applied."); }
        var width=Math.Max(1,(int)Math.Round(content.Width*(double)generated.Width/padded.Width));
        var height=Math.Max(1,(int)Math.Round(content.Height*(double)generated.Height/padded.Height));
        var result=Pixels.NewColor(width,height);
        using(var canvas=new SKCanvas(result))
        {
            if (generated.Width == padded.Width && generated.Height == padded.Height)
                canvas.DrawImage(Pixels.ImageOf(generated),-content.Left,-content.Top);
            else
                canvas.DrawImage(Pixels.ImageOf(generated),new SKRect(content.Left*(float)generated.Width/padded.Width,content.Top*(float)generated.Height/padded.Height,
                    content.Right*(float)generated.Width/padded.Width,content.Bottom*(float)generated.Height/padded.Height),SKRect.Create(width,height),new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        generated.Dispose(); return result;
    }
}
