from pathlib import Path
import json, struct
import numpy as np
from PIL import Image
import evaluate as v

ROOT=Path(__file__).resolve().parent
CONFIG=json.loads((ROOT/"moderate-cases.json").read_text(encoding="utf8"))
WITNESS=v.WITNESS

def sub(a,points,r=2):
    return np.concatenate([a[y-r:y+r+1,x-r:x+r+1].reshape(-1,*a.shape[2:]) for x,y in points])
def fraction(n,f,a,code):
    return (n==code)*a+(f==code)*(1-a)
def response(n,f,a,start,density):
    x=lambda code:np.where(code<=4093,1-np.exp(-density*np.maximum(0,code/4093-start)),0)
    return x(n)*a+x(f)*(1-a)
def triplet(folder,case,variant,area):
    x,y,w,h=area
    photos=[v.rgb(folder/name).crop((x,y,x+w,y+h)) for name in
            ["original.png","depth16-moderate.png",f"{variant}-moderate.png"]]
    for zoom in (1,2):
        resized=photos if zoom==1 else [im.resize((w*2,h*2),Image.Resampling.NEAREST) for im in photos]
        v.put(resized,ROOT/"gallery"/f"{case}-moderate-{CONFIG[case]['region']}-{variant}-{100*zoom}.png")

data={}
for key,entry in CONFIG.items():
    folder=ROOT/"results"/key
    metric=v.read(folder/"original.png")
    base={k:v.read(folder/("depth16-"+k+".png")) for k in ("fog","moderate")}
    chosen={k:v.read(folder/(entry["variant"]+"-"+k+".png")) for k in ("fog","moderate")}
    packed,optic=v.field(folder/"depth16.dcov")
    front=v.interpolate_mask(packed,optic)
    n=packed&4095; f=(packed>>12)&4095
    mapbytes=(folder/"shared.map").read_bytes()
    mw,mh,_,nearM,farM=struct.unpack_from("<iifff",mapbytes)
    depth=np.frombuffer(mapbytes,"<f4",mw*mh,20).reshape(mh,mw)
    h,w=metric.shape[:2]
    raw=np.repeat(np.arange(h),w).reshape(h,w)
    raw_depth=depth[np.minimum(mh-1,raw*mh//h),np.minimum(mw-1,np.arange(w)*mw//w)]
    in_alpha=v.alpha_img(folder/f"{entry['variant'].split('-')[1]}-alpha.png")
    measurement={}
    for name,sites in entry["groups"].items():
        ra=sub(raw_depth,sites)
        ref_valid=ra[(ra>0)&np.isfinite(ra)]
        support={"raw_valid_fraction":float(ref_valid.size/ra.size),
                  "raw_depth_metres_median":float(np.median(ref_valid)) if ref_valid.size else None,
                  "raw_depth_normalized_median":float(np.clip((np.median(ref_valid)-nearM)/(farM-nearM),0,1)) if ref_valid.size else None,
                  "sky_fraction":float(sub(fraction(n,f,front,4094),sites).mean()),
                  "missing_fraction":float(sub(fraction(n,f,front,4095),sites).mean()),
                  "independent_rgb_alpha":float(sub(in_alpha,sites).mean())}
        effects={}
        orig=sub(metric,sites)
        for k,start,density in (("fog",.08,4.9),("moderate",.12,1.05)):
            a0=sub(base[k],sites)
            bb=sub(chosen[k],sites)
            change=np.abs(bb-a0)
            bdelta=bb-orig
            adelta=a0-orig
            effects[k]={"A_delta_rgb":adelta.mean(0).tolist(),"B_delta_rgb":bdelta.mean(0).tolist(),
                        "A_delta_y":float(v.luminance(adelta).mean()),"B_delta_y":float(v.luminance(bdelta).mean()),
                        "A_fog_opacity":float(sub(response(n,f,front,start,density),sites).mean()),
                        "B_vs_A_rgb8_peak":float(change.max(initial=0)),
                        "changed_pixels":int(np.count_nonzero(np.max(change,axis=1)))}
        measurement[name]={"centres":sites,"support":support,"presets":effects}
    primary=next(r[1:] for r in WITNESS[key]["regions"] if r[0]==entry["region"])
    x,y,w0,h0=primary
    part=(slice(y,y+h0),slice(x,x+w0))
    variants={}
    for img in sorted(folder.glob("rgb-*-moderate.png")):
        s=img.name.removesuffix("-moderate.png")
        rgb=v.read(img)
        change=np.max(np.abs(rgb-base["moderate"]),axis=-1)
        variants[s]={"changed_pixels":int(np.count_nonzero(change)),
                     "crop_changed_pixels":int(np.count_nonzero(change[part])),
                     "crop_peak_rgb8":float(change[part].max(initial=0)),
                     "crop_mean_rgb8":float(np.abs(rgb[part]-base["moderate"][part]).mean()),
                     "crop_jumps":v.jumps(metric[part],rgb[part])}
        triplet(folder,key,s,primary)
    data[key]=dict(controls=dict(FogStart=.12,Density=1.05,FogColor="C6D5E7"),region=entry["region"],representative=entry["variant"],
                   rgb_dimension=[w,h],depth_range_metres=[nearM, farM],groups=measurement,
                   base_crop_jumps=v.jumps(metric[part],base["moderate"][part]),
                   variants=variants)
    print(key,variants[entry["variant"]])
(ROOT/"moderate.json").write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding="utf8")
