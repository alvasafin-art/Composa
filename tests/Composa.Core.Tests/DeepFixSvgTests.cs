using System.Text;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Core.Tests;

public class DeepFixSvgTests
{
    private static Document Import(string shape)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(
            $"<svg xmlns='http://www.w3.org/2000/svg' width='32' height='32'>{shape}</svg>"));
        return Assert.IsType<Document>(SvgImporter.ReadVectors(source));
    }

    [Theory]
    [InlineData("#ff000080", "1", 128)]
    [InlineData("#F008", "1", 136)]
    [InlineData("#Ff000080", ".5", 64)]
    [InlineData("#ff0000", "1", 255)]
    [InlineData("#f00", "1", 255)]
    public void CssAlphaIsLastAndMultipliesPaintOpacity(string fill, string opacity, int alpha)
    {
        var document = Import($"<rect width='20' height='20' fill='{fill}' fill-opacity='{opacity}'/>");
        using var image = DocumentRenderer.Flatten(document);
        Assert.Equal(new SKColor(255, 0, 0, (byte)alpha), image.GetPixel(10, 10));
    }

    [Theory]
    [InlineData("M4 4 H14 V14 Z M18 4 H28 V14")]
    [InlineData("M18 4 H28 V14 M4 4 H14 V14 Z")]
    public void MixedStrokeRetainsEachContoursClosure(string path)
    {
        var document = Import($"<path d='{path}' fill='none' stroke='blue' stroke-width='2'/>");
        using var data = new MemoryStream();
        ProjectFile.Write(document, data);
        data.Position = 0;
        using var image = DocumentRenderer.Flatten(ProjectFile.Read(data));
        Assert.Equal(SKColors.Blue, image.GetPixel(9, 9));
        Assert.Equal(0, image.GetPixel(23, 9).Alpha);
        Assert.Equal(SKColors.Blue, image.GetPixel(22, 4));
    }

    [Theory]
    [InlineData("polyline points='4,4 28,4 28,28'", false)]
    [InlineData("path d='M4 4 L28 4 L28 28'", false)]
    [InlineData("path d='M4 4 L28 4 L28 28 Z'", true)]
    [InlineData("polygon points='4,4 28,4 28,28'", true)]
    public void OnlyExplicitCloseStrokesTheLastEdge(string geometry, bool closed)
    {
        var document = Import($"<{geometry} fill='red' stroke='#0000FFFF' stroke-width='6'/>");
        using var data = new MemoryStream();
        ProjectFile.Write(document, data);
        data.Position = 0;
        var loaded = ProjectFile.Read(data);
        Assert.Equal(closed, Assert.Single(loaded.Layers).Shape!.Path!.Closed);
        using var image = DocumentRenderer.Flatten(loaded);
        Assert.Equal(SKColors.Blue, image.GetPixel(16, 4));
        Assert.Equal(SKColors.Red, image.GetPixel(20, 13));
        Assert.Equal(closed ? 255 : 0, image.GetPixel(15, 17).Alpha);
    }
}
