using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Composa.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using SkiaSharp;

namespace Composa.IO;

public static partial class PdfImporter
{
    private sealed record GraphicsState(SKMatrix Matrix, string Fill = "#000000", string Stroke = "#000000",
        float Width = 1, bool RoundCaps = false);

    // Translate ordinary PDF paint operators to the same editable contours used by SVG import.
    // A page that uses operations outside this subset continues through the appearance renderer.
    private static Document? ReadPaths(PdfPage page, int width, int height, long budget)
    {
        if (page.Rotate != 0 || page.Elements.ContainsKey("/Annots")) return null;
        var box = page.CropBox;
        if (box.Width <= 0 || box.Height <= 0) box = page.MediaBox;
        if (box.Width <= 0 || box.Height <= 0) return null;
        XNamespace svg = "http://www.w3.org/2000/svg";
        var root = new XElement(svg + "svg", new XAttribute("width", width), new XAttribute("height", height));
        var sx = (float)(width / box.Width);
        var sy = (float)(height / box.Height);
        var state = new GraphicsState(new SKMatrix(sx, 0, -(float)box.X1 * sx, 0, -sy, (float)box.Y2 * sy, 0, 0, 1));
        var stack = new Stack<GraphicsState>();
        var path = new StringBuilder();
        var last = new SKPoint();
        var start = new SKPoint();
        static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        static string Rgb(float r, float g, float b)
        {
            static int Channel(float value) => (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
            return $"#{Channel(r):x2}{Channel(g):x2}{Channel(b):x2}";
        }
        void Command(char command, params float[] numbers)
        {
            path.Append(command);
            foreach (var number in numbers) path.Append(Number(number)).Append(' ');
        }
        var painted = 0;
        foreach (var item in ContentReader.ReadContent(page))
        {
            if (item is not COperator op || painted >= 2000 || path.Length > 256_000) return null;
            var operands = op.Operands.Select(value => value switch
            {
                CInteger integer => (float)integer.Value,
                CReal real => (float)real.Value,
                _ => float.NaN
            }).ToArray();
            if (operands.Any(value => !float.IsFinite(value))) return null;
            var a = operands;
            switch (op.Name)
            {
                case "q" when a.Length == 0 && stack.Count < 64: stack.Push(state); break;
                case "Q" when a.Length == 0 && stack.Count > 0 && path.Length == 0: state = stack.Pop(); break;
                case "cm" when a.Length == 6 && path.Length == 0:
                    var matrix = SKMatrix.Concat(state.Matrix, new SKMatrix(a[0], a[2], a[4], a[1], a[3], a[5], 0, 0, 1));
                    if (!matrix.TryInvert(out _)) return null;
                    state = state with { Matrix = matrix };
                    break;
                case "rg" when a.Length == 3: state = state with { Fill = Rgb(a[0], a[1], a[2]) }; break;
                case "RG" when a.Length == 3: state = state with { Stroke = Rgb(a[0], a[1], a[2]) }; break;
                case "g" when a.Length == 1: state = state with { Fill = Rgb(a[0], a[0], a[0]) }; break;
                case "G" when a.Length == 1: state = state with { Stroke = Rgb(a[0], a[0], a[0]) }; break;
                case "w" when a.Length == 1 && a[0] > 0: state = state with { Width = a[0] }; break;
                case "J" when a.Length == 1 && a[0] is 0 or 1: state = state with { RoundCaps = a[0] == 1 }; break;
                case "j" when a.Length == 1 && a[0] == 0: break;
                case "m" when a.Length == 2: Command('M', a); last = start = new(a[0], a[1]); break;
                case "l" when a.Length == 2 && path.Length > 0: Command('L', a); last = new(a[0], a[1]); break;
                case "c" when a.Length == 6 && path.Length > 0: Command('C', a); last = new(a[4], a[5]); break;
                case "v" when a.Length == 4 && path.Length > 0:
                    Command('C', last.X, last.Y, a[0], a[1], a[2], a[3]); last = new(a[2], a[3]); break;
                case "y" when a.Length == 4 && path.Length > 0:
                    Command('C', a[0], a[1], a[2], a[3], a[2], a[3]); last = new(a[2], a[3]); break;
                case "h" when a.Length == 0 && path.Length > 0: Command('Z'); last = start; break;
                case "re" when a.Length == 4:
                    Command('M', a[0], a[1]); Command('h', a[2]); Command('v', a[3]); Command('h', -a[2]); Command('Z');
                    last = start = new(a[0], a[1]);
                    break;
                case "n" when a.Length == 0: path.Clear(); break;
                case "S" or "s" or "f" or "F" or "f*" or "B" or "B*" or "b" or "b*" when a.Length == 0:
                    if (path.Length == 0) break;
                    var fill = op.Name is not ("S" or "s");
                    var stroke = op.Name is not ("f" or "F" or "f*");
                    if (op.Name is "s" or "b" or "b*") Command('Z');
                    var m = state.Matrix;
                    var transform = string.Join(" ", new[] { m.ScaleX, m.SkewY, m.SkewX, m.ScaleY, m.TransX, m.TransY }.Select(Number));
                    painted++;
                    root.Add(new XElement(svg + "path", new XAttribute("d", path.ToString()),
                        new XAttribute("transform", $"matrix({transform})"), new XAttribute("fill", fill ? state.Fill : "none"),
                        new XAttribute("stroke", stroke ? state.Stroke : "none"), new XAttribute("stroke-width", Number(state.Width)),
                        new XAttribute("stroke-linecap", state.RoundCaps ? "round" : "butt"),
                        new XAttribute("fill-rule", op.Name.EndsWith('*') ? "evenodd" : "nonzero")));
                    path.Clear();
                    break;
                default: return null;
            }
        }
        if (stack.Count != 0 || !root.HasElements) return null;
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting)));
        return SvgImporter.ReadVectors(source, budget);
    }
}
