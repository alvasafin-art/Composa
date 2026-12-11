using Composa.Model;

namespace Composa.IO.Psd;

public static partial class PsdExport
{
    private static bool CanEmbedSmartObject(Layer layer) =>
        layer.SmartObject is { Link: null } source && layer.Pixels != null && !layer.HasWarp &&
        layer.FilterSource == null && layer.VectorMask == null && layer.LayoutFrame == null &&
        layer.Effects?.Visible() is not { IsEmpty: false } && layer.FillOpacity == 1 &&
        source.IsPortablePsdSource && layer.Transform.Corners(layer.Pixels.Width, layer.Pixels.Height).All(p =>
            float.IsFinite(p.X) && float.IsFinite(p.Y));

    internal static bool PortablePsdSource(Document document) => document.SceneCamera is not { HasMotion: true }
        && document.AlphaChannels.Count == 0 && document.AllLayers().All(layer =>
            !layer.IsAdjustment && !layer.HasWarp && layer.FilterSource == null && layer.VectorMask == null
            && layer.LayoutFrame == null && layer.AutoLayout == null && layer.FillOpacity == 1
            && layer.Effects?.Visible() is not { IsEmpty: false }
            && (layer.SmartObject == null || CanEmbedSmartObject(layer))
            && (layer.Text == null && layer.Shape == null || HasNativeContent(layer, document)));

    private static D Fraction() => new D("null").Long("numerator", 0).Long("denominator", 600);

    private static void WriteSmartObjectPlacement(Output output, Layer layer)
    {
        var source = layer.SmartObject!;
        var id = source.Id.ToString("D");
        var quad = layer.Transform.Corners(layer.Pixels!.Width, layer.Pixels.Height).SelectMany(p => new[] { (double)p.X, p.Y }).ToArray();
        output.Additional("SoLd", () =>
        {
            output.Id("soLD"); output.U32(4);
            new D("null").Text("Idnt", id).Text("placed", id).Long("PgNm", 1).Long("totalPages", 1)
                .Obj("frameStep", Fraction()).Obj("duration", Fraction()).Long("frameCount", 0).Long("Annt", 16).Long("Type", 2)
                .List("Trnf", quad).List("nonAffineTransform", quad)
                .Obj("Sz  ", new D("Pnt ").Double("Wdth", source.Width).Double("Hght", source.Height))
                .Unit("Rslt", "#Rsl", source.Resolution)
                .Obj("warp", new D("warp").Enum("warpStyle", "warpStyle", "warpNone")
                    .Double("warpValue", 0).Double("warpPerspective", 0).Double("warpPerspectiveOther", 0)
                    .Enum("warpRotate", "Ornt", "Hrzn")
                    .Obj("bounds", RectDescriptor(SkiaSharp.SKRect.Create(source.Width, source.Height), "Rctn", "#Pxl"))
                    .Long("uOrder", 0).Long("vOrder", 0))
                .Write(output, true);
        });
    }

    private static void WriteEmbeddedSmartObjects(Output output, IEnumerable<Record> records)
    {
        var sources = records.Where(record => record.Section == 0 && !record.Appearance && CanEmbedSmartObject(record.Layer))
            .Select(record => record.Layer.SmartObject!).DistinctBy(source => source.Id).ToArray();
        if (sources.Length == 0) return;
        output.Additional("lnk2", () =>
        {
            foreach (var source in sources)
            {
                var start = output.Position;
                output.U64(0);
                var id = source.Id.ToString("D");
                output.Id("liFD"); output.U32(1); output.U8((byte)id.Length); output.Id(id);
                output.Unicode("Contents.psd"); output.Id("8BPS"); output.Id("8BIM");
                var dataLength = output.Position;
                output.U64(0); output.U8(0);
                var payload = output.Position;
                Write(source.OpenDocument(), output.Stream);
                var size = output.Position - start - 8;
                output.Patch64(dataLength, output.Position - payload);
                output.Patch64(start, size);
                output.Zeros((int)((4 - size % 4) % 4));
            }
        });
    }
}
