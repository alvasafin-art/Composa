#!/usr/bin/env bash
# Fetches the subject detection models that are not kept in git, checks each against the SHA-256 and
# size recorded here and in src/Composa.Core/Vision/SubjectModels.cs, and puts them where the build
# copies them from (src/Composa.Core/Models/). A file that already matches is left alone, so this is
# cheap to run before every build; a download that does not match is deleted and the script fails.
#
#   usage: scripts/models/fetch.sh [--all]
#
# Nothing here runs at application run time: Composa never downloads a model. The packaging scripts
# and the workflows fetch SAM Quality and ViTMatte. --all also verifies legacy development fixtures;
# those weights never ship in release packages. BiRefNet runs on the connected ComfyUI server.
#
# The subject pins are the community ONNX conversions Lolly uses, hashed on 2026-10-01 against Lolly's pins:
#   u2netp.onnx  is in git (4.6 MB), from rembg's release page; upstream xuebinqin/U-2-Net, Apache-2.0.
#   modnet.onnx  26 MB, from Xenova/modnet on Hugging Face; upstream ZHKKKe/MODNet, Apache-2.0.
# ViTMatte is pinned separately in Vision/RefinementModels.cs. Real-ESRGAN is not bundled.
# MobileSAM and EfficientSAM Ti are committed development fixtures. EfficientSAM S and ViTMatte
# are fetched with fixed hashes. Provenance and licenses travel with the application.
# A new model goes here, into its Vision catalog and packaging/THIRD-PARTY-NOTICES.txt in one change,
# and only with weights under a permissive licence (Apache-2.0, MIT or BSD): BRIA's RMBG models are
# non-commercial and never ship.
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

fetch vitmatte_small.onnx \
  "https://huggingface.co/Xenova/vitmatte-small-composition-1k/resolve/6bc1297f6140f055a227b6d2cfe8c093281f35d2/onnx/model.onnx" \
  bf28d2e0be2c073286e88d60ad649d7123da2749a2d99133fd1098d5887e0225 103885865

# These are committed; this only confirms the checkout still carries the right files.
check() {
  if [ "$(sha256sum "$DIR/$1" | cut -d' ' -f1)" != "$2" ]; then
    echo "fetch.sh: src/Composa.Core/Models/$1 is not the file the catalog names." >&2
    exit 1
  fi
  echo "fetch.sh: $1 is present and verified"
}
if [ "${1:-}" = "--all" ]; then
check u2netp.onnx 309c8469258dda742793dce0ebea8e6dd393174f89934733ecc8b14c76f4ddd8
check mobile_sam_encoder.onnx 20deef402855b31222b528f52b04807e41ebe47216ac0e39a0729f43491a0209
check mobile_sam_decoder.onnx 22cf85e35d14182f4b4712364264c06b22edbef63f065189586f080ef4e2f325
check efficient_sam_vitt_encoder.onnx 7a73ee65aa2c37237c89b4b18e73082f757ffb173899609c5d97a2bbd4ebb02d
check efficient_sam_vitt_decoder.onnx e1afe46232c3bfa3470a6a81c7d3181836a94ea89528aff4e0f2d2c611989efd
fi

# Depth Preview only. Accept the separately produced local MIT checkpoint export.
if [ -n "${COMPOSA_MOGE_EXPORT:-}" ]; then
  moge_hash=7e52bc32741b33b8136342f776d7a71936f80464cb4b24c620411410fb35a086
  if [ "$(sha256sum "$COMPOSA_MOGE_EXPORT" | cut -d ' ' -f 1)" != "$moge_hash" ]; then
    echo "fetch.sh: the local MoGe-2 export does not match the preview catalog" >&2
    exit 1
  fi
  target=src/Composa.Core/Models/moge2_vits_normal.onnx
  if [ ! -f "$target" ] || [ "$(sha256sum "$target" | cut -d ' ' -f 1)" != "$moge_hash" ]; then
    cp -- "$COMPOSA_MOGE_EXPORT" "$target"
  fi
fi
