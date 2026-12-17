# Retouching, paths and non-destructive editing

## Brushes

**Opacity** limits the coverage of one continuous stroke. **Flow** sets the paint added by each dab: low flow builds gradually up to that opacity. **Spacing** is the distance between dabs as a percentage of diameter. The preset menu offers soft/hard and low-flow brushes.

**Dynamics** contains pressure-to-size and pressure-to-flow switches, Smoothing, the full brush outline and **Save current brush**. The usual outline marks the half-coverage radius; the full outline shows the entire footprint. Smoothing ends at the release point. Saved presets live in application settings.

## Conventional retouching

- **Spot Healing Brush**: transfers a coherent nearby donor patch for small repairs, matching structure separately from overall tone and adapting boundary color. Sample all layers snapshots the visible composite before the stroke and writes only the repair onto the active layer, including an empty retouch layer. Broad strokes without a complete valid donor fall back to the existing exemplar fill. [Research and checks](spot-healing-research.md).
- **Healing Brush** shares the Clone Stamp button. Hold or right-click the button to choose it. Alt-click a clean source, then paint. Source texture is adapted to destination boundary color. Aligned keeps the offset across strokes. Sample all layers reads the composite on an untransformed target.
- **Clone Stamp, Patch mode**: make a selection, set the stamp mode to Patch, and drag inside the selection to a clean donor. Releasing applies the preview; Escape cancels. Clicking outside starts a new rectangular selection.
- **Edit > Content-Aware Fill** (Shift+F5) automatically fills the selection at full resolution on a new repair layer. **Edit > Content-Aware Fill Workspace** opens a resizable sampling workspace. Green is available sampling, red is excluded sampling and purple is the repair area. Paint exclusions, or choose Include sampling to erase them. The result updates when the workspace opens and after each sampling stroke. **Zoom to selection** shows the repair and its surroundings in both panes and starts enabled for small regions. Small repairs open at full resolution. For larger preview areas, **Fast preview** initially reduces the long side to 960 pixels. OK commits the full-resolution result. Pointer feedback uses direct bitmap copies instead of PNG encoding. Output to new layer keeps the original and creates a transparent repair layer; untick it to edit the target directly.

These tools use conventional texture search rather than generative AI. The fill searches at several resolutions, samples original-resolution detail and adapts the boundary. It cannot invent missing scene structure; large objects and repetitive textures may require another donor or manual retouching. Feathered repair-layer extraction is exact on an opaque backdrop; overlapping translucent content can composite differently, so use direct output when that matters.

## Local object selection

The model menu offers **SAM Quality** (local EfficientSAM S) and installed **BiRefNet** variants from ComfyUI. Choose a model, then click an object or drag a rectangle with the same Object Selection tool. Select > Subject prompts the full canvas. Shift adds and Alt subtracts.

SAM Quality uses ONNX Runtime locally and requires no Python, PyTorch, ComfyUI, runtime download or GPU. S adds about 101 MiB of weights. Sessions load on first use and remain cached; one image embedding speeds repeated prompts. Selection consumes additional CPU/RAM while running; idle selection performs no inference. BiRefNet runs on the configured ComfyUI server.

Choose **Automatic · Local** to refine SAM's result with ViTMatte when installed. It retains soft alpha for hair and translucent edges, applies as one Undo step and preserves original pixels. This local option works for point/rectangle prompts and Select Subject; it takes longer and is remembered between tools, tabs and launches. Cancel or changing the source discards both stages. Quick outline produces a crisp selection.

SAM selections receive their own committed mask; inference temporaries are disposed separately. Real encoder/decoder tests cover portrait and landscape object geometry, and selection history survives inference cleanup. Folder choices (including Bucket instead of Gradient, Eraser, marquee and lasso variants) follow document tabs, survive closing all documents, and are saved between launches.

The floating AI selection panel collapses to its draggable header. This preference survives new selections, document tabs and relaunch, until its arrow is clicked again. Selection Brush and Object Selection offer Expand, Contract and Feather. Layer flip buttons sit after the alignment group. Foreground/background swatches follow the tool buttons, whose height adapts to ordinary window heights.

Tone curves use a natural cubic spline and allow the black/white endpoint handles to move in both axes. The value outside the endpoints is constant. Dragging from near a handle preserves the grab offset. Existing curve points remain saved in the same format; their interpolation follows the updated curve behavior.

## Refined masks and saved selections

**Select > Select and Mask** has zoom/pan, Gray/Black/White/Mask/Overlay/Trimap previews, local foreground/background/refine brushes and stroke undo. AI matting uses ViTMatte locally when installed. AI fine detail adds slower original-scale inference for fine mesh. The ViTMatte weights are for [non-commercial use only](https://github.com/adobe-research/Deep_Image_Matting_Dataset/blob/main/LICENSE.md). Classic RGB matting, Image edges and Keep edge are also available. Radius, Smooth, Feather, Contrast and Shift edge control the result. Previews run in the background and stale work is cancelled; 100% enables full-resolution preview, and final output always uses the original grid. Decontaminate has an adjustable amount and requires a new RGB layer with an editable mask, preserving the source. Output can otherwise be a selection or an unlocked raster layer's mask. See [model and workflow details](ai-models.md).

**Select > Save Selection** stores a named alpha channel. **Load Selection** restores it with replace/add/subtract/intersect and can delete stored channels. Channels follow crop, image size, canvas rotation and flips, and participate in Undo.

## Locks

Right-click a layer and open **Lock**. Pixels blocks painting and destructive pixel changes. Position blocks transforms and alignment. Transparency permits recoloring while preserving alpha. Folder locks are inherited. All three together protect deletion, appearance and reordering; visibility remains switchable.

## Pen and vector masks

Choose **Pen (P)**. Click to place a corner, or drag to set its tangent. Press Alt over the last anchor or Alt-click it to keep the incoming curve and continue with a straight segment. Click the first node to close the path, or press Enter to finish it open.

Drag an existing anchor, handle or segment to reshape it. Alt-drag a handle to adjust one side. Shift-click or double-click a finished curve to insert a point at the pointer without changing its shape. Select a point and press Delete to merge its adjoining curves while preserving the outer tangents. Select a segment and press Delete to cut it. In the Move inspector or Pen bar, **Edit points** converts a rectangle, ellipse, rounded rectangle or line to an editable path. Undo restores the original shape.

The Fill and Stroke rows show editable HEX and opacity. The eye hides or restores that paint with its settings intact. A gradient row shows the HEX of its first stop. Open a swatch to choose solid, linear or radial paint. HEX stays visible beside the RGB or CMYK channel selector. CMYK percentages are a numerical conversion of document RGB without a press ICC profile. Each paint has its own opacity. In a gradient, click the strip to insert a stop or drag a marker. Select a stop to edit its channels, position and opacity. The angle and scale follow the shape. Changes preview on the canvas and Cancel restores the previous paint. CMPS retains the editable paints. PSD export preserves gradient shapes as rendered layers. **Path to selection** loads the outline. Right-click a closed path and choose **Use path as vector mask**, then the target layer. On the target, enable **Edit vector mask** in the Pen bar to edit its nodes. Vector and raster masks multiply if both exist. Right-click the target to load or delete its vector mask.

## Sampling colors

Choose the eyedropper beside the picker title before sampling a pixel. Until then, the canvas remains available for ordinary selection. Press Enter to commit a focused value, then Enter again to accept the picker. When a dialog blocks the canvas, the eyedropper opens a read-only view of the active document inside the picker. Use the mouse wheel to zoom around the pointer, drag to pan, or choose **Fit**. Clicking the image samples its original document coordinate and returns to the current color draft. The eyedropper is available when a document is open.

Escape leaves the sampling view first. Escape in the picker restores the original color, while Enter accepts the preview. A parent editor keeps its other draft values until you apply or cancel that editor. The picker converts the sample from the document profile to the target color space. Changing a vector color preserves its opacity.

| Color controls | Where the sample goes | What to check |
| --- | --- | --- |
| Foreground, background, brush and text | Tool color or selected text range | Text selection and focus survive cancellation. The background stays independent of the foreground. |
| Vector fill, stroke and gradient stops | Selected paint or stop | RGB and CMYK entry, HEX and opacity stay in sync. |
| Gradient layer and Gradient Overlay | Selected color stop | A completed change creates one undo step and survives CMPS save and reopen. |
| Layer effects and shared appearance styles | Selected effect instance | The eye and color controls act on that instance. Canceling a nested color change keeps the style editor open. |
| Shared text style | Style preview inside the dialog | Sampling leaves other fields untouched. Applying the style creates a single undo step for all linked layers. |
| New canvas background and grid settings | Background draft or custom grid color | Sampling uses the document already open. Canceling restores the prior setting. |
| Gradient Map, Vignette, Dither and Scanlines | Shadows or highlights, vignette color, dark or light ink | Each swatch updates independently. Both the Properties editor and dialog can preview the color. |
| Scene light and Geometric Harmonize | Light, contact shadow or cast shadow | Independent colors remain in the scene draft until applied. |

Camera Raw white balance, point color and defringe, Levels, Hue/Saturation and Color Range use their own sampling tools. These tools measure an image to adjust a parameter or selection. They keep the sampling behavior of their individual editors.

## Properties and styles

New workspaces start with Layers on the left and Properties on the right. Choose the bottom toolbar or the docked side rail during setup. Existing workspaces keep their saved layout. Use Window to change the arrangement later.

Position and size stays open while you scroll a tall inspector. In a short stack the entire panel scrolls. Editing a mixed coordinate sets the same value on each eligible selected layer. Undo reverses the edit for the whole selection.

Choose a text or appearance style from the library button in its section. Click the pencil to edit the definition. **Update from selection** copies the current layer settings into the draft. Review the affected layer count and save to update the linked layers. Local overrides on other layers are preserved. The document color picker copies just the color. Typography, effects and opacity stay independent.

Use the four rounded squares beside **Fill** or **Stroke** to create, apply and edit document paint styles. A paint style stores the color or gradient independently of the stroke width. Select several compatible shapes to apply the same paint in one undo step. Select characters while editing text to change just their paint.

Click the swatch to choose a solid, linear, radial or angular fill. Click the gradient strip to add or select a stop. Drag a stop or type its position. **Alpha** affects the selected stop. **Opacity** affects the entire gradient. The same controls appear for shape fills, strokes and text gradients. To place a closed stroke inside, outside or across a path, use the button beside the width.

With several closed shapes selected in one group, open **Path operations** beside **Position and size**. Subtraction removes the upper shapes from the bottom one. **As vector mask** hides the upper shapes and puts a separate editable mask on the bottom layer. Use the pen to edit its points. Moving a hidden source shape does not update the mask.

When the bottom toolbar runs out of room, choose **More tools** (…) to access the remaining tools.

Select **Artboard** on a regular canvas to choose a preset, enter a custom size or draw a page. Drag the canvas title to move it. The first completed change converts the original canvas to an artboard. Select a page title to edit its name, coordinates, dimensions and background in Properties. **Crop** still trims the active canvas.

In a project with artboards, an object crossing the edge is clipped to its page. Move it entirely outside to keep it on the workspace. It appears above the page headers in Layers. Drop it on a page or choose **Create Artboard from Selection**. Exporting artboards omits loose objects. Saving a project with workspace objects requires CMPS 29. Older readers cannot open these files. For older projects with an object completely outside its original page, select the layer to reveal its position. Opening a file preserves its original layer tree.

## Layer effects

In **Properties**, click **+** beside **Effects** to add a stroke, shadow, glow or overlay. Adding the same effect twice gives you two independent rows. For example, put a narrow white outside stroke above a wider dark one. Click a row to adjust its settings beside the inspector and use the eye to compare the result. The **…** menu offers **Duplicate**, **Move Up** and **Move Down**. Reset and delete affect just the selected row. A layer can hold up to 64 effects.

Composa first draws outside strokes, outer glows and drop shadows behind the source. It then blends overlays into the source and draws inside strokes, inner shadows and inner glows over it. Within each of these three groups, higher rows appear on top. Moving an effect past a row from another group leaves their relative appearance unchanged.

## Filters

Choose a command from **Filter**. On an editable raster layer the default operation changes pixels. If there is no selection and the layer supports editable filters, turn on **Smart filter** to keep the source pixels and edit the settings later. A pixel selection limits a direct edit to the selected area.

A smart object or an existing smart filter stack uses editable filters automatically. On a text or shape layer, Composa offers to convert the layer to a smart object. Canceling the filter restores the original layer. Editable filters affect the entire source. If you have a selection, Composa asks before applying the filter beyond it. Use a smart filter mask to limit the visible result.

Expand the layer in **Layers** to disable, edit or remove an individual filter. Deleting the final filter on an ordinary raster restores the original pixels. To paint directly on a filtered result, use **Rasterize Layer**.

## Gradients and files

Select a gradient layer or **Gradient Overlay** to edit stops in **Properties**. Click a color swatch to preview a different color on the canvas. Enter accepts it and Escape restores the previous color. Color and opacity stops can be edited separately. The checkerboard shows transparency. **Use foreground / background** restores a two-color gradient.

Save **.cmps** to retain editable effects, filters, masks and shared styles. Composa reads projects with the earlier single-effect format. Ordered stacks, including repeated effects in shared styles, require CMPS 27. Independent paint styles, gradient text and aligned primitive strokes require CMPS 28. Older builds cannot open files that use newer formats. Keep the original file if you need to use an older editor. Check the conversion report when exporting PSD. Features that cannot be represented as editable PSD data can be preserved as rendered pixels.
