"""Install the optional local selection runtime into Composa's AI storage."""
import argparse
import ctypes
import os
from pathlib import Path
import subprocess
import sys
import venv


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="selection-runtime alongside Composa's models directory")
    parser.add_argument("--torch-index", default="https://download.pytorch.org/whl/cpu",
                        help="PyTorch wheel index, for example https://download.pytorch.org/whl/cu130 for CUDA")
    target = parser.parse_args()
    if sys.platform.startswith("linux"):
        for library in ("libEGL.so.1", "libGLESv2.so.2", "libGL.so.1"):
            try:
                ctypes.CDLL(library)
            except OSError as error:
                raise SystemExit(f"Install the Linux EGL and OpenGL libraries for MediaPipe ({library}).") from error
    root = target.directory.resolve()
    marker = root / ".composa-selection-ready"
    python = root / ("Scripts/python.exe" if os.name == "nt" else "bin/python")
    revision = "2\n"
    if python.is_file() and marker.is_file() and marker.read_text(encoding="utf-8") == revision:
        print(f"Local selection runtime already installed in {root}")
        return
    if not python.is_file():
        venv.EnvBuilder(with_pip=True).create(root)
    subprocess.run([str(python), "-m", "pip", "install", "--index-url", target.torch_index,
                    "torch==2.11.0", "torchvision==0.26.0"], check=True)
    subprocess.run([str(python), "-m", "pip", "install", "mediapipe==1.4.0", "Pillow>=11,<13",
                    "numpy>=1.26,<3", "safetensors>=0.5,<1", "timm>=1.0,<2", "transformers>=4.56,<6",
                    "kornia>=0.8.2,<0.9", "einops>=0.8.2,<0.9"], check=True)
    subprocess.run([str(python), "-c",
                    "from birefnet_v1.birefnet import BiRefNet; "
                    "from mediapipe.tasks.python.vision.interactive_segmenter import BrushMode; assert BrushMode.LASSO"],
                   cwd=Path(__file__).resolve().parent, check=True)
    marker.write_text(revision, encoding="utf-8")
    print(f"Local selection runtime installed in {root}")


if __name__ == "__main__":
    main()
