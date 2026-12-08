using Composa.Model;
using Composa.Vision;

namespace Composa.IO;

/// <summary>Bounded binary scene analysis inside CMPS. Depth zero marks invalid pixels.</summary>
internal static class SceneDepthAsset
{
    private const int Magic = 0x314d4443;
    private const int HeaderBytes = 81 + MoGeDepth.SourceSampleBytes;
    public const int MaxBytes = HeaderBytes + MoGeDepth.DetailedAnalysisEdge * MoGeDepth.DetailedAnalysisEdge * sizeof(float) * 4;

    public static int Size(MoGeMap map) => checked(HeaderBytes + map.Width * map.Height * sizeof(float) * 4);

    public static void Write(Stream output, MoGeMap map)
    {
        using var file = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        file.Write(Magic);
        file.Write(map.Width);
        file.Write(map.Height);
        file.Write(map.Focal);
        file.Write(Convert.FromHexString(map.ModelSha256));
        file.Write(string.IsNullOrEmpty(map.SourceSha256) ? new byte[32] : Convert.FromHexString(map.SourceSha256));
        file.Write(map.SourceWitness != null);
        file.Write(map.SourceWitness ?? new byte[MoGeDepth.SourceSampleBytes]);
        foreach (var number in map.Depth) file.Write(number);
        foreach (var number in map.Normal) file.Write(number);
    }

    public static MoGeMap Read(Stream input, long bytes)
    {
        using var file = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        if (file.ReadInt32() != Magic) throw new InvalidDataException("Invalid embedded depth map.");
        var width = file.ReadInt32();
        var height = file.ReadInt32();
        var focal = file.ReadSingle();
        if (width is < 1 or > MoGeDepth.DetailedAnalysisEdge || height is < 1 or > MoGeDepth.DetailedAnalysisEdge ||
            !float.IsFinite(focal) || focal <= 0 ||
            bytes != HeaderBytes + (long)width * height * sizeof(float) * 4)
            throw new InvalidDataException("Invalid embedded depth map dimensions or camera.");
        var model = Convert.ToHexStringLower(file.ReadBytes(32));
        if (model is not (MoGeDepth.ModelSha256 or MoGeDepth.LegacyModelSha256) && !MoGeDepth.IsMoGe3Map(model) &&
            !RelativeSceneDepth.DetailOf(model).HasValue &&
            !Enum.GetValues<SceneLightNormalModel>().Any(choice => SceneLightAnalysis.Fingerprint(choice) == model))
            throw new InvalidDataException("The embedded scene analysis uses an unsupported model.");
        var source = file.ReadBytes(32);
        var hasWitness = file.ReadBoolean();
        var witness = file.ReadBytes(MoGeDepth.SourceSampleBytes);
        var depth = new float[width * height];
        var normal = new float[depth.Length * 3];
        for (var i = 0; i < depth.Length; i++)
        {
            var number = file.ReadSingle();
            depth[i] = float.IsFinite(number) && number > 0 ? number : 0;
        }
        for (var i = 0; i < normal.Length; i++)
        {
            var number = file.ReadSingle();
            normal[i] = float.IsFinite(number) ? Math.Clamp(number, -1, 1) : 0;
        }
        return new MoGeMap(width, height, focal, depth, normal)
        {
            ModelSha256 = model,
            SourceSha256 = source.Any(component => component != 0) ? Convert.ToHexStringLower(source) : "",
            SourceWitness = hasWitness ? witness : null,
        };
    }
}
