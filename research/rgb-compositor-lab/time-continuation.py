from pathlib import Path
import importlib.util
import json
from time import perf_counter
import numpy as np
import psutil
from PIL import Image

root=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location("continuation",root/"continue.py")
stage=importlib.util.module_from_spec(spec)
spec.loader.exec_module(stage)
stage.cv2.setNumThreads(6)
stage.show=lambda *_:None
stage.write_coverage=lambda *_:None
metrics={}
for case in stage.CASES:
    key=case["Id"]
    folder=root/"results"/key
    start=perf_counter()
    w,h,primary,optical=stage.read_coverage(folder/"depth16.dcov")
    with Image.open(folder/"original.png") as im:
        srgb=np.asarray(im.convert("RGB"),dtype=np.float32)/255
    normal,metric,valid,ratio=stage.nearest_camera(folder/"shared.map",w,h)
    lin=stage.decode(srgb)
    prep_ms=(perf_counter()-start)*1000
    out={}
    for tag in ("auto","click") if case["Synthetic"] else ("auto","click","box"):
        a=np.fromfile(folder/f"{tag}-alpha.raw",np.uint8).reshape(h,w)/np.float32(255)
        records=[stage.make_candidate(case,folder,tag,a,primary,optical,lin,srgb,normal,metric,valid,ratio)["seconds"]*1000 for _ in range(2)]
        out[tag]={"measurements_ms":records,"median_ms":float(np.median(records))}
    metrics[key]={"input_load_and_decode_ms":prep_ms,"variants":out}
peak=psutil.Process().memory_info().peak_wset
(root/"continuation-timing.json").write_text(json.dumps({"peak_working_set_bytes":peak,"cases":metrics},indent=2),encoding="utf8")
