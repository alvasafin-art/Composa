using Composa.Model;
using SkiaSharp;

namespace Composa.Editing;

public sealed partial class EditorSession
{
    public void PlacePdfPages(IReadOnlyList<(int Page, Document Document)> pages, string name, SKPoint? center)
    {
        if (document.AllLayers().Count() + pages.Sum(item => item.Document.AllLayers().Count() + 1) + 1 > MaxLayers)
            throw new InvalidDataException("The imported PDF exceeds the document layer limit.");
        var group = Layer.Group(name);
        foreach (var (page, source) in pages)
        {
            var entry = Layer.Group($"Page {page + 1}");
            var origin = center ?? new SKPoint(document.Width / 2f, document.Height / 2f);
            foreach (var layer in source.AllLayers())
                if (layer.Pixels != null) layer.TranslateContent(Math.Round(origin.X - source.Width / 2f), Math.Round(origin.Y - source.Height / 2f));
            entry.Children.AddRange(source.Layers);
            group.Children.Add(entry);
        }
        Apply("Import PDF", () => document.InsertAboveActive(group));
        InvalidateAll();
        LayersChanged?.Invoke();
    }
}
