using Composa.Rendering;
using SkiaSharp;

namespace Composa.Model;

/// <summary>An immutable embedded document revision. Instances share it; edits replace it, never mutate it.</summary>
public sealed class SmartObjectSource
{
    public const int MaxDepth = 16;
    public const int MaxOriginalSvgBytes = 8 * 1024 * 1024;
    private readonly Document content;
    public Guid Id { get; }
    public SKBitmap Preview { get; }
    internal bool CanDrawVectors { get; }
    private readonly Lazy<bool> portablePsdSource;
    internal bool IsPortablePsdSource => portablePsdSource.Value;
    public SmartObjectLink? Link { get; }
    public ReadOnlyMemory<byte> OriginalSvg { get; }
    public int Width => Preview.Width;
    public int Height => Preview.Height;
    internal double Resolution => PreviewDocument(content).Resolution;

    private static Document PreviewDocument(Document document) => document.Artboards.FirstOrDefault(board => board.Id == document.ActiveArtboardId)?.Contents
        ?? document.Artboards.FirstOrDefault()?.Contents ?? document;
    public Document OpenDocument() => content.Clone();

    private SmartObjectSource(Guid id, Document content, SKBitmap preview, SmartObjectLink? link = null,
        ReadOnlyMemory<byte> originalSvg = default)
    {
        Id = id; this.content = content; Preview = preview; Link = link?.Validated();
        OriginalSvg = originalSvg;
        portablePsdSource = new(() => IO.Psd.PsdExport.PortablePsdSource(content));
        var artwork = PreviewDocument(content);
        CanDrawVectors = artwork.SceneCamera is not { HasMotion: true } && artwork.Layers.All(InterchangeVectors.CanDraw);
    }

    internal void DrawVectors(SKCanvas canvas, SKPaint? paint)
    {
        var state = canvas.SaveCount;
        if (paint == null) canvas.Save();
        else canvas.SaveLayer(paint);
        try
        {
            canvas.ClipRect(SKRect.Create(Width, Height));
            InterchangeVectors.Draw(canvas, PreviewDocument(content).Layers);
        }
        finally { canvas.RestoreToCount(state); }
    }

    public static SmartObjectSource Create(Document document, Guid? id = null, SmartObjectLink? link = null,
        ReadOnlyMemory<byte> originalSvg = default)
    {
        link = link?.Validated();
        var artwork = PreviewDocument(document);
        if (!DocumentLimits.FitsSurface(artwork.Width, artwork.Height)) throw new ArgumentException("Invalid smart object size.");
        if (originalSvg.Length > MaxOriginalSvgBytes) throw new InvalidDataException("The original SVG exceeds the embedded source size limit.");
        var identity = id ?? Guid.NewGuid();
        Validate(document, identity, 0);
        if (document.RasterPixels() + (long)artwork.Width * artwork.Height * (artwork.WorkingDepth == ColorDepth.Sixteen ? 4 : 1) > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException($"The smart object exceeds the {DocumentLimits.DocumentBudgetMegapixels} MP document budget.");
        var snapshot = document.Clone(); snapshot.Selection = null;
        var preview = DocumentRenderer.Flatten(PreviewDocument(snapshot));
        return new(identity, snapshot, preview, link, originalSvg.ToArray());
    }

    public SmartObjectSource WithLink(SmartObjectLink? link) => new(Id, content, Preview, link, OriginalSvg);

    /// <summary>Copies the document tree while keeping the immutable rendered appearance and source pixels.</summary>
    internal SmartObjectSource CopyEmbedded(bool newIdentity, Func<SmartObjectSource, SmartObjectSource> copyChild)
    {
        var copy = OpenDocument();
        foreach (var layer in ProjectLayers(copy))
            if (layer.SmartObject is { } child) layer.SmartObject = copyChild(child);
        return new(newIdentity ? Guid.NewGuid() : Id, copy, Preview, originalSvg: OriginalSvg);
    }

    private static IEnumerable<Layer> ProjectLayers(Document document) =>
        document.AllLayers().Concat(document.Artboards.SelectMany(board => board.Contents.AllLayers()));

    /// <summary>Inspect linked files across all boards without cloning embedded documents.</summary>
    public static bool HasLinkedSource(Document project, Predicate<string> matches)
    {
        var visited = new HashSet<SmartObjectSource>(ReferenceEqualityComparer.Instance);
        bool Scan(Document document)
        {
            foreach (var layer in ProjectLayers(document))
                if (layer.SmartObject is { } source && visited.Add(source) &&
                    ((source.Link is { } link && matches(link.Path)) || Scan(source.content))) return true;
            return false;
        }
        return Scan(project);
    }

    private static void Validate(Document document, Guid identity, int depth)
    {
        if (depth >= MaxDepth) throw new InvalidOperationException($"Smart objects may be nested at most {MaxDepth} levels.");
        foreach (var source in ProjectLayers(document).Select(layer => layer.SmartObject).OfType<SmartObjectSource>().Distinct())
        {
            if (source.Id == identity) throw new InvalidOperationException("A smart object cannot contain itself.");
            Validate(source.content, identity, depth + 1);
        }
    }

    internal void CollectBitmaps(HashSet<SKBitmap> into, HashSet<SmartObjectSource> visited)
    {
        if (!visited.Add(this)) return;
        into.Add(Preview); content.CollectBitmaps(into, visited, includeSelection: false);
    }
}
