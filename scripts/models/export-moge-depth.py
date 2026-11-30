"""Export the pinned MIT MoGe-2 ViT-S Normal checkpoint and measure local FP32 parity."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import sys
from unittest.mock import patch
from time import perf_counter

os.environ["XFORMERS_DISABLED"] = "1"

import numpy as np
import onnx
import onnxruntime as ort
from PIL import Image, ImageOps
import torch
from torch.nn import functional as F

CHECKPOINT_SHA = "79a16621928c2bf0ed04659218c55c01075e950507f40bb3332fb4c873d3e1dc"
TOKENS = 1200
OUTPUT_NAMES = ("points", "normal", "mask", "metric_scale")


def digest(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()



def portable_antialias(image, size):
    """Separable triangle resampling with PyTorch's half-pixel centers and edge normalization."""
    def weights(source, target):
        scale = source / target
        source_x = torch.arange(source, dtype=image.dtype, device=image.device) + 0.5
        centers = (torch.arange(target, dtype=image.dtype, device=image.device) + 0.5) * scale
        support = torch.clamp(scale, min=1)
        kernel = torch.clamp(1 - abs(centers[:, None] - source_x[None, :]) / support, min=0)
        return kernel / kernel.sum(1, keepdim=True)

    height, width = image.shape[-2:]
    rows = weights(height, size[0])
    columns = weights(width, size[1])
    return rows @ image @ columns.transpose(0, 1)


def portable_position_encoding(backbone, x, h, w):
    """Reproduce DINOv2's legacy scale offset using dynamic cubic sampling."""
    side = int((backbone.pos_embed.shape[1] - 1) ** 0.5)
    rows, columns = h // backbone.patch_size, w // backbone.patch_size
    offset = backbone.interpolate_offset
    # grid_sample with align_corners=False interprets -1 and +1 as pixel edges.
    ys = 2 * (torch.arange(rows, dtype=x.dtype, device=x.device) + 0.5) / (rows + offset) - 1
    xs = 2 * (torch.arange(columns, dtype=x.dtype, device=x.device) + 0.5) / (columns + offset) - 1
    gy, gx = torch.meshgrid(ys, xs, indexing="ij")
    grid = torch.stack((gx, gy), dim=-1)[None]
    embedding = backbone.pos_embed.float()
    patches = embedding[:, 1:, :].reshape(1, side, side, -1).permute(0, 3, 1, 2)
    resampled = F.grid_sample(patches, grid, mode="bicubic", padding_mode="border", align_corners=False)
    # The native method returns the original grid for its exact square pretraining resolution.
    native_size = (rows == side) & (columns == side)
    resampled = torch.where(native_size, resampled * 0 + F.grid_sample(
        patches, torch.stack((2 * (gx + 1) * 0.5 * (columns + offset) / columns - 1,
                              2 * (gy + 1) * 0.5 * (rows + offset) / rows - 1), dim=-1)[None],
        mode="bicubic", padding_mode="border", align_corners=False), resampled)
    return torch.cat((embedding[:, :1, :], resampled.permute(0, 2, 3, 1).flatten(1, 2)), dim=1).to(x.dtype)


def load_input(path):
    if path is None:
        y, x = np.indices((273, 401), dtype=np.float32)
        rgb = np.stack(((x / 400) ** 0.7, y / 272, ((x // 36 + y // 27) % 2) * 0.6 + 0.2), axis=0)
        return rgb[None].astype(np.float32)
    with Image.open(path) as image:
        image = ImageOps.exif_transpose(image).convert("RGB")
        image.thumbnail((640, 640), Image.Resampling.LANCZOS)
        return np.array(image, dtype=np.float32).transpose(2, 0, 1)[None].copy() / 255


def compare(model, session, source):
    from moge.utils.geometry_torch import recover_focal_shift

    scores = {}
    for path in [None, *source]:
        image = load_input(path)
        input_tensor = torch.from_numpy(image)
        start = perf_counter()
        prediction = dict(zip(OUTPUT_NAMES, session.run(None, {"image": image, "num_tokens": np.array(TOKENS, dtype=np.int64)})))
        elapsed = perf_counter() - start
        with torch.inference_mode():
            model.onnx_compatible_mode = False
            reference_forward = model(input_tensor, TOKENS)
            reference = model.infer(input_tensor, num_tokens=TOKENS, use_fp16=False)
            points = torch.from_numpy(prediction["points"])
            valid = torch.from_numpy(prediction["mask"]) > 0.5
            focal, shift = recover_focal_shift(points, valid)
            z = points[..., 2] + shift[:, None, None]
            valid = valid & (z > 0) & torch.isfinite(z)
            depth = z * torch.from_numpy(prediction["metric_scale"])[:, None, None]
            overlap = (valid & reference["mask"]).numpy()
            reference_depth = reference["depth"].numpy()
        if not np.any(overlap):
            if path is None:
                scores["synthetic"] = {"shape": list(image.shape), "onnxSeconds": elapsed, "validOverlap": 0}
                continue
            raise RuntimeError(f"No usable overlap for {path}")
        disagreement = float(np.mean(valid.numpy() != reference["mask"].numpy()))
        depth_rel = np.abs(depth.numpy()[overlap] / reference_depth[overlap] - 1)
        normal_cos = np.sum(prediction["normal"][overlap] * reference_forward["normal"].numpy()[overlap], axis=-1)
        angles = np.degrees(np.arccos(np.clip(normal_cos, -1, 1)))
        row = {
            "shape": list(image.shape), "onnxSeconds": elapsed, "validOverlap": int(np.sum(overlap)),
            "maskDisagreement": disagreement, "medianRelativeDepth": float(np.median(depth_rel)),
            "p95RelativeDepth": float(np.quantile(depth_rel, 0.95)), "p95NormalDegrees": float(np.quantile(angles, 0.95)),
            "rawMeanAbs": {name: float(np.mean(abs(prediction[name] - reference_forward[name].numpy()))) for name in OUTPUT_NAMES},
            "focal": float(focal[0]),
        }
        scores[path.name if path else "synthetic"] = row
        if path and (disagreement > 0.01 or row["p95RelativeDepth"] > 0.02 or row["p95NormalDegrees"] > 2):
            raise RuntimeError(f"FP32 parity threshold exceeded for {path}: {row}")
    return scores


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--moge", type=Path, required=True, help="Checkout of MoGe 74fbce054ebed49800de42d0ad0e83495065719a")
    parser.add_argument("--utils3d", type=Path, required=True, help="Checkout of utils3d 62f09d58509485564e24d5d9f6aac9ee9ebc0c37")
    parser.add_argument("--checkpoint", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--photo", action="append", type=Path, required=True)
    parser.add_argument("--verify-only", action="store_true")
    args = parser.parse_args()
    if digest(args.checkpoint) != CHECKPOINT_SHA:
        raise ValueError("The supplied checkpoint is not the pinned MIT release.")
    sys.path[:0] = [str(args.moge.resolve()), str(args.utils3d.resolve())]
    from moge.model.v2 import MoGeModel

    torch.set_num_threads(4)
    torch.set_num_interop_threads(1)
    model = MoGeModel.from_pretrained(args.checkpoint).eval()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    if not args.verify_only:
        backbone = model.encoder.backbone
        if backbone.interpolate_antialias:
            raise ValueError("Unexpected positional antialiasing configuration in the pinned backbone.")
        original_interpolate = F.interpolate

        def interpolate(image, size=None, *pos, **kwargs):
            if kwargs.get("antialias") and kwargs.get("mode") == "bilinear" and size is not None:
                return portable_antialias(image, size)
            return original_interpolate(image, size, *pos, **kwargs)
        generator = torch.Generator().manual_seed(42)
        image = torch.rand(1, 3, 392, 560, generator=generator)
        with torch.inference_mode(), patch.object(F, "interpolate", interpolate), patch.object(
            backbone, "interpolate_pos_encoding", lambda x, h, w: portable_position_encoding(backbone, x, h, w)
        ):
            torch.onnx.export(
                model, (image, torch.tensor(TOKENS)), str(args.output), dynamo=False,
                input_names=["image", "num_tokens"], output_names=list(OUTPUT_NAMES),
                dynamic_axes={"image": {2: "height", 3: "width"}, "points": {1: "height", 2: "width"},
                              "normal": {1: "height", 2: "width"}, "mask": {1: "height", 2: "width"}},
                opset_version=17, external_data=False,
            )
    onnx.checker.check_model(str(args.output))
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    session = ort.InferenceSession(str(args.output), options, providers=["CPUExecutionProvider"])
    report = {"checkpointSha256": CHECKPOINT_SHA, "onnxSha256": digest(args.output),
              "onnxBytes": args.output.stat().st_size, "opset": 17, "tokens": TOKENS,
              "torch": torch.__version__, "onnx": onnx.__version__, "onnxruntime": ort.__version__,
              "images": compare(model, session, args.photo)}
    args.output.with_suffix(".parity.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf8")
    print(json.dumps(report, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
