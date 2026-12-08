"""Edge-aware operations on a pinhole camera's metric point and disparity maps."""

import torch
import torch.nn.functional as F


def _shift(values, offset, axis):
    """Read the neighboring sample, with zero denoting missing data at the image boundary."""
    values = values.movedim(axis, -1)
    width = values.shape[-1]
    if abs(offset) >= width:
        return torch.zeros_like(values).movedim(-1, axis)
    if offset > 0:
        result = F.pad(values[..., offset:], (0, offset))
    elif offset < 0:
        result = F.pad(values[..., :width + offset], (-offset, 0))
    else:
        result = values
    return result.movedim(-1, axis)


def fuse_normals(points, normals, valid, focal):
    """Retain the head's low-frequency orientation and add curvature from the refined points."""
    valid = valid & torch.isfinite(points).all(-1)
    points = torch.where(valid[..., None], points, 0)
    base = F.normalize(torch.nan_to_num(normals), dim=-1)
    z = points[..., 2]
    disparity = torch.where(valid, z.reciprocal(), 0)
    footprint = 3 * disparity / focal

    def tangent(axis):
        before = _shift(points, -1, axis)
        after = _shift(points, 1, axis)
        near = _shift(disparity, -1, axis)
        far = _shift(disparity, 1, axis)
        incoming = abs(disparity - near)
        outgoing = abs(far - disparity)
        use_next = (far > 0) & ((near == 0) | (incoming > 2 * outgoing + footprint))
        use_previous = (near > 0) & ((far == 0) | (outgoing > 2 * incoming + footprint))
        supported = valid & ((near > 0) | (far > 0))
        difference = torch.where(use_next[..., None], after - points, after - before)
        return torch.where(use_previous[..., None], points - before, difference), supported

    horizontal, support_x = tangent(1)
    vertical, support_y = tangent(0)
    cross = torch.linalg.cross(horizontal, vertical)
    supported = support_x & support_y & (torch.linalg.vector_norm(cross, dim=-1) > 1e-12)
    geometric = F.normalize(cross, dim=-1)
    orientation = torch.where((base != 0).any(-1, keepdim=True), base, -points)
    geometric = torch.where(((geometric * orientation).sum(-1) < 0)[..., None], -geometric, geometric)
    # The same normalized binomial weights are used for both bands. Mask out
    # unavailable samples so an invalid pixel cannot bend the adjacent normals.
    kernel = points.new_tensor([1., 2., 3., 2., 1.])
    window = (kernel[:, None] * kernel[None, :])[None, None]

    def low_pass(field, mask):
        planes = (field * mask[..., None]).permute(2, 0, 1)[None]
        total = F.conv2d(planes, window.expand(3, -1, -1, -1), padding=2, groups=3)
        mass = F.conv2d(mask[None, None].to(field.dtype), window, padding=2)
        return (total / mass.clamp_min(1))[0].permute(1, 2, 0)

    low = low_pass(base, valid & (base != 0).any(-1))
    high = geometric - low_pass(geometric, supported)
    fused = F.normalize(low + high, dim=-1)
    return torch.where(supported[..., None], fused, base)
