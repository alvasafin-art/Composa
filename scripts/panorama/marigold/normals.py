import argparse
from importlib import import_module
import os
from pathlib import Path
import sys


CONFIG = Path(__file__).resolve().parent


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("dependencies")
    parser.add_argument("--device", choices=("cpu", "cuda", "rocm", "xpu"), default="cpu")
    parser.add_argument("--bits", choices=(4, 8), type=int)
    parser.add_argument("--weights")
    parser.add_argument("--vae")
    parser.add_argument("--conditioning")
    parser.add_argument("--input")
    parser.add_argument("--output")
    parser.add_argument("--probe", action="store_true")
    args = parser.parse_args()
    if args.dependencies:
        sys.path.insert(0, args.dependencies)
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"

    import numpy as np
    from PIL import Image
    import torch
    from accelerate import init_empty_weights
    from diffusers import AutoencoderKL, DDIMScheduler, MarigoldNormalsPipeline, UNet2DConditionModel
    from diffusers.pipelines.marigold.marigold_image_processing import MarigoldImageProcessor
    from optimum.quanto import requantize
    from optimum.quanto.tensor.packed import PackedTensor
    from optimum.quanto.tensor.weights import qbits
    from safetensors.torch import load_file

    torch.set_num_threads(4)
    device = torch.device("cuda" if args.device == "rocm" else args.device)
    if args.probe:
        if args.device in ("cuda", "rocm") and (torch.version.hip is not None) != (args.device == "rocm"):
            raise SystemExit(23)
        values = torch.ones((2, 2), device=device)
        if (values @ values).sum().item() != 8:
            raise SystemExit(23)
        return
    dtype = torch.float16

    # Use the portable torch unpack operator instead of requiring a native build toolchain.
    def unpack_weight(self):
        packed = self._data
        mask = (1 << self.bits) - 1
        return torch.cat([(packed >> shift) & mask for shift in range(0, 8, self.bits)])[: self.shape[0]]

    PackedTensor.unpack = unpack_weight
    qbits.is_extension_available = lambda _name: False

    if device.type == "cpu":
        resize = MarigoldImageProcessor.resize_antialias

        def cpu_resize(image, size, mode, is_aa):
            # The CPU antialias kernel only supports FP32. The models still use FP16.
            return resize(image.float(), size, mode, is_aa).to(image.dtype)

        MarigoldImageProcessor.resize_antialias = staticmethod(cpu_resize)

        conv_forward = torch.nn.Conv2d._conv_forward

        def cpu_conv(layer, image, weight, bias):
            if image.dtype != torch.float16:
                return conv_forward(layer, image, weight, bias)
            # Widen the exact FP16 operands for the optimized CPU convolution,
            # then return FP16 activations to the quantized model and scheduler.
            dense = weight.dequantize() if hasattr(weight, "qtype") else weight
            return conv_forward(layer, image.float(), dense.float(),
                                None if bias is None else bias.float()).to(image.dtype)

        torch.nn.Conv2d._conv_forward = cpu_conv

        from optimum.quanto.tensor.function import QuantizedLinearFunction
        from optimum.quanto.tensor.qbits import QBitsTensor

        quanto_linear = QuantizedLinearFunction.forward

        def cpu_qbits_linear(ctx, activations, weights, bias=None):
            if activations.dtype != torch.float16 or not isinstance(weights, QBitsTensor):
                return quanto_linear(ctx, activations, weights, bias)
            # Keep Quanto's dequantization and separate FP16 bias add. Use the
            # optimized FP32 CPU kernel for the dot products between them.
            ctx.save_for_backward(activations, weights)
            dense = weights.dequantize().float()
            result = torch.matmul(activations.float(), dense.t()).to(activations.dtype)
            return result if bias is None else result + bias

        QuantizedLinearFunction.forward = staticmethod(cpu_qbits_linear)

        quanto_mm = import_module("optimum.quanto.library.qbytes_mm")
        qbytes_mm = quanto_mm.qbytes_mm

        def cpu_qbytes_mm(activations, weights, scales):
            if activations.dtype != torch.float16 or weights.dtype != torch.int8 or scales.dtype != torch.float16:
                return qbytes_mm(activations, weights, scales)
            # Multiply the scales in FP16 as Quanto does. Its caller still adds
            # the bias in FP16 after this operation.
            dense = (scales * weights).float()
            return torch.matmul(activations.float(), dense.t()).to(scales.dtype)

        quanto_mm.qbytes_mm = cpu_qbytes_mm

    with torch.inference_mode():
        with init_empty_weights():
            unet = UNet2DConditionModel.from_config(UNet2DConditionModel.load_config(CONFIG / "unet.json")).to(dtype)
        mode = f"qint{args.bits}"
        mapping = {name: {"weights": mode, "activations": "none"} for name, layer in unet.named_modules()
                   if isinstance(layer, (torch.nn.Conv2d, torch.nn.Linear))}
        weights = load_file(args.weights)
        requantize(unet, weights, mapping, device=device)
        del weights
        for name in mapping:
            layer = unet.get_submodule(name)
            if not layer.frozen or layer.weight.qtype.name != mode or layer.weight.device.type != device.type:
                raise ValueError(f"Incorrect quantized weight at {name}")
        if device.type in ("cuda", "xpu"):
            sys.path.insert(0, str(CONFIG.parent))
            from quantized_gpu import accelerate_linears
            accelerate_linears(unet, args.bits, quantized_only=True)
        with init_empty_weights():
            vae = AutoencoderKL.from_config(AutoencoderKL.load_config(CONFIG / "vae.json"))
        vae.load_state_dict(load_file(args.vae), assign=True)
        vae = vae.eval().to(device=device, dtype=dtype)
        scheduler = DDIMScheduler.from_config(DDIMScheduler.load_config(CONFIG / "scheduler.json"))
        pipe = MarigoldNormalsPipeline(
            unet=unet.eval(), vae=vae, scheduler=scheduler, text_encoder=None, tokenizer=None,
            prediction_type="normals", use_full_z_range=True, default_denoising_steps=4, default_processing_resolution=768,
        )
        pipe.empty_text_embedding = load_file(args.conditioning)["empty_text_embedding"].to(device)
        pipe.set_progress_bar_config(disable=True)
        with Image.open(args.input) as source:
            output = pipe(image=source.convert("RGB"), generator=torch.Generator(device=device).manual_seed(127),
                          ensemble_size=1, output_type="np").prediction[0]
        if output.ndim != 3 or output.shape[-1] != 3 or not np.isfinite(output).all():
            raise ValueError("Marigold returned invalid normals")
        result = np.asarray(output, dtype="<f4")
        result[..., 1:] *= -1
        result.tofile(args.output)


if __name__ == "__main__":
    main()
