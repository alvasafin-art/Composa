using Composa.App.Dialogs;
using Composa.Editing;
using Composa.IO;
using Composa.Model;
using SkiaSharp;

namespace Composa.App;

public partial class MainWindow
{
    private async Task<(List<(int Page, Document Document)> Pages, List<string> Notes)?> ImportPdf(string path, long budget)
    {
        var count = await Busy(() => Task.Run(() => PdfImporter.PageCount(path)));
        if (await PdfImportDialog.Show(this, path, count) is not { } options) return null;
        return await Busy(() => Task.Run(() =>
        {
            var pages = new List<(int Page, Document Document)>();
            var notes = new List<string>();
            try
            {
                foreach (var page in options.Pages)
                {
                    var document = PdfImporter.LoadPage(path, page, options.Mode, options.Dpi, budget, out var note);
                    pages.Add((page, document));
                    budget -= document.RasterPixels();
                    if (note != null) notes.Add($"{Locale.T("Page")} {page + 1}. {Locale.T(note)}");
                }
                return (pages, notes);
            }
            catch
            {
                foreach (var entry in pages) DiscardPdfPage(entry.Document);
                throw;
            }
        }));
    }

    private async Task<EditorSession?> OpenPdf(string path)
    {
        if (await ImportPdf(path, DocumentLimits.DocumentPixelBudget) is not { } import) return null;
        EditorSession? opened = null;
        foreach (var (page, document) in import.Pages)
            AddSession(opened = new EditorSession(document) { SuggestedName = $"{Path.GetFileNameWithoutExtension(path)} – {Locale.T("Page")} {page + 1}" });
        settings.AddRecent(Path.GetFullPath(path));
        _ = RefreshRecentPaths();
        if (import.Notes.Count > 0) await Prompts.Alert(this, "Import PDF", string.Join("\n", import.Notes.Take(8)));
        return opened;
    }

    private async Task<bool> PlacePdf(string path, EditorSession target, SKPoint? at)
    {
        var revision = target.Revision;
        if (await ImportPdf(path, DocumentLimits.DocumentPixelBudget - target.Document.RasterPixels()) is not { } import)
            return false;
        var accepted = false;
        try
        {
            if (session != target || target.Revision != revision || target.IsInteracting) return false;
            target.PlacePdfPages(import.Pages, Path.GetFileNameWithoutExtension(path), at);
            accepted = true;
        }
        finally
        {
            if (!accepted)
                foreach (var entry in import.Pages) DiscardPdfPage(entry.Document);
        }
        if (import.Notes.Count > 0) await Prompts.Alert(this, "Import PDF", string.Join("\n", import.Notes.Take(8)));
        return true;
    }

    private static void DiscardPdfPage(Document document)
    {
        foreach (var layer in document.AllLayers()) layer.Pixels?.Dispose();
    }
}
