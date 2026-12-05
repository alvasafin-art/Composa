"""Camera projection with normalized intrinsics and pixel-center sampling."""
import torch


def intrinsics_from_focal_center(fx, fy, cx, cy):
    zero, one = torch.zeros_like(fx), torch.ones_like(fx)
    return torch.stack((fx, zero, zero + cx, zero, fy, zero + cy, zero, zero, one), -1).unflatten(-1, (3, 3))


def depth_map_to_point_map(depth, intrinsics):
    height, width = depth.shape[-2:]
    u = (torch.arange(width, device=depth.device, dtype=depth.dtype) + 0.5) / width
    v = (torch.arange(height, device=depth.device, dtype=depth.dtype) + 0.5) / height
    x = (u - intrinsics[..., 0, 2, None, None]) / intrinsics[..., 0, 0, None, None]
    y = (v[:, None] - intrinsics[..., 1, 2, None, None]) / intrinsics[..., 1, 1, None, None]
    return torch.stack((depth * x, depth * y, depth), -1)
