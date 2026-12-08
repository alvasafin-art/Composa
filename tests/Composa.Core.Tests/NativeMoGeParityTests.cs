using Composa.IO;
using Composa.Vision;

namespace Composa.Core.Tests;

/// <summary>Emits the actual runtime's resized input and calibrated output for independent comparison to PyTorch infer.</summary>
public sealed class NativeMoGeParityTests
{
    [Fact]
    public void Wide_int8_maps_roundtrip_and_are_distinct_from_fp16()
    {
        Assert.Equal(0, (int)MoGeVersion.MoGe2);
        Assert.Equal(1, (int)MoGeVersion.MoGe3);
        var selected = MoGeVersion.MoGe3Int8Wide;
        var analyzer = new MoGeDepth(Path.GetTempPath(), () => selected);
        var original = new MoGeMap(1, 1, 1, [2], [0, 0, -1])
        {
            ModelSha256 = MoGeDepth.MoGe3WideLocalModel.Sha256
        };
        using var file = new MemoryStream();
        SceneDepthAsset.Write(file, original);
        file.Position = 0;
        var wide = SceneDepthAsset.Read(file, file.Length);
        Assert.True(analyzer.UsesSelectedModel(wide));
        Assert.Equal(2f, wide.Depth[0]);
        Assert.True(MoGeDepth.IsMoGe3Map(wide.ModelSha256));
        selected = MoGeVersion.MoGe3;
        Assert.False(analyzer.UsesSelectedModel(wide));
        selected = MoGeVersion.MoGe2;
        Assert.False(analyzer.UsesSelectedModel(wide));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_native_calibration_samples(bool detailed)
    {
        var directory = Environment.GetEnvironmentVariable("COMPOSA_MOGE_PARITY_CASES");
        if (directory == null) return;
        var output = Path.Combine(directory, detailed ? "native-detailed" : "native");
        Directory.CreateDirectory(output);
        var analyzer = new MoGeDepth(Path.Combine(output, "cache", Guid.NewGuid().ToString("N")));
        var cases = Directory.EnumerateFiles(directory, "*.jpg").Order().ToArray();
        Assert.True(cases.Length >= 3);
        foreach (var path in cases)
        {
            using var photo = ImageFiles.Load(path, preserveProfile: true);
            var input = MoGeDepth.PrepareInput(photo, detailed ? MoGeDepth.DetailedAnalysisEdge : MoGeDepth.AnalysisEdge);
            var map = await analyzer.Analyze(photo, CancellationToken.None, detailed);
            Assert.Equal((input.Width, input.Height), (map.Width, map.Height));
            Assert.True(map.Depth.Any(value => value > 0 && float.IsFinite(value)));
            var label = Path.Combine(output, Path.GetFileNameWithoutExtension(path));
            File.WriteAllBytes(label + ".rgb", input.Pixels);
            using var binary = new BinaryWriter(File.Create(label + ".map"));
            binary.Write(photo.Width);
            binary.Write(photo.Height);
            binary.Write(map.Width);
            binary.Write(map.Height);
            binary.Write(map.Focal);
            foreach (var value in map.Depth) binary.Write(value);
            foreach (var value in map.Normal) binary.Write(value);
        }
        Assert.Equal(cases.Length, analyzer.InferenceCount);
    }
}
