# Local pyramid patch benchmark

This driver exercises the actual `Pixels.SeedStrokeLevels` / `Pixels.Level` path after local edits on 6000x4000 RGB8 and RGB16 sources. It uses the Core test friend assembly name to access the internal cache API. Output belongs outside git.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore scripts/performance/PyramidLatency -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build scripts/performance/PyramidLatency -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true -o ../perf-results/stage3/baseline-bin
& ../.dotnet/dotnet.exe ../perf-results/stage3/baseline-bin/Composa.Core.Tests.dll ../perf-results/stage3/before-1.json
# Repeat in a fresh process. On the candidate, rebuild into candidate-bin and use after-1/after-2.
./scripts/performance/PyramidLatency/Compare.ps1 ../perf-results/stage3/before-1.json ../perf-results/stage3/after-1.json
& ../.dotnet/dotnet.exe build tests/Composa.Core.Tests -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true
& ../.dotnet/dotnet.exe test tests/Composa.Core.Tests -m:1 -c Release --no-restore --no-build -p:CanvasPerformance=true --filter 'FullyQualifiedName~PyramidPatchTests|FullyQualifiedName~Viewport|FullyQualifiedName~RenderingTests|FullyQualifiedName~BrushSnapshotTests|FullyQualifiedName~RegressionTests|FullyQualifiedName~SelectionBrushDamageTests'
```

Use the same driver source on both revisions, separate output folders, forced Rebuild and no overlapping test/build workload during sampling. Do not replace binaries while a process uses them. Switching source timestamps can fool incremental builds; never use an incremental build as A/B evidence.

There are five warmup edits and 31 measured edits per depth. Positions repeat across interior reduction/tile seams and the canvas edges. The timer covers acquisition/update of the first three reduction levels, excluding the source edit/copy, validation and final frame render. Every measured state records complete level SHA256 values, the original level before/after, a rendered viewport hash, stage diagnostics and process memory samples. Periodic full recalculation checks every output pixel against the scalar/float averaging path. Old sources are released after reads complete; these timings model local cache updates, not the cost of a retained document history or native input-to-display.

A separate control prepares 16 already-ready layer sources in 100-call batches, with five warmups and 31 measurements. It records how often the visibility predicate runs. Times in that series are per 100 preparations, not per frame.

The retained COW path is Windows-only and applies to levels of at least 32 MiB. Smaller levels use the original clone path: the exploratory 24 MB RGB8 COW path increased p95 and was rejected. New backing sections plus full private COW reservations have an atomic global budget of available memory / 16, clamped to 256-512 MiB. The base reservation remains until the last fork releases the backing section. Inherited tile metadata/copy work uses the existing LayerPixelStorage limits, and dense edits rebase instead of growing a patch chain. Quota exhaustion, mapping errors and other platforms retain independent full copies. This is a bound on the new pyramid mapping resources, not a cap on all document/history memory.

Mapped address bytes in diagnostics are not physical RAM. Compare private/working-set samples separately. Tests also fill the mapping budget while retaining old branches, verify fallback pixels, release accounting, dense rebases, concurrent immutable readers, repeated real strokes and Undo/Redo on both 6000x4000 depths.
