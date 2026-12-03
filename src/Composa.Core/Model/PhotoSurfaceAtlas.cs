using System.Text.Json.Serialization;
using SkiaSharp;

namespace Composa.Model;

/// <summary>Triangles split at measured face boundaries, with a single shared artwork UV domain.</summary>
public sealed record PhotoSurfaceAtlas(int FaceCount, SKPoint[] Points, SKPoint[] UV, byte[] Coverage, ushort[] Triangles,
    SKPoint[][] Seams)
{
    [JsonIgnore] public bool IsValid => FaceCount is >= 1 and <= 3 && Points is { Length: > 2 and < 15000 } &&
        UV?.Length == Points.Length && Coverage?.Length == Points.Length && Triangles is { Length: > 0 and < 30000 } &&
        Triangles.Length % 3 == 0 && Triangles.All(i => i < Points.Length) && (FaceCount == 1 ? Seams is { Length: 0 } : Seams is { Length: >= 1 and <= 3 }) &&
        Seams.All(line => line is { Length: 2 } && line.All(Finite)) && Points.All(Finite) &&
        UV.All(p => p.X is >= -.0001f and <= 1.0001f && p.Y is >= -.0001f and <= 1.0001f);
    private static bool Finite(SKPoint point) => float.IsFinite(point.X) && float.IsFinite(point.Y);

    internal PhotoSurfaceAtlas Map(Func<SKPoint, SKPoint> move) => this with
    {
        Points = Points.Select(move).ToArray(),
        Seams = Seams.Select(line => line.Select(move).ToArray()).ToArray()
    };
}
