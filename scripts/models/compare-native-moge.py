"""Compare C# runtime maps to pinned PyTorch infer on the exact C# RGB tensors."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import sys

os.environ["XFORMERS_DISABLED"] = "1"

import numpy as np
from PIL import Image, ImageOps
import torch


def measure(model, folder):
    output = {}
    for path in sorted(folder.glob("*.jpg")):
        native = folder / "native" / path.stem
        rgb_bytes = native.with_suffix(".rgb").read_bytes()
        width, height = struct.unpack_from("<ii", rgb_bytes)
        csharp = np.frombuffer(rgb_bytes, dtype=np.uint8, offset=8).reshape(3, height, width)
        raw = native.with_suffix(".map").read_bytes()
        sw, sh, cw, ch, focal = struct.unpack_from("<iiiif", raw)
        if (width, height) != (cw, ch):
            raise ValueError("Native RGB and depth grid differ.")
        with Image.open(path) as source:
            exif_orientation = source.getexif().get(274, 1)
            oriented = ImageOps.exif_transpose(source).convert("RGB")
            if oriented.size != (sw, sh):
                raise ValueError(f"Different EXIF geometry for {path.name}: C# {(sw,sh)}, Python {oriented.size}")
            other = np.asarray(oriented.resize((width, height), Image.Resampling.LANCZOS)).transpose(2, 0, 1)
        image = torch.from_numpy(csharp.copy()).float() / 255
        reference = model.infer(image, num_tokens=1200, use_fp16=False)
        depth = np.frombuffer(raw, dtype="<f4", count=width * height, offset=20).reshape(height, width)
        pydepth = reference["depth"].numpy()
        present = np.isfinite(depth) & (depth > 0)
        expected = reference["mask"].numpy()
        usable = present & expected
        relative = abs(depth[usable] / pydepth[usable] - 1)
        pyfocal = float(reference["intrinsics"][0, 0]) * width
        rgb_p95 = float(np.quantile(abs(csharp.astype(np.int16) - other.astype(np.int16)), .95))
        row = {
            "analysisWidth": width, "analysisHeight": height, "orientedSourceWidth": sw, "orientedSourceHeight": sh,
            "exifOrientation": exif_orientation, "sameTensorSha256": hashlib.sha256(rgb_bytes).hexdigest(),
            "nativeVsPillowResizeP95Rgb8": rgb_p95, "focalCsharpPx": focal, "focalPythonPx": pyfocal,
            "focalDifferencePx": abs(focal - pyfocal), "maskDifferentPixels": int(np.count_nonzero(present != expected)),
            "maskDisagreementFraction": float(np.mean(present != expected)), "comparedDepthPixels": int(np.count_nonzero(usable)),
            "depthMedianRelative": float(np.median(relative)), "depthP95Relative": float(np.quantile(relative, .95)),
            "depthP95AbsoluteMetres": float(np.quantile(abs(depth[usable] - pydepth[usable]), .95)),
        }
        output[path.name] = row
        print(path.name, json.dumps(row), flush=True)
    (folder / "native-parity.json").write_text(json.dumps(output, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    if any(r["focalDifferencePx"] > .5 or r["maskDisagreementFraction"] > .0005 or r["depthP95Relative"] > .002 for r in output.values()):
        raise RuntimeError("Native calibration exceeded the acceptance limits: 0.5 px focal, 0.05% mask, 0.2% depth p95.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--moge", type=Path, required=True)
    parser.add_argument("--utils3d", type=Path, required=True)
    parser.add_argument("--checkpoint", type=Path, required=True)
    parser.add_argument("--cases", type=Path, required=True)
    args = parser.parse_args()
    sys.path[:0] = [str(args.moge.resolve()), str(args.utils3d.resolve())]
    from moge.model.v2 import MoGeModel
    torch.set_num_threads(4)
    torch.set_num_interop_threads(1)
    with args.checkpoint.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != "79a16621928c2bf0ed04659218c55c01075e950507f40bb3332fb4c873d3e1dc":
            raise ValueError("Wrong reference checkpoint.")
    measure(MoGeModel.from_pretrained(args.checkpoint).eval(), args.cases)


if __name__ == "__main__":
    main()
