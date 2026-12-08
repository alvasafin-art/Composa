using Composa.Editing;
using Composa.Model;
using Composa.Rendering;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Core.Tests;

public class LocalUpscaleTests
{
    [Fact]
    public void Enlarging_one_layer_preserves_the_other_layers_and_undo_restores_the_original()
    {
        var doc = new Document(8, 8);
        var editor = new EditorSession(doc);
        var background = editor.AddImageLayer("Background", Pixels.NewColor(8, 8));
        var original = Pixels.NewColor(3, 2);
        var target = editor.AddImageLayer("Detail", original);
        editor.ApplyUpscaledLayer(target, Pixels.NewColor(6, 4), 2);
        Assert.Equal(6, target.Pixels!.Width);
        Assert.Equal(8, background.Pixels!.Width);
        Assert.Equal(8, doc.Width);
        editor.Undo();
        Assert.Same(original, editor.Document.Find(target.Id)!.Pixels);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Installed_siax_preserves_alpha_and_output_dimensions(int scale)
    {
        if (!SiaxUpscaler.Model.IsInstalled) return;
        Assert.True(SiaxUpscaler.Model.Verify());
        using var source = Pixels.NewColor(19, 17);
        source.Erase(new SKColor(120, 80, 40, 128));
        using var output = SiaxUpscaler.Run(source, scale, CancellationToken.None);
        Assert.Equal(source.Width * scale, output.Width);
        Assert.Equal(source.Height * scale, output.Height);
        Assert.InRange((int)output.GetPixel(5, 5).Alpha, 127, 129);
        Assert.InRange((int)output.GetPixel(5, 5).Red, 40, 200);
    }
}
