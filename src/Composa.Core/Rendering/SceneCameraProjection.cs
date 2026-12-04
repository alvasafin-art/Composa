using System.Numerics;
using Composa.Model;
using Composa.Vision;
using SkiaSharp;

namespace Composa.Rendering;

/// <summary>Pinhole source and independently posed destination. Coordinates have X right, Y down, Z forward.</summary>
public sealed class SceneCameraProjection
{
    private const float Radians = MathF.PI / 180;
    private readonly int width;
    private readonly int height;
    private readonly Vector3 anchor;
    private readonly Vector3 displacement;
    private readonly Quaternion rotation;
    public float SourceFocal { get; }
    public float DestinationFocal { get; }
    public float Angle => 2 * MathF.Atan(width / (2 * DestinationFocal)) / Radians;
    public float SourceAngle => 2 * MathF.Atan(width / (2 * SourceFocal)) / Radians;
    public float? MetresPerDepth { get; }
    public float AnchorDepth => anchor.Z;
    public bool UsedLinesForFocal { get; }
    public bool Identity { get; }
    public bool OpticalOnly { get; }

    public SceneCameraProjection(MoGeMap map, int width, int height, SceneCameraPose pose, float depthScale = 1)
    {
        this.width = width;
        this.height = height;
        pose = pose.Validated();
        Identity = pose.IsIdentity;
        OpticalOnly = pose.X == 0 && pose.Y == 0 && pose.Z == 0 && pose.Pitch == 0 && pose.Yaw == 0 && pose.Roll == 0;
        var calibration = pose.Calibration;
        SourceFocal = map.Focal * width / map.Width;
        var first = Vanishing(calibration.FirstA, calibration.FirstB);
        var second = Vanishing(calibration.SecondA, calibration.SecondB);
        var centre = new Vector2(width * .5f, height * .5f);
        if (first is { } v1 && second is { } v2)
        {
            var estimated = MathF.Sqrt(-Vector2.Dot(v1 - centre, v2 - centre));
            if (estimated >= width * .2f && estimated <= width * 5)
            {
                SourceFocal = estimated;
                UsedLinesForFocal = true;
            }
        }
        Vector2? horizonPoint = null;
        Vector2 horizonDirection = default;
        if (calibration.Horizon is { } horizon)
        {
            horizonPoint = Image(horizon.A);
            horizonDirection = Image(horizon.B) - horizonPoint.Value;
        }
        else if (first is { } a && second is { } b)
        {
            horizonPoint = a;
            horizonDirection = b - a;
        }

        var basis = Quaternion.Identity;
        if (horizonPoint is { } origin && horizonDirection.LengthSquared() > 1e-4f)
        {
            if (horizonDirection.X < 0) horizonDirection = -horizonDirection;
            var dir = Vector2.Normalize(horizonDirection);
            var bank = MathF.Atan2(dir.Y, dir.X);
            var pitch = MathF.Atan2(Vector2.Dot(centre - origin, new(-dir.Y, dir.X)), SourceFocal);
            basis = Quaternion.CreateFromYawPitchRoll(0, pitch, bank);
        }

        var centreDepth = SampleDepth(map, pose.Anchor.X, pose.Anchor.Y, nearestValid: true);
        anchor = BackProject(pose.Anchor.X * width, pose.Anchor.Y * height, centreDepth > 0 ? centreDepth * depthScale : 1);
        if (calibration.KnownSegment is { } segment)
        {
            var za = SampleDepth(map, segment.A.X, segment.A.Y, nearestValid: true);
            var zb = SampleDepth(map, segment.B.X, segment.B.Y, nearestValid: true);
            if (za > 0 && zb > 0)
            {
                var pa = BackProject(segment.A.X * width, segment.A.Y * height, za * depthScale);
                var pb = BackProject(segment.B.X * width, segment.B.Y * height, zb * depthScale);
                var length = Vector3.Distance(pa, pb);
                if (length > 1e-5f) MetresPerDepth = calibration.KnownMetres / length;
            }
        }

        // Lateral moves follow the calibrated horizon. Dolly follows the original optical axis.
        displacement = Vector3.Transform(new Vector3(pose.X, pose.Y, 0) * anchor.Z, basis) + Vector3.UnitZ * (pose.Z * anchor.Z);
        var aroundAnchor = Quaternion.CreateFromYawPitchRoll(pose.Yaw * Radians, pose.Pitch * Radians, pose.Roll * Radians);
        rotation = basis * aroundAnchor * Quaternion.Conjugate(basis);
        var scale = pose.KeepSize ? Math.Clamp((anchor.Z - displacement.Z) / anchor.Z, .20f, 4) : 1;
        DestinationFocal = SourceFocal * pose.Lens * scale;
    }

    internal (Vector3 Position, Quaternion Rotation) PhysicalCamera()
    {
        var cameraToWorld = Quaternion.Conjugate(rotation);
        var centre = anchor + Vector3.Transform(displacement - anchor, cameraToWorld);
        return (centre, cameraToWorld);
    }

    private Vector2 Image(SKPoint point) => new(point.X * width, point.Y * height);
    private Vector2? Vanishing(SceneImageLine? a, SceneImageLine? b)
        => a is { } aa && b is { } bb && SceneImageLine.Intersect(aa, bb) is { } vp
            ? new(vp.X * width, vp.Y * height) : null;

    internal Vector3 BackProject(float x, float y, float z) =>
        new((x - width * .5f) * z / SourceFocal, (y - height * .5f) * z / SourceFocal, z);

    internal Vector3 Transform(Vector3 p) => Identity ? p : anchor + Vector3.Transform(p - anchor, rotation) - displacement;

    internal SKPoint Image(Vector3 point) => new(width * .5f + DestinationFocal * point.X / point.Z,
        height * .5f + DestinationFocal * point.Y / point.Z);

    internal SKPoint? ProjectThrough(SceneCameraProjection whole, SKPoint original, float depth)
    {
        if (!(depth > 0)) return null;
        var cameraPoint = whole.Transform(Transform(BackProject(original.X, original.Y, depth)));
        return cameraPoint.Z > .0001f && float.IsFinite(cameraPoint.Z) ? ImageThrough(whole, cameraPoint) : null;
    }

    internal SKPoint ImageThrough(SceneCameraProjection whole, Vector3 cameraPoint)
    {
        var image = whole.Image(cameraPoint);
        var lens = DestinationFocal / SourceFocal;
        return new(width * .5f + (image.X - width * .5f) * lens * (SourceFocal / whole.SourceFocal),
            height * .5f + (image.Y - height * .5f) * lens * (SourceFocal / whole.SourceFocal));
    }

    internal static bool ExcessiveStretch(float su, float sv, float tu, float tv,
        float ax, float ay, float bx, float by, float destinationArea, float lensArea)
    {
        var sourceArea = su * tv - sv * tu;
        var areaRatio = destinationArea / sourceArea;
        if (areaRatio <= 0 || areaRatio > 2.4f * lensArea) return true;

        // J = destination edges * inverse(source edges). The eigenvalues of J^T J
        // give the squared stretch along its principal directions.
        var xx = (ax * tv - bx * sv) / sourceArea;
        var xy = (bx * su - ax * tu) / sourceArea;
        var yx = (ay * tv - by * sv) / sourceArea;
        var yy = (by * su - ay * tu) / sourceArea;
        var trace = xx * xx + xy * xy + yx * yx + yy * yy;
        var maximum = .5f * (trace + MathF.Sqrt(Math.Max(0, trace * trace - 4 * areaRatio * areaRatio)));
        return maximum > 1.35f * 1.35f * lensArea && maximum > 3 * areaRatio;
    }

    public SKPoint? Project(SKPoint original, float depth)
    {
        if (!(depth > 0)) return null;
        var p = Transform(BackProject(original.X, original.Y, depth));
        return p.Z > .0001f && float.IsFinite(p.Z) ? Image(p) : null;
    }

    public static float SampleDepth(MoGeMap map, float u, float v, bool nearestValid = false)
    {
        var x = Math.Clamp((int)(u * map.Width), 0, map.Width - 1);
        var y = Math.Clamp((int)(v * map.Height), 0, map.Height - 1);
        var centre = map.Depth[y * map.Width + x];
        if (centre > 0 || !nearestValid) return centre;
        var limit = Math.Max(map.Width, map.Height);
        for (var r = 1; r <= limit; r *= 2)
        {
            var best = 0f;
            for (var yy = Math.Max(0, y - r); yy <= Math.Min(map.Height - 1, y + r); yy += Math.Max(1, r))
            for (var xx = Math.Max(0, x - r); xx <= Math.Min(map.Width - 1, x + r); xx += Math.Max(1, r))
                best = Math.Max(best, map.Depth[yy * map.Width + xx]);
            if (best > 0) return best;
        }
        return 0;
    }
}
