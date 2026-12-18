#!/usr/bin/env bash
# Fetches pinned local vision models into src/Composa.Core/Models for development and CI.
# Set COMPOSA_MODELS_DIR to that path when testing model-dependent functions.
#   usage: scripts/models/fetch.sh [--all|--selection]
# --all checks legacy fixtures. --selection fetches the active selection weights for CI.

# The subject pins are the community ONNX conversions Lolly uses, hashed on 2026-10-01 against Lolly's pins:
#   u2netp.onnx  is in git (4.6 MB), from rembg's release page; upstream xuebinqin/U-2-Net, Apache-2.0.
#   modnet.onnx  26 MB, from Xenova/modnet on Hugging Face; upstream ZHKKKe/MODNet, Apache-2.0.
# EfficientSAM is fetched only for development comparison tests.
# Optional MagicTouch and BiRefNet weights are installed under Settings > Models.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DIR="$ROOT/src/Composa.Core/Models"

fetch() {
  local file="$1" url="$2" sha="$3" bytes="$4" path="$DIR/$1"
  if [ -f "$path" ] && [ "$(sha256sum "$path" | cut -d' ' -f1)" = "$sha" ]; then
    echo "fetch.sh: $file is present and verified"
    return 0
  fi
  echo "fetch.sh: fetching $file ($((bytes / 1024 / 1024)) MB) from $url"
  mkdir -p "$DIR"
  curl -fsSL --retry 3 -o "$path.part" "$url"
  local actual
  actual="$(sha256sum "$path.part" | cut -d' ' -f1)"
  if [ "$actual" != "$sha" ] || [ "$(stat -c %s "$path.part" 2>/dev/null || stat -f %z "$path.part")" != "$bytes" ]; then
    rm -f "$path.part"
    echo "fetch.sh: $file did not match its pin (SHA-256 $actual, expected $sha); nothing was kept." >&2
    exit 1
  fi
  mv "$path.part" "$path"
  echo "fetch.sh: $file verified"
}

if [ "${1:-}" = "--selection" ]; then
  fetch magictouch-v2.task \
    "https://storage.googleapis.com/mediapipe-models/interactive_segmenter_v2/magic_touch/int8/1/interactive_segmentation.task" \
    38431bc66b883404e8397f74c3579404315b9b52b04a46c6346fe906a7309b03 30525312
  fetch birefnet-v1-lite-matting.onnx \
    "https://huggingface.co/FixedSeed/lattice-vision/resolve/05b78163725b64f55203468f26117cffd2d0de0b/birefnet-lite-matting-1024-fp16.onnx" \
    7e17ba063a09305b3d7864a3207307c73dfa8d3778ac625a0145f117372608f3 98957678
  fetch birefnet-v2-lite-dis5k-fp16.onnx \
    "https://huggingface.co/ZhengPeng7/BiRefNet-V2_lite-DIS5K/resolve/467ee245366e9c8d7c3bc0cfb0e2b47ce7c4a0bd/onnx/model_fp16.onnx" \
    e43369393a48ff4fd4d3ece9bc5fb42fab89a94777a2115787edae3b87891a31 72118460
fi

if [ "${1:-}" = "--all" ]; then
fetch modnet.onnx \
  "https://huggingface.co/Xenova/modnet/resolve/main/onnx/model.onnx" \
  07c308cf0fc7e6e8b2065a12ed7fc07e1de8febb7dc7839d7b7f15dd66584df9 25888640
fi

fetch efficient_sam_vits_encoder.onnx \
  "https://github.com/wkentaro/efficient-sam/releases/download/onnx-models-20231225/efficient_sam_vits_encoder.onnx" \
  4cacbb23c6903b1acf87f1d77ed806b840800c5fcd4ac8f650cbffed474b8896 89558337
fetch efficient_sam_vits_decoder.onnx \
  "https://github.com/wkentaro/efficient-sam/releases/download/onnx-models-20231225/efficient_sam_vits_decoder.onnx" \
  4727baf23dacfb51d4c16795b2ac382c403505556d0284e84c6ff3d4e8e36f22 16565728

fetch depth_anything_v2_small.onnx \
  "https://huggingface.co/onnx-community/depth-anything-v2-small/resolve/4472b7362082ad9968fee890ca0f1e5aca36b93d/onnx/model.onnx" \
  afb6a5c28f3b6bf1618c6e43f02073ef9dfdc70e937502d51603e57b0a1df10c 99060839

fetch moge2_vits_normal_official.onnx \
  "https://huggingface.co/Ruicheng/moge-2-vits-normal-onnx/resolve/e50ffda41565591092adea54c6ac83d6212e1e23/model.onnx" \
  24eacb5dc7a2c54c7bc98f7de085ffbed79ad006ea5b664c2c2cdc02ff3a52f0 140852051

# These are committed; this only confirms the checkout still carries the right files.
check() {
  if [ ! -f "$DIR/$1" ] || [ "$(sha256sum "$DIR/$1" | cut -d' ' -f1)" != "$2" ]; then
    echo "fetch.sh: src/Composa.Core/Models/$1 is not the file the catalog names." >&2
    exit 1
  fi
  echo "fetch.sh: $1 is present and verified"
}
check u2netp.onnx 309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8
if [ "${1:-}" = "--all" ]; then
check efficient_sam_vitt_encoder.onnx 7a73ee65aa2c37237c89b4b18e73082f757ffb173899609c5d97a2bbd4ebb02d
check efficient_sam_vitt_decoder.onnx e1afe46232c3bfa3470a6a81c7d3181836a94ea89528aff4e0f2d2c611989efd
check mobile_sam_encoder.onnx 20deef402855b31222b528f52b04807e41ebe47216ac0e39a0729f43491a0209
check mobile_sam_decoder.onnx 22cf85e35d14182f4b4712364264c06b22edbef63f065189586f080ef4e2f325
fi
