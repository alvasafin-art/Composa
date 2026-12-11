using Composa.Model;
using Composa.Rendering;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PDFtoImage;
using SkiaSharp;

namespace Composa.IO;

public enum PdfImportMode { PageImage, Layers }

[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416", Justification = "Composa desktop runs on Windows, Linux or macOS, all supported by PDFium.")]
public static partial class PdfImporter
{
    public static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public static int PageCount(string path)
    {
        using var stream = File.OpenRead(path);
        return Conversion.GetPageCount(stream);
    }

    public static SKBitmap Preview(string path, int page) => Preview(path, page, out _);

    public static SKBitmap Preview(string path, int page, out (double Width, double Height) points)
    {
        using var stream = File.OpenRead(path);
        var size = Conversion.GetPageSizes(stream, leaveOpen: true)[page];
        points = (size.Width, size.Height);
        var scale = 360 / (double)Math.Max(size.Width, size.Height);
        return Render(stream, page, Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)), SKColors.White);
    }

    public static Document LoadPage(string path, int page, PdfImportMode mode, int dpi, long budget, out string? conversion)
    {
        using var stream = File.OpenRead(path);
        var size = Conversion.GetPageSizes(stream, leaveOpen: true)[page];
        var w = Math.Ceiling(size.Width * (double)dpi / 72);
        var h = Math.Ceiling(size.Height * (double)dpi / 72);
        if (dpi is < 24 or > 1200 || !(w >= 1 && h >= 1) || w > DocumentLimits.MaxSide || h > DocumentLimits.MaxSide
            || !DocumentLimits.FitsSurface((int)w, (int)h) || w * h > budget || w * h * 4 > DocumentLimits.MaxSurfaceBytes)
            throw new InvalidDataException("The PDF page exceeds the document size or memory limit at this resolution.");
        int width = (int)w, height = (int)h;
        var document = new Document(width, height) { Resolution = dpi };
        var original = Render(stream, page, width, height, SKColors.Transparent);
        try
        {
            conversion = null;
            if (mode == PdfImportMode.Layers &&
                !TryLayers(path, page, document, original, budget, out conversion))
                document.Layers.Clear();
            if (document.Layers.Count == 0)
            {
                document.Layers.Add(Layer.Raster($"Page {page + 1}", original));
                original = null!;
            }
            document.SetActive(document.Layers[^1].Id);
            return document;
        }
        finally { original?.Dispose(); }
    }

    public static Document ClipboardPage(Stream stream, long budget)
    {
        var sizes = Conversion.GetPageSizes(stream, leaveOpen: true);
        if (sizes.Count == 0) throw new InvalidDataException("The clipboard PDF contains no pages.");
        var width = (int)Math.Ceiling(sizes[0].Width);
        var height = (int)Math.Ceiling(sizes[0].Height);
        if (!DocumentLimits.FitsSurface(width, height) || (long)width * height > budget / 2)
            throw new InvalidDataException("The clipboard PDF exceeds the document memory limit.");
        var appearance = Render(stream, 0, width, height, SKColors.Transparent);
        try
        {
            stream.Position = 0;
            using var pdf = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            if (TryPaths(pdf.Pages[0], appearance, budget) is { } vectors)
            {
                appearance.Dispose();
                return vectors;
            }
        }
        catch (Exception error) when (error is PdfReaderException or IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // The rendered clipboard page is still available if its object structure is not convertible.
        }
        var document = new Document(width, height);
        var layer = Layer.Raster("PDF artwork", appearance);
        document.Layers.Add(layer);
        document.SetActive(layer.Id);
        return document;
    }

    private static SKBitmap Render(Stream stream, int page, int width, int height, SKColor background)
    {
        stream.Position = 0;
        using var image = Conversion.ToImage(stream, page, leaveOpen: true,
            options: new PDFtoImage.RenderOptions(Width: width, Height: height, BackgroundColor: background, WithAnnotations: true));
        var pixels = Pixels.NewColor(image.Width, image.Height);
        using var canvas = new SKCanvas(pixels);
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawBitmap(image, 0, 0, paint);
        return pixels;
    }

    private static bool TryLayers(string path, int page, Document document, SKBitmap original, long budget, out string? conversion)
    {
        conversion = "The PDF layers could not be separated with the same appearance. The page was imported as one layer.";
        var adopted = false;
        try
        {
            using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            var properties = pdf.Internals.Catalog.Elements.GetDictionary("/OCProperties");
            var config = properties?.Elements.GetDictionary("/D");
            var ocgs = properties?.Elements.GetArray("/OCGs");
            if (config == null || ocgs == null || ocgs.Elements.Count == 0)
            {
                if (TryPaths(pdf.Pages[page], original, budget) is { } paths)
                {
                    document.Layers.AddRange(paths.Layers);
                    conversion = null;
                    return adopted = true;
                }
                conversion = "This PDF has no optional content layers or separable vector paths. The page was imported as one layer.";
                return false;
            }
            var groups = ocgs.Elements.OfType<PdfReference>().Where(reference => reference.Value is PdfDictionary).ToArray();
            var cost = (long)document.Width * document.Height;
            if (groups.Length != ocgs.Elements.Count || groups.Length > 64 || cost > budget / (groups.Length + 1)) return false;
            var defaultOn = config.Elements.GetName("/BaseState") != "/OFF";
            var on = config.Elements.GetArray("/ON")?.Elements.OfType<PdfReference>().Select(reference => reference.ObjectID).ToHashSet();
            var off = config.Elements.GetArray("/OFF")?.Elements.OfType<PdfReference>().Select(reference => reference.ObjectID).ToHashSet();
            // PDFsharp saves a modified document once. Reopen the original for each
            // configuration so the source's object table and references stay independent.
            SKBitmap RenderConfiguration(PdfObjectID? visible)
            {
                using var variant = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
                var optional = variant.Internals.Catalog.Elements.GetDictionary("/OCProperties")!;
                var defaults = optional.Elements.GetDictionary("/D")!;
                defaults.Elements.SetName("/BaseState", "/OFF");
                defaults.Elements.Remove("/AS");
                defaults.Elements.Remove("/OFF");
                var enabled = new PdfArray(variant);
                if (visible is { } id)
                    enabled.Elements.Add(optional.Elements.GetArray("/OCGs")!.Elements.OfType<PdfReference>()
                        .First(reference => reference.ObjectID == id));
                defaults.Elements["/ON"] = enabled;
                using var rewritten = new MemoryStream();
                variant.Save(rewritten, closeStream: false);
                return Render(rewritten, page, document.Width, document.Height, SKColors.Transparent);
            }

            var background = RenderConfiguration(null);
            document.Layers.Add(Layer.Raster("Page background", background));
            // PDF's order list is top to bottom. Groups absent from that list are appended in catalog order.
            var order = config.Elements.GetArray("/Order");
            var ordered = (order?.Elements.OfType<PdfReference>() ?? [])
                .Where(reference => groups.Any(group => group.ObjectID == reference.ObjectID))
                .Concat(groups).DistinctBy(reference => reference.ObjectID).Reverse();
            foreach (var group in ordered)
            {
                var pixels = RenderConfiguration(group.ObjectID);
                if (!RemoveBackground(pixels, background)) { pixels.Dispose(); continue; }
                var name = ((PdfDictionary)group.Value).Elements.GetString("/Name");
                var layer = Layer.Raster(string.IsNullOrWhiteSpace(name) ? "PDF layer" : name, pixels);
                layer.Visible = on?.Contains(group.ObjectID) == true || defaultOn && off?.Contains(group.ObjectID) != true;
                document.Layers.Add(layer);
            }
            if (document.Layers.Count == 1)
            {
                if (TryPaths(pdf.Pages[page], original, budget) is not { } paths) return false;
                document.Layers.Clear();
                background.Dispose();
                document.Layers.AddRange(paths.Layers);
                conversion = null;
                return adopted = true;
            }
            using var recomposed = DocumentRenderer.Flatten(document);
            if (!Matches(recomposed, original)) return false;

            conversion = null;
            return adopted = true;
        }
        catch (Exception error) when (error is PdfReaderException or IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (!adopted)
                foreach (var layer in document.Layers) layer.Pixels?.Dispose();
        }
    }

    private static Document? TryPaths(PdfPage page, SKBitmap appearance, long budget)
    {
        if (ReadPaths(page, appearance.Width, appearance.Height, budget) is not { } paths) return null;
        var adopted = false;
        try
        {
            using var rendered = DocumentRenderer.Flatten(paths);
            if (!Matches(rendered, appearance)) return null;
            adopted = true;
            return paths;
        }
        finally
        {
            if (!adopted)
                foreach (var layer in paths.AllLayers()) layer.Pixels?.Dispose();
        }
    }

    private static bool RemoveBackground(SKBitmap pixels, SKBitmap background)
    {
        var foreground = pixels.GetPixelSpan();
        var basis = background.GetPixelSpan();
        var any = false;
        for (var i = 0; i < foreground.Length; i += 4)
        {
            var pixel = foreground.Slice(i, 4);
            if (pixel.SequenceEqual(basis.Slice(i, 4))) pixel.Clear();
            else any |= pixel[3] != 0;
        }
        return any;
    }

    private static bool Matches(SKBitmap actual, SKBitmap expected)
    {
        var a = actual.GetPixelSpan();
        var b = expected.GetPixelSpan();
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 2) return false;
        return true;
    }
}
