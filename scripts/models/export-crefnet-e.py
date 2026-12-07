#!/usr/bin/env python3
"""Export the official CRefNet-E checkpoint as a fixed-size Composa ONNX model."""
import argparse
import hashlib
from pathlib import Path
import pickle
import sys
from types import ModuleType

import torch


class CheckpointUnpickler(pickle.Unpickler):
    allowed = {
        ('numpy.core.multiarray', 'scalar'), ('numpy', 'dtype'), ('yacs.config', 'CfgNode'),
        ('collections', 'OrderedDict'), ('torch._utils', '_rebuild_tensor_v2'),
        ('_codecs', 'encode'), ('__builtin__', 'set'),
    }

    def find_class(self, module, name):
        if (module, name) not in self.allowed:
            raise pickle.UnpicklingError(f'Unexpected checkpoint type: {module}.{name}')
        return super().find_class(module, name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path, help='Official CRefNet source checkout')
    parser.add_argument('checkpoint', type=Path, help='Official crefnet-e.pt checkpoint')
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    expected = '82f21330916dc5d42e674f00b1d46f45277481caed8a7cc962419013ab1eac43'
    if hashlib.sha256(args.checkpoint.read_bytes()).hexdigest() != expected:
        parser.error('The checkpoint does not match the official CRefNet-E archive.')
    sys.path.insert(0, str(args.source.resolve()))
    from configs.config import get_cfg_defaults
    from modeling import get_models

    torch.set_num_threads(4)
    config = get_cfg_defaults()
    config.merge_from_file(str(args.source / 'configs/crefnet-e.yaml'))
    config.TRAIN.use_checkpoint_tool = False
    config.freeze()
    network = get_models.get(config)
    # The official archive also includes the original training configuration.
    checkpoint_reader = ModuleType('checkpoint_reader')
    checkpoint_reader.Unpickler = CheckpointUnpickler
    checkpoint = torch.load(args.checkpoint, map_location='cpu', pickle_module=checkpoint_reader, weights_only=False)
    state = next(checkpoint[key] for key in ('model_state_dict', 'state_dict', 'params') if key in checkpoint)
    network.load_state_dict(state, strict=True)

    class Maps(torch.nn.Module):
        def __init__(self, model):
            super().__init__()
            self.model = model

        def forward(self, rgb):
            maps = self.model(rgb, mode='IID', resize_input=False, output_original_size=False)
            return torch.cat((maps['pred_R'], maps['pred_S']), dim=1)

    args.output.parent.mkdir(parents=True, exist_ok=True)
    with torch.no_grad():
        torch.onnx.export(Maps(network).eval(), torch.zeros(1, 3, 448, 448), str(args.output),
                          input_names=['rgb'], output_names=['maps'], opset_version=17, dynamo=False)
    print(hashlib.sha256(args.output.read_bytes()).hexdigest(), args.output)


if __name__ == '__main__':
    main()
