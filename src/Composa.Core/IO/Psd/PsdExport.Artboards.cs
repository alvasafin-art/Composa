using Composa.Model;
using Composa.Rendering;
using SkiaSharp;

namespace Composa.IO.Psd;

public static partial class PsdExport
{
    private sealed class ArtboardExport
    {
        private readonly IReadOnlyList<Artboard> surfaces;
        private readonly SKRectI worldBounds;
        public Document Canvas { get; }

        public ArtboardExport(Document project)
        {
            surfaces = project.Surfaces;
            var first = project.Artboards[0].Contents;
            if (surfaces.Any(board => board.Contents.ColorMode != CanvasColorMode.RGB ||
                board.Contents.WorkingDepth != first.WorkingDepth || !board.Contents.Profile.Equals(first.Profile)))
                throw new PsdException("Photoshop requires all artboards and unframed layers to use the same RGB profile and bit depth.");
            worldBounds = surfaces.Select(board => board.Bounds).Aggregate(Geometry.Union);
            if (!DocumentLimits.FitsSurface(worldBounds.Width, worldBounds.Height, first.WorkingDepth == ColorDepth.Sixteen ? 16 : 4))
                throw new PsdException("The combined workspace is too large for one Photoshop canvas.");
            Canvas = new Document(worldBounds.Width, worldBounds.Height)
                { Profile = first.Profile, Depth = first.WorkingDepth, Resolution = first.Resolution };
        }

        private SKPointI Offset(Artboard board) => new(board.X - worldBounds.Left, board.Y - worldBounds.Top);

        public List<Record> Records()
        {
            var records = new List<Record>();
            foreach (var board in surfaces)
            {
                var offset = Offset(board);
                var background = board.IsPasteboard ? null : NativeBackground(board);
                if (!board.IsPasteboard) records.Add(new(Layer.Group("</Layer group>"), SKRectI.Empty, 3));
                foreach (var record in PsdExport.Records(board.Contents, background == null ? null : board.BackgroundLayerId, ensureNonempty: false))
                {
                    Layer? placed = null;
                    if (!record.Appearance && (record.Layer.Text != null || record.Layer.Shape != null || record.Layer.SmartObject != null))
                    {
                        placed = record.Layer.Clone();
                        placed.TranslateContent(offset.X, offset.Y);
                    }
                    records.Add(record with { Surface = board.Contents, Offset = offset, PlacedLayer = placed });
                }
                if (!board.IsPasteboard)
                {
                    var rect = SKRectI.Create(offset.X, offset.Y, board.Contents.Width, board.Contents.Height);
                    var group = Layer.Group(board.Name);
                    group.Blend = BlendMode.Normal;
                    records.Add(new(group, SKRectI.Empty, 1) { Artboard = new(rect, background) });
                }
            }
            ValidateRecords(records);
            return records;
        }

        public SKBitmap Flatten()
        {
            var merged = Pixels.NewWorkingColor(Canvas.Width, Canvas.Height, Canvas.WorkingDepth, Canvas.Profile);
            try
            {
                using var canvas = new SKCanvas(merged);
                foreach (var board in surfaces)
                {
                    using var image = DocumentRenderer.Flatten(board.Contents);
                    var offset = Offset(board);
                    canvas.DrawBitmap(image, offset.X, offset.Y);
                }
                return merged;
            }
            catch { merged.Dispose(); throw; }
        }

        public void WriteMetadata(Output output)
        {
            var origin = new D("Pnt ").Double("Hrzn", -worldBounds.Left).Double("Vrtc", -worldBounds.Top);
            output.Additional("artd", () => new D("null")
                .Long("Cnt ", surfaces.Count(board => !board.IsPasteboard))
                .Obj("autoExpandOffset", origin).Obj("origin", origin)
                .Bool("autoExpandEnabled", true).Bool("autoNestEnabled", true)
                .Bool("autoPositionEnabled", true).Bool("shrinkwrapOnSaveEnabled", true)
                .Obj("docDefaultNewArtboardBackgroundColor", ArtboardColor(SKColors.White))
                .Long("docDefaultNewArtboardBackgroundType", 1)
                .Write(output, versioned: true));
        }
    }

    private static SKColor? NativeBackground(Artboard board)
    {
        if (board.Background is not { Alpha: 255 } color || board.Contents.Layers.FirstOrDefault() is not { } layer ||
            layer.Id != board.BackgroundLayerId || !layer.Visible || layer.Opacity != 1 || layer.FillOpacity != 1 ||
            layer.Blend != BlendMode.Normal || !layer.BlendIf.IsIdentity || layer.Clipped || layer.Mask != null ||
            layer.VectorMask != null || layer.HasWarp || layer.FilterSource != null ||
            layer.Effects is { IsEmpty: false } || layer.Bounds != new SKRect(0, 0, board.Contents.Width, board.Contents.Height))
            return null;
        if (layer.Pixels is { ColorType: SKColorType.RgbaF32 } pixels)
        {
            var sample = new PixelBuffer(pixels).Read(0, 0);
            // Keep the editable raster whenever the native 8-bit descriptor would change a PSD sample.
            if (ToPsdChannel16(sample.R) != color.Red * 257 ||
                ToPsdChannel16(sample.G) != color.Green * 257 ||
                ToPsdChannel16(sample.B) != color.Blue * 257 || ToPsdChannel16(sample.A) != ushort.MaxValue)
                return null;
        }
        return color;
    }

    private static ushort ToPsdChannel16(float value) =>
        (ushort)Math.Clamp(Math.Round(value * ushort.MaxValue), 0, ushort.MaxValue);

    private static D ArtboardColor(SKColor color) => new D("RGBC")
        .Double("Rd  ", color.Red).Double("Grn ", color.Green).Double("Bl  ", color.Blue);

    private static void WriteArtboard(Output output, PsdArtboard board)
    {
        var bounds = board.Bounds;
        int type = board.Background == null ? 3 : board.Background == SKColors.White ? 1 : board.Background == SKColors.Black ? 2 : 4;
        output.Additional("artb", () => new D("artboard")
            .Obj("artboardRect", new D("classFloatRect")
                .Double("Top ", bounds.Top).Double("Left", bounds.Left)
                .Double("Btom", bounds.Bottom).Double("Rght", bounds.Right))
            .List("guideIndeces", Array.Empty<double>()).Text("artboardPresetName", "")
            .Obj("Clr ", ArtboardColor(board.Background ?? SKColors.White))
            .Long("artboardBackgroundType", type).Write(output, versioned: true));
    }
}
