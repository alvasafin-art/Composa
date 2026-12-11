# CMPS PNG encoding

Run from the checkout with the local SDK/packages. Input projects are read only; all output and raw JSON belong outside git. The driver uses deterministic RGB8 and RGB16+mask controls and the existing audit photo (6000x4000 plus 3600x3000, RGB1998).

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore scripts/performance/ProjectIoLatency -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build scripts/performance/ProjectIoLatency -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true -o ../perf-results/stage7a/baseline-bin
& ../.dotnet/dotnet.exe ../perf-results/stage7a/baseline-bin/Composa.Core.Tests.dll run ../audit-data/fixtures ../perf-results/stage7a/before
# Build the candidate into a separate directory, then repeat run and reverse the process order.
./scripts/performance/ProjectIoLatency/Compare.ps1 ../perf-results/stage7a/before ../perf-results/stage7a/after
& ../.dotnet/dotnet.exe ../perf-results/stage7a/baseline-bin/Composa.Core.Tests.dll encode ../audit-data/fixtures ../perf-results/stage7a/encode-before
# encode writes four complete archives to a non-seekable discard sink, recording wall/CPU time and byte count.
# Repeat with candidate; the first write is warm-up. It isolates encoding/checksums from file-system stalls.
$env:COMPOSA_IO_CASE='photo'
# Optional focused file replay; unset to run all three cases.
Remove-Item Env:COMPOSA_IO_CASE
& ../.dotnet/dotnet.exe ../perf-results/stage7a/baseline-bin/Composa.Core.Tests.dll inspect ../perf-results/stage7a/after ../perf-results/stage7a/old-reader-new-file
& ../.dotnet/dotnet.exe ../perf-results/stage7a/candidate-bin/Composa.Core.Tests.dll inspect ../perf-results/stage7a/before ../perf-results/stage7a/new-reader-old-file
& ../.dotnet/dotnet.exe test tests/Composa.Core.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~ProjectPngEncodingTests|FullyQualifiedName~PngPrecisionTests|FullyQualifiedName~ColorDepthSessionTests|FullyQualifiedName~ColorProfileSessionTests|FullyQualifiedName~SmartObjectTests|FullyQualifiedName~LibraryTests'
& ../.dotnet/dotnet.exe test tests/Composa.App.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~SavingTests|FullyQualifiedName~RecoveryTests|FullyQualifiedName~ProjectOpeningTests'
```

Keep identical driver sources on both revisions. For source switches force Rebuild, preserve separate immutable binary folders, and never overwrite assemblies used by a running process. An updated driver DLL/PDB may be copied between those folders while they are idle, leaving their product Core DLLs untouched; the driver uses the same APIs on both revisions.

run measures first save, two unchanged saves, and a save after an 8x8 local edit. It separately records save/load times, encoding stages, file size, managed allocations and process working set. Hashing/source generation/edit preparation are outside measured intervals. It checks Undo/Redo and emits source, snapshot, decoded plane, mask, profile and manifest hashes for comparison. The old/new-reader inspect modes provide cross-version read compatibility of the edited files. Working-set snapshots include live original/reopened documents and allocator/file-cache effects; they are not a measurement of retained memory after closing a tab.

probe compares the previous default codec with PNG zlib 1/3/6 on a large photo plane and checks decoded byte equality/bit depth. The implementation uses level 3 with all adaptive filters only for RgbaF32 planes of at least 128 MiB. This trades a small compressed-size increase on the measured large photo for less encoder CPU. RGB8, smaller planes and Alpha8 masks retain their previous encoding. PNG sample depth, profiles, archive schema/version, streaming, atomic replacement and background snapshot ownership are unchanged. No encoded-data cache or parallel encoding has been introduced.

## PNG16 read control

`read input-folder output-folder` loads exactly one `photo.cmps` in a fresh process, records wall/CPU and complete decoded plane/profile hashes, and exits. Hashing is outside the measured interval. Use both the old-compression and new-compression files, alternating base/candidate process order and file order for four rounds. This avoids retaining previous documents in a decoder timing loop. Compare the `state` objects byte-for-byte; preserve wall outliers along with CPU measurements.

PNG16 CRC validation uses the same IEEE polynomial and validates every chunk before decoding samples. The slicing-by-eight table is fixed at 8 KiB (7 KiB more than the scalar table). Endianness is explicit, tails retain the scalar recurrence, and row filters, float arithmetic, ICC conversion, Adam7 and error ownership are unchanged.
