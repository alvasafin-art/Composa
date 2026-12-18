# Changelog

All notable changes to Composa are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

- Run MagicTouch V2 object selection with bundled MediaPipe and BiRefNet V1 Lite Matting with ONNX Runtime. Local selection and edge refinement no longer require Python or a separate environment.
- Download BiRefNet V2 Lite DIS5K FP16 for background removal and opening refinement, reducing the download from 144 MB to 72 MB.

## [1.3.0-preview.4.studio.17.47] - 2026-12-18

- Choose a local model package on first run. Settings use the same model names, show download sizes and link to the applicable weight licences.
- Select objects with MagicTouch V2 INT8 and refine edges with BiRefNet V1 Lite Matting. BiRefNet V2 Lite DIS5K powers one-step Remove Background and the separate Refine openings action.
- Open and save editable Photoshop PSD artboards with layer trees, placement and background settings.
- Use Nano Banana 3 for SVG, layer decomposition and upscaling with the supported ComfyUI and Gemini connections. Provider checks run before submitting an operation.
- Use the brush and eraser on short strokes with denser default spacing. Work with light masks in Properties and repeat AI generation after undoing to its original inputs.
- Recover Windows updates across skipped releases by downloading a verified full package when necessary.

## [1.3.0-preview.4.studio.17.46] - 2026-12-18

- Open AI tools from the tool rail. Menus, settings and dialogs use shared Studio styling.
- Choose language models and reasoning effort separately for text enhancement and image generation. Use Nano Banana 3 upscale through Comfy credits or Google Gemini API.
- Open Image Export with Ctrl+Alt+Shift+W.

## [1.3.0-preview.4.studio.17.45] - 2026-12-17

- Edit position, size, fill, stroke, text and stacked layer effects in the unified Properties inspector. Customize the layout and edit artboards directly, including objects in the surrounding workspace.
- Use contextual AI controls to edit prompt regions, see progress, and compare or repeat variants. The AI context outline follows the mask brush, and the crop rounds up to multiples of 32 pixels where the canvas allows it.
- Pixel Perfect preserves surrounding detail and inserts edits as cropped layers with editable masks. The tooltip explains the limits around moved and removed objects.
- Use faster depth-aware Gaussian defocus with smoother falloff and fewer repeated contours.
- Show non-commercial weight terms for MoGe and ViTMatte. Retire MoGe-3 Wide INT8 and migrate that preference to MoGe-3 ViT-L FP16. Existing depth maps remain readable.
- Compatibility: newer workspace features may save projects as CMPS 29. Studio 17.45 can open earlier CMPS projects.

## [1.3.0-preview.4.studio.17.44] - 2026-12-16

- Reduce Pixel Perfect halos and seams around removed or moved objects while preserving nearby detail.
- Explain in the Pixel Perfect tooltip that moving or removing an object may still leave a patch at its original location.

## [1.3.0-preview.4.studio.17.43] - 2026-12-15

- Reuse rendered layers and artboards when editing large documents. Refresh only the affected parts of the canvas and layer panel where possible.
- Show brush strokes sooner by updating the tiles under the brush. Keep the stroke preview aligned with the final image on scaled layers and layers with effects.
- Reuse GPU textures and cached backgrounds when navigating the canvas. Preserve high-precision rendering when zooming in RGB16 documents.
- Speed up layer effects, Camera Raw adjustments and Gaussian blur. Avoid duplicate updates when switching document tabs.
- Known limitations in this preview include slower zooming in some stacks of translucent layers and occasional delays when finishing a brush stroke, changing opacity or dragging the Gaussian blur slider.

## [1.3.0-preview.4.studio.17.42] - 2026-12-14

- Use Pixel Perfect in Image Edit and Generative Fill to preserve unchanged pixels. At Original Size, built-in FLUX 2, FLUX 3, Qwen 2.1 and Ideogram process the input at 1:1 scale with edge padding.
- Snap crop edges and constrain crop movement with Shift. Automatically choose Nano Banana output resolution from supported tiers. Improve the Image Size, Canvas Size and export preview layouts.
- Assign layer colors, lock or unlock a layer in one action, and browse and duplicate artboards in a single layer tree. Show Auto Layout creation for eligible selections in Properties.
- Keep layer searches per document and make solo mode easier to exit. Improve keyboard focus, shortcut search, mask creation and undo for group opacity, blend and visibility changes.
- Preserve artboards inside smart objects, detect external edits before saving linked files, and fix regressions in import, document limits, layer operations and AI setup.
- Compatibility: projects with artboards inside smart objects, deep group nesting or large manifests may use CMPS 26 and require Studio 17.42 or newer.

## [1.3.0-preview.4.studio.17.41] - 2026-12-13

- Edit common properties of selected text layers and vector shapes together. Undo each group edit in one step.
- Detect installed models when reopening setup, protect shared files and confirm removals. Keep the chosen AI storage location across updates.
- Match Portable to the GPU or CPU, calculate downloads without counting shared files twice and restart managed ComfyUI with the editor.
- Separate Comfy Cloud connection settings from local installation controls. Filter camera repair by server capabilities and group credit models by task.
- Add verified downloads for FLUX, Qwen, BiRefNet v2 and upscalers, Recraft credit workflows and a configurable API background-removal role. Check Codex CLI and login during setup.

## [1.3.0-preview.4.studio.17.40] - 2026-12-12

- Restore the native AI settings layout in the editor. Choose default image generation and editing models and expand individual operation overrides.
- Browse models by library and category, inspect compatible operations, configure workflow files and regions, and hide models without removing their files.
- Manage ComfyUI, Comfy Cloud, API and Codex CLI connections inline and access prompt enhancement from the settings sidebar.
- Reopen initial AI setup from Settings at any time and reuse saved API model catalogs.

## [1.3.0-preview.4.studio.17.39] - 2026-12-12

- Organize artwork on artboards, select objects inside groups and reuse the feather radius for new and existing selections.
- Improve layer properties, numeric fields, AI progress indicators and model selection.
- Set up AI from the native welcome screen, choose built-in tools, connect an existing ComfyUI server, install ComfyUI Portable on Windows, or configure an image API or Codex CLI.
- Manage local AI storage and install compatible model files into the selected ComfyUI library.
- Use Nano Banana 3 through the native Gemini API for transparent images, layer separation, SVG and upscaling.
- Add object removal, canvas expansion and background replacement for Ideogram 4.6 and Nano Banana 3 in ComfyUI, plus harmonization for Nano Banana 3. Separate upscaling and object selection from FLUX 2.
- Improve rectangular edit regions for Seedream 5.5 using BytePlus bounding box tags.

## [1.3.0-preview.4.studio.17.38] - 2026-12-11

- Reduce editing and viewport latency when painting, updating selections, moving layers and opening large documents.
- Export PNG, JPEG, WebP and TIFF from one panel with a preview, image dimensions, quality, background, color profile and resolution options.
- Choose PDF pages and import their layers where supported. Improve PSD text and smart-object interchange, import SVG as editable smart objects where supported, and exchange PDF and SVG artwork through the Windows clipboard.
- Fit new horizontal text to compact frames, improve baseline alignment and spacing in auto layout, and flag overflowing text.
- Unify editor and AI panel controls, expand Russian localization, and show progress for downloads and uploads.
- Send precise rectangular edit regions to local Ideogram 4.6, including edits that must preserve exact lettering.

## [1.3.0-preview.4.studio.17.37] - 2026-12-10

- Generate and edit images locally with Ideogram 4.6 dev. Use regions, masked fills, scene matching and harmonization, and enable Magic Prompt in the AI panel.
- Generate and edit with Nano Banana 3, choose its thinking level and mask input, and adjust generation settings and LoRA weights from the AI panel.
- Create editable gradient layers and refine their colors and endpoints in Properties and on the canvas. Update the Properties controls, AI cost display and local Vulkan setup.
- Update Windows and Linux package metadata for Composa Studio.

## [1.3.0-preview.4.studio.17.36] - 2026-12-09

- Open layer effects, filters, Smart Filters and Camera Raw in Properties with a live preview. Add on-canvas color sampling, clipping and sharpening views, and interactive Levels and Hue/Saturation controls.
- Add context menus for the canvas, transforms, selections, layers and masks. Keep brush presets in view and offer an explicit formatted-paste command for text.
- Unify editor controls and refine the text and shape inspectors. Edit text color by HEX and save each rectangle's corner-link setting with the document.
- Choose separate engines for local ONNX models, MoGe 3 and Marigold in Performance settings. Add support for a separately installed MoGe 3 Vulkan runner and improve CPU inference for quantized Marigold models.

## [1.3.0-preview.4.studio.17.35] - 2026-12-08

- Fit Smart Mockup artwork to the reconstructed surface, preview while dragging and refine on release. Keep printed artwork within the receiver's diffuse illumination.
- Combine directional lights before applying Soft Light, give each source its own mask, and recover surface detail at two scales. Match the Wide INT8 geometry demo's token budget and edge-aware normal fusion.
- Sample automatic fog color from the photograph, simplify depth and viewpoint controls, and remember separate brush colors when editing a mask.
- Import larger static GLB meshes with unused texture coordinates. Choose local upscale directly in Properties, display tile progress and recover from stalled inference on shared Intel graphics.

## [1.3.0-preview.4.studio.17.34] - 2026-12-08

- Manage built-in model downloads in Operations. Compare variants and their sizes, install on demand and confirm removal of local files. Shared components stay available to installed tools.
- Enlarge a raster layer in place, or open an enlarged visible composition as a new image, using local NMKD Siax at 2× or 4×.
- Integrate Depth Anything fog and focus blur, Smart Mockup photo preparation, Scene Camera silhouette and GLB placement fixes, editable directional lighting and optional MoGe-3 Wide INT8.
- Add native XPU and ROCm geometry runtime installation for compatible Windows GPUs. Select supported low-bit linear kernels by a numerical check and device timing, with a dense fallback.

## [1.3.0-preview.4.studio.17.33] - 2026-12-05

- Restore a missing Windows update baseline from the installed files and checksums in that version's release feed.
- Install NVIDIA CUDA, AMD ROCm, or Intel XPU/OpenVINO for Linux local models. Verify that the GPU executes a graph before enabling the runtime and show when an ONNX model uses both GPU and CPU operators.

## [1.3.0-preview.4.studio.17.32] - 2026-12-05

- Scale shapes from their bounding handles by default. Ctrl-drag edits the selected point.
- Hold the fitted cylinder axis and cross-section during Smart Mockup moves and size changes.
- Use the source photo to align depth transitions for fog, focus blur, lighting and camera sampling, including thin openings near measured depth edges.
- Use hardware DirectML for local ONNX models on Windows and add a DirectML runtime for MoGe-3. Show the selected depth backend and report ONNX provider failures.

## [1.3.0-preview.4.studio.17.31] - 2026-12-05

- Run MoGe-3 and render Panorama Stickers camera frames locally without a ComfyUI installation or Python setup.
- Install the local runtime from Built-in models. Use the NVIDIA runtime on Windows with GPU acceleration enabled, or the CPU runtime.

## [1.3.0-preview.4.studio.17.30] - 2026-12-05

- Download and select a depth model in one step, and reuse verified MoGe-3 weights already installed in ComfyUI.
- Find more local ComfyUI installations and explain missing or incompatible runtime dependencies.
- Use the selected depth model for new analyses even when the photo already has a saved map from the other model.

## [1.3.0-preview.4.studio.17.29] - 2026-12-05

- Keep Smart Mockup artwork oriented correctly on tilted cylinders during placement, move and resize.

## [1.3.0-preview.4.studio.17.28] - 2026-12-05

- Use Panorama Stickers and Qwen Image 2.1 AnyAngle by default for AI viewpoint changes. Alternative image editors receive the same original photo and Panorama Studio frame without the AnyAngle LoRA.
- Choose and install MoGe-2 ViT-S or MoGe-3 ViT-L FP16 in Settings → Models → Built-in models.
- Calibrate the initial Smart Mockup artwork size against the fitted cylindrical receiver when using MoGe-3.

## [1.3.0-preview.4.studio.17.27] - 2026-12-04

- Adjust the Smart Mockup cylinder rim in either direction from a centered zero.
- Improve automatic artwork placement on tilted and partially obscured cylinders. Try a smaller footprint or fit a local depth patch when a full mesh cannot be placed.
- Simplify Change Viewpoint by removing the Edge Gaps and Camera Calibration sections. Choose the object source directly in the main panel.

## [1.3.0-preview.4.studio.17.26] - 2026-12-04

- Bend Smart Mockup artwork horizontally or vertically in Cylinder mode. The choice is saved with the project and supports undo.
- Keep more of the detected surface at its physical edges. Follow smooth bends and preserve relief while correcting folded mesh cells.
- Restore stretched faces, irregular contours, and newly exposed areas after a viewpoint change. Compatible image models can use the original photograph as a reference.

## [1.3.0-preview.4.studio.17.25] - 2026-12-04

- Remember brush and retouch settings per tool. Hold Shift to constrain strokes, moves and rotations to right-angle axes.
- Keep successive Undo commands in order when the History panel has a pending jump.
- Add a reset button and progress indicators to the scene tools. Use compact disclosures for viewpoint gaps and calibration.
- Place and edit multiple scene lights. Include sky in depth blur.
- Move Smart Mockup artwork directly on the canvas, resize and distort it with corner handles, or use the rotation handle.
- Download local models on demand from Settings or first-run setup. Download the MoGe-2 ONNX export from the official Hugging Face repository and preserve compatible models during Windows Studio updates. Fetch API catalogs only on request.

## [1.3.0-preview.4.studio.17.24] - 2026-12-04

- Import files from Windows Explorer by dropping them on the canvas or opening an empty workspace. A drop over a document tab places the image in that document.
- Add editable distance fog, scene lighting and depth blur with local depth analysis.
- Fit Smart Mockup artwork to a photo, or choose a plane, connected faces, a cylinder or fabric. Hold Ctrl to adjust placement handles.
- Change the viewpoint with depth-based camera controls. Restore the full transformed frame using a configured image-editing model and apply it as a separate layer.
- Reduce rendering and brush-preview work in complex documents and use rounded rectangular controls on the new scene panels.

## [1.3.0-preview.4.studio.17.23] - 2026-11-29

- Keep light and dark tones ordered in Camera Raw and retain highlight detail while adjusting Exposure. Weight Auto White Balance by opacity and show Custom after a manual change.
- Respect selections and preceding Smart Filters in the Camera Raw thumbnail. Keep adjustment previews updating during a drag and show the applied input limits in Levels.
- Render continuous Motion Blur trails at short and long distances. Keep foreground transparency locked and preserve opaque edges when a blur covers the whole canvas.
- Save neutral settings when editing existing Smart Filters. Clarify the Lens Correction direction in both filter dialogs.
- Drag a selected Auto Layout child into Resources to save an editable copy and preserve its position and order.

## [1.3.0-preview.4.studio.17.22] - 2026-11-29

- Reduce CPU rendering time for complex compositions, including Blend If, masked adjustments, and stacks with many layer effects. Update only affected areas during and after brush strokes.
- Preview Camera Raw, Gaussian Blur, and Motion Blur while moving their sliders. Apply Motion Blur faster at full resolution and reduce the wait when applying Liquify.
- Make Warp with a linked mask and Liquify more responsive while dragging. Use the final pointer position when releasing a Liquify stroke or a filter slider.
- Drag a selected object from the canvas into Resources to save an editable copy. The original stays where it was.
- Start each corner or side drag in the mode selected by Ctrl. A plain drag scales the entire shape, including any existing distortion.
- Run a series of card variants with `--batch-cards`. Each variant produces an editable CMPS and a PNG, and interrupted runs resume from verified results.
- Write PNG exports with fewer memory allocations while preserving pixels, color profiles, and resolution metadata.

## [1.3.0-preview.4.studio.17.21] - 2026-11-28

- Move starts as the default tool. Hover shows what the next click or drag will pick up. Double-click to enter groups and Auto Layout containers, press Esc to step out, and use Ctrl or Shift for direct or multiple selection.
- Align selected layers to their shared bounds by default. Click an already selected layer to make it the reference, indicated by an outline. Canvas alignment remains available.
- Horizontal text selection frames follow font and line metrics. Existing text stays in place and keeps its line breaks. Unselected text and groups no longer show guide frames.
- Retouching remembers its own visible-layer sampling setting separately from selection tools. Healing Brush starts at 100% hardness, and brush size now goes up to 1000 px.
- The AI panel lists configured models for the selected operation and links to model settings when none are available. The Run button shows progress and the result in place, and its adjacent menu starts two or three variants.
- Drag layers into the resource library to save them, and drag resources onto the canvas to place them at the pointer. Reorder, group, ungroup and collapse resources in the library. The folder button sits next to search.

## [1.3.0-preview.4.studio.17.20] - 2026-11-27

- GPT Image 2.5 and 2.6 through ComfyUI receive a crop with surrounding context for Generative Fill, like Nano Banana. Composa applies the selection locally when inserting the result.
- Holding Alt with the Brush immediately shows the eyedropper cursor, even when the pointer is stationary.
- Ctrl-click a layer thumbnail to load its opacity as a selection, including the layer transform.

## [1.3.0-preview.4.studio.17.19] - 2026-11-27

- Combine numbered AI regions with selections in Generative Fill, including selections with several disconnected areas. Region coordinates follow the input crop and padding used by the model.
- Press Delete to remove the selected AI region. Click outside a region prompt to save it and continue with the next action.
- Keep prompt drafts and attached reference images in their own document. Prompt drafts also stay separate by operation. Keep the selected AI model when switching documents.
- Drop images on the document tab strip to open them as documents, or drop on a specific tab to add them as layers.
- Disable Assistant in the toolbar and menu.

## [1.3.0-preview.4.studio.17.18] - 2026-11-27

- Draw nested AI regions. Select and move a region by its numbered badge, resize it with its corner handles, and double-click the badge to edit its prompt.
- Refresh region overlays immediately, use a closed tool icon and rounded badges, and give each region a distinct color. Hide or show all frames without changing the prompts used for generation, and delete all regions in one undoable edit.
- Make visual-region prompts explicitly tell models to remove colored lines and region numbers from the output.

## [1.3.0-preview.4.studio.17.17] - 2026-11-26

- Draw numbered AI regions on the canvas and give each one its own prompt. Double-click a prompt in the docked or floating generation panel to edit it. Regions support undo and are saved in CMPS projects.
- Choose how each model receives regions in Settings → Models. FLUX 3 Image Klein defaults to coordinates. Qwen Image 2.1 Turbo defaults to colored outlines on the source image, leaving reference slots available.

## [1.3.0-preview.4.studio.17.16] - 2026-11-26

- Show Windows update failures and retry a previously requested installation once from the local package at the next launch.
- Route paste to AI references after interacting with the AI panel. Hide the empty prompt hint while the panel is active.
- Expand parent groups and reveal the selected layer in the Layers panel.
- Drag circular controls to round straight joins on editable vector paths. Save each corner radius with the project.
- Hold Shift while dragging vector nodes, segments or Bézier handles to constrain them to a horizontal or vertical axis.

## [1.3.0-preview.4.studio.17.15] - 2026-11-26

- Keep vector strokes visible while dragging nodes. Fix cap changes, marker alignment and stroke controls. Match hollow markers and open arrow strokes to the line width at the endpoint. Reset the Pen mode when switching tools and update the scissors icon.
- Keep the Free Transform image and frame aligned during interactive distortion and prevent folded previews.
- Show one AI progress label and use the packaged AI and Assistant icons. Apply the selected image size to direct GPT image requests on supported models.

## [1.3.0-preview.4.studio.17.14] - 2026-11-26

- Reduce latency when painting or panning large canvases, and improve interactive Warp and Liquify previews.
- Update FLUX 3 Image Klein and add Krea 2 Turbo, Z-Image and Z-Image Turbo workflows with model-specific prompt enhancement. Preserve source colors around masked AI edits.
- Make the AI operation menus consistent across panels and update the Run icon. Keep pasted content visible, let layers move outside the canvas, and fix centered scaling and reflected perspective corners in Free Transform.
- Edit vector stroke width, alignment, dashes, caps and joins in Properties. Use the Pen tool to bend or split segments and edit path nodes.
- Send a flattened Photoshop image as one layer with `Send-to-Composa.jsx`, or use `Send-layers-to-Composa.jsx` to preserve editable layers.

## [1.3.0-preview.4.studio.17.13] - 2026-11-25

- Reduce latency in menus, brush strokes, selection moves, and canvas rendering. Show supported GPU features in Performance settings.
- Set the amount of surrounding context used for AI edits from Generations settings. Open those settings from either AI panel, and keep scene edits in the panel under the selection when it is active.
- Keep a compact Add Reference Image button in the AI toolbar. The row below shows the added images.
- Choose outline or filled interface icons in Editor settings. Outline is the default, and the choice is saved across launches.

## [1.3.0-preview.4.studio.17.12] - 2026-11-25

- Use model-specific prompt enhancement for image generation and editing, including the number of reference images.
- Scroll document tabs, see canvas size and PPI in Document Info, and find Freehand and Polygonal Lasso in their own tool group. Show a crossed-out eye for layers hidden by their parent groups.
- Drag layers into the AI panel as image references and insert numbered references in prompts.
- Keep submitted AI jobs running while editing. When the document changes, add finished variants as new layers or groups while preserving the current edit.
- Open the bundled Photoshop exchange folder from Scripts to find Send-to-Composa.jsx after a Windows Studio update.

## [1.3.0-preview.4.studio.17.11] - 2026-11-25

- Distort a raster layer or independent mask by dragging an edge in Free Transform, and copy and paste multiple layers as an editable batch.
- Send layered PSD snapshots from Photoshop to Composa with the bundled Windows script and helper.
- Preserve source samples and the returned matte when using BiRefNet through ComfyUI. Improve local SAM selection of details and exterior-connected gaps between fine strands.
- Match subject patches for Harmonize and estimate color transfer separately from exposure.
- Run Codex CLI image operations through a ComfyUI server running AVS Prompt Helper 0.4.3.
- Edit vertical text and text on a path, adjust the path start on the canvas, and improve PSD interchange for supported type layers.
- Reduce cursor and styled brush dab latency, including wide brush outlines and sustained strokes.

## [1.3.0-preview.4.studio.17.10] - 2026-11-24

- Import Photoshop text on a path as editable text. Create new text from a shape or curve with Text on a Path. CMPS stores the curve and text for further editing. PSD export rasterizes text on a path and reports the conversion.
- Preserve clipping masks based on groups, supported gradient overlays, and mixed text styles with explicit line spacing in PSD imports. Opening the merged appearance distinguishes image transparency from stored alpha channels.
- Preserve Photoshop text placement, vector paths, dashed strokes and angular stroke gradients. Improve the Photoshop handoff when sending images and layers to an existing session.
- Clear the selection after applying it as a layer mask. One Undo restores the prior mask and selection. Snap the edges of scaled layers to the canvas or layout, and edit the brush or eraser tip inside its preset menu.
- Make repeated visibility changes and tool switches more responsive on multilayer documents. Speed up Move layer picking, defer thumbnail refresh while painting, and redraw dense selection outlines without simplifying their contours.
- Preserve source colors under generated masks, improve masked image-edit alignment and Harmonize shadows, and keep Generative Fill available from the selection controls.
- Write Photoshop-compatible blend records for folder sections and the merged appearance layer.

## [1.3.0-preview.4.studio.17.9] - 2026-11-24

- Use Operations to choose a default model and connection for each image operation. The editor groups compatible models by connection and lets you try another model for the current session. Existing connection and workflow assignments carry over.
- Use Model files to bind supported ComfyUI workflows to the files installed on the selected server. Both built-in and saved workflows use the chosen weights. SeedVR2 has one profile with a choice of compatible weights, including 3B and 7B.
- Configure the prompt enhancer independently. Connections reads available models and reasoning levels from Codex CLI. Image operations can use their own Codex language model and reasoning level to run GPT Image 2.
- Choose installed upscaling and background removal weights from the ComfyUI catalog. Mark an image API model as an upscaler to use it in Upscale. The editor shows API prices in the provider's currency when available.
- Use FLUX 3 Image Klein to replace backgrounds, harmonize, match the scene, and relight.
- Prepare a shared image and mask frame for masked Generative Expand. Remove technical padding before insertion and preserve the original pixels outside the blend margin.
- Keep adjacent tools clickable while their tooltips are open. Give the bottom tool strip its own scrollbar row and cover canvas position and zoom during menu hover with regression tests.
- Open Harmonize, Change Background, and Match to Scene in the shared generation panel. Keep individual AI prompt drafts for the current session. Remember the welcome dialog across updates.

## [1.3.0-preview.4.studio.17.8] - 2026-11-23

- Import, edit, duplicate, and assign ComfyUI API workflows in Settings. Saved workflows retain graph values unless the corresponding inputs are explicitly bound to Composa. Built-in workflow edits can be reset to the factory version.
- Show the FLUX 2 Image Klein 9B model name for both supported spellings of its checkpoint filename.
- Speed up wide brush strokes, sharp pointer movements, and long strokes on large canvases. Preserve intermediate pointer positions and pressure while updating affected areas together.
- Offer one installer and one portable archive for each Windows architecture, with incremental updates for both.

## [1.3.0-preview.4.studio.17.7] - 2026-11-23

- Build editable Auto Layout groups with horizontal or vertical flow, padding, spacing and alignment. Move a whole group on the canvas or reorder its children.
- Save, reuse and delete named text and appearance styles. Find installed fonts by typing their names or scrolling the font list.
- Save reusable elements to the Resources library and insert them into another project with their styles and Auto Layout settings.
- Open Resources from the Window menu. Dock panels side by side or combine them into tabs.
- On the first launch of each version, choose an interface theme, a workspace layout and whether the AI panel sits at the side or under the selection. These choices are also available in Preferences → Editor. Supported GPU acceleration is enabled by default, with CPU fallback.
- The Scripts menu automatically discovers JavaScript files in the user library and the installation's script folders at startup.

## [1.3.0-preview.4.studio.17.6] - 2026-11-22

- Preferences → Editor offers optional OpenCL acceleration for eligible raster compositing at 100% zoom, wide brush strokes, shadow and glow blur, and large RGB16 blur filters. Composa uses the CPU for unsupported operations and when the GPU is unavailable.
- Snap to Layout Grid works when resizing or warping a layer, dragging vector nodes, and resizing a text box. Columns, rows, and square grids each have an opacity setting saved in the CMPS project.
- New Canvas offers White, Black, Transparent, and Choose Color. The live preview uses the interface font for dimensions and a plain background. Active controls use a fill, and unavailable Warp and rotation controls appear dimmed.

## [1.3.0-preview.4.studio.17.5] - 2026-11-22

- Ctrl+N opens a redesigned New Canvas dialog with a live preview, built-in, recent and saved presets, and a button to swap width and height. Press Enter to create the canvas.
- Set safe margins, bleed, columns, rows and a square grid when creating a document. The same editor appears in Properties when no layer is selected. The project stores the grid geometry, with independent controls for visibility and snapping. Guides stay out of exports.
- Choose RGB or CMYK when creating a document or from canvas Properties. The CMYK option prepares separated TIFF output while editing uses an RGB preview.

## [1.3.0-preview.4.studio.17.4] - 2026-11-22

- Painting pixels and masks on large layers with effects is more responsive at Fit and 100% zoom. The canvas redraws the affected region and reuses the rendered effect when the stroke ends.
- Closing projects releases their display caches and raster references. Large CMPS image entries use temporary buffers that are freed after decoding, reducing memory retained after closing RGB16 and RGB8 projects.

## [1.3.0-preview.4.studio.17.3] - 2026-11-21

- Local Object Selection can confirm an object inside a loose box by comparing a narrower box and a point on the same image embedding.
- Clicking a thin calligraphic stroke can preserve its counters. Wide lettering boxes can recover visible strokes and keep photographs clipped inside letters.
- Automatic matting uses nearby foreground and background samples to reopen gaps between strands on mixed backgrounds. Full-image selection can recover a central subject when its first prediction is a strip of backdrop.

## [1.3.0-preview.4.studio.17.2] - 2026-11-21

- Automatic local Object Selection and ViTMatte use DirectML on supported Windows GPUs by default. Settings → Editor can switch to CPU. A failed GPU session retries the operation on CPU.
- Includes the lettering preview for occluded strokes, photographs clipped into type and disconnected letters.

## [1.3.0-preview.4.lettering.1] - 2026-11-21

- In Automatic local Object Selection, a box around display lettering can separate visible strokes from an overlapping subject, preserve counters and disconnected letters, and retain photographs clipped into type.

## [1.3.0-preview.4.studio.17.1] - 2026-11-21

- Dragging a layer updates its position immediately and refreshes transform fields at display cadence. Fast drags use the pointer position at release.
- After Ctrl+T, drag anywhere inside the selected transform frame, including transparent areas over another layer.

## [1.3.0-preview.4.studio.17] - 2026-11-21

- Dock and rearrange workspace panels, place the toolbar along the bottom, and edit the selected object in Properties. Settings now includes neutral dark and light themes and an immediately switchable Russian interface.
- Preview fonts on the canvas, search by name, and format a selected text range. Typography controls include character, line and paragraph spacing.
- Edit rectangle corners, polygons and stars on the canvas. Brush and eraser presets include hard and soft tips. The brush toolbar places flow before opacity and groups the pressure and outline controls under Dynamics.
- Automatic object selection reduces geometric fringes around fine fur and hair when the cutout is composited over a new background.

## [1.3.0-preview.4.studio.16.7] - 2026-11-20

- Box selection follows lettering on shaded and textured backgrounds and preserves holes in separated objects. Loosely framed repeated details are checked against the predicted shape of the whole subject.
- Box selection can separate caption strokes from a sign or photographic background when the object model merges the lettering. The correction follows inclined lines and retains the spaces inside letters.
- Local object selection checks competing masks when a click lands on part of an object. Box selection recovers opaque interiors that edge refinement can lose on small fruit slices and rows of objects.
- The [object selection study](docs/object-selection-study.md) records the algorithm, test gestures, measured results and known failures.

## [1.3.0-preview.4.studio.16] - 2026-11-20

- Shape tools can edit the selected vector's points and segments directly. Drag away from the contour to draw another shape.
- Remove Object and Generative Expand start directly from the generation panel and both AI menus. With no selection, Remove Object activates the removal brush.
- Local object selection preserves holes and separate colors in display graphics and detects tightly framed groups of similar details. Empty detections preserve the previous selection and report how to retry.

## [1.3.0-preview.4.studio.15] - 2026-11-20

- The Pen tool shows editable anchors immediately on the selected vector layer. A live shape becomes a path on the first point or segment edit, and Undo restores the original shape.

## [1.3.0-preview.4.studio.14] - 2026-11-20

- Vector fills and strokes have independent solid, linear and radial paints. The toolbar shows editable HEX, opacity and visibility eyes. The color editor includes working RGB and calculated CMYK channels and draggable gradient stops.
- The Pen tool can bend or cut segments, split a curve at the pointer and remove an anchor with a fitted replacement curve. Alt over the final anchor preserves the incoming curve and continues straight.
- Edit points converts geometric shape layers to editable paths and supports Undo.

## [1.3.0-preview.4.studio.13] - 2026-11-19

- Windows portable builds reconstruct the initial incremental-update cache from installed files at update time.
- Generation shows preparation, upload, queue position and live sampler progress. Image preparation and PNG encoding run on a background thread.
- Added local FLUX 3 Image Klein and Comfy API Seedream 5.5 for generation, image edits and masked operations. Each model has separate editing and generation prompt instructions.

## [1.3.0-preview.4.studio.12] - 2026-11-19

- Click the operation name or arrow in the generation panel to switch tasks. The compact model field shows its estimated ComfyUI credits alongside Run. Hover over 2 or 3 for the total estimate.
- Windows Studio installations can download incremental updates from Help > Check for Updates and restart after saving their documents.

- Run launches one result. The adjacent 2 and 3 buttons immediately launch that many variants. The model stays selected after generation. Run and the prompt enhancer pulse while working.
- Masked Qwen edits retain the original object as visual input. Composa can collect a finished job from server history when its final progress event is missing.
- The generation panel collapses on a double-click in empty space. Reference previews open over the canvas with a corner close button. Dock dividers separate stacked panels.
- The brush cursor updates independently of the canvas while hovering. Image model preferences show supported operations, and Object Selection has its own model picker in the tool options.
- Prompt enhancement has separate instructions for generating and editing images. Server model discovery supplies the supported reasoning levels.

- Layers now realizes the visible part of the stack plus a small scroll buffer. Layer edits, search and undo reconcile the list by layer ID, retaining unchanged rows and thumbnails. The layer tree lookup and Channels preview also do less work on the UI thread.

- The editor reuses unchanged History rows and document tabs. Layer context menus build their commands on opening. Large AI selections use faster alpha contour and mask processing, and panning reuses the selection bounds.

- Shared control styles use neutral surfaces for fields and expandable sections. Layers and History use inset selection highlights. The Layers header aligns blend mode, opacity and search filters and places Clear inside the search field.

- The floating selection panel and generation dialogs place the prompt above one toolbar. It groups the model, references and edit tools on the left and Run and variant count on the right. The floating menu lists generation operations.
- Preferences can find model, connection and editor controls. Per-operation readiness identifies missing files and nodes. Model assignments and generation presets follow the selected model across workflow routes.
- Move properties include shape appearance and geometry. The active mask thumbnail has a distinct outline.

- The selection panel keeps the prompt, image model and Run together. Reference thumbnails appear when an image is attached. Generated variants have thumbnail previews and a hold-to-compare control.
- Image model choices show the configured checkpoint or partner model. The panel remembers the chosen model for the operation. Preferences brings together connection settings, image models, the prompt enhancer and editor options.
- Generation settings can save named presets for each model and operation. Generation settings are available in image model preferences.
- The Move tool has an expandable numeric inspector. Side panels can be grouped into tabs, recent files have previews, and Camera Raw offers a larger image preview with before comparison and per-group reset.

## [1.3.0-preview.4.studio.11] - 2026-11-19

- Automatic object selection handles clicks, drawn boxes and rough selections. Hair and fur use local matting and foreground colour recovery when copying or making a masked raster cutout.
- Improved selection inside small photographs on coloured backdrops, including a subject next to another thumbnail.
- Studio also includes the retouch tool grouping, content-aware fill and editable generative fill context updates since Studio 10.

## [1.3.0-preview.4] - 2026-11-18

- Closing a document after Save keeps any edits made during the write. Autosave retries after storage errors. Recovery lets you restore, postpone or delete selected copies.
- Opening an existing project focuses its tab. Save checks for conflicting tabs and external changes. The PSD conversion dialog can export a copy while keeping the editable project open.
- New Canvas and Image Size show physical dimensions. PNG, JPEG and TIFF preserve print resolution on export and reopen.
- Image import, export and filter previews run in the background. JPEG previews reuse the export snapshot. Export can be cancelled before the destination is replaced.
- Selecting layers updates the affected rows. Compact windows have scrollable dock panels, collapsible layer search and a More menu for tool options.
- ComfyUI settings validate before closing. Prompt enhancement shows elapsed time and supports cancellation. Preferences have an atomic backup, and local assistant connections bypass the system proxy.

## [1.3.0-preview.3] - 2026-11-18

- The floating selection panel and image generation dialogs share prompt enhancement, pixel alignment and generation settings icons. Use **Run** for one result, or select **2** or **3** before running. **Remove Object** is in the selection panel’s overflow menu.
- The workflow picker distinguishes local models from models that use Comfy credits. Added **GPT Image 2.6 Sunburst** and local **Qwen Image 2.1 Turbo** workflows.
- Prompt enhancement supports Comfy credits, an OpenAI-compatible endpoint and CLI providers on the ComfyUI server. The default is GPT-6 Luna with workflow-specific instructions. On Windows, saved API keys belong to the current user in Credential Manager.
- Pixel alignment is available for masked and full-image edits. Selection placement and masked Qwen conditioning have been updated. Scene edits include improvements to lighting and contact shadows.

## [1.3.0-preview.2] - 2026-10-22 · TEST

### Added

- Local Object Selection has a remembered **Precise edges** option: EfficientSAM identifies the object and the already bundled ViTMatte refines the boundary automatically, including soft alpha. Point, rectangle and Select Subject results support selection modes and one Undo step. Cancellation or changed source/layer/tab discards both stages. No new model weights are included.

### Fixed

- Harmonize explicitly requests a connected contact/cast shadow again, while respecting disabled shadows and Light Only. Original pixels and separate editable output are retained.
- Photoshop exchange hands PNG/PSD to the running Photoshop executable instead of synchronous COM Open. Actual Photoshop panel behavior still requires verification on the installed version.
- Layer name/tag search, kind filtering and reset share one compact row. Scene dialogs move secondary lighting/shadow/FLUX controls into Advanced; cancelling the main prompt discards nested Advanced drafts.

The previous archive increase is accounted for by the existing ViTMatte model for Select and Mask. This update reuses it. CPU performance and edge quality depend on the image; manual Select and Mask corrections remain available. See `docs/object-selection-models.md` and `docs/feedback-fixes.md`.

## [1.3.0-preview.1] - 2026-10-20 · TEST

### Fixed

- Change Background now segments the actual temporary foreground object after the model arranges the scene. Cleanup covers both its generated silhouette and the original PNG footprint, so a changed pose/size cannot leave a duplicate product behind the unchanged source. Disconnected neighboring objects remain context. Local SAM is verified before generation; unreliable isolation, cancellation or a failed second pass leaves the document untouched.
- PSD preserves synthetic bold/italic styles using the installed PostScript face identity, and the Type bar follows newly selected/created text layers.
- Release links and stable-update checks use this fork rather than the original upstream project. TEST previews remain manual downloads from the releases page.

### Added

- RGB16 working precision across editing, rendering, history and native projects; 16-bit PNG/TIFF/PSD interchange, retained ICC profiles, explicit Assign/Convert and display conversion. Automatic monitor ICC is available on Windows; custom display ICC is portable.
- Independent raster masks and transforms, Density/Feather, explicit Normal/Pass Through groups, Blend If and Fill; Smart Filter masks, ordering, opacity/blend; linked Smart Objects with revision/conflict checks.
- RGB/alpha channel editing, photographic Select and Mask with bundled ViTMatte/decontamination, retained Warp meshes and original-source Liquify with Freeze/Thaw/Reconstruct.
- Editable hue ranges, Channel Mixer presets, high precision High Pass and embedded 1D/3D Cube LUTs with explicit RGB space.
- Color-managed Navigator, command search, Canvas Only, layer search by name/tag/type and saved panel workspaces.

Native projects now use CMPS format 13; older builds cannot open newly saved projects. This TEST preview ships the completed stages. Artboards, Actions/batch, editable fill layers, Selective Color, soft proof and the rest of the broader Photoshop-replacement audit are deferred; this release does not claim Photoshop parity or universal AI scene quality. Validation and limits: `docs/rgb-implementation.md` and `docs/change-background-release-validation.md`.

## [1.2.1-preview.30] - 2026-10-15 · TEST

### Fixed

- Harmonize no longer thresholds shadow strength after averaging it with unchanged ground. Narrow, faint contact shadows and penumbrae retain their local darkening; neighborhood evidence still rejects alternating texture noise. The requested `integrate object into scene` prompt and the model workflow are unchanged.
- Photoshop exchange explicitly releases its document/application COM wrappers. The reverse Photoshop-to-Composa script restores dialog preferences before waiting for the helper, including when closing the temporary copy or restoring the original document fails. Neither direction changes Photoshop panels or workspace settings. The reported one-off panel freeze has not been reproduced in Photoshop.

Validation: failing-before/passing-after narrow-contact regression, existing shadow geometry/background-drift checks, re-extraction of the same saved photographic PNG/scene generations, and injected Photoshop-script export/cleanup failures. Full-suite results and practical limitations are recorded in `docs/scene-edit-validation.md` and `docs/photoshop-exchange.md`.

## [1.2.1-preview.29] - 2026-10-15 · TEST

### Fixed

- Local Harmonize uses the requested `integrate object into scene` instruction with one complete composited image. Automatic scene narration, second-background conditioning and generic workflow locks no longer expand that edit; negative conditioning text is empty. Explicit dialog guidance/manual angles remain available. Equal-size scene transfers avoid another cubic resampling pass.
- Shadow extraction compensates robust per-channel background color/contrast changes and filters signed differences before accepting coherent darkening. Texture movement is no longer rectified into a large dark layer. Regression checks retain known cast geometry/contact and reject texture-only and global-grade changes.
- Change Background cleanup uses the actual arranged scene, a direct foreground-removal instruction, an encoded image latent and a local padded-silhouette noise mask. It preserves neighboring-object context and avoids gray placeholder silhouettes, broad rectangular erasure and full-canvas noise. Both passes remain atomic; the original PNG is unchanged.
- SAM edge refinement commits object membership as a crisp selection instead of a feathered opacity ramp. Deleting selected pixels leaves no partially erased strip inside the selection. Explicit selection feathering and photographic matting tools remain separate.
- Image Edit and Generate Image keep independent prompt drafts after closing/cancelling their dialogs and after settings reload; inline generation also saves the accepted prompt.

Validation passed **510 Core + 605 headless App = 1,115** tests; thirteen opt-in tests skipped in that ordinary run. Separate photographic checks include same-input/seed prompt comparisons, workflow variants, raw/shadow/composite inspection, a product between a plant and cup, real person/background scenes, SAM segmentation and repeat generations. See `docs/scene-edit-validation.md` for evidence and remaining model limitations. This remains a TEST pre-release; prompt choice does not guarantee a physically accurate shadow.

## [1.2.1-preview.28] - 2026-10-15 · TEST

### Fixed

- Harmonize / subject Relight receive the complete composition and a separate complete-background lighting reference. Placement/support instructions distinguish the background's illumination from the source PNG; explicit Relight presets and manual angles retain priority.
- Repeated scene edits recover original source pixels at the current placement and exclude previous lighting/shadows. Legacy nested results are recovered where their source is available; hidden layers and variants remain excluded. Results are inserted beside their predecessors, with source and placement links retained in saved projects.
- Lighting gains reject contaminated boundary samples and extend reliable surface changes to the original contour, avoiding an unchanged bright rim. Shadow permission covers the canvas at default reach, recognizes slanted support and retains the connected soft penumbra instead of clipping it to a local floor region.
- Change Background removes object details from both reference conditioning and its encoded latent, then uses one complete generated empty plate. It no longer reapplies subject-shaped reconstruction residuals or joins a regenerated rectangle into a different-colored background. The original PNG remains a separate unchanged layer; both passes remain atomic.

Validation: **504 Core + 603 headless App = 1,107** tests passed; ten opt-in tests skipped in the ordinary run. Separate model checks used a photographic PNG shoe on a real forest path, mirrored lighting context, fractional placement, odd canvas dimensions, separate empty-plate inspection and three consecutive generations with byte-identical original scene/background inputs. Source pixels, alpha, protected pixels and Undo/Redo checked. Details and photographic limitations are recorded in `docs/scene-edit-validation.md`.

TEST pre-release. Generic model inference still does not guarantee physically accurate lighting/shadow shape or Photoshop parity; paid-provider image quality was not tested live.

## [1.2.1-preview.27] - 2026-10-13 · TEST

### Fixed

- Match to Scene / Relight use an actual VAE reconstruction baseline and normalized floating-point lighting gains. Codec blur/tone drift and background-contaminated low-alpha edges no longer define the subject's lighting map. Prompts use surface illumination instead of adding generic rim glow or guessing a physical light from the brightest pixel.
- Shadow extraction recovers ground change beneath antialiased PNG bases without squaring foreground coverage. Support geometry accounts for translucent product bases; significant cast components undergo bounded support registration, while unrelated darkening is rejected. Source PNG geometry/alpha remain unchanged.
- Change Background now sees the actual PNG through a protected foreground mask, arranges the environment around its scale and support, then removes the temporary object in a second masked model edit. The cleanup reference is the arranged scene, not approximate hole filling, and cleanup does not repeat object-placement instructions. Feathered cleanup and VAE compensation preserve the surrounding layout.
- Both background passes commit atomically; the dialog estimates both paid requests. Cancellation/failure or changed documents cannot apply a partial scene or submit subsequent generation requests against a stale document.

Validation: photographic PNG product on a real forest path, fractional placement, odd 1003 × 731 and aligned 1008 × 736 documents; compared original and SAM-cleaned cutouts, saved separate layers and checked contact, source pixels, alpha, protected background and Undo/Redo. Regression coverage includes codec-only changes, edge glow, translucent alpha contact, glass-product support, detached main shadow components and cleanup boundaries. See `docs/scene-edit-validation.md`.

Full validation passed 1,098 tests (496 Core, 602 headless App); ten opt-in tests were skipped in that ordinary run, with product model checks run separately.

TEST pre-release. Corrected contact does not establish physically calibrated shadow shape or Photoshop parity; difficult scenes and source matting still need visual review. Paid providers use simulated tests, without live paid image-quality validation.

## [1.2.1-preview.26] - 2026-10-13 · TEST

### Added

- Match to Scene / Harmonize uses full-scene FLUX editing from an encoded image latent at default denoise 0.8, PNG/selection/SAM subject masks, source-detail lighting transfer and a separate extracted contact/cast shadow. Offline editable tone/color curves remain an explicit mode.
- Relight offers nine practical lighting presets, subject or whole-image scope, strength, source-detail preservation and automatic/manual light direction with a bounded shadow area. Settings are remembered per workflow/task and available to scripts and the agent.
- Change Background creates a clean generated environment below a separate original-subject layer. PNG conditioning uses the actual backdrop without the subject; original PNG pixels and alpha remain intact.
- Packaged scene editing guide and photographic validation/research report, including remaining AI/editor gaps and model-quality limits.

### Fixed

- Scene operations preserve protected background pixels, reject incorrect result dimensions, use sequential variants and commit output/source visibility in one undo step. Cancellation, failure or a changed document cannot insert partial results.
- Shadow extraction converts linear-light darkening to encoded-RGB alpha, discounts background exposure drift and constrains connected shadows to the permitted floor/direction. No detected shadow is reported explicitly.
- Scene requests retain custom workflow instructions while omitting the generic default exposure/white-balance lock that contradicts relighting. Scripted scene edits work inside their enclosing undo transaction.

Validation: 1,091 automated tests passed (490 Core, 601 headless App); nine opt-in tests were skipped in the ordinary run. Photographic FLUX checks were run separately and are recorded in `docs/scene-edit-validation.md`. Real PNG/person scenes used sunset/daylight photographic backgrounds, soft studio, Neon/Golden Hour relighting and gray-studio background replacement; source bytes, alpha, protected pixels and Undo/Redo were checked.

This is an experimental TEST pre-release. Lighting presets and image-space shadow cues do not guarantee physically correct lighting or Photoshop parity. Paid providers use simulated contract tests; live paid-provider image quality was not evaluated. Model files are installed separately.

## [1.2.1-preview.25] - 2026-10-12 · TEST

### Added

- Built-in agent reads explicitly granted folders, opens images/projects, uses paged text/JSON input and prepares reusable Composa JavaScript or Photoshop JSX. Script syntax and supported Photoshop DOM patterns are checked before delivery; Composa scripts run in a bounded sandbox with rollback and one-step Undo.
- MCP tools `list_read_folders`, `list_files`, `read_file`, `get_script_api` and `execute_script`, sharing the same folder grants and editor commands as the built-in agent.
- Packaged Assistant setup guide with local PrismML/llama.cpp configuration, API mode, model/tool checks, portable server launchers and Vision setup. Vision sends actual canvas previews, attached images and the latest native render to compatible local/API models when enabled.

### Fixed

- Agent operation search, multi-step task continuity when opening a document, repeated-read detection and final document verification. Failed edits roll back instead of reporting success; generated scripts support the documented `doc` shortcut.
- Local server startup waits for an existing loading server, checks model/context compatibility, serializes startup and restarts only its own process when configuration changes. Diagnostics expose server failures; transport retry cannot repeat editor actions.
- Vision configuration participates in the model/tool connection test. Servers explicitly reporting no image support receive an actionable error; missing projector files are caught before launch. Portable launchers retain relative projector paths.

Validation: 1,073 automated tests passed (481 Core, 592 headless App); eight opt-in live-model tests were skipped. Covers the real MCP stdio bridge, native PNG render delivery, local/API image payloads, disabled Vision, server capabilities, folder boundaries and rollback/Undo/Redo. Earlier live Bonsai agent evaluations are documented in `docs/assistant-rework-report.md`.

This is an experimental TEST pre-release. Model/runtime/projector files are installed separately. Image understanding by a live Vision model and scripts inside an installed Photoshop were not validated for this release; JSX checks use a limited DOM fixture.

## [1.2.1-preview.24] - 2026-10-08 · TEST

### Fixed

- Release packages contain only the two SAM Quality ONNX files. MobileSAM, EfficientSAM Ti, U²-Net and MODNet weights are excluded from every Windows/Linux publish; packaging rejects unexpected ONNX files. Default model fetching downloads only SAM Quality; legacy development fixtures remain available through `--all`. This removes 116,486,355 bytes of unpacked weights. Internal legacy subject commands fall back to SAM Quality when their previous weights are absent.
- Match to Scene measures the visible masked/transformed subject and nearby scene, using robust luminance and neutral-mid-tone color estimates. Two editable clipped Curves layers preserve texture, black/white endpoints and source pixels in one undo step. Background detail no longer becomes added noise or blur; selections limit the correction and saturated materials cannot supply a false white balance cast.
- ComfyUI connections accept null CPU device indices and memory fields, allowing partner API nodes to work without a GPU device entry.

### Added

- Nano Banana 2 / Gemini 3.1 Flash Image through the official built-in GeminiNanoBanana2V2 workflow, alongside GPT. Supports generation, image editing, fill, removal, expansion, background replacement, harmonization and relighting, with 1K/2K/4K output and ordered references. Technical aspect padding is removed before restoring image placement; masks remain local and legacy selection/edge controls do not affect generation.
- Separate sequential API variants reuse uploads, report server pricing/usage, and insert together in one undo step. Missing keys, unsupported models/resolutions, excessive references, cancellation and errors do not create partial edits. GPT and Nano Banana retain independent quality/resolution preferences.

Validation: 1,043 automated tests passed (481 core, 562 headless app), including real ComfyUI schema discovery, visual before/after Match to Scene checks and SAM Quality fallback with MODNet absent. The official ComfyUI validator accepted nine offline Nano Banana workflows covering 1K/2K/4K with 0/1/14 references. A clean Windows publish contained exactly the two verified SAM Quality files.

This is an experimental TEST pre-release. No paid Nano Banana provider generation was executed during validation. Local Match to Scene corrects tone/color; it does not synthesize missing shadows or alter light direction. Nano Banana requires a compatible current ComfyUI and a Comfy.org API key.

## [1.2.1-preview.23] - 2026-10-08 · TEST

### Changed

- Object Selection offers only local SAM Quality and installed BiRefNet variants from ComfyUI. Removed choices in saved preferences migrate to SAM Quality.
- Original size enlarges generation inputs smaller than 1 MP uniformly to at least 1 MP. For selected edits this means the automatic context crop, with the conditioning mask scaled identically; results return to the original document coordinates. Inputs at or above 1 MP keep their dimensions, apart from existing model padding. Explicit megapixel/long-side choices and selection/upscale inference remain independent.
- FLUX conditioning and seamless finishing return to preview.21. Preview.22's broad constant-background reconstruction and default expansion-prompt recognition are reverted. Generation continues to ignore legacy selection grow/blend/blur/context controls.
- SeedVR2 uses the official native ComfyUI workflow on the whole image in one request: one Euler/simple step, CFG 1, VAE tiles 512 px with 128 px overlap, and no color correction. Composa's external tiles and custom-node variant are removed. The template defaults to 7B INT8 and the official SeedVR2 VAE; previously selected native model files are preserved per server. The legacy seedvr2 identifier routes to the native workflow.
- SeedVR2 alpha is passed directly from LoadImage to JoinImageWithAlpha, removing an extra inversion. Errors and cancellation leave the document unchanged.

Validation: 1,018 automated tests passed (476 core, 542 headless app), including an actual whole-image SeedVR2 3B FP16 ×4 run on Intel Arc B580, alpha and undo/redo. The GPU request completed in 18.73 seconds. Tests cover the 1 MP floor, larger original contexts, explicit sizes, API rounding, model preferences and failed/cancelled upscale without partial edits.

This is an experimental TEST pre-release. SeedVR2 requires current built-in ComfyUI nodes and compatible installed models. Model memory is managed by ComfyUI; higher resolution does not guarantee artifact-free FLUX output.

## [1.2.1-preview.22] - 2026-10-08 · TEST

### Fixed

- Windows image exchange and MCP channels include the current Windows user SID, avoiding the machine-wide pipe collision between different RDP users. Protected ACLs grant only that SID access, deny network connections and identify the owner to clients. Exchange.ps1 derives the same name; Photoshop detection and activation stay within the current Windows session. Neither application needs elevation.
- Generate Image retains its prompt across dialog openings and settings reloads, including a cancelled draft.
- Curves keeps the selected control point, exposes Input/Output values, supports arrow-key adjustment (Shift: ten units), Ctrl-click/Delete removal and visible endpoint handles. Existing spline interpolation and pointer grab offsets are retained.
- Automatic FLUX expansion recognizes the default continuation prompt. Verified constant backgrounds with low-contrast model noise/tint drift are reconstructed during removal/automatic expansion; ordinary prompted fills and textured backgrounds retain synthesized content.
- Crop's **Generative expand** button is on the right, beside AI. Pen uses a nib icon; Alt-click toggles corner/smooth points and Alt-drag creates paired handles, with undo support.
- Ctrl+T preserves a selected group while moving/resizing its contents instead of auto-selecting the clicked child.

### Added

- Upscale selects actual model filenames reported by the connected ComfyUI server, with compatible native/custom SeedVR2 routing. Models on ComfyUI includes separate SeedVR2 DiT/VAE choices; incompatible FLUX files are filtered out.
- **Send-layers-to-Photoshop.js** exports a layered PSD copy including groups and supported masks, text, vectors and effects. Unsupported live content retains its compatibility appearance and conversions are reported. The existing merged PNG exchange is retained; exporting does not alter the original saved path or history.
- Documented Windows Server/RDP validation steps in `docs/photoshop-exchange.md`.

Validation: 1,008 automated tests passed (472 core, 536 headless app). Checks include protected pipe ACLs, parallel SID-specific names, two-way messages, the actual Windows PowerShell helper, layered PSD groups, UI gestures, model routing and replay of recorded FLUX GPU output. Windows Server with simultaneous different RDP users and live Photoshop COM/ExtendScript remain unverified: the local test machine is Windows 11 Home without Photoshop.

This is an experimental TEST pre-release. Update Exchange.ps1 together with Composa; a shared COMPOSA_EXCHANGE_PIPE override defeats SID isolation. Automatic FLUX correction is conservative and does not guarantee artifact-free generation for every scene/model.

## [1.2.1-preview.21] - 2026-10-08 · TEST

### Fixed

- FLUX removal and expansion use clean color continuation for reference and inpaint conditioning, rather than encoding a black patch as an independent reference. Thin selections receive enough surrounding context; ordinary selected generation retains its established context behavior. Generated output keeps automatic insertion coverage and exact source pixels outside its support.
- Narrow automatic expansions of a verified uniform background continue its tone without retaining hallucinated details. Textured surroundings, large expansions and ordinary prompted fills retain model synthesis.
- Crop options again expose Gen Expand. Vector anchors and handles are edited while Ctrl is held; double-click closes the current path without adding a duplicate anchor.
- Photoshop exchange uses the local image pipe directly, avoiding a second editor process. Receiving applications are restored and activated; exports still use the whole visible merged image. Send to Photoshop remains in Scripts and is removed from File.

### Added

- SeedVR2 upscale workflows for native ComfyUI nodes and ComfyUI-SeedVR2_VideoUpscaler. Output tiles, overlap, VAE tiling and compatible devices are automatic. Available VRAM controls tile size; out-of-memory retries use smaller tiles, and cancellation leaves the document unchanged. Models and custom nodes must already be installed in ComfyUI.
- Native SeedVR2 automatically uses AdaIN color correction on Intel XPU to avoid the histogram-sorting driver failure found during live validation; other devices retain Lab correction. Native 3B FP16 ×4 was checked on Intel Arc B580 with overlapping tiles, alpha preservation and undo/redo.
- SeedVR2 setup and primary-source research in `docs/seedvr2-upscale.md`, included in Windows packages.

Validation: 1,000 automated tests passed (471 core, 529 headless app). The actual Windows PowerShell helper exchanged merged images with the test editor and restored its minimized window. Opt-in FLUX GPU checks and replay of recorded model output cover thin expansion, insertion support and undo/redo.

This is an experimental TEST pre-release. Automatic tiling cannot guarantee that every model fits every GPU. Live Photoshop COM/ExtendScript exchange remains unverified because Photoshop is unavailable on the test machine.

## [1.2.1-preview.20] - 2026-10-07 · TEST

### Changed

- EfficientSAM S is the default local object-selection model; MobileSAM and EfficientSAM Ti remain available as faster alternatives. Legacy SAM preferences migrate once. MobileSAM reconstructs its mask from logits with the actual image geometry instead of stretching the exporter's fixed crop; all local SAM models reconstruct before thresholding and refine boundaries against image detail.
- Spot Healing prefers a coherent clean donor with structural matching and boundary adaptation. Excluded damage cannot contaminate the correction tone. Sample All Layers supports healing onto an empty retouch layer while preserving source layers and undo.
- Alignment controls are separated from the reference selector and flip controls, with filled alignment/distribution icons. Tool-folder choices survive document changes, closing all tabs and restarting the application.

### Fixed

- Photoshop exchange has a dedicated local image bridge that works without enabling general AI control and stays connected when window closing is cancelled. Export uses the complete visible composite, independently of the selection.
- Windows packages include ordinary `.js` entry points as well as the Photoshop `.jsx` script. Photoshop sends a merged duplicate, restoring the original document and dialog settings even when exchange fails. Composa offers File > Send Image to Photoshop and a compatible automation script.

### Added

- Comparative research on Photoshop healing, PatchMatch, exemplar inpainting, diffusion/PDE filling and modern learned alternatives: `docs/spot-healing-research.md`, included in Windows packages.

Validation: 983 automated tests passed (468 core, 515 headless app). Real bundled SAM models and retouching were also checked on a local photo, including source preservation and undo/redo. The actual Windows PowerShell helper exchanged images with the running test editor. Photoshop scripting contracts were checked with a simulated host; live Photoshop COM/ExtendScript exchange remains unverified because Photoshop is unavailable on this machine. This is an experimental TEST pre-release.

## [1.2.1-preview.19] - 2026-10-07 · TEST

### Changed

- Masked FLUX and GPT edits automatically choose context, conditioning overlap and insertion coverage. Manual grow, blend, blur, context and color-match controls are removed; saved legacy values and script overrides are ignored.
- Generation uses the selection contour at full strength, independently of selection-tool opacity and feather. The current selection remains unchanged; a preserved background subject retains its separate original cutout matte.
- Generated pixels receive conservative local registration and a screened regional color correction before one editable layer mask is applied. Nearly uniform backgrounds receive an additional small neutral tone-drift correction; Relight, Harmonize and background replacement preserve independent interior color. Pixels outside the finite insertion support are restored exactly.
- Runtime FLUX graphs use stock nodes regardless of whether Pixaroma is installed. CPU result finishing runs away from the editor thread.
- Expansion context includes partially transparent pixels even when the canvas contains no completely empty pixels.

### Added

- Research comparing Photoshop/Firefly, the supplied Pixaroma workflow, Krita AI Diffusion, FLUX.2 Klein in Diffusers, and gradient/regional harmonization methods: `docs/automatic-seams-research.md`, included in Windows downloads.

This is an experimental TEST pre-release. Automatic seam treatment cannot repair arbitrary model hallucinations or large geometric changes. Paid GPT generation and Photoshop's closed internals are not part of live validation.

Validation: 966 automated tests (458 core, 508 headless app), plus opt-in runs on Intel Arc B580 with FLUX.2 Klein 9B and full FLUX VAE. Six photo-edit scenarios checked output support and undo/redo. Live stock-node checks covered image/mask alignment and tiny low-opacity selections; the uniform-background tone drift improved from 187.85 to 199.78 against a source level of 200.

## [1.2.1-preview.18] - 2026-10-07

### Fixed

- Local MobileSAM and EfficientSAM selection masks survive inference cleanup, rendering, undo and redo instead of leaving the document with a disposed bitmap.
- FLUX uses the reference-latent and inpaint-conditioning chain from the supplied Klein workflow, with native Euler/simple sampling. Mask blur follows nearest-neighbour resizing in model pixels; final coverage has an opaque core and an outward seam. Technical padding is removed before result resampling, preventing edge contamination. Runtime graphs use stock nodes without requiring Pixaroma.
- FLUX MP sizes describe the complete request including context. Explicit pixel sizes use the longest side, with preserved proportions and shared image/mask geometry.
- The floating selection panel can collapse and stays collapsed across selections, documents and relaunches until reopened. Alignment has spacing and adjacent horizontal/vertical flip buttons; color swatches sit directly below the tools. Object Selection and Selection Brush expose Contract alongside Expand and Feather.

### Changed

- Content-Aware Fill has a larger resizable workspace, direct pixel display and an optional reduced-resolution fast preview. Accepting computes the final fill at full resolution.
- Curves retain the pointer's grab offset, allow horizontal endpoint movement and use a natural cubic spline. Existing curve points remain readable; their interpolated appearance can differ from earlier builds.
- Healing Brush has its own brush-and-cross icon in the toolbar and history. Healing Brush and Patch remain separate tools because their interactions differ.

### Added

- Experimental Windows scripts exchange flattened images between running Composa and Photoshop. The Windows packages include the scripts and instructions; real Photoshop exchange and live FLUX quality were not validated in this development session.

Verification: 957 automated tests passed locally (449 core and 508 headless UI), followed by 14 targeted icon/toolbar/history checks. Interface screenshots were inspected and the Photoshop helper's actual MCP handshake was checked.

## [1.2.1-preview.17] - 2026-10-06

### Added

- Local MobileSAM and EfficientSAM Ti with their real encoder/decoder weights, click and rectangle prompts, CPU inference, cancellation and one cached image embedding. Both choices are available for comparison without ComfyUI; their combined weights add about 82 MiB.
- Brush Flow independently of whole-stroke Opacity, Spacing, pressure size/flow switches, normal/full outlines, factory and saved brush presets. Stroke coverage uses sparse 16-bit tiles rather than a full-frame allocation.
- Source Healing Brush, donor-drag Patch with live preview, and a conventional Content-Aware Fill workspace with sampling exclusions, preview/cancel and repair-layer output. Texture synthesis now includes coarse-to-fine PatchMatch refinement and boundary color adaptation.
- Select and Mask with image-guided boundaries, smoothing, feather, contrast, edge shift, preview backgrounds, color decontamination and selection/mask/cutout output. Saved selections are undoable alpha channels that follow canvas edits.
- Pixel, position and transparency locks, including inherited folder locks.
- Editable Bezier paths with corner/smooth handles, node insertion/deletion, path-to-selection and vector masks.
- Non-destructive filter stacks on raster layers and smart objects, with per-filter edit/enable/delete controls and retained source pixels. Smart-object updates and canvas resizing preserve the stack.
- Multi-stop gradients with independent opacity stops, presets and a checkerboard preview, for the Gradient tool and Gradient Overlay effect.
- Native project format 10 retains paths, vector masks, smart filters, channels, locks and gradient stops. Older projects remain readable. PSD export reports features saved as rendered pixels.

### Changed

- Removed optional heavyweight native BiRefNet and its setup flow. Old preferences migrate to U²-Net lite; bundled lightweight models and real ComfyUI BiRefNet/HR/matting choices remain available.
- Object alignment now uses the second selected root object, retaining selection order across undo, duplicates and added selections. Alignment/distribution buttons share the single options row; position, size, rotation and shape properties remain directly accessible in that row.
- The floating AI selection panel retains its established compact layout, with prompt, references, workflow and Generate/Remove controls.
- ComfyUI Settings separates Connection, Workflows & models, Prompts and API access into tabs; invalid URLs cannot be saved. Generation dialogs group workflow, instructions, optional references and output settings. The compact AI menu remains accessible while disconnected.

## [1.2.1-preview.16] - 2026-10-05

### Added

- Character-size runs inside one text block, with selection-aware Type controls, matching caret/line layout, undo, native project persistence and editable Photoshop text interchange. Native project format is now version 9; older projects remain readable.
- Embedded Photoshop PSD/PSB and raster smart-object sources, shared instances, affine/perspective placement and masks. Linked external files, warps, vector masks and smart filters retain compatibility pixels with an explicit conversion report.
- Photoshop layer shadows, glows, color overlays and supported strokes, including separate fill opacity. Unsupported effects and advanced parameters are reported instead of silently dropped.
- Move-bar alignment to the canvas or first-selected object in all six directions, plus equal horizontal/vertical gaps. Commands move selected objects/groups in one undo step.
- Object Selection lists actual models from the connected ComfyUI server. Optional native BiRefNet FP32 runs without ComfyUI, verifies the selected ONNX file and releases its inference session after each operation. Its 973 MB weights are not bundled; a measured CPU run took about 13 seconds and peaked near 9 GB RAM.
- Assistant Settings can select a complete llama.cpp folder and create a portable server launcher using the application's model, address and context settings.

### Fixed

- Move can pick text throughout its editable box, including whitespace, while preserving visible-layer order and masks.
- Cropped-away PSD layers use a minimal transparent placeholder rather than allocating a full canvas.
- Headless/transient windows do not issue background update requests that shift the canvas during pointer checks.

Verification: automated core and headless UI checks cover mixed text sizes, PSD sources/effects, alignment, server model choices and launcher generation. Interface screenshots and an actual native BiRefNet portrait mask were inspected. Photoshop itself was not run.

## [1.2.1-preview.15] - 2026-10-05

### Fixed

- FLUX masked MP editing sizes the selected region as requested and scales its context uniformly with it. Image and masks share their content dimensions and right/bottom padding; padding is removed before placement. The dialog shows both selected-area and actual context dimensions, and unexpected output sizes are rejected in every size mode.
- Conditioning blur is applied in source coordinates before resizing, including wide blur values. Fill's Mask grow now affects conditioning without enlarging final selection coverage. A separate binary noise mask fully denoises the repair halo instead of repeatedly mixing unfinished soft-mask latents; editable layer masks still blend once.
- Object removal uses a finite outward transition with an opaque replacement core, preventing Gaussian mask tails from changing distant background. Color matching extends a smooth local tone field from unchanged generated surroundings, distinguishes subtle/strong, corrects soft edges once and preserves texture amplitude without contrast amplification or synthetic grain. A known decoded ROI permits stronger exposure correction while unidentified legacy results retain their conservative bound.
- FLUX reuses its source latent instead of redundant inpainting encodes. Advanced adds Auto / Lower VRAM / Standard execution: Lower VRAM places the text encoder on CPU and tiles VAE work, retaining selected model files. Auto selects this path on Intel XPU to avoid repeated large text-encoder transfers; Standard retains normal server placement.
- Added resolution, padding, finite-mask, color and UI regression checks, plus opt-in live ComfyUI pixel-registration, VAE comparison and photographic task/undo checks. Existing model choices, task profiles and UI styling are retained.

## [1.2.1-preview.14] - 2026-10-05

### Added

- On-device object and subject selection using bundled U²-Net lite and MODNet models, adapted from original Composa 1.4. The Object Selection options bar chooses U²-Net lite (default), MODNet, Plain backdrop or the existing ComfyUI workflow; the choice persists across tabs and launches.
- Local selection by point or search rectangle, sampling the active layer or all visible layers, with Shift/Alt combination, undo and cancellable background inference. Select > Subject shares the model choice. Missing model/runtime falls back to Plain backdrop with an explicit status message.
- CPU-only ONNX Runtime loaded on demand, pinned model size/SHA-256 verification, model fetching during packaging and complete notices in Windows and Linux builds. No model is downloaded at application runtime.

## [1.2.1-preview.13] - 2026-10-04

### Added

- PSD opening and saving with a merged compatibility preview, editable horizontal text and supported vector shapes, layer masks, groups and blend modes. Unsupported effects, perspective and adjustment settings produce an explicit conversion report; native `.cmps` projects retain editor settings.
- Gradient Overlay in Layer Effects, with color, angle, scale, radial and reverse controls.
- Installed font styles in the Type bar instead of Bold/Italic buttons. Exact weight, width and slant follow character selections, undo, project saves and editable PSD text. New project saves use format version 8; older projects remain readable.
- Editable shape fill, stroke, stroke width and supported corner radii directly in the options bar.

### Fixed

- Alt-drag duplicates selected objects and moves the copies in one undo step; cancelling removes the copies.
- Move selects the visible object under the pointer rather than always dragging the top layer. Empty space and clicks outside the canvas clear the layer selection.
- Filled selections and gradient objects use transform frames and inspector sizes around their non-transparent content, preserving the original source pixels and masks.
- Native controls keep the editor's blue accent instead of inheriting a different Windows accent.

Verification: 837 automated tests passed (368 core and 469 headless UI), with inspected interface screenshots and project/PSD reopen checks. Earlier PSD validation also checked compatibility caches with ImageMagick and native records with an independent reader. Photoshop itself was not run. PSD interchange uses the existing C#/Skia stack without adding a runtime library; some Photoshop features still require conversion.

## [1.2.1-preview.12] - 2026-10-02

### Changed

- Every workflow/task pair has independent Advanced and generation preferences, seeded from existing settings without resetting other operations. FLUX Expand starts with Original size, 1 MP references, List execution, grow/blend/conditioning blur 16/48/16 px, context 2, Color match subtle and random seed. Advanced titles identify the operation, and workflow switching restores independent values and unsaved dialog drafts.

### Fixed

- Original-size FLUX masked crops use right/bottom padding for VAE alignment instead of image/mask rescaling followed by an inverse resize. Decoded pixels return unscaled to their saved coordinates; technical padding is discarded and unexpected dimensions are rejected. Explicit MP and Expand minimum-side budgets remain intentionally scaled.
- Expand color matching uses the expanded source context. Programmatic variant-control refresh no longer overwrites another workflow's settings.

Verification: 752 automated tests passed. A live local ComfyUI stock-node check preserved every pixel in an odd-size image crop and its padded mask without using a model or paid API. Generative model detail drift is not eliminated by this host-coordinate fix.

## [1.2.1-preview.11] - 2026-10-02

### Changed

- FLUX Generative Fill starts with Mask grow 4 px, Mask blend 8 px, conditioning blur 4 px and Mask context 1.2. Its values persist independently of Expand and other local operations; existing GPT settings remain unchanged. Context preview uses the Fill-specific values.

Verification: 745 automated tests passed, including migration, persistence, Advanced controls and context bounds.

## [1.2.1-preview.10] - 2026-10-02

### Added

- Optional selection-context bounds overlay, session-only API key prompt before paid uploads, and stable floating-panel placement until closed.
- Requested defaults migrate once: Original size; FLUX grow/blend/conditioning blur 16/48/16 px, color match off, context 2; GPT grow/blend 4/8 px, padding 0; LoRAs off. Generate Image starts with GPT, Fill and Expand with FLUX. Later user preferences remain persistent.

### Fixed

- Bundled FLUX and GPT masked results retain unmasked generated context pixels under a separate editable layer mask, instead of baking the cutout and feathering twice. Crop coordinates and output placement remain in source pixels. Custom workflow compatibility remains unchanged.
- Expanded canvases refit the active Crop frame and recenter. GPT Expand always receives its dedicated automatic prompt, including whole-image mode with no user prompt.
- Generate Image Advanced hides mask/context controls; LoRA strengths use double-click numeric entry without the duplicate 123 button.

Verification: 743 automated tests passed. Live ComfyUI/GPU generation and paid GPT image quality could not be tested on this computer.

## [1.2.1-preview.9] - 2026-10-02

### Added

- Object Selection AI supports Shift to add and Alt to subtract. Its rectangle is an independent search region; the existing selection remains intact until the mask arrives, and combination is one undoable change.
- ComfyUI Settings assigns compatible workflow packs independently per task. Fill, image generation and Expand keep separate choices; an unavailable explicit assignment is reported instead of silently selecting another pack.
- Generate Image and Image Edit dialogs share the floating panel's ordered reference editor: up to six images, file selection, clipboard paste, drop, previews and removal, with live paid-cost estimates.
- The Assistant uses a shared native MCP operation catalog with full schemas, bounded dynamic tool discovery, structured execution receipts and changed-layer identities. Structured document inspection and explicit postcondition verification are available to both MCP and chat. Task intent replaces edit-verb matching; declared inspect tasks cannot mutate documents and the host independently rechecks final assertions on actual output ids before commit.
- General query/batch layer tools filter by native type, geometry, name, tag and group, then compute panel order/start/step deterministically. Batch changes validate all targets before editing and preserve unmatched layers, masks and live geometry in one Undo entry. Verified already-satisfied requests are valid no-ops.
- Task plans and a bounded operation journal survive conversation compaction; task declaration is removed from the tool list once accepted. The scripting manual loads on demand, context-aware pruning preserves complete tool exchanges, and enabled vision receives the actual native render region/grid.
- Agent contract tests and a real-model acceptance suite cover basic shapes/guides, grouped text, masks, alternating-layer batches and embedded smart objects, including preservation and Undo/Redo checks. See [agent architecture and tests](docs/assistant-agent.md).

### Fixed

- Assistant tool JSON is no longer truncated mid-object. Native editor allocations are excluded from the JavaScript interpreter memory limit while native surface budgets and script execution limits remain active. Local llama.cpp schemas normalize unrestricted boolean schema nodes without changing their meaning.

Verification: 732 automated tests passed, plus six real Qwen 3.5 9B acceptance scenarios covering shapes, guides, grouped text, masks, alternating-layer edits and smart objects with Undo/Redo. This is a finite acceptance suite, not a guarantee of arbitrary model answers.

## [1.2.1-preview.8] - 2026-10-01

### Fixed

- GPT selection edits send only a rectangular source crop with independent context padding and ordered user references, without native masks, extra mask-guide images or crop-coordinate prompts. Ordinary Fill retains its original image; Remove and Expand keep their black repair areas and dedicated instructions. Working FLUX generation is unchanged.
- GPT Advanced offers context padding in source pixels (32 px per side by default), separate from local Mask blend and FLUX context/conditioning blur. Cost estimates count only images actually sent. Results return to the exact saved crop size and position, preserve pixels outside the local mask and apply feathering once; identical-size results avoid unnecessary resampling.

Paid GPT visual quality still requires a funded-account test. Automated tests cover crops, references, boundaries, soft masks, placement, variants and Undo without spending credits.

## [1.2.1-preview.7] - 2026-10-01

### Added

- Native `set_shape` and scripting `setShapeColor` recolor editable shapes directly. The Assistant receives bounded, valid paged JSON instead of truncated layer records, sees actual shape styles, and has explicit guidance for alternating-layer edits and one-shot batch scripts; prose-only editing claims are reported as failures. A live Qwen 9B test covers alternating-square recoloring and one-step Undo.
- Object Selection AI in the Magic Wand group draws a rectangle and processes only its region. Existing selections also constrain segmentation; masks return to canvas coordinates. Duplicate AI Select Subject menu entries are removed (script compatibility remains).
- Remove Object tool below Brush paints a selection and removes it on release without a floating panel. Paint Bucket joins the Gradient group and fills connected pixels with selection, transform and undo support. New tools have distinct vector icons.

### Fixed

- GPT masked fill sends a visible black editing patch and crop-relative region instructions in addition to mask guidance; local compositing still preserves untouched pixels. Relight/Harmonize do not erase their source subject.
- Expand has a fixed English instruction, no prompt field and no stale Gen Fill prompt. With selection it uses masked fill and hides mode choice; without selection or from Crop, Empty area only is the default and whole-image regeneration remains optional. A bounded overlap and inward blend soften the expansion seam.
- Crop starts with an immediately adjustable image-filling frame in the chosen aspect ratio. The floating AI panel can be dragged from the whole blank header area while its buttons remain clickable.

Paid GPT inference still needs visual testing on a funded account; input, mask-confinement, placement and UI tests do not spend credits.

## [1.2.1-preview.6] - 2026-10-01

### Fixed

- GPT masked replacement restores the untouched source outside the allowed edit area. Final feathering is inward and capped for small selections, separate from the larger conditioning mask and context; reference-mask guidance cannot accidentally replace the background. Answers with incompatible proportions are rejected instead of stretched into the selection.
- GPT requests use explicit Custom dimensions with uniform sizing under the official limits, rather than Auto or square stretching. Generate Image defaults to canvas dimensions; MP sizing preserves proportions. Size constraints are shown before generation.
- Native healing repairs previously skipped pixels when full-resolution donor remapping crosses the excluded area, using the bounded synthesized guide as a fallback instead of leaving original spots or stripes.

### Added

- Generative Expand offers FLUX/GPT selection, default empty-area-only masked generation with context and 768–2048 px minimum-side presets, or whole-image regeneration using the expanded canvas dimensions by default. Expand can fill existing transparent canvas with or without a selection; its black input and result placement preserve geometry and undo the canvas change together.
- Image Edit is available without a selection. Remove, Change Background, Harmonize and Relight can also use the complete image without an artificial mask; only Generative Fill requires a selection. Background replacement still separates the original subject when a selection is supplied.
- Each workflow pack has its own optional editable additional prompt, preserving existing custom instructions. All generation windows have a model picker and joined Generate + 1/2/3 control. Seed remains in Advanced; GPT quality is named separately from reasoning, which its image node does not expose.
- Costs show Comfy credits / USD using the documented 211 credits per dollar, including references, mask guides and variants. LoRA strength accepts direct numeric entry and is restricted to 0–3.

Paid GPT inference still requires testing with a funded account; automated tests verify input graphs, geometry, mask confinement and UI without billing.

## [1.2.1-preview.5] - 2026-10-01

### Added

- CHAT GPT 2.5 Engine Pack uses the official ComfyUI OpenAIGPTImageNodeV2 and the requested gpt-image-2.5-sunburst model. No local model weights are needed. Supports text generation, ordered references, masked fill/removal, expansion, background replacement, harmonization and relighting. With multiple images the node's native-mask restriction is handled explicitly using a mask guide and local blending.
- Paid Partner Nodes accept a Comfy.org API key from an environment variable or the current session, never saved in preferences or workflows. The connected server's own price-badge tables supply approximate estimates including all inputs/variants. Binary node progress supplies reported credit costs where supported; local-account balance and OpenAI usage tokens are explicitly unavailable.
- Advanced offers up to three FLUX model-only LoRAs from the connected server, individual strengths and enable switches, with an overall enable switch. Missing models, unsupported settings and incompatible packs fail preflight before image uploads or paid submissions.

### Improved

- Floating AI panel has a bottom-left pack selector, compact 1/2/3 dropdown after Generate, completion status above the actions, centered picture-icon reference cells and responsive thumbnail wrapping. FLUX display no longer includes XPU. GPT Advanced hides local-model/LoRA/seed controls and offers server-supported size and quality. Two variants also work in local List/Batch mode.
- Native Content-Aware Fill and Spot Healing keep exact whole-patch matches fast, but synthesize difficult holes from coherent small exemplars using boundary/structure priorities, nearby donor searches and bounded color adaptation. Guide matching is bounded in size while the output samples original-resolution texture; no models or native libraries are added.
- Healing searches respect the actual selected repair area while excluding the full brush footprint from donor samples. Donor patches are checked against every excluded pixel, soft coverage is applied once, and a completely selected layer with no evidence is left intact.

## [1.2.1-preview.4] - 2026-10-01

### Added

- Drop images onto document tabs or the empty tab strip to open separate documents in file order. Dropping onto the canvas still places image layers; a drop is never applied twice.

### Fixed

- Remove finishing no longer synthesizes random grain from edge-detail statistics. A toggleable, editable image-preservation prompt is available in ComfyUI Settings.
- Bundled masked Klein edits sample an encoded source latent with a real noise mask, rather than regenerating the complete context crop. Installed Pixaroma crop/stitch nodes are used automatically with aspect-preserving sizing, outward-only seam feathering and optional context-based color matching; conditioning blur and color match are separate Advanced settings. Final stitched outputs are not masked a second time.

Masked Remove was verified against a live ComfyUI GPU server in both single-image List and three-image Batch modes. Projects continue to use format version 7.

## [1.2.1-preview.3] - 2026-10-01

### Added

- One or three AI variants, sequential low-VRAM List or native Batch execution, reusable uploads, exclusive variant groups and undoable result switching. Cancellation/failure never inserts a partial batch; a result refuses to overwrite a changed document state.
- Separate AI Advanced options for generation, references and mask context/grow/blend; ComfyUI Settings focuses on server connectivity and actual model lists. Upscale offers ×2 and ×4, preserving odd dimensions, selection masks and source detail with final server-side sizing.
- Embedded smart objects with layered contents opened in a tab, Ctrl+S/Save contents updates to shared instances, independent copies, masks, transforms, undo/redo and project serialization. Smart sources are stored once and protected from accidental pixel painting; scripts and native agent tools can convert/copy/rasterize them.

Projects saved by this release use format version 7 and require this release or newer to open. Live GPU Batch inference remains unverified while the local ComfyUI server is offline; workflow execution is covered by automated tests.

### Improved

- Soft brush rendering uses a small per-stroke squared-radius lookup table and selective subpixel integration at tiny/hard edges; broad soft brushes do not allocate oversampled stamps.

## [1.2.1-preview.2] - 2026-09-30

### Added

- ComfyUI Settings lists model choices from the connected server per workflow loader (diffusion, text encoder, VAE, upscale and subject selection), preserving selections separately for each endpoint. Shared folders and LAN servers require no local model files in Composa.

### Fixed

- Workflow model identifiers resolve unique matching filenames in server subfolders. Missing/ambiguous models and nodes are checked before uploading source images; failed refreshes discard stale server lists, and explicit script parameters can still override saved choices.

## [1.2.1-preview.1] - 2026-09-30

First downloadable AI preview of the alvasafin-art fork. Self-contained Windows packages include the ready executable and launch batch file; neither the .NET SDK nor a separately installed .NET runtime is required. AI services and model weights are configured separately and are not bundled.

Catches up with Compositor 1.3.3 to 1.4: Select > Color Range, fonts per letter and the smaller items.

### Added

- ComfyUI integration with task-specific workflows, contextual selection actions, reference images and megapixel sizing, mask context/blend/grow controls, non-destructive generated layers and model-based upscaling.
- Built-in conversational Assistant with native editor tools, actual document/layer context, undoable transactions, error recovery and duplicate-command protection. Script requests return reusable code instead of applying edits automatically.
- JavaScript script editor, reusable script library and installable script plugins. Native awaited input forms, real ruler guides and renderer-based text fitting are available to scripts and the Assistant.
- Windows launch batch file in the portable package. Ready packages omit build caches, native debug symbols, AI model weights and credentials.
- Select > Color Range: click a color in the image to select it everywhere, then adjust Fuzziness and add or remove colors with the eyedroppers, or with Shift and Alt. Invert selects everything else, such as the subject in front of a green screen. The panel sits beside the canvas rather than over it, shows the selection in black and white, and the marching ants follow on the canvas as you go; OK keeps the selection as one undo step. An agent gets it as the select_color_range tool.
- The font, Bold and Italic can differ from letter to letter: select some of the text while typing and choose a family or tick Bold or Italic, and only those letters take it, as a color already does. The menu says (Multiple) for a selection in several families, and choosing one from it puts them all in that family. Project files that use this are format version 5.
- A History panel under the Layers panel lists every step, oldest first, and goes back or forward any number of them in one click, as Photoshop's does. Press on the list and drag to scrub through the steps with the canvas following. Steps Redo would bring back are dimmed until the next change drops them, the step in the saved file carries a disk, and each step has an icon for what it did. Click its header to collapse it, drag the line above it to size it, and use the new Window menu to hide or show it; the layout is remembered between launches.
- View > Grid Settings: the layout grid's color (Photoshop's set or a custom one), solid, dashed or dotted lines, their opacity, the pixels between gridlines (2 to 4096) and the subdivisions per square (1 to 64, never finer than a pixel). The grid shows while the dialog is open and follows every change; Cancel puts it back. The settings are remembered between launches like the other view options.
- Marquees, shapes and a selection outline being moved snap to the View > Snap To targets (guides, the grid, layer edges and the canvas edges), as moved layers and crop boxes already did. Ctrl places them freely, and Shift pressed while moving an outline keeps it on one axis.
- New Canvas opens on the size of the image on the clipboard: a Clipboard preset of that size is listed first and selected, so what you paste next fills the canvas exactly, and every other preset is a choice away.
- Layer > Merge Visible combines the visible layers and leaves the hidden ones; Layer > Stamp Visible (Ctrl+Alt+Shift+E) puts the picture as it looks on a new layer on top and keeps every layer.
- Image > Reveal All grows the canvas back to every layer, the way back from a crop; Image > Duplicate opens a copy of the document in a new tab.
- Edit > Paste Special: Paste in Place (Ctrl+Shift+V) keeps the place pixels were copied from even partly outside the canvas, and Paste Into (Ctrl+Alt+Shift+V) pastes onto a new layer masked by the selection.
- Right-click a document's tab for Copy Image (its whole flattened picture, whatever is selected), Duplicate, Open Containing Folder, Close and Close Others.
- The status bar says what a copy put on the clipboard, such as "Copied 1920 × 1080 px".
- New Canvas presets for screens and social formats: 4K, 1440p and 1080p; iPhone, MacBook Pro and Studio Display; Instagram Square, Portrait and Story and a YouTube thumbnail, with the print sizes kept. The preset follows a typed size.

### Changed

- Selection Brush shares the Magic Wand tool group and keeps its diameter outline visible during selection painting.
- Undoing back to the state that was saved counts as saved again: the tab's dot goes, and closing asks nothing. Before, any undo marked the document as changed.
- A right-click on a tab opens its menu instead of switching to it.
- Hue/Saturation raises saturation as Photoshop does: +50 doubles it and +100 saturates any color fully. Before, +100 tripled it, so imported Photoshop layers came out too strong at small amounts and too weak near the top.
- Tools that come in groups are picked as in Photoshop. Press and hold a toolbar button, or right-click it, and its group opens beside it: each tool with its icon, name and key, and a dot at the current one. Click a tool there, or keep holding, slide onto one and let go. Marquee, Lasso, Magic, Brush and Eraser, Smear and Shape have groups, marked by a small triangle in the button's corner, and each button shows the tool last picked, so Smear and Shape now show their mode and shape too. The options bar no longer has boxes for choosing a variant; it names the tool in use instead. The keys work as before.

## [1.2.0] - 2026-09-27

An AI agent can drive Composa, a photo can become a painting, and the catch-up with Compositor 1.2.11 and 1.3.2.

### Added

- AI control. Composa hosts a Model Context Protocol server, so an AI agent (Claude Code, Claude Desktop or any other MCP client) can edit the open documents through the editor's own commands. Tick Help > Allow AI Control; it is off by default and remembered between launches. Every change an agent makes is one undoable step that appears in the window as it happens, and Ctrl+Z takes it back like anything else. The status bar says "AI connected" while an agent is attached. The macOS app instead watches its project folder for changes made by other programs; Composa has the agent talk to the editor.
- Fifty-two tools cover the editor: create, open, save and export documents; place image and SVG files as layers; add layers, text, shapes and lines; select, rename, hide, reorder, duplicate, delete, move, resize and rotate layers and set their opacity and blend mode; paint with the brush, eraser, blur, smudge, dodge and burn; apply every adjustment in place or as an adjustment layer and every filter but Camera Raw; make and modify selections with the marquee, lasso, wand, object and subject; undo; and render the canvas to see the result. The document list, a document's layers and its render are also resources an agent can read by URI.
- `composa --mcp` is the bridge an MCP client launches to reach the running application. It outlives Composa: while Composa is not running the tools are simply absent and a call says so, and each time Composa starts the tools appear again, so Composa can be started, quit and updated without touching the client. A request that arrives while the connection is still being set up waits for it instead of failing, and a request in flight when Composa quits gets an answer instead of hanging. Add `--launch` to the command and the bridge starts Composa when nothing answers.
- Painterly filter, in the Filter menu and as a tool: repaints a layer in brush strokes that follow the picture, the largest brush first and each smaller one only where the picture still differs, so a photo becomes a painting that is still recognizably the same photo. Four styles (impressionist, expressionist, colorist wash and pointillist), a brush size that fits itself to the picture, the number of brushes and how closely to follow the picture; the same seed paints the same strokes. The strokes are painted with the brush engine's falloff, in parallel by bands, so a 1000 by 1500 photo takes about two seconds.
- Tools for drawing by hand, so an agent's lines and colors come from the picture instead of from a guess: the render can carry a grid labelled in canvas coordinates to read positions from, or show one region at full size; the colors at points can be read, from the screen or from one layer under the agent's strokes; the picture's edges come back as polylines, longest first; and many brush strokes go in one call as one undoable step, so a painting is no longer capped by a round trip per stroke.
- Letters of a text layer can have their own colors: select some of the text while typing and pick a color from the Type bar's swatch or the foreground swatch, and only those letters take it. With nothing selected, or on a text layer that is not open for typing, the color goes on all of the text as before. New letters take the color of the letter before them, the swatch shows the color at the caret, and Fill still paints every letter. Project files that use this are format version 4.
- Saving writes in the background: the document as it is when you press Save goes to disk off the UI thread, so the tools stay usable while a large project encodes, and only that version counts as saved. The status bar names the file while it writes; closing waits for a save still writing.
- Camera Raw's Color Grading group sits directly under Color and opens with it.
- Hue/Saturation, Black & White and Color Balance sliders show their colors on the track. Hue shows the hue circle centred on the selected range's color (red to red when colorizing), Saturation runs from gray to the range's color or the tint, Lightness from black to white, each Black & White family from dark to light in its own hue, and Color Balance from each color to its opposite. Camera Raw's Temperature, Tint, Vibrance, Saturation, Glow Warmth, Color Mixer, Color Grading and Calibration sliders show theirs too.
- Every slider in a dialog can be reset: double-click it to type and a Reset button appears on its left, which puts it back to the value that changes nothing, or to a filter's default. Camera Raw's sliders reset to a fresh grade's values.
- Motion Blur's angle has a dial beside the field, as the shadow effects have. It is drawn as a line through the centre, since a blur runs along one, and turns the full circle: the angle now runs from -180 to 180 rather than -90 to 90, as Photoshop's does.
- Drag a number's label to change its value, as in Photoshop: the transform bar's X, Y, W, H and angle, the text size, tracking and leading, the object selection's edge offset, and the width, height and resolution in the New Canvas, Canvas Size and Image Size dialogs. Dragging moves in whole numbers, Alt makes it ten times finer, and typing still takes decimals.
- A layer mask can be painted anywhere on the canvas, past the layer's own pixels, with the brush, a gradient or a fill. The mask grows with its layer; new area starts as the mask's background, so a hide-all mask stays black and a reveal-all mask stays white.

### Fixed

- Bold and italic text rendered plain when the font family has no bold or italic face available to the renderer, as the default family did not. The renderer now substitutes a face and, failing that, synthesizes the weight and slant.
- A text layer renamed by hand took its text back as its name when it was restyled or recolored. The name now follows the text only until it is named by hand.
- Closing the window or a tab while typing text commits the text first, so the save prompt appears and the text is in what gets saved. Before, a document with nothing else changed closed without a word and the text was lost.

### Removed

- The importer for projects saved by the macOS app (`.comp` folders), and the File menu item that opened them. Composa's own `.cmps` project files are unaffected.

## [1.1.0] - 2026-09-25

Catches up with Compositor 1.2.7 to 1.2.10 and reworks every slider.

### Added

- Sliders in the options bar and in every dialog are now fields whose fill is the slider: drag to change, Alt-drag for ten times finer steps, double-click to type a value, and the wheel and arrow keys step by one.
- Shadow effects turn their light with a dial beside the angle field. The bright dot points at the light and the dim stub marks where the shadow falls.
- Shift squares a marquee held from the start when there is no selection to add to. While adding to one, letting Shift go and pressing it again squares the marquee, as in Photoshop.
- A selected text layer previews the Type bar's color picker as the color changes, without being opened for typing.
- Photoshop Large Document (`.psb`) files open through the same importer as `.psd`.
- Simple Photoshop text arrives as editable text: horizontal type layers keep their wording, font, size, color, alignment, tracking and leading. Vertical, sheared or unevenly scaled text still becomes pixels, and the import report says what was dropped.
- SVG files open and place as image layers, drawn by ImageMagick's SVG renderer. Opened, an SVG becomes a document at the size it declares; placed, it is drawn to fit the canvas, so a small icon still comes in sharp.
- A Photoshop file that would not fit in memory has its layers and masks cropped to the canvas instead of being refused; the import report lists every layer that was cut. A file that fits imports exactly as before.
- Text being typed previews the color picker's working color on the canvas, from the Type bar's swatch and from the foreground swatch alike. Cancel puts its own color back.
- With the Move tool, a double-click on text opens it for typing where you clicked.

### Changed

- A document's total raster now has its own budget, separate from the limit on any one layer: a quarter of the machine's memory, between 200 and 800 megapixels. One layer, canvas or export may be up to 200 megapixels (was 100). A print banner with dozens of large layers no longer fails to open against a limit meant for a single image.
- Marching ants around a detailed Magic Wand selection are drawn from a screen-resolution outline when zoomed out, so a selection with hundreds of thousands of edges no longer takes seconds per redraw.
- Clicking with the Type tool puts the first baseline at the pointer, as Photoshop does, so the letters rise from where you clicked instead of appearing a line lower.
- The color picker puts saturation and brightness in the square and hue on the strip, as Photoshop does. Starting from black, one click in the square finds a color; before, the strip held the brightness and stayed at zero.

### Fixed

- Changing a size, font or color in the Type bar for a text layer that was not being typed opened it for typing and moved the keyboard to the canvas, so the rest of what was typed in the field landed in the text. The layer is now restyled in place, and a run of changes undoes as one step.
- With an effect row highlighted in the Layers panel, Delete removed the effect even after a selection was drawn. Changing the selection now drops the highlight, so Delete clears the selected pixels.

## [1.0.0] - 2026-09-23

The first stable release, and the first for Windows.

### Added

- Windows builds: an installer that needs no administrator rights and a portable zip, for x64 and arm64. The installer adds a Start menu entry, makes Composa the program for `.cmps` projects and offers it under Open with for images without taking any over.
- HEIC, AVIF, TIFF and camera RAW open on Windows with nothing else installed: the Windows build carries ImageMagick, with its licence notices next to the executable. Linux builds keep using the distribution's ImageMagick.

### Changed

- On Windows, preferences are kept in `%APPDATA%\Composa` and crash-recovery copies in `%LOCALAPPDATA%\Composa`. Linux keeps its XDG locations unchanged.
- When ImageMagick is available but cannot read a file either, the error now gives ImageMagick's reason instead of suggesting to install it.

## [0.3.0] - 2026-09-23

Catches up with Compositor 1.2.3 to 1.2.6.

### Added

- Camera Raw Filter: Light, Color (with Auto white balance and an eyedropper on the panel's thumbnail), Effects (texture, clarity, dehaze, glow, vignette, grain), Curve, Color Mixer, Color Grading, Detail, Optics and Calibration, each group switchable off without clearing it, and a histogram of the graded layer.
- Finishing filters: Vignette in any color, which on an empty layer paints across the whole canvas; Bloom / Glow; Tonal Contrast.
- Gaussian Blur, Motion Blur and Add Noise as adjustment layers. Add Noise, as a layer and as a filter, offers a Gaussian distribution.
- The Inner Glow layer effect.
- Image > Trim… with a choice of transparent pixels or a corner's color, and which edges to trim.
- Copy and paste whole layers with nothing selected, folders and adjustments included, within a project or into another tab.
- A right-click menu on every layer row for the layer, its folder and its mask.
- Crop ratios 3:4 and 9:16, and a crop box that starts at the selection.
- Composa reports when a newer version is available, as a dismissable strip rather than a dialog. It never downloads or installs anything; the notice links to the release page. The check is one anonymous request a day, it can be turned off under Help, and builds installed from the `.deb` or `.rpm` never check at all because apt and dnf own updates for them.

### Changed

- Zoom In and Zoom Out step through fixed stops (12.5% to 1600%), anchored on the view's center.
- Duplicate Layer and Ctrl+J duplicate every selected layer as one step; several copies stack together above the topmost original and end up selected.
- Lens Correction keeps only Remove Distortion; the vignette has a filter of its own.
- Grain's Roughness adds smaller particles whose size follows Size instead of one-pixel noise.
- Project files are written as format version 3, which older builds cannot open when they hold the new adjustment layers or effect.

## [0.2.0] - 2026-09-23

The first release with downloadable packages. Composa has been buildable from source for a while; this is the first version you can simply install.

### Added

- Downloads for Linux on x86-64 and arm64, in four formats: an AppImage that runs on any distribution, a `.deb`, an `.rpm`, and a portable tarball with a per-user install script. Every release is published with a `sha256sums.txt`.
- The `.deb` and `.rpm` install a launcher, icons and the `.cmps` file type, and recommend ImageMagick rather than requiring it: it is needed only to open HEIC, AVIF, TIFF and camera RAW files.
- The version is shown in the About dialog. It is derived from the git tag, so a build can always be identified.
- An icon set covering the Linux hicolor sizes, Windows and macOS.
- AppStream metadata, so the application appears properly in GNOME Software and KDE Discover.

### Changed

- The project is now called **Composa**. It was Compositor for Linux, a name that no longer fits now that Windows and macOS builds are planned, and one that invited confusion with the macOS app it reimplements.
- Projects are saved as `.cmps` rather than `.compositor`. Existing files still open, because the reader looks at the archive manifest rather than the file extension.
- Preferences and crash-recovery files moved from `~/.config/compositor` and `~/.cache/compositor` to `~/.config/composa` and `~/.cache/composa`. Settings from before the rename are not carried over.

### Fixed

- Camera RAW and HEIC files could report a misleading error instead of saying that ImageMagick was missing. ImageMagick is now located once and asked to identify itself rather than trusted for its name.

[Unreleased]: https://github.com/dvdstelt/Composa/compare/v0.2.0...HEAD
[0.2.0]: https://github.com/dvdstelt/Composa/releases/tag/v0.2.0
