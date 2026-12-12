# Canvas CPU frame scheduler

The normal CanvasView captures an immutable structural EditorSession snapshot on
UI, then composes CPU pixels on one worker. This is also the headless path; tests
never substitute a synchronous compositor. Committed/history planes are borrowed,
never copied or disposed by the snapshot. TransformEdit placement records can be
captured during a live transform; channel/floating previews and enclosing scripted
transactions remain excluded because their planes are mutable.

One job is active. Pending state is the latest document/view plus a bounded damage
journal, rather than a queue of snapshots. Versions, document identity, view stamp,
epoch, cancellation and close are checked before publication. Same-view input can
publish coherent monotonic prefixes, and the next latest job starts before painting
the prefix. Acknowledgement removes only damage covered by that snapshot. Undo,
tab/close and incompatible views reject the old timeline. Errors report once per
request; a changed request can retry.

## Locality and ownership

At most sixteen damage rectangles stay separate. Overlapping rectangles merge;
excess fragmentation falls back to their bounds. Sixty-four pending journal entries
and sixty-four publication records bound metadata. Overflow conservatively refreshes
a full frame. Regions outside the cache can be acknowledged without composition.

Three leased RGB8 display buffers bound viewport storage, including workers and
readers. A released buffer is repaired only where publications since its generation
changed pixels, excluding the regions this job overwrites. Missing history, epoch,
profile or grid changes fall back to a full baseline repair. No borrowed front is
mutated. Large buffer allocation and repairs run on the worker. When all buffers
have readers, only the latest request waits; a deferred presentation refresh can
retire an old native scene without another allocation or UI composition.

ViewportImage has managed reader references and a native SKImage raster release
lease. A recorded Skia picture/GPU operation can outlive its managed draw operation;
its pixels return to the pool only after that native reader releases them. The
native callback context does not retain the SKImage wrapper. Close retires free
buffers immediately; occupied buffers release after their readers finish.

RenderViewportRegion retains the full frame's band partition and raster coordinates.
It clips raster work and source sampling bounds to the damage plus adjustment halo,
then copies exactly the requested rows. Fractional/transformed views keep their
original coordinate phase. Only proven integral plain raster cases crop band origins.
Native integral pans can copy the unchanged overlap and compose exposed strips.
Other pans use full composition, and movement inside the cached border needs none.
Channel inspection and SceneCamera use full frames when damaged.

Cold RGB16 pyramid reduction uses RGBA vector lanes with the original left-associated
sum and clamp semantics. RGB8 stays unchanged; unsupported hardware and degenerate
sizes use the scalar fallback. Precision tests include NaNs, infinities, signed zero,
padding, odd dimensions and parallel rows.

## Presentation and specialized paths

FramePending reflects actual compositor drawing, not task completion. Displayed frame
age is observed now minus the source invalidation timestamp. The live stroke tile
surface also reports an actual compositor receipt, with epoch/view/generation checks.
It starts only on a current coherent front and keeps a continuous invalidation chain;
its receipt does not acknowledge or discard the backing cache's accumulated damage.

Special synchronous paths remain for live brush/selection, floating pixels, channel
transforms, paths/gradients, text/font samples, filter patches and mockup edits.
They have owned mutable sources; their existing local previews remain. Ordinary
committed results and non-channel placement transforms use the worker. Native plain
single RGB8 identity copies up to 1 MP with matching profiles keep the cheap copy
path. Existing direct GPU navigation, overlays, outlines and hit testing retain their
specialized paths. Wheel/scrub rescaling remains immediate; discrete zoom prepares
exact pixels without first repainting the old front unnecessarily.

Tiny warm placement changes keep a bounded local path in the scheduler: at most
16,384 damaged pixels, one sixteenth of the backing grid, an 8 MiB display buffer
and eight visible raster/group nodes. It requires the native viewport, simple
pass-through groups, ordinary linked masks, no filters/Warp/custom blend/projective
geometry, and no source reduction below 0.5. Existing style images are pinned in the
immutable snapshot; a cold style falls back to the worker before rendering. This
path uses the same leased buffers, sparse repairs and exact sampling grid, so it
does not clone a full front on each move. Heavy and unsupported changes stay async.

## Reproducible checks and measurements

Use the local SDK, cached NuGet packages, Release and -m:1. Rebuild product changes
with `dotnet build -t:Rebuild`; never overwrite assemblies currently in use. Keep
baseline and after product binaries in separate folders. Copy only the identical
Composa.App.Tests DLL/PDB driver into the saved builds while they are idle.

CanvasFrameSchedulerTests, CanvasFrameBufferTests, CanvasFrameSnapshotTests,
CanvasLocalDamageTests and CanvasPyramidPrecisionTests cover ownership, bounded
backpressure, continuous input, overflow, cancellation, close, tabs, native and
fractional sampling, effects, masks, blending, transforms and history. Normal Release
without CANVAS_PERFORMANCE exercises the same scheduler. Screenshot helpers pump
workers/publication and fail with version diagnostics rather than disabling async.

CANVAS_PERFORMANCE adds opt-in drivers. CanvasSchedulerPerformance uses
COMPOSA_SCHEDULER_PERF and COMPOSA_SCHEDULER_FIXTURES. CanvasLocalityPerformance uses
COMPOSA_LOCALITY_PERF and the same fixtures. It replays local/scattered committed
changes, active moves, pans and Undo/Redo. Clone counts for the older scheduler are
inferred from its worker baseline; new copy/render counters count actual requested
pixels. Timings measure input through current drawn pixels, UI pumps/pulses and
observed frame age. Hash only logical rows, excluding unused bitmap padding.
The shared Windows driver requests 1 ms timer resolution so 1/3/8 ms input/poll
intervals are meaningful, and restores it afterward. Record actual gaps and compare
all versions with this identical driver; do not mix older coarse-clock samples.

Compare-CanvasScheduler.ps1 takes -Dotnet, -Before/-After test DLLs, -Fixtures,
-Output outside git and -Pairs (default four), alternating A/B and B/A. For local
replays add -TestClass CanvasLocalityPerformance -OutputVariable COMPOSA_LOCALITY_PERF.
Summarize-CanvasScheduler.ps1 and Summarize-CanvasLocality.ps1 require matching cases
and exact hashes before writing summary.json/txt. First-frame timing includes
AddSession/Fit but excludes decoding. Pulse gaps cover input, waiting and publication;
version observations are not an FPS counter. Keep both UI and total latency.

No builds or heavy tests overlap measurements. Default monitoring reads local /queue
counts, Python CPU deltas and GPU utilization only. Unknown or active workloads
invalidate an entire pair, which remains in raw logs and is repeated. No workflow or
service is modified. Use -SkipActivityMonitoring after the user confirms the competing
workload stopped; it logs that reason and performs no polling/waiting. This is the
setting requested for the foundation stage 2 comparisons.

Warp node movement also uses the same scheduler in normal and headless builds.
The snapshot retains the source planes, immutable mesh and active layer identity.
Moving/exact mode and Warp edit identity are view barriers; changes within one drag
may publish coherent monotonic prefixes, while release, cancellation, Undo and tab
switches reject incompatible work. Release requests do not wait for the raster cache
gate: its current owner releases temporary coverage when it exits. Geometry has a
separate lock and content-generation tokens, so node validation never waits for raster
work. Warp damage is conservatively the full viewport; mesh-local raster changes are
not assumed safe for overlapping cells, masks and styles. Existing interactive sampling,
tessellation, resolution caps, native origins and final quality remain unchanged.
Layer-panel Warp thumbnails use one serial worker per panel, immutable clones and a
weak queue coalesced per layer, and validate source generations, masks, mesh and profile
before publication. Active edits defer thumbnail work. They cannot synchronously wait
for the canvas raster cache during confirmation.

WarpMovementPerformance uses COMPOSA_WARP_MOVE_PERF. Run the shared comparison script
with -TestClass WarpMovementPerformance -OutputVariable COMPOSA_WARP_MOVE_PERF, then
Summarize-WarpMovement.ps1. It replays 24 isolated and 24 continuous real pointer moves
on native large material and reduced masked curved material in RGB8/16 Display P3.
Every actually drawn intermediate mesh is checked against its isolated oracle; only
logical rows are hashed. The old synchronous product uses its completed render pump as
the presentation boundary; the new product records immediately after DrawImage. The
driver measures input calls, actual pixel age, total time, pulse gaps, exact release,
immediate confirmation, final flatten and Undo/Redo. Continuous movement coalesces input,
so compare shown coherent prefixes and age, rather than expecting one frame per event.

For integration latency comparisons use `CanvasTimedInputPerformance` with
`COMPOSA_TIMED_INPUT_PERF` and `Summarize-CanvasTimedInput.ps1`. Its independent
producer sends 36 events at fixed 16 ms arrival times, even while UI is blocked.
A final nonpainting native draw operation timestamps and reads the actual canvas
surface on the render thread. A common 60 Hz display schedule drives both products;
input queue delay, input-to-exact-pixels, displayed age (including UI stalls),
intermediate prefixes and time from the last arrival to the final frame are separate.
Every isolated oracle and final hash must agree across versions. Pan/zoom projection
frames remain recorded; they do not advance the exact-prefix age. Default cases are
global/local changes, pan and zoom on card/banner/photo. The optional legacy Warp
overlay cannot reliably reach that native oracle in this harness; do not treat its
timeout as a passed comparison. WarpMovementPerformance still verifies endpoint
parity, but its speed-dependent movement loop is not an equal-arrival age benchmark.

Warm bounded raster scenes can compose synchronously to avoid discarding
all zoom intermediates. This requires existing style results, translation-only normal
layers and already prepared sampled levels. Acquiring every source gate uses TryEnter;
a busy/cold source, GPU, complex mask/transform/filter or larger stack falls
back to the worker. The lease stays on its capturing thread and renders the unchanged
band grid in parallel through retained level images, then releases every gate. It uses the same three-buffer immutable
publication pool. Empty damage never leases/publishes another frame. The UI limits
are 1.75M backing pixels, 6M estimated four-byte pixel operations (16M in float mode)
and 8 MiB per buffer.
The estimate uses each actual styled/source footprint, float depth and faded group
mixing, so a small local patch does not count as another full viewport layer;
the general heavyweight composition and Warp remain asynchronous.

Reduced RGB16 zoom commands queue exact-frame preparation below input priority.
If a warm composition takes longer than the interval between zoom events, already
queued events can update the view first and share the next exact frame.

`CanvasPresentationTests.Released_brush_actual_display_equals_full_reference_including_small_zoom`
compares the actually shown canvas after real pointer release to a full redraw at
0.25/0.43/0.61 zoom, RGB8 and RGB16, including Undo/Redo. The live reduced brush patch
and committed mip sampler differ, so a completed reduced stroke invalidates the
canonical backing; its immutable snapshot must not retain the interactive tail patch.
