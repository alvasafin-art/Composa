import argparse
import json
import struct
import sys
from pathlib import Path


def infer(image, weights):
    import torch
    from comfy.ldm.moge.model import MoGeModel
    from comfy.utils import load_torch_file
    from comfy_extras.nodes_moge import MoGeInference

    try:
        with torch.inference_mode():
            model = MoGeModel(load_torch_file(weights, safe_load=True))
            if getattr(model, "version", None) != "v3":
                raise SystemExit(21)
            geometry, = MoGeInference.execute(model, image, 9, 0, 4, True, True, 3).result
    except torch.OutOfMemoryError:
        raise SystemExit(22)
    return geometry


def depth(source, destination, weights):
    import numpy as np
    import torch

    data = Path(source).read_bytes()
    width, height = struct.unpack_from("<ii", data)
    image = np.frombuffer(data, dtype=np.uint8, offset=8).reshape(3, height, width)
    image = torch.from_numpy(image.copy()).movedim(0, -1).unsqueeze(0).float() / 255
    geometry = infer(image, weights)
    z = geometry["depth"][0].float()
    valid = geometry["mask"][0] & torch.isfinite(z) & (z > 0)
    z = torch.where(valid, z, 0)
    normal = torch.nan_to_num(geometry["normal"][0].float(), nan=0, posinf=0, neginf=0)
    focal = geometry["intrinsics"][0, 0, 0].item() * width
    with open(destination, "wb") as stream:
        stream.write(struct.pack("<f", focal))
        for tensor in (z, normal, valid.float()):
            stream.write(tensor.cpu().numpy().astype("<f4", copy=False).tobytes())


def camera(source, destination, weights, upstream, pose_file, state_file, map_file=None):
    import numpy as np
    import torch
    from PIL import Image

    sys.path.insert(0, str(Path(upstream).resolve()))
    import folder_paths

    folder_paths.set_temp_directory(str(Path(destination).resolve().parent))
    from comfyui_pano_suite.core.world import panorama_angles, quaternion_to_rotation
    from comfyui_pano_suite.studio_node import PanoramaStudioNode

    with Image.open(source) as photo:
        image = torch.from_numpy(np.array(photo.convert("RGB"))).unsqueeze(0).float() / 255
    pose = json.loads(Path(pose_file).read_text(encoding="utf-8"))
    flip = np.diag([1.0, -1.0, -1.0])
    yaw, pitch, roll = panorama_angles(flip @ quaternion_to_rotation(pose["rotation"]) @ flip)
    state = {
        "version": 2,
        "camera": {
            "aspect": image.shape[2] / image.shape[1], "projection": "perspective",
            "position": {"value": (flip @ pose["position"]).tolist()},
            "rotation": {"value": {"yaw_deg": yaw, "pitch_deg": pitch, "roll_deg": roll}},
            "fov": {"value": pose["fov"]}, "curve": {"value": 1},
        },
    }
    state_json = json.dumps(state)
    if state_file:
        Path(state_file).write_text(state_json, encoding="utf-8")
    geometry = read_geometry(image, map_file) if map_file else infer(image, weights)
    with torch.inference_mode():
        _, first_frame, _, _, _ = PanoramaStudioNode.execute(
            background_color="#949494", background_range="360", megapixels=2, multiple=32,
            state_json=state_json, world=geometry,
        ).result
    result = (first_frame[0].clamp(0, 1).cpu().numpy() * 255).astype(np.uint8)
    Image.fromarray(result).save(destination)

def read_geometry(image, map_file):
    import numpy as np
    import torch
    from comfy.ldm.moge.geometry import depth_map_to_point_map

    data = Path(map_file).read_bytes()
    width, height, focal = struct.unpack_from("<iif", data)
    values = np.frombuffer(data, dtype="<f4", offset=12).reshape(1, height, width)
    depth = torch.from_numpy(values.copy())
    mask = torch.isfinite(depth) & (depth > 0)
    intrinsics = torch.tensor([[[focal / width, 0.0, 0.5], [0.0, focal / height, 0.5], [0.0, 0.0, 1.0]]])
    points = depth_map_to_point_map(depth, intrinsics)
    points = torch.where(mask[..., None], points, torch.inf)
    return {"image": image, "points": points, "depth": depth, "mask": mask, "intrinsics": intrinsics}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("comfy_root")
    sub = parser.add_subparsers(dest="mode", required=True)
    analyze = sub.add_parser("depth")
    analyze.add_argument("source")
    analyze.add_argument("destination")
    analyze.add_argument("weights")
    render = sub.add_parser("camera")
    for argument in ("source", "destination", "weights", "upstream", "pose"):
        render.add_argument(argument)
    render.add_argument("--state")
    render.add_argument("--map")
    args = parser.parse_args()
    sys.argv[:] = [sys.argv[0]]
    sys.path.insert(0, str(Path(args.comfy_root).resolve()))
    try:
        if args.mode == "depth":
            depth(args.source, args.destination, args.weights)
        else:
            camera(args.source, args.destination, args.weights, args.upstream, args.pose, args.state, args.map)
    except ImportError as error:
        import traceback
        traceback.print_exc()
        raise SystemExit(21 if error.name in {"comfy.ldm.moge.model", "comfy_extras.nodes_moge"} else 20)


if __name__ == "__main__":
    main()
