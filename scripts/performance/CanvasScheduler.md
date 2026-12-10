# Canvas CPU frame scheduler

The normal CanvasView path captures a structural EditorSession snapshot and renders
on a worker. It runs in headless too. The open tab owns committed source planes;
snapshots borrow them and keep them alive without pixel copies or disposing shared
history. Each job owns its new output. Partial jobs lease an immutable baseline
through ViewportImage. Published images and compositor draw operations retain that
owner; a synchronous special path creates a writable copy before changing a front.
Rejected/failed/cancelled outputs are disposed. Old source planes are released when
the snapshot job and existing readers finish.

There is one active job. Latest version/view/damage live in CanvasView; one coalesced
UI preparation callback captures them when the worker becomes idle. There is no list
of pending snapshots, tasks, or full-frame pixel buffers. Damage is acknowledged only
by the exact latest version. A changed sampling grid conservatively invalidates all
pending damage. Same-view edits may publish coherent monotonic prefixes so continuous
input cannot cancel every frame forever. They remain pending until the latest exact
pixels are drawn. Session/document replacement (including Undo/Redo), presentation
mode, dimensions/profile, view changes and detach reject incompatible completions.
The draw operation also checks its document epoch. The old compatible presentation
can follow navigation until the new precise frame arrives.

Work starts between input and the compositor frame through a coalesced dispatcher
callback, rather than only after Render misses its deadline. Finish publishes on UI
and invalidates outside Render. FramePending includes actual compositor draw receipt,
not just completion of Task.Run or assignment of a bitmap. Frame age uses the source
invalidation timestamp. The performance driver separately measures whole input to
current drawn pixels, including input work before that invalidation.

Cancellation is cooperative at viewport entry, between layers/bands and at output
completion; native effect calls already running can finish before cancellation is
observed. Close never waits for a worker on the UI thread and never disposes its
borrowed source pixels. An obsolete error cannot publish or open a problem prompt.
A current error is reported once; changing the request can retry.

## Synchronous and existing specialized paths

- Open transactions: live brush/selection, transform/floating pixels, paths/gradients
  and filter previews. Their in-place planes can be replaced/disposed by the editor;
  the existing fast previews remain until the separately planned dynamic-edit stage.
- Text edit, font sample, mockup viewport, finishing stroke effect patch and WarpEdit:
  these have additional owned mutable preview lifetimes. Committed results use the
  common scheduler; interactive Warp/dynamic work is a separate later stage.
- At most 1 MP native plain single-layer RGB8, identity mapping and matching source,
  document and display profile, without masks/effects/clipping/overrides: raw copy.
- Existing direct GPU/navigation presentations render on their existing compositor
  path. A precise CPU frame is prepared when navigation finishes. A covered cached
  pan needs no new composition. Exposed common CPU views use the worker.
- Selection outlines, tool overlays, input/hit testing and inspector/layout work are
  outside CPU layer composition and remain on their existing UI paths.

## Reproducing comparisons

Build Release with local SDK, -m:1, offline restore, and -t:Rebuild after a product
source change. Preserve separate baseline/candidate output trees. Copy only the
identical test driver DLL/PDB into the idle baseline tree; never replace its product
Core/App DLLs. Use deep output paths so existing screenshot output stays in workspace.
Normal builds have exactly the same scheduling route; CanvasPerformance only enables
optional tracing and the performance driver.

Compare-CanvasScheduler.ps1 takes -Dotnet, -Before/-After Composa.App.Tests.dll,
-Fixtures audit-data/fixtures and -Output outside git, default four alternating
A/B and B/A pairs. It observes local /queue counts ONLY, Python CPU deltas and NVIDIA
GPU utilization before and throughout each run. Default discovered queue ports are
8000 and8192. No workflow data is stored and no ComfyUI service/job is modified.
Unknown queues/counters, queued/running work, GPU >10% or Python CPU >0.25 cores
contaminate the whole pair, which is retained in raw logs and excluded/repeated.
No build or heavy test may overlap benchmark runs. A hold file in the output folder
pauses the runner at a safe boundary; a partially paused pair is discarded.

The driver measures first canvas frame, ordinary committed opacity edits, fast edit
bursts, Undo/Redo and zoom on card/banner/photo. ProjectFile.Load is outside first-frame
measurement. It records input, UI-pump pause, current drawn pixels, burst gaps/tail,
logical viewport pixel hashes and displayed frame ages. Ignore unused bitmap padding.
Compare final hashes in every case/mode/index/factor, not only queued-request timings.
Screenshot tests pump real workers and publication before checking settled pixels;
they never switch the runtime to a synchronous headless renderer.

Use -SkipActivityMonitoring only after the user has confirmed the competing workload
has stopped. This disables queue/CPU/GPU polling and waiting, and records that reason.
The final foundation-stage1 series used it following that explicit confirmation.
Summarize-CanvasScheduler.ps1 -Results <output> excludes contaminated pairs, requires
matching scenarios and exact logical viewport hashes, then writes summary.json/txt.
The driver also includes a cold-effects refresh after inspector geometry is warm.
Its 4ms UI dispatcher pulse covers input, waiting and publication (not only the first
pump); per-request uiMs includes the largest settle/publication pump too. Frame age
is observed age of the actual last presented snapshot during input. Coalesced frame
version observations are not an FPS counter. First-frame timing includes AddSession
and Fit but excludes file decode. The final report retains both UI and total latency,
including cases that became slower.
