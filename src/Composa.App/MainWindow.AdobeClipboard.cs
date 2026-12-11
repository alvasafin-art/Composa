using Avalonia.Input;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.App;

public partial class MainWindow
{
    private static readonly DataFormat<byte[]>[] PdfClipboardFormats =
        [DataFormat.CreateBytesPlatformFormat("PDF"), DataFormat.CreateBytesPlatformFormat("Portable Document Format"),
            DataFormat.CreateBytesPlatformFormat("application/pdf")];
    private static readonly DataFormat<byte[]>[] SvgClipboardFormats =
        [DataFormat.CreateBytesPlatformFormat("image/svg+xml"), DataFormat.CreateBytesPlatformFormat("SVG")];
    private static readonly DataFormat<byte[]> PngClipboardFormat = DataFormat.CreateBytesPlatformFormat("PNG");
    private const int MaxClipboardArtworkBytes = 64 * 1024 * 1024;

    private static void AddArtworkFormats(DataTransferItem item, ClipboardImage? image, ClipboardLayers? layers)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (image != null)
        {
            using var png = image.Pixels.Encode(SKEncodedImageFormat.Png, 100);
            if (png is { Size: > 0 and <= MaxClipboardArtworkBytes }) item.Set(PngClipboardFormat, png.ToArray());
        }
        if (layers != null && InterchangeVectors.ClipboardPdf(layers.Layers) is { Length: <= MaxClipboardArtworkBytes } pdf)
            foreach (var format in PdfClipboardFormats) item.Set(format, pdf);
    }

    private async Task<Document?> ExternalClipboardArtwork(long budget)
    {
        if (!OperatingSystem.IsWindows() || Clipboard is not { } clipboard) return null;
        try
        {
            await clipboardPublication;
            using var data = await clipboard.TryGetDataAsync();
            if (data == null || copyToken is { } token && await data.TryGetValueAsync(CopyTokenFormat) == token) return null;
            foreach (var format in SvgClipboardFormats)
            {
                if (await data.TryGetValueAsync(format) is not { Length: > 0 and <= MaxClipboardArtworkBytes } bytes) continue;
                using var source = new MemoryStream(bytes, writable: false);
                var document = await Task.Run(() => SvgImporter.ReadVectors(source, budget));
                if (document != null) return document;
            }
            var text = await data.TryGetValueAsync(DataFormat.Text);
            if (text is { Length: > 0 and <= MaxClipboardArtworkBytes } &&
                (text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
                    || text.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)))
            {
                using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                var document = await Task.Run(() => SvgImporter.ReadVectors(source, budget));
                if (document != null) return document;
            }
            foreach (var format in PdfClipboardFormats)
            {
                if (await data.TryGetValueAsync(format) is not { Length: > 5 and <= MaxClipboardArtworkBytes } bytes
                    || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) continue;
                using var source = new MemoryStream(bytes, writable: false);
                return await Task.Run(() => PdfImporter.ClipboardPage(source, budget));
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or System.Xml.XmlException or System.Runtime.InteropServices.ExternalException)
        {
            // An unusable interchange representation still permits the desktop bitmap.
        }
        return null;
    }
}
