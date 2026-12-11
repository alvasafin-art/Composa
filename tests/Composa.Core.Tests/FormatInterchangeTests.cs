using System.Text;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;
using Xunit;

namespace Composa.Core.Tests;

public sealed class FormatInterchangeTests
{
    [Fact]
    public void Svg_viewbox_and_group_transform_create_an_editable_path()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="40" viewBox="0 0 40 20">
              <g id="Logo" transform="translate(5 1)"><path id="Icon" fill="#ff0000" d="M2 2h8v8h-8Z"/></g>
            </svg>
            """));
        var document = Assert.IsType<Document>(SvgImporter.ReadVectors(stream));
        var group = Assert.Single(document.Layers);
        Assert.Equal("Logo", group.Name);
        var icon = Assert.Single(group.Children);
        Assert.NotNull(icon.Shape?.Path);
        using var pixels = DocumentRenderer.Flatten(document);
        Assert.Equal(SKColors.Red, pixels.GetPixel(20, 10));
        Assert.Equal(0, pixels.GetPixel(6, 4).Alpha);
        var pdf = Assert.IsType<byte[]>(InterchangeVectors.ClipboardPdf(document.Layers));
        Assert.True(pdf.AsSpan().StartsWith("%PDF-"u8));
        icon.Pixels!.Dispose();
    }

    [Fact]
    public void Pdf_honors_the_selected_page_and_optional_layer_visibility()
    {
        var path = Path.Combine(Path.GetTempPath(), $"composa-{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(path, LayeredPdf());
            Assert.Equal(2, PdfImporter.PageCount(path));
            using var preview = PdfImporter.Preview(path, 1);
            Assert.Equal(SKColors.Green.Green, preview.GetPixel(5, preview.Height - 5).Green);
            var second = PdfImporter.LoadPage(path, 1, PdfImportMode.PageImage, 144, 500_000, out var warning);
            Assert.Null(warning);
            Assert.Equal((40, 40), (second.Width, second.Height));
            Assert.Single(second.Layers).Pixels!.Dispose();

            var layered = PdfImporter.LoadPage(path, 0, PdfImportMode.Layers, 72, 500_000, out warning);
            Assert.Null(warning);
            Assert.Collection(layered.Layers,
                l => Assert.Equal("Page background", l.Name),
                l => { Assert.Equal("Hidden", l.Name); Assert.False(l.Visible); },
                l => { Assert.Equal("Red", l.Name); Assert.True(l.Visible); });
            using var visible = DocumentRenderer.Flatten(layered);
            Assert.Equal(SKColors.Red, visible.GetPixel(3, 17));
            layered.Layers[1].Visible = true;
            using var changed = DocumentRenderer.Flatten(layered);
            Assert.Equal(SKColors.Blue, changed.GetPixel(15, 5));
            foreach (var layer in layered.Layers) layer.Pixels!.Dispose();
        }
        finally { File.Delete(path); }
    }

    private static byte[] LayeredPdf()
    {
        static string Commands(string source) => $"<< /Length {source.Length} >>\nstream\n{source}\nendstream";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [6 0 R 7 0 R] /D << /BaseState /ON /OFF [7 0 R] /Order [6 0 R 7 0 R] >> >> >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] /Resources << /Properties << /Red 6 0 R /Blue 7 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 20] /Resources << >> /Contents 8 0 R >>",
            Commands("1 1 1 rg 0 0 20 20 re f /OC /Red BDC 1 0 0 rg 0 0 10 10 re f EMC /OC /Blue BDC 0 0 1 rg 10 10 10 10 re f EMC"),
            "<< /Type /OCG /Name (Red) >>",
            "<< /Type /OCG /Name (Hidden) >>",
            Commands("0 0.5 0 rg 0 0 20 20 re f")
        ];
        var pdf = new StringBuilder("%PDF-1.5\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
