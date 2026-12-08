"""Depth discontinuities for Panorama camera triangulation."""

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


def clean_disparity(depth, focal, guide):
    """Collapse short, monotone ramps bracketed by two supporting disparity plateaus."""
    valid = torch.isfinite(depth) & (depth > 0)
    disparity = torch.where(valid, depth.reciprocal(), 0)
    scale = disparity / focal
    selected = disparity
    strongest = torch.zeros_like(disparity)
    # Perspective planes are linear in disparity, even when their metric
    # depth gradients grow rapidly at grazing view angles.
    for axis in (0, 1):
        previous = _shift(disparity, -1, axis)
        following = _shift(disparity, 1, axis)
        direction = torch.sign(following - previous)
        slope = torch.minimum((disparity - previous) * direction, (following - disparity) * direction)
        candidate = valid & (previous > 0) & (following > 0) & (slope > scale)
        threshold = torch.maximum(scale, slope / 3)

        def plateau(sign):
            stop = torch.zeros_like(disparity, dtype=torch.int32)
            support = disparity
            color = guide
            active = candidate
            previous_value = disparity
            for distance in range(1, 9):
                current = _shift(disparity, sign * distance, axis)
                moving = (current - previous_value) * direction * sign >= threshold
                finished = active & (current > 0) & ~moving
                stop = torch.where(finished, distance - 1, stop)
                support = torch.where(finished, previous_value, support)
                color = torch.where(finished[..., None], _shift(guide, sign * (distance - 1), axis), color)
                active = active & (current > 0) & moving
                previous_value = current
            return stop, support, color

        left, a, color_a = plateau(-1)
        right, b, color_b = plateau(1)
        strength = abs(b - a)
        replace = (left > 0) & (right > 0) & (left + right <= 8) & (strength > torch.maximum(3 * scale, strongest))
        split = torch.where(abs(disparity - a) <= abs(disparity - b), a, b)
        color_axis = F.normalize(color_b - color_a, dim=-1)
        color_strength = torch.full_like(disparity, 4 / 255)
        for offset in range(-7, 7):
            start = _shift(guide, offset, axis)
            end = _shift(guide, offset + 1, axis)
            contrast = ((end - start) * color_axis).sum(-1)
            edge = (offset >= -left) & (offset < right) & (contrast > color_strength)
            split = torch.where(edge, a if offset >= 0 else b, split)
            color_strength = torch.where(edge, contrast, color_strength)
        selected = torch.where(replace, split, selected)
        strongest = torch.where(replace, strength, strongest)

    # Reject isolated second-derivative spikes only if the two supporting
    # neighbors agree. A genuine step has different flanking disparities.
    outlier = valid.clone()
    for axis in (0, 1):
        previous = _shift(selected, -1, axis)
        following = _shift(selected, 1, axis)
        outlier &= (previous > 0) & (following > 0) & (abs(previous - following) <= 3 * scale) & (
            abs(previous + following - 2 * selected) > 6 * scale)
    return torch.where(valid & ~outlier, selected, 0)


def connected_edges(points, axis, focal):
    """Test edge continuity by extrapolating the 3D surface on either side in inverse depth."""
    depth = points[..., 2].movedim(axis, -1)
    rho = torch.where(depth > 0, depth.reciprocal(), 0)
    left, right = rho[..., :-1], rho[..., 1:]
    previous = _shift(rho, -1, -1)[..., :-1]
    following = _shift(rho, 1, -1)[..., 1:]
    # The projected footprint scales as Z / f. Divide by Z² for disparity units.
    tolerance = 3 * torch.maximum(left, right) / focal
    jump = abs(right - left)
    continues_left = (previous > 0) & (abs(right - (2 * left - previous)) <= tolerance)
    continues_right = (following > 0) & (abs(left - (2 * right - following)) <= tolerance)
    return ((left > 0) & (right > 0) & ((jump <= tolerance) | continues_left | continues_right)).movedim(-1, axis)
