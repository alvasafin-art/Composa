using Composa.ColorManagement;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public sealed class RasterExportTests
{
    [Theory]
    [InlineData(ExportFormat.Png)]
    [InlineData(ExportFormat.Jpeg)]
    [InlineData(ExportFormat.Webp)]
    [InlineData(ExportFormat.Tiff)]
    public void Export_preserves_document_resolution_only_when_requested(ExportFormat format)
    {
        using var image = Pixels.NewWorkingColor(64, 32, ColorDepth.Eight, RgbProfile.Srgb);
        var path = Path.Combine(Path.GetTempPath(), "composa-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (double? dpi in new double?[] { 300, null })
            {
                ImageFiles.Save(image, path, format, resolution: dpi);
                Assert.Equal(dpi ?? 72, ImageResolution.Read(path), 1);
                Assert.Equal(ImageFiles.Encode(image, format, resolution: dpi), File.ReadAllBytes(path));
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(ExportBackground.Transparent, 0, 0)]
    [InlineData(ExportBackground.White, 255, 255)]
    [InlineData(ExportBackground.Black, 0, 255)]
    public void Resize_and_background_leave_source_pixels_untouched(ExportBackground background, int red, int alpha)
    {
        using var source = Pixels.NewWorkingColor(80, 60, ColorDepth.Eight, RgbProfile.Srgb);
        var options = new RasterExportOptions(ExportFormat.Webp, 40, 30, 25, background, true, false);
        using var output = options.Prepare(source)!;
        Assert.Equal((40, 30), (output.Width, output.Height));
        Assert.Equal((red, alpha), ((int)output.GetPixel(0, 0).Red, (int)output.GetPixel(0, 0).Alpha));
        Assert.Equal(0, source.GetPixel(0, 0).Alpha);
        using var decoded = SKBitmap.Decode(ImageFiles.Encode(output, options.Format, options.Quality));
        Assert.Equal((40, 30), (decoded.Width, decoded.Height));
        Assert.Equal(alpha, decoded.GetPixel(0, 0).Alpha);
    }
}
