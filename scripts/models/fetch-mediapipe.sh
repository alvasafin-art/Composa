#!/usr/bin/env bash
# Extracts the native MediaPipe Tasks library from the official desktop wheels.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
RID="${1:?usage: fetch-mediapipe.sh <rid>}"
case "$RID" in
  win-x64) platform=win_amd64; hash=584822d48995141ba4ee0611b710258dfbe06ec8e413ccbe0de52a903d20daef; path=e2/d7/39833dd73c62f82802000b98c579a7e0beabb0b0a67b26c2536ccb0f1582 ;;
  win-arm64) platform=win_arm64; hash=63aad82bec623f9a94f5a685432b2d9af4948eb6c14d282774f447e1babb2162; path=f7/74/e6cca479c5d10a8116f058f5a6664276e693b1065bf6dc7837897e165453 ;;
  linux-x64) platform=manylinux_2_28_x86_64; hash=cb7847db594a20f00b057105000508492d00af1036824528c9a206e29a8f6b76; path=14/e0/bbdf6948cc8013ba8fd694c3ea91759b2d077d1fb91fe71eef91e19cb6cf ;;
  linux-arm64) platform=manylinux_2_28_aarch64; hash=ade464874424f2ac2b6562f20fa66e28b9107792bfa123073fe29e6bd698a835; path=c8/e1/f2382e6b0fc13d9224d2c6b93a8d95b127e81fe7bb9e3ffc2534d8f7a573 ;;
  *) echo "Unsupported MediaPipe architecture: $RID" >&2; exit 1 ;;
esac
library=libmediapipe.so
[[ "$RID" != win-* ]] || library=libmediapipe.dll
DEST="$ROOT/artifacts/native-selection/mediapipe/$RID"
mkdir -p "$DEST"
cd "$DEST"
if [[ -f "$hash.sha256" ]] && sha256sum --status -c "$hash.sha256"; then
  exit 0
fi
if command -v unzip >/dev/null; then
  extract() { unzip -p "$1" "$2"; }
elif command -v 7z >/dev/null; then
  extract() { 7z x -tzip -so "$1" "$2"; }
else
  echo 'MediaPipe extraction requires unzip or 7-Zip.' >&2
  exit 1
fi
tmp="$(mktemp -d)"
trap 'rm -f "$tmp/wheel" "$tmp"/libmediapipe.* "$tmp/MediaPipe-LICENSE.txt" "$tmp/sums"; rmdir "$tmp"' EXIT
curl -fsSL --retry 3 "https://files.pythonhosted.org/packages/$path/mediapipe-1.4.0-py3-none-$platform.whl" -o "$tmp/wheel"
echo "$hash *$tmp/wheel" | sha256sum --status -c -
extract "$tmp/wheel" "mediapipe/tasks/c/$library" > "$tmp/$library"
test -s "$tmp/$library"
extract "$tmp/wheel" "mediapipe-1.4.0.dist-info/licenses/LICENSE" > "$tmp/MediaPipe-LICENSE.txt"
(
  cd "$tmp"
  sha256sum "$library" MediaPipe-LICENSE.txt > sums
)
for file in "$library" MediaPipe-LICENSE.txt; do
  mv -f "$tmp/$file" "$file"
done
mv -f "$tmp/sums" "$hash.sha256"