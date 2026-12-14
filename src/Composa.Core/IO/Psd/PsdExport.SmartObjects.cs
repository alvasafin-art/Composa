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

    internal static bool PortablePsdSource(Document document) => document.Artboards.Count == 0 && document.SceneCamera is not { HasMotion: true }
        && document.AlphaChannels.Count == 0 && document.AllLayers().All(layer =>
            !layer.IsAdjustment && !layer.HasWarp && layer.FilterSource == null && layer.VectorMask == null
            && layer.LayoutFrame == null && layer.AutoLayout == null && layer.FillOpacity == 1
            && layer.Effects?.Visible() is not { IsEmpty: false }
            && (layer.SmartObject == null || CanEmbedSmartObject(layer))
            && (layer.Text == null && layer.Shape == null || HasNativeContent(layer, document)));

    private static D Fraction() => new D("null").Long("numerator", 0).Long("denominator", 600);

    private static D CompositionInfo() => new D("null").Long("compID", -1).Long("originalCompID", -1);

    private static void WriteSmartObjectPlacement(Output output, Layer layer)
    {
        var source = layer.SmartObject!;
        var id = source.Id.ToString("D");
        var quad = layer.Transform.Corners(layer.Pixels!.Width, layer.Pixels.Height).SelectMany(p => new[] { (double)p.X, p.Y }).ToArray();
        var warp = new D("warp").Enum("warpStyle", "warpStyle", "warpNone")
            .Double("warpValue", 0).Double("warpPerspective", 0).Double("warpPerspectiveOther", 0)
            .Enum("warpRotate", "Ornt", "Hrzn")
            .Obj("bounds", new D("classFloatRect").Double("Top ", 0).Double("Left", 0)
                .Double("Btom", source.Height).Double("Rght", source.Width))
            .Long("uOrder", 4).Long("vOrder", 4);
        output.Additional("PlLd", () =>
        {
            output.Id("plcL"); output.U32(3); output.U8((byte)id.Length); output.Id(id);
            output.U32(1); output.U32(1); output.U32(16); output.U32(2);
            foreach (var point in quad) output.F64(point);
            output.U32(0);
            warp.Write(output, true);
        });
        output.Additional("SoLd", () =>
        {
            output.Id("soLD"); output.U32(4);
            new D("null").Text("Idnt", id).Text("placed", layer.Id.ToString("D")).Long("PgNm", 1).Long("totalPages", 1).Long("Crop", 1)
                .Obj("frameStep", Fraction()).Obj("duration", Fraction()).Long("frameCount", 1).Long("Annt", 16).Long("Type", 2)
                .List("Trnf", quad).List("nonAffineTransform", quad)
                .Obj("warp", warp).Obj("Sz  ", new D("Pnt ").Double("Wdth", source.Width).Double("Hght", source.Height))
                .Unit("Rslt", "#Rsl", source.Resolution).Long("comp", -1).Obj("compInfo", CompositionInfo())
                .Obj("ClMg", new D("ClMg").Enum("placedLayerOCIOConversion", "placedLayerOCIOConversion", "placedLayerOCIOConvertEmbedded"))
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
                output.Id("liFD"); output.U32(8); output.U8((byte)id.Length); output.Id(id);
                output.Unicode("Contents.psb"); output.Id("8BPB"); output.Id("8BIM");
                var dataLength = output.Position;
                output.U64(0); output.U8(1);
                new D("null").Obj("compInfo", CompositionInfo()).Write(output, true);
                var payload = output.Position;
                Write(source.OpenDocument(), output.Stream, largeDocument: true);
                output.Zeros((int)((4 - (output.Position - payload) % 4) % 4));
                output.Patch64(dataLength, output.Position - payload);
                output.Unicode("");
                output.F64(0);
                output.U8(0);
                new D("null").Text("contentID", Guid.NewGuid().ToString("D")).Write(output, true);
                var size = output.Position - start - 8;
                output.Patch64(start, size);
                output.Zeros((int)((4 - size % 4) % 4));
            }
        });
    }
}
