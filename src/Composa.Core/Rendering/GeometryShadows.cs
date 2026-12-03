using Composa.Editing;
using Composa.Model;
using SkiaSharp;

namespace Composa.Rendering;

internal static class GeometryShadows
{
    internal static (Layer? Contact, Layer? Cast) Render(Document document, SKBitmap silhouette,
        SKRectI subject, GeometryHarmonizeSettings state, int maxEdge, CancellationToken token)
    {
        if (!state.IsValid || !state.Plane.Matrix.TryInvert(out var toPlane)) return default;
        var bounded = state.Coverage == ShadowReceiver.Face;
        var receiver = bounded ? document.Find(state.Receiver) : null;
        if (bounded && receiver == null) return default;
        var ground = state.Plane.Matrix;
        var corners = state.Plane.Corners;
        var surfaceBounds = state.Plane.Bounds;
        var first = toPlane.MapPoint(state.First);
        var second = toPlane.MapPoint(state.Second);
        var anchor = GeometryHarmonizeSettings.Scale(first + second, .5f);
        var lead = toPlane.MapPoint(state.End) - toPlane.MapPoint(state.Anchor);
        if (!float.IsFinite(lead.Length) || lead.Length < .001f) return default;
        var horizontal = second - first;
        if (horizontal.Length < .004f) horizontal = new SKPoint(.03f, 0);
        // Interpret the selected span as the middle half of the caster width.
        var edgeA = anchor - horizontal;
        var edgeB = anchor + horizontal;
        var projector = Geometry.RectToQuad(silhouette.Width, silhouette.Height,
            [ground.MapPoint(edgeA + lead), ground.MapPoint(edgeB + lead), ground.MapPoint(edgeB), ground.MapPoint(edgeA)]);
        var castBounds = projector.MapRect(new SKRect(0, 0, silhouette.Width, silhouette.Height));
        var contact = Contact();
        try { return (contact, Cast()); }
        catch { contact?.Pixels?.Dispose(); throw; }

        Layer? Cast()
        {
            if (!Geometry.HasProjectiveCoverage(projector, new SKRect(0, 0, silhouette.Width, silhouette.Height))) return null;
            return Make("Cast shadow", state.Cast, castBounds, (canvas, set) =>
            {
                canvas.Concat(projector);
                using var tint = new SKPaint { Color = SKColors.White, IsAntialias = true };
                canvas.DrawImage(Pixels.ImageOf(silhouette), 0, 0, new SKSamplingOptions(SKFilterMode.Linear), tint);
            });
        }

        Layer? Contact()
        {
            var size = Math.Clamp(subject.Width * .09f, 2, 45);
            var bounds = new SKRect(Math.Min(state.First.X, state.Second.X), Math.Min(state.First.Y, state.Second.Y),
                Math.Max(state.First.X, state.Second.X), Math.Max(state.First.Y, state.Second.Y));
            bounds.Inflate(size * 2, size * 2);
            return Make("Contact shadow", state.Contact, bounds, (canvas, set) =>
            {
                using var brush = new SKPaint { IsAntialias = true, Color = SKColors.White, Style = SKPaintStyle.Fill };
                for (var i = 0; i < 2; i++)
                {
                    var p = i == 0 ? first : second;
                    var across = GeometryHarmonizeSettings.Scale(horizontal, .22f);
                    var along = GeometryHarmonizeSettings.Scale(lead, Math.Min(.12f, .022f / lead.Length));
                    using var path = new SKPath();
                    for (var vertex = 0; vertex < 32; vertex++)
                    {
                        var angle = vertex * MathF.PI / 16;
                        var point = ground.MapPoint(p + GeometryHarmonizeSettings.Scale(across, MathF.Cos(angle)) + GeometryHarmonizeSettings.Scale(along, MathF.Sin(angle)));
                        if (vertex == 0) path.MoveTo(point); else path.LineTo(point);
                    }
                    path.Close();
                    canvas.DrawPath(path, brush);
                }
            });
        }

        Layer? Make(string name, ShadowControls look, SKRect bounds, Action<SKCanvas, ShadowControls> draw)
        {
            token.ThrowIfCancellationRequested();
            if (look.Strength <= 0 || bounds.IsEmpty || !float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Right) ||
                !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Bottom)) return null;
            bounds.Inflate(look.Softness * 3 + 2, look.Softness * 3 + 2);
            bounds.Intersect((SKRect)document.Bounds);
            if (bounds.IsEmpty) return null;
            // Leave a dark-side blur margin even when the geometry extends just outside the face.
            if (bounded)
            {

                var workBounds = surfaceBounds;
                workBounds.Inflate(look.Softness * 3 + 2, look.Softness * 3 + 2);
                bounds.Intersect(workBounds);
            }
            if (bounds.IsEmpty) return null;
            var crop = Geometry.RoundOut(bounds);
            var scale = Math.Min(1f, maxEdge / (float)Math.Max(document.Width, document.Height));
            var w = Math.Max(1, (int)Math.Ceiling(crop.Width * scale));
            var h = Math.Max(1, (int)Math.Ceiling(crop.Height * scale));
            using var alpha = Pixels.NewMask(w, h);
            using (var canvas = new SKCanvas(alpha))
            {
                canvas.Scale(scale);
                canvas.Translate(-crop.Left, -crop.Top);
                draw(canvas, look);
            }

            var result = Pixels.NewWorkingColor(w, h, document.WorkingDepth, document.Profile);
            using var output = new SKCanvas(result);
            using var converter = new Composa.ColorManagement.RgbColorConverter(Composa.ColorManagement.RgbProfile.Srgb, document.Profile);
            using var tint = SKColorFilter.CreateBlendMode(new SKColor(converter.Convert(look.Color)).WithAlpha((byte)Math.Round(look.Strength * 255)), SKBlendMode.SrcIn);
            using var blur = SKImageFilter.CreateBlur(look.Softness * scale, look.Softness * scale);
            using var paint = new SKPaint { ColorFilter = tint, ImageFilter = blur };
            using var image = SKImage.FromBitmap(alpha);
            output.Save();
            if (bounded)
            {
                using var face = new SKPath();
                face.AddPoly(corners.Select(p => new SKPoint((p.X - crop.Left) * scale, (p.Y - crop.Top) * scale)).ToArray(), close: true);
                output.ClipPath(face, SKClipOperation.Intersect, antialias: true);
            }
            output.DrawImage(image, 0, 0, paint);
            output.Restore();
            if (receiver != null)
            {
                using var coverage = DocumentRenderer.RenderCoverage(document, receiver, crop, new SKSizeI(w, h), scale);
                using var composite = new SKPaint { BlendMode = SKBlendMode.DstIn };
                using var coverageImage = SKImage.FromBitmap(coverage);
                output.DrawImage(coverageImage, 0, 0, composite);
            }
            var layer = Layer.Raster(name, result, crop.Left, crop.Top);
            layer.Transform = new LayerTransform { X = crop.Left, Y = crop.Top, Width = crop.Width, Height = crop.Height };
            layer.Blend = BlendMode.Multiply;
            return layer;
        }
    }
}
