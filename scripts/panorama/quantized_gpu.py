"""Native low-bit Linear kernels for GPU backends that implement the ATen operators."""
from time import perf_counter

import torch
from torch import nn
from torch.nn import functional as F


class PackedLinear(nn.Module):
    def __init__(self, weight, bias, bits):
        super().__init__()
        rows, cols = weight.shape
        self.bits = bits
        self.outputs = rows
        self.inputs = cols
        self.register_buffer("bias", bias)
        if bits == 8:
            scale = weight.float().abs().amax(dim=1).clamp_min(1e-10) / 127
            packed = (weight.float() / scale[:, None]).round().clamp(-127, 127).to(torch.int8)
            self.register_buffer("quantized", packed)
            self.register_buffer("scale", scale.half())
        else:
            self.group = 128
            groups = weight.float().reshape(rows, -1, self.group)
            low, high = groups.amin(dim=2), groups.amax(dim=2)
            scale = ((high - low) / 15).clamp_min(1e-8)
            q = ((groups - low[..., None]) / scale[..., None]).round().clamp(0, 15).to(torch.uint8).reshape(rows, cols)
            packed = torch._convert_weight_to_int4pack((q[:, ::2] << 4) | q[:, 1::2], 8)
            self.register_buffer("packed", packed)
            self.register_buffer("params", torch.stack([scale, low + scale * 8], dim=-1).transpose(0, 1).contiguous().bfloat16())

    def forward(self, x):
        flat = x.reshape(-1, self.inputs)
        if self.bits == 8:
            out = torch._weight_int8pack_mm(flat.half().contiguous(), self.quantized, self.scale).to(x.dtype)
        else:
            out = torch._weight_int4pack_mm(flat.bfloat16().contiguous(), self.packed, self.group, self.params).to(x.dtype)
        if self.bias is not None:
            out = out + self.bias.to(x.dtype)
        return out.reshape(*x.shape[:-1], self.outputs)


@torch.no_grad()
def accelerate_linears(module, bits, quantized_only=False):
    replaced = 0
    cached = 0
    unavailable = set()
    fast = {}
    generator = torch.Generator().manual_seed(127)
    def elapsed(fn, sync):
        fn()
        sync()
        start = perf_counter()
        for _ in range(6):
            fn()
        sync()
        return perf_counter() - start
    for name, layer in list(module.named_modules()):
        if quantized_only and isinstance(layer, nn.Conv2d) and hasattr(layer.weight, "qtype"):
            # Keep packed weights on small adapters. With ample room, cache the exact
            # FP16 convolution once instead of unpacking it for each diffusion step.
            device = layer.weight.device
            backend = torch.cuda if device.type == "cuda" else torch.xpu if device.type == "xpu" else None
            if backend is not None and hasattr(backend, "mem_get_info"):
                free, total = backend.mem_get_info(device)
                if free > max(3 * 1024**3, total // 3) + layer.weight.numel() * 2:
                    conv = nn.Conv2d(layer.in_channels, layer.out_channels, layer.kernel_size, layer.stride,
                                     layer.padding, layer.dilation, layer.groups, layer.bias is not None,
                                     layer.padding_mode, device="meta")
                    state = {"weight": layer.weight.dequantize().half()}
                    if layer.bias is not None:
                        state["bias"] = layer.bias.half()
                    conv.load_state_dict(state, assign=True)
                    module.set_submodule(name, conv)
                    cached += 1
            continue
        if not isinstance(layer, nn.Linear) or not name:
            continue
        weight = layer.weight
        if weight.device.type not in ("cuda", "xpu") or (quantized_only and not hasattr(weight, "qtype")):
            continue
        shape = tuple(weight.shape)
        if (not quantized_only and fast.get(shape) is False) or shape in unavailable or shape[0] % 16 or shape[1] % (128 if bits == 4 else 16):
            continue
        dense = weight.dequantize() if hasattr(weight, "qtype") else weight.detach()
        try:
            packed = PackedLinear(dense, layer.bias, bits)
            # Verify the device kernel and its packing convention before replacing this layer.
            probe = torch.randn((64, shape[1]), generator=generator).to(device=dense.device, dtype=torch.float16)
            ref = F.linear(probe.float(), dense.float(), None if layer.bias is None else layer.bias.float())
            answer = packed(probe).float()
            error = (answer - ref).norm() / ref.norm().clamp_min(1e-5)
            accurate = torch.isfinite(error) and error.item() <= (0.01 if bits == 8 else 0.025)
            if shape not in fast:
                sample = probe.repeat(8, 1)
                half = dense.half()
                bias = None if layer.bias is None else layer.bias.half()
                sync = torch.cuda.synchronize if dense.device.type == "cuda" else torch.xpu.synchronize
                native_time = elapsed(lambda: packed(sample), sync)
                dense_time = elapsed(lambda: F.linear(sample, half, bias), sync)
                fast[shape] = native_time < dense_time * 0.95
            if not accurate or not fast[shape]:
                # Materialize once: a portable quantized module can otherwise unpack
                # the same matrix at every diffusion step.
                if quantized_only and dense.device.type == "cuda" and torch.cuda.mem_get_info()[0] > 3 * 1024**3:
                    linear = nn.Linear(shape[1], shape[0], bias=layer.bias is not None, device="meta")
                    state = {"weight": dense.half()}
                    if layer.bias is not None:
                        state["bias"] = layer.bias.half()
                    linear.load_state_dict(state, assign=True)
                    module.set_submodule(name, linear)
                continue
        except (RuntimeError, NotImplementedError, AttributeError):
            unavailable.add(shape)
            continue
        module.set_submodule(name, packed)
        replaced += 1
    print(f"Composa native GPU {bits}-bit linear kernels: {replaced}", flush=True)
    if cached:
        print(f"Composa cached GPU convolution weights: {cached}", flush=True)
    return replaced
