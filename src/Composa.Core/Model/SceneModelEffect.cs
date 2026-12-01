using System.Numerics;
using System.Text.Json.Serialization;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Model;

public sealed record SceneModelControls
{
    public SKPoint Position { get; init; } = new(.5f, .72f);
    public SKPoint FloorPoint { get; init; } = new(.5f, .72f);
    public float FloorDepth { get; init; }
    public float FloorNormalX { get; init; }
    public float FloorNormalY { get; init; } = -1;
    public float FloorNormalZ { get; init; }
    public float Size { get; init; } = .25f;
    public float Yaw { get; init; }
    public float Pitch { get; init; }
    public float Roll { get; init; }
    public bool Occlude { get; init; } = true;
    public float OcclusionBias { get; init; } = .035f;
    public float Shadow { get; init; } = .48f;
    public float Softness { get; init; } = 5;

    [JsonIgnore] internal Vector3 Up => Vector3.Normalize(new(FloorNormalX, FloorNormalY, FloorNormalZ));

    public SceneModelControls Validated()
    {
        static float Limit(float v, float fallback, float min, float max) => float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
        static SKPoint PositionOf(SKPoint p) => new(Limit(p.X, .5f, -1, 2), Limit(p.Y, .72f, -1, 2));
        var normal = new Vector3(FloorNormalX, FloorNormalY, FloorNormalZ);
        if (!float.IsFinite(normal.LengthSquared()) || normal.LengthSquared() < .1f) normal = -Vector3.UnitY;
        normal = Vector3.Normalize(normal);
        if (normal.Y > 0) normal = -normal;
        if (normal.Y > -.35f) normal = -Vector3.UnitY;
        return this with
        {
            Position = PositionOf(Position),
            FloorPoint = PositionOf(FloorPoint),
            FloorDepth = Limit(FloorDepth, 0, 0, 100_000),
            FloorNormalX = normal.X,
            FloorNormalY = normal.Y,
            FloorNormalZ = normal.Z,
            Size = Limit(Size, .25f, .015f, 1.6f),
            Yaw = Limit(Yaw, 0, -180, 180),
            Pitch = Limit(Pitch, 0, -90, 90),
            Roll = Limit(Roll, 0, -180, 180),
            OcclusionBias = Limit(OcclusionBias, .035f, 0, .30f),
            Shadow = Limit(Shadow, .48f, 0, 1),
            Softness = Limit(Softness, 5, 0, 80)
        };
    }
}

public sealed record SceneModelEffect(SceneModelAsset Asset, SceneModelControls Controls, MoGeMap Map, int Width, int Height)
{
    public bool Fits(Document document) => Width == document.Width && Height == document.Height;
}
