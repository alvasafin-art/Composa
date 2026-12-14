# AI correctness checks

## Nano Banana 3 edge clipping

The saved ComfyUI run `nano-banana-3_00023_` uses `GeminiNanoBanana3` at `1K` and `1:1`. The workflow loads the mask through the second `IMAGE` input with a prompt that describes its meaning. The model can draw outside the white region. The raw ComfyUI result already contains generated objects on both technical side bands.

Pixel measurements from the exact PNGs referenced by the workflow use zero-based, half-open intervals.

| Stage | Measured geometry |
| --- | --- |
| Uploaded source | 1352 × 1352. Original content occupies columns `[66, 1286)`, or 1220 × 1352 pixels. The 66 pixels on either side repeat the adjacent content column on every row. |
| Uploaded mask | 1352 × 1352. The only colors are opaque black and white. White spans columns `[66, 450)` and `[1010, 1286)`, reaching both source edges and the last row. Both technical side bands are black. |
| Raw output | 1024 × 1024. The source rectangle maps to approximately `[50, 974)` horizontally. The generated food and serving surfaces extend into the bands outside those columns. |

[`NanoBanana.Pad`](../src/Composa.App/AI/NanoBanana.cs#L42) centers the image in the supported aspect ratio and repeats edge colors into the extra space. [`PartnerImageInputs.BinaryMask`](../src/Composa.App/AI/PartnerImageInputs.cs#L257) copies the full selection at the same offset. [`FinishUnmasked`](../src/Composa.App/AI/PartnerImageInputs.cs#L219) then calls [`NanoBanana.Unpad`](../src/Composa.App/AI/NanoBanana.cs#L59), which samples only the original content rectangle before insertion. In this run it drops about 50 model pixels per side, cutting off any part of an object drawn there. This is a deterministic consequence of padding whenever the model draws into a band that is subsequently removed. The positions of generated objects vary by run.

### Result-layer mask

The editor screenshot shows the arrangement of the next saved run, `nano-banana-3_00024_`. Its embedded graph has one image input and the uploaded source PNG is byte-for-byte identical to the source in run 23. Pixel comparisons with the screenshot found the original source on both side strips within the retained image area, and the generated result farther in. This confirms that the screenshot also shows generated pixels hidden inside the image area that survives padding removal.

Replaying run 23 in the editor from its saved PNGs reproduced the uploaded mask pixel for pixel. The inserted layer mask had alpha 255 at all 546,084 selected pixels, including both outermost columns, and the flattened image matched the inserted layer at every one of those pixels. The replay passed with pixel alignment on and off. The standard Image Edit route replayed run 24 without a layer mask and retained generated changes at both edges, even with the same editor selection present. A synthetic UI-independent test also covers the Generative Fill route with one or both sides selected in Context Crop and Full Image modes.

The available evidence identifies which pixels disappeared from the screenshot. Identifying the layer or mask that restored the source inside the retained image area requires the editor project state after run 24 was applied.

The shared [`AutomaticAiMask.Geometry`](../src/Composa.Core/AI/AutomaticAiMask.cs#L84) clamps the context window to the canvas and keeps a selection that reaches a canvas edge inside the window. Local FLUX and Qwen workflows use separate mask conditioning and result mapping. The attached incident establishes the Nano Banana padding path and does not establish a general selection inset across masked workflows. The verification used the saved files and source code without another provider request.

## Generative Fill context and Klein noise

The fill layer retains the model's decoded context in document coordinates. Its soft mask controls visibility. Regression cases put a saturated object across the mask edge, disable or delete the mask, and check the revealed pixels. Color matching uses the median and median absolute deviation of differences in the surrounding context to reject samples from the new object.

The six bundled packs exposed 46 operation bindings on the test server. All passed preflight with the saved model selections. The 22 local operations across FLUX, Qwen and SeedVR2 were exercised through the editor service on synthetic inputs, including result insertion and undo. GPT Image and Nano Banana were checked through preflight and local output tests.

For Klein 9B INT8 with the full FLUX.2 VAE, the same 384 × 320 flat gray document, selection, four Euler steps and source files were reused. The model was asked to leave the gray area smooth. The high-frequency measure is the mean absolute difference between each decoded channel and its four-neighbor average inside the selection, before compositing (levels on a 0–255 scale).

| Seed | Previous fill instruction | Surface-preserving instruction |
|---|---:|---:|
| 19 | 0.402 | 0.011 |
| 73 | 0.211 | 0.026 |
| 113 | 0.667 | 0.077 |

Changing only the sigma schedule gave 0.410, 0.168 and 1.126 on these seeds. The editor keeps its existing sampler. A synthetic wood-grain control had a mean vertical neighbor difference of 4.89 in the original. On seeds 19 and 73 the previous instruction yielded 8.65 and 10.28. The revised instruction yielded 5.73 and 6.20. These measurements cover the specified inputs and model configuration.

## Current masked workflow

The supplied 9B workflow was inspected separately for whole-image and masked edits. Masked edits use ReferenceLatent → InpaintModelConditioning → KSampler, Euler/simple, with source-pixel mask growth, nearest resize, model-pixel Gaussian blur and outward seam coverage. Composa now follows that path using stock nodes and a local editable output mask, without requiring Pixaroma. MP measures the total context crop; explicit pixel targets refer to its longest side. A synthetic padding-color regression verifies that the resampler cannot pull technical padding into the output seam.

The investigation below describes the previous implementation and is historical. Its binary latent mask, source-space blur and selected-area MP semantics have been superseded. The current change has automated graph, geometry, mask and UI checks; a live noise/quality comparison still requires the configured ComfyUI server to be running.

## FLUX masked edits: preview.15 investigation

The masked execution code was identical in previews .12, .13 and .14. Preview .15 addresses defects present in the earlier path; the local-selection release did not change it.

- **Resolution:** an 80×80 selected region requesting 512×512 was previously inside a 144×144 context resized to 512×512, so the selected area received only about 284×284 model pixels. MP now determines the selected-area scale. Surrounding context uses that same scale, adding pixels instead of taking away the requested resolution. The dialog displays the actual context request. Explicit Expand minimum-side sizes still describe its context crop. Original preserves source pixels.
- **Image/mask registration:** image and mask share one integer content size and right/bottom padding, rather than rounding their aspect to the latent grid. Padding never enters the returned source rectangle. Real stock ComfyUI crop/scale/pad/blur nodes were exercised on odd-size and edge crops, with exact Original pixel preservation and at most two channel levels of resampling error on coordinate ramps.
- **Denoising:** a soft noise mask repeatedly mixes source/noisy latents during the four steps. Controlled live comparisons showed that fully denoising a binary support/halo reduced this contribution. The mask is derived from positive source selection support before blur, pooled onto the 16×16 VAE grid and binarized there, so thin edges, faint selections and partially padded cells receive a fully finished latent. Conditioning remains soft; only the independent source-space layer mask performs the final feather.
- **Blur:** blur formerly ran after resizing with an unscaled pixel radius. It now runs before resizing. Multiple Gaussian passes cover wide values without exceeding the stock node's kernel/sigma ceilings. The context bounds also include its halo.
- **Removal seam:** a real List/Batch test reproduced changed gray background beyond the requested grow/blend zone (200 became 199 at x=50, y=90). The Gaussian output-mask tails were the cause. A finite inward feather on outward support keeps the replacement core opaque and leaves distant background byte-for-byte unchanged.
- **Color matching:** surrounding samples previously included original pixels outside the generated ROI and partially edited feather pixels. This diluted or contaminated the offset; applying mask alpha during correction and again during composition weakened the edge twice. A single average also fails when tone errors differ across the patch. The correction now extends a coarse harmonic tone field from unchanged support within the actual generated ROI. It applies a local tone correction once and distinguishes half-strength subtle from full-strength strong. A spatial-bias regression checks opposing edge errors; texture-amplitude and flat-field checks prevent copying grain or amplifying contrast. Off remains off.

Opt-in tests in `FluxLiveDiagnosticsTests` record decoded results, masks, graphs and metrics. `COMPOSA_FLUX_DIAGNOSTIC_URL` enables VAE/geometry runs; `COMPOSA_FLUX_DIAGNOSTIC_OUTPUT` selects the artifact directory. `COMPOSA_FLUX_PHOTO_URL`, `COMPOSA_FLUX_PHOTO_INPUT` and `COMPOSA_FLUX_PHOTO_OUTPUT` enable photograph tests (the input folder contains the official ComfyUI example files renamed `car-interior.jpeg` and `portrait.jpeg`). `COMPOSA_FLUX_PHOTO_VAE=small|full` runs one decoder group independently. `COMPOSA_MASKED_EDIT_GPU_URL` enables real removal in MP/List and Original/three-image Batch. Ordinary CI does not require a model server and does not make paid requests.

Both installed FLUX.2 VAE choices were compared. Neither is silently replaced. A VAE roundtrip can shift tone even without sampling; model-generated texture, invented objects and decoder approximation cannot be ruled out for arbitrary prompts. The comparisons do not justify resetting the user's decoder or changing every sampler setting. The official [ComfyUI Klein guide](https://docs.comfy.org/tutorials/flux/flux-2-klein) documents the distinction between four-step distilled and base models. The complete six-task photograph series passed continuously with CPU text encoding and tiled VAE, including decoder switches, masks and undo/redo. A stronger exposure-bias regression allows up to 64 channel levels of correction when the decoded ROI is known, retaining the legacy 32-level bound for unidentified results.

Repeated runs crashed the installed Intel PyTorch/XPU backend while `model_patcher`/quantized kitchen tensors moved model weights between CPU and GPU, both when changing a decoder and when reloading the VAE with the same decoder. Independent decoder-group runs after restarting the same approved launcher completed. Tiled VAE alone still crashed when moving text-encoder weights after three completed tasks. On Intel XPU, Composa automatically keeps the text encoder on CPU and uses stock tiled VAE nodes (512 px with 64 px overlap). CPU text encoding took several minutes on this installation. When the server lacks a required tiled node, Composa uses the original graph. Klein reuses the source latent for inpainting. Composa edits the submitted graph in memory. The editor preserves the document if the server disconnects.

## Causes addressed

- **Double compositing:** InpaintStitchImproved already applies a soft blend. Applying the soft editor selection again weakens the patch edge and changes its brightness. Composited outputs now use changed-pixel coverage, retaining the baked transition. The user's selection itself is not modified.
- **Black context at the removal seam:** Stitching against a blackened input can mix black into the reconstructed background. The separate removal graph conditions the model with a black crop but stitches against the original source. Client preprocessing no longer grows/feathers the mask before the workflow repeats those passes.
- **Hidden mask enlargement:** editor feather, preprocessing dilation/feather and workflow grow/blend are different operations. Generative Fill's final coverage stays within the selection; its conditioning grow may provide repair context without enlarging the layer mask. GPT still ignores Fill grow.
- **Resizing and placement:** stitched masked results must have the original canvas size. Incorrectly cropped/rounded outputs are refused instead of being stretched over the selection. A real 79×61 crop/stitch test verifies odd dimensions. Selection upscale sends surrounding context, then crops back to the exact target rectangle; no canvas expansion or selection shift occurs.
- **Alpha/color representation:** Comfy IMAGE inputs can lose alpha. Transparent black and unchanged straight colors are not treated as opaque background edits outside the selected area. Local raw-removal finishing converts premultiplied channels to straight color and back, preserving alpha; it is not applied to already-stitched outputs.
- **Unrelated upscaler dependencies:** execution previously checked all nodes/assets of the pack. It now validates the particular bound graph and the actual selected model filename. Both DAT (UltraSharpV2) and RRDBNet (NMKD-Siax) were exercised on Intel XPU with no diffusion/segmentation nodes, including a 57×43 source.

## What still depends on the model

GPT's mask is prompt-based guidance, not guaranteed hard geometry ([official image guide](https://developers.openai.com/api/docs/guides/image-generation)). GPT receives a rectangular image crop with independent **GPT context padding** and genuine references. Ordinary Fill keeps its original source; Remove/Expand retain black repair areas. The result is fitted to saved crop coordinates and constrained by the soft selection once. Paid-model visual quality needs a funded account. FLUX uses the independent source-space coverage and latent-space denoising described above. Models can still alter framing, invent objects or reconstruct structures differently within the editable area; successful execution alone does not prove visual quality.

Expand now uses a narrow generated overlap into existing pixels and one inward fade across that overlap, filling requested transparent pixels completely. The overlap is capped relative to the image size (and at 64 pixels), so a small canvas does not become a full-image regeneration accidentally. Selection Expand uses the ordinary masked-fill workflow with a black target and the fixed expansion instruction; crop expansion retains its distinct canvas placement and optional whole-image mode.

Correct masking and compositing cannot guarantee identical texture, grain, sharpness, perspective or reconstructed content. FLUX image editing may redraw the conditioning crop, and too little scene context or a very large edit can remain visible even with a mathematically correct blend. Do not globally recolor a stitched patch based on its surrounding pixels: those pixels already came from the original, so that statistic can falsely suggest a correction or alter a legitimate new object.

For a remaining seam, retain the original document, the selection and operation/settings, and compare the downloaded Comfy result with the rendered inserted layer. If they differ, inspect placement/mask/alpha. If both show the same seam, inspect conditioning, mask context, generated texture and the workflow's stitch blend. Increasing feather alone is not a universal repair. Selection feather remains part of the user's selection; Mask Grow/Blend/Context are inference controls, not a second independent selection.

A live FLUX.2 Klein removal test also exposed a semantic failure: an incomplete ellipse left recognizable subject fragments, and the model returned a ghost silhouette. A complete enclosing selection plus the explicit empty-background instruction removed the object in the follow-up test at about 1 MP. Include the whole unwanted subject and its edges; do not interpret successful server execution as proof of correct visual removal. Differences in generated branch detail/color remained model-dependent, so the resulting photo was inspected separately from the geometry tests.

## Agent checks

The chat uses native editor tools plus constrained JavaScript, not textual promises. Real local Qwen tests cover a new blue shape, existing grouped text/color/size/movement, layer-mask creation and one-step Undo. Deterministic tests additionally exercise schema discovery, groups/canvas resizing, repair after a partially failed command, duplicate-name/full-id addressing, tab isolation, and completion without changes. Logs are exposed through Operations, including failures. This does not imply that a language model will correctly interpret every ambiguous or arbitrarily complex request; bounded failure rolls back rather than pretending success.

Implementation references: [llama.cpp tool calling](https://github.com/ggml-org/llama.cpp/blob/master/docs/function-calling.md), [ComfyUI model upscaling](https://github.com/Comfy-Org/ComfyUI/blob/master/comfy_extras/nodes_upscale_model.py). Crop/stitch behavior was checked against the installed ComfyUI-Inpaint-CropAndStitch implementation, particularly its expanded/blurred blend mask and original `canvas_image`.
