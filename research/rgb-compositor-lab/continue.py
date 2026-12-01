"""Independent RGB alpha plus camera-depth/color continuation, packed for depth.16 Core."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
import struct
from time import perf_counter

import cv2
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent
CASES = json.loads((ROOT/"cases.json").read_text(encoding="utf8"))
FAR, SKY, MISSING = 4093, 4094, 4095

def smooth(a,b,x):
    t = np.clip((x-a)/(b-a),0,1)
    return t*t*(3-2*t)

def read_coverage(path):
    contents = path.read_bytes()
    magic,w,h = struct.unpack_from("<4sii",contents)
    assert magic == b"DVC3"
    primary, optical = np.frombuffer(contents,"<u4",w*h*2,12).reshape(2,h,w)
    return w,h,primary,optical

def write_coverage(path,primary,optical):
    h,w=primary.shape
    with path.open("wb") as f:
        f.write(struct.pack("<4sii",b"DVC3",w,h))
        primary.astype("<u4",copy=False).tofile(f)
        optical.astype("<u4",copy=False).tofile(f)

def show(path,array):
    Image.fromarray(np.uint8(np.clip(np.round(array*255),0,255))).save(path)

def sample_continuation(seed):
    if not np.any(seed):
        return np.full(seed.shape,np.inf,np.float32),None
    distance, labels = cv2.distanceTransformWithLabels((~seed).astype(np.uint8),cv2.DIST_L2,5,labelType=cv2.DIST_LABEL_PIXEL)
    lookup = np.zeros(labels.max()+1,np.int32)
    lookup[labels[seed]] = np.flatnonzero(seed)
    return distance,lookup[labels]

def gaussian(array, sigma):
    return cv2.GaussianBlur(array,(0,0),sigma,borderType=cv2.BORDER_REFLECT_101)

def decode(value):
    return np.where(value<=.04045,value/12.92,((value+.055)/1.055)**2.4)
def encode(value):
    value=np.clip(value,0,1)
    return np.where(value<=.0031308,value*12.92,1.055*np.power(value,1/2.4)-.055)

def nearest_camera(path, w,h):
    data=path.read_bytes()
    mw,mh,focal,near,far=struct.unpack_from("<iifff",data)
    z=np.frombuffer(data,"<f4",mw*mh,20).reshape(mh,mw)
    good=(z>0)&np.isfinite(z)
    numerator=cv2.resize(np.where(good,z,0).astype(np.float32),(w,h),interpolation=cv2.INTER_LINEAR)
    mass=cv2.resize(good.astype(np.float32),(w,h),interpolation=cv2.INTER_LINEAR)
    metric=numerator/np.maximum(.00001,mass)
    norm=np.clip((metric-near)/max(.00001,far-near),0,1)
    return norm,metric, mass>.995, max(w/mw,h/mh)

def rgba_color(color):
    b8=np.uint32(np.round(np.clip(encode(color),0,1)*255))
    return np.maximum(1,(b8[...,0]<<16)|(b8[...,1]<<8)|b8[...,2])

def make_candidate(case, folder, variant, alpha, primary, optical, linear, original_rgb, norm, metric, valid, ratio):
    timer=perf_counter()
    h,w=primary.shape
    assert alpha.shape==(h,w)
    edge_scale=np.clip(ratio*1.15,2.0,8.0)
    subject=alpha>=.5
    # Pixel distance to the independent RGB boundary, not a MoGe contour.
    inside=cv2.distanceTransform(subject.astype(np.uint8),cv2.DIST_L2,5)
    outside=cv2.distanceTransform((~subject).astype(np.uint8),cv2.DIST_L2,5)
    dist=np.where(subject,inside,outside)
    test=(dist<=3.0*edge_scale)
    front=(alpha>=.965) & valid & (inside>=edge_scale)
    back=(alpha<=.035) & valid & (outside>=edge_scale)
    fd,fi=sample_continuation(front)
    bd,bi=sample_continuation(back)
    rawCoverage=np.zeros((h,w),np.float32)
    confidence=rawCoverage.copy()
    continued=np.zeros_like(linear)
    has=(fi is not None and bi is not None)
    candidate_metrics={}
    if has:
        fz=norm.ravel()[fi]
        bz=norm.ravel()[bi]
        fm=metric.ravel()[fi]
        bm=metric.ravel()[bi]
        separation=bz-fz
        signed=(bm-fm)/np.maximum(.02,fm)
        support=test & valid & (fd<=5.5*edge_scale) & (bd<=8*edge_scale) & (separation>=.008)
        # Distant color comes from valid, hard-negative RGB samples only.
        # Normalized pooling rejects foreground rather than smearing its colors.
        color_seed=(alpha<=.035)&valid
        color_mass=gaussian(color_seed.astype(np.float32),max(.85,.60*edge_scale))
        bg=np.stack([gaussian(linear[...,i]*color_seed,max(.85,.60*edge_scale))/np.maximum(color_mass,.00001)
                     for i in range(3)],axis=2)
        cd,ci=sample_continuation(color_seed)
        hasback=(cd<=(1.5+2*edge_scale))&(ci is not None)
        bg_candidates=bg.reshape(-1,3)[ci]
        bg_depth=norm.ravel()[ci]
        color_depth_ok=(np.abs(bg_depth-bz)<.085) & hasback
        continued=np.where(color_depth_ok[...,None],bg_candidates,bg.reshape(-1,3)[bi])
        halo=(1-smooth(1.1*edge_scale, 2.95*edge_scale,dist))
        depth_support=smooth(.019,.088,separation)*smooth(.07,.24,signed)
        spatial=(1-smooth(1.7*edge_scale,4.25*edge_scale,fd))*(1-smooth(2*edge_scale,6.5*edge_scale,bd))
        fcolor=linear.reshape(-1,3)[fi]
        estimated=fcolor*alpha[...,None]+continued*(1-alpha[...,None])
        reprojection_error=np.sqrt(np.mean((encode(estimated)-original_rgb)**2,axis=2))
        mixing=smooth(.018,.16,alpha)*smooth(.018,.16,1-alpha)
        chromatic=1-(.74*mixing)*(smooth(.045,.155,reprojection_error))
        confidence=np.where(support,halo*depth_support*spatial*chromatic,0).astype(np.float32)
        rawCoverage=support.astype(np.float32)
        old_near=primary & MISSING
        old_far=(primary>>12)&MISSING
        known=(old_near<=FAR)&(old_far<=FAR)
        # Preserve original sky/unknown classifications. The unchecked
        # comparison still shows every topology change on finite geometry.
        confidence*=known
        rawCoverage*=known
        # A fractional RGB edge can be useful even when a mask gets the
        # topology of a solid opening wrong. Limit the last ablation to the
        # actual optical footprint and leave uncertain holes with depth.16.
        fractional_alpha=np.minimum(alpha,1-alpha)
        fractional_support=gaussian(smooth(.012,.16,fractional_alpha),.86)
        optical_gate=confidence*smooth(.018,.42,fractional_support)
        for label,weight in (("raw",rawCoverage),("guard",confidence),("optical",optical_gate)):
            candidate_near=primary.copy()
            candidate_optic=optical.copy()
            active=weight>=.006
            p=primary[active]; q=optical[active]; a=alpha[active]; g=weight[active]
            # Keep the original two depths through the guard's falloff. At
            # full support the independent alpha and continued depths replace them.
            z0=np.round((p&MISSING)*(1-g)+(fz[active]*FAR)*g).astype(np.uint32)
            z1=np.round(((p>>12)&MISSING)*(1-g)+(bz[active]*FAR)*g).astype(np.uint32)
            z1=np.maximum(z1,z0)
            raw=np.round((p>>24)*(1-g)+a*255*g).astype(np.uint32)
            soft=np.round((q>>24)*(1-g)+a*255*g).astype(np.uint32)
            current_rgb=continued[active]
            prev=q&0x00ffffff
            prior=np.stack((prev>>16,(prev>>8)&255,prev&255),axis=1).astype(np.float32)/255
            prev_rgb=np.where((prev!=0)[:,None],decode(prior),current_rgb)
            color=prev_rgb*(1-g[:,None])+current_rgb*g[:,None]
            candidate_near[active]=z0|(z1<<12)|(raw<<24)
            candidate_optic[active]=rgba_color(color)|(soft<<24)
            write_coverage(folder/f"rgb-{variant}-{label}.dcov",candidate_near,candidate_optic)
            candidate_metrics[label]=dict(pixels=int(active.sum()),peak=float(weight.max()),fractional=float(np.mean((a>.02)&(a<.98))) if a.size else 0)
            show(folder/f"{variant}-{label}-effective-alpha.png", (candidate_near>>24)/255+ .86*((candidate_optic>>24).astype(float)-(candidate_near>>24))/255)
    else:
        for label in ("raw","guard","optical"):
            write_coverage(folder/f"rgb-{variant}-{label}.dcov",primary,optical)
            candidate_metrics[label]=dict(pixels=0,peak=0,fractional=0)
    show(folder/f"{variant}-influence.png",confidence)
    show(folder/f"{variant}-continued-background.png", encode(continued)*np.clip(rawCoverage*1.5,0,1)[...,None])
    return dict(variant=variant, radius=float(edge_scale), front_seed=int(front.sum()), back_seed=int(back.sum()),
                seconds=perf_counter()-timer, variants=candidate_metrics)

def truth():
    for c in CASES:
        if not c["Synthetic"]:continue
        name=c["Id"]
        a=np.load(ROOT/"inputs"/f"{name}-alpha.npy")
        h,w=a.shape
        yy,xx=np.indices((h,w),np.float32)
        # Trace the thick face only. Coarse calibration deliberately misses
        # the hairline branch and internal pinholes in the optical source.
        edge=191.2+6.6*np.sin(.075*(yy+.5))+.8*np.sin(1.17*(yy+.5))
        fg=(xx+.5)<edge
        sample=gaussian(2*np.float32(fg)+9*np.float32(~fg),1.9)
        reduced=cv2.resize(sample,(60,40),interpolation=cv2.INTER_AREA)
        with (ROOT/"inputs"/f"{name}.truth-depth").open("wb") as f:
            f.write(struct.pack("<ii",60,40)); reduced.astype("<f4").tofile(f)

def main():
    for case in CASES:
        folder=ROOT/"results"/case["Id"]
        w,h,primary,optical=read_coverage(folder/"depth16.dcov")
        with Image.open(folder/"original.png") as src:
            rgb=np.asarray(src.convert("RGB"),np.float32)/255
        norm,metric,valid,ratio=nearest_camera(folder/"shared.map",w,h)
        linear=decode(rgb)
        entries=[]
        for m in ("auto","click","oracle") if case["Synthetic"] else ("auto","click","box"):
            if m=="oracle":
                alpha=np.load(ROOT/"inputs"/f"{case['Id']}-alpha.npy")
                show(folder/"oracle-alpha.png",alpha)
            else:
                alpha=np.fromfile(folder/f"{m}-alpha.raw",np.uint8).reshape(h,w)/np.float32(255)
            entries.append(make_candidate(case,folder,m,alpha,primary,optical,linear,rgb,norm,metric,valid,ratio))
        (folder/"continuation.json").write_text(json.dumps(entries,indent=2),encoding="utf8")
        print(case["Id"], [(b["variant"],b["variants"]["guard"]["pixels"], round(b["seconds"],2)) for b in entries],flush=True)

if __name__=="__main__":
    import sys
    cv2.setNumThreads(6)
    if "truth" in sys.argv:truth()
    else:main()
