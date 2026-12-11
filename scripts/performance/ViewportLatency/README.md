# Viewport pyramid preparation

Run from the checkout root using .NET 10. Save all output outside git. Copy the same harness to both revisions for A/B; do not run builds or other tests during timing. Rebuild when switching source revisions so timestamps cannot reuse an older Core binary.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore scripts/performance/ViewportLatency -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build scripts/performance/ViewportLatency -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true
& ../.dotnet/dotnet.exe run --project scripts/performance/ViewportLatency -c Release --no-build -- ../perf-results/viewport-before-1.json
# Repeat in a fresh process, then repeat on the candidate as viewport-after-1/after-2.
./scripts/performance/ViewportLatency/Compare.ps1 ../perf-results/viewport-before-1.json ../perf-results/viewport-after-1.json
& ../.dotnet/dotnet.exe test tests/Composa.Core.Tests -m:1 -c Release --no-restore -p:CanvasPerformance=true --filter 'FullyQualifiedName~Viewport|FullyQualifiedName~RenderingTests|FullyQualifiedName~CompositorTests|FullyQualifiedName~LayerEffectsTests|FullyQualifiedName~RegressionTests|FullyQualifiedName~SelectionBrushDamageTests'
```

The audit viewport scenario has six 2400x1800 layers beyond the frame and one foreground layer. Each of 36 passes creates fresh sources and renders hidden/cold/warm states; five passes warm the runtime and 31 are recorded. JSON retains samples, pyramid stage counts/time and full-frame SHA256. Additional frame and partial-frame hashes cover fractional pan/zoom, masks, affine geometry, effects, clipping, spatial adjustment halos and OutputOffset views. Compare checks every frame and the baseline partial-grid characteristics. Timing is synchronous CPU raster work, not native input-to-display latency.

A partial render uses its own band grid. Existing baseline behavior can differ from the full frame for transformed content at fractional zoom. The harness records mismatched-row counts and compares the exact same full/partial frames across revisions; it does not change that behavior. The xUnit oracle compares cold rendering to unconditional pyramid preparation on the same grid, byte-for-byte, in RGB8/RGB16. Instrumented tests require zero offscreen pyramid builds, lazy preparation after panning into view and no unnecessary levels for an untouched band outside a damage strip.

The optimization shares the raster bounds test and sampling fringe. Preparation uses the full selected-band widths and adjustment halo, or the conservative union of local patches. Unsupported geometry retains normal preparation; Overrides and OutputOffset explicitly retain the original path. It changes no draw order, layer culling, sampling, pixel values or cache invalidation.
