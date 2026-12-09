using System.Text.Json.Serialization;
using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.Filters;

/// <summary>A guide in normalized source coordinates, with y measured upward from the bottom.</summary>
public readonly record struct CameraRawGuide(double StartX, double StartY, double EndX, double EndY)
{
    [JsonIgnore] public bool IsValid =>
        StartX is >= 0 and <= 1 && StartY is >= 0 and <= 1 &&
        EndX is >= 0 and <= 1 && EndY is >= 0 and <= 1 &&
        (EndX - StartX) * (EndX - StartX) + (EndY - StartY) * (EndY - StartY) > .0001;
    [JsonIgnore] internal double Angle => Math.Atan2(EndY - StartY, EndX - StartX) * 180 / Math.PI;
}

public sealed record CameraRawGeometry
{
    public bool Guided { get; init; }
    public bool Rectilinear { get; init; }
    public bool ConstrainCrop { get; init; }
    public double Vertical { get; init; }
    public double Horizontal { get; init; }
    public double Rotate { get; init; }
    public double Aspect { get; init; }
    public double Scale { get; init; }
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public CameraRawGuide[] Guides { get; init; } = [];

    [JsonIgnore] public bool Adjusts => Vertical != 0 || Horizontal != 0 || Rotate != 0 || Aspect != 0 ||
        Scale != 0 || OffsetX != 0 || OffsetY != 0 || Guided && Guides.Any(g => g.IsValid);

    internal CameraRawGeometry Normalized()
    {
        static double Limit(double value) => CameraRawSettings.Clamp(value, -100, 100, 0);
        return this with
        {
            Vertical = Limit(Vertical), Horizontal = Limit(Horizontal), Rotate = CameraRawSettings.Clamp(Rotate, -45, 45, 0),
            Aspect = Limit(Aspect), Scale = Limit(Scale), OffsetX = Limit(OffsetX), OffsetY = Limit(OffsetY),
            Guides = Guides.Where(guide => guide.IsValid).Take(16).ToArray()
        };
    }

    internal SKBitmap Apply(SKBitmap source)
    {
        double vertical = Vertical, horizontal = Horizontal, rotate = Rotate;
        if (Guided && Guides.Length > 0)
        {
            rotate -= Math.IEEERemainder(Guides[0].Angle, 90);
            if (Guides.Length > 1)
            {
                double angle = Math.IEEERemainder(Guides[1].Angle, 180);
                if (Math.Abs(angle) > 45) vertical += Math.Sign(angle) * 25;
                else horizontal += Math.Sign(angle) * 25;
            }
        }
        int width = source.Width, height = source.Height;
        double projection = Rectilinear ? .55 : 1;
        double top = vertical * width * .0018 * projection, bottom = horizontal * height * .0018 * projection;
        double shiftX = OffsetX * width * .0015, shiftY = OffsetY * height * .0015;
        double centerX = width * .5 + shiftX, centerY = height * .5 - shiftY;
        double radians = -rotate * Math.PI / 180, sin = Math.Sin(radians), cos = Math.Cos(radians);
        double aspect = 1 + Aspect / 200, zoom = 1 + Scale / 100;
        SKPoint Corner(double x, double y)
        {
            double dx = x - centerX, dy = y - centerY;
            return new((float)(centerX + (dx * cos - dy * sin) * aspect * zoom),
                (float)(centerY + (dx * sin + dy * cos) / aspect * zoom));
        }
        SKPoint[] corners =
        [
            Corner(-top + shiftX, -shiftY), Corner(width + top + shiftX, -shiftY),
            Corner(width + bottom + shiftX, height + shiftY), Corner(-bottom + shiftX, height + shiftY)
        ];
        var matrix = Geometry.RectToQuad(width, height, corners);
        var warped = Pixels.NewLike(source);
        using (var canvas = new SKCanvas(warped))
        {
            if (zoom > 0)
            {
                canvas.SetMatrix(matrix);
                canvas.DrawImage(Pixels.ImageOf(source), 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
            }
        }
        if (!ConstrainCrop) return warped;
        var crop = Pixels.ContentBounds(warped);
        if (crop.IsEmpty || crop == SKRectI.Create(width, height)) return warped;
        using (warped)
        {
            var fitted = Pixels.NewLike(source);
            float fit = Math.Min((float)width / crop.Width, (float)height / crop.Height);
            float paddingX = (width - crop.Width * fit) / 2, paddingY = (height - crop.Height * fit) / 2;
            using var canvas = new SKCanvas(fitted);
            canvas.DrawImage(Pixels.ImageOf(warped), crop, SKRect.Create(paddingX, paddingY, crop.Width * fit, crop.Height * fit),
                new SKSamplingOptions(SKFilterMode.Linear));
            return fitted;
        }
    }
}
