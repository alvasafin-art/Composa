using Composa.AI;
using Composa.Model;
using SkiaSharp;

namespace Composa.App.AI;

internal static class PartnerNodes
{
    public const string Seedream = "seedream 5.5";
    public const string SeedreamNode = "ByteDanceSeedreamNodeV3";

    internal const string RemoveBackground = "RecraftRemoveBackgroundNode";
    internal const string Upscale = "RecraftCrispUpscaleNode";
    internal const string NanoBananaUpscale = "GeminiNanoBanana3Upscale";
    internal const string Topaz = "TopazImageEnhanceV2";
    internal const string Bria = "BriaRemoveImageBackground";
    internal const string NanoBananaSvg = "GeminiNanoBanana3SVG";

    internal static bool IsNanoBananaUpscale(EngineProfile engine, AiTaskKind task) =>
        task == AiTaskKind.Upscale && engine.ApiModel is NanoBanana.Model3 or NanoBananaUpscale;

    internal static bool IsNanoBananaUtility(EngineProfile engine, AiTaskKind task) =>
        IsNanoBananaUpscale(engine, task) || engine.ApiModel == NanoBanana.Model3 && GeminiImageProfile.IsLayered(task);
    internal static bool IsTool(string? model) => model is RemoveBackground or Upscale or NanoBananaUpscale or Topaz or Bria;

    public static string NodeFor(string model) => model switch
    {
        RemoveBackground or Upscale or NanoBananaUpscale or Topaz or Bria => model,
        Seedream => SeedreamNode,
        NanoBanana.Model => "GeminiNanoBanana2V2",
        NanoBanana.Model3 => NanoBanana.Node3,
        _ => "OpenAIGPTImageNodeV2"
    };

    public static (int Width, int Height) SeedreamSize(int width, int height)
    {
        if (width < 1 || height < 1 || (double)Math.Max(width, height) / Math.Min(width, height) > 16)
            throw new InvalidOperationException("Seedream 5.5 supports aspect ratios from 1:16 through 16:1.");
        const int minPixels = 921600, maxPixels = 4624220;
        double area = (double)width * height;
        var scale = Math.Sqrt(Math.Clamp(area, minPixels, maxPixels) / area);
        var shorter = Math.Max(240, 2 * (int)Math.Round(Math.Min(width, height) * scale / 2));
        var minLong = 2 * (int)Math.Ceiling(minPixels / (2.0 * shorter));
        var maxLong = Math.Min(16 * shorter, 2 * (maxPixels / (2 * shorter)));
        var longer = Math.Clamp(2 * (int)Math.Round(Math.Max(width, height) * scale / 2), minLong, maxLong);
        return width >= height ? (longer, shorter) : (shorter, longer);
    }

    internal static string SeedreamRegionPrompt(string prompt, PromptRegion[] regions, SKRectI frame)
    {
        // BytePlus uses XYXY on a 0–999 grid relative to the first uploaded image.
        static int Coordinate(int value, int origin, int size) =>
            Math.Clamp((int)Math.Round(1000d * (value - origin) / size, MidpointRounding.AwayFromZero), 0, 999);
        var lines = RegionPrompt.InFrame(regions, frame).Select(region =>
        {
            var left = Coordinate(region.Left, frame.Left, frame.Width);
            var top = Coordinate(region.Top, frame.Top, frame.Height);
            var right = Coordinate(region.Right, frame.Left, frame.Width);
            var bottom = Coordinate(region.Bottom, frame.Top, frame.Height);
            return $"Image 1<bbox>{left} {top} {right} {bottom}</bbox> {region.Prompt.Trim()}";
        });
        return string.Join("\n", lines.Append(prompt).Where(line => line.Length > 0));
    }
}
