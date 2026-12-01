from __future__ import annotations

import hashlib
import json
from pathlib import Path
import struct
from time import perf_counter
import cv2
import numpy as np
from PIL import Image,ImageDraw

ROOT=Path(__file__).resolve().parent
CASES=json.loads((ROOT/"cases.json").read_text(encoding="utf8"))
WITNESS=json.loads((ROOT/"evaluation.json").read_text(encoding="utf8"))
G=ROOT/"gallery"
G.mkdir(exist_ok=True)

def read(path):
    with Image.open(path) as im:
        return np.asarray(im.convert("RGB"),dtype=np.float32)

def alpha_img(path):
    with Image.open(path) as im:
        return np.asarray(im.convert("L"),dtype=np.float32)/255

def rgb(path):
    with Image.open(path) as im:return im.convert("RGB").copy()

def field(path):
    data=path.read_bytes()
    magic,w,h=struct.unpack_from("<4sii",data)
    assert magic==b"DVC3"
    p,q=np.frombuffer(data,"<u4",w*h*2,12).reshape(2,h,w)
    return p,q

def luminance(a):
    return a[...,0]*.2126+a[...,1]*.7152+a[...,2]*.0722

def jumps(a,b):
    count=0
    for axis in (0,1):
        d0=np.max(np.abs(np.diff(a,axis=axis)),axis=-1)
        d1=np.max(np.abs(np.diff(b,axis=axis)),axis=-1)
        count+=int(np.count_nonzero((d0<=5)&(d1>=12)))
    return count

def shade(mask):
    return np.round(mask*255).astype(np.uint8)

def interpolate_mask(p,q):
    raw=(p>>24).astype(np.float32)/255
    soft=(q>>24).astype(np.float32)/255
    return raw+.86*(soft-raw)

def put(images, path):
    dims=images[0].size
    board=Image.new("RGB",(dims[0]*len(images),dims[1]))
    for i,f in enumerate(images):board.paste(f,(i*dims[0],0))
    board.save(path)

def square(array,x,y,radius=2):
    return array[y-radius:y+radius+1,x-radius:x+radius+1]

def triplets(folder, name, effect, variant, short, rectangle):
    left,top,w,h=rectangle
    area=(left,top,left+w,top+h)
    paths=(folder/"original.png", folder/f"depth16-{effect}.png", folder/f"{variant}-{effect}.png")
    photos=[rgb(path).crop(area) for path in paths]
    if any(image.size!=(w,h) for image in photos):raise ValueError((name,short,rectangle))
    for zoom in (1,2):
        images=photos if zoom==1 else [p.resize((w*2,h*2),Image.Resampling.NEAREST) for p in photos]
        put(images,G/f"{name}-{effect}-{short}-{variant}-{100*zoom}.png")

def mask_overview():
    for c in CASES:
        name=c["Id"]
        folder=ROOT/"results"/name
        files=[folder/x for x in ["original.png","auto-proposal.png","auto-alpha.png","click-alpha.png"]]
        if (folder/"box-alpha.png").exists(): files.append(folder/"box-alpha.png")
        images=[rgb(path) for path in files]
        for im in images: im.thumbnail((420,460),Image.Resampling.LANCZOS)
        put(images,G/f"{name}-masks.png")

def wire_points(a):
    # Measure the dark seam in the blue sky along the RGB-visible wire.
    # The fitted line is only a diagnostic station, and never enters either render.
    yimg=luminance(a)
    points=[]
    for x in range(20,304,8):
        expected=int(156+.665*x)
        values=yimg[expected-9:expected+10,x]
        y=expected-9+int(np.argmin(values))
        local=yimg[max(y-6,0):y+7,x]
        if np.median(local)-yimg[y,x]>7:
            points.append((x,y))
    return points

def evaluate():
    results={}
    for c in CASES:
        start=perf_counter()
        name=c["Id"];folder=ROOT/"results"/name
        cfg=WITNESS[name]
        original=read(folder/"original.png")
        values={k:read(folder/f"depth16-{k}.png") for k in ("fog","range")}
        base_p,base_q=field(folder/"depth16.dcov")
        modes=("auto","click") if c["Synthetic"] else ("auto","click","box")
        a={m:alpha_img(folder/f"{m}-alpha.png") for m in modes}
        stats=dict(native=json.loads((folder/"depth.json").read_text(encoding="utf8")),
                   masks={m:json.loads((folder/f"{m}-timing.json").read_text(encoding="utf8")) for m in a},
                   continuation=json.loads((folder/"continuation.json").read_text(encoding="utf8")),
                   candidateCore=json.loads((folder/"core-candidate.json").read_text(encoding="utf8")),
                   alpha={m:{"foreground_pct":float((x>.5).mean()*100),"fractional_pct":float(((x>.02)&(x<.98)).mean()*100),
                       "point_foreground":float(x[c["Point"][1],c["Point"][0]])} for m,x in a.items()},
                   variants={})
        if name=="tram":
            points=wire_points(original)
            if points:
                xs,ys=np.array(points).T
                stats["wire"]=dict(points=points,mask_on_line={m:float(x[ys,xs].mean()) for m,x in a.items()})
        variants=[f"rgb-{m}-{tier}" for m in modes for tier in ("raw","guard","optical")]
        truth=None
        if c["Synthetic"]:
            variants.extend(["rgb-oracle-raw","rgb-oracle-guard","rgb-oracle-optical"])
            truth=np.load(ROOT/"inputs"/f"{name}-alpha.npy")
            golden=read(ROOT/"inputs"/f"{name}-fog-reference.png")
            mixed=(truth>.025)&(truth<.975)
            thinbg=(truth<.8)&(np.indices(truth.shape)[1]<184)&(np.indices(truth.shape)[1]>165)
            stats["segmentationTruth"]={m:{
                "all_alpha_mae":float(np.abs(x-truth).mean()),
                "edge_alpha_mae":float(np.abs(x-truth)[mixed].mean()),
                "tiny_gap_alpha_mae":float(np.abs(x-truth)[thinbg].mean())
               } for m,x in a.items()}
        for v in ("depth16",*variants):
            p,q=field(folder/f"{v}.dcov")
            active=(p!=base_p)|(q!=base_q)
            e={}
            for tag in ("fog","range"):
                cur=values[tag] if v=="depth16" else read(folder/f"{v}-{tag}.png")
                deviation=np.max(np.abs(cur-values[tag]),axis=-1)
                channels=cur-original
                local_groups={}
                for group,ss in cfg["groups"].items():
                    samples=[square(channels,x,y).reshape(-1,3) for x,y in ss]
                    rgb_stats=np.concatenate(samples,axis=0).mean(axis=0)
                    peak=float(max(square(deviation,x,y).max() for x,y in ss))
                    local_groups[group]=dict(delta_rgb=rgb_stats.tolist(),delta_y=float(luminance(rgb_stats)),
                                             peak_code_difference_from_depth16=peak,
                                             input_mask_mean={m:float(np.mean([square(alpha,x,y).mean() for x,y in ss]))
                                                         for m,alpha in a.items()})
                e[tag]=dict(whole_jumps=jumps(original,cur),different_pixels=int(np.count_nonzero(deviation)),
                            max_outside_change=float(deviation[~active].max(initial=0)),groups=local_groups,regions={})
                if name=="tram" and "wire" in stats:
                    e[tag]["wire_delta_y_vs_depth16"]=float(luminance(cur[ys,xs]-values[tag][ys,xs]).mean())
                    e[tag]["wire_max_abs_vs_depth16"]=float(deviation[ys,xs].max())
                for short,x,y,w,h in cfg["regions"]:
                    part=(slice(y,y+h),slice(x,x+w))
                    e[tag]["regions"][short]=dict(jumps=jumps(original[part],cur[part]),
                         mean_abs_diff_vs_depth16=float(np.abs(cur[part]-values[tag][part]).mean()),
                         peak_channel_diff_vs_depth16=float(deviation[part].max()),
                         pixels_changed=int(np.count_nonzero(deviation[part])))
                    if "--numbers" not in __import__("sys").argv and v!="depth16" and (not v.endswith("raw") or short==cfg["regions"][0][0]):
                        triplets(folder,name,tag,v,short,(x,y,w,h))
                if truth is not None and tag=="fog":
                    directed=interpolate_mask(p,q)
                    n=p&4095; f=(p>>12)&4095
                    ext=(n<2047)*directed+(f<2047)*(1-directed)
                    e[tag]["truth"]=dict(edge_alpha_mae=float(np.abs(ext-truth)[mixed].mean()),
                        tiny_gap_alpha_mae=float(np.abs(ext-truth)[thinbg].mean()),
                        edge_fog_rgb8_mae=float(np.abs(cur-golden)[mixed].mean()),
                        fog_rgb8_mae=float(np.abs(cur-golden).mean()))
            stats["variants"][v]=e
        results[name]=stats
        print(name, round(perf_counter()-start,2),flush=True)
    (ROOT/"gallery-metrics.json").write_text(json.dumps(results,ensure_ascii=False,indent=2),encoding="utf8")

if __name__=="__main__":
    import sys
    mask_overview()
    if "--masks-only" not in sys.argv:evaluate()
