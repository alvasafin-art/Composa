# Panorama Viewpoint

Composa calculates MoGe-3 depth and renders the Panorama Studio reference with its own local runtime. Open Settings → Models → Built-in models and choose Download and use for MoGe-3. The initial setup requires a download. Composa installs the required components and can reuse the verified model weights from an earlier installation.

On Windows x64, enable GPU acceleration for local scene depth in Settings → Performance and use Install GPU runtime in Built-in models. MoGe-3 uses CUDA on NVIDIA or DirectML on compatible Windows GPUs with AMD or Intel drivers. Composa uses the CPU when GPU acceleration is disabled. Settings → Performance displays the selected backend. MoGe-2 continues to use ONNX Runtime. New analyses use the model selected in Settings. Existing effects keep their saved depth maps until analyzed again.

AI restoration is a separate step. The default Qwen Image 2.1 AnyAngle workflow runs on the configured ComfyUI server. The server receives the original photo and the rendered Panorama Studio reference.

The Qwen AnyAngle default uses these model files on the ComfyUI server.

| ComfyUI model directory | Filename |
| --- | --- |
| `models/diffusion_models` | `qwen_image_2.1_int8_convrot.safetensors` |
| `models/text_encoders` | `qwen3vl_8b_int8_convrot.safetensors` |
| `models/vae` | `qwen_image_2.1_vae_bf16.safetensors` |
| `models/loras` | `QI2.1_AnyAngle.safetensors` |

The Viewpoint model menu can use a different two-image editor. Both choices receive the original photo first and the Panorama Studio frame second. The alternate editor uses its own inference settings. [Original workflow and model references](https://github.com/nomadoor/ComfyUI-Panorama-Stickers/blob/e28d873e8ad7c965a62d4177f87e36510b313162/example_workflows/qwen-image-2.1-moge3-anyangle.json)
