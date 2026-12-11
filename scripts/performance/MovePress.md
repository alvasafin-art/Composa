# Move pointer-down and options layout

Run against the same audit card/banner fixtures on the base and candidate. The test driver is opt-in; no benchmark runs during ordinary tests.

```powershell
$env:DOTNET_ROOT = (Resolve-Path ../.dotnet).Path
$env:NUGET_PACKAGES = (Resolve-Path ../.nuget/packages).Path
& ../.dotnet/dotnet.exe restore tests/Composa.App.Tests -m:1 --source ../.nuget/packages
& ../.dotnet/dotnet.exe build tests/Composa.App.Tests -t:Rebuild -m:1 -c Release --no-restore -p:CanvasPerformance=true -o ../perf-results/stage5/baseline-bin
$env:COMPOSA_MOVE_FIXTURES = (Resolve-Path ../audit-data/fixtures).Path
$env:COMPOSA_MOVE_PERF = [IO.Path]::GetFullPath('../perf-results/stage5/before-1.json')
& ../.dotnet/dotnet.exe ../perf-results/stage5/baseline-bin/Composa.App.Tests.dll -class '*MovePressPerformance' -nocolor
# Repeat in another process; build candidate into its own folder and write after-1/after-2.
./scripts/performance/Compare-MovePress.ps1 ../perf-results/stage5/before-1.json ../perf-results/stage5/after-1.json
Remove-Item Env:COMPOSA_MOVE_PERF
& ../.dotnet/dotnet.exe test tests/Composa.App.Tests -m:1 -c Release --no-restore --filter 'FullyQualifiedName~MoveSelectionLayoutTests|FullyQualifiedName~ToolInputTests|FullyQualifiedName~AutoLayoutUiTests|FullyQualifiedName~SharedStylesUiTests|FullyQualifiedName~ProjectOpeningTests'
```

The Release replay uses a 1440x900 headless window, saved settings off, English UI and CPU Skia rendering. It warms five presses and records 15 per template per process. It selects the same starting layer before each press, alternates distant opaque hit points to avoid double-click text editing, dispatches raw MouseDown without an implicit headless render pump, and then pumps the first frame. No actual movement occurs in timing samples; the separate UI test moves the group and checks geometry/history.

inputMs is raw pointer dispatch to return. frameMs is press to the first Skia marker. Options decision, rebuild/refresh, property construction and forced layout have separate diagnostics. Do not add overlapping stage totals or treat 15-sample maxima as reliable p95 estimates. Compare verifies full cached-canvas pixel hashes, active target, layer-event count and canvas focus. Native input-to-display latency is not measured.

Only ordinary single-click Move auto-selection permits options layout to join the next normal layout pass. Control creation and values update immediately. Explicit commands, non-Move tools, modifier selections, text editing and other paths retain their synchronous behavior. Group drag deltas already use stable window coordinates, so toolbar reflow does not move the drag anchor. Deferred state is scoped with try/finally to the selection notification.
