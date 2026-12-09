"""Composa entry point for offline MoGe-3 and Panorama Stickers."""
import argparse
import json
import os
import struct
import sys
from pathlib import Path

root = Path(__file__).resolve().parent
sys.path[:0] = [str(root), str(root / "vendor")]


def checkpoint(weights, wide_int8=False, device=None):
    from safetensors.torch import load_file
    import torch

    state = load_file(weights)
    if wide_int8:
        scale_suffix = ".__int8_scale__"
        scales = [name for name in state if name.endswith(scale_suffix)]
        if not scales:
            raise ValueError("MoGe-3 Wide INT8 weights have no channel scales")
        for name in scales:
            key = name[:-len(scale_suffix)]
            quantized = state[key]
            scale = state.pop(name)
            if (quantized.dtype != torch.int8 or quantized.ndim < 2
                    or scale.dtype != torch.float32 or scale.shape != (quantized.shape[0],)):
                raise ValueError(f"Unexpected MoGe-3 Wide INT8 tensor format: {key}")
            shape = (-1,) + (1,) * (quantized.ndim - 1)
            # Restore the experiment's FP16 tensor before the usual device cast.
            state[key] = (quantized.to(device=device, dtype=torch.float32) * scale.to(device=device).reshape(shape)).half()
    prefix = "encoder.backbone."
    if prefix + "embeddings.cls_token" not in state:
        return state
    for source, target in (
        ("embeddings.cls_token", "cls_token"),
        ("embeddings.position_embeddings", "pos_embed"),
        ("embeddings.mask_token", "mask_token"),
        ("embeddings.patch_embeddings.projection.weight", "patch_embed.proj.weight"),
        ("embeddings.patch_embeddings.projection.bias", "patch_embed.proj.bias"),
        ("layernorm.weight", "norm.weight"),
        ("layernorm.bias", "norm.bias"),
    ):
        state[prefix + target] = state.pop(prefix + source)
    for layer in range(24):
        source = f"{prefix}encoder.layer.{layer}."
        target = f"{prefix}blocks.{layer}."
        for parameter in ("weight", "bias"):
            state[target + "attn.qkv." + parameter] = torch.cat([
                state.pop(source + f"attention.attention.{part}.{parameter}")
                for part in ("query", "key", "value")
            ])
            for name in ("norm1", "norm2", "mlp.fc1", "mlp.fc2", "attention.output.dense"):
                renamed = "attn.proj" if name == "attention.output.dense" else name
                state[target + renamed + "." + parameter] = state.pop(source + name + "." + parameter)
        for number in (1, 2):
            state[target + f"ls{number}.gamma"] = state.pop(source + f"layer_scale{number}.lambda1")
    return state

def infer(source, destination, weights, device, wide_int8=False):
    import numpy as np
    import torch
    from moge.model.v3 import MoGeModel

    config = json.loads((Path(__file__).parent / "vendor/moge/vitl.json").read_text(encoding="utf-8"))
    image_data = Path(source).read_bytes()
    width, height = struct.unpack_from("<ii", image_data)
    image = np.frombuffer(image_data, dtype=np.uint8, offset=8).reshape(3, height, width)
    image = torch.from_numpy(image.copy()).float() / 255
    with torch.device("meta"):
        model = MoGeModel(**config)
    # Copy the published FP16 parameters to FP32 for portable CPU inference.
    state = checkpoint(weights, wide_int8, device if device.type in ("cuda", "xpu") else None)
    expected = model.state_dict()
    def parameter(key, value):
        dtype = expected[key].dtype
        if device.type == "privateuseone" and value.is_floating_point():
            dtype = torch.float16
        return value.to(device=device, dtype=dtype)

    model.load_state_dict({key: parameter(key, value) for key, value in state.items()}, strict=True, assign=True)
    del state, expected
    if wide_int8 and device.type in ("cuda", "xpu"):
        from quantized_gpu import accelerate_linears
        accelerate_linears(model.encoder.backbone, 8)
    options = {"num_tokens": 2500} if wide_int8 else {"resolution_level": 9}
    geometry = model.eval().infer(image, **options, refine_steps=3, use_fp16=device.type in ("cuda", "xpu"))
    depth = geometry["depth"]
    valid = geometry["mask"] & torch.isfinite(depth) & (depth > 0)
    focal = geometry["intrinsics"][0, 0].item() * width
    normals = geometry["normal"]
    if wide_int8:
        from geometry_refinement import fuse_normals
        normals = fuse_normals(geometry["points"].float().cpu(), normals.float().cpu(), valid.cpu(), focal)
    with open(destination, "wb") as stream:
        stream.write(struct.pack("<f", focal))
        for tensor in (torch.where(valid, depth, 0), torch.nan_to_num(normals), valid.float()):
            stream.write(tensor.cpu().numpy().astype("<f4", copy=False).tobytes())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--device", choices=("cpu", "cuda", "rocm", "xpu", "directml", "vulkan"), default="cpu")
    operations = parser.add_subparsers(dest="operation", required=True)
    operations.add_parser("probe")
    depth = operations.add_parser("depth")
    for argument in ("source", "destination", "weights"):
        depth.add_argument(argument)
    depth.add_argument("--wide-int8", action="store_true")
    depth.add_argument("--vulkan-runner")
    depth.add_argument("--vulkan-cache")
    camera = operations.add_parser("camera")
    for argument in ("source", "destination", "weights", "upstream", "pose"):
        camera.add_argument(argument)
    camera.add_argument("--map", required=True)
    args = parser.parse_args()

    import numpy
    import scipy.optimize
    import safetensors
    import torch
    from PIL import Image
    from moge.model.v3 import MoGeModel

    torch.set_num_threads(min(8, os.cpu_count() or 1))
    torch.set_num_interop_threads(1)
    if args.device == "vulkan":
        if args.operation != "depth" or args.wide_int8 or not args.vulkan_runner or not args.vulkan_cache:
            parser.error("A Vulkan runner and cache are required for MoGe-3 FP16 depth.")
        from vulkan_depth import infer_vulkan
        infer_vulkan(args, checkpoint)
        return
    if args.device in ("cuda", "rocm"):
        if not torch.cuda.is_available() or (torch.version.hip is not None) != (args.device == "rocm"):
            raise SystemExit(23)
    if args.device == "xpu" and not torch.xpu.is_available():
        raise SystemExit(23)
    if args.device == "directml":
        import torch_directml
        if not torch_directml.is_available():
            raise SystemExit(23)
        index = torch_directml.default_device()
        device = torch_directml.device(index)
        name = torch_directml.device_name(index).rstrip("\0")
    else:
        device = torch.device("cuda" if args.device == "rocm" else args.device)
        name = "CPU"
        if device.type == "cuda":
            name = torch.cuda.get_device_name()
        elif device.type == "xpu":
            name = torch.xpu.get_device_name()
    print("Composa depth device:", name, flush=True)
    try:
        if args.operation == "depth":
            infer(args.source, args.destination, args.weights, device, args.wide_int8)
        elif args.operation == "camera":
            from standalone_camera import capture
            capture(args.source, args.destination, json.loads(Path(args.pose).read_text(encoding="utf-8")),
                    args.map, torch.device("cpu") if device.type == "privateuseone" else device)
        else:
            from standalone_camera import capture
            from safetensors.torch import load_file
            if device.type != "cpu":
                values = torch.ones((2, 2), device=device)
                if (values @ values).sum().item() != 8:
                    raise SystemExit(23)
    except torch.OutOfMemoryError:
        raise SystemExit(22)


if __name__ == "__main__":
    main()
