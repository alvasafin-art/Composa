using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Text;
using SkiaSharp;

namespace Composa.Core.Tests;

public class TextGradientTests
{
    private static readonly VectorGradient Linear = new(GradientRamp.Between(0xffff0000, 0xff0000ff));
    private static readonly VectorGradient Radial = new(GradientRamp.Between(0xff00ff00, 0xff000000), Radial: true);
    private static readonly string Family = EditorSession.FontFamilies.FirstOrDefault(f => f.Contains("Sans", StringComparison.OrdinalIgnoreCase)) ?? EditorSession.FontFamilies.First();

    [Fact]
    public void Separate_gradient_and_solid_runs_render_in_their_own_bounds_and_roundtrip()
    {
        var session = EditorSession.NewCanvas(480, 180, SKColors.White);
        var layer = session.AddText(new SKPoint(12, 12), new TextStyle { Text = "MMM", Size = 100, FontFamily = Family, Color = 0xff00ff00 });
        var editor = session.EditText(layer)!;
        editor.MoveTo(1, false);
        editor.MoveTo(2, true);
        session.SetTextPaint(0xff00ff00, Linear);
        Assert.Equal(Linear, session.CurrentTextGradient);
        Assert.Null(editor.Style.GradientAt(0));
        Assert.Null(editor.Style.GradientAt(2));
        using var bitmap = new TextLayout(editor.Style).Render();
        var colors = bitmap.Pixels.Where(c => c.Alpha >= 250).ToArray();
        Assert.Contains(colors, c => c.Red > 165 && c.Green < 10);
        Assert.Contains(colors, c => c.Blue > 165 && c.Green < 10);
        Assert.Contains(colors, c => c.Green > 230 && c.Red < 10 && c.Blue < 10);
        editor.MoveTo(2, false);
        editor.MoveTo(3, true);
        session.SetTextPaint(0x8000ff00, Radial);
        var style = editor.Style;
        Assert.Equal(0x8000ff00u, style.ColorAt(2));
        Assert.True(editor.Undo());
        Assert.Null(editor.Style.GradientAt(2));
        Assert.True(editor.Redo());
        Assert.Equal(style, editor.Style);
        session.FinishText();
        using var stream = new MemoryStream();
        ProjectFile.Write(session.Document, stream);
        stream.Position = 0;
        var loaded = ProjectFile.Read(stream).Find(layer.Id)!.Text!;
        Assert.Equal(style, loaded);
        Assert.Equal(Linear, loaded.GradientAt(1));
        Assert.Equal(Radial, loaded.GradientAt(2));
        Assert.Null(loaded.GradientAt(0));
    }

    [Fact]
    public void Solid_override_clipboard_inheritance_and_preview_cancel_survive_gradient_base()
    {
        var editor = new TextEditor(new TextStyle { Text = "ABC", FontFamily = Family, FillGradient = Linear });
        editor.MoveTo(1, false);
        editor.MoveTo(2, true);
        editor.SetColor(editor.Style.Color);
        Assert.Null(editor.Style.GradientAt(1));
        Assert.Equal(Linear, editor.Style.GradientAt(0));
        var original = editor.Style;
        editor.PreviewColor(original, 0xff000000, Radial);
        Assert.Equal(Radial, editor.Style.GradientAt(1));
        editor.FinishColor(original, false);
        Assert.Equal(original, editor.Style);
        editor.SelectAll();
        var copy = editor.CopyFormattedSelection();
        editor.SetColor(0xff000000);
        Assert.False(editor.Style.HasGradients);
        editor.InsertFormatted(copy);
        Assert.Equal(Linear, editor.Style.GradientAt(0));
        Assert.Null(editor.Style.GradientAt(1));
        Assert.Equal(Linear, editor.Style.GradientAt(2));
        editor.MoveTo(1, false);
        editor.Insert("Z");
        Assert.Equal(Linear, editor.Style.GradientAt(1));
        Assert.Null(editor.Style.GradientAt(2));
        editor.SelectAll();
        editor.SetPaint(0xff000000, Radial);
        Assert.Null(editor.Style.ColorRuns);
        Assert.Equal(Radial, editor.Style.FillGradient);
    }
}
