# Warp replay and exact raster control

The opt-in drivers use a deterministic translucent 4608x3072 Display P3 source in RGB8 and RGB16, CPU Skia, English UI, and no persisted settings. No performance replay runs during ordinary tests.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore tests/Composa.App.Tests -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build tests/Composa.App.Tests -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true -o ../perf-results/stage6/baseline-bin
$env:COMPOSA_WARP_ROUNDS = '8' # Seven measured edits after one warm-up, per depth.
$env:COMPOSA_WARP_PERF = [IO.Path]::GetFullPath('../perf-results/stage6/before.json')
& ../.dotnet/dotnet.exe ../perf-results/stage6/baseline-bin/Composa.App.Tests.dll -class '*WarpPerformance' -nocolor
$env:COMPOSA_WARP_RASTER_PERF = [IO.Path]::GetFullPath('../perf-results/stage6/raster-before.json')
& ../.dotnet/dotnet.exe ../perf-results/stage6/baseline-bin/Composa.App.Tests.dll -class '*WarpRasterPerformance' -nocolor
# Build the candidate into another directory, repeat in fresh processes, then reverse the process order.
./scripts/performance/Compare-Warp.ps1 ../perf-results/stage6/before.json ../perf-results/stage6/after.json
./scripts/performance/Compare-Warp.ps1 ../perf-results/stage6/raster-before.json ../perf-results/stage6/raster-after.json
# Optional longer native/reduced, unfolded, unmasked control: 31 renders per case, first excluded.
$env:COMPOSA_WARP_RASTER_LONG = '1'
# Repeat WarpRasterPerformance with separate output paths on both snapshots.
Remove-Item Env:COMPOSA_WARP_PERF,Env:COMPOSA_WARP_RASTER_PERF,Env:COMPOSA_WARP_RASTER_LONG,Env:COMPOSA_WARP_ROUNDS -ErrorAction SilentlyContinue
& ../.dotnet/dotnet.exe test tests/Composa.Core.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~Warp|FullyQualifiedName~Liquify|FullyQualifiedName~LayerEffects'
& ../.dotnet/dotnet.exe test tests/Composa.App.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~WarpUiTests|FullyQualifiedName~LiquifyUiTests|FullyQualifiedName~ToolInputTests'
```

Keep identical driver sources on base and candidate. Force Rebuild for product source switches; do not overwrite an output folder while a test uses it. Reports belong outside git. The driver can also be compiled once against unchanged APIs and its test DLL copied into both immutable product snapshots; do not copy the product DLLs between those snapshots.

The UI replay uses raw headless pointer dispatch followed by the render pump. It measures 18 moves, release, and commit for three independent edits per depth. The first edit is warm-up; each measured edit also checks source restoration and Undo/Redo. Hashing is outside timed intervals. frameMs ends after the synchronous pump, rather than representing OS input-to-display latency. Closing the Warp toolbar can change viewport dimensions: compare corresponding phases between builds, not the release and commit buffer dimensions within a build.

Raster control hashes every output byte, including transparent margins, for .25/native output, a gentle bend and a fold, with/without linked coverage. It includes an unchanged sparse native Liquify control. The comparison script checks scenario metadata and every full pixel hash before reporting timings. With the default three edits, N=2 release/commit samples are descriptive ranges, not reliable tail estimates; use independent process repeats and the longer raster control to assess these paths.

The optimization reuses Warp's existing native viewport rasterization for the selected committed Warp and for point coverage. It applies only at native view/output scale, with an integer translation, no styles, raster/vector masks or Smart Filters mask. Other cases retain the existing full/reduced appearance path. The native raster origin and required sampling margin are unchanged. The rejection rectangle rounds outward to 128-pixel cells, retaining a little exact coverage for small pans and toolbar reflow; the bitmap allocation already covers the full Warp bounds. A full appearance or a containing exact viewport can satisfy a smaller request only after the complete source/geometry/coverage/scale/quality key matches.

Commit retains the single immutable viewport entry for the same source/mesh. Cancellation, identity and unchanged edits still drop that entry; transient coverage is always released. This adds no cache entries, alternate resolution, tessellation, sample approximation, work queue or resource ownership rule. Export/Flatten still requests the full appearance.
