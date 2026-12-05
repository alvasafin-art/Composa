"""Sparse inference operators for the MoGe-3 decoder using standard PyTorch."""
from collections import namedtuple
from itertools import product

import torch
import torch.nn.functional as F
from torch import nn


NeighborCache = namedtuple("NeighborCache", "T")


def neighbors(coords, shape, kernel_size):
    height, width, layers = shape[1:4]
    batch, row, col, z = coords.long().unbind(1)
    keys = ((batch * height + row) * width + col) * layers + z
    keys, order = keys.sort()
    radius = kernel_size // 2
    offsets = range(-radius, radius + 1)
    pairs = []
    for dy, dx, dz in product(offsets, repeat=3):
        target = keys.new_tensor(dy * width * layers + dx * layers + dz)
        query_keys = ((batch * height + row) * width + col) * layers + z + target
        match = torch.searchsorted(keys, query_keys).clamp_max_(keys.numel() - 1)
        valid = (keys[match] == query_keys) & (row + dy >= 0) & (row + dy < height)
        valid &= (col + dx >= 0) & (col + dx < width) & (z + dz >= 0) & (z + dz < layers)
        destination = valid.nonzero().flatten()
        pairs.append((destination, order[match[destination]]))
    return pairs


class SubmanifoldConv3d(nn.Module):
    def __init__(self, in_channels, out_channels, kernel_size, algorithm=None):
        super().__init__()
        self.kernel_size = kernel_size
        self.weight = nn.Parameter(torch.empty(out_channels, kernel_size, kernel_size, kernel_size, in_channels))
        self.bias = nn.Parameter(torch.empty(out_channels))

    def forward(self, features, coords, shape, neighbor_cache=None):
        if neighbor_cache is None:
            neighbor_cache = neighbors(coords, shape, self.kernel_size)
        result = self.bias.to(features).expand(features.shape[0], -1).clone()
        for weight, (destination, source) in zip(self.weight.flatten(1, 3).unbind(1), neighbor_cache):
            for start in range(0, source.numel(), 65_536):
                values = F.linear(features[source[start:start + 65_536]], weight.contiguous())
                result.index_add_(0, destination[start:start + 65_536], values.to(result.dtype))
        return result, neighbor_cache


class SparsePool3d(nn.Module):
    def __init__(self, kernel_size, stride, reduce):
        super().__init__()
        self.stride = stride

    def forward(self, features, coords, shape, output_shape):
        parents = coords.clone()
        parents[:, 1:] //= self.stride
        parents, inverse, counts = torch.unique(parents, dim=0, return_inverse=True, return_counts=True)
        pooled = features.new_zeros((parents.shape[0], features.shape[1]))
        pooled.index_add_(0, inverse, features)
        pooled /= counts[:, None]
        return pooled, parents, output_shape, NeighborCache(inverse)


class SparseUpsample3d(nn.Module):
    def __init__(self, scale_factor, mode):
        super().__init__()

    def forward(self, features, coords, shape, output_coords, output_shape, neighbor_cache):
        return features[neighbor_cache], output_coords, output_shape, None
