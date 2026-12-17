using SkiaSharp;

namespace Composa.Model;

public sealed record Artboard(Guid Id, string Name, int X, int Y, Document Contents, Guid? BackgroundLayerId = null)
{
    /// <summary>An internal transparent surface for unframed layers. Never a page or an export target.</summary>
    public bool IsPasteboard { get; init; }
    public const int MaxCount = 256;
    public const int MaxNameLength = 200;
    public const int MaxPosition = 1_000_000;
    public SKColor? Background => BackgroundLayerId is { } id &&
        Contents.Find(id)?.Pixels is { Width: 1, Height: 1 } pixels ? pixels.GetPixel(0, 0) : null;
    public SKRectI Bounds => new(X, Y, X + Contents.Width, Y + Contents.Height);
}
