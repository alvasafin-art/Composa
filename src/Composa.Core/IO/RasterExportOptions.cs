using Composa.ColorManagement;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.IO;

public enum ExportBackground { White, Black, Transparent }

public readonly record struct RasterExportOptions(ExportFormat Format, int Width, int Height, int Quality,
    ExportBackground Background, bool ConvertToSrgb, bool KeepMetadata)
{
    public string Extension => Format switch
    {
        ExportFormat.Jpeg => "jpg", ExportFormat.Webp => "webp", ExportFormat.Tiff => "tif", _ => "png"
    };

    public ColorDepth Depth(ColorDepth source) => Format is ExportFormat.Jpeg or ExportFormat.Webp ? ColorDepth.Eight : source;
    public bool Fits(ColorDepth source) => DocumentLimits.FitsSurface(Width, Height, Depth(source) == ColorDepth.Eight ? 4 : 16)
        && (Format != ExportFormat.Webp || Math.Max(Width, Height) <= ImageFiles.MaxWebpSide);

    public CanvasColorMode OutputMode(CanvasColorMode source) =>
        Format == ExportFormat.Tiff && !ConvertToSrgb ? source : CanvasColorMode.RGB;

    public bool AllowsTransparency(CanvasColorMode source) =>
        Format != ExportFormat.Jpeg && OutputMode(source) != CanvasColorMode.CMYK;

    /// <summary>Returns an owned transformed raster, or null when the original raster can be encoded directly.</summary>
    public SKBitmap? Prepare(SKBitmap source)
    {
        var sourceDepth = Pixels.DepthOf(source);
        if (!Fits(sourceDepth)) throw new ArgumentOutOfRangeException(nameof(Width), "The export exceeds the format or surface size limit.");
        var depth = Depth(sourceDepth);
        var sourceProfile = Pixels.ProfileOf(source);
        var profile = ConvertToSrgb ? RgbProfile.Srgb : sourceProfile;
        if (Width == source.Width && Height == source.Height && depth == sourceDepth
            && profile.Equals(sourceProfile) && Background == ExportBackground.Transparent)
            return null;

        var output = Pixels.NewWorkingColor(Width, Height, depth, profile);
        try
        {
            using var canvas = new SKCanvas(output);
            canvas.Clear(Background switch
            {
                ExportBackground.White => SKColors.White,
                ExportBackground.Black => SKColors.Black,
                _ => SKColors.Transparent
            });
            using var image = SKImage.FromBitmap(source);
            var sampling = Width == source.Width && Height == source.Height
                ? new SKSamplingOptions(SKFilterMode.Nearest)
                : new SKSamplingOptions(SKCubicResampler.Mitchell);
            canvas.DrawImage(image, new SKRect(0, 0, Width, Height), sampling);
            Pixels.ClampColor(output);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }
}
