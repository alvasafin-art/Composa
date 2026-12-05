"""Use the installed Linux accelerator for Composa's verified ONNX models."""
import base64
from collections import OrderedDict
import json
import os
from pathlib import Path
import struct
import sys
from tempfile import TemporaryDirectory

if sys.argv[2] == "serve":
    protocol = os.fdopen(os.dup(sys.stdout.fileno()), "wb")
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())

import numpy as np

# Load the CUDA libraries from the same runtime as PyTorch before loading ORT.
if sys.argv[1] == "cuda":
    import torch

import onnxruntime as ort

PROVIDERS = {
    "cuda": [("CUDAExecutionProvider", {})],
    "rocm": [("MIGraphXExecutionProvider", {}), ("ROCMExecutionProvider", {})],
    "xpu": [("OpenVINOExecutionProvider", {"device_type": "GPU", "precision": "FP32"})],
}
CPU = "CPUExecutionProvider"
# ONNX IR 8 / opset 13. One MatMul of a 2x2 input with itself.
PROBE = "CAg6RAoRCgFYCgFYEgFZIgZNYXRNdWwSBXByb2JlWhMKAVgSDgoMCAESCAoCCAIKAggCYhMKAVkSDgoMCAESCAoCCAIKAggCQgIQDQ=="


class Model:
    def __init__(self, source, provider, configuration):
        self.provider = provider
        if self.provider not in ort.get_available_providers():
            raise RuntimeError(f"{self.provider} is missing from the installed runtime.")
        self.profile = TemporaryDirectory(prefix="composa-onnx-")
        self.cpu_nodes = None
        try:
            options = ort.SessionOptions()
            options.intra_op_num_threads = min(8, os.cpu_count() or 1)
            options.inter_op_num_threads = 1
            options.enable_profiling = True
            options.profile_file_prefix = str(Path(self.profile.name) / "profile")
            options.log_severity_level = 3
            self.session = ort.InferenceSession(source, sess_options=options,
                                                providers=[(self.provider, configuration), CPU])
            self.session.disable_fallback()
            if self.provider not in self.session.get_providers():
                raise RuntimeError(f"{self.provider} could not initialize. Check the graphics driver and libraries.")
        except Exception:
            self.profile.cleanup()
            raise

    def run(self, inputs, outputs):
        values = {name or self.session.get_inputs()[0].name: value for name, value in inputs}
        if outputs is None:
            outputs = [self.session.get_outputs()[0].name]
        try:
            result = self.session.run(outputs, values)
        except Exception:
            self.profile.cleanup()
            raise
        if self.cpu_nodes is None:
            try:
                events = json.loads(Path(self.session.end_profiling()).read_text(encoding="utf-8"))
                used = {event.get("args", {}).get("provider") for event in events if event.get("cat") == "Node"}
                if self.provider not in used:
                    raise RuntimeError(f"{self.provider} did not execute this model on the GPU.")
                self.cpu_nodes = CPU in used
            finally:
                self.profile.cleanup()
        return result


def load_and_run(device, path, inputs, outputs):
    errors = []
    for provider, configuration in PROVIDERS[device]:
        try:
            model = Model(path, provider, configuration)
            return model, model.run(inputs, outputs)
        except Exception as error:
            errors.append(f"{provider}: {error}")
    raise RuntimeError("\n".join(errors))


def send(stream, value):
    data = json.dumps(value, ensure_ascii=True).encode("ascii")
    stream.write(struct.pack("<I", len(data)))
    stream.write(data)


def read(stream, size):
    data = stream.read(size)
    if len(data) != size:
        raise EOFError("Incomplete tensor message.")
    return data


def serve(device):
    models = OrderedDict()
    source, response = sys.stdin.buffer, protocol
    while header := source.read(4):
        request = json.loads(read(source, struct.unpack("<I", header)[0]))
        inputs = []
        for field in request["Inputs"]:
            dtype = np.dtype("<f4" if field["Type"] == "float32" else "<i8")
            data = read(source, field["Length"] * dtype.itemsize)
            inputs.append((field["Name"], np.frombuffer(data, dtype=dtype).reshape(field["Shape"])))
        path = request["Model"]
        try:
            model = models.pop(path, None)
            if model is None:
                model, outputs = load_and_run(device, path, inputs, request["Outputs"])
            else:
                outputs = model.run(inputs, request["Outputs"])
            models[path] = model
            if len(models) > 2:
                models.popitem(last=False)
        except Exception as error:
            send(response, {"Error": str(error)})
        else:
            send(response, {"Provider": model.provider, "CpuNodes": model.cpu_nodes, "Shapes": [value.shape for value in outputs]})
            for value in outputs:
                response.write(np.ascontiguousarray(value, dtype="<f4").tobytes())
        response.flush()


if __name__ == "__main__":
    if sys.argv[2] == "probe":
        test, outputs = load_and_run(sys.argv[1], base64.b64decode(PROBE),
                                     [("X", np.ones((2, 2), dtype=np.float32))], ["Y"])
        if not np.all(outputs[0] == 2):
            raise RuntimeError("The GPU returned an incorrect result.")
        print(test.provider)
    else:
        serve(sys.argv[1])
