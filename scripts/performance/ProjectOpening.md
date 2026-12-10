# CMPS first-frame checks

The self-contained smoke test creates two projects and checks the first prepared frame against a forced cold redraw, including switching to a differently colored second tab. It needs no external fixtures or accounts:

```powershell
& ../.dotnet/dotnet.exe test tests/Composa.App.Tests -m:1 -c Release --no-restore --filter FullyQualifiedName~First_prepared_frame_matches_a_cold_redraw_and_never_reuses_another_tab
```

For measured A/B, use the same card.cmps/banner.cmps fixtures and driver source on both revisions. Restore local packages first, force a Release rebuild with CanvasPerformance=true, and preserve each revision in a separate output folder. No process may replace binaries that another test uses.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore tests/Composa.App.Tests -m:1 --source ../.nuget/packages
./scripts/performance/Run-ProjectOpening.ps1 -Dotnet ../.dotnet/dotnet.exe -FixtureDirectory ../audit-data/fixtures -Output ../perf-results/open-before-1.json -First card
# Repeat in another process with -First banner. On the candidate use fresh after-* outputs.
./scripts/performance/Compare-ProjectOpening.ps1 ../perf-results/open-before-1.json ../perf-results/open-after-1.json
# A preserved snapshot can run without rebuilding:
./scripts/performance/Run-ProjectOpening.ps1 -Dotnet ../.dotnet/dotnet.exe -FixtureDirectory ../audit-data/fixtures -Output ../perf-results/open-repeat.json -NoBuild -Runner ../perf-results/candidate-bin/Composa.App.Tests.dll
```

The replay opens/closes each fixture five times in a fresh 1440x900 Avalonia Headless/Skia raster process, clearing the effect cache between opens. It disables persistence, fixes the UI language to English, disables editor GPU acceleration and assigns an isolated profile directory. The script restores its caller's environment. Default TestApp also disables saved settings, so the baseline is independent of the user's preferences. Compare both cold-first processes and reversed order, and use A/B/B/A to distinguish system/JIT noise from a repeatable change.

Metrics: frameMs is invocation to the first Skia draw marker, including decode, optional background preparation, publication and rendering. publicationMs is the synchronous CMPS publication/panels stage. maxPump is the largest synchronous dispatcher/render pump; maxGap is an observed responsiveness gap that also includes timer/scheduler delays. These are separate measurements, not additive. loadMs is when the test observes loading and the first frame as complete after pumping, not a decode-only timer. returnMs measures the initial OpenPath call before awaiting. Raw stage times include parallel/nested work and must not be summed.

Frame comparison hashes the full cached canvas pixel span, dimensions, document depth and profile. Each replay also asserts that the first frame equals an unchanged repaint; PNGs accompany the first sample of each template. The smoke test additionally forces a cold full redraw and verifies no other tab's frame is reused.

The optimization prepares exact full-resolution large raster styles before the loaded document is published. Small/text/shape styles, Warp, smart objects, filters, unsupported masks and oversized stacks retain lazy rendering. It allocates no alternative frame or document copy. A nonblocking global gate allows at most one speculative preparation. Admission checks happen before and after computation, and preparation cannot evict existing cache entries. The ordinary Pending/Cached/Complete path is unchanged. Window closure cancels publication; cancellation during a native effect is observed after that bounded effect call returns.

For screenshot tests, preserve the standard output depth (tests/Composa.App.Tests/bin/<configuration>/net10.0). Screenshots.Save resolves its repo-relative artifacts directory from that depth. Moving the same binary to a shallower standalone folder changes that path; it can cause unrelated permission failures. Either use the normal output or copy an immutable snapshot to the same depth before running screenshot-dependent classes. No screenshot helper or system permissions need changing.
