namespace Composa.Vision;

internal sealed record SelectionModelFile(string Key, string DisplayName, string Filename, string Hash, long Size,
    string License, string Credit, string Homepage, string Download)
    : OnnxModel(Key, DisplayName, Filename, Hash, Size, License, Credit, Homepage, Download);

public static class LocalSelectionModels
{
    public static readonly OnnxModel MagicTouch = new SelectionModelFile(
        "magictouch-v2", "MagicTouch V2 INT8", "magictouch-v2.task",
        "38431bc66b883404e8397f74c3579404315b9b52b04a46c6346fe906a7309b03", 30525312,
        "Apache-2.0", "Google LLC", "https://github.com/google-ai-edge/mediapipe/issues/6400",
        "https://storage.googleapis.com/mediapipe-models/interactive_segmenter_v2/magic_touch/int8/1/interactive_segmentation.task");

    public static readonly OnnxModel Matting = new SelectionModelFile(
        "birefnet-v1-lite-matting", "BiRefNet V1 Lite Matting", "birefnet-v1-lite-matting.safetensors",
        "ce8bcfc045e336322c0424a5863dcfb7e9ce8fed0a5fd4d1b2b20adf12d97243", 88965896,
        "MIT", "Zheng Peng and the BiRefNet authors", "https://huggingface.co/ZhengPeng7/BiRefNet_lite-matting",
        "https://huggingface.co/ZhengPeng7/BiRefNet_lite-matting/resolve/99c3341/model.safetensors");

    public static readonly OnnxModel Openings = new RefinementModel(
        "birefnet-v2-lite-dis5k", "BiRefNet V2 Lite DIS5K", "birefnet-v2-lite-dis5k.onnx",
        "76ab71c2558d9cc77f53b63724edcd2bf7a42da8eeda48abc41b3332d42e8a52", 143916968,
        "MIT + Meta DINOv3 License", "Zheng Peng and the BiRefNet V2 authors; Meta DINOv3",
        "https://huggingface.co/ZhengPeng7/BiRefNet-V2_lite-DIS5K",
        "https://huggingface.co/ZhengPeng7/BiRefNet-V2_lite-DIS5K/resolve/main/onnx/model.onnx");
}
