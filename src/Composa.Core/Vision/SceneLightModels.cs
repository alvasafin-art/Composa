namespace Composa.Vision;

public enum SceneLightNormalModel { Metric3D, MarigoldW4A16, MarigoldInt8 }

public static class SceneLightModels
{
    private const string MetricSource = "https://huggingface.co/onnx-community/metric3d-vit-small";
    private const string MetricRevision = "ee63b95d92d2f629b3e019e88f57eea7c1e97d4b";
    private const string MarigoldSource = "https://huggingface.co/prs-eth/marigold-normals-v1-1";
    private const string MarigoldRevision = "09cfdd258cb281fa006cf1afcd2284376d16687d";
    public const string Release = "https://github.com/alvasafin-art/Composa/releases/tag/models-marigold-normals-v1";
    private const string Assets = "https://github.com/alvasafin-art/Composa/releases/download/models-marigold-normals-v1/";
    private const string MarigoldLicence = "CreativeML Open RAIL++-M";
    private const string MarigoldAttribution = "ETH Zürich PRS Lab and Stability AI; quantized by Composa";

    private sealed record ModelFile(string Key, string Title, string Filename, string Hash, long Length,
        string Terms, string Credit, string Page, string Download)
        : OnnxModel(Key, Title, Filename, Hash, Length, Terms, Credit, Page, Download);

    public static OnnxModel Depth { get; } = RelativeLightDepth.Model;
    public static OnnxModel Metric { get; } = new ModelFile("lighting-metric3d-vits", "Metric3Dv2 ViT-Small",
        "metric3dv2_vits_normal.onnx", "674a665052f01bb2b64687200182f3380f0a462f4b6ef2e51fefd06c84d8ee75",
        150_739_433, "BSD-2-Clause", "Wei Yin and Mu Hu; ONNX Community export",
        MetricSource, $"{MetricSource}/resolve/{MetricRevision}/onnx/model.onnx");
    public static OnnxModel W4A16 { get; } = Marigold("lighting-marigold-w4a16", "Marigold v1.1 W4A16",
        "marigold-normals-v1-1-unet-w4a16.safetensors", "a92455d2b9bd3a81992e1c6b7fb05378826daeb2b75c7e15249337011bfb06df", 461_369_256);
    public static OnnxModel Int8 { get; } = Marigold("lighting-marigold-int8", "Marigold v1.1 INT8",
        "marigold-normals-v1-1-unet-w8a16.safetensors", "183004310c70735023d94b1e8a307379793c961ada3ce04bba8debfb87ee0943", 867_190_160);
    internal static OnnxModel Conditioning { get; } = Marigold("lighting-marigold-conditioning", "Marigold empty conditioning",
        "marigold-normals-v1-1-conditioning.safetensors", "b7996b550a1b94c20e4805f11207c4feecbff85a4c3be90c5018e2bb27374116", 4_512);
    internal static OnnxModel Vae { get; } = new ModelFile("lighting-marigold-vae", "Marigold VAE FP16",
        "marigold-normals-v1-1-vae.fp16.safetensors", "3e4c08995484ee61270175e9e7a072b66a6e4eeb5f0c266667fe1f45b90daf9a",
        167_335_342, MarigoldLicence, MarigoldAttribution, MarigoldSource,
        $"{MarigoldSource}/resolve/{MarigoldRevision}/vae/diffusion_pytorch_model.fp16.safetensors");

    private static OnnxModel Marigold(string id, string name, string file, string hash, long length) =>
        new ModelFile(id, name, file, hash, length, MarigoldLicence, MarigoldAttribution, MarigoldSource, Assets + file);

    public static OnnxModel Normal(SceneLightNormalModel model) => model switch
    {
        SceneLightNormalModel.MarigoldW4A16 => W4A16,
        SceneLightNormalModel.MarigoldInt8 => Int8,
        _ => Metric
    };

    public static OnnxModel[] Files(SceneLightNormalModel model) => model == SceneLightNormalModel.Metric3D
        ? [Metric, Depth] : [Normal(model), Depth, Vae, Conditioning];
}
