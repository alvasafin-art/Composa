# Selection brush regression and latency checks

Run from the checkout root with .NET 10 and locally restored packages. Save outputs outside the checkout. Use identical harness source on the base and candidate commits, Release, with no other test/build workloads running during sampling.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
# For model-dependent regressions, point to an existing complete model directory.
# Model contents must match the SHA256 values in the Vision model catalogs.
$env:COMPOSA_MODELS_DIR = (Resolve-Path ../Composa/src/Composa.Core/Models).Path
& ../.dotnet/dotnet.exe restore scripts/performance/SelectionLatency -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build scripts/performance/SelectionLatency -m:1 -c Release --no-restore
& ../.dotnet/dotnet.exe run --project scripts/performance/SelectionLatency -c Release --no-build -- ../perf-results/before-1.json
# Repeat in a fresh process, then run the same commands on the candidate as after-1/after-2.
./scripts/performance/SelectionLatency/Compare.ps1 ../perf-results/before-1.json ../perf-results/after-1.json
& ../.dotnet/dotnet.exe restore tests/Composa.Core.Tests -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe test tests/Composa.Core.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~SelectionBrushDamageTests|FullyQualifiedName~RegressionTests|FullyQualifiedName~FloatingSelectionTests'
```

The harness calls the actual EditorSession path: four selection modes, two feather radii, three canvas sizes, RGB8/RGB16 pixel moves. Each series has five warmups and 31 measured updates. JSON preserves every sample, nearest-rank p50/p95, and SHA256 of complete mask/pixel spans. Comparison throws on any changed scenario state, including committed/Undo/Redo/cancel masks. The xUnit reference uses the original full-mask DrawBitmap combination and checks every segment byte-for-byte, repeated crossings of all edges, soft selection coverage, absent selections, subsequent strokes, cancel and history. Move regressions cover both depths, duplication, clipping completely outside and returning, frames and cancel.

These are synchronous core raster timings, not input-to-display latency. Move timings include full-canvas destination-mask allocation and can vary with GC and memory pressure; the benchmark retains normal session/history ownership rather than disposing document bitmaps. Do not extrapolate isolated segment ratios to a full UI interaction or feathering at other sizes. DocumentRenderer already uses Pixels.Level/DrawImage; selection translation with known bounds already uses CopyRows. This change deliberately does not redesign selection storage or outlines.
