# Ideogram 4.6 dev

Choose **Ideogram 4.6 dev** in the image model list for Generate Image, Image Edit, Generative Fill, Harmonize or Match to Scene. This pack uses local ComfyUI nodes. Tested with ComfyUI 0.48.0 and the three assets in [manifest.json](manifest.json). Select alternate loader files in AI settings if your installation uses different names.

The default sampler is Euler with 12 steps and the 4.6 schedule (mu 1.25, standard deviation 2.25, alpha 0.25). The model receives the original first, followed by attached references in UI order. With **Pixel Perfect**, Composa extends edges and runs Composa Auto locally after decoding. Turning it off restores the standard Snapback workflow. Masked fill also supplies a clean VAE latent and noise mask, then applies the editor's output mask. Scene edits bypass Snapback so small lighting changes reach the shadow extractor, with a separate VAE reconstruction for alignment.

## Prompting and regions

Magic Prompt is off by default. Enable it in the AI panel's model settings to rewrite plain text locally in the ComfyUI workflow. Install [the official Magic Prompt LoRA](https://huggingface.co/ideogram-ai/Ideogram-4.6-dev-Comfy/tree/main/loras) in ComfyUI's `models/loras` directory to use it. Structured captions go straight to the text encoder so layout coordinates are preserved. The separate Composa prompt enhancer remains available.

* For generation, describe the scene and place objects in boxes. Composa writes normalized top, left, bottom, right coordinates into the layout caption.
* In Image Edit, Coordinates sends each region as an edit instruction with a numeric bbox, normalized to the padded image on a 0–1000 scale. The local ComfyUI encoder accepts this extension to the official instruction caption. Masked Generative Fill describes its regions in words and percentages. Mark source image draws guides that can leave artifacts. Use a selection for hard spatial limits.
* Preserve exact lettering in double quotes. Keep explicit color values unchanged.

See the [official prompting guide](https://github.com/ideogram-oss/ideogram4.6/blob/main/docs/prompting.md) and [ComfyUI weights](https://huggingface.co/ideogram-ai/Ideogram-4.6-dev-Comfy).

## Reproducing the live tests

Set `COMPOSA_TEST_MAGIC_PROMPT=1` to test Magic Prompt with the installed LoRA. Run again with this variable unset to use the same seed and original prompt without rewriting.

Run QwenIntegrationLiveTests with COMPOSA_QWEN_INTEGRATION_URL set to your local server, COMPOSA_QWEN_INTEGRATION_INPUT pointing to the lighting fixtures and COMPOSA_QWEN_INTEGRATION_OUTPUT pointing to a new folder per model. Set COMPOSA_TEST_ENGINE to the pack id and optionally COMPOSA_TEST_UNET to the installed diffusion filename. Use COMPOSA_QWEN_INTEGRATION_CASES=edit,style,fill,recolor,box,boxes,overlay for the four-model comparison. For Ideogram add generate,layout. For Qwen and Ideogram add indoor-diffuse,outdoor-sun. Use seed 73 and a 768 × 576 canvas as defined in the test. Each run saves the submitted graph, source, output, project and metrics.
