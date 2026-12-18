"""Offline MediaPipe and BiRefNet inference over a private stdio pipe."""
import base64
import contextlib
import io
import json
import sys
import traceback

import numpy as np
from PIL import Image


class SelectionWorker:
    def __init__(self, gpu):
        self.gpu = gpu
        self.segmenter = None
        self.magic_path = None
        self.image_key = None
        self.matte_model = None
        self.matte_path = None
        self.matte_cache = None

    def select(self, image, path, key, prompt):
        import mediapipe as mp
        from mediapipe.tasks.python.vision.interactive_segmenter import BrushMode, Stroke, StrokePoint

        if self.magic_path != path:
            if self.segmenter is not None:
                self.segmenter.close()
            options = mp.tasks.vision.InteractiveSegmenterOptions(
                base_options=mp.tasks.BaseOptions(model_asset_path=path, delegate=mp.tasks.BaseOptions.Delegate.CPU))
            self.segmenter = mp.tasks.vision.InteractiveSegmenter.create_from_options(options)
            self.magic_path = path
            self.image_key = None
        if self.image_key != key:
            self.segmenter.set_image(mp.Image(image_format=mp.ImageFormat.SRGB, data=np.asarray(image)))
            self.image_key = key
        if len(prompt) == 2:
            x, y = prompt
            stroke = Stroke(BrushMode.POSITIVE, [StrokePoint(x, y)], True)
        else:
            left, top, right, bottom = prompt
            corners = ((left, top), (right, top), (right, bottom), (left, bottom), (left, top))
            stroke = Stroke(BrushMode.LASSO, [StrokePoint(x, y) for x, y in corners], True)
        alpha = self.segmenter.segment([stroke]).numpy_view().copy().squeeze()
        return (alpha > .5).astype(np.uint8)*255, "CPU"

    def matte(self, image, path, key):
        import torch
        from safetensors.torch import load_file
        from birefnet_v1.birefnet import BiRefNet, BiRefNetConfig

        if self.matte_path != path:
            torch.set_num_threads(4)
            self.device = "cuda" if self.gpu and torch.cuda.is_available() else "cpu"
            self.dtype = torch.float16 if self.device == "cuda" else torch.float32
            model = BiRefNet(config=BiRefNetConfig(bb_pretrained=False))
            model.load_state_dict(load_file(path), strict=True)
            self.matte_model = model.to(device=self.device, dtype=self.dtype).eval()
            self.matte_path = path
            self.matte_cache = None
        if self.matte_cache is not None and key == self.matte_cache[0]:
            return self.matte_cache[1]
        rgb = np.asarray(image.resize((1024, 1024), Image.Resampling.BILINEAR), np.float32)/255.
        mean = np.asarray((.485, .456, .406), np.float32)
        std = np.asarray((.229, .224, .225), np.float32)
        nchw = np.ascontiguousarray(((rgb-mean)/std).transpose(2, 0, 1)[None])
        with torch.inference_mode():
            result = self.matte_model(torch.from_numpy(nchw).to(self.device, self.dtype))[-1]
            alpha = result.float().sigmoid()[0, 0].cpu().numpy()
        alpha = np.asarray(Image.fromarray(alpha).resize(image.size, Image.Resampling.BILINEAR))
        if not np.isfinite(alpha).all():
            raise ValueError("BiRefNet returned an invalid alpha value.")
        result = np.rint(np.clip(alpha, 0, 1)*255).astype(np.uint8), "GPU" if self.device == "cuda" else "CPU"
        self.matte_cache = (key, result)
        return result


def main():
    pipe = sys.stdout
    worker = SelectionWorker(len(sys.argv) > 1 and sys.argv[1] == "gpu")
    with contextlib.redirect_stdout(sys.stderr):
        for line in sys.stdin:
            try:
                request = json.loads(line)
                rgb = request["rgb"]
                with Image.open(io.BytesIO(base64.b64decode(rgb, validate=True))) as source:
                    image = source.convert("RGB")
                path = request["model"]
                if request["operation"] == "select":
                    alpha, device = worker.select(image, path, rgb, request["prompt"])
                elif request["operation"] == "matte":
                    alpha, device = worker.matte(image, path, rgb)
                else:
                    raise ValueError("Unknown local selection operation.")
                if alpha.shape != (image.height, image.width):
                    raise ValueError("The local model returned a mismatched image size.")
                reply = {"alpha": base64.b64encode(alpha.tobytes()).decode("ascii"), "device": device}
            except ModuleNotFoundError as error:
                reply = {"error": f"The local selection runtime is missing {error.name}. Run the selection runtime setup."}
            except Exception as error:
                traceback.print_exc()
                reply = {"error": str(error)}
            print(json.dumps(reply, separators=(",", ":")), file=pipe, flush=True)
    if worker.segmenter is not None:
        worker.segmenter.close()


if __name__ == "__main__":
    main()
