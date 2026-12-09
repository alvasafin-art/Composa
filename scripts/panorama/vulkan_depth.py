"""Send the verified MoGe-3 FP16 checkpoint to the optional native runner."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile

import torch


def prepare_weights(source, cache, load_checkpoint):
    with Path(source).open("rb") as stream:
        fingerprint = hashlib.file_digest(stream, "sha256").hexdigest()
    target = cache / f"{fingerprint}-moge-vulkan-v1.pt"
    if target.is_file():
        return target

    cache.mkdir(parents=True, exist_ok=True)
    config = json.loads((Path(__file__).parent / "vendor/moge/vitl.json").read_text(encoding="utf-8"))
    weights = {key: value.contiguous().clone() for key, value in load_checkpoint(source).items()}
    fd, filename = tempfile.mkstemp(suffix=".part", dir=cache)
    part = Path(filename)
    try:
        with os.fdopen(fd, "wb") as stream:
            torch.save({"model_config": config, "model": weights}, stream)
        os.replace(part, target)
    finally:
        part.unlink(missing_ok=True)
    return target


def infer_vulkan(args, load_checkpoint):
    weights = prepare_weights(args.weights, Path(args.vulkan_cache), load_checkpoint)
    # The native checkpoint reader accepts a narrow path. Its ASCII cache key
    # is relative to the Unicode working directory selected by Python.
    subprocess.run([str(Path(args.vulkan_runner).resolve()), weights.name,
                    str(Path(args.source).resolve()), str(Path(args.destination).resolve())],
                   cwd=weights.parent, check=True)
