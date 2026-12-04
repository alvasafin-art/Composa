# Panorama Viewpoint

AI Viewpoint uses a local ComfyUI Python environment for the Panorama Studio frame and the configured ComfyUI server for Qwen Image 2.1 AnyAngle. Composa includes the original headless Panorama Studio renderer, so the server does not need the Panorama Stickers custom node.

Open Settings → Models → Built-in models and use Download and use for the desired depth model. Composa also recognizes the pinned MoGe-3 weights in the local ComfyUI geometry estimation model directory. New analyses use the selected model. Existing effects keep their saved maps until analyzed again. MoGe-2 runs with ONNX Runtime. MoGe-3 uses the Python executable from a recent ComfyUI installation. Composa can detect a local Comfy Desktop installation. For a portable or manual installation, enter the ComfyUI folder containing `main.py` and the Python executable used to launch it under ComfyUI runtime.

The Qwen AnyAngle default uses these model files on the ComfyUI server.

| ComfyUI model directory | Filename |
| --- | --- |
| `models/diffusion_models` | `qwen_image_2.1_int8_convrot.safetensors` |
| `models/text_encoders` | `qwen3vl_8b_int8_convrot.safetensors` |
| `models/vae` | `qwen_image_2.1_vae_bf16.safetensors` |
| `models/loras` | `QI2.1_AnyAngle.safetensors` |

The Viewpoint model menu can use a different two-image editor. Both choices receive the original photo first and the Panorama Studio frame second. The alternate editor uses its own inference settings. [Original workflow and model references](https://github.com/nomadoor/ComfyUI-Panorama-Stickers/blob/e28d873e8ad7c965a62d4177f87e36510b313162/example_workflows/qwen-image-2.1-moge3-anyangle.json)
