"""Static perspective capture using the vendored Panorama Studio renderer."""
import math
import struct
import sys
import types
from pathlib import Path

import numpy as np
import torch
from PIL import Image
from torch.nn.functional import max_pool2d

from moge.utils.projection import depth_map_to_point_map

# The package initializer registers ComfyUI nodes. The core renderer is independent.
suite = types.ModuleType("comfyui_pano_suite")
suite.__path__ = [str(Path(__file__).parent / "vendor/comfyui_pano_suite")]
sys.modules.setdefault("comfyui_pano_suite", suite)
from comfyui_pano_suite.core.mesh_render import MeshItem, mesh_content
from comfyui_pano_suite.core.render import Projection, RenderLayer, SceneSources, render_frame
from comfyui_pano_suite.core.scene_eval import evaluate_scene_state
from comfyui_pano_suite.core.scene_state import load_scene_state
from comfyui_pano_suite.core.state import hex_to_rgb01
from comfyui_pano_suite.core.world import panorama_angles, quaternion_to_rotation


def _mesh(depth, focal, image):
    height, width = depth.shape
    intrinsics = torch.tensor([[focal / width, 0, 0.5], [0, focal / height, 0.5], [0, 0, 1]])
    points = depth_map_to_point_map(depth, intrinsics)
    # Panorama Stickers removes pixels on either side of depth breaks before triangulation.
    extent = max_pool2d(depth[None], 3, 1, 1)[0] + max_pool2d(-depth[None], 3, 1, 1)[0]
    valid = (depth > 0) & (extent <= 0.04 * depth)
    y, x = valid.nonzero(as_tuple=True)
    uvs = torch.stack((x.float() / max(width - 1, 1), y.float() / max(height - 1, 1)), dim=1)
    vertices = points[valid] * points.new_tensor([1, -1, -1])

    indices = torch.full(depth.shape, -1, dtype=torch.long)
    indices[valid] = torch.arange(x.numel())
    corners = torch.stack((indices[:-1, :-1], indices[:-1, 1:], indices[1:, 1:], indices[1:, :-1]), -1)
    quads = corners[(corners >= 0).all(-1)]
    faces = torch.cat((quads[:, [0, 2, 1]], quads[:, [0, 3, 2]]))
    return MeshItem(vertices, faces, uvs, texture=image, unlit=True)


def _output_size(aspect):
    height = math.sqrt(2 * 1024 * 1024 / aspect)
    width = height * aspect
    fit = min(1, 8192 / max(width, height))
    return (max(32, round(width * fit / 32) * 32), max(32, round(height * fit / 32) * 32))


@torch.inference_mode()
def capture(source, destination, pose, map_file, device):
    with Image.open(source) as photo:
        image = torch.from_numpy(np.array(photo.convert("RGB"))).float() / 255
    data = Path(map_file).read_bytes()
    width, height, focal = struct.unpack_from("<iif", data)
    depth = torch.from_numpy(np.frombuffer(data, dtype="<f4", offset=12).reshape(height, width).copy())
    depth = torch.where(torch.isfinite(depth) & (depth > 0), depth, 0)

    flip = np.diag([1.0, -1.0, -1.0])
    yaw, pitch, roll = panorama_angles(flip @ quaternion_to_rotation(pose["rotation"]) @ flip)
    state = load_scene_state({
        "version": 2,
        "camera": {
            "aspect": image.shape[1] / image.shape[0], "projection": "perspective",
            "position": {"value": (flip @ pose["position"]).tolist()},
            "rotation": {"value": {"yaw_deg": yaw, "pitch_deg": pitch, "roll_deg": roll}},
            "fov": {"value": pose["fov"]}, "curve": {"value": 1},
        },
    })
    evaluated = evaluate_scene_state(state, 0, 1, {})
    camera = evaluated["camera"]
    shot_width, shot_height = _output_size(state["camera"]["aspect"])
    projection = Projection.perspective(shot_width, shot_height, camera["hFOV_deg"], 360, camera["curve"])
    content = mesh_content(1, lambda _: _mesh(depth, focal, image))
    layer = RenderLayer(evaluated, SceneSources({}, state["painting"]), content, 0)
    color, _, _ = render_frame([layer], camera, projection, bg=None, bg_color=tuple(hex_to_rgb01("#949494")),
                               device=torch.device(device), cache={})
    result = (color.clamp(0, 1).cpu().numpy() * 255).astype(np.uint8)
    Image.fromarray(result).save(destination)
