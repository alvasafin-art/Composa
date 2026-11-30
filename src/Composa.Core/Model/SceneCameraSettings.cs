using System.Numerics;
using System.Text.Json.Serialization;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Model;

public enum SceneCameraTarget { Background, Subject, Scene }

public readonly record struct SceneImageLine(SKPoint A, SKPoint B)
{
    [JsonIgnore]
    public Vector2 Direction => new(B.X - A.X, B.Y - A.Y);

    internal static Vector2? Intersect(SceneImageLine a, SceneImageLine b)
    {
        var da = a.Direction;
        var db = b.Direction;
        var determinant = da.X * db.Y - da.Y * db.X;
        if (MathF.Abs(determinant) < 1e-6f) return null;
        var x = b.A.X - a.A.X;
        var y = b.A.Y - a.A.Y;
        var point = new Vector2(a.A.X, a.A.Y) + da * ((x * db.Y - y * db.X) / determinant);
        return float.IsFinite(point.X) && float.IsFinite(point.Y) ? point : null;
    }

    internal bool IsUsable => Good(A) && Good(B) && Direction.LengthSquared() > 1e-6f;
    internal static bool Good(SKPoint p) => float.IsFinite(p.X) && float.IsFinite(p.Y)
        && p.X is >= 0 and <= 1 && p.Y is >= 0 and <= 1;
}

public sealed record SceneCameraCalibration
{
    public SceneImageLine? Horizon { get; init; }
    public SceneImageLine? FirstA { get; init; }
    public SceneImageLine? FirstB { get; init; }
    public SceneImageLine? SecondA { get; init; }
    public SceneImageLine? SecondB { get; init; }
    public SceneImageLine? KnownSegment { get; init; }
    public float KnownMetres { get; init; } = 1;

    internal SceneCameraCalibration Validated() => this with
    {
        Horizon = Line(Horizon), FirstA = Line(FirstA), FirstB = Line(FirstB),
        SecondA = Line(SecondA), SecondB = Line(SecondB), KnownSegment = Line(KnownSegment),
        KnownMetres = float.IsFinite(KnownMetres) ? Math.Clamp(KnownMetres, .001f, 10000f) : 1,
    };

    private static SceneImageLine? Line(SceneImageLine? line) => line is { IsUsable: true } ? line : null;
}

/// <summary>Pose relative to the estimated source camera, with movement in fractions of the anchor depth.</summary>
public sealed record SceneCameraPose
{
    public SKPoint Anchor { get; init; } = new(.5f, .5f);
    public float X { get; init; }
    public float Y { get; init; }
    public float Z { get; init; }
    public float Pitch { get; init; }
    public float Yaw { get; init; }
    public float Roll { get; init; }
    public float Lens { get; init; } = 1;
    public bool KeepSize { get; init; }
    public SceneCameraCalibration Calibration { get; init; } = new();

    [JsonIgnore]
    public bool IsIdentity => X == 0 && Y == 0 && Z == 0 && Pitch == 0 && Yaw == 0 && Roll == 0 && Lens == 1;

    public SceneCameraPose Validated() => this with
    {
        Anchor = SceneImageLine.Good(Anchor) ? Anchor : new(.5f, .5f),
        X = Limit(X, 0, -.45f, .45f), Y = Limit(Y, 0, -.45f, .45f), Z = Limit(Z, 0, -.45f, .45f),
        Pitch = Limit(Pitch, 0, -35, 35), Yaw = Limit(Yaw, 0, -35, 35), Roll = Limit(Roll, 0, -35, 35),
        Lens = Limit(Lens, 1, .55f, 2.2f), Calibration = (Calibration ?? new()).Validated(),
    };

    public SceneCameraPose Reduced() => this with
    {
        X = X * .5f, Y = Y * .5f, Z = Z * .5f, Pitch = Pitch * .5f, Yaw = Yaw * .5f, Roll = Roll * .5f,
        Lens = (1 + Lens) * .5f,
    };

    public SceneCameraPose ResetPose() => new() { Anchor = Anchor, Calibration = Calibration, KeepSize = KeepSize };

    internal static float Limit(float number, float fallback, float min, float max) =>
        float.IsFinite(number) ? Math.Clamp(number, min, max) : fallback;
}

public sealed record SceneCameraSettings
{
    public SceneCameraTarget Target { get; init; } = SceneCameraTarget.Scene;
    public Guid? SubjectLayer { get; init; }
    public bool SelectedPixels { get; init; }
    public SceneCameraPose Background { get; init; } = new();
    public SceneCameraPose Subject { get; init; } = new();
    public SceneCameraPose Scene { get; init; } = new();
    public float FillX { get; init; }
    public float FillY { get; init; }
    public float FillScale { get; init; } = 1;

    public SceneCameraPose For(SceneCameraTarget target) => target switch
    {
        SceneCameraTarget.Background => Background,
        SceneCameraTarget.Subject => Subject,
        _ => Scene,
    };
    public SceneCameraSettings With(SceneCameraTarget target, SceneCameraPose pose) => target switch
    {
        SceneCameraTarget.Background => this with { Background = pose.Validated() },
        SceneCameraTarget.Subject => this with { Subject = pose.Validated() },
        _ => this with { Scene = pose.Validated() },
    };
    public SceneCameraSettings Validated() => this with
    {
        Target = Enum.IsDefined(Target) ? Target : SceneCameraTarget.Scene,
        Background = (Background ?? new()).Validated(), Subject = (Subject ?? new()).Validated(), Scene = (Scene ?? new()).Validated(),
        FillX = SceneCameraPose.Limit(FillX, 0, -1, 1), FillY = SceneCameraPose.Limit(FillY, 0, -1, 1),
        FillScale = SceneCameraPose.Limit(FillScale, 1, .3f, 3),
    };
}

/// <summary>Camera, immutable source-coordinate analysis and optional explicitly supplied missing-area plate.</summary>
public sealed record SceneCameraEffect(SceneCameraSettings Settings, MoGeMap Map, int Width, int Height,
    int SourceRevision, SKBitmap? SubjectSelection = null, SKBitmap? Fill = null, MoGeMap? BackgroundMap = null)
{
    public bool HasMotion => !Settings.Background.IsIdentity || !Settings.Subject.IsIdentity || !Settings.Scene.IsIdentity;

    internal bool Fits(Document document) => Width == document.Width && Height == document.Height
        && (!Settings.SelectedPixels || SubjectSelection is { } selection && selection.Width == Width && selection.Height == Height)
        && (Settings.SubjectLayer == null || document.Layers.Any(layer => layer.Id == Settings.SubjectLayer));
}
