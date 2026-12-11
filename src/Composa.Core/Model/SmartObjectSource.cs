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
    public int Width => content.Width;
    public int Height => content.Height;
    internal double Resolution => content.Resolution;
    public Document OpenDocument() => content.Clone();

    private SmartObjectSource(Guid id, Document content, SKBitmap preview, SmartObjectLink? link = null,
        ReadOnlyMemory<byte> originalSvg = default)
    {
        Id = id; this.content = content; Preview = preview; Link = link?.Validated();
        OriginalSvg = originalSvg;
        portablePsdSource = new(() => IO.Psd.PsdExport.PortablePsdSource(content));
        CanDrawVectors = content.SceneCamera is not { HasMotion: true } && content.Layers.All(InterchangeVectors.CanDraw);
    }

    internal void DrawVectors(SKCanvas canvas, SKPaint? paint)
    {
        var state = canvas.SaveCount;
        if (paint == null) canvas.Save();
        else canvas.SaveLayer(paint);
        try
        {
            canvas.ClipRect(SKRect.Create(Width, Height));
            InterchangeVectors.Draw(canvas, content.Layers);
        }
        finally { canvas.RestoreToCount(state); }
    }

    public static SmartObjectSource Create(Document document, Guid? id = null, SmartObjectLink? link = null,
        ReadOnlyMemory<byte> originalSvg = default)
    {
        link = link?.Validated();
        if (!DocumentLimits.FitsSurface(document.Width, document.Height)) throw new ArgumentException("Invalid smart object size.");
        if (originalSvg.Length > MaxOriginalSvgBytes) throw new InvalidDataException("The original SVG exceeds the embedded source size limit.");
        var identity = id ?? Guid.NewGuid();
        Validate(document, identity, 0);
        if (document.RasterPixels() + (long)document.Width * document.Height * (document.WorkingDepth == ColorDepth.Sixteen ? 4 : 1) > DocumentLimits.DocumentPixelBudget)
            throw new InvalidOperationException($"The smart object exceeds the {DocumentLimits.DocumentBudgetMegapixels} MP document budget.");
        var snapshot = document.Clone(); snapshot.Selection = null;
        var preview = DocumentRenderer.Flatten(snapshot);
        return new(identity, snapshot, preview, link, originalSvg.ToArray());
    }

    public SmartObjectSource WithLink(SmartObjectLink? link) => new(Id, content, Preview, link, OriginalSvg);

    /// <summary>Copies the document tree while keeping the immutable rendered appearance and source pixels.</summary>
    internal SmartObjectSource CopyEmbedded(bool newIdentity, Func<SmartObjectSource, SmartObjectSource> copyChild)
    {
        var copy = OpenDocument();
        foreach (var layer in copy.AllLayers())
            if (layer.SmartObject is { } child) layer.SmartObject = copyChild(child);
        return new(newIdentity ? Guid.NewGuid() : Id, copy, Preview, originalSvg: OriginalSvg);
    }

    private static void Validate(Document document, Guid identity, int depth)
    {
        if (depth >= MaxDepth) throw new InvalidOperationException($"Smart objects may be nested at most {MaxDepth} levels.");
        foreach (var source in document.AllLayers().Select(layer => layer.SmartObject).OfType<SmartObjectSource>().Distinct())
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
