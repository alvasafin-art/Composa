"""Install the optional local selection runtime into Composa's AI storage."""
import argparse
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
    root = target.directory.resolve()
    marker = root / ".composa-selection-ready"
    python = root / ("Scripts/python.exe" if os.name == "nt" else "bin/python")
    if marker.is_file() and python.is_file():
        print(f"Local selection runtime already installed in {root}")
        return
    venv.EnvBuilder(with_pip=True).create(root)
    subprocess.run([str(python), "-m", "pip", "install", "--index-url", target.torch_index,
                    "torch==2.11.0", "torchvision==0.26.0"], check=True)
    subprocess.run([str(python), "-m", "pip", "install", "mediapipe==1.4.0", "Pillow>=11,<13",
                    "numpy>=1.26,<3", "safetensors>=0.5,<1", "timm>=1.0,<2", "transformers>=4.56,<6"], check=True)
    subprocess.run([str(python), "-c",
                    "import numpy, PIL, torch, timm, transformers, safetensors; "
                    "from mediapipe.tasks.python.vision.interactive_segmenter import BrushMode; assert BrushMode.LASSO"], check=True)
    marker.touch()
    print(f"Local selection runtime installed in {root}")


if __name__ == "__main__":
    main()
