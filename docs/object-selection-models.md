# Object Selection

Click a subject, draw a box around it, or use **Find object** after marking an area. The box guides MagicTouch V2 INT8 in MediaPipe. **Sample all layers** selects between the active layer and the visible composition. An interrupted or stale result is discarded. A completed selection is one undo step.

- **Normal** keeps the object shape from MagicTouch and uses BiRefNet V1 Lite Matting in ONNX Runtime at the edge.
- **Hair and fur** uses a wider refinement zone and preserves partial coverage around hair and fur.
- **Fine details and text** uses a narrow edge zone and the editor’s RGB text and graphic routines.
- **Refine openings** is available once there is a selection. It applies BiRefNet V2 Lite DIS5K FP16 inside the selection and preserves the contour. It is a separate undoable action.

**Filter → Remove Background** uses BiRefNet V2 Lite DIS5K FP16 in one step. It updates the alpha of the active raster layer in one undo step. Choose a model pack on first launch or install individual weights in **Settings → Models → Composa**. Composa ships the native MediaPipe and ONNX Runtime libraries. These tools work offline after downloading the weights and require no Python environment. MagicTouch uses the CPU. On Windows, BiRefNet can use DirectML with CPU fallback. On Linux, these models use native ONNX Runtime on the CPU. MediaPipe uses the system EGL and OpenGL ES libraries on Linux. [Model notices](../packaging/THIRD-PARTY-NOTICES.txt)

## Moving a subject to another background

After local object selection, **Layer via Copy** (Ctrl+J), **Copy** and **Copy Merged** recover foreground colour where the photograph mixed the subject with the old backdrop. The new cutout carries the recovered RGB and the selection alpha. Already translucent input pixels keep their existing colour.

**Add Layer Mask** uses the selection as coverage and preserves the layer's original RGB, alpha and profile. To remove colour from the original backdrop in a separate cutout, open **Select and Mask** and raise **Decontaminate**. This selects **New layer with mask** and preserves the original pixels on their own layer. Use **Keep edge** to retain the current selection coverage when cleaning the colours.

BiRefNet variants appear when the connected ComfyUI server offers them. A click selects the entire server matte. A box sends the boxed area and places the returned coverage back into that area. This path preserves the server's soft coverage. It also supports explicit colour recovery in **Select and Mask**.

For examples, settings and a reproducible comparison of clicks and boxes, see the [Studio 16.7 object selection study (Russian)](https://github.com/alvasafin-art/Composa/blob/v1.3.0-preview.4.studio.16.7/docs/object-selection-study.md).
