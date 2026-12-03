using System.Text.Json.Serialization;
using Composa.Editing;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Model;

public enum MockupSurfaceKind { Flat, LinkedPlanes, Cylinder, Fabric, PhotoSurface }

/// <summary>Five independent fabric supports, in document coordinates, between the four outer corners.</summary>
public sealed record MockupFabricSupports(SKPoint Top, SKPoint Right, SKPoint Bottom, SKPoint Left, SKPoint Center)
{
    [JsonIgnore] public SKPoint[] Points => [Top, Right, Bottom, Left, Center];
    internal MockupFabricSupports Map(Func<SKPoint, SKPoint> map) =>
        new(map(Top), map(Right), map(Bottom), map(Left), map(Center));

    internal MockupFabricSupports With(int index, SKPoint point) => index switch
    {
        0 => this with { Top = point }, 1 => this with { Right = point },
        2 => this with { Bottom = point }, 3 => this with { Left = point }, _ => this with { Center = point }
    };
}

/// <summary>One continuous artwork UV range across the seam or a curved surface.</summary>
public sealed record MockupSurfaceDetails(MockupSurfaceKind Kind, SKPoint First, SKPoint Second,
    float Join = .5f, float Arc = 145, float Rim = .07f, MockupFabricSupports? Fabric = null, PhotoSurfaceMesh? Photo = null)
{
    [JsonIgnore] public SKPoint[] ExtraPoints => Kind switch
    {
        MockupSurfaceKind.Fabric => Fabric?.Points ?? [],
        MockupSurfaceKind.PhotoSurface => [],
        _ => [First, Second]
    };

    public static MockupSurfaceDetails? Create(MockupSurfaceKind kind, MockupQuad quad)
    {
        var map = quad.Matrix;
        var a = map.MapPoint(.5f, 0);
        var b = map.MapPoint(.5f, 1);
        return kind switch
        {
            MockupSurfaceKind.LinkedPlanes => new(kind, a, b),
            MockupSurfaceKind.Cylinder => new(kind, a + Scale(b - a, .07f), b + Scale(b - a, .07f)),
            MockupSurfaceKind.Fabric => new(kind, default, default,
                Fabric: new(a, map.MapPoint(1, .5f), b, map.MapPoint(0, .5f), map.MapPoint(.5f, .5f))),
            _ => null
        };
    }

    public MockupSurfaceDetails WithRim(MockupQuad quad, float rim)
    {
        var map = quad.Matrix;
        var offset = Scale(map.MapPoint(.5f, 1) - map.MapPoint(.5f, 0), rim - Rim);
        return this with { Rim = rim, First = First + offset, Second = Second + offset };
    }

    internal MockupSurfaceDetails Map(Func<SKPoint, SKPoint> map) => Kind switch
    {
        MockupSurfaceKind.Fabric => this with { Fabric = Fabric?.Map(map) },
        MockupSurfaceKind.PhotoSurface => this with { Photo = Photo?.MovePoints(map) },
        _ => this with { First = map(First), Second = map(Second) }
    };

    internal MockupSurfaceDetails WithPoint(int index, SKPoint point) => Kind == MockupSurfaceKind.Fabric
        ? this with { Fabric = Fabric!.With(index, point) } : index == 0 ? this with { First = point } : this with { Second = point };

    internal static SKPoint Scale(SKPoint p, float scale) => new(p.X * scale, p.Y * scale);
}

/// <summary>Photo association and retained controls for reopening Smart Mockup.</summary>
public sealed record SmartMockupSettings(Guid Receiver, MockupQuad Surface, double Lighting)
{
    public float ManualScale { get; init; } = 1;
    public float ManualAngle { get; init; }
    public MockupQuad? Artwork { get; init; }
    public MockupSurfaceDetails? Shape { get; init; }
    [JsonIgnore] public MoGeMap? PhotoDepth { get; init; }
}
