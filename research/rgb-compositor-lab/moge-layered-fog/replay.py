"""Render the MoGe bridge test from the original audit bundle, without inference."""
from pathlib import Path
import json

import cv2
import numpy as np
from PIL import Image
from scipy.ndimage import distance_transform_edt, gaussian_filter1d

ROOT = Path(__file__).resolve().parent
DATA = ROOT / "data"
REF = ROOT / "reference"
OUT = ROOT / "replayed"
PROBES = {"gap1": (620,396), "gap2": (584,405), "gap3": (577,420),
          "gap4": (608,430), "gap5": (571,441), "gap6": (571,450),
          "gap7": (562,461), "gap8": (549,473), "open_sky": (585,350),
          "nearby_sky": (559,428), "hill": (597,550), "tram": (285,700)}

def read(path):
    return np.array(Image.open(path).convert("RGB"))

def mask(path):
    return np.asarray(Image.open(path).convert("L"), dtype=np.float32) / 255

def linear(im):
    u = np.asarray(im, dtype=np.float32) / 255
    return np.where(u <= .04045, u / 12.92, ((u + .055) / 1.055)**2.4)

def encode(x):
    x = np.clip(x, 0, 1)
    return np.uint8(255*np.where(x <= .0031308, x*12.92, 1.055*x**(1/2.4)-.055)+.5)

def over(front, back, a):
    return front*a[...,None] + back*(1-a[...,None])

def fog(color, z, density, fog_color=1.0):
    distance = np.maximum(np.nan_to_num(z, nan=np.inf, posinf=np.inf, neginf=0), 0)
    if density < 0:
        raise ValueError("density must be nonnegative")
    if density == 0:
        return color.copy()
    t = np.exp(-density*distance)[...,None]
    return color*t + np.asarray(fog_color)*(1-t)

def guided_filter(guide, data, radius, eps, *, fallback=False):
    guide = np.ascontiguousarray(guide, dtype=np.float32)
    data = np.ascontiguousarray(data, dtype=np.float32)
    factory = getattr(getattr(cv2, "ximgproc", None), "createGuidedFilter", None)
    if factory is not None and not fallback:
        return factory(guide, radius, eps).filter(data)
    def mean(x):
        return cv2.boxFilter(x, -1, (2*radius+1,)*2, borderType=cv2.BORDER_REFLECT)
    # Full three-channel local linear regression with isotropic regularization.
    g = guide.astype(np.float64)
    d = data.astype(np.float64)
    mu, v = mean(g), mean(d)
    cov = np.empty((*d.shape,3,3), np.float64)
    for i in range(3):
        for j in range(i+1):
            term = mean(g[...,i]*g[...,j])-mu[...,i]*mu[...,j]
            cov[...,i,j] = cov[...,j,i] = term + (eps if i == j else 0)
    cross = mean(g*d[...,None])-mu*v[...,None]
    coeff = np.linalg.solve(cov,cross[...,None])[...,0]
    bias = v-np.sum(coeff*mu,axis=-1)
    return (np.sum(mean(coeff)*g,axis=-1)+mean(bias)).astype(np.float32)

def guided(im, raw, valid):
    if not valid.any():
        raise ValueError("depth layer has no finite support")
    nearest = distance_transform_edt(~valid,return_distances=False,return_indices=True)
    dense = raw[tuple(nearest)]
    return np.maximum(0,guided_filter(im.astype(np.float32)/255,dense,8,.001))

def adaptive_sky(rgb, bg, raw, prob, a, m):
    core = (prob>.85)&~np.isfinite(raw)&(a<.01)&(m<.01)
    samples = rgb.astype(np.float32)/255
    h,w = a.shape
    if not core.any():
        return np.zeros_like(prob), np.zeros_like(prob), np.zeros_like(prob), np.zeros_like(rgb,dtype=np.float32)
    centers, locations, deviations = [], [], []
    strip = max(4,round(h/64))
    for start in range(0,h,strip):
        rows = slice(start,start+strip)
        colors = samples[rows][core[rows]]
        if len(colors) >= 16:
            mu = np.median(colors,axis=0)
            centers.append(start+(min(h,start+strip)-start-1)/2)
            locations.append(mu)
            deviations.append(1.4826*np.median(abs(colors-mu),axis=0))
    if not centers:
        centers=[(h-1)/2]
        colors=samples[core]
        locations=[np.median(colors,axis=0)]
        deviations=[1.4826*np.median(abs(colors-locations[0]),axis=0)]
    def profile(params):
        rows=np.arange(h)
        return np.stack([gaussian_filter1d(np.interp(rows,centers,np.array(params)[:,k]),strip/2)
                         for k in range(3)],axis=-1).astype(np.float32)[:,None,:]
    mu = profile(locations)
    sigma = np.maximum(profile(deviations),.075)
    ref_blue_red = mu[...,2]-mu[...,0]
    def match(values):
        dist = np.linalg.norm((values-mu)/sigma,axis=-1)
        # RMS distance in robust standard deviations per RGB component.
        color = np.clip(4.-dist/np.sqrt(3),0,1)
        blue_red = values[...,2]-values[...,0]
        cold = np.where(ref_blue_red>.12,np.clip(blue_red/(.25*ref_blue_red+.001),0,1),1)
        return (color*cold).astype(np.float32)
    color = match(samples)
    plate_color = match(bg.astype(np.float32)/255)
    background_match = np.where(m>0,plate_color,color)
    near_truss = cv2.dilate(np.uint8(m>.05),np.ones((17,17),np.uint8))>0
    barrier = np.isfinite(raw)&(prob<.15)&~near_truss
    region = prob>.5
    for _ in range(max(2,round(min(h,w)*.04))):
        region = (cv2.dilate(region.astype(np.uint8),None)>0)&~barrier
    proposal = np.maximum(prob,region*background_match)*(a<=.99)
    smooth = np.clip(guided_filter(samples,proposal,4,.001),0,1)
    # Keep certain sky holes and veto incompatible terrain after guided smoothing.
    sky = np.where(region&(background_match>=1),1,smooth)*background_match
    sky *= (region|(prob>.5))&(a<=.99)
    return sky.astype(np.float32),color,region,np.broadcast_to(mu,samples.shape)

def clean_rgb(c_orig, c_bg_est, alpha):
    a = alpha[...,None]
    clean = np.clip((c_orig-(1-a)*c_bg_est)/np.maximum(a,1.e-3),0,1)
    w = np.clip((alpha-.02)/.15,0,1)[...,None]
    return w*clean+(1-w)*c_orig

def apply_depth_blur(linear_rgb, z_map, focus_distance, aperture_k, max_coc_px=12.0):
    if focus_distance<=0 or not np.isfinite(focus_distance) or aperture_k<0 or max_coc_px<0:
        raise ValueError("invalid focus distance or aperture")
    c = np.asarray(linear_rgb,dtype=np.float32)
    depth = np.maximum(np.nan_to_num(z_map,nan=1000.,posinf=1000.,neginf=1000.),.5)
    d = 1/depth
    focus = 1/focus_distance
    radii = np.clip(aperture_k*np.abs(d-focus),0,max_coc_px)
    if radii.max()<.5:
        return c.copy()
    # Each depth band has a single CoC. For equal CoC keep opposite sides of focus separate.
    bands = np.rint(radii).astype(np.int32)*np.where(d<focus,-1,1)
    canvas = np.zeros_like(c)
    opacity = np.zeros_like(d,dtype=np.float32)
    for index in sorted(np.unique(bands),key=lambda n: float(np.median(d[bands==n]))):
        a = (bands==index).astype(np.float32)
        rgba = np.dstack((c*a[...,None],a))
        radius = min(float(np.median(radii[a>0])),max_coc_px)
        if radius>=.5:
            extent = int(np.ceil(radius))
            y,x = np.ogrid[-extent:extent+1,-extent:extent+1]
            disk = np.clip(radius+.5-np.hypot(x,y),0,1).astype(np.float32)
            rgba = cv2.filter2D(rgba,-1,disk/disk.sum(),borderType=cv2.BORDER_REFLECT)
        coverage = np.clip(rgba[...,3],0,1)
        color = rgba[...,:3]/np.maximum(coverage[...,None],1.e-4)
        canvas = over(color,canvas,coverage)
        opacity = coverage+(1-coverage)*opacity
    return np.clip(canvas/np.maximum(opacity[...,None],1.e-4),0,1)

def calculate():
    rgb = read(DATA/'tram.png'); c = linear(rgb)
    a = mask(DATA/'tram-alpha.png'); m = mask(REF/'bridge-alpha.png')
    prob = np.load(DATA/'sky-prob.npy')
    raw = np.load(DATA/'moge-original.npy')
    valid = np.isfinite(raw)
    middle = read(REF/'bridge-middle-plate.png')
    bg = read(REF/'bridge-background.png')
    zn = guided(rgb,raw,valid&(a>.8))
    zm = guided(middle,raw,valid&(m>.70))
    sky,color,region,mu = adaptive_sky(rgb,bg,raw,prob,a,m)
    near_truss = cv2.dilate(np.uint8(m>.05),np.ones((17,17),np.uint8))>0
    valid_bg = valid&(a<.05)&(m<.05)&(prob<.5)
    valid_bg &= ~(near_truss&(np.abs(raw-zm)<15)&region&(color>.5))
    zbg = guided(bg,raw,valid_bg)
    # Avoid guidance by fabricated Telea RGB inside the occluded region.
    occluded=(a>.02)|(m>.02)
    nearest_bg=distance_transform_edt(~valid_bg,return_distances=False,return_indices=True)
    smooth_bg=cv2.GaussianBlur(raw[tuple(nearest_bg)],(0,0),4)
    zbg=np.where(occluded,smooth_bg,zbg)
    zbg = np.where(m>.05,np.maximum(zbg,zm),zbg)
    zbg = np.where(a>.05,np.maximum(zbg,zn),zbg)
    # Estimate coverage of narrow dark structures relative to local sky.
    gray = cv2.cvtColor(c,cv2.COLOR_RGB2GRAY)
    background_luma = cv2.cvtColor(linear(np.clip(mu*255+.5,0,255).astype(np.uint8)),cv2.COLOR_RGB2GRAY)
    blackhat = cv2.morphologyEx(gray,cv2.MORPH_BLACKHAT,cv2.getStructuringElement(cv2.MORPH_ELLIPSE,(7,7)))
    contrast = blackhat/np.maximum(background_luma,1.e-3)
    thin = (prob>.5)&(color<.2)&(contrast>.12)&(a<.99)&(m<.99)
    dn = distance_transform_edt(a<.8); dm = distance_transform_edt(m<.7)
    coverage = np.clip(contrast,0,1)*thin
    an = np.maximum(a,coverage*(dn<=dm))
    am = np.maximum(m,coverage*(dm<dn))
    hidden = thin.astype(np.uint8)
    # For a recovered wire its lower plate must contain sky rather than the same wire.
    lower = linear(middle); far = linear(bg)
    if hidden.any():
        for k in range(3):
            lower[...,k] = cv2.inpaint(lower[...,k],hidden,3,cv2.INPAINT_NS)
            far[...,k] = cv2.inpaint(far[...,k],hidden,3,cv2.INPAINT_NS)
    cn = clean_rgb(c,lower,an)
    cm = clean_rgb(np.where((thin&(dm<dn))[...,None],c,lower),far,am)
    sky = np.where(thin,0,sky)
    beta=.009
    fb = fog(far,zbg,beta)
    # Apply atmospheric radiance at infinite distance only to supported sky.
    fs = over(fog(far,np.full_like(zbg,np.inf),beta),fb,sky)
    result = over(fog(cn,zn,beta),over(fog(cm,zm,beta),fs,am),an)
    layered = over(fog(cn,zn,beta),over(fog(cm,zm,beta),fb,am),an)
    return locals()

def render():
    s=calculate()
    OUT.mkdir(exist_ok=True)
    rgb=s['rgb']; a=s['a']; m=s['m']; beta=s['beta']
    fixed=encode(s['result']); old=read(REF/'bridge-instruction.png')
    def save(name,frame): Image.fromarray(frame).save(OUT/name)
    save('bridge-fixed.png',fixed)
    save('bridge-instruction.png',encode(s['layered']))
    save('bridge-direct.png',encode(fog(s['c'],s['raw'],beta)))
    for name,frame in [('bridge-middle-plate.png',s['middle']),('bridge-background.png',s['bg']),
                       ('bridge-alpha.png',np.uint8(m*255+.5)),('bridge-layers.png',read(REF/'bridge-layers.png'))]:
        save(name,frame)
    ys,xs=np.indices(m.shape)
    regions={'opaque_steel':m==1,'tram_body':a==1,'hill_patch':(ys>=535)&(ys<575)&(xs>=566)&(xs<621),
             'sky_gaps':s['near_truss']&(s['sky']>.99)&(m==0)&(a==0)&(xs>505)}
    delta=np.abs(fixed.astype(int)-old.astype(int)).max(2)
    report={'density_per_m':beta,'probes':{},'regions':{}}
    for key,(x,y) in PROBES.items():
        report['probes'][key]=dict(x=x,y=y,before=old[y,x].tolist(),after=fixed[y,x].tolist(),steel_alpha=float(m[y,x]))
    for key,roi in regions.items():
        report['regions'][key]=dict(pixels=int(roi.sum()),max_delta=int(delta[roi].max(initial=0)),
                                    changed=int((delta[roi]>0).sum()),white_after=int(np.all(fixed[roi]==255,axis=1).sum()))
    (OUT/'measurements.json').write_text(json.dumps(report,indent=2))
    return s

if __name__=='__main__':
    render()
